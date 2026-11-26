using System.Text.RegularExpressions;

namespace DentalClinic.Modules.Clinic.Domain;

internal static partial class ClinicGuard
{
    public const int ProvisioningKeyMaxLength = 64;

    /// <summary>SQL twin of <see cref="ProvisioningKeyPattern"/> (check constraints on doctors and services).</summary>
    public const string ProvisioningKeySqlPattern = @"^[a-z][a-z0-9]*(\.[a-z0-9]+(-[a-z0-9]+)*)+$";

    /// <summary>Validates a provisioning key such as <c>service.root-canal</c>: lower-case dotted segments, at most 64 characters.</summary>
    public static string ProvisioningKey(string value)
    {
        if (value is null || value.Length > ProvisioningKeyMaxLength || !ProvisioningKeyPattern().IsMatch(value))
        {
            throw new ArgumentException("Invalid provisioning key.", nameof(value));
        }

        return value;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]*(\.[a-z0-9]+(-[a-z0-9]+)*)+$")]
    private static partial Regex ProvisioningKeyPattern();

    /// <summary>Trims and validates a required display name (mirrors the database check constraints).</summary>
    public static string RequiredName(string value, int maxLength, string parameterName)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException("Name is required.", parameterName);
        }

        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"Name cannot exceed {maxLength} characters.", parameterName);
        }

        return trimmed;
    }
}
