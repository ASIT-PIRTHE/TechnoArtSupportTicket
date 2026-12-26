using TechnoArtSupportTicketFrontEnd.Services;
using Xunit;

namespace TechnoArtSupportTicketFrontEnd.Tests
{
    public class InputValidatorTests
    {
        [Theory]
        [InlineData("", false, true)]
        [InlineData("", true, false)]
        [InlineData("1234567890", false, true)]           // 10-digit Smart NID (lower boundary)
        [InlineData("1990123456789", false, true)]        // 13-digit NID
        [InlineData("19901234567890123", false, true)]    // 17-digit NID (upper boundary)
        [InlineData("123456789", false, false)]           // 9 digits (below boundary)
        [InlineData("123456789012345678", false, false)]  // 18 digits (above boundary)
        [InlineData("12345ABCDE", false, false)]          // Letters rejected
        [InlineData("12345-67890", false, false)]         // Symbols rejected
        public void ValidateNid_EnforcesDigitsOnlyAndLengthBounds(string nid, bool required, bool expectedValid)
        {
            var result = InputValidator.ValidateNid(nid, required);
            Assert.Equal(expectedValid, result.IsValid);
        }

        [Fact]
        public void SanitizeDigits_StripsLettersAndCapsAtMaxLength()
        {
            Assert.Equal("1990123456", InputValidator.SanitizeDigits("NID-1990a123b456!", 17));
            Assert.Equal("12345678901234567", InputValidator.SanitizeDigits("123456789012345678999", 17));
        }

        [Theory]
        [InlineData("", false, true)]
        [InlineData("", true, false)]
        [InlineData("01711223344", false, true)]
        [InlineData("+8801711223344", false, true)]
        [InlineData("+880 1711-223344", false, true)]
        [InlineData("017112233", false, false)]           // 9 digits
        [InlineData("0171122334455667", false, false)]    // 16 digits
        [InlineData("017ABCDEFGH", false, false)]         // letters
        public void ValidatePhone_EnforcesFormatAndDigitLength(string phone, bool required, bool expectedValid)
        {
            var result = InputValidator.ValidatePhone(phone, required);
            Assert.Equal(expectedValid, result.IsValid);
        }

        [Theory]
        [InlineData("", null, false, true)]
        [InlineData("", null, true, false)]
        [InlineData("12345", "12345", true, false)]       // 5 chars (< 6)
        [InlineData("123456", "123456", true, true)]      // 6 chars boundary
        [InlineData("123456", "654321", true, false)]     // mismatch
        public void ValidatePassword_EnforcesPolicy(string pwd, string? confirm, bool required, bool expectedValid)
        {
            var result = InputValidator.ValidatePassword(pwd, confirm, required, minLength: 6);
            Assert.Equal(expectedValid, result.IsValid);
        }

        [Fact]
        public void ValidateDateRange_RejectsInvertedDates()
        {
            var today = new DateTime(2026, 6, 10);
            Assert.True(InputValidator.ValidateDateRange(today, today).IsValid);
            Assert.True(InputValidator.ValidateDateRange(today, today.AddDays(3)).IsValid);
            Assert.False(InputValidator.ValidateDateRange(today, today.AddDays(-1)).IsValid);
        }

        [Theory]
        [InlineData(23.7925, 90.4078, 100, true)]
        [InlineData(23.7925, 90.4078, 10, true)]          // lower radius boundary
        [InlineData(23.7925, 90.4078, 5000, true)]        // upper radius boundary
        [InlineData(23.7925, 90.4078, 9, false)]          // below radius boundary
        [InlineData(23.7925, 90.4078, 5001, false)]       // above radius boundary
        [InlineData(91.0, 90.4078, 100, false)]           // invalid latitude
        [InlineData(23.7925, 181.0, 100, false)]          // invalid longitude
        [InlineData(0.0, 0.0, 100, false)]                // zero coordinates rejected
        public void ValidateCoordinates_ChecksBounds(double lat, double lon, int radius, bool expectedValid)
        {
            var result = InputValidator.ValidateCoordinates(lat, lon, radius);
            Assert.Equal(expectedValid, result.IsValid);
        }

        [Theory]
        [InlineData("Core Shift", "09:30", "18:30", 15, 120, true)]
        [InlineData("Night Shift", "22:00", "06:00", 15, 120, true)]  // overnight shift valid
        [InlineData("", "09:30", "18:30", 15, 120, false)]            // missing name
        [InlineData("Zero Shift", "09:30", "09:30", 15, 120, false)]  // identical start/end
        [InlineData("Bad Grace", "09:30", "18:30", -1, 120, false)]   // negative grace
        [InlineData("High Grace", "09:30", "18:30", 121, 150, false)] // grace > 120
        [InlineData("Low Cutoff", "09:30", "18:30", 15, 20, false)]   // cutoff < 30
        [InlineData("Inverted", "09:30", "18:30", 90, 60, false)]     // cutoff < grace
        public void ValidateShift_ChecksRules(string name, string start, string end, int grace, int halfDay, bool expectedValid)
        {
            var result = InputValidator.ValidateShift(name, start, end, grace, halfDay);
            Assert.Equal(expectedValid, result.IsValid);
        }

        [Theory]
        [InlineData(0.24, false)]
        [InlineData(0.25, true)]
        [InlineData(8.0, true)]
        [InlineData(24.0, true)]
        [InlineData(24.01, false)]
        public void ValidateRange_WorkLogHoursBoundaries(double hours, bool expectedValid)
        {
            var result = InputValidator.ValidateRange((decimal)hours, 0.25m, 24m, "Logged hours");
            Assert.Equal(expectedValid, result.IsValid);
        }

        [Fact]
        public void CalculateHaversineMeters_ComputesAccurateGeofenceDistance()
        {
            var same = InputValidator.CalculateHaversineMeters(23.7925, 90.4078, 23.7925, 90.4078);
            Assert.True(same < 0.01);

            // ~0.001 deg latitude is roughly 111.19 meters
            var offset = InputValidator.CalculateHaversineMeters(23.7925, 90.4078, 23.7935, 90.4078);
            Assert.InRange(offset, 105.0, 118.0);
        }
    }
}
