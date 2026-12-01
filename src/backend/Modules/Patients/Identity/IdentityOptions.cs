namespace DentalClinic.Modules.Patients.Identity;

/// <summary>
/// Configuration section <c>Patients:Identity</c>. Phone-sharing activation is deliberately NOT here: no configuration
/// value can activate it.
/// </summary>
public sealed class IdentityOptions
{
    public const string SectionName = "Patients:Identity";

    /// <summary>
    /// OD-ID-04/06 (owner-approved default 5): SOFT alert threshold of simultaneously open provisional records on one
    /// phone. Above it records are still created or reused and one deduplicated review alert is escalated; no booking is
    /// refused and nothing public changes.
    /// </summary>
    public int ProvisionalAlertThreshold { get; set; } = 5;
}
