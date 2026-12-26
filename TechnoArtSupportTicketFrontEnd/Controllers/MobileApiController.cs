using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;
using TechnoArtSupportTicketFrontEnd.Auth;
using TechnoArtSupportTicketFrontEnd.Services;

namespace TechnoArtSupportTicketFrontEnd.Controllers
{
    [ApiController]
    [Route("api/mobile")]
    [IgnoreAntiforgeryToken]
    public class MobileApiController : ControllerBase
    {
        private readonly ApiService _apiService;
        private readonly IHttpClientFactory _clientFactory;
        private readonly IConfiguration _config;
        private readonly IEmailService? _emailService;
        private readonly LoginRateLimiterService? _rateLimiter;
        private readonly PasswordSecurityService _passwordSecurity;

        public MobileApiController(
            ApiService apiService,
            IHttpClientFactory clientFactory,
            IConfiguration config,
            IEmailService? emailService = null,
            LoginRateLimiterService? rateLimiter = null,
            PasswordSecurityService? passwordSecurity = null)
        {
            _apiService = apiService;
            _clientFactory = clientFactory;
            _config = config;
            _emailService = emailService;
            _rateLimiter = rateLimiter;
            _passwordSecurity = passwordSecurity ?? new PasswordSecurityService(config);
        }

        // ====================================================================
        // HELPER: Extract Bearer Token, User Claims & Branch / Geofence Context
        // ====================================================================
        private string? GetBearerToken()
        {
            var authHeader = Request.Headers["Authorization"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return authHeader.Substring("Bearer ".Length).Trim();
            }
            return null;
        }

        private (string UserId, string Username, string Role, string TenantId) GetUserContextFromToken(string token)
        {
            try
            {
                var claims = CustomAuthStateProvider.ParseClaimsFromJwt(token);
                var userId = claims.FirstOrDefault(c => c.Type == ClaimTypes.NameIdentifier || c.Type == "id" || c.Type == "user_id" || c.Type == "nameid")?.Value ?? "";
                var username = claims.FirstOrDefault(c => c.Type == ClaimTypes.Name || c.Type == "name" || c.Type == "unique_name")?.Value ?? "";
                var role = claims.FirstOrDefault(c => c.Type == ClaimTypes.Role || c.Type == "role" || c.Type == "Role")?.Value ?? "";
                var tenantId = claims.FirstOrDefault(c => c.Type == "tenant_id" || c.Type == "TenantId" || c.Type == "tenant")?.Value ?? "";
                return (userId, username, role, tenantId);
            }
            catch
            {
                return ("", "", "", "");
            }
        }

        private static double CalculateDistanceMeters(double lat1, double lon1, double lat2, double lon2)
        {
            const double R = 6371000; // Radius of Earth in meters
            var dLat = (lat2 - lat1) * Math.PI / 180.0;
            var dLon = (lon2 - lon1) * Math.PI / 180.0;
            var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                    Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                    Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            var c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
            return R * c;
        }

        private sealed class BranchInfo
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string Address { get; set; } = "";
            public double Latitude { get; set; }
            public double Longitude { get; set; }
            public int Radius { get; set; } = 150;
            public bool IsActive { get; set; } = true;
            public bool HasValidCoordinates => Math.Abs(Latitude) > 0.0001 && Math.Abs(Longitude) > 0.0001;
        }

        private sealed class UserBranchContext
        {
            public string FullName { get; set; } = "";
            public string BranchId { get; set; } = "";
            public string BranchName { get; set; } = "";
            public string ShiftTiming { get; set; } = "";
            public bool? IsWfhAllowed { get; set; }
            public BranchInfo? AssignedBranch { get; set; }
            public List<BranchInfo> AllBranches { get; set; } = new();
            public JsonElement? RawProfile { get; set; }
        }

        private async Task<List<BranchInfo>> LoadBranchesAsync(string? token)
        {
            var list = new List<BranchInfo>();

            void ParseBranches(JsonElement? res)
            {
                if (!res.HasValue) return;
                PermissionHelper.ExtractObjects(res.Value, el =>
                {
                    var id = PermissionHelper.GetString(el, "id", "branch_id", "BranchId");
                    var name = PermissionHelper.GetString(el, "name", "branch_name", "BranchName");
                    if (string.IsNullOrEmpty(id) && string.IsNullOrEmpty(name)) return;
                    if (list.Any(b => !string.IsNullOrEmpty(id) && string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase))) return;

                    list.Add(new BranchInfo
                    {
                        Id = id,
                        Name = name,
                        Address = PermissionHelper.GetString(el, "address", "Address"),
                        Latitude = PermissionHelper.GetDouble(el, 0, "latitude", "Latitude", "lat", "branch_latitude"),
                        Longitude = PermissionHelper.GetDouble(el, 0, "longitude", "Longitude", "lng", "lon", "branch_longitude"),
                        Radius = PermissionHelper.GetInt(el, 150, "radius", "radius_meters", "geofence_radius", "Radius", "RadiusMeters"),
                        IsActive = PermissionHelper.GetBool(el, true, "is_active", "IsActive", "active")
                    });
                });
            }

            try
            {
                var req = new APIDataAccParms { ProcName = "sp_ticket_operations", ProcID = "GET_BRANCHES" };
                var res = await _apiService.FetchDataAsync(req, token);
                ParseBranches(res);
            }
            catch { }

            if (list.Count == 0)
            {
                try
                {
                    var fbReq = new APIDataAccParms { ProcName = "sp_attendance_operations", ProcID = "GET_BRANCHES" };
                    var fbRes = await _apiService.FetchDataAsync(fbReq, token);
                    ParseBranches(fbRes);
                }
                catch { }
            }

            return list;
        }

        private async Task<UserBranchContext> ResolveUserBranchContextAsync(
            string? token,
            string userId,
            string username,
            string tenantId,
            JsonElement? loginResult = null)
        {
            var ctx = new UserBranchContext();

            // 1. Check JWT claims first (in case api/auth/login embeds branch claims)
            if (!string.IsNullOrWhiteSpace(token))
            {
                try
                {
                    var claims = CustomAuthStateProvider.ParseClaimsFromJwt(token);
                    ctx.BranchId = claims.FirstOrDefault(c =>
                        c.Type.Equals("branch_id", StringComparison.OrdinalIgnoreCase) ||
                        c.Type.Equals("branchId", StringComparison.OrdinalIgnoreCase) ||
                        c.Type.Equals("office_branch_id", StringComparison.OrdinalIgnoreCase))?.Value ?? "";
                    ctx.BranchName = claims.FirstOrDefault(c =>
                        c.Type.Equals("branch_name", StringComparison.OrdinalIgnoreCase) ||
                        c.Type.Equals("branchName", StringComparison.OrdinalIgnoreCase))?.Value ?? "";
                    ctx.FullName = claims.FirstOrDefault(c =>
                        c.Type.Equals("full_name", StringComparison.OrdinalIgnoreCase) ||
                        c.Type.Equals("FullName", StringComparison.OrdinalIgnoreCase))?.Value ?? "";
                }
                catch { }
            }

            // 2. Check raw api/auth/login response body (in case DB login returned branch fields alongside token)
            if (loginResult.HasValue && loginResult.Value.ValueKind == JsonValueKind.Object)
            {
                var lr = loginResult.Value;
                JsonElement source = lr;
                if (PermissionHelper.TryGetPropertyCI(lr, "user", out var uObj) && uObj.ValueKind == JsonValueKind.Object)
                    source = uObj;

                if (string.IsNullOrEmpty(ctx.BranchId))
                    ctx.BranchId = PermissionHelper.GetString(source, "branch_id", "branchId", "BranchId", "office_branch_id", "hub_id");
                if (string.IsNullOrEmpty(ctx.BranchId))
                    ctx.BranchId = PermissionHelper.GetString(lr, "branch_id", "branchId", "BranchId", "office_branch_id", "hub_id");
                if (string.IsNullOrEmpty(ctx.BranchName))
                    ctx.BranchName = PermissionHelper.GetString(source, "branch_name", "branchName", "BranchName", "office_branch_name", "hub_name");
                if (string.IsNullOrEmpty(ctx.BranchName))
                    ctx.BranchName = PermissionHelper.GetString(lr, "branch_name", "branchName", "BranchName", "office_branch_name", "hub_name");
                if (string.IsNullOrEmpty(ctx.FullName))
                    ctx.FullName = PermissionHelper.GetString(source, "full_name", "fullName", "name", "FullName");
            }

            // 3. Query DB GET_USER_PROFILE (same SP used by Profile.razor)
            try
            {
                var profileReq = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_USER_PROFILE",
                    ComCod = tenantId,
                    parm01 = !string.IsNullOrEmpty(username) ? username : userId,
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username
                };
                var profileRes = await _apiService.FetchDataAsync(profileReq, token);
                if (profileRes.HasValue)
                {
                    JsonElement? profileObj = null;
                    PermissionHelper.ExtractObjects(profileRes.Value, el => { profileObj ??= el; });
                    if (profileObj.HasValue)
                    {
                        ctx.RawProfile = profileObj.Value;
                        var bId = PermissionHelper.GetString(profileObj.Value, "branch_id", "branchId", "BranchId", "office_branch_id", "hub_id");
                        var bNm = PermissionHelper.GetString(profileObj.Value, "branch_name", "branchName", "BranchName", "office_branch_name", "hub_name");
                        if (!string.IsNullOrEmpty(bId)) ctx.BranchId = bId;
                        if (!string.IsNullOrEmpty(bNm)) ctx.BranchName = bNm;
                        if (string.IsNullOrEmpty(ctx.FullName))
                            ctx.FullName = PermissionHelper.GetString(profileObj.Value, "full_name", "name", "FullName");
                        ctx.ShiftTiming = PermissionHelper.GetString(profileObj.Value, "shift_timing", "ShiftTiming");
                        if (PermissionHelper.TryGetPropertyCI(profileObj.Value, "is_wfh_allowed", out _) ||
                            PermissionHelper.TryGetPropertyCI(profileObj.Value, "IsWfhAllowed", out _))
                        {
                            ctx.IsWfhAllowed = PermissionHelper.GetBool(profileObj.Value, true, "is_wfh_allowed", "IsWfhAllowed");
                        }

                        var directLat = PermissionHelper.GetDouble(profileObj.Value, 0, "branch_latitude", "latitude", "Latitude");
                        var directLon = PermissionHelper.GetDouble(profileObj.Value, 0, "branch_longitude", "longitude", "Longitude");
                        var directRad = PermissionHelper.GetInt(profileObj.Value, 150, "branch_radius", "radius", "radius_meters", "geofence_radius");
                        if (Math.Abs(directLat) > 0.0001 && Math.Abs(directLon) > 0.0001)
                        {
                            ctx.AssignedBranch = new BranchInfo
                            {
                                Id = ctx.BranchId,
                                Name = ctx.BranchName,
                                Address = PermissionHelper.GetString(profileObj.Value, "branch_address", "address"),
                                Latitude = directLat,
                                Longitude = directLon,
                                Radius = directRad,
                                IsActive = true
                            };
                        }
                    }
                }
            }
            catch { }

            // 4. Fallback to GET_USERS if branch_id & branch_name are still empty
            if (string.IsNullOrEmpty(ctx.BranchId) && string.IsNullOrEmpty(ctx.BranchName))
            {
                try
                {
                    var uReq = new APIDataAccParms
                    {
                        ProcName = "sp_ticket_operations",
                        ProcID = "GET_USERS",
                        ComCod = "",
                        parm04 = !string.IsNullOrEmpty(userId) ? userId : username,
                        parm05 = "SuperAdmin"
                    };
                    var uRes = await _apiService.FetchDataAsync(uReq, token);
                    if (uRes.HasValue)
                    {
                        PermissionHelper.ExtractObjects(uRes.Value, el =>
                        {
                            var uid = PermissionHelper.GetString(el, "user_id", "id", "UserId");
                            var unm = PermissionHelper.GetString(el, "username", "userName", "email");
                            bool matches = (!string.IsNullOrEmpty(userId) && string.Equals(uid, userId, StringComparison.OrdinalIgnoreCase))
                                        || (!string.IsNullOrEmpty(username) && string.Equals(unm, username, StringComparison.OrdinalIgnoreCase));
                            if (matches)
                            {
                                ctx.RawProfile ??= el;
                                var bId = PermissionHelper.GetString(el, "branch_id", "branchId", "BranchId", "office_branch_id", "hub_id");
                                var bNm = PermissionHelper.GetString(el, "branch_name", "branchName", "BranchName", "office_branch_name", "hub_name");
                                if (!string.IsNullOrEmpty(bId)) ctx.BranchId = bId;
                                if (!string.IsNullOrEmpty(bNm)) ctx.BranchName = bNm;
                                if (string.IsNullOrEmpty(ctx.FullName))
                                    ctx.FullName = PermissionHelper.GetString(el, "full_name", "name", "FullName");
                                if (string.IsNullOrEmpty(ctx.ShiftTiming))
                                    ctx.ShiftTiming = PermissionHelper.GetString(el, "shift_timing", "ShiftTiming");
                                if (!ctx.IsWfhAllowed.HasValue &&
                                    (PermissionHelper.TryGetPropertyCI(el, "is_wfh_allowed", out _) || PermissionHelper.TryGetPropertyCI(el, "IsWfhAllowed", out _)))
                                {
                                    ctx.IsWfhAllowed = PermissionHelper.GetBool(el, true, "is_wfh_allowed", "IsWfhAllowed");
                                }
                            }
                        });
                    }
                }
                catch { }
            }

            // 5. Load branches and match user's assigned branch by ID or Name
            ctx.AllBranches = await LoadBranchesAsync(token);
            BranchInfo? matched = null;
            if (!string.IsNullOrEmpty(ctx.BranchId))
            {
                matched = ctx.AllBranches.FirstOrDefault(b => string.Equals(b.Id, ctx.BranchId, StringComparison.OrdinalIgnoreCase));
            }
            if (matched == null && !string.IsNullOrEmpty(ctx.BranchName))
            {
                matched = ctx.AllBranches.FirstOrDefault(b => string.Equals(b.Name, ctx.BranchName, StringComparison.OrdinalIgnoreCase));
            }

            if (matched != null)
            {
                ctx.AssignedBranch = matched;
                ctx.BranchId = matched.Id;
                ctx.BranchName = matched.Name;
            }

            return ctx;
        }

        private static object? BuildBranchDto(BranchInfo? b)
        {
            if (b == null) return null;
            return new
            {
                id = b.Id,
                branch_id = b.Id,
                branchId = b.Id,
                name = b.Name,
                branch_name = b.Name,
                branchName = b.Name,
                address = b.Address,
                latitude = b.Latitude,
                longitude = b.Longitude,
                radius = b.Radius,
                radius_meters = b.Radius,
                isActive = b.IsActive,
                is_active = b.IsActive
            };
        }

        private (bool Allowed, double DistanceMeters, BranchInfo? TargetBranch, string ErrorMessage) ValidateAttendanceGeofence(
            UserBranchContext ctx,
            double latitude,
            double longitude,
            string? requestedBranchId,
            bool isWfh)
        {
            BranchInfo? targetBranch = null;
            if (!string.IsNullOrWhiteSpace(requestedBranchId))
            {
                targetBranch = ctx.AllBranches.FirstOrDefault(b => string.Equals(b.Id, requestedBranchId.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            targetBranch ??= ctx.AssignedBranch;

            if (isWfh)
            {
                if (ctx.IsWfhAllowed == false)
                {
                    return (false, 0, targetBranch, "Work From Home (WFH) attendance is not permitted for your account. Please punch from your assigned office branch.");
                }
                return (true, 0, targetBranch, "");
            }

            if (Math.Abs(latitude) < 0.0001 && Math.Abs(longitude) < 0.0001)
            {
                return (false, 0, targetBranch, "Valid GPS coordinates (latitude & longitude) are required for branch attendance.");
            }

            // Strictly validate against the user's assigned branch when configured
            if (targetBranch != null && targetBranch.HasValidCoordinates)
            {
                if (!targetBranch.IsActive)
                {
                    return (false, 0, targetBranch, $"Your assigned office branch '{targetBranch.Name}' is currently inactive.");
                }

                var dist = CalculateDistanceMeters(latitude, longitude, targetBranch.Latitude, targetBranch.Longitude);
                if (dist > targetBranch.Radius)
                {
                    return (false, dist, targetBranch,
                        $"Outside your assigned branch '{targetBranch.Name}' geofence ({Math.Round(dist)}m away; allowed radius: {targetBranch.Radius}m).");
                }
                return (true, dist, targetBranch, "");
            }

            // Fallback: if employee has no specific branch assigned, check active branches
            var activeBranches = ctx.AllBranches.Where(b => b.IsActive && b.HasValidCoordinates).ToList();
            if (activeBranches.Count > 0)
            {
                BranchInfo? nearest = null;
                double minDist = double.MaxValue;
                foreach (var b in activeBranches)
                {
                    var d = CalculateDistanceMeters(latitude, longitude, b.Latitude, b.Longitude);
                    if (d < minDist) { minDist = d; nearest = b; }
                    if (d <= b.Radius) return (true, d, b, "");
                }
                return (false, minDist, nearest,
                    $"Outside office geofence radius (Nearest branch: '{nearest?.Name}', {Math.Round(minDist)}m away; allowed: {nearest?.Radius ?? 150}m).");
            }

            return (true, 0, targetBranch, "");
        }

        // ====================================================================
        // HEALTH CHECK / PING
        // ====================================================================
        [HttpGet("")]
        [HttpGet("ping")]
        [HttpGet("test")]
        [AllowAnonymous]
        public IActionResult Ping()
        {
            return Ok(new
            {
                status = "online",
                service = "TechnoArt Mobile REST API",
                timestamp = DateTime.UtcNow.ToString("o"),
                version = "1.0.0"
            });
        }

        // ====================================================================
        // 1. AUTHENTICATION ENDPOINTS
        // ====================================================================

        /// <summary>
        /// GET instruction endpoint to guide developers testing in Postman or browser.
        /// Route: GET /api/mobile/auth/login or GET /api/mobile/login
        /// </summary>
        [HttpGet("auth/login")]
        [HttpGet("login")]
        [AllowAnonymous]
        public IActionResult LoginGetInstruction()
        {
            return Ok(new
            {
                status = "endpoint_active",
                message = "The authentication endpoint requires an HTTP POST request with JSON credentials.",
                method = "POST",
                url = "/api/mobile/auth/login",
                headers = new { Content_Type = "application/json" },
                sampleBody = new { username = "your_username_or_userid", password = "your_password" }
            });
        }

        /// <summary>
        /// Authenticate user credentials and return JWT bearer token with user profile and assigned branch geofence info.
        /// Route: POST /api/mobile/auth/login or POST /api/mobile/login
        /// </summary>
        [HttpPost("auth/login")]
        [HttpPost("login")]
        [AllowAnonymous]
        public async Task<IActionResult> Login([FromBody] MobileLoginRequest request)
        {
            var userIdentifier = request?.Username ?? request?.UserId ?? request?.Email;
            if (request == null || string.IsNullOrWhiteSpace(userIdentifier) || string.IsNullOrWhiteSpace(request.Password))
            {
                return BadRequest(new { success = false, message = "Username / User ID and password are required." });
            }

            try
            {
                var cleanId = userIdentifier.Trim();
                var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var userRateKey = $"mob_u:{cleanId}";
                var ipRateKey = $"mob_ip:{ip}";

                if (_rateLimiter != null)
                {
                    var uStatus = _rateLimiter.CheckStatus(userRateKey);
                    var ipStatus = _rateLimiter.CheckStatus(ipRateKey);
                    if (uStatus.IsLockedOut || ipStatus.IsLockedOut)
                    {
                        var wait = uStatus.IsLockedOut ? uStatus.RetryAfter : ipStatus.RetryAfter;
                        var mins = Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes));
                        return StatusCode(429, new
                        {
                            success = false,
                            message = $"Too many failed login attempts. Please try again in {mins} minute(s).",
                            retryAfterSeconds = (int)Math.Ceiling(wait.TotalSeconds)
                        });
                    }
                }

                var client = _clientFactory.CreateClient("SupportAPI");
                var passwordSha512 = PasswordSecurityService.ComputeSha512Hex(request.Password);
                var authPayload = new
                {
                    userId = cleanId,
                    username = cleanId,
                    password = request.Password,
                    passwordSha512 = passwordSha512
                };
                var response = await client.PostAsJsonAsync("api/auth/login", authPayload);

                // Support external Auth API comparing against the SHA-512 [Password] column,
                // then strictly verify/upgrade BCrypt ([PasswordHash]) immediately below before returning JWT.
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized || response.StatusCode == System.Net.HttpStatusCode.BadRequest)
                {
                    var shaPayload = new
                    {
                        userId = cleanId,
                        username = cleanId,
                        password = passwordSha512,
                        passwordSha512 = passwordSha512
                    };
                    response = await client.PostAsJsonAsync("api/auth/login", shaPayload);
                }

                if (!response.IsSuccessStatusCode)
                {
                    _rateLimiter?.RecordFailure(userRateKey);
                    _rateLimiter?.RecordFailure(ipRateKey);
                    return Unauthorized(new { success = false, message = "Invalid credentials or unauthorized account." });
                }

                var result = await response.Content.ReadFromJsonAsync<JsonElement>();
                string? token = null;
                if (result.TryGetProperty("tokenres", out var tp1) && tp1.ValueKind == JsonValueKind.String) token = tp1.GetString();
                else if (result.TryGetProperty("token", out var tp2) && tp2.ValueKind == JsonValueKind.String) token = tp2.GetString();
                else if (result.TryGetProperty("accessToken", out var tp3) && tp3.ValueKind == JsonValueKind.String) token = tp3.GetString();
                else if (result.TryGetProperty("access_token", out var tp4) && tp4.ValueKind == JsonValueKind.String) token = tp4.GetString();

                if (string.IsNullOrEmpty(token))
                {
                    return Unauthorized(new { success = false, message = "Authentication failed: No access token issued." });
                }

                // Enforce BCrypt ([PasswordHash]) + SHA-512 ([Password]) verification & auto-upgrade on first login
                var (bcryptOk, bcryptErr) = await _passwordSecurity.VerifyAndUpgradeBcryptViaSpAsync(_apiService, token, cleanId, request.Password);
                if (!bcryptOk)
                {
                    _rateLimiter?.RecordFailure(userRateKey);
                    _rateLimiter?.RecordFailure(ipRateKey);
                    return Unauthorized(new { success = false, message = string.IsNullOrEmpty(bcryptErr) ? "Invalid credentials." : bcryptErr });
                }

                _rateLimiter?.RecordSuccess(userRateKey);
                _rateLimiter?.RecordSuccess(ipRateKey);

                var (userId, username, role, tenantId) = GetUserContextFromToken(token);
                var branchCtx = await ResolveUserBranchContextAsync(token, userId, username, tenantId, result);
                var branchDto = BuildBranchDto(branchCtx.AssignedBranch);

                return Ok(new
                {
                    success = true,
                    message = "Login successful.",
                    token = token,
                    branch = branchDto,
                    user = new
                    {
                        id = userId,
                        username = username,
                        fullName = !string.IsNullOrEmpty(branchCtx.FullName) ? branchCtx.FullName : username,
                        role = role,
                        tenantId = tenantId,
                        branchId = branchCtx.BranchId,
                        branch_id = branchCtx.BranchId,
                        branchName = branchCtx.BranchName,
                        branch_name = branchCtx.BranchName,
                        branchAddress = branchCtx.AssignedBranch?.Address ?? "",
                        branchLatitude = branchCtx.AssignedBranch?.Latitude ?? 0,
                        branchLongitude = branchCtx.AssignedBranch?.Longitude ?? 0,
                        branchRadius = branchCtx.AssignedBranch?.Radius ?? 150,
                        isWfhAllowed = branchCtx.IsWfhAllowed ?? true,
                        is_wfh_allowed = branchCtx.IsWfhAllowed ?? true,
                        shiftTiming = branchCtx.ShiftTiming,
                        branch = branchDto
                    }
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Server error during authentication: " + ex.Message });
            }
        }

        /// <summary>
        /// Get profile information and assigned office branch of the currently authenticated user.
        /// Route: GET /api/mobile/auth/profile
        /// </summary>
        [HttpGet("auth/profile")]
        public async Task<IActionResult> GetProfile()
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing or invalid." });
            }

            var (userId, username, role, tenantId) = GetUserContextFromToken(token);
            if (string.IsNullOrEmpty(userId) && string.IsNullOrEmpty(username))
            {
                return Unauthorized(new { success = false, message = "Invalid token claims." });
            }

            try
            {
                var branchCtx = await ResolveUserBranchContextAsync(token, userId, username, tenantId);
                var branchDto = BuildBranchDto(branchCtx.AssignedBranch);

                return Ok(new
                {
                    success = true,
                    branch = branchDto,
                    profile = new
                    {
                        userId = userId,
                        username = username,
                        fullName = !string.IsNullOrEmpty(branchCtx.FullName) ? branchCtx.FullName : username,
                        role = role,
                        tenantId = tenantId,
                        branchId = branchCtx.BranchId,
                        branch_id = branchCtx.BranchId,
                        branchName = branchCtx.BranchName,
                        branch_name = branchCtx.BranchName,
                        branchLatitude = branchCtx.AssignedBranch?.Latitude ?? 0,
                        branchLongitude = branchCtx.AssignedBranch?.Longitude ?? 0,
                        branchRadius = branchCtx.AssignedBranch?.Radius ?? 150,
                        isWfhAllowed = branchCtx.IsWfhAllowed ?? true,
                        is_wfh_allowed = branchCtx.IsWfhAllowed ?? true,
                        shiftTiming = branchCtx.ShiftTiming,
                        branch = branchDto,
                        details = branchCtx.RawProfile
                    }
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading profile: " + ex.Message });
            }
        }

        // ====================================================================
        // 2. OFFICE HUBS & GEOFENCE
        // ====================================================================

        /// <summary>
        /// Get list of active office branches / hubs with coordinates and geofence radius,
        /// along with the authenticated user's assigned branch.
        /// Route: GET /api/mobile/branches
        /// </summary>
        [HttpGet("branches")]
        public async Task<IActionResult> GetBranches()
        {
            var token = GetBearerToken();
            try
            {
                var branches = await LoadBranchesAsync(token);
                UserBranchContext? userBranchCtx = null;
                if (!string.IsNullOrEmpty(token))
                {
                    var (userId, username, _, tenantId) = GetUserContextFromToken(token);
                    if (!string.IsNullOrEmpty(userId) || !string.IsNullOrEmpty(username))
                    {
                        userBranchCtx = await ResolveUserBranchContextAsync(token, userId, username, tenantId);
                    }
                }

                return Ok(new
                {
                    success = true,
                    assignedBranchId = userBranchCtx?.BranchId ?? "",
                    assignedBranchName = userBranchCtx?.BranchName ?? "",
                    assignedBranch = BuildBranchDto(userBranchCtx?.AssignedBranch),
                    branches = branches.Select(BuildBranchDto).ToList()
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading branches: " + ex.Message });
            }
        }

        /// <summary>
        /// Verify whether user's current GPS coordinates fall within their assigned office branch radius
        /// (or any active branch if no specific branch is assigned).
        /// Route: POST /api/mobile/attendance/verify-geofence
        /// </summary>
        [HttpPost("attendance/verify-geofence")]
        public async Task<IActionResult> VerifyGeofence([FromBody] GeofenceCheckRequest request)
        {
            if (request == null || (Math.Abs(request.Latitude) < 0.0001 && Math.Abs(request.Longitude) < 0.0001))
            {
                return BadRequest(new { success = false, message = "Valid latitude and longitude are required." });
            }

            var token = GetBearerToken();
            try
            {
                UserBranchContext? userCtx = null;
                List<BranchInfo> branches;
                if (!string.IsNullOrEmpty(token))
                {
                    var (userId, username, _, tenantId) = GetUserContextFromToken(token);
                    userCtx = await ResolveUserBranchContextAsync(token, userId, username, tenantId);
                    branches = userCtx.AllBranches;
                }
                else
                {
                    branches = await LoadBranchesAsync(token);
                }

                BranchInfo? targetBranch = null;
                if (!string.IsNullOrWhiteSpace(request.BranchId))
                {
                    targetBranch = branches.FirstOrDefault(b => string.Equals(b.Id, request.BranchId.Trim(), StringComparison.OrdinalIgnoreCase));
                }
                targetBranch ??= userCtx?.AssignedBranch;

                // 1. Strict check against user's assigned branch if configured
                if (targetBranch != null && targetBranch.HasValidCoordinates)
                {
                    var dist = CalculateDistanceMeters(request.Latitude, request.Longitude, targetBranch.Latitude, targetBranch.Longitude);
                    bool isInside = targetBranch.IsActive && dist <= targetBranch.Radius;

                    return Ok(new
                    {
                        success = true,
                        isWithinOffice = isInside,
                        distanceMeters = Math.Round(dist, 1),
                        nearestDistanceMeters = Math.Round(dist, 1),
                        allowedRadiusMeters = targetBranch.Radius,
                        assignedBranchId = targetBranch.Id,
                        assignedBranchName = targetBranch.Name,
                        matchedBranchId = isInside ? targetBranch.Id : "",
                        matchedBranchName = isInside ? targetBranch.Name : "",
                        branch = BuildBranchDto(targetBranch),
                        isWfhAllowed = userCtx?.IsWfhAllowed ?? true,
                        message = !targetBranch.IsActive
                            ? $"Your assigned branch '{targetBranch.Name}' is currently inactive."
                            : (isInside
                                ? $"Within permitted radius ({Math.Round(dist)}m / {targetBranch.Radius}m) of {targetBranch.Name}."
                                : $"Outside your assigned branch '{targetBranch.Name}' radius ({Math.Round(dist)}m away, allowed: {targetBranch.Radius}m).")
                    });
                }

                // 2. Fallback: no assigned branch -> check all active branches
                var activeBranches = branches.Where(b => b.IsActive && b.HasValidCoordinates).ToList();
                if (activeBranches.Count == 0)
                {
                    return Ok(new { success = true, isWithinOffice = false, message = "No active office branches with GPS coordinates found." });
                }

                bool anyInside = false;
                BranchInfo? nearestBranch = null;
                BranchInfo? matchedBranch = null;
                double minDistance = double.MaxValue;

                foreach (var b in activeBranches)
                {
                    var dist = CalculateDistanceMeters(request.Latitude, request.Longitude, b.Latitude, b.Longitude);
                    if (dist < minDistance)
                    {
                        minDistance = dist;
                        nearestBranch = b;
                    }
                    if (dist <= b.Radius && matchedBranch == null)
                    {
                        anyInside = true;
                        matchedBranch = b;
                    }
                }

                var refBranch = matchedBranch ?? nearestBranch;
                return Ok(new
                {
                    success = true,
                    isWithinOffice = anyInside,
                    distanceMeters = Math.Round(minDistance, 1),
                    nearestDistanceMeters = Math.Round(minDistance, 1),
                    allowedRadiusMeters = refBranch?.Radius ?? 150,
                    assignedBranchId = userCtx?.BranchId ?? "",
                    assignedBranchName = userCtx?.BranchName ?? "",
                    matchedBranchId = matchedBranch?.Id ?? "",
                    matchedBranchName = matchedBranch?.Name ?? "",
                    branch = BuildBranchDto(refBranch),
                    isWfhAllowed = userCtx?.IsWfhAllowed ?? true,
                    message = anyInside
                        ? $"Within permitted radius of {matchedBranch!.Name}."
                        : $"Outside office radius (Nearest: {nearestBranch?.Name}, {Math.Round(minDistance)}m away)."
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Geofence check error: " + ex.Message });
            }
        }

        // ====================================================================
        // 3. ATTENDANCE (Punch In, Punch Out, Today, History, Office Time)
        // ====================================================================

        /// <summary>
        /// Get shift timing, grace time, and late cutoff parameters.
        /// Route: GET /api/mobile/attendance/office-time
        /// </summary>
        [HttpGet("attendance/office-time")]
        public async Task<IActionResult> GetOfficeTime()
        {
            var token = GetBearerToken();
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_OFFICE_TIME"
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new { success = true, officeTime = res });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading office timing: " + ex.Message });
            }
        }

        /// <summary>
        /// Get today's attendance status and assigned branch context for the authenticated user.
        /// Route: GET /api/mobile/attendance/today
        /// </summary>
        [HttpGet("attendance/today")]
        public async Task<IActionResult> GetTodayAttendance([FromQuery] string? date = null)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            var (userId, username, _, tenantId) = GetUserContextFromToken(token);
            var targetDate = string.IsNullOrWhiteSpace(date) ? DateTime.Today.ToString("yyyy-MM-dd") : date.Trim();

            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_TODAY_ATTENDANCE",
                    parm01 = username,
                    parm02 = targetDate
                };

                var res = await _apiService.FetchDataAsync(req, token);
                var branchCtx = await ResolveUserBranchContextAsync(token, userId, username, tenantId);

                return Ok(new
                {
                    success = true,
                    date = targetDate,
                    username = username,
                    branchId = branchCtx.BranchId,
                    branchName = branchCtx.BranchName,
                    branch = BuildBranchDto(branchCtx.AssignedBranch),
                    isWfhAllowed = branchCtx.IsWfhAllowed ?? true,
                    attendance = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading today's attendance: " + ex.Message });
            }
        }

        /// <summary>
        /// Clock in / Punch in attendance with mandatory branch geofence verification (unless WFH is allowed & requested).
        /// Route: POST /api/mobile/attendance/punch-in
        /// </summary>
        [HttpPost("attendance/punch-in")]
        public async Task<IActionResult> PunchIn([FromBody] AttendancePunchRequest request)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            var (userId, username, _, tenantId) = GetUserContextFromToken(token);
            if (request == null)
            {
                return BadRequest(new { success = false, message = "Punch request payload is required." });
            }

            try
            {
                var branchCtx = await ResolveUserBranchContextAsync(token, userId, username, tenantId);
                var geoCheck = ValidateAttendanceGeofence(branchCtx, request.Latitude, request.Longitude, request.BranchId, request.IsWfh);
                if (!geoCheck.Allowed)
                {
                    return BadRequest(new
                    {
                        success = false,
                        isWithinOffice = false,
                        distanceMeters = Math.Round(geoCheck.DistanceMeters, 1),
                        allowedRadiusMeters = geoCheck.TargetBranch?.Radius ?? 150,
                        branchId = geoCheck.TargetBranch?.Id ?? branchCtx.BranchId,
                        branchName = geoCheck.TargetBranch?.Name ?? branchCtx.BranchName,
                        message = geoCheck.ErrorMessage
                    });
                }

                var effectiveBranchId = !string.IsNullOrWhiteSpace(request.BranchId)
                    ? request.BranchId.Trim()
                    : (geoCheck.TargetBranch?.Id ?? branchCtx.BranchId);

                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "CHECK_IN",
                    parm01 = !string.IsNullOrEmpty(username) ? username : userId,
                    parm02 = DateTime.UtcNow.ToString("o"),
                    parm03 = request.Latitude.ToString("F6", System.Globalization.CultureInfo.InvariantCulture),
                    parm04 = request.Longitude.ToString("F6", System.Globalization.CultureInfo.InvariantCulture),
                    parm05 = request.IsWfh ? "1" : "0",
                    parm06 = effectiveBranchId,
                    Desc01 = request.Remarks ?? ""
                };

                var res = await _apiService.FetchDataAsync(req, token);
                var dbErr = PermissionHelper.ExtractErrorMessage(res);
                if (!string.IsNullOrEmpty(dbErr))
                {
                    return BadRequest(new { success = false, message = dbErr, result = res });
                }

                return Ok(new
                {
                    success = true,
                    message = "Clock-in recorded successfully! HR verification pending.",
                    time = DateTime.Now.ToString("hh:mm tt"),
                    date = DateTime.Today.ToString("yyyy-MM-dd"),
                    isWfh = request.IsWfh,
                    isWithinOffice = !request.IsWfh,
                    distanceMeters = Math.Round(geoCheck.DistanceMeters, 1),
                    branchId = effectiveBranchId,
                    branchName = geoCheck.TargetBranch?.Name ?? branchCtx.BranchName,
                    result = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Punch-in error: " + ex.Message });
            }
        }

        /// <summary>
        /// Clock out / Punch out attendance with mandatory branch geofence verification (unless WFH is allowed & requested).
        /// Route: POST /api/mobile/attendance/punch-out
        /// </summary>
        [HttpPost("attendance/punch-out")]
        public async Task<IActionResult> PunchOut([FromBody] AttendancePunchRequest request)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            var (userId, username, _, tenantId) = GetUserContextFromToken(token);
            if (request == null)
            {
                return BadRequest(new { success = false, message = "Punch request payload is required." });
            }

            try
            {
                var branchCtx = await ResolveUserBranchContextAsync(token, userId, username, tenantId);
                var geoCheck = ValidateAttendanceGeofence(branchCtx, request.Latitude, request.Longitude, request.BranchId, request.IsWfh);
                if (!geoCheck.Allowed)
                {
                    return BadRequest(new
                    {
                        success = false,
                        isWithinOffice = false,
                        distanceMeters = Math.Round(geoCheck.DistanceMeters, 1),
                        allowedRadiusMeters = geoCheck.TargetBranch?.Radius ?? 150,
                        branchId = geoCheck.TargetBranch?.Id ?? branchCtx.BranchId,
                        branchName = geoCheck.TargetBranch?.Name ?? branchCtx.BranchName,
                        message = geoCheck.ErrorMessage
                    });
                }

                var effectiveBranchId = !string.IsNullOrWhiteSpace(request.BranchId)
                    ? request.BranchId.Trim()
                    : (geoCheck.TargetBranch?.Id ?? branchCtx.BranchId);

                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "CHECK_OUT",
                    parm01 = !string.IsNullOrEmpty(username) ? username : userId,
                    parm02 = DateTime.UtcNow.ToString("o"),
                    parm03 = request.Latitude.ToString("F6", System.Globalization.CultureInfo.InvariantCulture),
                    parm04 = request.Longitude.ToString("F6", System.Globalization.CultureInfo.InvariantCulture),
                    parm05 = request.IsWfh ? "1" : "0",
                    parm06 = effectiveBranchId,
                    Desc01 = request.Remarks ?? ""
                };

                var res = await _apiService.FetchDataAsync(req, token);
                var dbErr = PermissionHelper.ExtractErrorMessage(res);
                if (!string.IsNullOrEmpty(dbErr))
                {
                    return BadRequest(new { success = false, message = dbErr, result = res });
                }

                return Ok(new
                {
                    success = true,
                    message = "Clock-out recorded successfully! HR verification pending.",
                    time = DateTime.Now.ToString("hh:mm tt"),
                    date = DateTime.Today.ToString("yyyy-MM-dd"),
                    isWfh = request.IsWfh,
                    isWithinOffice = !request.IsWfh,
                    distanceMeters = Math.Round(geoCheck.DistanceMeters, 1),
                    branchId = effectiveBranchId,
                    branchName = geoCheck.TargetBranch?.Name ?? branchCtx.BranchName,
                    result = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Punch-out error: " + ex.Message });
            }
        }

        /// <summary>
        /// Get monthly or historical attendance logs for the employee.
        /// Route: GET /api/mobile/attendance/history
        /// </summary>
        [HttpGet("attendance/history")]
        public async Task<IActionResult> GetAttendanceHistory([FromQuery] string? month = null, [FromQuery] string? year = null)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            var (userId, username, role, _) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_ATTENDANCE_LOGS",
                    parm01 = !string.IsNullOrEmpty(username) ? username : userId,
                    parm02 = month ?? DateTime.Now.Month.ToString(),
                    parm03 = year ?? DateTime.Now.Year.ToString(),
                    parm05 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    logs = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading attendance history: " + ex.Message });
            }
        }

        // ====================================================================
        // 4. LEAVES MANAGEMENT
        // ====================================================================

        /// <summary>
        /// Get leave request history and status for the current user.
        /// Route: GET /api/mobile/leaves
        /// </summary>
        [HttpGet("leaves")]
        public async Task<IActionResult> GetLeaves()
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            var (userId, username, role, _) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_LEAVES",
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm05 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    leaves = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading leaves: " + ex.Message });
            }
        }

        /// <summary>
        /// Submit a new leave application (Full day or Short Leave / Late Pass / Early Exit).
        /// Route: POST /api/mobile/leaves/apply
        /// </summary>
        [HttpPost("leaves/apply")]
        public async Task<IActionResult> ApplyLeave([FromBody] ApplyLeaveRequest request)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            if (request == null)
            {
                return BadRequest(new { success = false, message = "Leave request payload is required." });
            }

            // Detect if this is a Short Leave (Late Arrival / Early Departure)
            bool isShortLeave = request.IsShortLeave
                || !string.IsNullOrWhiteSpace(request.ShortLeaveType)
                || (!string.IsNullOrEmpty(request.LeaveType) && request.LeaveType.Contains("Short", StringComparison.OrdinalIgnoreCase));

            string fromDate = !string.IsNullOrWhiteSpace(request.FromDate) ? request.FromDate.Trim() : DateTime.Today.ToString("yyyy-MM-dd");
            string toDate = !string.IsNullOrWhiteSpace(request.ToDate) ? request.ToDate.Trim() : fromDate;
            string leaveType = !string.IsNullOrWhiteSpace(request.LeaveType) ? request.LeaveType.Trim() : "Casual";

            if (isShortLeave)
            {
                string shortMode = request.ShortLeaveType?.ToUpperInvariant() == "EARLY_DEPARTURE"
                    ? "Early Departure"
                    : "Late Arrival";
                leaveType = $"Short Leave ({shortMode})";
                toDate = fromDate; // Short leave is for a single date
            }

            var (userId, username, _, _) = GetUserContextFromToken(token);
            try
            {
                string reasonText = request.Reason?.Trim() ?? (isShortLeave ? "Short leave pass" : "Personal leave");
                if (!string.IsNullOrWhiteSpace(request.ExpectedTime))
                {
                    reasonText += $" [Expected Time: {request.ExpectedTime.Trim()}]";
                }

                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "APPLY_LEAVE",
                    parm01 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm02 = leaveType,
                    parm03 = fromDate,
                    parm04 = toDate,
                    parm05 = request.ExpectedTime ?? "",
                    parm06 = reasonText
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    message = isShortLeave
                        ? "Short leave application submitted successfully. Late/Early penalties will be waived once approved."
                        : "Leave application submitted successfully for review.",
                    isShortLeave = isShortLeave,
                    leaveType = leaveType,
                    fromDate = fromDate,
                    toDate = toDate,
                    expectedTime = request.ExpectedTime,
                    result = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error applying for leave: " + ex.Message });
            }
        }

        /// <summary>
        /// Approve or reject leave application and send SMTP email notification to employee.
        /// Route: POST /api/mobile/leaves/update-status
        /// </summary>
        [HttpPost("leaves/update-status")]
        public async Task<IActionResult> UpdateLeaveStatus([FromBody] UpdateLeaveStatusRequest request)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            if (request == null || string.IsNullOrWhiteSpace(request.LeaveId))
            {
                return BadRequest(new { success = false, message = "LeaveId is required." });
            }

            var (userId, username, role, _) = GetUserContextFromToken(token);
            try
            {
                string status = (request.Status?.Trim().ToUpperInvariant() == "APPROVED" || request.IsApprove == true) ? "APPROVED" : "REJECTED";
                string approverName = !string.IsNullOrEmpty(username) ? username : (!string.IsNullOrEmpty(role) ? role : "HR / Management");
                string remarks = !string.IsNullOrWhiteSpace(request.Remarks)
                    ? request.Remarks.Trim()
                    : $"{(status == "APPROVED" ? "Approved" : "Rejected")} via Mobile API by {approverName}";

                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "UPDATE_LEAVE_STATUS",
                    parm01 = request.LeaveId.Trim(),
                    parm02 = status,
                    parm03 = remarks,
                    parm04 = userId,
                    parm05 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);

                // Asynchronously dispatch SMTP email notification to employee
                if (_emailService != null)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            string empEmail = request.EmployeeEmail?.Trim() ?? "";
                            string empName = request.EmployeeName?.Trim() ?? "Employee";

                            // If email not provided in payload, look up user
                            if (string.IsNullOrEmpty(empEmail) || !empEmail.Contains("@"))
                            {
                                string targetLookup = !string.IsNullOrEmpty(request.EmployeeId) ? request.EmployeeId : request.EmployeeName ?? "";
                                if (!string.IsNullOrEmpty(targetLookup))
                                {
                                    var uReq = new APIDataAccParms
                                    {
                                        ProcName = "sp_ticket_operations",
                                        ProcID = "GET_USERS",
                                        parm04 = targetLookup
                                    };
                                    var uRes = await _apiService.FetchDataAsync(uReq, token);
                                    if (uRes.HasValue && uRes.Value.ValueKind == JsonValueKind.Array && uRes.Value.GetArrayLength() > 0)
                                    {
                                        var first = uRes.Value[0];
                                        if (first.TryGetProperty("email", out var emP) && !string.IsNullOrWhiteSpace(emP.GetString()))
                                        {
                                            empEmail = emP.GetString()!;
                                        }
                                        if (first.TryGetProperty("name", out var nmP) && !string.IsNullOrWhiteSpace(nmP.GetString()))
                                        {
                                            empName = nmP.GetString()!;
                                        }
                                    }
                                }
                            }

                            if (!string.IsNullOrEmpty(empEmail) && empEmail.Contains("@"))
                            {
                                await _emailService.SendLeaveStatusEmailAsync(
                                    empEmail,
                                    empName,
                                    request.LeaveType ?? "Leave",
                                    request.FromDate ?? DateTime.Today.ToString("yyyy-MM-dd"),
                                    request.ToDate ?? DateTime.Today.ToString("yyyy-MM-dd"),
                                    status,
                                    remarks
                                );
                            }
                        }
                        catch { }
                    });
                }

                return Ok(new
                {
                    success = true,
                    message = $"Leave request has been {status.ToLowerInvariant()} successfully.",
                    status = status,
                    remarks = remarks,
                    result = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error updating leave status: " + ex.Message });
            }
        }

        // ====================================================================
        // 5. SUPPORT TICKETS
        // ====================================================================

        /// <summary>
        /// Get ticket queue list filtered by status and role.
        /// Route: GET /api/mobile/tickets
        /// </summary>
        [HttpGet("tickets")]
        public async Task<IActionResult> GetTickets([FromQuery] string? status = null, [FromQuery] string? priority = null)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            var (userId, username, role, tenantId) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_TICKETS",
                    ComCod = tenantId,
                    parm01 = tenantId,
                    parm02 = status ?? "",
                    parm03 = priority ?? "",
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm05 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    tickets = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading tickets: " + ex.Message });
            }
        }

        /// <summary>
        /// Get ticket details, conversation history, and task checklist by Ticket Number.
        /// Route: GET /api/mobile/tickets/{ticketNumber}
        /// </summary>
        [HttpGet("tickets/{ticketNumber}")]
        public async Task<IActionResult> GetTicketDetails(string ticketNumber)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            if (string.IsNullOrWhiteSpace(ticketNumber))
            {
                return BadRequest(new { success = false, message = "TicketNumber is required." });
            }

            var (userId, username, role, tenantId) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_TICKET_DETAILS",
                    ComCod = tenantId,
                    parm01 = ticketNumber.Trim(),
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm05 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    ticketNumber = ticketNumber,
                    details = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading ticket details: " + ex.Message });
            }
        }

        /// <summary>
        /// Create / Raise a new support ticket.
        /// Route: POST /api/mobile/tickets/create
        /// </summary>
        [HttpPost("tickets/create")]
        public async Task<IActionResult> CreateTicket([FromBody] CreateTicketRequest request)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            if (request == null || string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Description))
            {
                return BadRequest(new { success = false, message = "Title and Description are required." });
            }

            var (userId, username, role, tenantId) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "CREATE_TICKET",
                    ComCod = !string.IsNullOrEmpty(request.TenantId) ? request.TenantId : tenantId,
                    parm01 = request.ProjectId ?? "",
                    parm02 = request.Title.Trim(),
                    parm03 = request.Priority ?? "MEDIUM",
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm05 = request.ModuleId ?? "",
                    parm06 = request.Description.Trim(),
                    parm07 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    message = "Ticket created successfully.",
                    result = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error creating ticket: " + ex.Message });
            }
        }

        /// <summary>
        /// Add a reply/comment to an existing ticket.
        /// Route: POST /api/mobile/tickets/{ticketNumber}/comments
        /// </summary>
        [HttpPost("tickets/{ticketNumber}/comments")]
        public async Task<IActionResult> AddTicketComment(string ticketNumber, [FromBody] AddCommentRequest request)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            if (string.IsNullOrWhiteSpace(ticketNumber) || request == null || string.IsNullOrWhiteSpace(request.Comment))
            {
                return BadRequest(new { success = false, message = "TicketNumber and Comment are required." });
            }

            var (userId, username, role, tenantId) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "ADD_COMMENT",
                    ComCod = tenantId,
                    parm01 = ticketNumber.Trim(),
                    parm02 = request.Comment.Trim(),
                    parm06 = request.Comment.Trim(),
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm05 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    message = "Comment added successfully.",
                    result = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error posting comment: " + ex.Message });
            }
        }

        /// <summary>
        /// Upload ticket attachment or camera photo from mobile app.
        /// Route: POST /api/mobile/tickets/upload
        /// </summary>
        [HttpPost("tickets/upload")]
        [RequestSizeLimit(25 * 1024 * 1024)]
        public async Task<IActionResult> UploadTicketAttachment([FromForm] IFormFile? file)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            if (file == null || file.Length == 0)
            {
                return BadRequest(new { success = false, message = "No file received in multipart request." });
            }

            try
            {
                var webRoot = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
                var uploadsDir = Path.Combine(webRoot, "uploads", "tickets");
                if (!Directory.Exists(uploadsDir))
                {
                    Directory.CreateDirectory(uploadsDir);
                }

                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
                var safeFileName = $"upload_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}{ext}";
                var fullPath = Path.Combine(uploadsDir, safeFileName);

                using (var stream = new FileStream(fullPath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                var relativeUrl = $"/uploads/tickets/{safeFileName}";
                return Ok(new
                {
                    success = true,
                    message = "File uploaded successfully.",
                    originalName = file.FileName,
                    fileUrl = relativeUrl,
                    fileSize = file.Length
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "File upload failed: " + ex.Message });
            }
        }

        // ====================================================================
        // 6. NOTICES & ANNOUNCEMENTS
        // ====================================================================

        /// <summary>
        /// Get active company notices and announcements.
        /// Route: GET /api/mobile/notices
        /// </summary>
        [HttpGet("notices")]
        public async Task<IActionResult> GetNotices()
        {
            var token = GetBearerToken();
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_NOTICES"
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    notices = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading notices: " + ex.Message });
            }
        }

        // ====================================================================
        // 7. TASKS TRACKER
        // ====================================================================

        /// <summary>
        /// Get assigned tasks for the authenticated user.
        /// Route: GET /api/mobile/tasks
        /// </summary>
        [HttpGet("tasks")]
        public async Task<IActionResult> GetTasks()
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            var (userId, username, role, tenantId) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_TASKS",
                    ComCod = tenantId,
                    parm01 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm05 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    tasks = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading tasks: " + ex.Message });
            }
        }

        /// <summary>
        /// Update task status (TODO, IN_PROGRESS, COMPLETED).
        /// Route: POST /api/mobile/tasks/{taskId}/status
        /// </summary>
        [HttpPost("tasks/{taskId}/status")]
        public async Task<IActionResult> UpdateTaskStatus(string taskId, [FromBody] UpdateTaskStatusRequest request)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            if (string.IsNullOrWhiteSpace(taskId) || request == null || string.IsNullOrWhiteSpace(request.Status))
            {
                return BadRequest(new { success = false, message = "TaskId and Status are required." });
            }

            var (userId, username, role, tenantId) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "UPDATE_TASK_STATUS",
                    ComCod = tenantId,
                    parm01 = taskId.Trim(),
                    parm02 = request.Status.Trim().ToUpperInvariant(),
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username,
                    parm05 = role
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    message = "Task status updated successfully.",
                    result = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error updating task: " + ex.Message });
            }
        }

        // ====================================================================
        // 8. NOTIFICATIONS & FCM PUSH TOKEN
        // ====================================================================

        /// <summary>
        /// Get unread notifications for the user.
        /// Route: GET /api/mobile/notifications
        /// </summary>
        [HttpGet("notifications")]
        public async Task<IActionResult> GetNotifications()
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            var (userId, username, _, _) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "GET_NOTIFICATIONS",
                    parm04 = !string.IsNullOrEmpty(userId) ? userId : username
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    notifications = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error loading notifications: " + ex.Message });
            }
        }

        /// <summary>
        /// Register FCM device token for mobile push notifications.
        /// Route: POST /api/mobile/notifications/register-token
        /// </summary>
        [HttpPost("notifications/register-token")]
        public async Task<IActionResult> RegisterFcmToken([FromBody] RegisterFcmTokenRequest request)
        {
            var token = GetBearerToken();
            if (string.IsNullOrEmpty(token))
            {
                return Unauthorized(new { success = false, message = "Authorization token missing." });
            }

            if (request == null || string.IsNullOrWhiteSpace(request.FcmToken))
            {
                return BadRequest(new { success = false, message = "FcmToken is required." });
            }

            var (userId, username, _, _) = GetUserContextFromToken(token);
            try
            {
                var req = new APIDataAccParms
                {
                    ProcName = "sp_ticket_operations",
                    ProcID = "REGISTER_FCM_TOKEN",
                    parm01 = request.FcmToken.Trim(),
                    parm08 = !string.IsNullOrEmpty(userId) ? userId : username
                };

                var res = await _apiService.FetchDataAsync(req, token);
                return Ok(new
                {
                    success = true,
                    message = "FCM push token registered successfully.",
                    result = res
                });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Error registering FCM token: " + ex.Message });
            }
        }
    }

    // ========================================================================
    // REQUEST DTO MODELS
    // ========================================================================

    public class MobileLoginRequest
    {
        public string? Username { get; set; }
        public string? UserId { get; set; }
        public string? Email { get; set; }
        public string Password { get; set; } = "";
    }

    public class GeofenceCheckRequest
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public string? BranchId { get; set; }
    }

    public class AttendancePunchRequest
    {
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public string? BranchId { get; set; }
        public bool IsWfh { get; set; } = false;
        public string? Remarks { get; set; }
    }

    public class ApplyLeaveRequest
    {
        public string LeaveType { get; set; } = "Casual";
        public string FromDate { get; set; } = "";
        public string ToDate { get; set; } = "";
        public string? Reason { get; set; }
        public bool IsShortLeave { get; set; } = false;
        public string? ShortLeaveType { get; set; } // "LATE_ARRIVAL" or "EARLY_DEPARTURE"
        public string? ExpectedTime { get; set; } // e.g. "12:00 PM" or "04:30 PM"
    }

    public class UpdateLeaveStatusRequest
    {
        public string LeaveId { get; set; } = "";
        public string? Status { get; set; } // "APPROVED" or "REJECTED"
        public bool? IsApprove { get; set; }
        public string? Remarks { get; set; }
        public string? EmployeeId { get; set; }
        public string? EmployeeName { get; set; }
        public string? EmployeeEmail { get; set; }
        public string? LeaveType { get; set; }
        public string? FromDate { get; set; }
        public string? ToDate { get; set; }
    }

    public class CreateTicketRequest
    {
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string? Priority { get; set; } = "MEDIUM";
        public string? ProjectId { get; set; }
        public string? ModuleId { get; set; }
        public string? TenantId { get; set; }
    }

    public class AddCommentRequest
    {
        public string Comment { get; set; } = "";
    }

    public class UpdateTaskStatusRequest
    {
        public string Status { get; set; } = "COMPLETED";
    }

    public class RegisterFcmTokenRequest
    {
        public string FcmToken { get; set; } = "";
    }
}
