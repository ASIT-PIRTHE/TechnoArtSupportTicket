using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using System.Security.Claims;
using System.Text.Json;

namespace TechnoArtSupportTicketFrontEnd.Auth
{
    public class CustomAuthStateProvider : AuthenticationStateProvider
    {
        private readonly ProtectedSessionStorage _sessionStorage;
        private readonly ProtectedLocalStorage? _localStorage;
        private ClaimsPrincipal _anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        private ClaimsPrincipal? _cachedPrincipal;
        private DateTime? _lastActivityTimeUtc;
        private static readonly TimeSpan InactivityTimeout = TimeSpan.FromMinutes(25);

        public string? CurrentToken { get; private set; }

        public CustomAuthStateProvider(ProtectedSessionStorage sessionStorage, ProtectedLocalStorage? localStorage = null)
        {
            _sessionStorage = sessionStorage;
            _localStorage = localStorage;
        }

        public override async Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            try
            {
                // Inactivity check if cached principal exists
                if (_cachedPrincipal != null && _cachedPrincipal.Identity?.IsAuthenticated == true)
                {
                    if (_lastActivityTimeUtc.HasValue && (DateTime.UtcNow - _lastActivityTimeUtc.Value) > InactivityTimeout)
                    {
                        await MarkUserAsLoggedOut();
                        return new AuthenticationState(_anonymous);
                    }
                    _lastActivityTimeUtc = DateTime.UtcNow;
                    return new AuthenticationState(_cachedPrincipal);
                }

                string? userToken = null;
                try
                {
                    var sessionResult = await _sessionStorage.GetAsync<string>("userToken");
                    userToken = sessionResult.Success ? sessionResult.Value : null;

                    // Also check session last activity timestamp (20-30 min idle timeout check)
                    if (!string.IsNullOrEmpty(userToken))
                    {
                        var timeResult = await _sessionStorage.GetAsync<string>("lastActivityUtc");
                        if (timeResult.Success && DateTime.TryParse(timeResult.Value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var lastAct))
                        {
                            if ((DateTime.UtcNow - lastAct) > InactivityTimeout)
                            {
                                await MarkUserAsLoggedOut();
                                return new AuthenticationState(_anonymous);
                            }
                        }
                    }

                    // OWASP & Fixation Defense: Clean up any old persistent token remaining in browser localStorage
                    if (_localStorage != null)
                    {
                        try { await _localStorage.DeleteAsync("userToken"); } catch { }
                    }
                }
                catch
                {
                    // During prerender JavaScript interop is not ready. Return anonymous cleanly.
                    return new AuthenticationState(_anonymous);
                }

                if (string.IsNullOrWhiteSpace(userToken))
                    return new AuthenticationState(_anonymous);

                // Validate JWT expiration (exp claim) before trusting the session token
                if (IsJwtExpired(userToken))
                {
                    await MarkUserAsLoggedOut();
                    return new AuthenticationState(_anonymous);
                }

                CurrentToken = userToken;
                _lastActivityTimeUtc = DateTime.UtcNow;
                try
                {
                    await _sessionStorage.SetAsync("lastActivityUtc", _lastActivityTimeUtc.Value.ToString("O"));
                }
                catch { }

                var claims = ParseClaimsFromJwt(userToken);
                var claimsIdentity = new ClaimsIdentity(claims, "jwtAuth", ClaimTypes.Name, ClaimTypes.Role);
                _cachedPrincipal = new ClaimsPrincipal(claimsIdentity);
                return new AuthenticationState(_cachedPrincipal);
            }
            catch (Exception)
            {
                return new AuthenticationState(_anonymous);
            }
        }

        public async Task MarkUserAsAuthenticated(string token)
        {
            CurrentToken = token;
            _lastActivityTimeUtc = DateTime.UtcNow;
            try
            {
                // Store in sessionStorage so it is destroyed immediately on browser close
                await _sessionStorage.SetAsync("userToken", token);
                await _sessionStorage.SetAsync("lastActivityUtc", _lastActivityTimeUtc.Value.ToString("O"));

                // Clear persistent localStorage to eliminate cross-session retention
                if (_localStorage != null)
                {
                    await _localStorage.DeleteAsync("userToken");
                }
            }
            catch { }

            var claims = ParseClaimsFromJwt(token);
            var claimsIdentity = new ClaimsIdentity(claims, "jwtAuth", ClaimTypes.Name, ClaimTypes.Role);
            _cachedPrincipal = new ClaimsPrincipal(claimsIdentity);
            NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(_cachedPrincipal)));
        }

        public async Task MarkUserAsLoggedOut()
        {
            _cachedPrincipal = null;
            CurrentToken = null;
            _lastActivityTimeUtc = null;
            try
            {
                await _sessionStorage.DeleteAsync("userToken");
                await _sessionStorage.DeleteAsync("lastActivityUtc");
                if (_localStorage != null)
                {
                    await _localStorage.DeleteAsync("userToken");
                }
            }
            catch { }
            NotifyAuthenticationStateChanged(Task.FromResult(new AuthenticationState(_anonymous)));
        }

        public static IEnumerable<Claim> ParseClaimsFromJwt(string jwt)
        {
            var claims = new List<Claim>();
            try
            {
                var parts = jwt.Split('.');
                if (parts.Length < 2) return claims;
                var payload = parts[1];
                var jsonBytes = ParseBase64WithoutPadding(payload);
                using var doc = JsonDocument.Parse(jsonBytes);
                var root = doc.RootElement;

                foreach (var prop in root.EnumerateObject())
                {
                    var keyLower = prop.Name.ToLowerInvariant();
                    var isRoleKey = keyLower == "role" || keyLower == "roles" || 
                                    prop.Name == ClaimTypes.Role || 
                                    prop.Name == "http://schemas.microsoft.com/ws/2008/06/identity/claims/role";
                    var isNameKey = keyLower == "unique_name" || keyLower == "name" || prop.Name == ClaimTypes.Name;
                    var isIdKey = keyLower == "nameid" || keyLower == "id" || keyLower == "user_id" || keyLower == "userid" || 
                                  prop.Name == ClaimTypes.NameIdentifier || 
                                  prop.Name == "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier";

                    if (isRoleKey)
                    {
                        void AddRole(string roleStr)
                        {
                            if (string.IsNullOrWhiteSpace(roleStr)) return;
                            roleStr = roleStr.Trim();

                            string canonical = roleStr;
                            if (roleStr.Equals("superadmin", StringComparison.OrdinalIgnoreCase) || roleStr.Equals("admin", StringComparison.OrdinalIgnoreCase)) canonical = "SuperAdmin";
                            else if (roleStr.Equals("md", StringComparison.OrdinalIgnoreCase)) canonical = "MD";
                            else if (roleStr.Equals("hrmanager", StringComparison.OrdinalIgnoreCase) || roleStr.Equals("hr", StringComparison.OrdinalIgnoreCase)) canonical = "HRManager";
                            else if (roleStr.Equals("supportmanager", StringComparison.OrdinalIgnoreCase) || roleStr.Equals("support", StringComparison.OrdinalIgnoreCase)) canonical = "SupportManager";
                            else if (roleStr.Equals("projectmanager", StringComparison.OrdinalIgnoreCase) || roleStr.Equals("pm", StringComparison.OrdinalIgnoreCase)) canonical = "ProjectManager";
                            else if (roleStr.Equals("teammember", StringComparison.OrdinalIgnoreCase) || roleStr.Equals("engineer", StringComparison.OrdinalIgnoreCase) || roleStr.Equals("qa", StringComparison.OrdinalIgnoreCase)) canonical = "TeamMember";
                            else if (roleStr.Equals("accountsofficer", StringComparison.OrdinalIgnoreCase) || roleStr.Equals("accounts", StringComparison.OrdinalIgnoreCase)) canonical = "AccountsOfficer";
                            else if (roleStr.Equals("clientadmin", StringComparison.OrdinalIgnoreCase)) canonical = "ClientAdmin";
                            else if (roleStr.Equals("clientuser", StringComparison.OrdinalIgnoreCase)) canonical = "ClientUser";

                            claims.Add(new Claim(ClaimTypes.Role, canonical));
                            claims.Add(new Claim("role", canonical));
                            claims.Add(new Claim("Role", canonical));
                            if (!canonical.Equals(roleStr, StringComparison.OrdinalIgnoreCase))
                            {
                                claims.Add(new Claim(ClaimTypes.Role, roleStr));
                                claims.Add(new Claim("role", roleStr));
                            }
                        }

                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in prop.Value.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String)
                                    AddRole(item.GetString() ?? "");
                            }
                        }
                        else if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            AddRole(prop.Value.GetString() ?? "");
                        }
                    }
                    else if (isNameKey)
                    {
                        var val = prop.Value.GetString() ?? prop.Value.ToString();
                        claims.Add(new Claim(ClaimTypes.Name, val));
                        claims.Add(new Claim("name", val));
                    }
                    else if (isIdKey)
                    {
                        var val = prop.Value.GetString() ?? prop.Value.ToString();
                        claims.Add(new Claim(ClaimTypes.NameIdentifier, val));
                        claims.Add(new Claim("nameid", val));
                        claims.Add(new Claim("id", val));
                        claims.Add(new Claim("user_id", val));
                    }
                    else
                    {
                        var val = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : prop.Value.ToString();
                        claims.Add(new Claim(prop.Name, val));
                    }
                }
            }
            catch { }

            return claims;
        }

        public static bool IsJwtExpired(string jwt)
        {
            try
            {
                var parts = jwt.Split('.');
                if (parts.Length < 2) return true;
                var jsonBytes = ParseBase64WithoutPadding(parts[1]);
                using var doc = JsonDocument.Parse(jsonBytes);
                if (doc.RootElement.TryGetProperty("exp", out var expProp))
                {
                    long expSeconds = expProp.ValueKind == JsonValueKind.Number && expProp.TryGetInt64(out var n)
                        ? n
                        : (long.TryParse(expProp.GetString(), out var parsed) ? parsed : 0);
                    if (expSeconds > 0)
                    {
                        var expTime = DateTimeOffset.FromUnixTimeSeconds(expSeconds);
                        return DateTimeOffset.UtcNow >= expTime;
                    }
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static byte[] ParseBase64WithoutPadding(string base64)
        {
            // JWT uses Base64Url encoding ('-' and '_'); normalize to standard Base64 before decoding
            var normalized = base64.Replace('-', '+').Replace('_', '/');
            switch (normalized.Length % 4)
            {
                case 2: normalized += "=="; break;
                case 3: normalized += "="; break;
            }
            return Convert.FromBase64String(normalized);
        }
    }
}
