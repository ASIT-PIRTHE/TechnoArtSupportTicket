using System.Security.Cryptography;
using System.Text;

namespace TechnoArtSupprtAPI.Services
{
    public readonly record struct DualHashResult(string BcryptHash, string Sha512Hash);

    public readonly record struct VerifyHashResult(
        bool IsValid,
        bool NeedsUpgrade,
        DualHashResult? UpgradedHashes,
        string Method)
    {
        public static VerifyHashResult Failed() => new(false, false, null, "NONE");
    }

    /// <summary>
    /// Server-side dual-hash password verification &amp; automatic BCrypt upgrade helper:
    /// - [PasswordHash] = BCrypt ($2a$12$..., salted primary verification)
    /// - [Password]     = SHA-512 (128-char lowercase hex, zero plaintext)
    /// </summary>
    public static class PasswordSecurityHelper
    {
        public const int WorkFactor = 12;

        public static string ComputeSha512Hex(string plainPassword)
        {
            var bytes = Encoding.UTF8.GetBytes(plainPassword ?? string.Empty);
            var hash = SHA512.HashData(bytes);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static DualHashResult HashDual(string plainPassword)
        {
            return new DualHashResult(
                BcryptHash: BCrypt.Net.BCrypt.HashPassword(plainPassword, workFactor: WorkFactor),
                Sha512Hash: ComputeSha512Hex(plainPassword));
        }

        public static VerifyHashResult Verify(string inputPassword, string? storedBcryptHash, string? storedSha512OrLegacy)
        {
            if (string.IsNullOrEmpty(inputPassword))
                return VerifyHashResult.Failed();

            var inputSha512 = ComputeSha512Hex(inputPassword);
            bool hasBcrypt = IsBcryptHash(storedBcryptHash);
            bool hasSha512 = IsSha512Hex(storedSha512OrLegacy);

            // 1. Primary path: BCrypt in [PasswordHash]
            if (hasBcrypt)
            {
                bool bcryptOk;
                try { bcryptOk = BCrypt.Net.BCrypt.Verify(inputPassword, storedBcryptHash!); }
                catch { bcryptOk = false; }

                if (!bcryptOk) return VerifyHashResult.Failed();

                if (hasSha512)
                {
                    if (!FixedTimeEquals(inputSha512, storedSha512OrLegacy!.Trim().ToLowerInvariant()))
                        return VerifyHashResult.Failed();

                    bool rehash = false;
                    try { rehash = BCrypt.Net.BCrypt.PasswordNeedsRehash(storedBcryptHash!, WorkFactor); } catch { }
                    return new VerifyHashResult(true, rehash, rehash ? HashDual(inputPassword) : null, "BCRYPT+SHA512");
                }

                return new VerifyHashResult(true, true, new DualHashResult(storedBcryptHash!, inputSha512), "BCRYPT_UPGRADE_SHA512");
            }

            // 2. Post-SQL-migration path: [Password] is SHA-512, [PasswordHash] is NULL -> verify SHA-512 & auto-upgrade to BCrypt
            if (hasSha512)
            {
                if (!FixedTimeEquals(inputSha512, storedSha512OrLegacy!.Trim().ToLowerInvariant()))
                    return VerifyHashResult.Failed();

                return new VerifyHashResult(true, true, HashDual(inputPassword), "SHA512_UPGRADE_BCRYPT");
            }

            // 3. Legacy unmigrated plaintext fallback (e.g. auth.users before migration) -> verify constant-time & upgrade both columns
            if (!string.IsNullOrEmpty(storedBcryptHash) && FixedTimeEquals(inputPassword, storedBcryptHash))
                return new VerifyHashResult(true, true, HashDual(inputPassword), "LEGACY_UPGRADE_DUAL");

            if (!string.IsNullOrEmpty(storedSha512OrLegacy) && FixedTimeEquals(inputPassword, storedSha512OrLegacy))
                return new VerifyHashResult(true, true, HashDual(inputPassword), "LEGACY_UPGRADE_DUAL");

            return VerifyHashResult.Failed();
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
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        public static bool FixedTimeEquals(string a, string b)
        {
            var ba = Encoding.UTF8.GetBytes(a ?? string.Empty);
            var bb = Encoding.UTF8.GetBytes(b ?? string.Empty);
            return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
        }
    }
}
