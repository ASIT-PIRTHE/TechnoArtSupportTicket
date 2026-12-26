/* ============================================================================
   DROP-IN REFERENCE CONTROLLER FOR YOUR BACKEND API (port 5116 / api/auth/login)
   ----------------------------------------------------------------------------
   Dependencies to install in your Backend API project:
     dotnet add package BCrypt.Net-Next
     dotnet add package Microsoft.Data.SqlClient
     dotnet add package System.IdentityModel.Tokens.Jwt

   Also copy Services/PasswordSecurityService.cs from TechnoArtSupportTicketFrontEnd
   into your Backend API project (adjusting the namespace to match).
   ============================================================================ */

using System.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using TechnoArtSupportTicketFrontEnd.Services;

namespace BackendAuthReference.Controllers
{
    [ApiController]
    [Route("api/auth")]
    public class AuthController : ControllerBase
    {
        private readonly IConfiguration _config;
        private readonly PasswordSecurityService _passwordSecurity;

        public AuthController(IConfiguration config, PasswordSecurityService passwordSecurity)
        {
            _config = config;
            _passwordSecurity = passwordSecurity;
        }

        public class LoginRequest
        {
            public string? UserId { get; set; }
            public string? Username { get; set; }
            public string? Email { get; set; }
            public string Password { get; set; } = string.Empty;
            public string? PasswordSha512 { get; set; }
        }

        public class ChangePasswordRequest
        {
            public string CurrentPassword { get; set; } = string.Empty;
            public string NewPassword { get; set; } = string.Empty;
        }

        /// <summary>
        /// Secure Login Endpoint:
        /// 1. Looks up user without comparing passwords in SQL.
        /// 2. Enforces DB account active status & brute-force lockout window.
        /// 3. Verifies password against [PasswordHash] (BCrypt) and [Password] (SHA-512) using constant-time checks.
        /// 4. Seamlessly auto-upgrades [PasswordHash] to BCrypt on first login after SQL SHA-512 migration.
        /// 5. Issues signed HS256 JWT containing user, role, tenant, and assigned branch claims.
        /// </summary>
        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            var identifier = (request?.Username ?? request?.UserId ?? request?.Email)?.Trim();
            if (request == null || string.IsNullOrWhiteSpace(identifier) || string.IsNullOrWhiteSpace(request.Password))
            {
                return BadRequest(new { success = false, message = "User ID and password are required." });
            }

            var connStr = _config.GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("Missing ConnectionStrings:DefaultConnection");

            await using var conn = new SqlConnection(connStr);
            await conn.OpenAsync();

            // 1. Fetch user record & encrypted password columns
            string? dbUserId = null, dbUsername = null, dbEmail = null, dbFullName = null, dbRole = null;
            string? dbTenantId = null, dbBranchId = null, dbBranchName = null;
            string? dbPasswordHash = null, dbPasswordSha512 = null;
            bool dbIsActive = false;
            DateTime? dbLockoutEndUtc = null;

            await using (var cmd = new SqlCommand("dbo.sp_auth_secure_login", conn) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddWithValue("@ProcID", "GET_LOGIN_USER");
                cmd.Parameters.AddWithValue("@parm01", identifier);

                await using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    dbUserId = reader["user_id"]?.ToString();
                    dbUsername = reader["username"]?.ToString();
                    dbEmail = reader["email"]?.ToString();
                    dbFullName = reader["full_name"]?.ToString();
                    dbRole = reader["role"]?.ToString();
                    dbTenantId = reader["tenant_id"]?.ToString();
                    dbBranchId = reader["branch_id"]?.ToString();
                    dbBranchName = reader["branch_name"]?.ToString();
                    dbIsActive = reader["is_active"] != DBNull.Value && Convert.ToBoolean(reader["is_active"]);
                    dbPasswordHash = reader["password_hash"]?.ToString();
                    dbPasswordSha512 = reader["password_sha512"]?.ToString();
                    dbLockoutEndUtc = reader["lockout_end_utc"] == DBNull.Value
                        ? null
                        : Convert.ToDateTime(reader["lockout_end_utc"]);
                }
            }

            // Generic 401 prevents username enumeration
            if (string.IsNullOrEmpty(dbUserId))
            {
                // Dummy BCrypt work to equalize timing against timing attacks
                _ = PasswordSecurityService.ComputeSha512Hex(request.Password);
                return Unauthorized(new { success = false, message = "Invalid credentials." });
            }

            if (!dbIsActive)
            {
                return Unauthorized(new { success = false, message = "Your account is inactive. Please contact your administrator." });
            }

            if (dbLockoutEndUtc.HasValue && dbLockoutEndUtc.Value > DateTime.UtcNow)
            {
                var mins = Math.Max(1, (int)Math.Ceiling((dbLockoutEndUtc.Value - DateTime.UtcNow).TotalMinutes));
                return StatusCode(429, new
                {
                    success = false,
                    message = $"Account temporarily locked due to repeated failed attempts. Try again in {mins} minute(s)."
                });
            }

            // 2. Verify BCrypt ([PasswordHash]) & SHA-512 ([Password])
            var verification = _passwordSecurity.VerifyPassword(
                plainPassword: request.Password,
                storedBcryptHash: dbPasswordHash,
                storedSha512OrLegacy: dbPasswordSha512,
                allowLegacyPlaintextMigration: false);

            if (!verification.IsValid)
            {
                await ExecuteAuthSpAsync(conn, "RECORD_FAILED_LOGIN", dbUserId, null, null);
                return Unauthorized(new { success = false, message = "Invalid credentials." });
            }

            // 3. Reset failed login counter & transparently upgrade hashes if needed
            await ExecuteAuthSpAsync(conn, "RESET_FAILED_LOGIN", dbUserId, null, null);

            if (verification.NeedsUpgrade && verification.UpgradedHashes.HasValue)
            {
                var upgraded = verification.UpgradedHashes.Value;
                await ExecuteAuthSpAsync(conn, "UPGRADE_PASSWORD_HASH", dbUserId, upgraded.BcryptHash, upgraded.Sha512Hash);
            }

            // 4. Issue signed JWT with branch & tenant claims
            var token = GenerateJwtToken(
                dbUserId,
                dbUsername ?? identifier,
                dbFullName ?? dbUsername ?? identifier,
                dbEmail ?? "",
                dbRole ?? "TeamMember",
                dbTenantId ?? "",
                dbBranchId ?? "",
                dbBranchName ?? "");

            return Ok(new
            {
                success = true,
                tokenres = token,
                token = token,
                user = new
                {
                    user_id = dbUserId,
                    username = dbUsername,
                    full_name = dbFullName,
                    role = dbRole,
                    tenant_id = dbTenantId,
                    branch_id = dbBranchId,
                    branch_name = dbBranchName
                }
            });
        }

        [HttpPost("change-password")]
        [Authorize]
        public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.CurrentPassword) || string.IsNullOrWhiteSpace(request.NewPassword))
                return BadRequest(new { success = false, message = "Current password and new password are required." });

            if (request.NewPassword.Length < 6)
                return BadRequest(new { success = false, message = "New password must be at least 6 characters long." });

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("nameid");
            if (string.IsNullOrEmpty(userId))
                return Unauthorized(new { success = false, message = "Invalid session." });

            var connStr = _config.GetConnectionString("DefaultConnection")!;
            await using var conn = new SqlConnection(connStr);
            await conn.OpenAsync();

            string? dbPasswordHash = null, dbPasswordSha512 = null;
            await using (var cmd = new SqlCommand("dbo.sp_auth_secure_login", conn) { CommandType = CommandType.StoredProcedure })
            {
                cmd.Parameters.AddWithValue("@ProcID", "GET_LOGIN_USER");
                cmd.Parameters.AddWithValue("@parm01", userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    dbPasswordHash = reader["password_hash"]?.ToString();
                    dbPasswordSha512 = reader["password_sha512"]?.ToString();
                }
            }

            var check = _passwordSecurity.VerifyPassword(request.CurrentPassword, dbPasswordHash, dbPasswordSha512);
            if (!check.IsValid)
                return Unauthorized(new { success = false, message = "Current password is incorrect." });

            var newHashes = _passwordSecurity.HashPasswordDual(request.NewPassword);
            await ExecuteAuthSpAsync(conn, "UPGRADE_PASSWORD_HASH", userId, newHashes.BcryptHash, newHashes.Sha512Hash);

            return Ok(new { success = true, message = "Password updated securely." });
        }

        private static async Task ExecuteAuthSpAsync(SqlConnection conn, string procId, string parm01, string? parm02, string? parm03)
        {
            await using var cmd = new SqlCommand("dbo.sp_auth_secure_login", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@ProcID", procId);
            cmd.Parameters.AddWithValue("@parm01", parm01);
            if (parm02 != null) cmd.Parameters.AddWithValue("@parm02", parm02);
            if (parm03 != null) cmd.Parameters.AddWithValue("@parm03", parm03);
            await cmd.ExecuteNonQueryAsync();
        }

        private string GenerateJwtToken(
            string userId,
            string username,
            string fullName,
            string email,
            string role,
            string tenantId,
            string branchId,
            string branchName)
        {
            var jwtKey = _config["Jwt:Key"] ?? throw new InvalidOperationException("Missing Jwt:Key in appsettings.json");
            var jwtIssuer = _config["Jwt:Issuer"] ?? "TechnoArtSupportAPI";
            var jwtAudience = _config["Jwt:Audience"] ?? "TechnoArtSupportFrontEnd";
            var expireMinutes = _config.GetValue<int?>("Jwt:ExpireMinutes") ?? 480;

            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId),
                new("nameid", userId),
                new(ClaimTypes.Name, username),
                new("unique_name", username),
                new("FullName", fullName),
                new(ClaimTypes.Email, email),
                new(ClaimTypes.Role, role),
                new("role", role),
                new("TenantId", tenantId),
                new("tenant_id", tenantId),
                new("branch_id", branchId),
                new("branch_name", branchName),
                new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
            };

            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));
            var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

            var token = new JwtSecurityToken(
                issuer: jwtIssuer,
                audience: jwtAudience,
                claims: claims,
                expires: DateTime.UtcNow.AddMinutes(expireMinutes),
                signingCredentials: creds);

            return new JwtSecurityTokenHandler().WriteToken(token);
        }
    }
}
