using System.Text.Json;
using TechnoArtSupportTicketFrontEnd.Services;
using Xunit;

namespace TechnoArtSupportTicketFrontEnd.Tests
{
    public class PermissionAndShiftTests
    {
        private static JsonElement ParseJson(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        [Fact]
        public void HasProjectAndModuleAccess_AllowsActiveInternalWithMatchingProjectAndModule()
        {
            var user = ParseJson("""
            {
                "user_id": "U101",
                "full_name": "Engineer A",
                "role": "TeamMember",
                "is_active": true,
                "projects": [{ "project_id": "P1", "name": "ERP" }],
                "modules": [{ "module_id": "M1", "name": "Payroll" }]
            }
            """);

            Assert.True(PermissionHelper.HasProjectAndModuleAccess(user, "P1", "ERP", "M1", "Payroll"));
        }

        [Fact]
        public void HasProjectAndModuleAccess_BlocksWhenUserHasProjectButLacksModule()
        {
            var user = ParseJson("""
            {
                "user_id": "U102",
                "role": "TeamMember",
                "is_active": true,
                "projects": ["P1"],
                "modules": ["M2"]
            }
            """);

            Assert.False(PermissionHelper.HasProjectAndModuleAccess(user, "P1", "ERP", "M1", "Payroll"));
        }

        [Fact]
        public void HasProjectAndModuleAccess_BlocksWhenUserLacksProject()
        {
            var user = ParseJson("""
            {
                "user_id": "U103",
                "role": "TeamMember",
                "is_active": true,
                "projects": ["P99"],
                "modules": ["M1"]
            }
            """);

            Assert.False(PermissionHelper.HasProjectAndModuleAccess(user, "P1", "ERP", "M1", "Payroll"));
        }

        [Fact]
        public void HasProjectAndModuleAccess_BlocksInactiveUsersAndClients()
        {
            var inactive = ParseJson("""
            {
                "user_id": "U104",
                "role": "TeamMember",
                "is_active": false,
                "projects": ["P1"],
                "modules": ["M1"]
            }
            """);
            var client = ParseJson("""
            {
                "user_id": "U105",
                "role": "ClientAdmin",
                "is_active": true,
                "projects": ["P1"],
                "modules": ["M1"]
            }
            """);

            Assert.False(PermissionHelper.HasProjectAndModuleAccess(inactive, "P1", "ERP", "M1", "Payroll"));
            Assert.False(PermissionHelper.HasProjectAndModuleAccess(client, "P1", "ERP", "M1", "Payroll"));
        }

        [Fact]
        public void ExtractObjects_UnwrapsResultJsonEnvelope()
        {
            var wrapped = ParseJson("""
            [
                { "result_json": "[{\"project_id\":\"P1\",\"name\":\"Core ERP\"},{\"project_id\":\"P2\",\"name\":\"HRMS\"}]" }
            ]
            """);

            var found = new List<string>();
            PermissionHelper.ExtractObjects(wrapped, el => found.Add(PermissionHelper.GetString(el, "project_id")));

            Assert.Equal(new[] { "P1", "P2" }, found);
        }

        [Fact]
        public void PagePermissionEvaluator_ObeysExplicitDbOverridesAndBlocksUnauthorizedUrls()
        {
            // SuperAdmin always allowed even if DB denies
            var dbDeny = new Dictionary<string, EffectivePermission>(StringComparer.OrdinalIgnoreCase)
            {
                ["OFFICE_TIMING"] = new EffectivePermission { CanView = false, CanEdit = false }
            };
            Assert.True(PagePermissionService.EvaluateSingleKey("OFFICE_TIMING", "SuperAdmin", null, dbDeny).CanView);
            Assert.True(PagePermissionService.EvaluateSingleKey("OFFICE_TIMING", "MD", null, dbDeny).CanView);

            // HRManager normally allowed OFFICE_TIMING by fallback, but explicit DB deny MUST block it
            Assert.False(PagePermissionService.EvaluateSingleKey("OFFICE_TIMING", "HRManager", null, dbDeny).CanView);

            // Custom dynamic role explicitly granted PROJECTS in DB MUST be allowed
            var dbGrantCustom = new Dictionary<string, EffectivePermission>(StringComparer.OrdinalIgnoreCase)
            {
                ["PROJECTS"] = new EffectivePermission { CanView = true, CanEdit = true }
            };
            var customPerm = PagePermissionService.EvaluateSingleKey("PROJECTS", "QALead", null, dbGrantCustom);
            Assert.True(customPerm.CanView);
            Assert.True(customPerm.CanEdit);

            // Fallback security checks (no DB override)
            Assert.False(PagePermissionService.EvaluateSingleKey("OFFICE_HUBS", "SupportManager", null, null).CanView);
            Assert.False(PagePermissionService.EvaluateSingleKey("USERS", "AccountsOfficer", null, null).CanView);
            Assert.True(PagePermissionService.EvaluateSingleKey("LEAVES", "TeamMember", null, null).CanView);
            Assert.True(PagePermissionService.EvaluateSingleKey("NOTICES", "TeamMember", null, null).CanView);
        }

        [Fact]
        public async Task OfficeShiftService_SupportsMultipleShiftsLifecycleAndGuardsDefault()
        {
            var tempFile = Path.Combine(Path.GetTempPath(), $"tas_shifts_test_{Guid.NewGuid():N}.json");
            try
            {
                var svc = new OfficeShiftService(tempFile);

                var initial = await svc.GetShiftsAsync();
                Assert.Single(initial);
                Assert.True(initial[0].IsDefault);

                // Add an overnight shift
                var (okNight, _, night) = await svc.SaveShiftAsync(new OfficeShiftProfile
                {
                    ShiftName = "Night Roster",
                    StartTime = "22:00",
                    EndTime = "06:00",
                    GraceMinutes = 10,
                    HalfDayCutoffMinutes = 90,
                    IsActive = true
                });
                Assert.True(okNight);
                Assert.NotNull(night);
                Assert.True(night!.IsOvernight);
                Assert.Equal(8.0, night.DurationHours);

                // Duplicate shift name rejected
                var (dupOk, _, _) = await svc.SaveShiftAsync(new OfficeShiftProfile
                {
                    ShiftName = "night roster",
                    StartTime = "21:00",
                    EndTime = "05:00",
                    GraceMinutes = 10,
                    HalfDayCutoffMinutes = 90
                });
                Assert.False(dupOk);

                // Cannot delete default shift
                var defaultId = initial[0].Id;
                var (delDefaultOk, _) = await svc.DeleteShiftAsync(defaultId);
                Assert.False(delDefaultOk);

                // Switch default to Night Roster, then deleting old default succeeds
                var (setDefOk, _) = await svc.SetDefaultShiftAsync(night.Id);
                Assert.True(setDefOk);

                var (delOldOk, _) = await svc.DeleteShiftAsync(defaultId);
                Assert.True(delOldOk);

                // Predefined tasks always populated
                var tasks = svc.GetPredefinedTasks();
                Assert.True(tasks.Count >= 10);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }
    }
}
