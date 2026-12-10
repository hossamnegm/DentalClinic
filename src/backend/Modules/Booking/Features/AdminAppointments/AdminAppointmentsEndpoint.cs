using System.Globalization;
using System.Text;
using DentalClinic.Modules.Booking.Availability;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.Clinic.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features.AdminAppointments;

public sealed record AdminNamedRef(Guid Id, string? Name);

/// <summary>
/// Patient contact for authorized staff only. Phone is E.164 (display LTR) and is the record's CURRENT contact: null
/// when it has none (EDHR-002B).
/// </summary>
public sealed record AdminPatientRef(Guid Id, string? FullName, string? PhoneE164, string? RecordNumber = null);

/// <param name="StartLocal">Clinic-local start with its UTC offset.</param>
/// <param name="AppointmentEndLocal">Start + service duration: the patient-facing end (buffer excluded).</param>
/// <param name="OccupiedUntilUtc">End of the occupied calendar interval: duration + buffer (staff/cleanup time is NOT treatment time).</param>
/// <param name="TimeZone">The appointment's stored zone (the zone its current interval was validated in); <c>StartLocal</c> and
/// <c>AppointmentEndLocal</c> are in this zone and match command receipts, events and history (DEC-019 snapshot).</param>
/// <param name="CalendarDate">The clinic-local date in the CURRENTLY configured clinic zone (the page's <c>timeZone</c>): the
/// same date the <c>from</c>/<c>to</c> filter used. Calendars group by this, so every returned item is in exactly one column.</param>
/// <param name="CalendarStartLocal">Start in the configured clinic zone (calendar display).</param>
/// <param name="CalendarEndLocal">Start + duration in the configured clinic zone (calendar display).</param>
/// <param name="Source">MVP-010: <c>patient</c> (online booking with an OTP-verified phone) or <c>staff</c> (created in the
/// admin portal by <paramref name="CreatedByStaffId"/>).</param>
public record AdminAppointmentDto(
    Guid Id,
    string Reference,
    string Status,
    DateTime StartAtUtc,
    DateTimeOffset StartLocal,
    DateTimeOffset AppointmentEndLocal,
    int DurationMinutes,
    int BufferMinutes,
    DateTime OccupiedUntilUtc,
    AdminNamedRef Doctor,
    AdminNamedRef Service,
    AdminPatientRef Patient,
    DateTime CreatedAtUtc,
    int Version,
    string TimeZone,
    DateOnly CalendarDate,
    DateTimeOffset CalendarStartLocal,
    DateTimeOffset CalendarEndLocal,
    string Source,
    Guid? CreatedByStaffId);

/// <summary>
/// One committed change. Times are clinic-local; the reason is staff-entered text (admin-only). <c>actor</c> is
/// <c>staff</c> (with <c>staffAccountId</c>) or, MVP-009, <c>patient</c> (self-service cancellation; no staff id).
/// </summary>
public sealed record AdminAppointmentHistoryDto(
    Guid Id,
    string Action,
    string FromStatus,
    string ToStatus,
    DateTimeOffset FromStartLocal,
    DateTimeOffset ToStartLocal,
    string FromTimeZone,
    string ToTimeZone,
    string? Reason,
    Guid? StaffAccountId,
    int VersionAfter,
    DateTime OccurredAtUtc,
    string Actor);

/// <summary>
/// Detail view: the list item plus its append-only history (oldest first) and the actions the CURRENT state allows AT
/// THE SERVER'S NOW (<c>checked_in</c>, <c>in_progress</c>, <c>completed</c>, <c>no_show</c>, <c>cancel</c>,
/// <c>reschedule</c>). The server re-checks everything on each command; this list only drives the UI.
/// </summary>
public sealed record AdminAppointmentDetailDto : AdminAppointmentDto
{
    public AdminAppointmentDetailDto(
        AdminAppointmentDto source, IReadOnlyList<AdminAppointmentHistoryDto> history, IReadOnlyList<string> allowedActions,
        DateTime? noShowAllowedFromUtc, string? staffBookingMode, string? immediateBookingReason, AdminAppointmentSubjectDto subject)
        : base(source)
    {
        Subject = subject;
        History = history;
        AllowedActions = allowedActions;
        NoShowAllowedFromUtc = noShowAllowedFromUtc;
        StaffBookingMode = staffBookingMode;
        ImmediateBookingReason = immediateBookingReason;
    }

    public IReadOnlyList<AdminAppointmentHistoryDto> History { get; }

    public IReadOnlyList<string> AllowedActions { get; }

    /// <summary>EDHR-002B: whom the visit is for, or unconfirmed. Separate from the booking record in <c>Patient</c>.</summary>
    public AdminAppointmentSubjectDto Subject { get; }

    /// <summary>For a confirmed appointment: start + 15 min (DEC-026), when <c>no_show</c> becomes allowed; otherwise null.</summary>
    public DateTime? NoShowAllowedFromUtc { get; }

    /// <summary>Staff-created only: <c>regular</c> or <c>immediate</c> (MVP-014); null for patient bookings.</summary>
    public string? StaffBookingMode { get; }

    /// <summary>The administrative reason of an immediate staff booking (admin-only evidence); otherwise null.</summary>
    public string? ImmediateBookingReason { get; }
}

public sealed record AdminAppointmentPage(
    DateOnly From,
    DateOnly To,
    string TimeZone,
    IReadOnlyList<AdminAppointmentDto> Items,
    string? NextCursor);

/// <summary>
/// Read-only staff views of appointments (MVP-005). Mapped on the host's <c>/api/admin</c> group;
/// <c>appointments.read</c> (EDHR-002A, access audited before data is returned); responses are <c>no-store</c>. Writes live elsewhere: lifecycle commands
/// (<see cref="AppointmentCommandEndpoints"/>) and staff booking (<c>StaffBookingEndpoint</c>, MVP-010).
/// <list type="bullet">
/// <item><c>GET /api/admin/appointments?from=&amp;to=&amp;doctorId=&amp;status=&amp;reference=&amp;limit=&amp;cursor=</c>:
///   clinic-local inclusive date range (default today … today+6, at most 31 days), ordered by start then id, keyset
///   pagination (<c>limit</c> 1–100, default 50).</item>
/// <item><c>GET /api/admin/appointments/{reference}</c>: one appointment.</item>
/// </list>
/// Doctor/service labels and patient contacts are loaded through Clinic/Patients contracts in ONE batched call each
/// per response (no per-row queries, no cross-schema joins).
/// </summary>
internal static class AdminAppointmentsEndpoint
{
    public const int MaxRangeDays = 31;

    /// <summary>
    /// Representable bounds: a local day's start/end converted with any UTC offset (±14 h) must stay inside
    /// <see cref="DateTime"/>'s range, so the first and last calendar days are excluded. Not a business rule.
    /// </summary>
    public static readonly DateOnly MinSupportedDate = DateOnly.MinValue.AddDays(1);

    public static readonly DateOnly MaxSupportedDate = DateOnly.MaxValue.AddDays(-1);
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;

    public static void Map(IEndpointRouteBuilder admin)
    {
        admin.MapGet("/appointments", ListAsync).WithTags("Admin appointments")
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsRead));
        admin.MapGet("/appointments/{reference}", GetAsync).WithTags("Admin appointments")
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsRead));
        AppointmentCommandEndpoints.Map(admin); // MVP-006: status / cancel / reschedule (+ reschedule-options)
        AppointmentSubjectEndpoint.Map(admin);  // EDHR-002B: POST /appointments/{reference}/subject
        PatientAppointmentSummaryEndpoint.Map(admin); // EDHR-002C: POST /appointments/patient-summaries
    }

    internal static async Task<Results<Ok<AdminAppointmentPage>, ProblemHttpResult>> ListAsync(
        string? from, string? to, string? doctorId, string? status, string? reference, int? limit, string? cursor,
        BookingDbContext db, BookingPolicyStore timeZones, IClinicDirectory clinic, IPatientContactReader patients,
        TimeProvider clock, HttpContext http, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (await timeZones.GetTimeZoneAsync(cancellationToken) is not { } timeZone)
        {
            return TimeZoneNotConfigured();
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), timeZone).DateTime);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        // Validate first, compute second: no DateOnly/DateTime arithmetic happens on an unchecked date.
        var fromDate = ParseDate(from, "from", errors) ?? today;
        var parsedTo = ParseDate(to, "to", errors);
        DateOnly toDate = default;
        if (!errors.ContainsKey("from") && (fromDate < MinSupportedDate || fromDate > MaxSupportedDate))
        {
            errors["from"] = [$"'from' must be between {MinSupportedDate:yyyy-MM-dd} and {MaxSupportedDate:yyyy-MM-dd}."];
        }

        if (!errors.ContainsKey("to") && parsedTo is { } explicitTo && (explicitTo < MinSupportedDate || explicitTo > MaxSupportedDate))
        {
            errors["to"] = [$"'to' must be between {MinSupportedDate:yyyy-MM-dd} and {MaxSupportedDate:yyyy-MM-dd}."];
        }

        if (errors.Count == 0)
        {
            // Default range: from … from+6, clipped to the supported maximum (never overflows).
            toDate = parsedTo ?? DateOnly.FromDayNumber(Math.Min(fromDate.DayNumber + 6, MaxSupportedDate.DayNumber));
            if (toDate < fromDate || toDate.DayNumber - fromDate.DayNumber >= MaxRangeDays)
            {
                errors["to"] = [$"'to' must be on or after 'from' and the range at most {MaxRangeDays} days."];
            }
        }

        Guid? doctor = null;
        if (doctorId is not null)
        {
            if (Guid.TryParseExact(doctorId, "D", out var parsed) && parsed != Guid.Empty)
            {
                doctor = parsed;
            }
            else
            {
                errors["doctorId"] = ["doctorId must be a UUID."];
            }
        }

        var statusFilter = AppointmentTransitions.FromApi(status);
        if (status is not null && statusFilter is null)
        {
            errors["status"] = ["status must be one of confirmed, checked_in, in_progress, completed, cancelled, no_show."];
        }

        if (reference is not null && !IsReference(reference))
        {
            errors["reference"] = ["reference must look like DC-XXXXX-XXXXX."];
        }

        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            errors["limit"] = [$"limit must be 1-{MaxLimit}."];
        }

        (DateTime StartUtc, Guid Id)? after = null;
        if (cursor is not null)
        {
            if (DecodeCursor(cursor) is { } decoded)
            {
                after = decoded;
            }
            else
            {
                errors["cursor"] = ["cursor is invalid."];
            }
        }

        if (errors.Count > 0)
        {
            return InvalidQuery(errors);
        }

        var fromUtc = StartOfLocalDayUtc(fromDate, timeZone);
        var toUtc = StartOfLocalDayUtc(toDate.AddDays(1), timeZone);
        var query = db.Appointments.AsNoTracking().Where(a => a.StartAtUtc >= fromUtc && a.StartAtUtc < toUtc);
        if (doctor is { } d)
        {
            query = query.Where(a => a.DoctorId == d);
        }

        if (reference is not null)
        {
            query = query.Where(a => a.Reference == reference);
        }

        if (status is not null)
        {
            query = query.Where(a => a.Status == statusFilter);
        }

        if (after is { } c)
        {
            query = query.Where(a => a.StartAtUtc > c.StartUtc || (a.StartAtUtc == c.StartUtc && a.Id.CompareTo(c.Id) > 0));
        }

        var rows = await query.OrderBy(a => a.StartAtUtc).ThenBy(a => a.Id).Take(size + 1).ToListAsync(cancellationToken);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? EncodeCursor(page[^1].StartAtUtc, page[^1].Id) : null;

        var items = await ProjectAsync(page, timeZone, clinic, patients, cancellationToken);
        // EDHR-002A: the audit row is committed BEFORE patient data leaves the server (else 503, no data). No filter values.
        var access = StaffAccessResults.Current(http);
        await audit.RecordCommittedAsync(StaffAccessResults.Entry(http, access, StaffPermissions.AppointmentsRead, AccessAuditActions.List,
            AccessAuditResources.Appointment, null, AccessAuditOutcomes.Allowed), cancellationToken);
        return TypedResults.Ok(new AdminAppointmentPage(fromDate, toDate, timeZone.Id, items, next));
    }

    internal static async Task<Results<Ok<AdminAppointmentDetailDto>, ProblemHttpResult>> GetAsync(
        string reference, BookingDbContext db, BookingPolicyStore timeZones, IClinicDirectory clinic, IPatientContactReader patients,
        TimeProvider clock, HttpContext http, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (await timeZones.GetTimeZoneAsync(cancellationToken) is not { } timeZone)
        {
            return TimeZoneNotConfigured();
        }

        var appointment = IsReference(reference)
            ? await db.Appointments.AsNoTracking().SingleOrDefaultAsync(a => a.Reference == reference, cancellationToken)
            : null;
        if (appointment is null)
        {
            return Problem(StatusCodes.Status404NotFound, "admin.appointment_not_found", "Appointment not found.", "No appointment has this reference.");
        }

        var item = (await ProjectAsync([appointment], timeZone, clinic, patients, cancellationToken))[0];
        var history = await db.AppointmentHistory.AsNoTracking()
            .Where(h => h.AppointmentId == appointment.Id)
            .OrderBy(h => h.VersionAfter)
            .ToListAsync(cancellationToken);
        var staffRecord = appointment.Source == AppointmentSource.Staff
            ? await db.StaffBookings.AsNoTracking().Where(r => r.AppointmentId == appointment.Id)
                .Select(r => new { r.BookingMode, r.ImmediateReason }).SingleOrDefaultAsync(cancellationToken)
            : null;
        static DateTimeOffset Local(DateTime utc, string zone) =>
            TimeZoneInfo.ConvertTime(new DateTimeOffset(utc, TimeSpan.Zero), TimeZoneInfo.FindSystemTimeZoneById(zone));
        var access = StaffAccessResults.Current(http);
        var subjects = await db.AppointmentSubjects.AsNoTracking().Where(s => s.AppointmentId == appointment.Id)
            .OrderBy(s => s.Sequence).ToListAsync(cancellationToken);
        AdminPatientRef? subjectRef = null;
        if (subjects.Count > 0)
        {
            var contact = await patients.GetContactAsync(subjects[^1].SubjectPatientId, cancellationToken);
            subjectRef = new AdminPatientRef(subjects[^1].SubjectPatientId, contact?.FullName, contact?.PhoneE164, contact?.RecordNumber);
        }

        var subject = new AdminAppointmentSubjectDto(
            subjects.Count == 0 ? "unconfirmed" : "assigned",
            subjects.Count == 0 ? 0 : subjects[^1].Sequence,
            subjectRef,
            AppointmentSubjectEndpoint.IsAssignable(appointment.Status) && access.Has(StaffPermissions.AppointmentsSubjectAssign),
            [.. subjects.Select(s => new AdminSubjectEntryDto(s.Sequence, s.SubjectPatientId, s.Reason, s.AssignedByStaffId, s.AssignedAtUtc))]);
        await audit.RecordCommittedAsync(StaffAccessResults.Entry(http, access, StaffPermissions.AppointmentsRead, AccessAuditActions.Read,
            AccessAuditResources.Appointment, appointment.Id, AccessAuditOutcomes.Allowed), cancellationToken);
        return TypedResults.Ok(new AdminAppointmentDetailDto(
            item,
            [.. history.Select(h => new AdminAppointmentHistoryDto(
                h.Id, BookingDbContext.ActionToDatabase(h.Action), StatusName(h.FromStatus), StatusName(h.ToStatus),
                Local(h.FromStartAtUtc, h.FromTimeZoneId), Local(h.ToStartAtUtc, h.ToTimeZoneId), h.FromTimeZoneId, h.ToTimeZoneId,
                h.Reason, h.StaffAccountId, h.VersionAfter, h.OccurredAtUtc, BookingDbContext.ActorToDatabase(h.Actor)))],
            AllowedActions(appointment, clock.GetUtcNow().UtcDateTime, access),
            appointment.Status == AppointmentStatus.Confirmed ? NoShowPolicy.EligibleFromUtc(appointment.StartAtUtc) : null,
            staffRecord?.BookingMode,
            staffRecord?.ImmediateReason,
            subject));
    }

    /// <summary>
    /// UI hints derived from the transition table (DEC-019), the time rules and the CALLER's current permissions
    /// (EDHR-002A, <see cref="AppointmentActionPermissions"/>); commands re-validate everything on the server.
    /// </summary>
    internal static IReadOnlyList<string> AllowedActions(Appointment appointment, DateTime nowUtc, StaffAccessSnapshot access)
    {
        var actions = AppointmentTransitions.From(appointment.Status)
            .Where(t => t != AppointmentStatus.NoShow || NoShowPolicy.IsEligible(appointment.StartAtUtc, nowUtc)) // time-aware (DEC-026)
            .Where(t => access.Has(AppointmentActionPermissions.For(t)))
            .Select(t => t == AppointmentStatus.Cancelled ? "cancel" : StatusName(t))
            .ToList();
        if (appointment.Status == AppointmentStatus.Confirmed && appointment.StartAtUtc > nowUtc
            && access.Has(StaffPermissions.AppointmentsManage))
        {
            actions.Add("reschedule");
        }

        return actions;
    }

    /// <summary>One Clinic call and one Patients call for the whole page.</summary>
    private static async Task<List<AdminAppointmentDto>> ProjectAsync(
        List<Appointment> page, TimeZoneInfo timeZone, IClinicDirectory clinic, IPatientContactReader patients, CancellationToken cancellationToken)
    {
        if (page.Count == 0)
        {
            return [];
        }

        var labels = await clinic.GetLabelsAsync(
            [.. page.Select(a => a.DoctorId).Distinct()], [.. page.Select(a => a.ServiceId).Distinct()], cancellationToken);
        var contacts = await patients.GetContactsAsync([.. page.Select(a => a.PatientId).Distinct()], cancellationToken);

        return [.. page.Select(a =>
        {
            contacts.TryGetValue(a.PatientId, out var contact);
            // Local times use the appointment's OWN stored zone (the zone its current interval was validated in), so
            // list, detail, command receipts and events agree even after the clinic zone setting changes (DEC-019).
            var zone = TimeZoneInfo.FindSystemTimeZoneById(a.TimeZoneId);
            var calendarStart = TimeZoneInfo.ConvertTime(new DateTimeOffset(a.StartAtUtc, TimeSpan.Zero), timeZone);
            return new AdminAppointmentDto(
                a.Id,
                a.Reference,
                StatusName(a.Status),
                a.StartAtUtc,
                TimeZoneInfo.ConvertTime(new DateTimeOffset(a.StartAtUtc, TimeSpan.Zero), zone),
                TimeZoneInfo.ConvertTime(new DateTimeOffset(a.StartAtUtc.AddMinutes(a.DurationMinutes), TimeSpan.Zero), zone),
                a.DurationMinutes,
                a.BufferMinutes,
                a.EndAtUtc,
                new AdminNamedRef(a.DoctorId, labels.DoctorNames.GetValueOrDefault(a.DoctorId)),
                new AdminNamedRef(a.ServiceId, labels.ServiceNames.GetValueOrDefault(a.ServiceId)),
                new AdminPatientRef(a.PatientId, contact?.FullName, contact?.PhoneE164, contact?.RecordNumber),
                a.CreatedAtUtc,
                a.Version,
                zone.Id,
                DateOnly.FromDateTime(calendarStart.DateTime),
                calendarStart,
                TimeZoneInfo.ConvertTime(new DateTimeOffset(a.StartAtUtc.AddMinutes(a.DurationMinutes), TimeSpan.Zero), timeZone),
                BookingDbContext.SourceToDatabase(a.Source),
                a.CreatedByStaffId);
        })];
    }

    /// <summary>
    /// The first instant of a clinic-local date in UTC. If local midnight does not exist (spring-forward at 00:00) the
    /// day starts at the first valid minute; if it occurs twice, the earlier occurrence is used.
    /// </summary>
    internal static DateTime StartOfLocalDayUtc(DateOnly date, TimeZoneInfo timeZone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (timeZone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        var offset = timeZone.IsAmbiguousTime(local) ? timeZone.GetAmbiguousTimeOffsets(local).Max() : timeZone.GetUtcOffset(local);
        return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
    }

    private static DateOnly? ParseDate(string? value, string name, Dictionary<string, string[]> errors)
    {
        if (value is null)
        {
            return null;
        }

        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return date;
        }

        errors[name] = [$"{name} must be a clinic-local date (yyyy-MM-dd)."];
        return null;
    }

    internal static bool IsReference(string value) => System.Text.RegularExpressions.Regex.IsMatch(value, BookingReference.DatabasePattern);

    internal static string EncodeCursor(DateTime startUtc, Guid id) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{startUtc.Ticks}:{id:N}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static (DateTime StartUtc, Guid Id)? DecodeCursor(string cursor)
    {
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - (padded.Length % 4)) % 4);
            var parts = Encoding.ASCII.GetString(Convert.FromBase64String(padded)).Split(':');
            return parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                   && ticks is > 0 && ticks <= DateTime.MaxValue.Ticks && Guid.TryParseExact(parts[1], "N", out var id)
                ? (new DateTime(ticks, DateTimeKind.Utc), id)
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal static string StatusName(AppointmentStatus status) => AppointmentTransitions.ToApi(status);

    private static ProblemHttpResult InvalidQuery(Dictionary<string, string[]> errors) =>
        TypedResults.Problem(detail: "One or more query parameters are invalid.", statusCode: StatusCodes.Status400BadRequest,
            title: "Invalid appointment query.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "admin.invalid_appointment_query", ["errors"] = errors });

    internal static ProblemHttpResult TimeZoneNotConfigured() =>
        Problem(StatusCodes.Status503ServiceUnavailable, "admin.clinic_timezone_not_configured", "Clinic time zone not configured.",
            "The clinic time zone comes from the booking policy (booking.booking_policy); apply the Booking migrations.");

    private static ProblemHttpResult Problem(int status, string code, string title, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
}
