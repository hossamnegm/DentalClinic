using System.Globalization;
using System.Text;
using System.Text.Json;
using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Patients.Admin;

/// <summary>The result of a confirmation command (also returned unchanged for an idempotent replay).</summary>
public sealed record ConfirmationResultDto(Guid EventId, int Version, string IdentityStatus, Guid? ReviewCaseId, bool Replayed);

/// <summary>
/// One in-person confirmation event. Confirmed values, reasons and notes are protected personal data: readable only with
/// <c>patients.write</c>, never logged or audited. There is no identity document field.
/// </summary>
public sealed record IdentityVerificationDto(
    Guid Id, int PatientVersion, string Action, string? Method, bool? InPersonConfirmed, string? FullName, string? DateOfBirth,
    string? DobPrecision, string? Sex, string? ReasonCode, string? Reason, string? Note, Guid ActorStaffId, DateTime CreatedAtUtc);

/// <param name="NextCursor">Opaque; null on the last page. No total is returned and no event is ever capped.</param>
public sealed record IdentityVerificationPage(IReadOnlyList<IdentityVerificationDto> Items, string? NextCursor);

/// <summary>EDHR-002C-V in-person patient confirmation routes (DEC-034). All writes need <c>patients.identity.attest</c>.</summary>
internal static partial class PatientAdminEndpoints
{
    public const int DefaultHistoryPage = 20;
    public const int MaxHistoryPage = 50;

    private static readonly string[] ConfirmFields = ["expectedVersion", "method", "inPersonConfirmed", "note", "fullName", "dateOfBirth", "dobPrecision", "sex"];
    private static readonly string[] CorrectFields = [.. ConfirmFields, "reason"];
    private static readonly string[] RevokeFields = ["expectedVersion", "reason"];
    private static readonly string[] RejectFields = ["expectedVersion", "reasonCode", "note"];

    private static void MapConfirmation(RouteGroupBuilder patients)
    {
        var attest = StaffEndpointAccess.Require(StaffPermissions.PatientsIdentityAttest);
        patients.MapPost("/{patientId:guid}/identity-verification", ConfirmAsync).WithMetadata(attest);
        patients.MapPost("/{patientId:guid}/identity-verification/correction", CorrectConfirmedAsync).WithMetadata(attest);
        patients.MapPost("/{patientId:guid}/identity-verification/revocation", RevokeConfirmationAsync).WithMetadata(attest);
        patients.MapPost("/{patientId:guid}/identity-verification/rejection", RejectConfirmationAsync).WithMetadata(attest);
        patients.MapGet("/{patientId:guid}/identity-verifications", ConfirmationHistoryAsync)
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.PatientsWrite));
    }

    internal static async Task<IResult> ConfirmAsync(
        Guid patientId, JsonElement? body, HttpContext http, PatientAdminCommands commands, IBookingPolicyReader policy, TimeProvider clock,
        IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var key = ConfirmationKey(http, errors);
        var fields = Fields(body, ConfirmFields, errors);
        var version = Version(fields.Int("expectedVersion"), errors);
        var values = await ConfirmedAsync(fields, policy, clock, errors, cancellationToken);
        var note = Note(fields.Text("note"), required: false, errors);
        return await ConfirmationWriteAsync(errors, http, audit, actor => commands.ConfirmPatientAsync(actor,
            new ConfirmationCommand(patientId, version, key, values!, note), cancellationToken), cancellationToken);
    }

    internal static async Task<IResult> CorrectConfirmedAsync(
        Guid patientId, JsonElement? body, HttpContext http, PatientAdminCommands commands, IBookingPolicyReader policy, TimeProvider clock,
        IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var key = ConfirmationKey(http, errors);
        var fields = Fields(body, CorrectFields, errors);
        var version = Version(fields.Int("expectedVersion"), errors);
        var values = await ConfirmedAsync(fields, policy, clock, errors, cancellationToken);
        var reason = Reason(fields.Text("reason"), "reason", errors);
        var note = Note(fields.Text("note"), required: false, errors);
        return await ConfirmationWriteAsync(errors, http, audit, actor => commands.CorrectConfirmedPatientAsync(actor,
            new ConfirmedCorrectionCommand(patientId, version, key, values!, reason, note), cancellationToken), cancellationToken);
    }

    internal static async Task<IResult> RevokeConfirmationAsync(
        Guid patientId, JsonElement? body, HttpContext http, PatientAdminCommands commands, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var key = ConfirmationKey(http, errors);
        var fields = Fields(body, RevokeFields, errors);
        var version = Version(fields.Int("expectedVersion"), errors);
        var reason = Reason(fields.Text("reason"), "reason", errors);
        return await ConfirmationWriteAsync(errors, http, audit, actor => commands.RevokeConfirmationAsync(actor,
            new ConfirmationRevocationCommand(patientId, version, key, reason), cancellationToken), cancellationToken);
    }

    internal static async Task<IResult> RejectConfirmationAsync(
        Guid patientId, JsonElement? body, HttpContext http, PatientAdminCommands commands, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var errors = new List<(string, string)>();
        var key = ConfirmationKey(http, errors);
        var fields = Fields(body, RejectFields, errors);
        var version = Version(fields.Int("expectedVersion"), errors);
        var reasonCode = fields.Text("reasonCode");
        if (reasonCode is null || !ConfirmationReasonCodes.Rejection.Contains(reasonCode))
        {
            errors.Add(("reasonCode", $"reasonCode must be one of {string.Join(", ", ConfirmationReasonCodes.Rejection)}."));
        }

        var note = Note(fields.Text("note"), required: reasonCode == ConfirmationReasonCodes.Other, errors);
        return await ConfirmationWriteAsync(errors, http, audit, actor => commands.RejectConfirmationAsync(actor,
            new ConfirmationRejectionCommand(patientId, version, key, reasonCode!, note), cancellationToken), cancellationToken);
    }

    /// <summary>Keyset page, newest first by (created_at_utc, id); the cursor is bound to the record. No total, no cap.</summary>
    internal static async Task<IResult> ConfirmationHistoryAsync(
        Guid patientId, int? limit, string? cursor, HttpContext http, PatientsDbContext db, IAccessAudit audit, CancellationToken cancellationToken)
    {
        var size = limit ?? DefaultHistoryPage;
        if (size is < 1 or > MaxHistoryPage)
        {
            return InvalidCursor($"limit must be 1-{MaxHistoryPage}.");
        }

        (DateTime At, Guid Id)? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            after = DecodeHistoryCursor(cursor, patientId);
            if (after is null)
            {
                return InvalidCursor("The cursor is malformed or belongs to another record.");
            }
        }

        if (!await db.Patients.AnyAsync(p => p.Id == patientId, cancellationToken))
        {
            return Failure(PatientCommandFailure.PatientNotFound);
        }

        var take = size + 1;
        var query = after is { } c
            ? db.IdentityVerifications.FromSql(
                $"SELECT * FROM patients.patient_identity_verifications WHERE patient_id = {patientId} AND (created_at_utc, id) < ({c.At}, {c.Id}) ORDER BY created_at_utc DESC, id DESC LIMIT {take}")
            : db.IdentityVerifications.FromSql(
                $"SELECT * FROM patients.patient_identity_verifications WHERE patient_id = {patientId} ORDER BY created_at_utc DESC, id DESC LIMIT {take}");
        var rows = await query.AsNoTracking().ToListAsync(cancellationToken);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? EncodeHistoryCursor(patientId, page[^1].CreatedAtUtc, page[^1].Id) : null;
        await audit.RecordCommittedAsync(
            Entry(http, StaffPermissions.PatientsWrite, AccessAuditActions.Read, AccessAuditResources.Patient, patientId, "identity_history"), cancellationToken);
        return TypedResults.Ok(new IdentityVerificationPage(page.Select(v => new IdentityVerificationDto(
            v.Id, v.PatientVersion, v.Action, v.Method, v.InPersonConfirmed, v.FullName,
            v.DateOfBirth?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), v.DobPrecision, v.Sex, v.ReasonCode, v.Reason, v.Note,
            v.ActorStaffId, v.CreatedAtUtc)).ToList(), next));
    }

    // ---------------- helpers ----------------

    private static async Task<IResult> ConfirmationWriteAsync(
        List<(string Field, string Message)> errors, HttpContext http, IAccessAudit audit,
        Func<StaffActor, Task<(PatientCommandFailure? Failure, ConfirmationOutcome Outcome)>> command, CancellationToken cancellationToken)
    {
        if (errors.Count > 0)
        {
            return Invalid([.. errors]);
        }

        var access = Current(http);
        var (failure, outcome) = await command(new StaffActor(access.StaffAccountId, access.SessionId, Route(http)));
        if (failure is null)
        {
            return TypedResults.Ok(new ConfirmationResultDto(outcome.EventId!.Value, outcome.Version!.Value, outcome.IdentityStatus!, outcome.ReviewCaseId, outcome.Replayed));
        }

        return failure switch
        {
            PatientCommandFailure.Forbidden => await DeniedAsync(http, audit, StaffPermissions.PatientsIdentityAttest, failure.Value, cancellationToken),
            PatientCommandFailure.RecordMerged when outcome.CanonicalPatientId is { } canonical => Merged(canonical),
            PatientCommandFailure.RecordQuarantined => Problem(409, "patients.record_quarantined", "Record is quarantined.",
                "A quarantined record cannot be confirmed; quarantine is not lifted in this release."),
            PatientCommandFailure.IdentityFieldsIncomplete => TypedResults.Problem(
                detail: "Record the missing details through the demographics edit first, then confirm.",
                statusCode: StatusCodes.Status422UnprocessableEntity, title: "Patient details incomplete.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["code"] = "patients.identity_fields_incomplete",
                    ["missingFields"] = outcome.MissingFields,
                }),
            _ => Failure(failure.Value),
        };
    }

    private static async Task<IResult> DeniedAsync(
        HttpContext http, IAccessAudit audit, string permission, PatientCommandFailure failure, CancellationToken cancellationToken)
    {
        var access = Current(http);
        await audit.RecordCommittedAsync(
            new AccessAuditEntry(access.StaffAccountId, access.SessionId, permission, AccessAuditActions.Request, AccessAuditResources.Patient, null,
                AccessAuditOutcomes.Denied, Route(http)), cancellationToken);
        return Failure(failure);
    }

    private static string ConfirmationKey(HttpContext http, List<(string, string)> errors)
    {
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (!IdempotencyKey().IsMatch(key))
        {
            errors.Add(("Idempotency-Key", "An Idempotency-Key header of 8-128 letters, digits, '-' or '_' is required."));
        }

        return key;
    }

    /// <summary>
    /// The body as a JSON object whose property names are all on the route's list: an unknown field (for example an identity
    /// document number) is refused, never silently ignored.
    /// </summary>
    private static BodyFields Fields(JsonElement? body, string[] allowed, List<(string, string)> errors)
    {
        if (body is not { ValueKind: JsonValueKind.Object } json)
        {
            errors.Add(("body", "A JSON object body is required."));
            return new BodyFields(null, errors);
        }

        foreach (var property in json.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                errors.Add((property.Name, "This field is not accepted. No identity document data is collected."));
            }
        }

        return new BodyFields(json, errors);
    }

    private static async Task<ConfirmedValues?> ConfirmedAsync(
        BodyFields fields, IBookingPolicyReader policy, TimeProvider clock, List<(string, string)> errors, CancellationToken cancellationToken)
    {
        if (fields.Text("method") != ConfirmationMethods.InPersonPatientConfirmation)
        {
            errors.Add(("method", $"method must be {ConfirmationMethods.InPersonPatientConfirmation}."));
        }

        if (fields.Bool("inPersonConfirmed") != true)
        {
            errors.Add(("inPersonConfirmed", "Confirm that the patient was present and stated these details."));
        }

        var name = fields.Text("fullName")?.Trim();
        if (name is null || name.Length < PatientIdentityRules.FullNameMinLength || name.Length > PatientIdentityRules.FullNameMaxLength || name.Any(char.IsControl))
        {
            errors.Add(("fullName", $"fullName is required: {PatientIdentityRules.FullNameMinLength}-{PatientIdentityRules.FullNameMaxLength} characters."));
        }

        var dobText = fields.Text("dateOfBirth");
        var precision = fields.Text("dobPrecision");
        if (string.IsNullOrWhiteSpace(dobText))
        {
            errors.Add(("dateOfBirth", "An exact dateOfBirth is required to confirm."));
        }

        if (precision != DobPrecisions.Exact)
        {
            errors.Add(("dobPrecision", "dobPrecision must be exact to confirm."));
        }

        var (today, zoneKnown) = await ClinicTodayAsync(policy, clock, cancellationToken);
        var (dob, _) = string.IsNullOrWhiteSpace(dobText) ? (null, null) : DateOfBirth(dobText, DobPrecisions.Exact, today, zoneKnown, errors);
        var sex = fields.Text("sex");
        if (sex is null || !Sexes.All.Contains(sex))
        {
            errors.Add(("sex", "sex is required to confirm: male or female."));
        }

        return dob is { } date && name is not null && sex is not null ? new ConfirmedValues(name, date, DobPrecisions.Exact, sex) : null;
    }

    private static string? Note(string? value, bool required, List<(string, string)> errors)
    {
        var note = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (note is null)
        {
            if (required)
            {
                errors.Add(("note", "note is required for reasonCode other."));
            }

            return null;
        }

        if (note.Length > PatientIdentityVerification.MaxNoteLength || note.Any(c => char.IsControl(c) && c is not '\n' and not '\r'))
        {
            errors.Add(("note", $"note must be at most {PatientIdentityVerification.MaxNoteLength} characters. Do not enter identity document numbers."));
            return null;
        }

        return note;
    }

    private static IResult InvalidCursor(string detail) =>
        Problem(400, "patients.invalid_cursor", "Invalid page request.", detail);

    private static string EncodeHistoryCursor(Guid patientId, DateTime at, Guid id) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{patientId:N}:{at.Ticks}:{id:N}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static (DateTime At, Guid Id)? DecodeHistoryCursor(string cursor, Guid patientId)
    {
        if (cursor.Length > 256)
        {
            return null;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - (padded.Length % 4)) % 4);
            var parts = Encoding.ASCII.GetString(Convert.FromBase64String(padded)).Split(':');
            return parts.Length == 3 && Guid.TryParseExact(parts[0], "N", out var owner) && owner == patientId
                   && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks is > 0 && ticks <= DateTime.MaxValue.Ticks
                   && Guid.TryParseExact(parts[2], "N", out var id)
                ? (new DateTime(ticks, DateTimeKind.Utc), id)
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Typed access to an allow-listed JSON body; a wrong type is reported once per field.</summary>
    private sealed class BodyFields(JsonElement? json, List<(string, string)> errors)
    {
        public string? Text(string name) => Get(name, JsonValueKind.String) is { } v ? v.GetString() : null;

        public bool? Bool(string name) => Get(name, JsonValueKind.True, JsonValueKind.False) is { } v ? v.GetBoolean() : null;

        public int? Int(string name) => Get(name, JsonValueKind.Number) is { } v && v.TryGetInt32(out var i) ? i : null;

        private JsonElement? Get(string name, params JsonValueKind[] kinds)
        {
            if (json is not { } body || !body.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (!kinds.Contains(value.ValueKind))
            {
                errors.Add((name, $"{name} has the wrong type."));
                return null;
            }

            return value;
        }
    }
}
