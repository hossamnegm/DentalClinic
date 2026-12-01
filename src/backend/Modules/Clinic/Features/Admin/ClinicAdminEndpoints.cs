using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Clinic.Domain;
using DentalClinic.Modules.Clinic.Persistence;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DentalClinic.Modules.Clinic.Features.Admin;

public sealed record AdminDoctorDto(Guid Id, string Name, bool IsActive, int Version, IReadOnlyList<Guid> ServiceIds);

public sealed record AdminServiceDto(
    Guid Id, string Name, int DurationMinutes, int BufferMinutes, decimal? Price, bool IsActive, int Version, IReadOnlyList<Guid> DoctorIds);

/// <param name="UpcomingAppointmentsWithOtherLength">
/// Upcoming booked appointments of this service whose booked duration/buffer snapshot differs from the service's
/// values AFTER this update. Snapshots never change; exactly these cannot be rescheduled (DEC-019). Appointments whose
/// snapshot matches the new values (e.g. after reverting 30 → 45 → 30) are not counted.</param>
public sealed record ServiceUpdateResult(AdminServiceDto Service, int UpcomingAppointmentsWithOtherLength);

public sealed record AdminWorkingHoursDto(Guid Id, int Weekday, string Start, string End, int Version);

public sealed record AdminClosureDto(Guid Id, DateOnly Date, string? Start, string? End, string? Note, int Version);

public sealed record AdminDoctorScheduleDto(AdminDoctorDto Doctor, IReadOnlyList<AdminWorkingHoursDto> WorkingHours, IReadOnlyList<AdminClosureDto> Closures);

public sealed record DoctorRequest(string? Name, int? ExpectedVersion);

public sealed record VersionRequest(int? ExpectedVersion);

public sealed record ServiceRequest(string? Name, int? DurationMinutes, int? BufferMinutes, decimal? Price, int? ExpectedVersion);

public sealed record WorkingHoursRequest(int? Weekday, string? Start, string? End, int? ExpectedVersion);

public sealed record ClosureRequest(string? Date, string? Start, string? End, string? Note, int? ExpectedVersion);

/// <summary>
/// Staff clinic configuration (MVP-007, proposed DEC-020), mapped on the host's protected <c>/api/admin</c> group
/// (<c>clinic_admin</c>, same-origin + antiforgery on every write, <c>no-store</c>). Creates need an Idempotency-Key;
/// edits, (de)activation and deletes need the <c>expectedVersion</c> last read. Doctors and services are never deleted.
/// Every write that can change bookability takes the exclusive schedule lock of every affected doctor and refuses
/// (409 <c>clinic.change_affects_bookings</c>) to invalidate upcoming booked appointments.
/// </summary>
internal static partial class ClinicAdminEndpoints
{
    private const long MaxBodyBytes = 4 * 1024;
    public const int DurationMaxMinutes = 720;
    public const int BufferMaxMinutes = 240;
    public const decimal PriceMax = 9_999_999_999.99m;
    private static readonly DateOnly FirstDate = new(2000, 1, 1);
    private static readonly DateOnly LastDate = new(2100, 12, 31);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(IEndpointRouteBuilder admin)
    {
        // EDHR-002A: every clinic configuration route, reads included, needs clinic.configure (clinic_admin, owner).
        var group = admin.MapGroup(string.Empty).WithTags("Admin clinic").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .WithMetadata(StaffEndpointAccess.Require(StaffPermissions.ClinicConfigure));
        group.MapGet("/doctors", ListDoctorsAsync);
        group.MapPost("/doctors", CreateDoctorAsync);
        group.MapPut("/doctors/{id}", RenameDoctorAsync);
        group.MapPost("/doctors/{id}/activate", (string id, VersionRequest? r, HttpContext h, ClinicAdminRunner run, CancellationToken ct) => SetDoctorActiveAsync(id, r, true, h, run, ct));
        group.MapPost("/doctors/{id}/deactivate", (string id, VersionRequest? r, HttpContext h, ClinicAdminRunner run, CancellationToken ct) => SetDoctorActiveAsync(id, r, false, h, run, ct));
        group.MapPut("/doctors/{id}/services/{serviceId}", AssignAsync);
        group.MapDelete("/doctors/{id}/services/{serviceId}", UnassignAsync);
        group.MapGet("/doctors/{id}/schedule", GetScheduleAsync);
        group.MapPost("/doctors/{id}/working-hours", AddWorkingHoursAsync);
        group.MapPut("/doctors/{id}/working-hours/{hoursId}", UpdateWorkingHoursAsync);
        group.MapDelete("/doctors/{id}/working-hours/{hoursId}", DeleteWorkingHoursAsync);
        group.MapPost("/doctors/{id}/closures", AddClosureAsync);
        group.MapPut("/doctors/{id}/closures/{closureId}", UpdateClosureAsync);
        group.MapDelete("/doctors/{id}/closures/{closureId}", DeleteClosureAsync);
        group.MapGet("/services", ListServicesAsync);
        group.MapPost("/services", CreateServiceAsync);
        group.MapPut("/services/{id}", UpdateServiceAsync);
        group.MapPost("/services/{id}/activate", (string id, VersionRequest? r, HttpContext h, ClinicAdminRunner run, CancellationToken ct) => SetServiceActiveAsync(id, r, true, h, run, ct));
        group.MapPost("/services/{id}/deactivate", (string id, VersionRequest? r, HttpContext h, ClinicAdminRunner run, CancellationToken ct) => SetServiceActiveAsync(id, r, false, h, run, ct));
    }

    // ---------------------------------------------------------------- reads

    internal static async Task<IResult> ListDoctorsAsync(ClinicDbContext db, CancellationToken ct)
    {
        var doctors = await db.Doctors.AsNoTracking().OrderBy(d => d.Name).ThenBy(d => d.Id).ToListAsync(ct);
        var links = await db.DoctorServices.AsNoTracking().Select(l => new { l.DoctorId, l.ServiceId }).ToListAsync(ct);
        return TypedResults.Ok(new { items = doctors.Select(d => ToDto(d, links.Where(l => l.DoctorId == d.Id).Select(l => l.ServiceId))).ToList() });
    }

    internal static async Task<IResult> ListServicesAsync(ClinicDbContext db, CancellationToken ct)
    {
        var services = await db.Services.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id).ToListAsync(ct);
        var links = await db.DoctorServices.AsNoTracking().Select(l => new { l.DoctorId, l.ServiceId }).ToListAsync(ct);
        return TypedResults.Ok(new { items = services.Select(s => ToDto(s, links.Where(l => l.ServiceId == s.Id).Select(l => l.DoctorId))).ToList() });
    }

    internal static async Task<IResult> GetScheduleAsync(string id, ClinicDbContext db, TimeProvider clock, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var doctorId) || await db.Doctors.AsNoTracking().SingleOrDefaultAsync(d => d.Id == doctorId, ct) is not { } doctor)
        {
            return Problem(ClinicFailure.DoctorNotFound);
        }

        var serviceIds = await db.DoctorServices.AsNoTracking().Where(l => l.DoctorId == doctorId).Select(l => l.ServiceId).ToListAsync(ct);
        var hours = await db.DoctorWorkingHours.AsNoTracking().Where(h => h.DoctorId == doctorId)
            .OrderBy(h => h.Weekday).ThenBy(h => h.StartLocalTime).ToListAsync(ct);
        var since = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).AddDays(-1); // zone-agnostic margin
        var closures = await db.DoctorScheduleExceptions.AsNoTracking().Where(e => e.DoctorId == doctorId && e.LocalDate >= since)
            .OrderBy(e => e.LocalDate).ThenBy(e => e.StartLocalTime).ToListAsync(ct);
        return TypedResults.Ok(new AdminDoctorScheduleDto(ToDto(doctor, serviceIds), [.. hours.Select(ToDto)], [.. closures.Select(ToDto)]));
    }

    // ---------------------------------------------------------------- doctors

    internal static Task<IResult> CreateDoctorAsync(DoctorRequest? request, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        var name = Name(request?.Name, Doctor.NameMaxLength, errors);
        return Create("doctor.create", request, errors, http, runner, ct, (c, _) =>
        {
            var doctor = new Doctor(name!);
            c.Db.Doctors.Add(doctor);
            c.Audit("doctor", doctor.Id, doctor.Id, "created", doctor.Version);
            return Task.FromResult<ClinicOutcome>(new ClinicOutcome.Ok(StatusCodes.Status201Created, ToDto(doctor, [])));
        });
    }

    internal static Task<IResult> RenameDoctorAsync(string id, DoctorRequest? request, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        var name = Name(request?.Name, Doctor.NameMaxLength, errors);
        RequireVersion(request?.ExpectedVersion, errors);
        return Modify("doctor.rename", id, errors, http, runner, ct, async (c, doctorId, token) =>
        {
            await c.LockDoctorsAsync([doctorId], token);
            if (await LoadDoctorAsync(c, doctorId, request!.ExpectedVersion!.Value, token) is not { } doctor)
            {
                return await DoctorFailureAsync(c, doctorId, token);
            }

            doctor.Rename(name!);
            c.Audit("doctor", doctor.Id, doctor.Id, "updated", doctor.Version);
            return new ClinicOutcome.Ok(StatusCodes.Status200OK, ToDto(doctor, await ServiceIdsAsync(c, doctorId, token)));
        });
    }

    internal static Task<IResult> SetDoctorActiveAsync(string id, VersionRequest? request, bool active, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        RequireVersion(request?.ExpectedVersion, errors);
        return Modify(active ? "doctor.activate" : "doctor.deactivate", id, errors, http, runner, ct, async (c, doctorId, token) =>
        {
            await c.LockDoctorsAsync([doctorId], token);
            if (await LoadDoctorAsync(c, doctorId, request!.ExpectedVersion!.Value, token) is not { } doctor)
            {
                return await DoctorFailureAsync(c, doctorId, token);
            }

            if (!active && await c.BookedAsync([doctorId], null, token) is { Count: > 0 } booked)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ChangeAffectsBookings, booked);
            }

            if (doctor.IsActive != active)
            {
                if (active)
                {
                    doctor.Activate();
                }
                else
                {
                    doctor.Deactivate();
                }

                c.Audit("doctor", doctor.Id, doctor.Id, active ? "activated" : "deactivated", doctor.Version);
            }

            return new ClinicOutcome.Ok(StatusCodes.Status200OK, ToDto(doctor, await ServiceIdsAsync(c, doctorId, token)));
        });
    }

    // ---------------------------------------------------------------- services

    internal static Task<IResult> CreateServiceAsync(ServiceRequest? request, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        var fields = ServiceFields(request, errors);
        return Create("service.create", request, errors, http, runner, ct, (c, _) =>
        {
            var service = new Service(fields.Name!, fields.Duration, fields.Buffer, fields.Price);
            c.Db.Services.Add(service);
            c.Audit("service", service.Id, null, "created", service.Version);
            return Task.FromResult<ClinicOutcome>(new ClinicOutcome.Ok(StatusCodes.Status201Created, ToDto(service, [])));
        });
    }

    internal static Task<IResult> UpdateServiceAsync(string id, ServiceRequest? request, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        var fields = ServiceFields(request, errors);
        RequireVersion(request?.ExpectedVersion, errors);
        return Modify("service.update", id, errors, http, runner, ct, async (c, serviceId, token) =>
        {
            // Service row first, then every doctor offering it (ascending), as in all service/link writers.
            if (await c.LockServiceAsync(serviceId, token) is not { } service)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ServiceNotFound);
            }

            var doctorIds = await DoctorIdsAsync(c, serviceId, token);
            await c.LockDoctorsAsync(doctorIds, token);
            if (service.Version != request!.ExpectedVersion)
            {
                return new ClinicOutcome.Failed(ClinicFailure.VersionMismatch);
            }

            var otherLength = (await c.BookedAsync(doctorIds, serviceId, token))
                .Count(b => b.DurationMinutes != fields.Duration || b.BufferMinutes != fields.Buffer);
            service.Update(fields.Name!, fields.Duration, fields.Buffer, fields.Price);
            c.Audit("service", service.Id, null, "updated", service.Version);
            return new ClinicOutcome.Ok(StatusCodes.Status200OK, new ServiceUpdateResult(ToDto(service, doctorIds), otherLength));
        });
    }

    internal static Task<IResult> SetServiceActiveAsync(string id, VersionRequest? request, bool active, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        RequireVersion(request?.ExpectedVersion, errors);
        return Modify(active ? "service.activate" : "service.deactivate", id, errors, http, runner, ct, async (c, serviceId, token) =>
        {
            if (await c.LockServiceAsync(serviceId, token) is not { } service)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ServiceNotFound);
            }

            var doctorIds = await DoctorIdsAsync(c, serviceId, token);
            await c.LockDoctorsAsync(doctorIds, token);
            if (service.Version != request!.ExpectedVersion)
            {
                return new ClinicOutcome.Failed(ClinicFailure.VersionMismatch);
            }

            if (!active && await c.BookedAsync(doctorIds, serviceId, token) is { Count: > 0 } booked)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ChangeAffectsBookings, booked);
            }

            if (service.IsActive != active)
            {
                if (active)
                {
                    service.Activate();
                }
                else
                {
                    service.Deactivate();
                }

                c.Audit("service", service.Id, null, active ? "activated" : "deactivated", service.Version);
            }

            return new ClinicOutcome.Ok(StatusCodes.Status200OK, ToDto(service, doctorIds));
        });
    }

    // ---------------------------------------------------------------- doctor ↔ service

    /// <summary>Idempotent: assigning an existing link changes nothing (no audit row). Inactive rows stay unbookable.</summary>
    internal static Task<IResult> AssignAsync(string id, string serviceId, HttpContext http, ClinicAdminRunner runner, CancellationToken ct) =>
        Link(id, serviceId, assign: true, http, runner, ct);

    /// <summary>Idempotent: removing a missing link changes nothing. Refused while upcoming bookings use the pair.</summary>
    internal static Task<IResult> UnassignAsync(string id, string serviceId, HttpContext http, ClinicAdminRunner runner, CancellationToken ct) =>
        Link(id, serviceId, assign: false, http, runner, ct);

    private static Task<IResult> Link(string id, string serviceText, bool assign, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        if (!Guid.TryParse(serviceText, out var serviceId))
        {
            return Task.FromResult(Problem(ClinicFailure.ServiceNotFound));
        }

        return Modify(assign ? "doctor_service.assign" : "doctor_service.unassign", id, Errors(), http, runner, ct, async (c, doctorId, token) =>
        {
            if (await c.LockServiceAsync(serviceId, token) is null)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ServiceNotFound);
            }

            await c.LockDoctorsAsync([doctorId], token);
            if (await c.Db.Doctors.SingleOrDefaultAsync(d => d.Id == doctorId, token) is not { } doctor)
            {
                return new ClinicOutcome.Failed(ClinicFailure.DoctorNotFound);
            }

            var link = await c.Db.DoctorServices.SingleOrDefaultAsync(l => l.DoctorId == doctorId && l.ServiceId == serviceId, token);
            if (assign && link is null)
            {
                c.Db.DoctorServices.Add(new DoctorService(doctorId, serviceId));
                c.Audit("doctor_service", serviceId, doctorId, "assigned", null);
            }
            else if (!assign && link is not null)
            {
                if (await c.BookedAsync([doctorId], serviceId, token) is { Count: > 0 } booked)
                {
                    return new ClinicOutcome.Failed(ClinicFailure.ChangeAffectsBookings, booked);
                }

                c.Db.DoctorServices.Remove(link);
                c.Audit("doctor_service", serviceId, doctorId, "unassigned", null);
            }

            var ids = (await ServiceIdsAsync(c, doctorId, token)).ToHashSet();
            if (assign)
            {
                ids.Add(serviceId);
            }
            else
            {
                ids.Remove(serviceId);
            }

            return new ClinicOutcome.Ok(StatusCodes.Status200OK, ToDto(doctor, ids));
        });
    }

    // ---------------------------------------------------------------- working hours

    internal static Task<IResult> AddWorkingHoursAsync(string id, WorkingHoursRequest? request, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        var period = HoursFields(request, errors);
        return Create("working_hours.create", request, errors, http, runner, ct, async (c, token) =>
        {
            if (!Guid.TryParse(id, out var doctorId))
            {
                return new ClinicOutcome.Failed(ClinicFailure.DoctorNotFound);
            }

            await c.LockDoctorsAsync([doctorId], token);
            if (!await c.Db.Doctors.AnyAsync(d => d.Id == doctorId, token))
            {
                return new ClinicOutcome.Failed(ClinicFailure.DoctorNotFound);
            }

            // Adding hours only adds bookable time; ex_doctor_working_hours_no_overlap decides overlaps (23P01 → 409).
            var hours = new DoctorWorkingHours(doctorId, period.Weekday, period.Start, period.End);
            c.Db.DoctorWorkingHours.Add(hours);
            c.Audit("working_hours", hours.Id, doctorId, "created", hours.Version);
            return new ClinicOutcome.Ok(StatusCodes.Status201Created, ToDto(hours));
        });
    }

    internal static Task<IResult> UpdateWorkingHoursAsync(string id, string hoursId, WorkingHoursRequest? request, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        var period = HoursFields(request, errors);
        RequireVersion(request?.ExpectedVersion, errors);
        return ScheduleRow("working_hours.update", id, hoursId, errors, http, runner, ct, async (c, doctorId, rowId, token) =>
        {
            var all = await c.Db.DoctorWorkingHours.Where(h => h.DoctorId == doctorId).ToListAsync(token);
            if (all.SingleOrDefault(h => h.Id == rowId) is not { } hours)
            {
                return new ClinicOutcome.Failed(ClinicFailure.WorkingHoursNotFound);
            }

            if (hours.Version != request!.ExpectedVersion)
            {
                return new ClinicOutcome.Failed(ClinicFailure.VersionMismatch);
            }

            var before = all.Select(ToWindow).ToList();
            var after = all.Where(h => h.Id != rowId).Select(ToWindow).Append(new ScheduleImpact.Window(period.Weekday, period.Start, period.End)).ToList();
            if (await BrokenAsync(c, doctorId, before, after, null, token) is { Count: > 0 } broken)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ChangeAffectsBookings, broken);
            }

            hours.Update(period.Weekday, period.Start, period.End);
            c.Audit("working_hours", hours.Id, doctorId, "updated", hours.Version);
            return new ClinicOutcome.Ok(StatusCodes.Status200OK, ToDto(hours));
        });
    }

    internal static Task<IResult> DeleteWorkingHoursAsync(string id, string hoursId, int? expectedVersion, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        RequireVersion(expectedVersion, errors);
        return ScheduleRow("working_hours.delete", id, hoursId, errors, http, runner, ct, async (c, doctorId, rowId, token) =>
        {
            var all = await c.Db.DoctorWorkingHours.Where(h => h.DoctorId == doctorId).ToListAsync(token);
            if (all.SingleOrDefault(h => h.Id == rowId) is not { } hours)
            {
                return new ClinicOutcome.Failed(ClinicFailure.WorkingHoursNotFound);
            }

            if (hours.Version != expectedVersion)
            {
                return new ClinicOutcome.Failed(ClinicFailure.VersionMismatch);
            }

            var before = all.Select(ToWindow).ToList();
            var after = all.Where(h => h.Id != rowId).Select(ToWindow).ToList();
            if (await BrokenAsync(c, doctorId, before, after, null, token) is { Count: > 0 } broken)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ChangeAffectsBookings, broken);
            }

            c.Db.DoctorWorkingHours.Remove(hours);
            c.Audit("working_hours", hours.Id, doctorId, "deleted", null);
            return new ClinicOutcome.Ok(StatusCodes.Status204NoContent, null);
        });
    }

    // ---------------------------------------------------------------- closures

    internal static Task<IResult> AddClosureAsync(string id, ClosureRequest? request, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        var period = ClosureFields(request, errors);
        return Create("closure.create", request, errors, http, runner, ct, async (c, token) =>
        {
            if (!Guid.TryParse(id, out var doctorId))
            {
                return new ClinicOutcome.Failed(ClinicFailure.DoctorNotFound);
            }

            await c.LockDoctorsAsync([doctorId], token);
            if (!await c.Db.Doctors.AnyAsync(d => d.Id == doctorId, token))
            {
                return new ClinicOutcome.Failed(ClinicFailure.DoctorNotFound);
            }

            var closure = period.Start is { } s
                ? DoctorScheduleException.PartialClosure(doctorId, period.Date, s, period.End!.Value, period.Note)
                : DoctorScheduleException.FullDayClosure(doctorId, period.Date, period.Note);
            return await ApplyClosureAsync(c, doctorId, closure, existing: null, "created", StatusCodes.Status201Created, token);
        });
    }

    internal static Task<IResult> UpdateClosureAsync(string id, string closureId, ClosureRequest? request, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        var period = ClosureFields(request, errors);
        RequireVersion(request?.ExpectedVersion, errors);
        return ScheduleRow("closure.update", id, closureId, errors, http, runner, ct, async (c, doctorId, rowId, token) =>
        {
            if (await c.Db.DoctorScheduleExceptions.SingleOrDefaultAsync(e => e.Id == rowId && e.DoctorId == doctorId, token) is not { } closure)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ClosureNotFound);
            }

            if (closure.Version != request!.ExpectedVersion)
            {
                return new ClinicOutcome.Failed(ClinicFailure.VersionMismatch);
            }

            var proposed = period.Start is { } s
                ? DoctorScheduleException.PartialClosure(doctorId, period.Date, s, period.End!.Value, period.Note)
                : DoctorScheduleException.FullDayClosure(doctorId, period.Date, period.Note);
            return await ApplyClosureAsync(c, doctorId, proposed, closure, "updated", StatusCodes.Status200OK, token);
        });
    }

    internal static Task<IResult> DeleteClosureAsync(string id, string closureId, int? expectedVersion, HttpContext http, ClinicAdminRunner runner, CancellationToken ct)
    {
        var errors = Errors();
        RequireVersion(expectedVersion, errors);
        return ScheduleRow("closure.delete", id, closureId, errors, http, runner, ct, async (c, doctorId, rowId, token) =>
        {
            if (await c.Db.DoctorScheduleExceptions.SingleOrDefaultAsync(e => e.Id == rowId && e.DoctorId == doctorId, token) is not { } closure)
            {
                return new ClinicOutcome.Failed(ClinicFailure.ClosureNotFound);
            }

            if (closure.Version != expectedVersion)
            {
                return new ClinicOutcome.Failed(ClinicFailure.VersionMismatch);
            }

            c.Db.DoctorScheduleExceptions.Remove(closure); // only frees time: no booking can be invalidated
            c.Audit("closure", closure.Id, doctorId, "deleted", null);
            return new ClinicOutcome.Ok(StatusCodes.Status204NoContent, null);
        });
    }

    /// <summary>
    /// Closures of one doctor may not overlap on a date (a full-day closure overlaps everything). All closure writers
    /// hold the doctor's exclusive schedule lock, so this check cannot race. Refuses to cover upcoming bookings.
    /// </summary>
    private static async Task<ClinicOutcome> ApplyClosureAsync(
        ClinicCommandContext c, Guid doctorId, DoctorScheduleException proposed, DoctorScheduleException? existing, string change, int status, CancellationToken token)
    {
        var sameDate = await c.Db.DoctorScheduleExceptions.AsNoTracking()
            .Where(e => e.DoctorId == doctorId && e.LocalDate == proposed.LocalDate && (existing == null || e.Id != existing.Id))
            .ToListAsync(token);
        if (sameDate.Any(e => e.StartLocalTime is null || proposed.StartLocalTime is null
                              || (e.StartLocalTime < proposed.EndLocalTime && proposed.StartLocalTime < e.EndLocalTime)))
        {
            return new ClinicOutcome.Failed(ClinicFailure.ClosureOverlap);
        }

        var windows = (await c.Db.DoctorWorkingHours.AsNoTracking().Where(h => h.DoctorId == doctorId).ToListAsync(token)).Select(ToWindow).ToList();
        var others = await ClosuresAsync(c, doctorId, existing?.Id, token);
        var before = existing is null ? others : [.. others, ToClosure(existing)];
        var after = (IReadOnlyList<ScheduleImpact.Closure>)[.. others, ToClosure(proposed)];
        if (await BrokenAsync(c, doctorId, windows, windows, (before, after), token) is { Count: > 0 } broken)
        {
            return new ClinicOutcome.Failed(ClinicFailure.ChangeAffectsBookings, broken);
        }

        DoctorScheduleException saved;
        if (existing is null)
        {
            c.Db.DoctorScheduleExceptions.Add(proposed);
            saved = proposed;
        }
        else
        {
            existing.Update(proposed.LocalDate, proposed.StartLocalTime, proposed.EndLocalTime, proposed.Reason);
            saved = existing;
        }

        c.Audit("closure", saved.Id, doctorId, change, saved.Version);
        return new ClinicOutcome.Ok(status, ToDto(saved));
    }

    private static async Task<List<BookedInterval>> BrokenAsync(
        ClinicCommandContext c, Guid doctorId, IReadOnlyList<ScheduleImpact.Window> windowsBefore, IReadOnlyList<ScheduleImpact.Window> windowsAfter,
        (IReadOnlyList<ScheduleImpact.Closure> Before, IReadOnlyList<ScheduleImpact.Closure> After)? closures, CancellationToken token)
    {
        var bookings = await c.BookedAsync([doctorId], null, token);
        if (bookings.Count == 0)
        {
            return [];
        }

        var (closuresBefore, closuresAfter) = closures ?? (await ClosuresAsync(c, doctorId, null, token) is var all ? (all, all) : default);
        return ScheduleImpact.Broken(bookings, windowsBefore, closuresBefore, windowsAfter, closuresAfter);
    }

    private static async Task<IReadOnlyList<ScheduleImpact.Closure>> ClosuresAsync(ClinicCommandContext c, Guid doctorId, Guid? except, CancellationToken token)
    {
        var since = DateOnly.FromDateTime(c.NowUtc).AddDays(-2);
        return [.. (await c.Db.DoctorScheduleExceptions.AsNoTracking()
                .Where(e => e.DoctorId == doctorId && e.LocalDate >= since && (except == null || e.Id != except))
                .ToListAsync(token))
            .Select(ToClosure)];
    }

    // ---------------------------------------------------------------- plumbing

    private static Task<IResult> Create<TRequest>(
        string operation, TRequest? request, Dictionary<string, string[]> errors, HttpContext http, ClinicAdminRunner runner, CancellationToken ct,
        Func<ClinicCommandContext, CancellationToken, Task<ClinicOutcome>> body)
    {
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (key.Length == 0)
        {
            return Task.FromResult<IResult>(TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Idempotency-Key required.",
                detail: "Send a unique Idempotency-Key header (16-100 characters: letters, digits, '-' or '_') and reuse it only to retry the same request.",
                extensions: Code("clinic.idempotency_key_required")));
        }

        if (!KeyFormat().IsMatch(key))
        {
            errors["Idempotency-Key"] = ["16-100 characters: letters, digits, '-' or '_'."];
        }

        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(operation + "|" + http.Request.Path + "|" + JsonSerializer.Serialize(request, Json)));
        return Execute(operation, key, fingerprint, errors, http, runner, ct, body);
    }

    private static Task<IResult> Modify(
        string operation, string id, Dictionary<string, string[]> errors, HttpContext http, ClinicAdminRunner runner, CancellationToken ct,
        Func<ClinicCommandContext, Guid, CancellationToken, Task<ClinicOutcome>> body)
    {
        if (!Guid.TryParse(id, out var entityId))
        {
            return Task.FromResult(Problem(operation.StartsWith("service", StringComparison.Ordinal) ? ClinicFailure.ServiceNotFound : ClinicFailure.DoctorNotFound));
        }

        return Execute(operation, null, null, errors, http, runner, ct, (c, token) => body(c, entityId, token));
    }

    private static Task<IResult> ScheduleRow(
        string operation, string id, string rowText, Dictionary<string, string[]> errors, HttpContext http, ClinicAdminRunner runner, CancellationToken ct,
        Func<ClinicCommandContext, Guid, Guid, CancellationToken, Task<ClinicOutcome>> body)
    {
        var notFound = operation.StartsWith("closure", StringComparison.Ordinal) ? ClinicFailure.ClosureNotFound : ClinicFailure.WorkingHoursNotFound;
        if (!Guid.TryParse(rowText, out var rowId))
        {
            return Task.FromResult(Problem(notFound));
        }

        return Modify(operation, id, errors, http, runner, ct, async (c, doctorId, token) =>
        {
            await c.LockDoctorsAsync([doctorId], token);
            return await body(c, doctorId, rowId, token);
        });
    }

    private static async Task<IResult> Execute(
        string operation, string? key, byte[]? fingerprint, Dictionary<string, string[]> errors, HttpContext http, ClinicAdminRunner runner, CancellationToken ct,
        Func<ClinicCommandContext, CancellationToken, Task<ClinicOutcome>> body)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var staffAccountId))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Sign-in required.",
                detail: "Sign in to the admin portal to continue.", extensions: Code("auth.unauthenticated"));
        }

        if (errors.Count > 0)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request.", detail: "One or more fields are invalid.",
                extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { ["code"] = "clinic.invalid_request", ["errors"] = errors });
        }

        // The group policy guaranteed the snapshot; the runner revalidates it inside the command transaction.
        var access = StaffAccessSnapshot.From(http.Items)!;
        switch (await runner.RunAsync(operation, staffAccountId, access.SessionId, key, fingerprint, body, ct))
        {
            case ClinicOutcome.Forbidden:
                // Access was removed while the request was in flight: same audited answer as at the start of a request.
                await http.RequestServices.GetRequiredService<IAccessAudit>().RecordCommittedAsync(
                    new AccessAuditEntry(access.StaffAccountId, access.SessionId, StaffPermissions.ClinicConfigure, AccessAuditActions.Request,
                        null, null, AccessAuditOutcomes.Denied,
                        AccessAuditRoute.Of(http.Request.Method, (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText)),
                    ct);
                return TypedResults.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Access denied.",
                    detail: "Your account does not have access to this resource.", extensions: Code("auth.forbidden"));
            case ClinicOutcome.Ok ok:
                if (ok.Replayed)
                {
                    http.Response.Headers["Idempotent-Replayed"] = "true";
                }

                return ok.Status == StatusCodes.Status204NoContent ? TypedResults.NoContent() : TypedResults.Json(ok.Body, Json, statusCode: ok.Status);
            case ClinicOutcome.Failed failed:
                return Problem(failed.Failure, failed.Affected, access.Has(StaffPermissions.AppointmentsRead));
            default:
                throw new InvalidOperationException("Unknown outcome.");
        }
    }

    /// <summary>
    /// Stable (status, code) per failure (DEC-013). A booking conflict reports how many appointments are affected; only a
    /// caller with <c>appointments.read</c> (EDHR-002A) also gets at most 10 references and the earliest start time.
    /// </summary>
    internal static IResult Problem(ClinicFailure failure, IReadOnlyList<BookedInterval>? affected = null, bool includeAppointments = false)
    {
        var (status, code, title, detail) = failure switch
        {
            ClinicFailure.DoctorNotFound => (404, "clinic.doctor_not_found", "Doctor not found.", "No doctor has this id."),
            ClinicFailure.ServiceNotFound => (404, "clinic.service_not_found", "Service not found.", "No service has this id."),
            ClinicFailure.WorkingHoursNotFound => (404, "clinic.working_hours_not_found", "Working hours not found.", "This doctor has no such working-hours entry."),
            ClinicFailure.ClosureNotFound => (404, "clinic.closure_not_found", "Closure not found.", "This doctor has no such closure."),
            ClinicFailure.VersionMismatch => (412, "clinic.version_mismatch", "Changed meanwhile.", "Someone changed this item after you loaded it. Reload and try again."),
            ClinicFailure.WorkingHoursOverlap => (409, "clinic.working_hours_overlap", "Hours overlap.", "These hours overlap another working period of the same doctor on that weekday."),
            ClinicFailure.ClosureOverlap => (409, "clinic.closure_overlap", "Closure overlaps.", "This closure overlaps another closure of the same doctor on that date."),
            ClinicFailure.ChangeAffectsBookings => (409, "clinic.change_affects_bookings", "Upcoming appointments affected.",
                "This change would invalidate upcoming booked appointments. Cancel or reschedule them first (Appointments), then retry."),
            ClinicFailure.IdempotencyKeyConflict => (409, "clinic.idempotency_key_conflict", "Idempotency key already used.",
                "This Idempotency-Key was used for a different request. Use a new key for a new request."),
            ClinicFailure.TemporarilyUnavailable => (503, "clinic.temporarily_unavailable", "Please try again.", "The change could not be saved because of a temporary conflict."),
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };
        var extensions = Code(code);
        if (affected is { Count: > 0 })
        {
            extensions["affectedAppointments"] = affected.Count;
            if (includeAppointments)
            {
                extensions["references"] = affected.Take(10).Select(a => a.Reference).ToList();
                extensions["earliestStartAtUtc"] = affected.Min(a => a.StartAtUtc);
            }
        }

        return TypedResults.Problem(statusCode: status, title: title, detail: detail, extensions: extensions);
    }

    private static Dictionary<string, object?> Code(string code) => new(StringComparer.Ordinal) { ["code"] = code };

    private static Dictionary<string, string[]> Errors() => new(StringComparer.Ordinal);

    private static void RequireVersion(int? version, Dictionary<string, string[]> errors)
    {
        if (version is not > 0)
        {
            errors["expectedVersion"] = ["expectedVersion (the version you last loaded) is required."];
        }
    }

    private static string? Name(string? value, int max, Dictionary<string, string[]> errors)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > max)
        {
            errors["name"] = [$"A name of 1-{max} characters is required."];
            return null;
        }

        return trimmed;
    }

    private static (string? Name, int Duration, int Buffer, decimal? Price) ServiceFields(ServiceRequest? r, Dictionary<string, string[]> errors)
    {
        var name = Name(r?.Name, Service.NameMaxLength, errors);
        if (r?.DurationMinutes is not (> 0 and <= DurationMaxMinutes))
        {
            errors["durationMinutes"] = [$"Duration must be 1-{DurationMaxMinutes} minutes."];
        }

        if (r?.BufferMinutes is not (>= 0 and <= BufferMaxMinutes))
        {
            errors["bufferMinutes"] = [$"Buffer must be 0-{BufferMaxMinutes} minutes."];
        }

        if (r?.Price is { } p && (p < 0 || p > PriceMax || decimal.Round(p, 2) != p))
        {
            errors["price"] = ["Price must be empty or a non-negative amount with at most 2 decimals."];
        }

        return (name, r?.DurationMinutes ?? 0, r?.BufferMinutes ?? 0, r?.Price);
    }

    private static (DayOfWeek Weekday, TimeOnly Start, TimeOnly End) HoursFields(WorkingHoursRequest? r, Dictionary<string, string[]> errors)
    {
        if (r?.Weekday is not (>= 0 and <= 6))
        {
            errors["weekday"] = ["weekday must be 0 (Sunday) to 6 (Saturday)."];
        }

        var start = Time(r?.Start, "start", errors);
        var end = Time(r?.End, "end", errors);
        if (start is { } s && end is { } e && s >= e)
        {
            errors["end"] = ["end must be after start (periods cannot cross midnight)."];
        }

        return ((DayOfWeek)(r?.Weekday ?? 0), start ?? default, end ?? default);
    }

    private static (DateOnly Date, TimeOnly? Start, TimeOnly? End, string? Note) ClosureFields(ClosureRequest? r, Dictionary<string, string[]> errors)
    {
        var date = default(DateOnly);
        if (!DateOnly.TryParseExact(r?.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) || date < FirstDate || date > LastDate)
        {
            errors["date"] = [$"date must be a clinic-local date (yyyy-MM-dd) between {FirstDate:yyyy-MM-dd} and {LastDate:yyyy-MM-dd}."];
        }

        TimeOnly? start = null, end = null;
        if (r?.Start is not null || r?.End is not null)
        {
            start = Time(r?.Start, "start", errors);
            end = Time(r?.End, "end", errors);
            if (start is { } s && end is { } e && s >= e)
            {
                errors["end"] = ["end must be after start."];
            }
        }

        var note = string.IsNullOrWhiteSpace(r?.Note) ? null : r.Note.Trim();
        if (note is { Length: > DoctorScheduleException.ReasonMaxLength })
        {
            errors["note"] = [$"The note must be at most {DoctorScheduleException.ReasonMaxLength} characters."];
        }

        return (date, start, end, note);
    }

    private static TimeOnly? Time(string? value, string name, Dictionary<string, string[]> errors)
    {
        if (TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return time;
        }

        errors[name] = [$"{name} must be a clinic-local time HH:mm (00:00-23:59)."];
        return null;
    }

    private static async Task<Doctor?> LoadDoctorAsync(ClinicCommandContext c, Guid doctorId, int expectedVersion, CancellationToken token) =>
        await c.Db.Doctors.SingleOrDefaultAsync(d => d.Id == doctorId, token) is { } doctor && doctor.Version == expectedVersion ? doctor : null;

    private static async Task<ClinicOutcome> DoctorFailureAsync(ClinicCommandContext c, Guid doctorId, CancellationToken token) =>
        new ClinicOutcome.Failed(await c.Db.Doctors.AnyAsync(d => d.Id == doctorId, token) ? ClinicFailure.VersionMismatch : ClinicFailure.DoctorNotFound);

    private static Task<List<Guid>> ServiceIdsAsync(ClinicCommandContext c, Guid doctorId, CancellationToken token) =>
        c.Db.DoctorServices.Where(l => l.DoctorId == doctorId).Select(l => l.ServiceId).ToListAsync(token);

    private static Task<List<Guid>> DoctorIdsAsync(ClinicCommandContext c, Guid serviceId, CancellationToken token) =>
        c.Db.DoctorServices.Where(l => l.ServiceId == serviceId).Select(l => l.DoctorId).ToListAsync(token);

    private static AdminDoctorDto ToDto(Doctor d, IEnumerable<Guid> serviceIds) => new(d.Id, d.Name, d.IsActive, d.Version, [.. serviceIds.Order()]);

    private static AdminServiceDto ToDto(Service s, IEnumerable<Guid> doctorIds) =>
        new(s.Id, s.Name, s.DurationMinutes, s.BufferMinutes, s.Price, s.IsActive, s.Version, [.. doctorIds.Order()]);

    private static AdminWorkingHoursDto ToDto(DoctorWorkingHours h) =>
        new(h.Id, (int)h.Weekday, h.StartLocalTime.ToString("HH:mm", CultureInfo.InvariantCulture), h.EndLocalTime.ToString("HH:mm", CultureInfo.InvariantCulture), h.Version);

    private static AdminClosureDto ToDto(DoctorScheduleException e) =>
        new(e.Id, e.LocalDate, e.StartLocalTime?.ToString("HH:mm", CultureInfo.InvariantCulture), e.EndLocalTime?.ToString("HH:mm", CultureInfo.InvariantCulture), e.Reason, e.Version);

    private static ScheduleImpact.Window ToWindow(DoctorWorkingHours h) => new(h.Weekday, h.StartLocalTime, h.EndLocalTime);

    private static ScheduleImpact.Closure ToClosure(DoctorScheduleException e) => new(e.LocalDate, e.StartLocalTime, e.EndLocalTime);

    [GeneratedRegex("^[A-Za-z0-9_-]{16,100}$")]
    private static partial Regex KeyFormat();
}
