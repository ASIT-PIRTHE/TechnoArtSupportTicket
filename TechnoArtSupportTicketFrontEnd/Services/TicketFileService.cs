// ============================================================================
//  TicketFileService.cs
//  Put it in the FRONT-END project (TechnoArtSupportTicketFrontEnd), folder Services.
//
//  Why it lives here
//    The front end is a Blazor Server app, so it runs on a server that has a disk. The only
//    thing it cannot do is talk to SQL directly, so it uses ApiService.FetchDataAsync, exactly
//    like every other page and like MobileApiController. No extra API project, no second
//    connection string, no CORS, and the login token is handled by ApiService as usual.
//
//  What it does
//    UploadAsync : database says "may this user add this file?"  ->  file is written to the
//                  storage folder  ->  database records the relative path + details.
//    OpenAsync   : database says "may this user see this file?"  ->  returns the file to read.
//    DeleteAsync : database removes the row  ->  the file is removed from the folder.
//
//  Setup
//    1. Program.cs:           builder.Services.AddScoped<TicketFileService>();
//    2. appsettings.json:     "TicketFiles": { "RootPath": "D:\\SupportHubFiles" }
//                             (Linux: "/var/supporthub/files")
//       The folder must exist, must NOT be inside wwwroot, and the app's account needs
//       read + write on it.
//    3. Delete the old UploadTicketFileAsync / FileUploadResult block from ApiService
//       (it is no longer used).
// ============================================================================
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components.Authorization;

namespace TechnoArtSupportTicketFrontEnd.Services
{
    public record FileUploadResult(bool Success, string Message, bool Duplicate = false);
    public record StoredFile(string FileId, string FileName, string ContentType, long Size, string FullPath);

    public class TicketFileService
    {
        private const long MaxFileBytes = 5L * 1024 * 1024;   // keep equal to the limit in sp_ticket_files
        private static readonly Regex TicketNumberRx = new(@"^[A-Za-z0-9_-]{1,50}$", RegexOptions.Compiled);
        private static readonly Regex GuidRx = new(@"^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);

        private readonly ApiService _api;
        private readonly IConfiguration _config;
        private readonly AuthenticationStateProvider _auth;
        private readonly ILogger<TicketFileService> _log;

        public TicketFileService(ApiService api, IConfiguration config, AuthenticationStateProvider auth, ILogger<TicketFileService> log)
        {
            _api = api;
            _config = config;
            _auth = auth;
            _log = log;
        }

        // ------------------------------------------------------------------ upload
        public async Task<FileUploadResult> UploadAsync(string ticketNumber, string fileName, long declaredSize, Stream content, CancellationToken ct = default)
        {
            string? fullPath = null;
            try
            {
                var userId = await GetUserIdAsync();
                if (string.IsNullOrEmpty(userId))
                    return new(false, "Your session has expired. Please sign in again.");

                if (string.IsNullOrWhiteSpace(ticketNumber) || !TicketNumberRx.IsMatch(ticketNumber))
                    return new(false, "Invalid ticket number.");
                if (declaredSize <= 0) return new(false, "The file is empty.");
                if (declaredSize > MaxFileBytes) return new(false, "The file is larger than 5 MB.");

                if (!TryGetRoot(out var root, out var rootError))
                    return new(false, rootError);

                // 1. database: access, file type, size, per-ticket limits, duplicates
                var check = await CallAsync("CHECK_UPLOAD", userId, ticketNumber, fileName, declaredSize.ToString());
                if (!check.Ok) return new(false, check.Message);

                if (check.Json.TryGetProperty("duplicate", out var dup) && dup.ValueKind == JsonValueKind.True)
                    return new(true, "This file is already attached.", true);

                var fileId = Str(check.Json, "file_id");
                var ext = Str(check.Json, "extension");
                if (!GuidRx.IsMatch(fileId) || string.IsNullOrEmpty(ext))
                    return new(false, "The database did not return a file id. Is the latest sp_ticket_files.sql installed?");

                // 2. write the file. The name on disk is generated here; nothing typed by the user is used in the path.
                var now = DateTime.UtcNow;
                var relative = $"{now:yyyy}/{now:MM}/{ticketNumber}/{fileId.ToLowerInvariant()}.{ext}";
                fullPath = ResolveInsideRoot(root, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

                long written = 0;
                var head = new byte[12];
                var headLen = 0;
                string sha256;
                using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    await using var dst = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await content.ReadAsync(buffer, ct)) > 0)
                    {
                        if (headLen < head.Length)
                        {
                            var take = Math.Min(head.Length - headLen, read);
                            Array.Copy(buffer, 0, head, headLen, take);
                            headLen += take;
                        }
                        written += read;
                        if (written > MaxFileBytes) throw new InvalidDataException("The file is larger than 5 MB.");
                        hasher.AppendData(buffer, 0, read);
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    sha256 = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                }

                if (written == 0) { TryDelete(fullPath); return new(false, "The file is empty."); }

                // 3. the content must really be what the extension says (a renamed .exe is refused)
                if (!SignatureMatches(head, headLen, ext))
                {
                    TryDelete(fullPath);
                    return new(false, $"The file content does not match its type (.{ext}). Please attach the original file.");
                }

                // 4. database: record the relative path + details. If it says no, remove the file again.
                var reg = await CallAsync("REGISTER_FILE", userId, ticketNumber, fileName, fileId, relative, written.ToString(), sha256);
                if (!reg.Ok)
                {
                    TryDelete(fullPath);
                    return new(false, reg.Message);
                }
                return new(true, "File uploaded.");
            }
            catch (InvalidDataException ex)
            {
                if (fullPath != null) TryDelete(fullPath);
                return new(false, ex.Message);
            }
            catch (Exception ex)
            {
                if (fullPath != null) TryDelete(fullPath);
                _log.LogError(ex, "Ticket file upload failed for ticket {Ticket}, file {File}", ticketNumber, fileName);
                Console.WriteLine($"[TicketFileService] Upload failed: {ex}");
                return new(false, "The file could not be saved on the server. Please tell support (see the server log for details).");
            }
        }

        // ---------------------------------------------------- open (for the ticket page later)
        public async Task<StoredFile?> OpenAsync(string fileId)
        {
            var userId = await GetUserIdAsync();
            if (string.IsNullOrEmpty(userId) || !GuidRx.IsMatch(fileId)) return null;
            if (!TryGetRoot(out var root, out _)) return null;

            var info = await CallAsync("GET_FILE_INFO", userId, fileId);
            if (!info.Ok) return null;   // same answer for "no such file" and "not allowed"

            var full = ResolveInsideRoot(root, Str(info.Json, "stored_path"));
            if (!File.Exists(full))
            {
                _log.LogError("Ticket file {FileId} is in the database but missing on disk: {Path}", fileId, full);
                return null;
            }
            long size = info.Json.TryGetProperty("file_size", out var sz) && sz.TryGetInt64(out var l) ? l : new FileInfo(full).Length;
            return new StoredFile(fileId, Str(info.Json, "file_name"), Str(info.Json, "content_type"), size, full);
        }

        // ----------------------------------------------------------------- delete
        public async Task<FileUploadResult> DeleteAsync(string fileId)
        {
            var userId = await GetUserIdAsync();
            if (string.IsNullOrEmpty(userId)) return new(false, "Your session has expired. Please sign in again.");
            if (!GuidRx.IsMatch(fileId)) return new(false, "Invalid file id.");

            var res = await CallAsync("DELETE_FILE", userId, fileId);
            if (!res.Ok) return new(false, res.Message);

            // the row is gone; remove the file too (a leftover file is harmless, a leftover row is not)
            try
            {
                var stored = Str(res.Json, "stored_path");
                if (!string.IsNullOrEmpty(stored) && TryGetRoot(out var root, out _))
                    TryDelete(ResolveInsideRoot(root, stored));
            }
            catch (Exception ex) { _log.LogWarning(ex, "Could not delete ticket file from disk"); }

            return new(true, "File deleted.");
        }

        // ================================================================= helpers

        private async Task<string> GetUserIdAsync()
        {
            var user = (await _auth.GetAuthenticationStateAsync()).User;
            if (user.Identity?.IsAuthenticated != true) return "";
            // same lookup order the pages use
            return user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? user.FindFirst("id")?.Value
                ?? user.FindFirst("userId")?.Value
                ?? user.FindFirst("nameid")?.Value
                ?? user.FindFirst(ClaimTypes.Name)?.Value
                ?? user.Identity?.Name
                ?? "";
        }

        private bool TryGetRoot(out string root, out string error)
        {
            error = "";
            root = "";
            var configured = _config["TicketFiles:RootPath"];
            if (string.IsNullOrWhiteSpace(configured))
            {
                error = "File storage is not set up on the server (TicketFiles:RootPath is missing in appsettings.json).";
                return false;
            }
            root = Path.GetFullPath(configured);
            if (!Directory.Exists(root))
            {
                try { Directory.CreateDirectory(root); }
                catch
                {
                    error = "The file storage folder does not exist and could not be created. Please tell support.";
                    return false;
                }
            }
            return true;
        }

        // Never trust a path: resolve it and make sure it is still inside the storage root.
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
            try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
        }

        private static bool SignatureMatches(byte[] head, int n, string ext)
        {
            if (ext is "txt" or "csv" or "log") return true;   // plain text has no signature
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

        private readonly record struct ProcResult(bool Ok, JsonElement Json, string Message);

        // Calls dbo.sp_ticket_files through the same channel every page uses.
        private async Task<ProcResult> CallAsync(string action, string userId, string p1, string p2 = "", string p3 = "",
                                                 string p5 = "", string p6 = "", string p7 = "")
        {
            // CHECK_UPLOAD:  p1 ticket, p2 name, p3 size
            // REGISTER_FILE: p1 ticket, p2 name, p3 file id, p5 path, p6 size, p7 sha256
            // GET_FILE_INFO / DELETE_FILE: p1 file id
            var res = await _api.FetchDataAsync(new APIDataAccParms
            {
                ProcName = "sp_ticket_files",
                ProcID = action,
                parm01 = p1,
                parm02 = p2,
                parm03 = p3,
                parm04 = userId,
                parm05 = p5,
                parm06 = p6,
                parm07 = p7
            });

            if (!res.HasValue)
                return new(false, default, "No answer from the data service. Check that sp_ticket_files exists in the database and the API is reachable.");

            var v = res.Value;
            if (v.ValueKind == JsonValueKind.Array)
            {
                if (v.GetArrayLength() == 0)
                    return new(false, default, "Empty answer from the data service. Is sp_ticket_files installed?");
                v = v[0];
            }
            if (v.ValueKind != JsonValueKind.Object)
                return new(false, default, "Unexpected answer from the data service.");

            var ok = v.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            if (ok) return new(true, v, "OK");

            // ApiService turns HTTP errors into { success:false, error:"..." }; the procedure answers { success:false, message:"..." }
            var msg = Str(v, "message");
            if (string.IsNullOrEmpty(msg)) msg = Str(v, "error");
            if (string.IsNullOrEmpty(msg)) msg = "The request was rejected.";
            return new(false, v, msg);
        }

        private static string Str(JsonElement el, string name) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }
}


