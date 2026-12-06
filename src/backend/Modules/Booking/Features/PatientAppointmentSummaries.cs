using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Booking.Domain;
using DentalClinic.Modules.Booking.Persistence;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Modules.Booking.Features;

/// <summary>Booking's implementation of <see cref="IPatientAppointmentSummaryReader"/>: one grouped query.</summary>
internal sealed class PatientAppointmentSummaryReader(BookingDbContext db) : IPatientAppointmentSummaryReader
{
    public async Task<IReadOnlyList<PatientAppointmentSummary>> GetAsync(
        IReadOnlyCollection<Guid> patientIds, DateTime nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patientIds);
        if (patientIds.Count > IPatientAppointmentSummaryReader.MaxPatientsPerCall)
        {
            throw new ArgumentOutOfRangeException(nameof(patientIds), "Too many patient ids for one call.");
        }

        var ids = patientIds.Distinct().ToList();
        var rows = await db.Appointments.AsNoTracking()
            .Where(a => ids.Contains(a.PatientId))
            .GroupBy(a => a.PatientId)
            .Select(g => new PatientAppointmentSummary(
                g.Key,
                g.Count(),
                g.Count(a => (a.Status == AppointmentStatus.Confirmed || a.Status == AppointmentStatus.CheckedIn) && a.StartAtUtc > nowUtc),
                g.Where(a => a.Status == AppointmentStatus.Completed).Max(a => (DateTime?)a.StartAtUtc),
                g.Where(a => a.Status == AppointmentStatus.Confirmed && a.StartAtUtc > nowUtc).Min(a => (DateTime?)a.StartAtUtc),
                g.Max(a => (DateTime?)a.CreatedAtUtc)))
            .ToListAsync(cancellationToken);
        var found = rows.ToDictionary(r => r.PatientId);
        return [.. ids.Select(id => found.TryGetValue(id, out var row) ? row : new PatientAppointmentSummary(id, 0, 0, null, null, null))];
    }
}

public sealed record PatientAppointmentSummaryRequest(IReadOnlyList<Guid>? PatientIds);

public sealed record PatientAppointmentSummaryResponse(IReadOnlyList<PatientAppointmentSummary> Items);

/// <summary>
/// EDHR-002C staff endpoint <c>POST /api/admin/appointments/patient-summaries</c> (<c>appointments.read</c>): the batched
/// summaries for the records on one directory page or profile (ids in the body, at most 50). Audited before data leaves.
/// The caller shows "unavailable" (never "none") when this fails.
/// </summary>
internal static class PatientAppointmentSummaryEndpoint
{
    public static void Map(IEndpointRouteBuilder admin) =>
        admin.MapPost("/appointments/patient-summaries", GetAsync).WithTags("Admin appointments")
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.AppointmentsRead), new RequestSizeLimitAttribute(8 * 1024));

    internal static async Task<Results<Ok<PatientAppointmentSummaryResponse>, ProblemHttpResult>> GetAsync(
        PatientAppointmentSummaryRequest? request, IPatientAppointmentSummaryReader reader, TimeProvider clock, HttpContext http, IAccessAudit audit,
        CancellationToken cancellationToken)
    {
        var ids = request?.PatientIds;
        if (ids is null || ids.Count is 0 or > IPatientAppointmentSummaryReader.MaxPatientsPerCall || ids.Contains(Guid.Empty))
        {
            return TypedResults.Problem(detail: "One or more fields are missing or malformed.", statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid request.", extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["code"] = "booking.invalid_request",
                    ["errors"] = new Dictionary<string, string[]>(StringComparer.Ordinal)
                    {
                        ["patientIds"] = [$"patientIds must hold 1-{IPatientAppointmentSummaryReader.MaxPatientsPerCall} record ids."],
                    },
                });
        }

        var items = await reader.GetAsync(ids, clock.GetUtcNow().UtcDateTime, cancellationToken);
        var access = StaffAccessResults.Current(http);
        await audit.RecordCommittedAsync(StaffAccessResults.Entry(http, access, StaffPermissions.AppointmentsRead, AccessAuditActions.List,
            AccessAuditResources.Appointment, null, AccessAuditOutcomes.Allowed, "patient_summaries"), cancellationToken);
        return TypedResults.Ok(new PatientAppointmentSummaryResponse(items));
    }
}
