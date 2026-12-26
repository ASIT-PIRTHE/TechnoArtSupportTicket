using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;

namespace TechnoArtSupportTicketFrontEnd.Services
{
    public sealed class EffectivePermission
    {
        public bool CanView { get; init; }
        public bool CanEdit { get; init; }
        public bool CanDelete { get; init; }
        public bool CanApprove { get; init; }

        public static EffectivePermission Full() => new() { CanView = true, CanEdit = true, CanDelete = true, CanApprove = true };
        public static EffectivePermission None() => new() { CanView = false, CanEdit = false, CanDelete = false, CanApprove = false };
    }

    public sealed record ModuleFallbackRule(string ViewRoles, string EditRoles, string DeleteRoles, string ApproveRoles);

    /// <summary>
    /// Single source of truth for menu visibility AND page-level authorization across the application.
    /// Reads dynamic role & user overrides from sp_permission_operations (GET_USER_PERMISSIONS)
    /// and aligns NavMenu with every Razor page so direct URL access cannot bypass Menu Permissions.
    /// </summary>
    public class PagePermissionService
    {
        private readonly ApiService _api;
        private readonly AuthenticationStateProvider _authStateProvider;

        private bool _loaded;
        private string _cachedUserId = string.Empty;
        private string _cachedRole = string.Empty;
        private readonly SemaphoreSlim _loadLock = new(1, 1);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, EffectivePermission> _dbPermissions = new(StringComparer.OrdinalIgnoreCase);

        public static readonly Dictionary<string, ModuleFallbackRule> DefaultRules = new(StringComparer.OrdinalIgnoreCase)
        {
            ["CLIENTS"]              = new("SuperAdmin,MD", "SuperAdmin,MD", "SuperAdmin,MD", "SuperAdmin,MD"),
            ["USERS"]                = new("SuperAdmin,MD,HRManager,ProjectManager", "SuperAdmin,MD,HRManager", "SuperAdmin,MD", "SuperAdmin,MD,HRManager"),
            ["COMPANY_USERS"]        = new("SuperAdmin,MD,ClientAdmin", "SuperAdmin,MD,ClientAdmin", "SuperAdmin,MD", "SuperAdmin,MD,ClientAdmin"),
            ["ATTENDANCE_TERMINAL"]  = new("SuperAdmin,MD,HRManager,SupportManager,ProjectManager,AccountsOfficer,TeamMember", "SuperAdmin,MD,HRManager,SupportManager,ProjectManager,AccountsOfficer,TeamMember", "SuperAdmin,MD", "SuperAdmin,MD,HRManager"),
            ["ATTENDANCE_APPROVALS"] = new("SuperAdmin,MD,HRManager,SupportManager", "SuperAdmin,MD,HRManager,SupportManager", "SuperAdmin,MD", "SuperAdmin,MD,HRManager,SupportManager"),
            ["OFFICE_HUBS"]          = new("SuperAdmin,MD", "SuperAdmin,MD", "SuperAdmin,MD", "SuperAdmin,MD"),
            ["OFFICE_TIMING"]        = new("SuperAdmin,MD,HRManager", "SuperAdmin,MD,HRManager", "SuperAdmin,MD", "SuperAdmin,MD,HRManager"),
            ["LEAVES"]               = new("SuperAdmin,MD,HRManager,AccountsOfficer,SupportManager,ProjectManager,TeamMember", "SuperAdmin,MD,HRManager,AccountsOfficer,SupportManager,ProjectManager,TeamMember", "SuperAdmin,MD,HRManager", "SuperAdmin,MD,HRManager"),
            ["REPORTS"]              = new("SuperAdmin,MD,HRManager,AccountsOfficer", "SuperAdmin,MD,HRManager", "SuperAdmin,MD", "SuperAdmin,MD,HRManager"),
            ["NOTICES"]              = new("SuperAdmin,MD,HRManager,AccountsOfficer,SupportManager,ProjectManager,TeamMember", "SuperAdmin,MD,HRManager", "SuperAdmin,MD,HRManager", "SuperAdmin,MD,HRManager"),
            ["PERMISSIONS"]          = new("SuperAdmin,MD", "SuperAdmin,MD", "SuperAdmin,MD", "SuperAdmin,MD"),
            ["EXECUTIVE_REPORTS"]    = new("SuperAdmin,MD", "SuperAdmin,MD", "SuperAdmin,MD", "SuperAdmin,MD"),
            ["PROJECTS"]             = new("SuperAdmin,MD,ProjectManager,SupportManager,ClientAdmin,ClientUser", "SuperAdmin,MD,ProjectManager", "SuperAdmin,MD", "SuperAdmin,MD"),
            ["TICKETS"]              = new("SuperAdmin,MD,ProjectManager,SupportManager", "SuperAdmin,MD,ProjectManager,SupportManager", "SuperAdmin,MD", "SuperAdmin,MD,ProjectManager,SupportManager"),
            ["TEAM_WORKLOAD"]        = new("SuperAdmin,MD,ProjectManager,SupportManager", "SuperAdmin,MD,ProjectManager,SupportManager", "SuperAdmin,MD", "SuperAdmin,MD"),
            ["RAISE_TICKET"]         = new("SuperAdmin,MD,ProjectManager,SupportManager,ClientAdmin,ClientUser,TeamMember", "SuperAdmin,MD,ProjectManager,SupportManager,ClientAdmin,ClientUser,TeamMember", "SuperAdmin,MD", "SuperAdmin,MD"),
            ["MY_TICKETS"]           = new("SuperAdmin,MD,ProjectManager,SupportManager,ClientAdmin,ClientUser,TeamMember", "SuperAdmin,MD,ProjectManager,SupportManager,ClientAdmin,ClientUser,TeamMember", "SuperAdmin,MD", "SuperAdmin,MD"),
            ["MY_TASKS"]             = new("SuperAdmin,MD,ProjectManager,SupportManager,TeamMember,HRManager,AccountsOfficer", "SuperAdmin,MD,ProjectManager,SupportManager,TeamMember", "SuperAdmin,MD", "SuperAdmin,MD")
        };

        public PagePermissionService(ApiService api, AuthenticationStateProvider authStateProvider)
        {
            _api = api;
            _authStateProvider = authStateProvider;
        }

        public void InvalidateCache()
        {
            _loaded = false;
            _dbPermissions.Clear();
        }

        public async Task<EffectivePermission> GetPermissionAsync(string moduleKeys, string? fallbackViewRoles = null)
        {
            var authState = await _authStateProvider.GetAuthenticationStateAsync();
            var user = authState.User;
            if (user.Identity?.IsAuthenticated != true)
                return EffectivePermission.None();

            var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? string.Empty;
            var role = user.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty;

            if (string.Equals(role, "SuperAdmin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(role, "MD", StringComparison.OrdinalIgnoreCase))
            {
                return EffectivePermission.Full();
            }

            await EnsureLoadedAsync(userId, role);

            var keys = (moduleKeys ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (keys.Length == 0)
                return EffectivePermission.Full();

            bool canView = false, canEdit = false, canDelete = false, canApprove = false;

            foreach (var key in keys)
            {
                var perm = EvaluateSingleKey(key, role, fallbackViewRoles, _dbPermissions);
                canView |= perm.CanView;
                canEdit |= perm.CanEdit;
                canDelete |= perm.CanDelete;
                canApprove |= perm.CanApprove;
            }

            return new EffectivePermission
            {
                CanView = canView,
                CanEdit = canEdit,
                CanDelete = canDelete,
                CanApprove = canApprove
            };
        }

        /// <summary>
        /// Pure, unit-testable permission evaluator.
        /// If an explicit DB rule exists for moduleKey, it is authoritative (allows granting to custom roles AND revoking from built-in roles).
        /// Otherwise falls back to DefaultRules / fallbackViewRoles.
        /// </summary>
        public static EffectivePermission EvaluateSingleKey(
            string moduleKey,
            string userRole,
            string? fallbackViewRoles,
            IReadOnlyDictionary<string, EffectivePermission>? dbPermissions)
        {
            if (string.Equals(userRole, "SuperAdmin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(userRole, "MD", StringComparison.OrdinalIgnoreCase))
            {
                return EffectivePermission.Full();
            }

            if (dbPermissions != null && dbPermissions.TryGetValue(moduleKey, out var explicitPerm))
            {
                return explicitPerm;
            }

            if (DefaultRules.TryGetValue(moduleKey, out var rule))
            {
                var viewCsv = !string.IsNullOrWhiteSpace(fallbackViewRoles) ? fallbackViewRoles : rule.ViewRoles;
                return new EffectivePermission
                {
                    CanView = RoleInCsv(userRole, viewCsv),
                    CanEdit = RoleInCsv(userRole, rule.EditRoles),
                    CanDelete = RoleInCsv(userRole, rule.DeleteRoles),
                    CanApprove = RoleInCsv(userRole, rule.ApproveRoles)
                };
            }

            bool fallbackAllowed = !string.IsNullOrWhiteSpace(fallbackViewRoles) && RoleInCsv(userRole, fallbackViewRoles);
            return new EffectivePermission
            {
                CanView = fallbackAllowed,
                CanEdit = fallbackAllowed,
                CanDelete = false,
                CanApprove = false
            };
        }

        public static bool RoleInCsv(string? role, string? csvRoles)
        {
            if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(csvRoles)) return false;
            var r = role.Trim();
            foreach (var part in csvRoles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(part, r, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private async Task EnsureLoadedAsync(string userId, string role)
        {
            if (_loaded && string.Equals(_cachedUserId, userId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(_cachedRole, role, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await _loadLock.WaitAsync();
            try
            {
                if (_loaded && string.Equals(_cachedUserId, userId, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(_cachedRole, role, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _dbPermissions.Clear();
                _cachedUserId = userId;
                _cachedRole = role;

                if (string.IsNullOrEmpty(userId) && string.IsNullOrEmpty(role))
                {
                    _loaded = true;
                    return;
                }

                try
                {
                    var res = await _api.FetchDataAsync(new APIDataAccParms
                    {
                        ProcName = "sp_permission_operations",
                        ProcID = "GET_USER_PERMISSIONS",
                        parm01 = userId,
                        parm02 = role,
                        parm05 = role
                    });

                    if (res.HasValue)
                    {
                        PermissionHelper.ExtractObjects(res.Value, item =>
                        {
                            var key = PermissionHelper.GetString(item, "module_key", "ModuleKey");
                            if (string.IsNullOrEmpty(key)) return;

                            _dbPermissions[key] = new EffectivePermission
                            {
                                CanView = PermissionHelper.GetBool(item, false, "can_view", "CanView"),
                                CanEdit = PermissionHelper.GetBool(item, false, "can_edit", "CanEdit"),
                                CanDelete = PermissionHelper.GetBool(item, false, "can_delete", "CanDelete"),
                                CanApprove = PermissionHelper.GetBool(item, false, "can_approve", "CanApprove")
                            };
                        });
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("PagePermissionService load warning: " + ex.Message);
                }
                finally
                {
                    _loaded = true;
                }
            }
            finally
            {
                _loadLock.Release();
            }
        }
    }
}
