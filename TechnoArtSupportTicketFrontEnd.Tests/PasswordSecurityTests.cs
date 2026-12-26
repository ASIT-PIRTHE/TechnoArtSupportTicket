using System.Text;
using TechnoArtSupportTicketFrontEnd.Auth;
using TechnoArtSupportTicketFrontEnd.Services;
using Xunit;

namespace TechnoArtSupportTicketFrontEnd.Tests
{
    public class PasswordSecurityTests
    {
        [Fact]
        public void ComputeSha512Hex_MatchesStandardSha512Vector()
        {
            // NIST SHA-512("abc")
            const string expected = "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f";
            var actual = PasswordSecurityService.ComputeSha512Hex("abc");

            Assert.Equal(128, actual.Length);
            Assert.Equal(expected, actual);
            Assert.True(PasswordSecurityService.IsSha512Hex(actual));
        }

        [Fact]
        public void HashPasswordDual_ProducesSaltedBcryptAndSha512_NeverPlaintext()
        {
            var svc = new PasswordSecurityService(workFactor: 6); // fast work factor for unit test speed
            var h1 = svc.HashPasswordDual("MySecret#2026");
            var h2 = svc.HashPasswordDual("MySecret#2026");

            // BCrypt has unique random salt per call
            Assert.True(PasswordSecurityService.IsBcryptHash(h1.BcryptHash));
            Assert.True(PasswordSecurityService.IsBcryptHash(h2.BcryptHash));
            Assert.NotEqual(h1.BcryptHash, h2.BcryptHash);

            // SHA-512 is deterministic 128-char hex and never plaintext
            Assert.True(PasswordSecurityService.IsSha512Hex(h1.Sha512Hash));
            Assert.Equal(h1.Sha512Hash, h2.Sha512Hash);
            Assert.DoesNotContain("MySecret#2026", h1.BcryptHash);
            Assert.DoesNotContain("MySecret#2026", h1.Sha512Hash);
        }

        [Fact]
        public void VerifyPassword_DualHashSucceedsAndRejectsWrongOrTamperedHashes()
        {
            var svc = new PasswordSecurityService(workFactor: 6);
            var dual = svc.HashPasswordDual("SecurePass!99");

            // Exact dual match
            var ok = svc.VerifyPassword("SecurePass!99", dual.BcryptHash, dual.Sha512Hash);
            Assert.True(ok.IsValid);
            Assert.False(ok.NeedsUpgrade);
            Assert.Equal("BCRYPT+SHA512", ok.MatchMethod);

            // Wrong password rejected
            var badPwd = svc.VerifyPassword("WrongPass!99", dual.BcryptHash, dual.Sha512Hash);
            Assert.False(badPwd.IsValid);

            // Tampered [Password] SHA-512 rejected even if BCrypt matches
            var tamperedSha = PasswordSecurityService.ComputeSha512Hex("DifferentPass");
            var tampered = svc.VerifyPassword("SecurePass!99", dual.BcryptHash, tamperedSha);
            Assert.False(tampered.IsValid);
        }

        [Fact]
        public void VerifyPassword_UpgradesSha512MigratedUsersToBcryptOnFirstLogin()
        {
            var svc = new PasswordSecurityService(workFactor: 6);
            var migratedSha512 = PasswordSecurityService.ComputeSha512Hex("OldUserPass123");

            // Simulate post-SQL-migration state: [PasswordHash] is NULL, [Password] is SHA-512
            var res = svc.VerifyPassword("OldUserPass123", storedBcryptHash: null, storedSha512OrLegacy: migratedSha512);
            Assert.True(res.IsValid);
            Assert.True(res.NeedsUpgrade);
            Assert.Equal("SHA512_UPGRADE_BCRYPT", res.MatchMethod);
            Assert.NotNull(res.UpgradedHashes);
            Assert.True(PasswordSecurityService.IsBcryptHash(res.UpgradedHashes!.Value.BcryptHash));
            Assert.Equal(migratedSha512, res.UpgradedHashes!.Value.Sha512Hash);

            // Wrong password against SHA-512-only user fails
            var wrong = svc.VerifyPassword("WrongOldPass", null, migratedSha512);
            Assert.False(wrong.IsValid);
        }

        [Fact]
        public void VerifyPassword_BlocksLegacyPlaintextByDefault()
        {
            var svc = new PasswordSecurityService(workFactor: 6);

            // Disabled by default (secure)
            var denied = svc.VerifyPassword("plain123", null, "plain123", allowLegacyPlaintextMigration: false);
            Assert.False(denied.IsValid);

            // Opt-in migration upgrades immediately to dual hashes
            var migrated = svc.VerifyPassword("plain123", null, "plain123", allowLegacyPlaintextMigration: true);
            Assert.True(migrated.IsValid);
            Assert.True(migrated.NeedsUpgrade);
            Assert.Equal("LEGACY_UPGRADE_DUAL", migrated.MatchMethod);
        }

        [Fact]
        public void LoginRateLimiter_LocksOutAfterMaxAttemptsAndResetsAfterWindowOrSuccess()
        {
            var now = new DateTime(2026, 12, 26, 10, 0, 0, DateTimeKind.Utc);
            var limiter = new LoginRateLimiterService(maxFailedAttempts: 5, lockoutDuration: TimeSpan.FromMinutes(15), utcNowProvider: () => now);

            for (int i = 1; i <= 4; i++)
            {
                var st = limiter.RecordFailure("user1");
                Assert.False(st.IsLockedOut);
                Assert.Equal(5 - i, st.RemainingAttempts);
            }

            // 5th failure triggers lockout
            var locked = limiter.RecordFailure("user1");
            Assert.True(locked.IsLockedOut);
            Assert.True(limiter.CheckStatus("user1").IsLockedOut);

            // Still locked after 10 minutes
            now = now.AddMinutes(10);
            Assert.True(limiter.CheckStatus("user1").IsLockedOut);

            // Unlocked after 16 minutes
            now = now.AddMinutes(6);
            Assert.False(limiter.CheckStatus("user1").IsLockedOut);

            // RecordSuccess clears failures
            limiter.RecordFailure("user2");
            limiter.RecordSuccess("user2");
            Assert.Equal(5, limiter.CheckStatus("user2").RemainingAttempts);
        }

        [Fact]
        public void CustomAuthStateProvider_IsJwtExpired_DetectsExpiredAndValidTokens()
        {
            static string MakeFakeJwt(long expUnix)
            {
                var header = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}")).TrimEnd('=');
                var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{{\"sub\":\"U1\",\"exp\":{expUnix}}}")).TrimEnd('=');
                return $"{header}.{payload}.sig";
            }

            var expiredJwt = MakeFakeJwt(DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds());
            var activeJwt = MakeFakeJwt(DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds());

            Assert.True(CustomAuthStateProvider.IsJwtExpired(expiredJwt));
            Assert.False(CustomAuthStateProvider.IsJwtExpired(activeJwt));
            Assert.True(CustomAuthStateProvider.IsJwtExpired("invalid-token"));
        }
    }
}
