using System.Text.Json;

namespace TechnoArtSupportTicketFrontEnd.Services
{
    public class TaskJobItem
    {
        public string JobId { get; set; } = string.Empty;
        public string JobTitle { get; set; } = string.Empty;
        public string TicketCategory { get; set; } = "General";
        public string Description { get; set; } = string.Empty;
        public bool IsActive { get; set; } = true;
        public string CreatedBy { get; set; } = string.Empty;
    }

    /// <summary>
    /// Dynamic DB-backed Predefined Task Job catalog (dbo.TaskJobs, key format: JOB-YYYY-00000001).
    /// Supports ticket-category matching, inline job creation (+), and FK linking to dbo.Tasks.JobId.
    /// Automatically uses SQL SP (sp_job_operations) with a seamless local fallback until the SQL migration runs.
    /// </summary>
    public class TaskJobService
    {
        private readonly string _fallbackFilePath;
        private readonly SemaphoreSlim _lock = new(1, 1);

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static readonly string[] TicketCategories =
        {
            "Bug / Defect",
            "Feature / Enhancement",
            "Database / Data Fix",
            "Report / Export",
            "Access / Permission",
            "Deployment / Server",
            "Support / Consultation",
            "General"
        };

        public TaskJobService(IWebHostEnvironment env)
        {
            var dataDir = Path.Combine(env.ContentRootPath, "App_Data");
            Directory.CreateDirectory(dataDir);
            _fallbackFilePath = Path.Combine(dataDir, "task_jobs_fallback.json");
        }

        /// <summary>
        /// Constructor for unit tests with explicit storage path.
        /// </summary>
        public TaskJobService(string fallbackFilePath)
        {
            var dir = Path.GetDirectoryName(fallbackFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _fallbackFilePath = fallbackFilePath;
        }

        public async Task<List<TaskJobItem>> GetJobsAsync(
            ApiService? backendApi,
            string? ticketCategory = null,
            bool includeAllCategories = false)
        {
            var dbJobs = await TryFetchFromDbAsync(backendApi);
            List<TaskJobItem> source;
            if (dbJobs != null && dbJobs.Count > 0)
            {
                source = dbJobs;
            }
            else
            {
                await _lock.WaitAsync();
                try
                {
                    source = await LoadFallbackNoLockAsync();
                }
                finally
                {
                    _lock.Release();
                }
            }

            return FilterJobsForTicketCategory(source, ticketCategory, includeAllCategories);
        }

        public async Task<(bool Success, string Message, TaskJobItem? Created)> CreateJobAsync(
            ApiService? backendApi,
            string jobTitle,
            string ticketCategory,
            string? createdBy = null,
            string? description = null)
        {
            var title = jobTitle?.Trim() ?? string.Empty;
            var category = string.IsNullOrWhiteSpace(ticketCategory) ? "General" : ticketCategory.Trim();

            if (string.IsNullOrWhiteSpace(title))
                return (false, "Job title is required.", null);
            if (title.Length > 200)
                return (false, "Job title cannot exceed 200 characters.", null);

            // 1. Try persisting directly to SQL Server (dbo.sp_job_operations -> dbo.TaskJobs)
            if (backendApi != null)
            {
                try
                {
                    var res = await backendApi.FetchDataAsync(new APIDataAccParms
                    {
                        ProcName = "sp_job_operations",
                        ProcID = "CREATE_JOB",
                        parm01 = title,
                        parm02 = category,
                        parm03 = description?.Trim() ?? string.Empty,
                        parm04 = createdBy ?? string.Empty
                    });

                    var err = PermissionHelper.ExtractErrorMessage(res);
                    if (!string.IsNullOrEmpty(err) && !err.Contains("Could not find stored procedure", StringComparison.OrdinalIgnoreCase)
                                                   && !err.Contains("Live API Server Error", StringComparison.OrdinalIgnoreCase))
                    {
                        return (false, err, null);
                    }

                    if (res.HasValue && string.IsNullOrEmpty(err))
                    {
                        TaskJobItem? parsed = null;
                        PermissionHelper.ExtractObjects(res.Value, obj =>
                        {
                            var jid = PermissionHelper.GetString(obj, "job_id", "JobId", "id");
                            var jtitle = PermissionHelper.GetString(obj, "job_title", "JobTitle", "title", "name");
                            var jcat = PermissionHelper.GetString(obj, "ticket_category", "TicketCategory", "category");
                            if (!string.IsNullOrEmpty(jid) && jid.StartsWith("JOB-", StringComparison.OrdinalIgnoreCase))
                            {
                                parsed = new TaskJobItem
                                {
                                    JobId = jid,
                                    JobTitle = string.IsNullOrEmpty(jtitle) ? title : jtitle,
                                    TicketCategory = string.IsNullOrEmpty(jcat) ? category : jcat,
                                    Description = description?.Trim() ?? string.Empty,
                                    IsActive = true,
                                    CreatedBy = createdBy ?? string.Empty
                                };
                            }
                        });

                        if (parsed != null)
                        {
                            return (true, $"Job '{parsed.JobId}' created in database.", parsed);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("CreateJobAsync DB warning: " + ex.Message);
                }
            }

            // 2. Resilient local fallback if sp_job_operations is not yet deployed on SQL Server
            await _lock.WaitAsync();
            try
            {
                var list = await LoadFallbackNoLockAsync();
                if (list.Any(j => j.IsActive
                               && string.Equals(j.JobTitle.Trim(), title, StringComparison.OrdinalIgnoreCase)
                               && string.Equals(j.TicketCategory.Trim(), category, StringComparison.OrdinalIgnoreCase)))
                {
                    return (false, $"Job '{title}' already exists under category '{category}'.", null);
                }

                var nextId = GenerateNextJobId(list, DateTime.UtcNow.Year);
                var item = new TaskJobItem
                {
                    JobId = nextId,
                    JobTitle = title,
                    TicketCategory = category,
                    Description = description?.Trim() ?? string.Empty,
                    IsActive = true,
                    CreatedBy = createdBy ?? string.Empty
                };

                list.Add(item);
                await SaveFallbackNoLockAsync(list);
                return (true, $"Job '{item.JobId}' added successfully.", item);
            }
            finally
            {
                _lock.Release();
            }
        }

        /// <summary>
        /// Pure, unit-testable category filter & sorter comparing dbo.TaskJobs.TicketCategory
        /// against the ticket's category (with exact matches prioritized before ALL/General jobs).
        /// </summary>
        public static List<TaskJobItem> FilterJobsForTicketCategory(
            IEnumerable<TaskJobItem> allJobs,
            string? ticketCategory,
            bool includeAllCategories = false)
        {
            var active = allJobs.Where(j => j.IsActive && !string.IsNullOrWhiteSpace(j.JobTitle)).ToList();
            var cat = ticketCategory?.Trim() ?? string.Empty;

            if (includeAllCategories || string.IsNullOrEmpty(cat))
            {
                return active
                    .OrderBy(j => IsCategoryMatch(j.TicketCategory, cat) ? 0 : (IsUniversalCategory(j.TicketCategory) ? 1 : 2))
                    .ThenBy(j => j.JobId, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            var matched = active
                .Where(j => IsCategoryMatch(j.TicketCategory, cat) || IsUniversalCategory(j.TicketCategory))
                .OrderBy(j => IsCategoryMatch(j.TicketCategory, cat) ? 0 : 1)
                .ThenBy(j => j.JobId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // If a ticket has a custom category with zero configured jobs yet, still return all active jobs so PM isn't stuck
            return matched.Count > 0 ? matched : active.OrderBy(j => j.JobId, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static bool IsCategoryMatch(string? jobCategory, string? ticketCategory)
        {
            if (string.IsNullOrWhiteSpace(jobCategory) || string.IsNullOrWhiteSpace(ticketCategory))
                return false;

            var jc = jobCategory.Trim();
            var tc = ticketCategory.Trim();

            if (string.Equals(jc, tc, StringComparison.OrdinalIgnoreCase))
                return true;

            // Match partial / alias categories e.g. "Bug" <-> "Bug / Defect", "Database" <-> "Database / Data Fix"
            var jTokens = jc.Split(new[] { '/', '-', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var tTokens = tc.Split(new[] { '/', '-', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return jTokens.Any(jt => jt.Length >= 3 && tTokens.Any(tt => string.Equals(jt, tt, StringComparison.OrdinalIgnoreCase)));
        }

        public static bool IsUniversalCategory(string? jobCategory)
        {
            if (string.IsNullOrWhiteSpace(jobCategory)) return true;
            var jc = jobCategory.Trim();
            return string.Equals(jc, "ALL", StringComparison.OrdinalIgnoreCase)
                || string.Equals(jc, "General", StringComparison.OrdinalIgnoreCase);
        }

        public static string GenerateNextJobId(IEnumerable<TaskJobItem> existing, int year)
        {
            var prefix = $"JOB-{year}-";
            int maxSeq = 0;
            foreach (var item in existing)
            {
                if (item.JobId != null && item.JobId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var tail = item.JobId[prefix.Length..];
                    if (int.TryParse(tail, out var num) && num > maxSeq) maxSeq = num;
                }
            }
            return $"{prefix}{(maxSeq + 1):D8}";
        }

        private async Task<List<TaskJobItem>?> TryFetchFromDbAsync(ApiService? backendApi)
        {
            if (backendApi == null) return null;
            try
            {
                var res = await backendApi.FetchDataAsync(new APIDataAccParms
                {
                    ProcName = "sp_job_operations",
                    ProcID = "GET_JOBS",
                    parm02 = "ALL"
                });

                if (!res.HasValue) return null;
                if (!string.IsNullOrEmpty(PermissionHelper.ExtractErrorMessage(res))) return null;

                var list = new List<TaskJobItem>();
                PermissionHelper.ExtractObjects(res.Value, obj =>
                {
                    var jid = PermissionHelper.GetString(obj, "job_id", "JobId", "id");
                    var title = PermissionHelper.GetString(obj, "job_title", "JobTitle", "title", "name");
                    if (string.IsNullOrEmpty(title)) return;
                    if (!string.IsNullOrEmpty(jid) && list.Any(x => string.Equals(x.JobId, jid, StringComparison.OrdinalIgnoreCase))) return;

                    list.Add(new TaskJobItem
                    {
                        JobId = string.IsNullOrEmpty(jid) ? $"JOB-{DateTime.UtcNow.Year}-{(list.Count + 1):D8}" : jid,
                        JobTitle = title,
                        TicketCategory = PermissionHelper.GetString(obj, "ticket_category", "TicketCategory", "category") is { Length: > 0 } c ? c : "General",
                        Description = PermissionHelper.GetString(obj, "description", "Description"),
                        IsActive = PermissionHelper.GetBool(obj, true, "is_active", "IsActive"),
                        CreatedBy = PermissionHelper.GetString(obj, "created_by", "CreatedBy")
                    });
                });

                return list.Count > 0 ? list : null;
            }
            catch
            {
                return null;
            }
        }

        private async Task<List<TaskJobItem>> LoadFallbackNoLockAsync()
        {
            if (File.Exists(_fallbackFilePath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(_fallbackFilePath);
                    var loaded = JsonSerializer.Deserialize<List<TaskJobItem>>(json, JsonOpts);
                    if (loaded != null && loaded.Count > 0) return loaded;
                }
                catch { }
            }

            var seed = BuildSeedJobs(DateTime.UtcNow.Year);
            await SaveFallbackNoLockAsync(seed);
            return seed;
        }

        private async Task SaveFallbackNoLockAsync(List<TaskJobItem> list)
        {
            var json = JsonSerializer.Serialize(list, JsonOpts);
            await File.WriteAllTextAsync(_fallbackFilePath, json);
        }

        public static List<TaskJobItem> BuildSeedJobs(int year) => new()
        {
            new() { JobId = $"JOB-{year}-00000001", JobTitle = "Requirement Analysis & Issue Investigation", TicketCategory = "ALL" },
            new() { JobId = $"JOB-{year}-00000002", JobTitle = "Bug Reproduction & Root Cause Analysis", TicketCategory = "Bug / Defect" },
            new() { JobId = $"JOB-{year}-00000003", JobTitle = "Backend API / Business Logic Fix", TicketCategory = "Bug / Defect" },
            new() { JobId = $"JOB-{year}-00000004", JobTitle = "Frontend UI / Layout Adjustment", TicketCategory = "Feature / Enhancement" },
            new() { JobId = $"JOB-{year}-00000005", JobTitle = "Database Query / Stored Procedure Update", TicketCategory = "Database / Data Fix" },
            new() { JobId = $"JOB-{year}-00000006", JobTitle = "Report / PDF / Export Layout Fix", TicketCategory = "Report / Export" },
            new() { JobId = $"JOB-{year}-00000007", JobTitle = "Data Patch / Migration & Verification", TicketCategory = "Database / Data Fix" },
            new() { JobId = $"JOB-{year}-00000008", JobTitle = "Permission / Role Access Configuration", TicketCategory = "Access / Permission" },
            new() { JobId = $"JOB-{year}-00000009", JobTitle = "QA & Regression Testing", TicketCategory = "Bug / Defect" },
            new() { JobId = $"JOB-{year}-00000010", JobTitle = "UAT Support & Client Demo", TicketCategory = "Feature / Enhancement" },
            new() { JobId = $"JOB-{year}-00000011", JobTitle = "Staging / Live Deployment & Release", TicketCategory = "Deployment / Server" },
            new() { JobId = $"JOB-{year}-00000012", JobTitle = "Server / IIS / Network Configuration", TicketCategory = "Deployment / Server" },
            new() { JobId = $"JOB-{year}-00000013", JobTitle = "Performance & Query Optimization", TicketCategory = "Database / Data Fix" },
            new() { JobId = $"JOB-{year}-00000014", JobTitle = "Documentation & User Training", TicketCategory = "Support / Consultation" },
            new() { JobId = $"JOB-{year}-00000015", JobTitle = "Client Follow-up & Closure Confirmation", TicketCategory = "ALL" }
        };
    }
}
