using System.Globalization;
using System.Text.Json;

namespace TechnoArtSupportTicketFrontEnd.Services
{
    /// <summary>
    /// Centralized JSON extraction & project/module assignment permission evaluator.
    /// Ensures ticket & task assignee lists and assignment actions strictly enforce
    /// active internal staff status + project access + module access.
    /// </summary>
    public static class PermissionHelper
    {
        public static bool TryGetPropertyCI(JsonElement el, string name, out JsonElement value)
        {
            value = default;
            if (el.ValueKind != JsonValueKind.Object) return false;
            if (el.TryGetProperty(name, out value)) return true;
            foreach (var prop in el.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
            return false;
        }

        public static string GetString(JsonElement el, params string[] names)
        {
            if (el.ValueKind != JsonValueKind.Object) return "";
            foreach (var name in names)
            {
                if (TryGetPropertyCI(el, name, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Null || prop.ValueKind == JsonValueKind.Undefined)
                        continue;

                    var s = prop.ValueKind switch
                    {
                        JsonValueKind.String => prop.GetString() ?? "",
                        JsonValueKind.Number => prop.ToString(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        _ => prop.ToString()
                    };
                    if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
                }
            }
            return "";
        }

        public static string GetString(JsonElement? el, params string[] names)
            => el.HasValue ? GetString(el.Value, names) : "";

        public static bool GetBool(JsonElement el, bool defaultValue, params string[] names)
        {
            if (el.ValueKind != JsonValueKind.Object) return defaultValue;
            foreach (var name in names)
            {
                if (TryGetPropertyCI(el, name, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.True) return true;
                    if (prop.ValueKind == JsonValueKind.False) return false;
                    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var l)) return l != 0;
                    if (prop.ValueKind == JsonValueKind.String)
                    {
                        var s = prop.GetString()?.Trim();
                        if (string.IsNullOrEmpty(s)) continue;
                        if (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "yes", StringComparison.OrdinalIgnoreCase)) return true;
                        if (s == "0" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "no", StringComparison.OrdinalIgnoreCase)) return false;
                    }
                }
            }
            return defaultValue;
        }

        public static double GetDouble(JsonElement el, double defaultValue, params string[] names)
        {
            if (el.ValueKind != JsonValueKind.Object) return defaultValue;
            foreach (var name in names)
            {
                if (TryGetPropertyCI(el, name, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d)) return d;
                    if (prop.ValueKind == JsonValueKind.String)
                    {
                        var s = prop.GetString()?.Trim().Replace(',', '.');
                        if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                            return parsed;
                    }
                }
            }
            return defaultValue;
        }

        public static int GetInt(JsonElement el, int defaultValue, params string[] names)
        {
            if (el.ValueKind != JsonValueKind.Object) return defaultValue;
            foreach (var name in names)
            {
                if (TryGetPropertyCI(el, name, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var i)) return i;
                    if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d)) return (int)Math.Round(d);
                    if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString()?.Trim(), out var parsed)) return parsed;
                }
            }
            return defaultValue;
        }

        public static void ExtractObjects(JsonElement element, Action<JsonElement> onObject)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                var raw = element.GetString()?.Trim();
                if (!string.IsNullOrEmpty(raw) && ((raw.StartsWith("[") && raw.EndsWith("]")) || (raw.StartsWith("{") && raw.EndsWith("}"))))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(raw);
                        ExtractObjects(doc.RootElement.Clone(), onObject);
                        return;
                    }
                    catch { }
                }
                return;
            }

            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    ExtractObjects(item, onObject);
                }
                return;
            }

            if (element.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyCI(element, "result_json", out var rj) && rj.ValueKind == JsonValueKind.String)
                {
                    ExtractObjects(rj, onObject);
                    return;
                }

                foreach (var envelope in new[] { "Table", "Table1", "data", "items", "rows", "results" })
                {
                    if (TryGetPropertyCI(element, envelope, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray())
                        {
                            ExtractObjects(item, onObject);
                        }
                        return;
                    }
                }

                if (TryGetPropertyCI(element, "error", out var err) && err.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(err.GetString()))
                {
                    return;
                }

                onObject(element);
            }
        }

        public static string ExtractErrorMessage(JsonElement? res)
        {
            if (!res.HasValue) return "";
            var el = res.Value;
            if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() > 0) el = el[0];
            if (el.ValueKind != JsonValueKind.Object) return "";

            if (TryGetPropertyCI(el, "error", out var e) && e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                return e.GetString()!;
            if (TryGetPropertyCI(el, "errormessage", out var em) && em.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(em.GetString()))
                return em.GetString()!;
            if (TryGetPropertyCI(el, "success", out var s))
            {
                bool failed = s.ValueKind == JsonValueKind.False
                    || (s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) && n == 0)
                    || (s.ValueKind == JsonValueKind.String && (s.GetString() == "0" || string.Equals(s.GetString(), "false", StringComparison.OrdinalIgnoreCase)));
                if (failed)
                {
                    var msg = GetString(el, "message", "Message", "detail", "Detail");
                    return !string.IsNullOrEmpty(msg) ? msg : "Operation rejected by server.";
                }
            }
            return "";
        }

        public static bool IsClientRole(string? role)
        {
            if (string.IsNullOrWhiteSpace(role)) return false;
            var r = role.Trim();
            return r.Equals("ClientUser", StringComparison.OrdinalIgnoreCase)
                || r.Equals("ClientAdmin", StringComparison.OrdinalIgnoreCase)
                || r.StartsWith("Client", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsActiveInternalUser(JsonElement user)
        {
            if (user.ValueKind != JsonValueKind.Object) return false;
            var role = GetString(user, "role", "Role", "system_role");
            if (IsClientRole(role)) return false;
            if (!GetBool(user, true, "is_active", "IsActive", "active")) return false;
            return true;
        }

        /// <summary>
        /// Extracts all project identifiers (IDs, codes, or names) assigned to a user object.
        /// Handles primary project_id, JSON array "projects", and comma-separated "project_ids".
        /// </summary>
        public static HashSet<string> GetUserProjectTokens(JsonElement user)
        {
            var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (user.ValueKind != JsonValueKind.Object) return tokens;

            void AddToken(string? val)
            {
                if (!string.IsNullOrWhiteSpace(val) && val.Trim() != "—" && val.Trim() != "-")
                    tokens.Add(val.Trim());
            }

            AddToken(GetString(user, "project_id", "ProjectId"));
            AddToken(GetString(user, "project_name", "ProjectName"));
            AddToken(GetString(user, "project_code", "ProjectCode"));

            ExtractCollectionTokens(user, tokens, new[] { "projects", "assigned_projects", "project_ids", "ProjectIds" },
                new[] { "project_id", "id", "ProjectId", "code", "name", "project_name" });

            return tokens;
        }

        /// <summary>
        /// Extracts all module identifiers (IDs, codes, or names) assigned to a user object.
        /// Handles primary module_id, JSON array "modules", and comma-separated "module_ids".
        /// </summary>
        public static HashSet<string> GetUserModuleTokens(JsonElement user)
        {
            var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (user.ValueKind != JsonValueKind.Object) return tokens;

            void AddToken(string? val)
            {
                if (!string.IsNullOrWhiteSpace(val) && val.Trim() != "—" && val.Trim() != "-")
                    tokens.Add(val.Trim());
            }

            AddToken(GetString(user, "module_id", "ModuleId"));
            AddToken(GetString(user, "module_name", "ModuleName"));
            AddToken(GetString(user, "module_code", "ModuleCode"));

            ExtractCollectionTokens(user, tokens, new[] { "modules", "assigned_modules", "module_ids", "ModuleIds" },
                new[] { "module_id", "id", "ModuleId", "code", "name", "module_name" });

            return tokens;
        }

        private static void ExtractCollectionTokens(JsonElement obj, HashSet<string> target, string[] arrayPropNames, string[] itemPropNames)
        {
            foreach (var propName in arrayPropNames)
            {
                if (!TryGetPropertyCI(obj, propName, out var el)) continue;

                if (el.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in el.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String || item.ValueKind == JsonValueKind.Number)
                        {
                            var v = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                            if (!string.IsNullOrWhiteSpace(v)) target.Add(v.Trim());
                        }
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var ip in itemPropNames)
                            {
                                var v = GetString(item, ip);
                                if (!string.IsNullOrWhiteSpace(v)) target.Add(v.Trim());
                            }
                        }
                    }
                }
                else if (el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString()?.Trim();
                    if (string.IsNullOrEmpty(s)) continue;

                    if (s.StartsWith("[") && s.EndsWith("]"))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(s);
                            foreach (var item in doc.RootElement.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String || item.ValueKind == JsonValueKind.Number)
                                {
                                    var v = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                                    if (!string.IsNullOrWhiteSpace(v)) target.Add(v.Trim());
                                }
                                else if (item.ValueKind == JsonValueKind.Object)
                                {
                                    foreach (var ip in itemPropNames)
                                    {
                                        var v = GetString(item, ip);
                                        if (!string.IsNullOrWhiteSpace(v)) target.Add(v.Trim());
                                    }
                                }
                            }
                            continue;
                        }
                        catch { }
                    }

                    foreach (var part in s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!string.IsNullOrWhiteSpace(part)) target.Add(part);
                    }
                }
            }
        }

        /// <summary>
        /// Strictly verifies if a user has permission to be assigned a ticket or task
        /// belonging to the specified project and (optional) module.
        /// - User must be active and internal (non-client).
        /// - If projectId or projectName is specified, user MUST have permission for that project.
        /// - If moduleId or moduleName is specified, user MUST ALSO have permission for that module.
        /// </summary>
        public static bool HasProjectAndModuleAccess(
            JsonElement user,
            string? projectId,
            string? projectName,
            string? moduleId,
            string? moduleName,
            HashSet<string>? explicitProjectMemberUserIds = null,
            Dictionary<string, HashSet<string>>? explicitUserModuleMap = null)
        {
            if (!IsActiveInternalUser(user)) return false;

            var uid = GetString(user, "user_id", "id", "UserId");
            if (string.IsNullOrEmpty(uid)) return false;

            bool requireProject = !string.IsNullOrWhiteSpace(projectId) || !string.IsNullOrWhiteSpace(projectName);
            bool requireModule = !string.IsNullOrWhiteSpace(moduleId) || !string.IsNullOrWhiteSpace(moduleName);

            if (requireProject)
            {
                bool hasProject = explicitProjectMemberUserIds != null && explicitProjectMemberUserIds.Contains(uid);
                if (!hasProject)
                {
                    var userProjects = GetUserProjectTokens(user);
                    if (!string.IsNullOrWhiteSpace(projectId) && userProjects.Contains(projectId.Trim()))
                        hasProject = true;
                    else if (!string.IsNullOrWhiteSpace(projectName) && userProjects.Contains(projectName.Trim()))
                        hasProject = true;
                }

                if (!hasProject) return false;
            }

            if (requireModule)
            {
                bool hasModule = false;
                if (explicitUserModuleMap != null && explicitUserModuleMap.TryGetValue(uid, out var mappedMods))
                {
                    if (!string.IsNullOrWhiteSpace(moduleId) && mappedMods.Contains(moduleId.Trim()))
                        hasModule = true;
                    else if (!string.IsNullOrWhiteSpace(moduleName) && mappedMods.Contains(moduleName.Trim()))
                        hasModule = true;
                }

                if (!hasModule)
                {
                    var userModules = GetUserModuleTokens(user);
                    if (!string.IsNullOrWhiteSpace(moduleId) && userModules.Contains(moduleId.Trim()))
                        hasModule = true;
                    else if (!string.IsNullOrWhiteSpace(moduleName) && userModules.Contains(moduleName.Trim()))
                        hasModule = true;
                }

                if (!hasModule) return false;
            }

            return true;
        }
    }
}
