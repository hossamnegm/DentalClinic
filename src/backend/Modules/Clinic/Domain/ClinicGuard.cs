namespace DentalClinic.Modules.Clinic.Domain;

internal static class ClinicGuard
{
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
