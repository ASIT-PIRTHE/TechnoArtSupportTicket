using System.Collections.Concurrent;

namespace TechnoArtSupportTicketFrontEnd.Services
{
    public readonly record struct LoginLockoutStatus(bool IsLockedOut, int RemainingAttempts, TimeSpan RetryAfter);

    /// <summary>
    /// Thread-safe brute-force & credential-stuffing rate limiter for Web and Mobile logins.
    /// Locks out a username/IP key temporarily after repeated consecutive failed attempts.
    /// </summary>
    public class LoginRateLimiterService
    {
        private sealed class AttemptState
        {
            public int FailedCount { get; set; }
            public DateTime FirstFailureUtc { get; set; }
            public DateTime? LockoutUntilUtc { get; set; }
        }

        private readonly ConcurrentDictionary<string, AttemptState> _attempts = new(StringComparer.OrdinalIgnoreCase);
        private readonly int _maxFailedAttempts;
        private readonly TimeSpan _lockoutDuration;
        private readonly Func<DateTime> _utcNowProvider;

        public LoginRateLimiterService(IConfiguration? config = null)
        {
            _maxFailedAttempts = Math.Clamp(config?.GetValue<int?>("Security:MaxFailedLoginAttempts") ?? 5, 3, 20);
            var lockoutMinutes = Math.Clamp(config?.GetValue<int?>("Security:LockoutMinutes") ?? 15, 1, 120);
            _lockoutDuration = TimeSpan.FromMinutes(lockoutMinutes);
            _utcNowProvider = () => DateTime.UtcNow;
        }

        public LoginRateLimiterService(int maxFailedAttempts, TimeSpan lockoutDuration, Func<DateTime>? utcNowProvider = null)
        {
            _maxFailedAttempts = Math.Max(1, maxFailedAttempts);
            _lockoutDuration = lockoutDuration;
            _utcNowProvider = utcNowProvider ?? (() => DateTime.UtcNow);
        }

        public LoginLockoutStatus CheckStatus(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return new LoginLockoutStatus(false, _maxFailedAttempts, TimeSpan.Zero);

            var normalized = key.Trim().ToLowerInvariant();
            var now = _utcNowProvider();

            if (!_attempts.TryGetValue(normalized, out var state))
                return new LoginLockoutStatus(false, _maxFailedAttempts, TimeSpan.Zero);

            lock (state)
            {
                if (state.LockoutUntilUtc.HasValue)
                {
                    if (now < state.LockoutUntilUtc.Value)
                    {
                        return new LoginLockoutStatus(true, 0, state.LockoutUntilUtc.Value - now);
                    }
                    // Lockout expired -> reset state
                    state.FailedCount = 0;
                    state.LockoutUntilUtc = null;
                    return new LoginLockoutStatus(false, _maxFailedAttempts, TimeSpan.Zero);
                }

                // Expire stale failure window
                if ((now - state.FirstFailureUtc) > _lockoutDuration)
                {
                    state.FailedCount = 0;
                    return new LoginLockoutStatus(false, _maxFailedAttempts, TimeSpan.Zero);
                }

                return new LoginLockoutStatus(false, Math.Max(0, _maxFailedAttempts - state.FailedCount), TimeSpan.Zero);
            }
        }

        public LoginLockoutStatus RecordFailure(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return new LoginLockoutStatus(false, _maxFailedAttempts, TimeSpan.Zero);

            var normalized = key.Trim().ToLowerInvariant();
            var now = _utcNowProvider();
            var state = _attempts.GetOrAdd(normalized, _ => new AttemptState { FirstFailureUtc = now });

            lock (state)
            {
                if (state.LockoutUntilUtc.HasValue && now < state.LockoutUntilUtc.Value)
                {
                    return new LoginLockoutStatus(true, 0, state.LockoutUntilUtc.Value - now);
                }

                if ((now - state.FirstFailureUtc) > _lockoutDuration || state.LockoutUntilUtc.HasValue)
                {
                    state.FailedCount = 0;
                    state.FirstFailureUtc = now;
                    state.LockoutUntilUtc = null;
                }

                state.FailedCount++;
                if (state.FailedCount >= _maxFailedAttempts)
                {
                    state.LockoutUntilUtc = now.Add(_lockoutDuration);
                    return new LoginLockoutStatus(true, 0, _lockoutDuration);
                }

                return new LoginLockoutStatus(false, _maxFailedAttempts - state.FailedCount, TimeSpan.Zero);
            }
        }

        public void RecordSuccess(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            _attempts.TryRemove(key.Trim().ToLowerInvariant(), out _);
        }
    }
}
