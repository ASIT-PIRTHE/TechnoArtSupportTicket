using System.Globalization;
using System.Text.RegularExpressions;

namespace TechnoArtSupportTicketFrontEnd.Services
{
    public readonly record struct ValidationResult(bool IsValid, string ErrorMessage)
    {
        public static ValidationResult Ok() => new(true, string.Empty);
        public static ValidationResult Fail(string message) => new(false, message);
    }

    /// <summary>
    /// Centralized, pure input validation and sanitization helpers used across
    /// HR, Attendance, Ticket, Profile, and Mobile API endpoints.
    /// </summary>
    public static class InputValidator
    {
        private static readonly Regex NidDigitsRegex = new(@"^[0-9]{10,17}$", RegexOptions.Compiled);
        private static readonly Regex PhoneAllowedCharsRegex = new(@"^\+?[0-9\-\s()]+$", RegexOptions.Compiled);
        private static readonly Regex EmailBasicRegex = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

        /// <summary>
        /// Strips all non-digit characters from input (useful for live NID sanitization).
        /// </summary>
        public static string SanitizeDigits(string? input, int maxLength = 17)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            var digits = new string(input.Where(char.IsDigit).ToArray());
            return digits.Length > maxLength ? digits[..maxLength] : digits;
        }

        /// <summary>
        /// Validates National ID (NID). Must contain digits only (10 to 17 digits for Bangladesh NID / Smart Card).
        /// </summary>
        public static ValidationResult ValidateNid(string? nid, bool required = false)
        {
            var trimmed = nid?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
                return required ? ValidationResult.Fail("National ID (NID) is required.") : ValidationResult.Ok();

            if (!trimmed.All(char.IsDigit))
                return ValidationResult.Fail("National ID (NID) must contain numbers only (no letters or symbols).");

            if (!NidDigitsRegex.IsMatch(trimmed))
                return ValidationResult.Fail("National ID (NID) must be between 10 and 17 digits.");

            return ValidationResult.Ok();
        }

        /// <summary>
        /// Validates phone/mobile number format (10 to 15 numeric digits, optional leading '+').
        /// </summary>
        public static ValidationResult ValidatePhone(string? phone, bool required = false, string fieldLabel = "Phone number")
        {
            var trimmed = phone?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
                return required ? ValidationResult.Fail($"{fieldLabel} is required.") : ValidationResult.Ok();

            if (!PhoneAllowedCharsRegex.IsMatch(trimmed))
                return ValidationResult.Fail($"{fieldLabel} can only contain digits, '+', '-', spaces, or parentheses.");

            var digitCount = trimmed.Count(char.IsDigit);
            if (digitCount < 10 || digitCount > 15)
                return ValidationResult.Fail($"{fieldLabel} must contain between 10 and 15 digits.");

            return ValidationResult.Ok();
        }

        /// <summary>
        /// Validates an email address format.
        /// </summary>
        public static ValidationResult ValidateEmail(string? email, bool required = true)
        {
            var trimmed = email?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmed))
                return required ? ValidationResult.Fail("Email address is required.") : ValidationResult.Ok();

            if (!EmailBasicRegex.IsMatch(trimmed))
                return ValidationResult.Fail("Please enter a valid email address.");

            return ValidationResult.Ok();
        }

        /// <summary>
        /// Validates password policy (minimum length and optional confirmation match).
        /// </summary>
        public static ValidationResult ValidatePassword(string? password, string? confirmPassword = null, bool required = false, int minLength = 6)
        {
            var pwd = password ?? string.Empty;
            if (string.IsNullOrEmpty(pwd))
                return required ? ValidationResult.Fail("Password is required.") : ValidationResult.Ok();

            if (pwd.Length < minLength)
                return ValidationResult.Fail($"Password must be at least {minLength} characters long.");

            if (confirmPassword != null && pwd != confirmPassword)
                return ValidationResult.Fail("New password and confirmation password do not match.");

            return ValidationResult.Ok();
        }

        /// <summary>
        /// Validates that an end date is on or after the start date.
        /// </summary>
        public static ValidationResult ValidateDateRange(DateTime fromDate, DateTime toDate, string fieldLabel = "Date range")
        {
            if (toDate.Date < fromDate.Date)
                return ValidationResult.Fail($"{fieldLabel}: To Date cannot be earlier than From Date.");

            return ValidationResult.Ok();
        }

        /// <summary>
        /// Validates GPS coordinates and geofence radius bounds.
        /// </summary>
        public static ValidationResult ValidateCoordinates(double latitude, double longitude, int radiusMeters)
        {
            if (double.IsNaN(latitude) || latitude < -90.0 || latitude > 90.0)
                return ValidationResult.Fail("Latitude must be between -90 and 90 degrees.");

            if (double.IsNaN(longitude) || longitude < -180.0 || longitude > 180.0)
                return ValidationResult.Fail("Longitude must be between -180 and 180 degrees.");

            if (Math.Abs(latitude) < 0.0001 && Math.Abs(longitude) < 0.0001)
                return ValidationResult.Fail("Please enter valid non-zero GPS coordinates.");

            if (radiusMeters < 10 || radiusMeters > 5000)
                return ValidationResult.Fail("Geofence radius must be between 10 and 5000 meters.");

            return ValidationResult.Ok();
        }

        /// <summary>
        /// Validates an office shift configuration (supports night shifts crossing midnight, but rejects zero-length shifts).
        /// </summary>
        public static ValidationResult ValidateShift(string? shiftName, string? startTime, string? endTime, int graceMinutes, int halfDayCutoffMinutes)
        {
            if (string.IsNullOrWhiteSpace(shiftName))
                return ValidationResult.Fail("Shift name is required.");

            if (shiftName.Trim().Length > 80)
                return ValidationResult.Fail("Shift name cannot exceed 80 characters.");

            if (!TryParseTime(startTime, out var startTs))
                return ValidationResult.Fail("Start time must be a valid time (HH:mm).");

            if (!TryParseTime(endTime, out var endTs))
                return ValidationResult.Fail("End time must be a valid time (HH:mm).");

            if (startTs == endTs)
                return ValidationResult.Fail("Shift start time and end time cannot be identical.");

            if (graceMinutes < 0 || graceMinutes > 120)
                return ValidationResult.Fail("Late grace period must be between 0 and 120 minutes.");

            if (halfDayCutoffMinutes < 30 || halfDayCutoffMinutes > 480)
                return ValidationResult.Fail("Half-day cutoff must be between 30 and 480 minutes.");

            if (halfDayCutoffMinutes < graceMinutes)
                return ValidationResult.Fail("Half-day cutoff cannot be smaller than the grace period.");

            return ValidationResult.Ok();
        }

        /// <summary>
        /// Validates numeric bounds (e.g., gross salary, work log hours).
        /// </summary>
        public static ValidationResult ValidateRange(decimal value, decimal min, decimal max, string fieldName)
        {
            if (value < min || value > max)
                return ValidationResult.Fail($"{fieldName} must be between {min} and {max}.");
            return ValidationResult.Ok();
        }

        public static bool TryParseTime(string? value, out TimeSpan result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(value)) return false;
            var s = value.Trim();
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out result)) return true;
            if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            {
                result = dt.TimeOfDay;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Computes great-circle distance in meters using the Haversine formula.
        /// </summary>
        public static double CalculateHaversineMeters(double lat1, double lon1, double lat2, double lon2)
        {
            const double earthRadiusMeters = 6371000.0;
            double dLat = (lat2 - lat1) * Math.PI / 180.0;
            double dLon = (lon2 - lon1) * Math.PI / 180.0;
            double rLat1 = lat1 * Math.PI / 180.0;
            double rLat2 = lat2 * Math.PI / 180.0;

            double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                     + Math.Cos(rLat1) * Math.Cos(rLat2) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
            double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(Math.Max(0, 1 - a)));
            return earthRadiusMeters * c;
        }
    }
}
