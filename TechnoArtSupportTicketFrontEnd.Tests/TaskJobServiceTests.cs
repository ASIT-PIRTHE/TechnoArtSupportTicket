using TechnoArtSupportTicketFrontEnd.Services;
using Xunit;

namespace TechnoArtSupportTicketFrontEnd.Tests
{
    public class TaskJobServiceTests
    {
        [Fact]
        public void FilterJobsForTicketCategory_PrioritizesExactCategoryMatchesAndIncludesUniversal()
        {
            var jobs = TaskJobService.BuildSeedJobs(2026);

            var bugJobs = TaskJobService.FilterJobsForTicketCategory(jobs, "Bug / Defect", includeAllCategories: false);
            Assert.NotEmpty(bugJobs);
            // Exact Bug / Defect jobs come first, followed by ALL/General jobs, excluding unrelated categories
            Assert.Equal("Bug / Defect", bugJobs[0].TicketCategory);
            Assert.Contains(bugJobs, j => j.TicketCategory == "ALL");
            Assert.DoesNotContain(bugJobs, j => j.TicketCategory == "Deployment / Server");

            // Partial / alias match ("Bug" matches "Bug / Defect")
            var aliasMatch = TaskJobService.FilterJobsForTicketCategory(jobs, "Bug", includeAllCategories: false);
            Assert.Contains(aliasMatch, j => j.TicketCategory == "Bug / Defect");

            // Show all categories returns every active job
            var all = TaskJobService.FilterJobsForTicketCategory(jobs, "Bug / Defect", includeAllCategories: true);
            Assert.Equal(jobs.Count, all.Count);
        }

        [Fact]
        public async Task CreateJobAsync_GeneratesSequentialJobKeysAndPreventsDuplicates()
        {
            var tempFile = Path.Combine(Path.GetTempPath(), $"tas_jobs_test_{Guid.NewGuid():N}.json");
            try
            {
                var svc = new TaskJobService(tempFile);

                // Seed loads 15 jobs (JOB-YYYY-00000001 .. 00000015)
                var initial = await svc.GetJobsAsync(null, includeAllCategories: true);
                Assert.Equal(15, initial.Count);

                // Create new job dynamically
                var (ok, _, created) = await svc.CreateJobAsync(null, "API Rate Limit Tuning", "Bug / Defect", "U100");
                Assert.True(ok);
                Assert.NotNull(created);
                Assert.Matches(@"^JOB-\d{4}-00000016$", created!.JobId);
                Assert.Equal("Bug / Defect", created.TicketCategory);

                // Immediately visible when filtering by Bug / Defect
                var filtered = await svc.GetJobsAsync(null, "Bug / Defect", includeAllCategories: false);
                Assert.Contains(filtered, j => j.JobId == created.JobId && j.JobTitle == "API Rate Limit Tuning");

                // Duplicate title in same category rejected
                var (dupOk, _, _) = await svc.CreateJobAsync(null, "api rate limit tuning", "Bug / Defect", "U100");
                Assert.False(dupOk);

                // Empty title rejected
                var (emptyOk, _, _) = await svc.CreateJobAsync(null, "   ", "Bug / Defect", "U100");
                Assert.False(emptyOk);
            }
            finally
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }
    }
}
