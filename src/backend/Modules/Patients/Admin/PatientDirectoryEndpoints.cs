using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DentalClinic.Modules.Patients.Admin;

// ---------------- contract (EDHR-002C) ----------------

public sealed record DirectorySearchRequest(string? Query, string? Status, string? Cursor, int? Limit);

/// <param name="AgeYears">Null when the date of birth is unknown, or the clinic time zone is unavailable.</param>
public sealed record DirectoryItemDto(
    Guid Id, string RecordNumber, string FullName, string RecordStatus, string IdentityStatus, int? AgeYears, string? DobPrecision,
    string? PrimaryPhone, Guid CanonicalPatientId, int Version);

/// <param name="MatchedBy"><c>record_number</c>, <c>phone</c> or <c>name</c>. No total count is ever returned.</param>
public sealed record DirectoryPage(IReadOnlyList<DirectoryItemDto> Items, string? NextCursor, string MatchedBy, bool AgeUnavailable);

/// <param name="Sex">EDHR-002C-V: optional <c>male</c> or <c>female</c>; omitted means not recorded (never defaulted).</param>
public sealed record RegistrationRequest(
    string? FullName, string? Phone, string? Email, string? DateOfBirth, string? DobPrecision, string? Address, IReadOnlyList<Guid>? AcknowledgedCandidateIds,
    string? Sex = null);

public sealed record RegistrationResponse(Guid PatientId, bool Replayed);

public sealed record DuplicateCandidateDto(
    Guid Id, string RecordNumber, string FullName, string RecordStatus, string IdentityStatus, string? DateOfBirth, IReadOnlyList<string> Rules);

/// <param name="Sex">EDHR-002C-V: <c>male</c>/<c>female</c> sets it; omitted or null keeps the recorded value.</param>
/// <param name="ClearSex">True removes a recorded sex (refused on a confirmed record).</param>
public sealed record DemographicsRequest(
    string? DateOfBirth, string? DobPrecision, string? Email, string? Address, string? Reason, int? ExpectedVersion, string? Sex = null, bool? ClearSex = null);

public sealed record ContactRequest(string? Phone, bool? MakePrimary, string? Reason, int? ExpectedVersion);

public sealed record EndRequest(string? Reason, int? ExpectedVersion);

public sealed record RelationshipRequest(
    string? Kind, Guid? RelatedPatientId, string? RelatedName, string? RelatedPhone, bool? IsPrimary, Guid? ReplacesRelationshipId, string? Reason,
    int? ExpectedVersion);

public sealed record ArchiveRequest(string? Reason, int? ExpectedVersion);

public sealed record MergePreviewRequest(Guid? SourceId, Guid? TargetId);

public sealed record MergeRequest(Guid? SourceId, Guid? TargetId, int? ExpectedSourceVersion, int? ExpectedTargetVersion, string? Reason, bool? ComparisonConfirmed);

public sealed record MergeReversalRequest(string? Reason, int? ExpectedTargetVersion);

public sealed record ProfileContactDto(Guid Id, string Phone, bool IsPrimary, bool OnlineSelfService, DateTime CreatedAtUtc, DateTime? EndedAtUtc);

/// <summary>A nonclinical link. It grants no booking, self-service or clinical access; <c>guardian</c> is only a label.</summary>
public sealed record ProfileRelationshipDto(
    Guid Id, Guid PatientId, string Kind, Guid? RelatedPatientId, string? RelatedRecordNumber, string? RelatedFullName, string? RelatedName,
    string? RelatedPhone, bool IsPrimary, DateTime CreatedAtUtc, DateTime? EndedAtUtc);

public sealed record ClusterMemberDto(Guid Id, string RecordNumber, string FullName);

public sealed record MergeHistoryDto(
    Guid Id, Guid SourcePatientId, string SourceRecordNumber, Guid TargetPatientId, string TargetRecordNumber, DateTime MergedAtUtc,
    DateTime? ReversedAtUtc, bool Reversible);

/// <param name="AgeStatus"><c>known</c>, <c>unknown</c> (no date of birth) or <c>unavailable</c> (clinic zone unavailable).</param>
/// <param name="SelfServicePhones">Phones that may manage this record's bookings online (002B grants; never implied).</param>
public sealed record PatientProfileDto(
    PatientRecordDto Patient,
    string RecordStatus,
    Guid CanonicalPatientId,
    string? CanonicalRecordNumber,
    string? DateOfBirth,
    string? DobPrecision,
    string AgeStatus,
    string? Email,
    string? Address,
    DateTime CreatedAtUtc,
    IReadOnlyList<ProfileContactDto> Contacts,
    IReadOnlyList<string> SelfServicePhones,
    IReadOnlyList<ProfileRelationshipDto> Relationships,
    IReadOnlyList<ProfileRelationshipDto> RelatedToThisRecord,
    IReadOnlyList<ClusterMemberDto> ClusterMembers,
    IReadOnlyList<MergeHistoryDto> Merges,
    bool PhoneSharingEnabled,
    string? Sex = null,
    bool PatientConfirmationEnabled = false);

public sealed record RevisionDto(int Version, string Action, JsonElement Snapshot, string? Reason, Guid ChangedByStaffId, DateTime ChangedAtUtc);

/// <param name="Appointments">Null when Booking could not answer ("unavailable", never "none").</param>
public sealed record MergeSideDto(
    PatientProfileDto Profile, IReadOnlyList<Guid> ClusterIds, PatientAppointmentSummary? Appointments);

public sealed record MergePreviewDto(MergeSideDto Source, MergeSideDto Target, IReadOnlyList<string> Warnings);

public sealed record MergeResponse(Guid MergeId, Guid TargetPatientId);

/// <param name="LaterTargetChanges">Patients rows the target gained after the merge (kind:id). They stay on the target.</param>
/// <param name="AppointmentsAfterMerge">Null when Booking could not answer.</param>
public sealed record MergeReversalResponse(Guid MergeId, Guid TargetPatientId, IReadOnlyList<string> LaterTargetChanges, bool? AppointmentsAfterMerge);

/// <summary>EDHR-002C directory settings. A technical safety default, not a business policy; configurable.</summary>
public sealed class DirectoryOptions
{
    public const string SectionName = "Patients:Directory";

    public int SearchesPerMinutePerStaff { get; set; } = 30;
}

/// <summary>Per-staff fixed window for directory searches and the recent list (FR-PAT-05).</summary>
internal sealed class DirectorySearchLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> limiter;

    public DirectorySearchLimiter(IOptions<DirectoryOptions> options)
    {
        var permits = options.Value.SearchesPerMinutePerStaff;
        limiter = PartitionedRateLimiter.Create<Guid, Guid>(staff => RateLimitPartition.GetFixedWindowLimiter(staff, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permits,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));
    }

    public bool TryAcquire(Guid staffAccountId)
    {
        using var lease = limiter.AttemptAcquire(staffAccountId);
        return lease.IsAcquired;
    }

    public void Dispose() => limiter.Dispose();
}

/// <summary>Age from a date of birth at a clinic-local date. Feb 29 birthdays count on Feb 28 in common years.</summary>
internal static class PatientAge
{
    /// <summary>The age, or null when the date of birth is after <paramref name="today"/> (never a negative age).</summary>
    public static int? Known(DateOnly dateOfBirth, DateOnly today) => dateOfBirth > today ? null : Years(dateOfBirth, today);

    public static int Years(DateOnly dateOfBirth, DateOnly today)
    {
        var age = today.Year - dateOfBirth.Year;
        return dateOfBirth.AddYears(age) > today ? age - 1 : age;
    }
}

/// <summary>
/// EDHR-002C staff directory endpoints (nonclinical). Default-deny route metadata; terms, names and phones travel in
/// bodies only; protected reads are audited (ids only, never a term) before data leaves; writes are audited in their
/// transaction. No clinical data, no verification, no guardian authority.
/// </summary>
internal static partial class PatientAdminEndpoints
{
    public const int DirectoryDefaultLimit = 20;
    public const int DirectoryMaxLimit = 50;
    public const int RecentLimit = 20;
    public const int MinNameSearchLength = 2;
    public const int MinPhoneSearchDigits = 6;
    private const int MaxQueryLength = 100;

    private static void MapDirectory(RouteGroupBuilder patients)
    {
        patients.MapPost("/search", SearchAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsRead));
        patients.MapGet("/recent", RecentAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsRead));
        patients.MapGet("/{patientId:guid}/profile", ProfileAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsRead));
        patients.MapGet("/{patientId:guid}/revisions", RevisionHistoryAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsWrite));
        patients.MapPost("", RegisterAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsWrite));
        patients.MapPut("/{patientId:guid}/demographics", DemographicsAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsWrite));
        patients.MapPost("/{patientId:guid}/contacts", AddContactAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsWrite));
        patients.MapPost("/{patientId:guid}/contacts/{contactId:guid}/end", EndContactAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsWrite));
        patients.MapPost("/{patientId:guid}/relationships", AddRelationshipAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsWrite));
        patients.MapPost("/{patientId:guid}/relationships/{relationshipId:guid}/end", EndRelationshipAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsWrite));
        patients.MapPost("/{patientId:guid}/archive", ArchiveAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsArchive));
        patients.MapPost("/{patientId:guid}/reactivate", ReactivateAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsArchive));
        patients.MapPost("/merge-preview", MergePreviewAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsMerge));
        patients.MapPost("/merges", MergeAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsMerge));
        patients.MapPost("/merges/{mergeId:guid}/reversal", ReverseMergeAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsMerge));
    }

    // ---------------- reads ----------------

    internal static async Task<IResult> SearchAsync(
        DirectorySearchRequest? request, HttpContext http, PatientsDbContext db, DirectorySearchLimiter limiter, IBookingPolicyReader policy,
        TimeProvider clock, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var status = request?.Status ?? RecordStatuses.Active;
        if (status is not (RecordStatuses.Active or RecordStatuses.Archived or "all"))
        {
            errors.Add(("status", "status must be active, archived or all."));
        }

        var limit = request?.Limit ?? DirectoryDefaultLimit;
        if (limit is < 1 or > DirectoryMaxLimit)
        {
            errors.Add(("limit", $"limit must be 1-{DirectoryMaxLimit}."));
        }

        (string Key, Guid Id)? after = null;
        if (request?.Cursor is { } cursor)
        {
            after = DecodeDirectoryCursor(cursor);
            if (after is null)
            {
                errors.Add(("cursor", "cursor is invalid."));
            }
        }

        var query = request?.Query?.Trim() ?? string.Empty;
        var kind = ClassifyQuery(query, out var value);
        if (kind is null)
        {
            errors.Add(("query", $"Enter a record number, at least {MinPhoneSearchDigits} phone digits or at least {MinNameSearchLength} letters of a name."));
        }

        if (errors.Count > 0)
        {
            return InvalidSearch([.. errors]);
        }

        var access = Current(http);
        if (!limiter.TryAcquire(access.StaffAccountId))
        {
            return Problem(429, "patients.search_rate_limited", "Too many searches.", "Wait a minute and search again.");
        }

        var filter = status switch
        {
            RecordStatuses.Active => "p.record_status = 'active'",
            RecordStatuses.Archived => "p.record_status = 'archived'",
            _ => "p.record_status <> 'merged'",
        };
        var (sql, parameters) = kind switch
        {
            // An exact record number also finds an archived or merged record (it then points at its canonical record).
            "record_number" => ("p.record_number = @value", new List<NpgsqlParameter> { new("value", value) }),
            // A match on a merged record answers with its canonical record (FR-PAT-09: the cluster reads as one).
            "phone" => ($"{filter} AND p.id IN (SELECT m.canonical_patient_id FROM patients.patients m WHERE m.id IN (" +
                        "SELECT c.patient_id FROM patients.contact_points c WHERE c.ended_at_utc IS NULL AND c.value LIKE @value ESCAPE '\\' " +
                        "UNION ALL SELECT g.patient_id FROM patients.channel_grants g WHERE g.revoked_at_utc IS NULL AND g.phone_e164 LIKE @value ESCAPE '\\'))",
                new List<NpgsqlParameter> { new("value", value) }),
            _ => ($"{filter} AND p.id IN (SELECT m.canonical_patient_id FROM patients.patients m WHERE m.search_name LIKE '%' || " +
                  "replace(replace(replace(patients.search_normalize(@value), '\\', '\\\\'), '%', '\\%'), '_', '\\_') || '%' ESCAPE '\\')",
                new List<NpgsqlParameter> { new("value", value) }),
        };
        if (after is { } a)
        {
            sql += " AND (p.search_name, p.id) > (@after_key, @after_id)";
            parameters.Add(new NpgsqlParameter("after_key", a.Key));
            parameters.Add(new NpgsqlParameter("after_id", a.Id));
        }

        var rows = await DirectoryRowsAsync(db, $"WHERE {sql} ORDER BY p.search_name, p.id LIMIT {limit + 1}", parameters, cancellationToken);
        var page = rows.Take(limit).ToList();
        var (today, zoneKnown) = await ClinicTodayAsync(policy, clock, cancellationToken);
        await AuditDisclosedAsync(http, audit, page.Select(r => r.Id), "directory_search", cancellationToken);
        return TypedResults.Ok(new DirectoryPage(
            [.. page.Select(r => r.ToDto(zoneKnown ? today : null))],
            rows.Count > limit ? EncodeDirectoryCursor(page[^1].SearchKey, page[^1].Id) : null,
            kind!, !zoneKnown));
    }

    internal static async Task<IResult> RecentAsync(
        HttpContext http, PatientsDbContext db, DirectorySearchLimiter limiter, IBookingPolicyReader policy, TimeProvider clock, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        if (!limiter.TryAcquire(Current(http).StaffAccountId))
        {
            return Problem(429, "patients.search_rate_limited", "Too many searches.", "Wait a minute and search again.");
        }

        // Bounded: the most recently changed active records, never a full list.
        var rows = await DirectoryRowsAsync(db, $"WHERE p.record_status = 'active' ORDER BY p.updated_at_utc DESC, p.id DESC LIMIT {RecentLimit}", [], cancellationToken);
        var (today, zoneKnown) = await ClinicTodayAsync(policy, clock, cancellationToken);
        await AuditDisclosedAsync(http, audit, rows.Select(r => r.Id), "directory_recent", cancellationToken);
        return TypedResults.Ok(new DirectoryPage([.. rows.Select(r => r.ToDto(zoneKnown ? today : null))], null, "recent", !zoneKnown));
    }

    internal static async Task<IResult> ProfileAsync(
        Guid patientId, HttpContext http, PatientsDbContext db, IBookingPolicyReader policy, TimeProvider clock, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var profile = await LoadProfileAsync(db, patientId, policy, clock, cancellationToken);
        if (profile is null)
        {
            return Failure(PatientCommandFailure.PatientNotFound);
        }

        await audit.RecordCommittedAsync(
            Entry(http, StaffPermissions.PatientsRead, AccessAuditActions.Read, AccessAuditResources.Patient, patientId, "profile"), cancellationToken);
        return TypedResults.Ok(profile);
    }

    internal static async Task<IResult> RevisionHistoryAsync(
        Guid patientId, HttpContext http, PatientsDbContext db, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (!await db.Patients.AnyAsync(p => p.Id == patientId, cancellationToken))
        {
            return Failure(PatientCommandFailure.PatientNotFound);
        }

        var rows = await db.PatientRevisions.AsNoTracking().Where(r => r.PatientId == patientId).OrderBy(r => r.Version).ToListAsync(cancellationToken);
        await audit.RecordCommittedAsync(
            Entry(http, StaffPermissions.PatientsWrite, AccessAuditActions.Read, AccessAuditResources.Patient, patientId, "revisions"), cancellationToken);
        return TypedResults.Ok(rows.Select(r =>
        {
            using var snapshot = JsonDocument.Parse(r.Snapshot);
            return new RevisionDto(r.Version, r.Action, snapshot.RootElement.Clone(), r.Reason, r.ChangedByStaffId, r.ChangedAtUtc);
        }).ToList());
    }

    internal static async Task<IResult> MergePreviewAsync(
        MergePreviewRequest? request, HttpContext http, PatientsDbContext db, IBookingPolicyReader policy, IPatientAppointmentSummaryReader summaries,
        TimeProvider clock, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (request?.SourceId is not { } sourceId || request.TargetId is not { } targetId || sourceId == Guid.Empty || targetId == Guid.Empty)
        {
            return Invalid(("sourceId", "sourceId and targetId are required."));
        }

        if (sourceId == targetId)
        {
            return Failure(PatientCommandFailure.MergeNotAllowed);
        }

        var source = await LoadProfileAsync(db, sourceId, policy, clock, cancellationToken);
        var target = await LoadProfileAsync(db, targetId, policy, clock, cancellationToken);
        if (source is null || target is null)
        {
            return Failure(PatientCommandFailure.PatientNotFound);
        }

        foreach (var side in new[] { source, target })
        {
            if (side.RecordStatus == RecordStatuses.Merged)
            {
                return Merged(side.CanonicalPatientId);
            }
        }

        var warnings = new List<string>();
        foreach (var (name, side) in new[] { ("source", source), ("target", target) })
        {
            if (side.RecordStatus == RecordStatuses.Archived)
            {
                warnings.Add($"{name}_archived");
            }

            if (side.Patient.IdentityStatus != IdentityStatuses.Unverified)
            {
                warnings.Add($"{name}_{side.Patient.IdentityStatus}");
            }
        }

        var sourceSide = await SideAsync(source, summaries, clock, cancellationToken);
        var targetSide = await SideAsync(target, summaries, clock, cancellationToken);
        foreach (var id in new[] { sourceId, targetId })
        {
            await audit.RecordCommittedAsync(
                Entry(http, StaffPermissions.PatientsMerge, AccessAuditActions.Read, AccessAuditResources.Patient, id, "merge_preview"), cancellationToken);
        }

        return TypedResults.Ok(new MergePreviewDto(sourceSide, targetSide, warnings));
    }

    // ---------------- writes ----------------

    internal static async Task<IResult> RegisterAsync(
        RegistrationRequest? request, HttpContext http, PatientAdminCommands commands, IBookingPolicyReader policy, TimeProvider clock,
        IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (!IdempotencyKey().IsMatch(key))
        {
            errors.Add(("Idempotency-Key", "An Idempotency-Key header of 8-128 letters, digits, '-' or '_' is required."));
        }

        var name = request?.FullName?.Trim();
        if (name is null || name.Length < PatientIdentityRules.FullNameMinLength || name.Length > PatientIdentityRules.FullNameMaxLength || name.Any(char.IsControl))
        {
            errors.Add(("fullName", $"fullName is required: {PatientIdentityRules.FullNameMinLength}-{PatientIdentityRules.FullNameMaxLength} characters."));
        }

        string? phone = null;
        if (!string.IsNullOrWhiteSpace(request?.Phone))
        {
            phone = NormalizePhone(request.Phone);
            if (phone is null)
            {
                errors.Add(("phone", "phone must be in international E.164 format."));
            }
        }

        var email = Email(request?.Email, errors);
        if (string.IsNullOrWhiteSpace(request?.Phone) && email is null && !errors.Any(e => e.Item1 == "email"))
        {
            errors.Add(("phone", "Enter at least one contact: a phone or an email."));
        }

        var (today, zoneKnown) = await ClinicTodayAsync(policy, clock, cancellationToken);
        var (dob, precision) = DateOfBirth(request?.DateOfBirth, request?.DobPrecision, today, zoneKnown, errors);
        var address = Address(request?.Address, errors);
        var sex = OptionalSex(request?.Sex, errors);
        var acknowledged = request?.AcknowledgedCandidateIds ?? [];
        if (acknowledged.Count > PatientAdminCommands.MaxCandidates)
        {
            errors.Add(("acknowledgedCandidateIds", $"At most {PatientAdminCommands.MaxCandidates} candidate ids."));
        }

        if (errors.Count > 0)
        {
            return Invalid([.. errors]);
        }

        var access = Current(http);
        var (failure, outcome) = await commands.RegisterAsync(new StaffActor(access.StaffAccountId, access.SessionId, Route(http)),
            new RegistrationCommand(key, name!, phone, email, dob, precision, address, [.. acknowledged.Distinct()], sex), cancellationToken);
        if (failure == PatientCommandFailure.DuplicateCandidates)
        {
            // Candidates are disclosed: one committed read row per record, before the answer.
            await AuditDisclosedAsync(http, audit, outcome.Candidates.Select(c => c.Id), "duplicate_candidates", cancellationToken,
                StaffPermissions.PatientsWrite);
            return TypedResults.Problem(detail: "Possible existing records were found. Choose one, or acknowledge exactly these and create.",
                statusCode: StatusCodes.Status409Conflict, title: "Possible duplicate records.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["code"] = "patients.duplicate_candidates",
                    ["candidates"] = outcome.Candidates.Select(c => new DuplicateCandidateDto(c.Id, c.RecordNumber, c.FullName, c.RecordStatus, c.IdentityStatus,
                        c.DateOfBirth?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), c.Rules.Split(','))).ToList(),
                });
        }

        if (failure is not null)
        {
            return await FailedAsync(failure.Value, outcome, http, audit, StaffPermissions.PatientsWrite, cancellationToken);
        }

        return TypedResults.Json(new RegistrationResponse(outcome.PatientId!.Value, outcome.Replayed),
            statusCode: outcome.Replayed ? StatusCodes.Status200OK : StatusCodes.Status201Created);
    }

    internal static async Task<IResult> DemographicsAsync(
        Guid patientId, DemographicsRequest? request, HttpContext http, PatientAdminCommands commands, IBookingPolicyReader policy, TimeProvider clock,
        IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var (today, zoneKnown) = await ClinicTodayAsync(policy, clock, cancellationToken);
        var (dob, precision) = DateOfBirth(request?.DateOfBirth, request?.DobPrecision, today, zoneKnown, errors);
        var email = Email(request?.Email, errors);
        var address = Address(request?.Address, errors);
        var reason = OptionalReason(request?.Reason, errors);
        var version = Version(request?.ExpectedVersion, errors);
        var sex = OptionalSex(request?.Sex, errors);
        var clearSex = request?.ClearSex == true;
        if (clearSex && sex is not null)
        {
            errors.Add(("clearSex", "Send either sex or clearSex, not both."));
        }

        return await WriteAsync(errors, http, audit, StaffPermissions.PatientsWrite,
            actor => commands.UpdateDemographicsAsync(actor,
                new DemographicsCommand(patientId, version, dob, precision, email, address, reason, sex, clearSex), cancellationToken),
            cancellationToken);
    }

    internal static async Task<IResult> AddContactAsync(
        Guid patientId, ContactRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var phone = Phone(request?.Phone, errors);
        var reason = OptionalReason(request?.Reason, errors);
        var version = Version(request?.ExpectedVersion, errors);
        return await WriteAsync(errors, http, audit, StaffPermissions.PatientsWrite,
            actor => commands.AddContactAsync(actor, patientId, version, phone, request?.MakePrimary == true, reason, cancellationToken), cancellationToken);
    }

    internal static async Task<IResult> EndContactAsync(
        Guid patientId, Guid contactId, EndRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var reason = Reason(request?.Reason, "reason", errors);
        var version = Version(request?.ExpectedVersion, errors);
        return await WriteAsync(errors, http, audit, StaffPermissions.PatientsWrite,
            actor => commands.EndContactAsync(actor, patientId, contactId, version, reason, cancellationToken), cancellationToken);
    }

    internal static async Task<IResult> AddRelationshipAsync(
        Guid patientId, RelationshipRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var kind = request?.Kind;
        if (kind is null || !RelationshipKinds.All.Contains(kind))
        {
            errors.Add(("kind", $"kind must be one of {string.Join(", ", RelationshipKinds.All)}."));
        }

        string? relatedName = null;
        string? relatedPhone = null;
        if (request?.RelatedPatientId is { } related)
        {
            if (related == Guid.Empty || request.RelatedName is not null || request.RelatedPhone is not null)
            {
                errors.Add(("relatedPatientId", "Give either relatedPatientId, or relatedName with relatedPhone."));
            }
        }
        else
        {
            relatedName = request?.RelatedName?.Trim();
            if (relatedName is null || relatedName.Length < PatientIdentityRules.FullNameMinLength || relatedName.Length > PatientIdentityRules.FullNameMaxLength
                || relatedName.Any(char.IsControl))
            {
                errors.Add(("relatedName", $"relatedName is required without relatedPatientId: {PatientIdentityRules.FullNameMinLength}-{PatientIdentityRules.FullNameMaxLength} characters."));
            }

            relatedPhone = NormalizePhone(request?.RelatedPhone);
            if (relatedPhone is null)
            {
                errors.Add(("relatedPhone", "relatedPhone is required without relatedPatientId, in international E.164 format."));
            }
        }

        var reason = OptionalReason(request?.Reason, errors);
        var version = Version(request?.ExpectedVersion, errors);
        return await WriteAsync(errors, http, audit, StaffPermissions.PatientsWrite,
            actor => commands.AddRelationshipAsync(actor, new RelationshipCommand(patientId, version, kind!, request?.RelatedPatientId, relatedName, relatedPhone,
                request?.IsPrimary == true, request?.ReplacesRelationshipId, reason), cancellationToken),
            cancellationToken);
    }

    internal static async Task<IResult> EndRelationshipAsync(
        Guid patientId, Guid relationshipId, EndRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var reason = Reason(request?.Reason, "reason", errors);
        var version = Version(request?.ExpectedVersion, errors);
        return await WriteAsync(errors, http, audit, StaffPermissions.PatientsWrite,
            actor => commands.EndRelationshipAsync(actor, patientId, relationshipId, version, reason, cancellationToken), cancellationToken);
    }

    internal static Task<IResult> ArchiveAsync(
        Guid patientId, ArchiveRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit, CancellationToken cancellationToken) =>
        SetArchivedAsync(patientId, request, archive: true, http, commands, audit, cancellationToken);

    internal static Task<IResult> ReactivateAsync(
        Guid patientId, ArchiveRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit, CancellationToken cancellationToken) =>
        SetArchivedAsync(patientId, request, archive: false, http, commands, audit, cancellationToken);

    internal static async Task<IResult> MergeAsync(
        MergeRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        if (request?.SourceId is not { } source || request.TargetId is not { } target || source == Guid.Empty || target == Guid.Empty)
        {
            errors.Add(("sourceId", "sourceId and targetId are required."));
            source = target = Guid.Empty;
        }

        var sourceVersion = request?.ExpectedSourceVersion is >= 1 ? request.ExpectedSourceVersion.Value : 0;
        var targetVersion = request?.ExpectedTargetVersion is >= 1 ? request.ExpectedTargetVersion.Value : 0;
        if (sourceVersion == 0 || targetVersion == 0)
        {
            errors.Add(("expectedVersion", "expectedSourceVersion and expectedTargetVersion are required."));
        }

        var reason = Reason(request?.Reason, "reason", errors);
        if (request?.ComparisonConfirmed != true)
        {
            errors.Add(("comparisonConfirmed", "Compare both records side by side and confirm before merging."));
        }

        return await WriteAsync(errors, http, audit, StaffPermissions.PatientsMerge,
            actor => commands.MergeAsync(actor, new MergeCommand(source, target, sourceVersion, targetVersion, reason), cancellationToken),
            cancellationToken,
            outcome => TypedResults.Json(new MergeResponse(outcome.MergeId!.Value, outcome.PatientId!.Value), statusCode: StatusCodes.Status201Created));
    }

    internal static async Task<IResult> ReverseMergeAsync(
        Guid mergeId, MergeReversalRequest? request, HttpContext http, PatientAdminCommands commands, IPatientAppointmentSummaryReader summaries,
        PatientsDbContext db, TimeProvider clock, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var reason = Reason(request?.Reason, "reason", errors);
        var version = request?.ExpectedTargetVersion is >= 1 ? request.ExpectedTargetVersion.Value : 0;
        if (version == 0)
        {
            errors.Add(("expectedTargetVersion", "expectedTargetVersion is required."));
        }

        DirectoryOutcome? done = null;
        var result = await WriteAsync(errors, http, audit, StaffPermissions.PatientsMerge,
            actor => commands.ReverseMergeAsync(actor, mergeId, version, reason, cancellationToken), cancellationToken,
            outcome =>
            {
                done = outcome;
                return TypedResults.NoContent();
            });
        if (done is null)
        {
            return result;
        }

        // Appointments filed on the target cluster after the merge stay there; say whether any exist (Booking may be down).
        // The reversal is committed: a failure here reports "unavailable", never an error for a change that happened.
        IReadOnlyList<PatientAppointmentSummary>? rows;
        try
        {
            var cluster = await db.Patients.AsNoTracking().Where(p => p.CanonicalPatientId == done.PatientId).OrderBy(p => p.Id).Select(p => p.Id)
                .ToListAsync(cancellationToken);
            rows = await ClusterSummariesAsync(cluster, summaries, clock.GetUtcNow().UtcDateTime, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            rows = null;
        }

        var appointmentsAfter = rows?.Any(r => r.LatestCreatedAtUtc > done.MergedAtUtc);

        return TypedResults.Ok(new MergeReversalResponse(done.MergeId!.Value, done.PatientId!.Value, done.LaterTargetChanges, appointmentsAfter));
    }

    // ---------------- helpers ----------------

    private static async Task<IResult> SetArchivedAsync(
        Guid patientId, ArchiveRequest? request, bool archive, HttpContext http, PatientAdminCommands commands, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var reason = Reason(request?.Reason, "reason", errors);
        var version = Version(request?.ExpectedVersion, errors);
        return await WriteAsync(errors, http, audit, StaffPermissions.PatientsArchive,
            actor => commands.SetArchivedAsync(actor, patientId, version, archive, reason, cancellationToken), cancellationToken);
    }

    private static async Task<IResult> WriteAsync(
        List<(string Field, string Message)> errors, HttpContext http, IAccessAudit audit, string permission,
        Func<StaffActor, Task<(PatientCommandFailure? Failure, DirectoryOutcome Outcome)>> command, CancellationToken cancellationToken,
        Func<DirectoryOutcome, IResult>? success = null)
    {
        if (errors.Count > 0)
        {
            return Invalid([.. errors]);
        }

        var access = Current(http);
        var (failure, outcome) = await command(new StaffActor(access.StaffAccountId, access.SessionId, Route(http)));
        if (failure is null)
        {
            return success?.Invoke(outcome) ?? TypedResults.NoContent();
        }

        return await FailedAsync(failure.Value, outcome, http, audit, permission, cancellationToken);
    }

    private static async Task<IResult> FailedAsync(
        PatientCommandFailure failure, DirectoryOutcome outcome, HttpContext http, IAccessAudit audit, string permission, CancellationToken cancellationToken)
    {
        if (failure == PatientCommandFailure.Forbidden)
        {
            var access = Current(http);
            await audit.RecordCommittedAsync(
                new AccessAuditEntry(access.StaffAccountId, access.SessionId, permission, AccessAuditActions.Request, AccessAuditResources.Patient, null,
                    AccessAuditOutcomes.Denied, Route(http)), cancellationToken);
        }

        return failure == PatientCommandFailure.RecordMerged && outcome.CanonicalPatientId is { } canonical ? Merged(canonical) : Failure(failure);
    }

    private static IResult Merged(Guid canonicalPatientId) =>
        TypedResults.Problem(detail: "This record was merged into another record; nothing new is added to it.", statusCode: StatusCodes.Status409Conflict,
            title: "Record was merged.", extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = "patients.record_merged",
                ["canonicalPatientId"] = canonicalPatientId,
            });

    private static IResult InvalidSearch(params (string Field, string Message)[] errors) =>
        TypedResults.Problem(detail: "The search is too short or malformed.", statusCode: StatusCodes.Status400BadRequest, title: "Invalid search.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = "patients.invalid_search",
                ["errors"] = errors.GroupBy(e => e.Field).ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray()),
            });

    /// <summary>One committed row per disclosed record (or one row for an empty answer). Never the search term.</summary>
    private static async Task AuditDisclosedAsync(
        HttpContext http, IAccessAudit audit, IEnumerable<Guid> ids, string detail, CancellationToken cancellationToken, string permission = StaffPermissions.PatientsRead)
    {
        var disclosed = ids.Select(id => (Guid?)id).ToList();
        foreach (var id in disclosed.Count == 0 ? [null] : disclosed)
        {
            await audit.RecordCommittedAsync(Entry(http, permission, AccessAuditActions.List, AccessAuditResources.Patient, id, detail), cancellationToken);
        }
    }

    /// <summary>The kind of a directory query and its bound value, or null when it is too short or malformed.</summary>
    internal static string? ClassifyQuery(string query, out string value)
    {
        value = string.Empty;
        if (query.Length == 0 || query.Length > MaxQueryLength || query.Any(char.IsControl))
        {
            return null;
        }

        if (RecordNumberQuery().Match(query) is { Success: true } number)
        {
            value = "P-" + number.Groups[1].Value;
            return "record_number";
        }

        if (PhoneQuery().IsMatch(query))
        {
            var digits = new string([.. query.Where(char.IsAsciiDigit)]);
            if (digits.Length < MinPhoneSearchDigits)
            {
                return null;
            }

            // A full number matches exactly; a partial one as a contiguous run of digits.
            value = NormalizePhone(query) is { } full ? full : "%" + digits + "%";
            return "phone";
        }

        if (PatientNameNormalizer.Normalize(query).Length < MinNameSearchLength)
        {
            return null;
        }

        value = query;
        return "name";
    }

    private sealed record DirectoryRow(
        Guid Id, string RecordNumber, string FullName, string RecordStatus, string IdentityStatus, DateOnly? DateOfBirth, string? DobPrecision,
        string? PrimaryPhone, Guid CanonicalPatientId, int Version, string SearchKey)
    {
        public DirectoryItemDto ToDto(DateOnly? today) => new(Id, RecordNumber, FullName, RecordStatus, IdentityStatus,
            DateOfBirth is { } dob && today is { } t ? PatientAge.Known(dob, t) : null, DobPrecision, PrimaryPhone, CanonicalPatientId, Version);
    }

    private static async Task<List<DirectoryRow>> DirectoryRowsAsync(
        PatientsDbContext db, string tail, List<NpgsqlParameter> parameters, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand(
                "SELECT p.id, p.record_number, p.full_name, p.record_status, p.identity_status, p.date_of_birth, p.dob_precision, " +
                "(SELECT c.value FROM patients.contact_points c WHERE c.patient_id = p.id AND c.ended_at_utc IS NULL AND c.is_primary LIMIT 1), " +
                "p.canonical_patient_id, p.version, p.search_name FROM patients.patients p " + tail,
                (NpgsqlConnection)db.Database.GetDbConnection());
            command.Parameters.AddRange(parameters.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var rows = new List<DirectoryRow>();
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new DirectoryRow(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateOnly>(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetGuid(8), reader.GetInt32(9), reader.GetString(10)));
            }

            return rows;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<PatientProfileDto?> LoadProfileAsync(
        PatientsDbContext db, Guid patientId, IBookingPolicyReader policy, TimeProvider clock, CancellationToken cancellationToken)
    {
        var patient = await db.Patients.AsNoTracking().SingleOrDefaultAsync(p => p.Id == patientId, cancellationToken);
        if (patient is null)
        {
            return null;
        }

        var contacts = await db.ContactPoints.AsNoTracking().Where(c => c.PatientId == patientId)
            .OrderByDescending(c => c.EndedAtUtc == null).ThenBy(c => c.CreatedAtUtc).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var grants = await db.ChannelGrants.AsNoTracking().Where(g => g.PatientId == patientId && g.RevokedAtUtc == null)
            .Select(g => g.PhoneE164).ToListAsync(cancellationToken);
        var relationships = await RelationshipsAsync(db, db.PatientRelationships.Where(r => r.PatientId == patientId), cancellationToken);
        var inverse = await RelationshipsAsync(db, db.PatientRelationships.Where(r => r.RelatedPatientId == patientId && r.EndedAtUtc == null), cancellationToken);
        var cluster = await db.Patients.AsNoTracking().Where(p => p.CanonicalPatientId == patientId && p.Id != patientId)
            .OrderBy(p => p.Id).Select(p => new ClusterMemberDto(p.Id, p.RecordNumber, p.FullName)).ToListAsync(cancellationToken);
        var merges = await (
                from m in db.PatientMerges.AsNoTracking()
                where m.SourcePatientId == patientId || m.TargetPatientId == patientId
                join s in db.Patients on m.SourcePatientId equals s.Id
                join t in db.Patients on m.TargetPatientId equals t.Id
                orderby m.MergedAtUtc, m.Id
                select new { m.Id, m.SourcePatientId, Source = s.RecordNumber, m.TargetPatientId, Target = t.RecordNumber, m.MergedAtUtc, m.ReversedAtUtc })
            .ToListAsync(cancellationToken);
        var latest = merges.Where(m => m.TargetPatientId == patientId && m.ReversedAtUtc == null).OrderBy(m => m.MergedAtUtc).ThenBy(m => m.Id).LastOrDefault();
        var canonical = patient.IsMerged
            ? await db.Patients.AsNoTracking().Where(p => p.Id == patient.CanonicalPatientId).Select(p => p.RecordNumber).SingleOrDefaultAsync(cancellationToken)
            : null;
        var activated = await db.IdentityMarkers.AnyAsync(m => m.Marker == IdentityMarkerNames.PhoneSharingActivation, cancellationToken);
        var (today, zoneKnown) = await ClinicTodayAsync(policy, clock, cancellationToken);
        int? age = patient.DateOfBirth is { } dob && zoneKnown ? PatientAge.Known(dob, today) : null;
        var ageStatus = patient.DateOfBirth is null ? "unknown" : age is null ? "unavailable" : "known";

        return new PatientProfileDto(
            ToDto(patient, age),
            patient.RecordStatus,
            patient.CanonicalPatientId,
            canonical,
            patient.DateOfBirth?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            patient.DobPrecision,
            ageStatus,
            patient.Email,
            patient.Address,
            patient.CreatedAtUtc,
            [.. contacts.Select(c => new ProfileContactDto(c.Id, c.Value, c.IsPrimary, c.EndedAtUtc is null && grants.Contains(c.Value), c.CreatedAtUtc, c.EndedAtUtc))],
            [.. grants.Order(StringComparer.Ordinal)],
            relationships,
            inverse,
            cluster,
            [.. merges.Select(m => new MergeHistoryDto(m.Id, m.SourcePatientId, m.Source, m.TargetPatientId, m.Target, m.MergedAtUtc, m.ReversedAtUtc,
                !patient.IsMerged && latest is not null && m.Id == latest.Id))],
            activated,
            patient.Sex,
            await db.IdentityMarkers.AnyAsync(m => m.Marker == IdentityMarkerNames.PatientConfirmationEnabled, cancellationToken));
    }

    private static async Task<List<ProfileRelationshipDto>> RelationshipsAsync(
        PatientsDbContext db, IQueryable<PatientRelationship> query, CancellationToken cancellationToken) =>
        await (
                from r in query.AsNoTracking()
                join p in db.Patients on r.RelatedPatientId equals (Guid?)p.Id into related
                from p in related.DefaultIfEmpty()
                orderby r.EndedAtUtc == null descending, r.Kind, r.CreatedAtUtc, r.Id
                select new ProfileRelationshipDto(r.Id, r.PatientId, r.Kind, r.RelatedPatientId, p == null ? null : p.RecordNumber, p == null ? null : p.FullName,
                    r.RelatedName, r.RelatedPhoneE164, r.IsPrimary, r.CreatedAtUtc, r.EndedAtUtc))
            .ToListAsync(cancellationToken);

    private static async Task<MergeSideDto> SideAsync(
        PatientProfileDto profile, IPatientAppointmentSummaryReader summaries, TimeProvider clock, CancellationToken cancellationToken)
    {
        List<Guid> cluster = [profile.Patient.Id, .. profile.ClusterMembers.Select(m => m.Id)];
        var rows = await ClusterSummariesAsync(cluster, summaries, clock.GetUtcNow().UtcDateTime, cancellationToken);
        return new MergeSideDto(profile, cluster, rows is null ? null : TotalOf(profile.Patient.Id, rows)); // null: "unavailable", never "none"
    }

    /// <summary>
    /// Booking facts of EVERY record of a cluster, in batches of Booking's per-call limit, all at one "now". Null when any
    /// batch fails: a partial answer is never presented as the whole cluster's.
    /// </summary>
    internal static async Task<IReadOnlyList<PatientAppointmentSummary>?> ClusterSummariesAsync(
        IReadOnlyList<Guid> cluster, IPatientAppointmentSummaryReader summaries, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var rows = new List<PatientAppointmentSummary>(cluster.Count);
        try
        {
            foreach (var batch in cluster.Distinct().Chunk(IPatientAppointmentSummaryReader.MaxPatientsPerCall))
            {
                rows.AddRange(await summaries.GetAsync(batch, nowUtc, cancellationToken));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        return rows;
    }

    /// <summary>One summary for a whole cluster: counts add up, the last visit is the latest, the next one the earliest.</summary>
    internal static PatientAppointmentSummary TotalOf(Guid patientId, IReadOnlyList<PatientAppointmentSummary> rows) =>
        new(patientId, rows.Sum(r => r.Appointments), rows.Sum(r => r.Upcoming), rows.Max(r => r.LastVisitStartUtc),
            rows.Min(r => r.NextAppointmentStartUtc), rows.Max(r => r.LatestCreatedAtUtc));

    /// <summary>The clinic-local date (booking policy zone), or the UTC date with <c>false</c> when the zone is unavailable.</summary>
    private static async Task<(DateOnly Today, bool ZoneKnown)> ClinicTodayAsync(IBookingPolicyReader policy, TimeProvider clock, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        try
        {
            if (await policy.GetAsync(cancellationToken) is { } view)
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(view.TimeZoneId);
                return (DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime), true);
            }
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // fall through: unavailable
        }

        return (DateOnly.FromDateTime(now.UtcDateTime), false);
    }

    /// <summary>
    /// Validates an optional date of birth against the clinic-local date. Without the clinic zone, <paramref name="today"/>
    /// is the UTC date and only dates up to the day before it are accepted (every zone's local date is at least the UTC date
    /// minus one),
    /// so no future date is ever stored and nothing is guessed.
    /// </summary>
    internal static (DateOnly? Date, string? Precision) DateOfBirth(
        string? value, string? precision, DateOnly today, bool zoneKnown, List<(string, string)> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (precision is not null)
            {
                errors.Add(("dobPrecision", "dobPrecision is accepted only with dateOfBirth."));
            }

            return (null, null); // unknown stays unknown: nothing is guessed
        }

        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date < new DateOnly(1900, 1, 1) || date > today)
        {
            errors.Add(("dateOfBirth", "dateOfBirth must be a real date (yyyy-MM-dd) from 1900-01-01, not in the future."));
            return (null, null);
        }

        if (!zoneKnown && date > today.AddDays(-1))
        {
            errors.Add(("dateOfBirth", "The clinic time zone is unavailable, so a date of birth this recent cannot be checked now. Try again later or leave it empty."));
            return (null, null);
        }

        if (precision is not (DobPrecisions.Exact or DobPrecisions.Estimated))
        {
            errors.Add(("dobPrecision", "dobPrecision must be exact or estimated."));
        }

        return (date, precision);
    }

    private static string? Email(string? value, List<(string, string)> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var email = value.Trim();
        if (email.Length > PatientsDbContext.MaxEmailLength || !EmailSyntax().IsMatch(email))
        {
            errors.Add(("email", "email must look like name@example.org (syntax only; nothing is sent)."));
            return null;
        }

        return email;
    }

    private static string? Address(string? value, List<(string, string)> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var address = value.Trim();
        if (address.Length > PatientsDbContext.MaxAddressLength || address.Any(c => char.IsControl(c) && c is not '\n' and not '\r'))
        {
            errors.Add(("address", $"address must be at most {PatientsDbContext.MaxAddressLength} characters."));
            return null;
        }

        return address;
    }

    /// <summary>Optional recorded sex (OD-PAT-02a): exactly <c>male</c> or <c>female</c>; nothing else, never inferred.</summary>
    private static string? OptionalSex(string? value, List<(string, string)> errors)
    {
        if (value is null)
        {
            return null;
        }

        if (!Sexes.All.Contains(value, StringComparer.Ordinal))
        {
            errors.Add(("sex", "sex must be male or female, or omitted when not recorded."));
            return null;
        }

        return value;
    }

    private static string? OptionalReason(string? value, List<(string, string)> errors) =>
        string.IsNullOrWhiteSpace(value) ? null : Reason(value, "reason", errors);

    private static string EncodeDirectoryCursor(string key, Guid id) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{key}\u001f{id:N}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (string Key, Guid Id)? DecodeDirectoryCursor(string cursor)
    {
        if (cursor.Length > 1024)
        {
            return null;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - (padded.Length % 4)) % 4);
            var parts = Encoding.UTF8.GetString(Convert.FromBase64String(padded)).Split('\u001f');
            return parts.Length == 2 && Guid.TryParseExact(parts[1], "N", out var id) ? (parts[0], id) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^[Pp]-?([0-9]{7,})$")]
    private static partial Regex RecordNumberQuery();

    [GeneratedRegex(@"^[+0-9\s\-().]+$")]
    private static partial Regex PhoneQuery();

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailSyntax();

    [GeneratedRegex("^[A-Za-z0-9_-]{8,128}$")]
    private static partial Regex IdempotencyKey();
}
