namespace DentalClinic.Modules.Clinic.Features.Provisioning;

internal sealed record DoctorSpec(string Key, string Name);

/// <param name="Number">Row number in docs/CLINIC_PROFILE.md (display order only).</param>
internal sealed record ServiceSpec(int Number, string Key, string Name, int DurationMinutes, int BufferMinutes);

internal sealed record WorkingHoursSpec(DayOfWeek Weekday, TimeOnly Start, TimeOnly End);

/// <summary>
/// The owner-approved bookable clinic data (Issue #28, MVP-013): the code twin of the "Bookable catalog" section of
/// <c>docs/CLINIC_PROFILE.md</c>, which is canonical. A test keeps the two identical. Only bookable data lives here:
/// identity, contact, address and marketing facts stay in the document until the Public Website Completion phase.
/// Prices are not listed on purpose: every service is created with a NULL price (hidden, no currency).
/// </summary>
internal static class ApprovedClinicProfile
{
    /// <summary>The policy values approved with MVP-012 (DEC-024). Validated by the command, never written by it.</summary>
    public const string TimeZoneId = "Africa/Cairo";

    public const int SlotIncrementMinutes = 15;

    public const int MinimumLeadTimeMinutes = 60;

    public const int MaximumDaysAhead = 30;

    public static readonly DoctorSpec Doctor = new("doctor.ahmed-hashem", "د. أحمد هاشم");

    public static readonly IReadOnlyList<ServiceSpec> Services =
    [
        new(1, "service.consultation", "كشف واستشارة أسنان", 30, 10),
        new(2, "service.cleaning-scaling", "تنظيف الأسنان وإزالة الجير", 45, 10),
        new(3, "service.fillings", "حشوات الأسنان التجميلية والعلاجية", 60, 10),
        new(4, "service.root-canal", "علاج العصب (حشو الجذور)", 90, 10),
        new(5, "service.simple-extraction", "خلع الأسنان البسيط", 45, 10),
        new(6, "service.whitening", "تبييض الأسنان", 60, 10),
        new(7, "service.prosthodontic-consultation", "استشارة التركيبات الثابتة والمتحركة", 30, 10),
        new(8, "service.follow-up", "متابعة بعد العلاج", 15, 10),
    ];

    /// <summary>Sunday to Thursday 16:00–22:00 clinic-local; Friday and Saturday closed; no recurring break.</summary>
    public static readonly IReadOnlyList<WorkingHoursSpec> WorkingHours =
    [
        .. new[] { DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday }
            .Select(day => new WorkingHoursSpec(day, new TimeOnly(16, 0), new TimeOnly(22, 0))),
    ];
}
