using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.Patients.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Modules.Booking.Features.AdminAppointments;

/// <param name="ExpectedSequence">The subject sequence the client last saw (0 when unconfirmed).</param>
public sealed record AppointmentSubjectRequest(Guid? SubjectPatientId, string? Reason, int? ExpectedSequence);

public sealed record AdminSubjectEntryDto(int Sequence, Guid PatientId, string? Reason, Guid AssignedByStaffId, DateTime AssignedAtUtc);

/// <summary>
/// EDHR-002B: whom the visit is for. <paramref name="State"/> is <c>unconfirmed</c> until staff record it (every legacy
/// booking), else <c>assigned</c>. Operational only; it is not a verified identity.
/// </summary>
public sealed record AdminAppointmentSubjectDto(
    string State, int Sequence, AdminPatientRef? Patient, bool CanAssign, IReadOnlyList<AdminSubjectEntryDto> History);

/// <summary>Test seam: runs after the appointment row is locked, before validation.</summary>
internal interface ISubjectAssignmentObserver
{
    Task AfterLockAsync(CancellationToken cancellationToken);
}

internal sealed class NoOpSubjectAssignmentObserver : ISubjectAssignmentObserver
{
    public Task AfterLockAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal enum SubjectFailure
{
    Forbidden,
    AppointmentNotFound,
    NotAssignable,
    Changed,
    Unchanged,
    ReasonRequired,
    RecordUnavailable,
    TemporarilyUnavailable,
}

/// <summary>
/// <c>POST /api/admin/appointments/{reference}/subject</c> (<c>appointments.subject.assign</c>). One transaction:
/// staff access revalidated → appointment row <c>FOR UPDATE</c> (serialized with status changes, cancellation and other
/// assignments) → record share-locked through Patients → append → audit → commit.
/// </summary>
internal static class AppointmentSubjectEndpoint
{
    private const long MaxBodyBytes = 4 * 1024;
    private const int MaxAttempts = 3;

    public static void Map(IEndpointRouteBuilder admin) =>
        admin.MapPost("/appointments/{reference}/subject", AssignAsync).WithTags("Admin appointments")
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsSubjectAssign));

    public static bool IsAssignable(AppointmentStatus status) => status is AppointmentStatus.Confirmed or AppointmentStatus.CheckedIn;

    internal static async Task<IResult> AssignAsync(
        string reference, AppointmentSubjectRequest? request, HttpContext http, IServiceScopeFactory scopes,
        ISubjectAssignmentObserver observer, IAccessAudit audit, TimeProvider clock, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (request?.SubjectPatientId is not { } subject || subject == Guid.Empty)
        {
            errors["subjectPatientId"] = ["subjectPatientId is required."];
        }

        if (request?.ExpectedSequence is not >= 0)
        {
            errors["expectedSequence"] = ["expectedSequence is required (0 when the subject is unconfirmed)."];
        }

        var reason = request?.Reason?.Trim();
        if (reason is { Length: 0 })
        {
            reason = null;
        }

        if (reason is not null && !PatientIdentityRules.IsValidReason(reason))
        {
            errors["reason"] = [$"reason is at most {AppointmentSubject.ReasonMaxLength} characters, administrative only."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.Problem(detail: "One or more fields are missing or malformed.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid subject request.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "booking.invalid_subject_request", ["errors"] = errors });
        }

        var access = StaffAccessResults.Current(http);
        var route = StaffAccessResults.Route(http);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var failure = await CommitAsync(
                    scopes, observer, clock, access, route, reference, request!.SubjectPatientId!.Value, reason, request.ExpectedSequence!.Value,
                    cancellationToken);
                if (failure is null)
                {
                    return TypedResults.NoContent();
                }

                if (failure == SubjectFailure.Forbidden)
                {
                    return await StaffAccessResults.ForbiddenAsync(http, audit, access, StaffPermissions.AppointmentsSubjectAssign,
                        AccessAuditActions.StatusChange, AccessAuditResources.Appointment, null, cancellationToken);
                }

                return Problem(failure.Value);
            }
            catch (Exception ex) when (CreateAppointmentHandler.FindPostgres(ex) is { SqlState: PostgresErrorCodes.DeadlockDetected })
            {
                if (attempt >= MaxAttempts)
                {
                    return Problem(SubjectFailure.TemporarilyUnavailable);
                }

                await Task.Delay(CreateAppointmentHandler.Backoff(attempt), cancellationToken);
            }
        }
    }

    private static async Task<SubjectFailure?> CommitAsync(
        IServiceScopeFactory scopes, ISubjectAssignmentObserver observer, TimeProvider clock, StaffAccessSnapshot caller, string? route,
        string reference, Guid subjectPatientId, string? reason, int expectedSequence, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<BookingDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var current = await services.GetRequiredService<IStaffAccessGuard>()
            .RevalidateAsync(caller.StaffAccountId, caller.SessionId, transaction.GetDbTransaction(), cancellationToken);
        if (current?.Has(StaffPermissions.AppointmentsSubjectAssign) != true)
        {
            return SubjectFailure.Forbidden;
        }

        var appointment = AdminAppointmentsEndpoint.IsReference(reference)
            ? await db.Appointments.FromSql($"SELECT * FROM booking.appointments WHERE reference = {reference} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken)
            : null;
        if (appointment is null)
        {
            return SubjectFailure.AppointmentNotFound;
        }

        await observer.AfterLockAsync(cancellationToken);
        if (!IsAssignable(appointment.Status))
        {
            return SubjectFailure.NotAssignable;
        }

        var latest = await db.AppointmentSubjects.AsNoTracking().Where(s => s.AppointmentId == appointment.Id)
            .OrderByDescending(s => s.Sequence).FirstOrDefaultAsync(cancellationToken);
        if ((latest?.Sequence ?? 0) != expectedSequence)
        {
            return SubjectFailure.Changed;
        }

        if (latest?.SubjectPatientId == subjectPatientId)
        {
            return SubjectFailure.Unchanged;
        }

        if (subjectPatientId != appointment.PatientId && reason is null)
        {
            return SubjectFailure.ReasonRequired;
        }

        if (!await services.GetRequiredService<IPatientRecordGuard>()
                .LockUsableRecordAsync(subjectPatientId, transaction.GetDbTransaction(), cancellationToken))
        {
            return SubjectFailure.RecordUnavailable;
        }

        db.AppointmentSubjects.Add(new AppointmentSubject(
            appointment.Id, expectedSequence + 1, subjectPatientId, reason, caller.StaffAccountId, clock.GetUtcNow().UtcDateTime));
        await db.SaveChangesAsync(cancellationToken);
        await services.GetRequiredService<IAccessAudit>().RecordAsync(
            new AccessAuditEntry(caller.StaffAccountId, caller.SessionId, StaffPermissions.AppointmentsSubjectAssign, AccessAuditActions.StatusChange,
                AccessAuditResources.Appointment, appointment.Id, AccessAuditOutcomes.Allowed, route, "subject_assign"),
            transaction.GetDbTransaction(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    private static IResult Problem(SubjectFailure failure)
    {
        var (status, code, title, detail) = failure switch
        {
            SubjectFailure.AppointmentNotFound => (404, "admin.appointment_not_found", "Appointment not found.", "No appointment has this reference."),
            SubjectFailure.NotAssignable => (409, "booking.subject_not_assignable", "Subject cannot be changed.", "The visit subject can be recorded only while the appointment is confirmed or checked in."),
            SubjectFailure.Changed => (409, "booking.subject_changed", "The subject changed.", "Reload and try again."),
            SubjectFailure.Unchanged => (409, "booking.subject_unchanged", "Subject unchanged.", "This record is already the recorded subject."),
            SubjectFailure.ReasonRequired => (400, "booking.subject_reason_required", "Reason required.", "Give an administrative reason when the visit is for a different record than the booking."),
            SubjectFailure.RecordUnavailable => (409, "booking.subject_record_unavailable", "Record cannot be used.", "The selected record does not exist or is quarantined."),
            _ => (503, "booking.temporarily_unavailable", "Temporarily unavailable.", "Please try again."),
        };
        return TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = code });
    }
}
