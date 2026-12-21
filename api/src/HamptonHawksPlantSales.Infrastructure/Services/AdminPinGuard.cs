using System.Security.Cryptography;
using System.Text;
using FluentValidation;

namespace HamptonHawksPlantSales.Infrastructure.Services;

public static class AdminPinGuard
{
    private static readonly AsyncLocal<string?> CurrentClientKey = new();

    /// <summary>
    /// The calling client's address, set per request by middleware (after forwarded
    /// headers are applied, so it is the trusted-proxy-resolved address). Outside a
    /// request (tests, jobs) every caller shares the "unknown" bucket.
    /// </summary>
    public static string? ClientKey
    {
        get => CurrentClientKey.Value;
        set => CurrentClientKey.Value = value;
    }

    public static bool TryOverride(string? pin, string? reason, string expectedPin)
    {
        if (string.IsNullOrWhiteSpace(pin))
            return false;

        var key = ClientKey ?? "unknown";
        if (AdminPinFailures.IsLockedOut(key))
            throw new ValidationException("Too many admin PIN attempts. Try again in a minute.");

        if (string.IsNullOrEmpty(expectedPin) || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(pin),
                Encoding.UTF8.GetBytes(expectedPin)))
        {
            AdminPinFailures.RecordFailure(key);
            throw new ValidationException("Invalid admin PIN.");
        }

        if (string.IsNullOrWhiteSpace(reason))
            throw new ValidationException("Admin reason is required for override.");

        return true;
    }

    public static void ResetForTests()
    {
        AdminPinFailures.ResetForTests();
        ClientKey = null;
    }
}
