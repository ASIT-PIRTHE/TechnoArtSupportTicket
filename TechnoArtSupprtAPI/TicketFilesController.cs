// ============================================================================
//  TicketFilesController.cs   (ASP.NET Core Web API project)
//
//    POST   api/ticket-files/upload      multipart: ticketNumber + file
//    GET    api/ticket-files/{fileId}    download (add ?inline=true to show images / PDFs in the browser)
//    DELETE api/ticket-files/{fileId}
//
//  Files are written to a folder outside the web root. The database stores only the
//  relative path and metadata (dbo.sp_ticket_files).
//
//  Needs in the API's appsettings.json:
//    "TicketFiles": { "RootPath": "D:\\SupportHubFiles" }
//  The folder must exist and the app-pool / service account needs read + write on it.
//
//  Program.cs must contain:  builder.Services.AddControllers();  and  app.MapControllers();
// ============================================================================
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Net.Http.Headers;

namespace TechnoArtSupprtAPI;

[ApiController]
[Route("api/ticket-files")]
[Authorize]
public class TicketFilesController : ControllerBase
{
    private const long MaxFileBytes = 5L * 1024 * 1024;   // keep equal to the limit in sp_ticket_files
    private static readonly Regex TicketNumberRx = new(@"^[A-Za-z0-9_-]{1,50}$", RegexOptions.Compiled);
    private static readonly Regex GuidRx = new(@"^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);

    private readonly IConfiguration _config;
    private readonly ILogger<TicketFilesController> _log;

    public TicketFilesController(IConfiguration config, ILogger<TicketFilesController> log)
    {
        _config = config;
        _log = log;
    }

    // ---------------------------------------------------------------- upload
    [HttpPost("upload")]
    [RequestSizeLimit(MaxFileBytes + 512 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxFileBytes + 512 * 1024)]
    public async Task<IActionResult> Upload([FromForm] string ticketNumber, IFormFile? file, CancellationToken ct)
    {
        try
        {
            return await UploadCore(ticketNumber, file, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Ticket file upload failed");
            // TEMPORARY: the real reason is returned so the page can show it.
            // Once uploads work, replace ex.Message with a generic text.
            return StatusCode(500, new { success = false, message = "Server error: " + ex.Message });
        }
    }

    private async Task<IActionResult> UploadCore(string ticketNumber, IFormFile? file, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        if (string.IsNullOrWhiteSpace(ticketNumber) || !TicketNumberRx.IsMatch(ticketNumber))
            return Fail("Invalid ticket number.");
        if (file == null || file.Length == 0)
            return Fail("The file is empty.");
        if (file.Length > MaxFileBytes)
            return Fail("The file is larger than 5 MB.");

        var root = GetRoot();
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Storage folder '{root}' does not exist on the API server. Create it and give the API account write permission.");

        // 1. ask the database: may this user add this file? (access, type, size, per-ticket limits, duplicates)
        var check = await CallProc("CHECK_UPLOAD", userId, ticketNumber, file.FileName, file.Length.ToString(), ct: ct);
        if (!IsOk(check, out var checkMsg)) return Fail(checkMsg);
        if (check.TryGetProperty("duplicate", out var dup) && dup.ValueKind == JsonValueKind.True)
            return Ok(new { success = true, duplicate = true, message = "This file is already attached." });

        var fileId = Str(check, "file_id");
        var ext = Str(check, "extension");
        if (!GuidRx.IsMatch(fileId) || string.IsNullOrEmpty(ext)) return Fail("Upload could not be prepared.");

        // 2. the content must really be what the extension says (a renamed .exe is refused)
        if (!await SignatureMatches(file, ext, ct)) return Fail($"The file content does not match its type (.{ext}).");

        // 3. write it. The name on disk is generated here; nothing from the user is used in the path.
        var now = DateTime.UtcNow;
        var relative = $"{now:yyyy}/{now:MM}/{ticketNumber}/{fileId.ToLowerInvariant()}.{ext}";
        var fullPath = ResolveInsideRoot(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        string sha256;
        long written = 0;
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var src = file.OpenReadStream())
            await using (var dst = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    written += read;
                    if (written > MaxFileBytes) throw new InvalidDataException("The file is larger than 5 MB.");
                    hasher.AppendData(buffer, 0, read);
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            sha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex)
        {
            TryDelete(fullPath);
            _log.LogWarning(ex, "Writing ticket file failed");
            return Fail(ex is InvalidDataException ? ex.Message : "The file could not be saved: " + ex.Message);
        }

        // 4. record path + metadata. If the database says no, remove the file again.
        try
        {
            var reg = await CallProc("REGISTER_FILE", userId, ticketNumber, file.FileName, fileId,
                                     relative, written.ToString(), sha256, ct);
            if (!IsOk(reg, out var regMsg))
            {
                TryDelete(fullPath);
                return Fail(regMsg);
            }
            return Ok(new { success = true, message = "File uploaded.", file_id = Str(reg, "file_id"), file_name = Str(reg, "file_name") });
        }
        catch (Exception ex)
        {
            TryDelete(fullPath);
            _log.LogError(ex, "Registering ticket file failed");
            return Fail("The file could not be recorded: " + ex.Message);
        }
    }

    // -------------------------------------------------------------- download
    [HttpGet("{fileId}")]
    public async Task<IActionResult> Download(string fileId, [FromQuery] bool inline = false, CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!GuidRx.IsMatch(fileId)) return NotFound();

        var info = await CallProc("GET_FILE_INFO", userId, fileId, ct: ct);
        if (!IsOk(info, out _)) return NotFound();   // same answer for "no such file" and "not allowed"

        var fullPath = ResolveInsideRoot(GetRoot(), Str(info, "stored_path"));
        if (!System.IO.File.Exists(fullPath))
        {
            _log.LogError("Ticket file {FileId} is in the database but missing on disk: {Path}", fileId, fullPath);
            return NotFound();
        }

        var contentType = Str(info, "content_type");
        var name = Str(info, "file_name");
        var canShowInline = inline && (contentType.StartsWith("image/") || contentType == "application/pdf");

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers[HeaderNames.ContentDisposition] =
            new ContentDispositionHeaderValue(canShowInline ? "inline" : "attachment") { FileNameStar = name }.ToString();

        return PhysicalFile(fullPath, contentType, enableRangeProcessing: true);
    }

    // ---------------------------------------------------------------- delete
    [HttpDelete("{fileId}")]
    public async Task<IActionResult> Delete(string fileId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!GuidRx.IsMatch(fileId)) return NotFound();

        var res = await CallProc("DELETE_FILE", userId, fileId, ct: ct);
        if (!IsOk(res, out var msg)) return Fail(msg);

        // the row is gone; remove the file too (a leftover file is harmless, a leftover row is not)
        var stored = Str(res, "stored_path");
        if (!string.IsNullOrEmpty(stored))
        {
            try { TryDelete(ResolveInsideRoot(GetRoot(), stored)); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not delete file from disk: {Path}", stored); }
        }
        return Ok(new { success = true, message = "File deleted." });
    }

    // =============================================================== helpers

    private string? GetUserId() =>
        User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("id") ?? User.FindFirstValue("nameid");

    private string GetRoot()
    {
        var root = _config["TicketFiles:RootPath"];
        if (string.IsNullOrWhiteSpace(root))
            throw new InvalidOperationException("TicketFiles:RootPath is not configured in the API's appsettings.json.");
        return Path.GetFullPath(root);
    }

    // Same connection the rest of the API uses (see APILibrary.cs).
    private string GetConnectionString() =>
        DbInitHelper.ResolvedMssqlConnectionString
        ?? _config.GetConnectionString("MssqlConnStr")
        ?? _config.GetConnectionString("MssqlConnStr_sa")
        ?? _config.GetConnectionString("DefaultConnection")
        ?? throw new InvalidOperationException("No MSSQL connection string found (MssqlConnStr / MssqlConnStr_sa / DefaultConnection).");

    // Never trust a path: always resolve it and make sure it is still inside the storage root.
    private static string ResolveInsideRoot(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Path is outside the storage root.");
        return full;
    }

    private static void TryDelete(string path)
    {
        try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); } catch { /* best effort */ }
    }

    private static async Task<bool> SignatureMatches(IFormFile file, string ext, CancellationToken ct)
    {
        if (ext is "txt" or "csv" or "log") return true;   // plain text has no signature

        var head = new byte[12];
        int n;
        await using (var s = file.OpenReadStream()) n = await s.ReadAsync(head.AsMemory(0, 12), ct);
        if (n < 4) return false;

        static bool Starts(byte[] b, params byte[] sig) => sig.Select((v, i) => b[i] == v).All(x => x);
        return ext switch
        {
            "jpg" or "jpeg" => Starts(head, 0xFF, 0xD8, 0xFF),
            "png" => n >= 8 && Starts(head, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A),
            "gif" => Starts(head, 0x47, 0x49, 0x46, 0x38),
            "webp" => n >= 12 && Starts(head, 0x52, 0x49, 0x46, 0x46) && head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50,
            "pdf" => Starts(head, 0x25, 0x50, 0x44, 0x46),
            "docx" or "xlsx" => Starts(head, 0x50, 0x4B, 0x03, 0x04),
            "doc" or "xls" => Starts(head, 0xD0, 0xCF, 0x11, 0xE0),
            _ => false
        };
    }

    // Calls dbo.sp_ticket_files and returns the JSON object it answers with.
    private async Task<JsonElement> CallProc(string action, string userId, string p1, string? p2 = null, string? p3 = null,
                                             string? p5 = null, string? p6 = null, string? p7 = null, CancellationToken ct = default)
    {
        // CHECK_UPLOAD:  p1 ticket, p2 name, p3 size
        // REGISTER_FILE: p1 ticket, p2 name, p3 file id, p5 path, p6 size, p7 sha256
        // GET_FILE_INFO / DELETE_FILE: p1 file id
        await using var conn = new SqlConnection(GetConnectionString());
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("dbo.sp_ticket_files", conn) { CommandType = CommandType.StoredProcedure, CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("@ProcID", action);
        cmd.Parameters.AddWithValue("@parm01", p1);
        cmd.Parameters.AddWithValue("@parm02", p2 ?? "");
        cmd.Parameters.AddWithValue("@parm03", p3 ?? "");
        cmd.Parameters.AddWithValue("@parm04", userId);      // from the verified login token, never from the request body
        cmd.Parameters.AddWithValue("@parm05", p5 ?? "");
        cmd.Parameters.AddWithValue("@parm06", p6 ?? "");
        cmd.Parameters.AddWithValue("@parm07", p7 ?? "");

        var json = (await cmd.ExecuteScalarAsync(ct))?.ToString();
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidOperationException("Empty answer from sp_ticket_files.");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0) root = root[0];
        return root.Clone();
    }

    private static bool IsOk(JsonElement el, out string message)
    {
        message = "Request rejected.";
        if (el.ValueKind != JsonValueKind.Object) return false;
        if (el.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString() ?? message;
        return el.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
    }

    private static string Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private IActionResult Fail(string message) => BadRequest(new { success = false, message });
}