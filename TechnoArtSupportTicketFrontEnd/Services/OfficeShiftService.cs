using System.Globalization;
using System.Text.Json;

namespace TechnoArtSupportTicketFrontEnd.Services
{
    public class OfficeShiftProfile
    {
        public string Id { get; set; } = string.Empty;
        public string ShiftName { get; set; } = string.Empty;
        public string StartTime { get; set; } = "09:30";
        public string EndTime { get; set; } = "18:30";
        public int GraceMinutes { get; set; } = 15;
        public int HalfDayCutoffMinutes { get; set; } = 120;
        public bool IsDefault { get; set; }
        public bool IsActive { get; set; } = true;
        public string Description { get; set; } = string.Empty;

        public string FormattedWindow => $"{Format12Hour(StartTime)} - {Format12Hour(EndTime)}";

        public double DurationHours
        {
            get
            {
                if (!InputValidator.TryParseTime(StartTime, out var s) || !InputValidator.TryParseTime(EndTime, out var e))
                    return 0;
                var diff = e - s;
                if (diff < TimeSpan.Zero) diff = diff.Add(TimeSpan.FromHours(24)); // Overnight / night shift
                return Math.Round(diff.TotalHours, 2);
            }
        }

        public bool IsOvernight
        {
            get
            {
                if (!InputValidator.TryParseTime(StartTime, out var s) || !InputValidator.TryParseTime(EndTime, out var e))
                    return false;
                return e < s;
            }
        }

        public static string Format12Hour(string? timeStr)
        {
            if (string.IsNullOrWhiteSpace(timeStr)) return "—";
            if (DateTime.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                return dt.ToString("hh:mm tt", CultureInfo.InvariantCulture);
            if (TimeSpan.TryParse(timeStr, CultureInfo.InvariantCulture, out var ts))
                return DateTime.Today.Add(ts).ToString("hh:mm tt", CultureInfo.InvariantCulture);
            return timeStr;
        }
    }

    /// <summary>
    /// Manages Multiple Office Shifts and Predefined Job/Task Templates.
    /// Synchronizes the default shift with sp_attendance_operations (GET_OFFICE_TIME / SET_OFFICE_TIME)
    /// while persisting the full multi-shift catalog in App_Data/office_shifts.json (and syncing with DB if supported).
    /// </summary>
    public class OfficeShiftService
    {
        private readonly string _shiftsFilePath;
        private readonly IConfiguration _config;
        private readonly SemaphoreSlim _lock = new(1, 1);

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private static readonly string[] BuiltInPredefinedTasks =
        {
            "Requirement Analysis & Issue Investigation",
            "Bug Reproduction & Root Cause Analysis",
            "Backend API / Business Logic Fix",
            "Frontend UI / Layout Adjustment",
            "Database Query / Stored Procedure Update",
            "Report / PDF / Export Layout Fix",
            "Data Patch / Migration & Verification",
            "Permission / Role Access Configuration",
            "QA & Regression Testing",
            "UAT Support & Client Demo",
            "Staging / Live Deployment & Release",
            "Server / IIS / Network Configuration",
            "Performance & Query Optimization",
            "Documentation & User Training",
            "Client Follow-up & Closure Confirmation"
        };

        public OfficeShiftService(IWebHostEnvironment env, IConfiguration config)
        {
            _config = config;
            var dataDir = Path.Combine(env.ContentRootPath, "App_Data");
            Directory.CreateDirectory(dataDir);
            _shiftsFilePath = Path.Combine(dataDir, "office_shifts.json");
        }

        /// <summary>
        /// Constructor for unit tests allowing an explicit storage path.
        /// </summary>
        public OfficeShiftService(string shiftsFilePath, IConfiguration? config = null)
        {
            _config = config ?? new ConfigurationBuilder().Build();
            var dir = Path.GetDirectoryName(shiftsFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _shiftsFilePath = shiftsFilePath;
        }

        public List<string> GetPredefinedTasks()
        {
            var configured = _config.GetSection("PredefinedTasks").Get<List<string>>();
            if (configured != null && configured.Count > 0)
            {
                return configured
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            return BuiltInPredefinedTasks.ToList();
        }

        public async Task<List<OfficeShiftProfile>> GetShiftsAsync(ApiService? backendApi = null)
        {
            await _lock.WaitAsync();
            try
            {
                var shifts = await LoadLocalShiftsNoLockAsync();

                // Sync default shift from DB GET_OFFICE_TIME if available
                if (backendApi != null)
                {
                    try
                    {
                        var res = await backendApi.FetchDataAsync(new APIDataAccParms
                        {
                            ProcName = "sp_attendance_operations",
                            ProcID = "GET_OFFICE_TIME"
                        });

                        if (res.HasValue)
                        {
                            JsonElement? firstObj = null;
                            PermissionHelper.ExtractObjects(res.Value, obj => { firstObj ??= obj; });
                            if (firstObj.HasValue)
                            {
                                var dbStart = NormalizeTime(PermissionHelper.GetString(firstObj.Value, "start_time", "StartTime"));
                                var dbEnd = NormalizeTime(PermissionHelper.GetString(firstObj.Value, "end_time", "EndTime"));
                                var dbGrace = PermissionHelper.GetInt(firstObj.Value, -1, "grace_minutes", "GraceMinutes");
                                var dbHalfDay = PermissionHelper.GetInt(firstObj.Value, -1, "half_day_cutoff_minutes", "HalfDayCutoffMinutes");

                                var def = shifts.FirstOrDefault(s => s.IsDefault) ?? shifts.FirstOrDefault();
                                if (def != null && !string.IsNullOrEmpty(dbStart) && !string.IsNullOrEmpty(dbEnd))
                                {
                                    // Keep local multi-shift catalog aligned with DB default if file was newly initialized
                                    if (!File.Exists(_shiftsFilePath))
                                    {
                                        def.StartTime = dbStart;
                                        def.EndTime = dbEnd;
                                        if (dbGrace >= 0) def.GraceMinutes = dbGrace;
                                        if (dbHalfDay >= 30) def.HalfDayCutoffMinutes = dbHalfDay;
                                        await SaveLocalShiftsNoLockAsync(shifts);
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }

                EnsureSingleDefault(shifts);
                return shifts.Select(Clone).ToList();
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<(bool Success, string Message, OfficeShiftProfile? Saved)> SaveShiftAsync(OfficeShiftProfile input, ApiService? backendApi = null)
        {
            var validation = InputValidator.ValidateShift(input.ShiftName, input.StartTime, input.EndTime, input.GraceMinutes, input.HalfDayCutoffMinutes);
            if (!validation.IsValid)
                return (false, validation.ErrorMessage, null);

            await _lock.WaitAsync();
            try
            {
                var shifts = await LoadLocalShiftsNoLockAsync();
                var normalizedName = input.ShiftName.Trim();

                // Duplicate name check (case-insensitive, excluding self)
                if (shifts.Any(s => !string.Equals(s.Id, input.Id, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(s.ShiftName.Trim(), normalizedName, StringComparison.OrdinalIgnoreCase)))
                {
                    return (false, $"A shift named '{normalizedName}' already exists.", null);
                }

                OfficeShiftProfile target;
                var existing = string.IsNullOrWhiteSpace(input.Id)
                    ? null
                    : shifts.FirstOrDefault(s => string.Equals(s.Id, input.Id, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.ShiftName = normalizedName;
                    existing.StartTime = NormalizeTime(input.StartTime);
                    existing.EndTime = NormalizeTime(input.EndTime);
                    existing.GraceMinutes = input.GraceMinutes;
                    existing.HalfDayCutoffMinutes = input.HalfDayCutoffMinutes;
                    existing.IsActive = input.IsActive;
                    existing.Description = input.Description?.Trim() ?? string.Empty;
                    if (input.IsDefault)
                    {
                        foreach (var s in shifts) s.IsDefault = false;
                        existing.IsDefault = true;
                        existing.IsActive = true;
                    }
                    target = existing;
                }
                else
                {
                    target = new OfficeShiftProfile
                    {
                        Id = string.IsNullOrWhiteSpace(input.Id) ? $"SHIFT-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}" : input.Id.Trim(),
                        ShiftName = normalizedName,
                        StartTime = NormalizeTime(input.StartTime),
                        EndTime = NormalizeTime(input.EndTime),
                        GraceMinutes = input.GraceMinutes,
                        HalfDayCutoffMinutes = input.HalfDayCutoffMinutes,
                        IsDefault = input.IsDefault || shifts.Count == 0,
                        IsActive = input.IsDefault || input.IsActive,
                        Description = input.Description?.Trim() ?? string.Empty
                    };
                    if (target.IsDefault)
                    {
                        foreach (var s in shifts) s.IsDefault = false;
                    }
                    shifts.Add(target);
                }

                EnsureSingleDefault(shifts);
                await SaveLocalShiftsNoLockAsync(shifts);

                // Sync default shift to DB sp_attendance_operations (SET_OFFICE_TIME)
                var defaultShift = shifts.FirstOrDefault(s => s.IsDefault) ?? target;
                if (backendApi != null && defaultShift != null)
                {
                    await SyncDefaultShiftToDbAsync(backendApi, defaultShift, shifts);
                }

                return (true, existing != null ? $"Shift '{target.ShiftName}' updated successfully." : $"Shift '{target.ShiftName}' added successfully.", Clone(target));
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<(bool Success, string Message)> SetDefaultShiftAsync(string shiftId, ApiService? backendApi = null)
        {
            await _lock.WaitAsync();
            try
            {
                var shifts = await LoadLocalShiftsNoLockAsync();
                var target = shifts.FirstOrDefault(s => string.Equals(s.Id, shiftId, StringComparison.OrdinalIgnoreCase));
                if (target == null) return (false, "Shift not found.");

                foreach (var s in shifts) s.IsDefault = false;
                target.IsDefault = true;
                target.IsActive = true;

                await SaveLocalShiftsNoLockAsync(shifts);
                if (backendApi != null)
                {
                    await SyncDefaultShiftToDbAsync(backendApi, target, shifts);
                }

                return (true, $"'{target.ShiftName}' is now the default company shift.");
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<(bool Success, string Message)> ToggleShiftActiveAsync(string shiftId, ApiService? backendApi = null)
        {
            await _lock.WaitAsync();
            try
            {
                var shifts = await LoadLocalShiftsNoLockAsync();
                var target = shifts.FirstOrDefault(s => string.Equals(s.Id, shiftId, StringComparison.OrdinalIgnoreCase));
                if (target == null) return (false, "Shift not found.");

                if (target.IsDefault && target.IsActive)
                    return (false, "Cannot deactivate the default company shift. Assign another default shift first.");

                target.IsActive = !target.IsActive;
                await SaveLocalShiftsNoLockAsync(shifts);
                return (true, target.IsActive ? $"Shift '{target.ShiftName}' activated." : $"Shift '{target.ShiftName}' deactivated.");
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<(bool Success, string Message)> DeleteShiftAsync(string shiftId, ApiService? backendApi = null)
        {
            await _lock.WaitAsync();
            try
            {
                var shifts = await LoadLocalShiftsNoLockAsync();
                var target = shifts.FirstOrDefault(s => string.Equals(s.Id, shiftId, StringComparison.OrdinalIgnoreCase));
                if (target == null) return (false, "Shift not found.");

                if (target.IsDefault)
                    return (false, "Cannot delete the default shift. Set another shift as default first.");

                if (shifts.Count <= 1)
                    return (false, "At least one office shift must remain configured.");

                shifts.Remove(target);
                await SaveLocalShiftsNoLockAsync(shifts);

                var def = shifts.FirstOrDefault(s => s.IsDefault);
                if (backendApi != null && def != null)
                {
                    await SyncDefaultShiftToDbAsync(backendApi, def, shifts);
                }

                return (true, $"Shift '{target.ShiftName}' deleted.");
            }
            finally
            {
                _lock.Release();
            }
        }

        private async Task SyncDefaultShiftToDbAsync(ApiService backendApi, OfficeShiftProfile defaultShift, List<OfficeShiftProfile> allShifts)
        {
            try
            {
                await backendApi.FetchDataAsync(new APIDataAccParms
                {
                    ProcName = "sp_attendance_operations",
                    ProcID = "SET_OFFICE_TIME",
                    parm01 = defaultShift.StartTime,
                    parm02 = defaultShift.EndTime,
                    parm03 = defaultShift.GraceMinutes.ToString(CultureInfo.InvariantCulture),
                    parm04 = defaultShift.HalfDayCutoffMinutes.ToString(CultureInfo.InvariantCulture),
                    parmJson1 = JsonSerializer.Serialize(allShifts)
                });
            }
            catch (Exception ex)
            {
                Console.WriteLine("SyncDefaultShiftToDbAsync warning: " + ex.Message);
            }
        }

        private async Task<List<OfficeShiftProfile>> LoadLocalShiftsNoLockAsync()
        {
            if (File.Exists(_shiftsFilePath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(_shiftsFilePath);
                    var loaded = JsonSerializer.Deserialize<List<OfficeShiftProfile>>(json, JsonOpts);
                    if (loaded != null && loaded.Count > 0)
                        return loaded;
                }
                catch { }
            }

            var configured = _config.GetSection("DefaultShifts").Get<List<OfficeShiftProfile>>();
            if (configured != null && configured.Count > 0)
                return configured;

            return new List<OfficeShiftProfile>
            {
                new OfficeShiftProfile
                {
                    Id = "SHIFT-CORE",
                    ShiftName = "Core Day Shift",
                    StartTime = "09:30",
                    EndTime = "18:30",
                    GraceMinutes = 15,
                    HalfDayCutoffMinutes = 120,
                    IsDefault = true,
                    IsActive = true,
                    Description = "Standard corporate working hours"
                }
            };
        }

        private async Task SaveLocalShiftsNoLockAsync(List<OfficeShiftProfile> shifts)
        {
            var json = JsonSerializer.Serialize(shifts, JsonOpts);
            await File.WriteAllTextAsync(_shiftsFilePath, json);
        }

        private static void EnsureSingleDefault(List<OfficeShiftProfile> shifts)
        {
            if (shifts.Count == 0) return;
            var defaults = shifts.Where(s => s.IsDefault).ToList();
            if (defaults.Count == 0)
            {
                var firstActive = shifts.FirstOrDefault(s => s.IsActive) ?? shifts[0];
                firstActive.IsDefault = true;
                firstActive.IsActive = true;
            }
            else if (defaults.Count > 1)
            {
                for (int i = 1; i < defaults.Count; i++) defaults[i].IsDefault = false;
            }
        }

        private static string NormalizeTime(string? timeStr)
        {
            if (string.IsNullOrWhiteSpace(timeStr)) return string.Empty;
            if (InputValidator.TryParseTime(timeStr, out var ts))
                return $"{ts.Hours:D2}:{ts.Minutes:D2}";
            return timeStr.Trim();
        }

        private static OfficeShiftProfile Clone(OfficeShiftProfile s) => new()
        {
            Id = s.Id,
            ShiftName = s.ShiftName,
            StartTime = s.StartTime,
            EndTime = s.EndTime,
            GraceMinutes = s.GraceMinutes,
            HalfDayCutoffMinutes = s.HalfDayCutoffMinutes,
            IsDefault = s.IsDefault,
            IsActive = s.IsActive,
            Description = s.Description
        };
    }
}
