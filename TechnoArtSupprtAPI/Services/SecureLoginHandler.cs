using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace TechnoArtSupprtAPI.Services
{
    /// <summary>
    /// Handles /api/auth/login securely on MSSQL:
    /// 1. Looks up user via dbo.sp_auth_secure_login (GET_LOGIN_USER) against dbo.Users.
    /// 2. Enforces IsActive &amp; DB brute-force LockoutEndUtc.
    /// 3. Verifies BCrypt ([PasswordHash]) &amp; SHA-512 ([Password]) via PasswordSecurityHelper.
    /// 4. Automatically upgrades NULL/legacy [PasswordHash] to BCrypt ($2a$12$...) on first login!
    /// 5. Falls back gracefully to auth.users (GET_USER_LOGIN) if the user only exists in auth.users.
    /// </summary>
    public static class SecureLoginHandler
    {
        private static async Task<SqlConnection?> TryOpenMssqlAsync(IConfiguration config)
        {
            var dbType = config.GetValue<string>("DatabaseType") ?? "PostgreSQL";
            if (!dbType.Equals("MSSQL", StringComparison.OrdinalIgnoreCase))
                return null;

            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(DbInitHelper.ResolvedMssqlConnectionString))
                candidates.Add(DbInitHelper.ResolvedMssqlConnectionString);

            var primary = config.GetConnectionString("MssqlConnStr");
            if (!string.IsNullOrWhiteSpace(primary) && !candidates.Contains(primary))
                candidates.Add(primary);

            var sa = config.GetConnectionString("MssqlConnStr_sa");
            if (!string.IsNullOrWhiteSpace(sa) && !candidates.Contains(sa))
                candidates.Add(sa);

            foreach (var cs in candidates)
            {
                try
                {
                    var conn = new SqlConnection(cs);
                    await conn.OpenAsync();
                    DbInitHelper.ResolvedMssqlConnectionString = cs;
                    return conn;
                }
                catch { }
            }
            return null;
        }

        public static async Task<IResult> HandleLoginAsync(LoginRequest req, ProcessAccessAPI api, IConfiguration config)
        {
            try
            {
                var identifier = (req?.UserId ?? string.Empty).Trim();
                var rawPassword = req?.Password ?? string.Empty;

                if (string.IsNullOrWhiteSpace(identifier) || string.IsNullOrWhiteSpace(rawPassword))
                {
                    return Results.Json(new { success = false, error = "User ID and password are required." }, statusCode: 400);
                }

                // =========================================================================
                // 1. PRIMARY SECURE PATH: dbo.Users via dbo.sp_auth_secure_login (BCrypt + SHA-512)
                // =========================================================================
                await using (var conn = await TryOpenMssqlAsync(config))
                {
                    if (conn != null)
                    {
                        try
                        {
                            string? dbUserId = null, dbUsername = null, dbFullName = null, dbRole = null;
                            string? dbTenantId = null, dbBranchId = null, dbBranchName = null;
                            string? dbPasswordHash = null, dbPasswordSha512 = null;
                            bool dbIsActive = false;
                            DateTime? dbLockoutEndUtc = null;

                            await using (var cmd = new SqlCommand("dbo.sp_auth_secure_login", conn) { CommandType = CommandType.StoredProcedure })
                            {
                                cmd.Parameters.AddWithValue("@ProcID", "GET_LOGIN_USER");
                                cmd.Parameters.AddWithValue("@parm01", identifier);

                                await using var rdr = await cmd.ExecuteReaderAsync();
                                if (await rdr.ReadAsync())
                                {
                                    dbUserId = rdr["user_id"]?.ToString();
                                    dbUsername = rdr["username"]?.ToString();
                                    dbFullName = rdr["full_name"]?.ToString();
                                    dbRole = rdr["role"]?.ToString();
                                    dbTenantId = rdr["tenant_id"]?.ToString();
                                    dbBranchId = rdr["branch_id"]?.ToString();
                                    dbBranchName = rdr["branch_name"]?.ToString();
                                    dbIsActive = rdr["is_active"] != DBNull.Value && Convert.ToBoolean(rdr["is_active"]);
                                    dbPasswordHash = rdr["password_hash"]?.ToString();
                                    dbPasswordSha512 = rdr["password_sha512"]?.ToString();
                                    dbLockoutEndUtc = rdr["lockout_end_utc"] == DBNull.Value
                                        ? null
                                        : Convert.ToDateTime(rdr["lockout_end_utc"]);
                                }
                            }

                            if (!string.IsNullOrEmpty(dbUserId))
                            {
                                if (!dbIsActive)
                                {
                                    return Results.Json(new { success = false, error = "Account is inactive. Please contact your administrator." }, statusCode: 401);
                                }

                                if (dbLockoutEndUtc.HasValue && dbLockoutEndUtc.Value > DateTime.UtcNow)
                                {
                                    var mins = Math.Max(1, (int)Math.Ceiling((dbLockoutEndUtc.Value - DateTime.UtcNow).TotalMinutes));
                                    return Results.Json(new { success = false, error = $"Account temporarily locked. Try again in {mins} minute(s)." }, statusCode: 429);
                                }

                                var check = PasswordSecurityHelper.Verify(rawPassword, dbPasswordHash, dbPasswordSha512);
                                if (!check.IsValid)
                                {
                                    await ExecAuthSpAsync(conn, "RECORD_FAILED_LOGIN", dbUserId, null, null);
                                    return Results.Json(new { success = false, error = "Invalid username or password." }, statusCode: 401);
                                }

                                await ExecAuthSpAsync(conn, "RESET_FAILED_LOGIN", dbUserId, null, null);

                                // Automatically populate [PasswordHash] with BCrypt ($2a$12$...) & [Password] with SHA-512!
                                if (check.NeedsUpgrade && check.UpgradedHashes.HasValue)
                                {
                                    var up = check.UpgradedHashes.Value;
                                    await ExecAuthSpAsync(conn, "UPGRADE_PASSWORD_HASH", dbUserId, up.BcryptHash, up.Sha512Hash);
                                }

                                if (!string.IsNullOrEmpty(req?.FcmToken))
                                {
                                    try
                                    {
                                        await api.GetApiResultAsync(new APIDataAccParms
                                        {
                                            ProcID = "REGISTER_FCM_TOKEN",
                                            parm08 = dbUserId,
                                            parm01 = req.FcmToken
                                        }, false);
                                    }
                                    catch { }
                                }

                                var effectiveRole = string.IsNullOrWhiteSpace(dbRole) ? "ClientUser" : dbRole;
                                var effectiveUsername = string.IsNullOrWhiteSpace(dbUsername) ? identifier : dbUsername;
                                var token = ApiConst.CreateTokenForDbUser(dbUserId, effectiveUsername, effectiveRole, dbTenantId ?? "");

                                return Results.Ok(new
                                {
                                    tokenres = token.tokenstr,
                                    token = token.tokenstr,
                                    role = effectiveRole,
                                    username = effectiveUsername,
                                    full_name = dbFullName ?? effectiveUsername,
                                    userId = dbUserId,
                                    tenantId = dbTenantId ?? "",
                                    branch_id = dbBranchId ?? "",
                                    branch_name = dbBranchName ?? ""
                                });
                            }
                        }
                        catch (Exception spEx)
                        {
                            Console.WriteLine("SecureLoginHandler dbo.sp_auth_secure_login note: " + spEx.Message);
                        }
                    }
                }

                // =========================================================================
                // 2. FALLBACK PATH: auth.users / Legacy GET_USER_LOGIN (raw or SHA-512)
                // =========================================================================
                var sha512 = PasswordSecurityHelper.ComputeSha512Hex(rawPassword);
                foreach (var candidatePwd in new[] { rawPassword, sha512 })
                {
                    var payload = new APIDataAccParms
                    {
                        ProcID = "GET_USER_LOGIN",
                        parm01 = identifier,
                        parm02 = candidatePwd
                    };
                    var dbRes = await api.GetApiResultAsync(payload, false);
                    string jsonResult = dbRes is string s ? s : JsonSerializer.Serialize(dbRes);

                    using var jsonDoc = JsonDocument.Parse(jsonResult);
                    var root = jsonDoc.RootElement;
                    if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                        root = root[0];

                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("success", out var successElement) && successElement.ValueKind == JsonValueKind.True)
                    {
                        var role = root.TryGetProperty("role", out var rp) ? rp.GetString() ?? "ClientUser" : "ClientUser";
                        var username = root.TryGetProperty("username", out var up) ? up.GetString() ?? identifier : identifier;
                        var userId = root.TryGetProperty("user_id", out var uid) ? uid.GetString() ?? "" : "";
                        var tenantId = root.TryGetProperty("tenant_id", out var tid) ? tid.GetString() ?? "" : "";

                        if (!string.IsNullOrEmpty(req?.FcmToken) && !string.IsNullOrEmpty(userId))
                        {
                            try
                            {
                                await api.GetApiResultAsync(new APIDataAccParms
                                {
                                    ProcID = "REGISTER_FCM_TOKEN",
                                    parm08 = userId,
                                    parm01 = req.FcmToken
                                }, false);
                            }
                            catch { }
                        }

                        var token = ApiConst.CreateTokenForDbUser(userId, username ?? "", role, tenantId);
                        return Results.Ok(new { tokenres = token.tokenstr, token = token.tokenstr, role = role, username = username, userId = userId, tenantId = tenantId });
                    }
                }

                return Results.Json(new { success = false, error = "Invalid username or password." }, statusCode: 401);
            }
            catch (Exception ex)
            {
                Console.WriteLine("SecureLoginHandler error: " + ex.Message);
                return Results.Problem("Authentication service error.", statusCode: 500);
            }
        }

        private static async Task ExecAuthSpAsync(SqlConnection conn, string procId, string parm01, string? parm02, string? parm03)
        {
            await using var cmd = new SqlCommand("dbo.sp_auth_secure_login", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@ProcID", procId);
            cmd.Parameters.AddWithValue("@parm01", parm01);
            if (parm02 != null) cmd.Parameters.AddWithValue("@parm02", parm02);
            if (parm03 != null) cmd.Parameters.AddWithValue("@parm03", parm03);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
