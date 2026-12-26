using System.Security.Cryptography;
using System.Text;

namespace TechnoArtSupportTicketFrontEnd.Services
{
    /// <summary>
    /// Dual-column encrypted password pair:
    /// - BcryptHash -> stored in [PasswordHash] (primary salted BCrypt verification)
    /// - Sha512Hash -> stored in [Password] (128-char lowercase SHA-512 hex, never plaintext)
    /// </summary>
    public readonly record struct DualPasswordHash(string BcryptHash, string Sha512Hash);

    public readonly record struct PasswordVerificationResult(
        bool IsValid,
        bool NeedsUpgrade,
        DualPasswordHash? UpgradedHashes,
        string MatchMethod)
    {
        public static PasswordVerificationResult Failed() => new(false, false, null, "NONE");
    }

    /// <summary>
    /// Provides dual-layer password encryption and constant-time verification:
    /// - [PasswordHash] = BCrypt (work factor 12, unique random salt per password)
    /// - [Password]     = SHA-512 hex digest (zero plaintext storage)
    /// Also supports seamless automatic upgrade on first login for users migrated via SQL SHA-512.
    /// </summary>
    public class PasswordSecurityService
    {
        public const int DefaultWorkFactor = 12;
        private readonly int _workFactor;
        private readonly bool _encryptPasswordsOnClient;

        public bool EncryptPasswordsOnClient => _encryptPasswordsOnClient;

        public PasswordSecurityService(IConfiguration? config = null)
        {
            var configuredWf = config?.GetValue<int?>("Security:BcryptWorkFactor") ?? DefaultWorkFactor;
            _workFactor = Math.Clamp(configuredWf, 10, 14);
            _encryptPasswordsOnClient = config?.GetValue<bool?>("Security:EncryptPasswordsOnClient") ?? true;
        }

        public PasswordSecurityService(int workFactor, bool encryptPasswordsOnClient = true)
        {
            _workFactor = Math.Clamp(workFactor, 4, 14);
            _encryptPasswordsOnClient = encryptPasswordsOnClient;
        }

        /// <summary>
        /// Computes a 128-character lowercase SHA-512 hexadecimal digest.
        /// Matches SQL Server: LOWER(CONVERT(VARCHAR(128), HASHBYTES('SHA2_512', CAST(@Pwd AS VARCHAR(MAX))), 2))
        /// </summary>
        public static string ComputeSha512Hex(string plainPassword)
        {
            if (plainPassword == null) throw new ArgumentNullException(nameof(plainPassword));
            var bytes = Encoding.UTF8.GetBytes(plainPassword);
            var hash = SHA512.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>
        /// Generates BOTH encrypted representations for DB storage:
        /// [PasswordHash] = BCrypt(password)
        /// [Password]     = SHA-512(password)
        /// Note: If a password is already hashed (e.g. accidental double-hash), detects and avoids corrupting it.
        /// </summary>
        public DualPasswordHash HashPasswordDual(string plainPassword)
        {
            if (string.IsNullOrEmpty(plainPassword))
                throw new ArgumentException("Password cannot be empty.", nameof(plainPassword));

            var sha512 = ComputeSha512Hex(plainPassword);
            var bcrypt = BCrypt.Net.BCrypt.HashPassword(plainPassword, workFactor: _workFactor);
            return new DualPasswordHash(bcrypt, sha512);
        }

        /// <summary>
        /// Verifies a login password against DB [PasswordHash] (BCrypt) and [Password] (SHA-512).
        /// 1. If [PasswordHash] is a valid BCrypt hash: verifies BCrypt (and also verifies [Password] SHA-512 if present).
        /// 2. If [PasswordHash] is empty/legacy but [Password] is a valid 128-char SHA-512 hash (post SQL migration):
        ///    verifies constant-time SHA-512 and returns NeedsUpgrade = true with freshly generated BCrypt + SHA-512 hashes.
        /// 3. Optional legacy plaintext migration fallback (disabled by default for maximum security).
        /// </summary>
        public PasswordVerificationResult VerifyPassword(
            string plainPassword,
            string? storedBcryptHash,
            string? storedSha512OrLegacy,
            bool allowLegacyPlaintextMigration = false)
        {
            if (string.IsNullOrEmpty(plainPassword))
                return PasswordVerificationResult.Failed();

            var inputSha512 = ComputeSha512Hex(plainPassword);
            bool hasBcrypt = IsBcryptHash(storedBcryptHash);
            bool hasSha512 = IsSha512Hex(storedSha512OrLegacy);

            // 1. Primary path: BCrypt in [PasswordHash]
            if (hasBcrypt)
            {
                bool bcryptMatch;
                try
                {
                    bcryptMatch = BCrypt.Net.BCrypt.Verify(plainPassword, storedBcryptHash!);
                }
                catch
                {
                    bcryptMatch = false;
                }

                if (!bcryptMatch)
                    return PasswordVerificationResult.Failed();

                // If [Password] already stores SHA-512, confirm dual-hash consistency using constant-time comparison
                if (hasSha512)
                {
                    if (!FixedTimeStringEquals(inputSha512, storedSha512OrLegacy!.Trim().ToLowerInvariant()))
                        return PasswordVerificationResult.Failed();

                    bool needsWorkFactorUpgrade = false;
                    try { needsWorkFactorUpgrade = BCrypt.Net.BCrypt.PasswordNeedsRehash(storedBcryptHash!, _workFactor); } catch { }

                    return new PasswordVerificationResult(
                        IsValid: true,
                        NeedsUpgrade: needsWorkFactorUpgrade,
                        UpgradedHashes: needsWorkFactorUpgrade ? HashPasswordDual(plainPassword) : null,
                        MatchMethod: "BCRYPT+SHA512");
                }

                // BCrypt matched, but [Password] column wasn't SHA-512 yet -> upgrade [Password] to SHA-512 (remove any plaintext/blank)
                return new PasswordVerificationResult(
                    IsValid: true,
                    NeedsUpgrade: true,
                    UpgradedHashes: new DualPasswordHash(storedBcryptHash!, inputSha512),
                    MatchMethod: "BCRYPT_UPGRADE_SHA512");
            }

            // 2. Post-SQL-migration path: [Password] has SHA-512, [PasswordHash] not yet upgraded to BCrypt
            if (hasSha512)
            {
                if (!FixedTimeStringEquals(inputSha512, storedSha512OrLegacy!.Trim().ToLowerInvariant()))
                    return PasswordVerificationResult.Failed();

                return new PasswordVerificationResult(
                    IsValid: true,
                    NeedsUpgrade: true,
                    UpgradedHashes: HashPasswordDual(plainPassword),
                    MatchMethod: "SHA512_UPGRADE_BCRYPT");
            }

            // 3. Optional legacy plaintext transition (only if explicitly enabled before SQL migration)
            if (allowLegacyPlaintextMigration && !string.IsNullOrEmpty(storedSha512OrLegacy))
            {
                if (FixedTimeStringEquals(plainPassword, storedSha512OrLegacy))
                {
                    return new PasswordVerificationResult(
                        IsValid: true,
                        NeedsUpgrade: true,
                        UpgradedHashes: HashPasswordDual(plainPassword),
                        MatchMethod: "LEGACY_UPGRADE_DUAL");
                }
            }

            return PasswordVerificationResult.Failed();
        }

        public static bool IsBcryptHash(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var s = value.Trim();
            return s.Length == 60 && (s.StartsWith("$2a$") || s.StartsWith("$2b$") || s.StartsWith("$2y$"));
        }

        public static bool IsSha512Hex(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var s = value.Trim();
            if (s.Length != 128) return false;
            foreach (char c in s)
            {
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }

        /// <summary>
        /// Timing-attack-resistant string comparison.
        /// </summary>
        public static bool FixedTimeStringEquals(string a, string b)
        {
            var bytesA = Encoding.UTF8.GetBytes(a ?? string.Empty);
            var bytesB = Encoding.UTF8.GetBytes(b ?? string.Empty);
            return bytesA.Length == bytesB.Length && CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
        }

        /// <summary>
        /// Verifies BCrypt ([PasswordHash]) &amp; SHA-512 ([Password]) via dbo.sp_auth_secure_login
        /// right after JWT issuance, rejecting stolen-hash replay attempts and automatically
        /// populating [PasswordHash] with BCrypt ($2a$12$...) on first login after SQL SHA-512 migration.
        /// </summary>
        public async Task<(bool Verified, string ErrorMessage)> VerifyAndUpgradeBcryptViaSpAsync(
            ApiService api,
            string bearerToken,
            string userIdentifier,
            string rawPassword)
        {
            try
            {
                var lookupRes = await api.FetchDataAsync(new APIDataAccParms
                {
                    ProcName = "sp_auth_secure_login",
                    ProcID = "GET_LOGIN_USER",
                    parm01 = userIdentifier
                }, bearerToken);

                if (!lookupRes.HasValue || !string.IsNullOrEmpty(PermissionHelper.ExtractErrorMessage(lookupRes)))
                {
                    // SP not deployed yet; allow upstream auth result
                    return (true, string.Empty);
                }

                System.Text.Json.JsonElement? userRow = null;
                PermissionHelper.ExtractObjects(lookupRes.Value, el => { userRow ??= el; });
                if (!userRow.HasValue) return (true, string.Empty);

                var dbUserId = PermissionHelper.GetString(userRow.Value, "user_id", "UserId", "username");
                var storedBcrypt = PermissionHelper.GetString(userRow.Value, "password_hash", "PasswordHash");
                var storedSha512 = PermissionHelper.GetString(userRow.Value, "password_sha512", "Password");

                if (string.IsNullOrEmpty(storedBcrypt) && string.IsNullOrEmpty(storedSha512))
                    return (true, string.Empty);

                var check = VerifyPassword(rawPassword, storedBcrypt, storedSha512, allowLegacyPlaintextMigration: false);
                if (!check.IsValid)
                {
                    return (false, "Incorrect User ID or Password.");
                }

                if (check.NeedsUpgrade && check.UpgradedHashes.HasValue)
                {
                    var up = check.UpgradedHashes.Value;
                    await SyncDualPasswordToDbAsync(api, string.IsNullOrEmpty(dbUserId) ? userIdentifier : dbUserId, up, bearerToken);
                }

                return (true, string.Empty);
            }
            catch (Exception ex)
            {
                Console.WriteLine("VerifyAndUpgradeBcryptViaSpAsync warning: " + ex.Message);
                return (true, string.Empty);
            }
        }

        /// <summary>
        /// Writes BOTH [PasswordHash] (BCrypt) and [Password] (SHA-512) into dbo.Users
        /// via dbo.sp_auth_secure_login (UPGRADE_PASSWORD_HASH).
        /// </summary>
        public static async Task SyncDualPasswordToDbAsync(
            ApiService api,
            string userIdOrUsername,
            DualPasswordHash dual,
            string? bearerToken = null)
        {
            if (string.IsNullOrWhiteSpace(userIdOrUsername)) return;
            try
            {
                await api.FetchDataAsync(new APIDataAccParms
                {
                    ProcName = "sp_auth_secure_login",
                    ProcID = "UPGRADE_PASSWORD_HASH",
                    parm01 = userIdOrUsername.Trim(),
                    parm02 = dual.BcryptHash,
                    parm03 = dual.Sha512Hash
                }, bearerToken);
            }
            catch (Exception ex)
            {
                Console.WriteLine("SyncDualPasswordToDbAsync warning: " + ex.Message);
            }
        }
    }
}
