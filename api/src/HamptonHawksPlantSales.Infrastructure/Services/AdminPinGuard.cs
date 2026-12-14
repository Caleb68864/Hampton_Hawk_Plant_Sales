using System.Security.Cryptography;
using System.Text;
using FluentValidation;

namespace HamptonHawksPlantSales.Infrastructure.Services;

public static class AdminPinGuard
{
    private static readonly object FailureLock = new();
    private static int _failedAttempts;
    private static DateTime? _windowStartedAt;

    public static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public static bool TryOverride(string? pin, string? reason, string expectedPin)
    {
        if (string.IsNullOrWhiteSpace(pin))
            return false;

        lock (FailureLock)
        {
            var now = UtcNow();
            if (_windowStartedAt.HasValue && now - _windowStartedAt.Value >= TimeSpan.FromMinutes(1))
            {
                _windowStartedAt = null;
                _failedAttempts = 0;
            }

            if (_failedAttempts >= 30)
                throw new ValidationException("Too many admin PIN attempts. Try again in a minute.");

            if (string.IsNullOrEmpty(expectedPin) || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(pin),
                    Encoding.UTF8.GetBytes(expectedPin)))
            {
                _windowStartedAt ??= now;
                _failedAttempts++;
                throw new ValidationException("Invalid admin PIN.");
            }
        }

        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationException("Admin reason is required for override.");

        return true;
    }

    public static void ResetForTests()
    {
        lock (FailureLock)
        {
            _failedAttempts = 0;
            _windowStartedAt = null;
            UtcNow = () => DateTime.UtcNow;
        }
    }
}
