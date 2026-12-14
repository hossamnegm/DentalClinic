using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Patients.Admin;

/// <summary>
/// The minimum nonclinical record fields. <see cref="AgeYears"/> is always null in EDHR-002B: no date of birth is
/// recorded before EDHR-002C, and an unknown age is shown as unknown (never guessed or defaulted).
/// </summary>
public sealed record PatientRecordDto(Guid Id, string RecordNumber, string FullName, string IdentityStatus, int? AgeYears, int Version);

/// <param name="OnlineSelfService">The looked-up phone currently manages this record's bookings online.</param>
public sealed record PatientLookupItemDto(PatientRecordDto Patient, bool OnlineSelfService);

public sealed record PatientLookupResponse(IReadOnlyList<PatientLookupItemDto> Items, bool Truncated, bool PhoneSharingEnabled);

public sealed record PatientPhoneDto(string Phone, bool IsContact, bool IsPrimaryContact, bool OnlineSelfService);

public sealed record PatientDetailDto(PatientRecordDto Patient, IReadOnlyList<PatientPhoneDto> Phones);

public sealed record NameRevisionDto(int Version, string OldName, string NewName, string Reason, Guid CorrectedByStaffId, DateTime CorrectedAtUtc);

public sealed record ReviewCaseDto(
    Guid Id,
    string Kind,
    string Signal,
    string Status,
    PatientRecordDto Patient,
    string? Phone,
    string? DeclaredName,
    string? Note,
    int Occurrences,
    DateTime OpenedAtUtc,
    DateTime LastSeenAtUtc,
    int Version);

public sealed record ReviewCasePage(IReadOnlyList<ReviewCaseDto> Items, string? NextCursor);

public sealed record PatientLookupRequest(string? Phone);

public sealed record NameCorrectionRequest(string? NewName, string? Reason, int? ExpectedVersion, bool? ConfirmedInPerson);

public sealed record QuarantineRequest(string? Reason, int? ExpectedVersion);

public sealed record PhoneChangeRequest(
    string? OldPhone, string? NewPhone, bool? KeepOldGrant, string? KeepOldGrantReason, string? Reason, int? ExpectedVersion, bool? ConfirmedInPerson);

public sealed record PhoneRevocationRequest(string? Phone, string? Reason, int? ExpectedVersion, bool? ConfirmedInPerson);

public sealed record PhoneReassignmentRequest(string? Phone, string? Reason, bool? ConfirmedInPerson);

public sealed record ReviewResolutionRequest(string? Resolution, string? Reason, int? ExpectedVersion);

/// <summary>
/// EDHR-002B staff patient endpoints on the host's protected <c>/api/admin</c> group (default-deny, same-origin +
/// antiforgery for POST, <c>no-store</c>). Deliberately no patient directory, search by name, profile editing, merge or
/// verification. Phones, names and reasons travel in request bodies only (never URLs). Protected reads are audited
/// before data leaves; writes are audited in their transaction.
/// </summary>
internal static partial class PatientAdminEndpoints
{
    public const int MaxLookupResults = 20;
    public const int PageSize = 50;
    private const long MaxBodyBytes = 4 * 1024;

    public static void Map(IEndpointRouteBuilder admin)
    {
        var patients = admin.MapGroup("/patients").WithTags("Admin patients").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        patients.MapPost("/lookup", LookupAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsRead));
        patients.MapGet("/{patientId:guid}", GetAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsRead));
        patients.MapGet("/{patientId:guid}/name-revisions", RevisionsAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsIdentityVerify));
        patients.MapPost("/{patientId:guid}/name-correction", CorrectNameAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsIdentityVerify));
        patients.MapPost("/{patientId:guid}/quarantine", QuarantineAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsIdentityVerify));
        patients.MapPost("/{patientId:guid}/phone-change", ChangePhoneAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsChannelManage));
        patients.MapPost("/{patientId:guid}/phone-revocation", RevokePhoneAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsChannelManage));
        patients.MapPost("/phone-reassignment", ReassignPhoneAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsChannelManage));
        patients.MapGet("/review-cases", ListCasesAsync).WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsIdentityVerify));
        patients.MapPost("/review-cases/{caseId:guid}/resolution", ResolveCaseAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsIdentityVerify));
        MapDirectory(patients); // EDHR-002C
        MapConfirmation(patients); // EDHR-002C-V
    }

    // ---- reads ----

    internal static async Task<IResult> LookupAsync(
        PatientLookupRequest? request, HttpContext http, PatientsDbContext db, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (NormalizePhone(request?.Phone) is not { } phone)
        {
            return Invalid(("phone", "phone is required in international E.164 format."));
        }

        var ids = db.ChannelGrants.Where(g => g.PhoneE164 == phone && g.RevokedAtUtc == null).Select(g => g.PatientId)
            .Union(db.ContactPoints.Where(c => c.Value == phone && c.EndedAtUtc == null).Select(c => c.PatientId));
        var rows = await db.Patients.AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id)
            .Take(MaxLookupResults + 1)
            .Select(p => new
            {
                Patient = p,
                SelfService = db.ChannelGrants.Any(g => g.PatientId == p.Id && g.PhoneE164 == phone && g.RevokedAtUtc == null),
            })
            .ToListAsync(cancellationToken);
        var activated = await db.IdentityMarkers.AnyAsync(m => m.Marker == IdentityMarkerNames.PhoneSharingActivation, cancellationToken);
        var page = rows.Take(MaxLookupResults).ToList();

        // One row per record disclosed (or one for an empty answer), committed BEFORE any data leaves. Never the phone.
        var disclosed = page.Count == 0 ? new Guid?[] { null } : [.. page.Select(r => (Guid?)r.Patient.Id)];
        foreach (var id in disclosed)
        {
            await audit.RecordCommittedAsync(
                Entry(http, StaffPermissions.PatientsRead, AccessAuditActions.List, AccessAuditResources.Patient, id, "phone_lookup"), cancellationToken);
        }

        return TypedResults.Ok(new PatientLookupResponse(
            [.. page.Select(r => new PatientLookupItemDto(ToDto(r.Patient), r.SelfService))], rows.Count > MaxLookupResults, activated));
    }

    internal static async Task<IResult> GetAsync(
        Guid patientId, HttpContext http, PatientsDbContext db, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var patient = await db.Patients.AsNoTracking().SingleOrDefaultAsync(p => p.Id == patientId, cancellationToken);
        if (patient is null)
        {
            return Failure(PatientCommandFailure.PatientNotFound);
        }

        var contacts = await db.ContactPoints.AsNoTracking().Where(c => c.PatientId == patientId && c.EndedAtUtc == null).ToListAsync(cancellationToken);
        var grants = await db.ChannelGrants.AsNoTracking().Where(g => g.PatientId == patientId && g.RevokedAtUtc == null)
            .Select(g => g.PhoneE164).ToListAsync(cancellationToken);
        var phones = contacts.Select(c => c.Value).Union(grants).Order(StringComparer.Ordinal)
            .Select(phone => new PatientPhoneDto(
                phone, contacts.Any(c => c.Value == phone), contacts.Any(c => c.Value == phone && c.IsPrimary), grants.Contains(phone)))
            .ToList();
        await audit.RecordCommittedAsync(
            Entry(http, StaffPermissions.PatientsRead, AccessAuditActions.Read, AccessAuditResources.Patient, patientId), cancellationToken);
        return TypedResults.Ok(new PatientDetailDto(ToDto(patient), phones));
    }

    internal static async Task<IResult> RevisionsAsync(
        Guid patientId, HttpContext http, PatientsDbContext db, IAccessAudit audit, CancellationToken cancellationToken)
    {
        if (!await db.Patients.AnyAsync(p => p.Id == patientId, cancellationToken))
        {
            return Failure(PatientCommandFailure.PatientNotFound);
        }

        var revisions = await db.NameRevisions.AsNoTracking().Where(r => r.PatientId == patientId).OrderBy(r => r.Version)
            .Select(r => new NameRevisionDto(r.Version, r.OldName, r.NewName, r.Reason, r.CorrectedByStaffId, r.CorrectedAtUtc))
            .ToListAsync(cancellationToken);
        await audit.RecordCommittedAsync(
            Entry(http, StaffPermissions.PatientsIdentityVerify, AccessAuditActions.Read, AccessAuditResources.Patient, patientId, "name_revisions"),
            cancellationToken);
        return TypedResults.Ok(revisions);
    }

    internal static async Task<IResult> ListCasesAsync(
        string? status, string? cursor, HttpContext http, PatientsDbContext db, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var wanted = status ?? ReviewStatuses.Open;
        if (wanted is not (ReviewStatuses.Open or ReviewStatuses.Resolved))
        {
            return Invalid(("status", "status must be open or resolved."));
        }

        var query = db.ReviewCases.AsNoTracking().Where(c => c.Status == wanted);
        if (cursor is not null)
        {
            if (DecodeCursor(cursor) is not var (at, id))
            {
                return Invalid(("cursor", "cursor is invalid."));
            }

            query = query.Where(c => c.OpenedAtUtc > at || (c.OpenedAtUtc == at && c.Id.CompareTo(id) > 0));
        }

        var rows = await query.OrderBy(c => c.OpenedAtUtc).ThenBy(c => c.Id).Take(PageSize + 1).ToListAsync(cancellationToken);
        var page = rows.Take(PageSize).ToList();
        var ids = page.Select(c => c.PatientId).Distinct().ToList();
        var records = await db.Patients.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, cancellationToken);
        await audit.RecordCommittedAsync(
            Entry(http, StaffPermissions.PatientsIdentityVerify, AccessAuditActions.List, AccessAuditResources.PatientReview, null), cancellationToken);
        return TypedResults.Ok(new ReviewCasePage(
            [.. page.Select(c => new ReviewCaseDto(c.Id, c.Kind, c.Signal, c.Status, ToDto(records[c.PatientId]), c.PhoneE164, c.DeclaredName,
                c.Note, c.Occurrences, c.OpenedAtUtc, c.LastSeenAtUtc, c.Version))],
            rows.Count > PageSize ? EncodeCursor(page[^1].OpenedAtUtc, page[^1].Id) : null));
    }

    // ---- writes ----

    internal static Task<IResult> CorrectNameAsync(
        Guid patientId, NameCorrectionRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var name = request?.NewName?.Trim();
        if (name is null || name.Length < PatientIdentityRules.FullNameMinLength || name.Length > PatientIdentityRules.FullNameMaxLength || name.Any(char.IsControl))
        {
            errors.Add(("newName", $"newName is required: {PatientIdentityRules.FullNameMinLength}-{PatientIdentityRules.FullNameMaxLength} characters."));
        }

        var reason = Reason(request?.Reason, "reason", errors);
        var version = Version(request?.ExpectedVersion, errors);
        Confirmed(request?.ConfirmedInPerson, errors);
        return ExecuteAsync(errors, http, audit, StaffPermissions.PatientsIdentityVerify, AccessAuditResources.Patient,
            actor => commands.CorrectNameAsync(actor, patientId, version, name!, reason, cancellationToken), cancellationToken);
    }

    internal static Task<IResult> QuarantineAsync(
        Guid patientId, QuarantineRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var reason = Reason(request?.Reason, "reason", errors);
        var version = Version(request?.ExpectedVersion, errors);
        return ExecuteAsync(errors, http, audit, StaffPermissions.PatientsIdentityVerify, AccessAuditResources.Patient,
            actor => commands.QuarantineAsync(actor, patientId, version, reason, cancellationToken), cancellationToken);
    }

    internal static Task<IResult> ChangePhoneAsync(
        Guid patientId, PhoneChangeRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var newPhone = NormalizePhone(request?.NewPhone);
        if (newPhone is null)
        {
            errors.Add(("newPhone", "newPhone is required in international E.164 format."));
        }

        var oldPhone = request?.OldPhone is null ? null : NormalizePhone(request.OldPhone);
        if (request?.OldPhone is not null && (oldPhone is null || oldPhone == newPhone))
        {
            errors.Add(("oldPhone", "oldPhone must be a different number in international E.164 format."));
        }

        // Without oldPhone, keepOldGrant keeps the record's existing numbers (the decision a pure addition needs).
        var keep = request?.KeepOldGrant == true;
        string? keepReason = null;
        if (keep)
        {
            keepReason = Reason(request?.KeepOldGrantReason, "keepOldGrantReason", errors);
        }
        else if (request?.KeepOldGrantReason is not null)
        {
            errors.Add(("keepOldGrantReason", "keepOldGrantReason is accepted only together with keepOldGrant: true."));
        }

        var reason = Reason(request?.Reason, "reason", errors);
        var version = Version(request?.ExpectedVersion, errors);
        Confirmed(request?.ConfirmedInPerson, errors);
        return ExecuteAsync(errors, http, audit, StaffPermissions.PatientsChannelManage, AccessAuditResources.PatientChannel,
            actor => commands.ChangePhoneAsync(actor, new PhoneChangeCommand(patientId, version, oldPhone, newPhone!, reason, keepReason), cancellationToken),
            cancellationToken);
    }

    internal static Task<IResult> RevokePhoneAsync(
        Guid patientId, PhoneRevocationRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var phone = Phone(request?.Phone, errors);
        var reason = Reason(request?.Reason, "reason", errors);
        var version = Version(request?.ExpectedVersion, errors);
        Confirmed(request?.ConfirmedInPerson, errors);
        return ExecuteAsync(errors, http, audit, StaffPermissions.PatientsChannelManage, AccessAuditResources.PatientChannel,
            actor => commands.RevokePhoneAsync(actor, patientId, version, phone, reason, cancellationToken), cancellationToken);
    }

    internal static Task<IResult> ReassignPhoneAsync(
        PhoneReassignmentRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var phone = Phone(request?.Phone, errors);
        var reason = Reason(request?.Reason, "reason", errors);
        Confirmed(request?.ConfirmedInPerson, errors);
        return ExecuteAsync(errors, http, audit, StaffPermissions.PatientsChannelManage, AccessAuditResources.PatientChannel,
            actor => commands.ReassignPhoneAsync(actor, phone, reason, cancellationToken), cancellationToken);
    }

    internal static Task<IResult> ResolveCaseAsync(
        Guid caseId, ReviewResolutionRequest? request, HttpContext http, PatientAdminCommands commands, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var resolution = request?.Resolution;
        if (resolution is null || !ReviewResolutions.All.Contains(resolution))
        {
            errors.Add(("resolution", $"resolution must be one of {string.Join(", ", ReviewResolutions.All)}."));
        }

        var reason = Reason(request?.Reason, "reason", errors);
        var version = Version(request?.ExpectedVersion, errors);
        return ExecuteAsync(errors, http, audit, StaffPermissions.PatientsIdentityVerify, AccessAuditResources.PatientReview,
            actor => commands.ResolveCaseAsync(actor, caseId, version, resolution!, reason, cancellationToken), cancellationToken);
    }

    // ---- helpers ----

    private static async Task<IResult> ExecuteAsync(
        List<(string Field, string Message)> errors, HttpContext http, IAccessAudit audit, string permission, string resourceType,
        Func<StaffActor, Task<PatientCommandFailure?>> command, CancellationToken cancellationToken)
    {
        if (errors.Count > 0)
        {
            return Invalid([.. errors]);
        }

        var access = Current(http);
        var failure = await command(new StaffActor(access.StaffAccountId, access.SessionId, Route(http)));
        if (failure is null)
        {
            return TypedResults.NoContent();
        }

        if (failure is PatientCommandFailure.Forbidden or PatientCommandFailure.IdentityAttestRequired)
        {
            // Access was removed while the request was in flight, or the record is confirmed (patients.identity.attest).
            await audit.RecordCommittedAsync(
                new AccessAuditEntry(access.StaffAccountId, access.SessionId, permission, AccessAuditActions.Request, resourceType, null,
                    AccessAuditOutcomes.Denied, Route(http)), cancellationToken);
        }

        return Failure(failure.Value);
    }

    private static IResult Failure(PatientCommandFailure failure) => failure switch
    {
        PatientCommandFailure.Forbidden => Problem(403, "auth.forbidden", "Access denied.", "Your account does not have access to this resource."),
        PatientCommandFailure.PatientNotFound => Problem(404, "patients.not_found", "Patient record not found.", "No patient record has this id."),
        PatientCommandFailure.VersionMismatch => Problem(409, "patients.version_mismatch", "The record changed.", "Reload and try again."),
        PatientCommandFailure.NameUnchanged => Problem(409, "patients.name_unchanged", "Name unchanged.", "The record already has this name."),
        PatientCommandFailure.AlreadyQuarantined => Problem(409, "patients.already_quarantined", "Already quarantined.", "The record is already quarantined."),
        PatientCommandFailure.RecordQuarantined => Problem(409, "patients.record_quarantined", "Record is quarantined.", "No new phone access can be granted to a quarantined record."),
        PatientCommandFailure.PhoneSharingNotEnabled => Problem(409, "patients.phone_sharing_not_enabled", "Phone sharing is not enabled.", "This phone number already belongs to another record, and sharing a phone between records is not enabled."),
        PatientCommandFailure.GrantDecisionRequired => Problem(409, "patients.grant_decision_required", "Say what happens to the current numbers.", "Another number of this record manages its bookings. Name it as the old number to revoke it, or keep it explicitly with a reason."),
        PatientCommandFailure.ChannelNotFound => Problem(404, "patients.channel_not_found", "Phone not found.", "The record has no such phone."),
        PatientCommandFailure.CaseNotFound => Problem(404, "patients.review_case_not_found", "Review case not found.", "No review case has this id."),
        PatientCommandFailure.CaseAlreadyResolved => Problem(409, "patients.review_case_resolved", "Already resolved.", "The review case is already resolved."),
        PatientCommandFailure.RecordMerged => Problem(409, "patients.record_merged", "Record was merged.", "This record was merged into another record; nothing new is added to it."),
        PatientCommandFailure.IdempotencyKeyReused => Problem(409, "patients.idempotency_key_reused", "Key already used.", "This Idempotency-Key was used for a different registration."),
        PatientCommandFailure.Unchanged => Problem(409, "patients.unchanged", "Nothing changed.", "The record already has these values."),
        PatientCommandFailure.ContactExists => Problem(409, "patients.contact_exists", "Contact exists.", "The record already has this phone as an active contact."),
        PatientCommandFailure.ContactNotFound => Problem(404, "patients.contact_not_found", "Contact not found.", "The record has no such active contact."),
        PatientCommandFailure.LastContact => Problem(409, "patients.last_contact", "Last contact.", "A record keeps at least one phone or an email."),
        PatientCommandFailure.RelatedPatientNotFound => Problem(404, "patients.related_not_found", "Related record not found.", "No patient record has this id."),
        PatientCommandFailure.RelationshipConflict => Problem(409, "patients.relationship_conflict", "Relationship conflict.", "A record cannot relate to itself, and the same active relationship cannot be added twice."),
        PatientCommandFailure.RelationshipNotFound => Problem(404, "patients.relationship_not_found", "Relationship not found.", "The record has no such active relationship."),
        PatientCommandFailure.AlreadyArchived => Problem(409, "patients.already_archived", "Already archived.", "The record is already archived."),
        PatientCommandFailure.NotArchived => Problem(409, "patients.not_archived", "Not archived.", "The record is not archived."),
        PatientCommandFailure.MergeNotAllowed => Problem(409, "patients.merge_not_allowed", "Merge not allowed.", "A record cannot be merged into itself."),
        PatientCommandFailure.MergeNotFound => Problem(404, "patients.merge_not_found", "Merge not found.", "No merge has this id."),
        PatientCommandFailure.MergeNotReversible => Problem(409, "patients.merge_not_reversible", "Merge cannot be reversed.", "Only the latest merge into a record that is still current can be reversed, once."),
        PatientCommandFailure.VerificationDisabled => Problem(409, "patients.verification_disabled", "Patient confirmation is not enabled.", "In-person patient confirmation is not enabled on this system."),
        PatientCommandFailure.IdentityValuesChanged => Problem(409, "patients.identity_values_changed", "Details differ from the record.", "The confirmed details differ from the stored record. Correct the record first, then confirm."),
        PatientCommandFailure.IdentityFieldsIncomplete => Problem(422, "patients.identity_fields_incomplete", "Patient details incomplete.", "An exact date of birth and the sex must be recorded before confirmation."),
        PatientCommandFailure.IdentityAlreadyVerified => Problem(409, "patients.identity_already_verified", "Already confirmed.", "The patient's details are already confirmed. Use a confirmed correction or revocation."),
        PatientCommandFailure.IdentityNotVerified => Problem(409, "patients.identity_not_verified", "Not confirmed.", "The patient's details are not confirmed."),
        PatientCommandFailure.IdentityFieldLocked => Problem(409, "patients.identity_field_locked", "Confirmed details are locked.", "Name, date of birth and sex of a confirmed record change only through a confirmed correction."),
        PatientCommandFailure.IdentityAttestRequired => Problem(403, "patients.identity_attest_required", "Access denied.", "This record is confirmed; only a doctor or clinic administrator may change its confirmed details or quarantine it."),
        PatientCommandFailure.IdentityMismatchOpen => Problem(409, "patients.identity_mismatch_open", "Identity mismatch under review.", "Resolve the open identity-mismatch review case before confirming this record."),
        PatientCommandFailure.IdempotencyConflict => Problem(409, "patients.idempotency_conflict", "Key already used.", "This Idempotency-Key was used for a different request."),
        PatientCommandFailure.RecordArchived => Problem(409, "patients.record_archived", "Record is archived.", "Reactivate the record first."),
        PatientCommandFailure.MergeIdentityConflict => Problem(409, "patients.merge_identity_conflict", "Confirmed details conflict.", "Both records are confirmed with different details. Revoke one confirmation first, with a reason."),
        _ => Problem(503, "patients.temporarily_unavailable", "Temporarily unavailable.", "Please try again."),
    };

    private static IResult Problem(int status, string code, string title, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });

    private static IResult Invalid(params (string Field, string Message)[] errors) =>
        TypedResults.Problem(detail: "One or more fields are missing or malformed.", statusCode: StatusCodes.Status400BadRequest,
            title: "Invalid patient request.",
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["code"] = "patients.invalid_request",
                ["errors"] = errors.GroupBy(e => e.Field).ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray()),
            });

    private static string Reason(string? value, string field, List<(string, string)> errors)
    {
        var reason = value?.Trim();
        if (!PatientIdentityRules.IsValidReason(reason))
        {
            errors.Add((field, $"{field} is required: 1-{PatientIdentityRules.ReasonMaxLength} characters, administrative only (no medical details)."));
        }

        return reason ?? string.Empty;
    }

    private static string Phone(string? value, List<(string, string)> errors)
    {
        var phone = NormalizePhone(value);
        if (phone is null)
        {
            errors.Add(("phone", "phone is required in international E.164 format."));
        }

        return phone ?? string.Empty;
    }

    private static int Version(int? value, List<(string, string)> errors)
    {
        if (value is not >= 1)
        {
            errors.Add(("expectedVersion", "expectedVersion is required."));
        }

        return value ?? 0;
    }

    private static void Confirmed(bool? value, List<(string, string)> errors)
    {
        if (value != true)
        {
            errors.Add(("confirmedInPerson", "Confirm in person the intended record and change before saving."));
        }
    }

    /// <summary>The 002B minimum fields. The age needs the clinic zone, so it is only filled where a profile computes it.</summary>
    private static PatientRecordDto ToDto(Patient p, int? ageYears = null) => new(p.Id, p.RecordNumber, p.FullName, p.IdentityStatus, ageYears, p.Version);

    private static StaffAccessSnapshot Current(HttpContext http) =>
        StaffAccessSnapshot.From(http.Items) ?? throw new InvalidOperationException("No staff access snapshot: the admin group policy did not run.");

    private static string? Route(HttpContext http) =>
        AccessAuditRoute.Of(http.Request.Method, (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText);

    private static AccessAuditEntry Entry(HttpContext http, string permission, string action, string resourceType, Guid? resourceId, string? detail = null)
    {
        var access = Current(http);
        return new AccessAuditEntry(access.StaffAccountId, access.SessionId, permission, action, resourceType, resourceId,
            AccessAuditOutcomes.Allowed, Route(http), detail);
    }

    internal static string? NormalizePhone(string? input)
    {
        if (input is null || input.Length > 32)
        {
            return null;
        }

        var compact = PhoneSeparators().Replace(input.Trim(), string.Empty);
        return E164().IsMatch(compact) ? compact : null;
    }

    private static string EncodeCursor(DateTime at, Guid id) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{at.Ticks}:{id:N}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (DateTime At, Guid Id)? DecodeCursor(string cursor)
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

    [GeneratedRegex(@"[\s\-().]")]
    private static partial Regex PhoneSeparators();

    [GeneratedRegex(PatientIdentityRules.E164Pattern)]
    private static partial Regex E164();
}
