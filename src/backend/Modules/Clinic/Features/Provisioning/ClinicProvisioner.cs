using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DentalClinic.Modules.Booking.Contracts;
using DentalClinic.Modules.Clinic.Domain;
using DentalClinic.Modules.Clinic.Features.Admin;
using DentalClinic.Modules.Clinic.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using DentalClinic.Modules.IdentityAccess.Contracts;
using Microsoft.EntityFrameworkCore.Storage;

namespace DentalClinic.Modules.Clinic.Features.Provisioning;

/// <summary>Explicit operator decisions for rows that exist without a provisioning key: reuse them (ids kept) instead of creating new ones.</summary>
internal sealed record ProvisioningOptions(Guid? AdoptDoctorId, IReadOnlyDictionary<string, Guid> AdoptServiceIds)
{
    public static readonly ProvisioningOptions None = new(null, new Dictionary<string, Guid>(StringComparer.Ordinal));
}

/// <summary>
/// What provisioning would change, computed from the database and <see cref="ApprovedClinicProfile"/>.
/// <see cref="Changes"/> is deterministic (no generated ids) and is the input of <see cref="Fingerprint"/>; an apply
/// only commits when its own, locked re-computation has the same fingerprint as the previewed one.
/// </summary>
internal sealed class ProvisioningPlan
{
    public List<string> Changes { get; } = [];

    /// <summary>Anything that cannot be mapped unequivocally or differs from the approved values. Nothing is applied while any remain.</summary>
    public List<string> Conflicts { get; } = [];

    /// <summary>Information only: unrelated rows left unchanged, policy values, closures.</summary>
    public List<string> Notes { get; } = [];

    public BookingPolicyView? Policy { get; set; }

    internal Doctor? Doctor { get; set; }

    internal bool CreateDoctor { get; set; }

    internal bool AdoptDoctor { get; set; }

    internal List<(ServiceSpec Spec, Service? Existing, bool Adopt)> Services { get; } = [];

    internal List<ServiceSpec> LinksToAdd { get; } = [];

    internal List<WorkingHoursSpec> HoursToAdd { get; } = [];

    public bool IsEmpty => Changes.Count == 0;

    public string Fingerprint => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Changes))))[..16];
}

internal enum ProvisioningStatus
{
    /// <summary>The actor is not an active account with clinic.configure; nothing was written.</summary>
    ActorNotAuthorized,

    /// <summary>The plan was committed in one transaction.</summary>
    Applied,

    /// <summary>The database already matches the approved profile; nothing was written.</summary>
    NothingToDo,

    /// <summary>Conflicts were found under the locks; nothing was written.</summary>
    Refused,

    /// <summary>The locked re-computation differs from the previewed plan (someone changed the data meanwhile); nothing was written.</summary>
    PlanChanged,

    /// <summary>A lock could not be obtained in time or the transaction kept deadlocking; nothing was written.</summary>
    Busy,
}

internal sealed record ProvisioningResult(ProvisioningStatus Status, ProvisioningPlan? Plan);

/// <summary>
/// Owner-run provisioning of the approved bookable clinic data (MVP-013). Additive only: it creates the doctor, the
/// services, the doctor-service links and the weekly working hours that are missing, and links explicitly adopted
/// rows to their provisioning key. It never deletes, deactivates, shortens or re-times anything, never edits existing
/// values (differences are conflicts to resolve in the admin UI) and never touches Booking data or the booking policy.
/// <para>
/// Apply runs in ONE transaction with the DEC-020 lock order: the <c>clinic.provisioning</c> advisory lock (serializes
/// concurrent provisioning runs; nobody else takes it) → the existing managed service rows <c>FOR UPDATE</c>
/// (ascending id) → the doctor's exclusive schedule lock → re-plan on fresh data → fingerprint check → writes and
/// <c>configuration_audit</c> rows → commit. Because it only adds bookable time and services, no existing appointment
/// can stop fitting; in-flight bookings finish first (they hold the shared schedule lock) and later ones see the change.
/// </para>
/// </summary>
internal sealed partial class ClinicProvisioner(IServiceScopeFactory scopes, IClinicAdminObserver observer, TimeProvider clock, ILogger<ClinicProvisioner> logger)
{
    public const string Operation = "clinic.provision";
    internal const string LockKey = "clinic.provisioning";

    public async Task<ProvisioningPlan> PreviewAsync(ProvisioningOptions options, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var policy = await scope.ServiceProvider.GetRequiredService<IBookingPolicyReader>().GetAsync(cancellationToken);
        return await PlanAsync(db, options, policy, cancellationToken);
    }

    public async Task<ProvisioningResult> ApplyAsync(ProvisioningOptions options, Guid actorStaffId, string expectedFingerprint, CancellationToken cancellationToken)
    {
        ProvisioningResult? result = null;
        ClinicOutcome outcome;
        try
        {
            outcome = await ClinicAdminRunner.RetryAsync(
                async _ =>
                {
                    result = await AttemptAsync(options, actorStaffId, expectedFingerprint, cancellationToken);
                    return new ClinicOutcome.Ok(0, null);
                },
                delay => Task.Delay(delay, cancellationToken));
        }
        catch (Exception ex) when (ClinicAdminRunner.FindPostgres(ex) is { SqlState: PostgresErrorCodes.LockNotAvailable })
        {
            return new ProvisioningResult(ProvisioningStatus.Busy, null);
        }

        // 23P01 cannot happen while the doctor's exclusive lock is held (every hours writer takes it); map it safely anyway.
        return outcome is ClinicOutcome.Failed failed
            ? new ProvisioningResult(failed.Failure == ClinicFailure.WorkingHoursOverlap ? ProvisioningStatus.PlanChanged : ProvisioningStatus.Busy, null)
            : result!;
    }

    private async Task<ProvisioningResult> AttemptAsync(ProvisioningOptions options, Guid actorStaffId, string expectedFingerprint, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinicDbContext>();
        var policy = await scope.ServiceProvider.GetRequiredService<IBookingPolicyReader>().GetAsync(cancellationToken);
        var context = new ClinicCommandContext(db, scope.ServiceProvider.GetRequiredService<IFutureAppointmentReader>(), actorStaffId, clock.GetUtcNow().UtcDateTime);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '15s'", cancellationToken);

        // EDHR-002A: the actor's CURRENT access, in this transaction and before any business lock. A concurrent disable or
        // role revocation either committed already (refused) or waits for this commit.
        if (!await scope.ServiceProvider.GetRequiredService<IStaffAccessGuard>()
                .RevalidateActorAsync(actorStaffId, StaffPermissions.ClinicConfigure, transaction.GetDbTransaction(), cancellationToken))
        {
            return new ProvisioningResult(ProvisioningStatus.ActorNotAuthorized, null);
        }

        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({LockKey}, 0))", cancellationToken);

        // Lock order (DEC-020): service rows → doctor schedule lock. Only another provisioning run can add keys, and it
        // is serialized by the lock above, so these id sets cannot grow before planning.
        var doctorKey = ApprovedClinicProfile.Doctor.Key;
        var serviceKeys = ApprovedClinicProfile.Services.Select(s => s.Key).ToList();
        var serviceIds = await db.Services.AsNoTracking().Where(s => s.ProvisioningKey != null && serviceKeys.Contains(s.ProvisioningKey))
            .Select(s => s.Id).ToListAsync(cancellationToken);
        foreach (var id in serviceIds.Concat(options.AdoptServiceIds.Values).Distinct().OrderBy(id => id.ToString("D"), StringComparer.Ordinal))
        {
            await context.LockServiceAsync(id, cancellationToken);
        }

        var doctorIds = await db.Doctors.AsNoTracking().Where(d => d.ProvisioningKey == doctorKey).Select(d => d.Id).ToListAsync(cancellationToken);
        if (options.AdoptDoctorId is { } adoptDoctor)
        {
            doctorIds.Add(adoptDoctor);
        }

        await context.LockDoctorsAsync(doctorIds, cancellationToken);

        var plan = await PlanAsync(db, options, policy, cancellationToken);
        if (plan.Conflicts.Count > 0)
        {
            return new ProvisioningResult(ProvisioningStatus.Refused, plan);
        }

        if (plan.IsEmpty)
        {
            return new ProvisioningResult(ProvisioningStatus.NothingToDo, plan); // rolled back: nothing staged
        }

        if (!string.Equals(plan.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
        {
            return new ProvisioningResult(ProvisioningStatus.PlanChanged, plan);
        }

        await StageAsync(context, plan, cancellationToken);
        await observer.BeforeCommitAsync(Operation, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        LogApplied(logger, plan.Changes.Count, plan.Fingerprint);
        return new ProvisioningResult(ProvisioningStatus.Applied, plan);
    }

    private static async Task StageAsync(ClinicCommandContext c, ProvisioningPlan plan, CancellationToken cancellationToken)
    {
        var spec = ApprovedClinicProfile.Doctor;
        Doctor doctor;
        if (plan.CreateDoctor)
        {
            doctor = new Doctor(spec.Name, spec.Key);
            c.Db.Doctors.Add(doctor);
            c.Audit("doctor", doctor.Id, doctor.Id, "created", doctor.Version);
            await c.LockDoctorsAsync([doctor.Id], cancellationToken); // not visible to anyone yet; taken for uniformity
        }
        else
        {
            doctor = plan.Doctor!;
            if (plan.AdoptDoctor)
            {
                doctor.AdoptProvisioningKey(spec.Key);
                c.Audit("doctor", doctor.Id, doctor.Id, "updated", doctor.Version);
            }
        }

        var services = new Dictionary<string, Service>(StringComparer.Ordinal);
        foreach (var (serviceSpec, existing, adopt) in plan.Services)
        {
            if (existing is null)
            {
                var created = new Service(serviceSpec.Name, serviceSpec.DurationMinutes, serviceSpec.BufferMinutes, price: null, provisioningKey: serviceSpec.Key);
                c.Db.Services.Add(created);
                c.Audit("service", created.Id, null, "created", created.Version);
                services[serviceSpec.Key] = created;
            }
            else
            {
                if (adopt)
                {
                    existing.AdoptProvisioningKey(serviceSpec.Key);
                    c.Audit("service", existing.Id, null, "updated", existing.Version);
                }

                services[serviceSpec.Key] = existing;
            }
        }

        foreach (var link in plan.LinksToAdd)
        {
            var service = services[link.Key];
            c.Db.DoctorServices.Add(new DoctorService(doctor.Id, service.Id));
            c.Audit("doctor_service", service.Id, doctor.Id, "assigned", null);
        }

        foreach (var window in plan.HoursToAdd)
        {
            var hours = new DoctorWorkingHours(doctor.Id, window.Weekday, window.Start, window.End);
            c.Db.DoctorWorkingHours.Add(hours);
            c.Audit("working_hours", hours.Id, doctor.Id, "created", hours.Version);
        }
    }

    /// <summary>Compares the database with the approved profile. Read-only; inside an apply it runs after the locks.</summary>
    internal static async Task<ProvisioningPlan> PlanAsync(ClinicDbContext db, ProvisioningOptions options, BookingPolicyView? policy, CancellationToken cancellationToken)
    {
        var plan = new ProvisioningPlan { Policy = policy };
        CheckPolicy(plan, policy);

        var doctors = await db.Doctors.OrderBy(d => d.Id).ToListAsync(cancellationToken);
        var doctor = PlanDoctor(plan, doctors, options.AdoptDoctorId);
        var doctorLabel = doctor is null ? $"{ApprovedClinicProfile.Doctor.Key} (new)" : $"{ApprovedClinicProfile.Doctor.Key} ({doctor.Id})";

        var services = await db.Services.OrderBy(s => s.Id).ToListAsync(cancellationToken);
        PlanServices(plan, services, options.AdoptServiceIds);

        var linked = doctor is null
            ? []
            : (await db.DoctorServices.Where(l => l.DoctorId == doctor.Id).Select(l => l.ServiceId).ToListAsync(cancellationToken)).ToHashSet();
        foreach (var (spec, existing, _) in plan.Services)
        {
            if (existing is null || !linked.Contains(existing.Id))
            {
                plan.LinksToAdd.Add(spec);
                plan.Changes.Add($"assign {Label(spec.Key, existing?.Id)} to {doctorLabel}");
            }
        }

        var managedIds = plan.Services.Where(s => s.Existing is not null).Select(s => s.Existing!.Id).ToHashSet();
        if (linked.Where(id => !managedIds.Contains(id)).Order().ToList() is { Count: > 0 } extraLinks)
        {
            plan.Notes.Add($"The doctor also offers {extraLinks.Count} service(s) outside the approved catalog; left unchanged: {string.Join(", ", extraLinks)}.");
        }

        await PlanHoursAsync(db, plan, doctor, doctorLabel, cancellationToken);

        if (doctors.Where(d => d.IsActive && d.Id != doctor?.Id).Select(d => d.Id).ToList() is { Count: > 0 } otherDoctors)
        {
            plan.Notes.Add($"{otherDoctors.Count} other active doctor(s) are not in the approved profile; left unchanged: {string.Join(", ", otherDoctors)}.");
        }

        if (services.Where(s => s.IsActive && !managedIds.Contains(s.Id)).Select(s => s.Id).ToList() is { Count: > 0 } otherServices)
        {
            plan.Notes.Add($"{otherServices.Count} other active service(s) are not in the approved catalog; left unchanged: {string.Join(", ", otherServices)}.");
        }

        return plan;
    }

    private static void CheckPolicy(ProvisioningPlan plan, BookingPolicyView? policy)
    {
        if (policy is null)
        {
            plan.Conflicts.Add("The booking policy (booking.booking_policy) is missing or invalid, or the database cannot be reached. " +
                               "Apply every migration first (runbook step 1). This command never writes the policy.");
            return;
        }

        if (!string.Equals(policy.TimeZoneId, ApprovedClinicProfile.TimeZoneId, StringComparison.Ordinal))
        {
            plan.Conflicts.Add($"The booking policy time zone is '{policy.TimeZoneId}', but the approved working hours are {ApprovedClinicProfile.TimeZoneId} wall-clock times. " +
                               "Resolve the zone with the owner first; this command never changes it.");
        }

        if (policy.SlotIncrementMinutes != ApprovedClinicProfile.SlotIncrementMinutes || policy.MinimumLeadTimeMinutes != ApprovedClinicProfile.MinimumLeadTimeMinutes
            || policy.MaximumDaysAhead != ApprovedClinicProfile.MaximumDaysAhead)
        {
            plan.Notes.Add($"The booking policy differs from the approved {ApprovedClinicProfile.SlotIncrementMinutes}/{ApprovedClinicProfile.MinimumLeadTimeMinutes}/{ApprovedClinicProfile.MaximumDaysAhead} " +
                           $"(grid/notice/horizon): {policy.SlotIncrementMinutes}/{policy.MinimumLeadTimeMinutes}/{policy.MaximumDaysAhead}, version {policy.Version}. " +
                           "It is left unchanged; edit it in Booking settings if that was not intended.");
        }
    }

    private static Doctor? PlanDoctor(ProvisioningPlan plan, List<Doctor> doctors, Guid? adoptId)
    {
        var spec = ApprovedClinicProfile.Doctor;
        var keyed = doctors.SingleOrDefault(d => d.ProvisioningKey == spec.Key);
        Doctor? doctor = null;
        if (adoptId is { } id)
        {
            if (keyed is not null && keyed.Id != id)
            {
                plan.Conflicts.Add($"--adopt-doctor {id}: {spec.Key} is already linked to doctor {keyed.Id}. Remove --adopt-doctor.");
            }
            else if (keyed is not null)
            {
                doctor = keyed;
                plan.Notes.Add($"Doctor {id} is already linked to {spec.Key}; --adopt-doctor is not needed.");
            }
            else if (doctors.SingleOrDefault(d => d.Id == id) is not { } row)
            {
                plan.Conflicts.Add($"--adopt-doctor {id}: no doctor has this id.");
            }
            else if (row.ProvisioningKey is not null)
            {
                plan.Conflicts.Add($"--adopt-doctor {id}: this doctor is already linked to '{row.ProvisioningKey}'.");
            }
            else
            {
                doctor = row;
                plan.AdoptDoctor = true;
                plan.Changes.Add($"adopt doctor {row.Id} as {spec.Key} (id, appointments and history kept)");
            }
        }
        else if (keyed is not null)
        {
            doctor = keyed;
        }
        else if (doctors.Where(d => d.ProvisioningKey is null && SameName(d.Name, spec.Name)).ToList() is { Count: > 0 } sameName)
        {
            // Active or not: a deactivated row keeps its id and historical appointments, so it is never silently recreated.
            plan.Conflicts.Add($"A doctor named \"{spec.Name}\" already exists without a provisioning key: {Describe(sameName)}. Nothing is created while it exists. " +
                               "Reuse it with --adopt-doctor <id> (its id, appointments and history are kept; an inactive doctor must first be reactivated in the admin UI), " +
                               "or rename it in the admin UI if it is a different, retired record.");
        }
        else
        {
            plan.CreateDoctor = true;
            plan.Changes.Add($"create doctor {spec.Key} \"{spec.Name}\" (active)");
        }

        if (doctor is not null)
        {
            plan.Doctor = doctor;
            if (doctors.Where(d => d.Id != doctor.Id && SameName(d.Name, spec.Name)).ToList() is { Count: > 0 } duplicates)
            {
                plan.Conflicts.Add($"Other doctor rows also carry the approved name \"{spec.Name}\" next to {doctor.Id} ({spec.Key}): {Describe(duplicates)}. " +
                                   "Rename them in the admin UI so the approved identity is unambiguous; this command never merges, deactivates or edits them.");
            }

            if (!SameName(doctor.Name, spec.Name))
            {
                plan.Conflicts.Add($"Doctor {doctor.Id} ({spec.Key}) is named \"{doctor.Name}\", approved: \"{spec.Name}\". " +
                                   "Rename it in the admin UI or correct docs/CLINIC_PROFILE.md; this command never edits existing values.");
            }

            if (!doctor.IsActive)
            {
                plan.Conflicts.Add($"Doctor {doctor.Id} ({spec.Key}) is inactive. Activate it in the admin UI (Doctors) if that is intended, then rerun.");
            }
        }

        return doctor;
    }

    private static void PlanServices(ProvisioningPlan plan, List<Service> services, IReadOnlyDictionary<string, Guid> adoptions)
    {
        foreach (var duplicate in adoptions.GroupBy(a => a.Value).Where(g => g.Count() > 1))
        {
            plan.Conflicts.Add($"--adopt-service: service {duplicate.Key} is named for more than one key ({string.Join(", ", duplicate.Select(a => a.Key))}).");
        }

        foreach (var spec in ApprovedClinicProfile.Services)
        {
            var keyed = services.SingleOrDefault(s => s.ProvisioningKey == spec.Key);
            Service? existing = null;
            var adopt = false;
            if (adoptions.TryGetValue(spec.Key, out var id))
            {
                if (keyed is not null && keyed.Id != id)
                {
                    plan.Conflicts.Add($"--adopt-service {spec.Key}={id}: {spec.Key} is already linked to service {keyed.Id}. Remove this option.");
                    continue;
                }

                if (keyed is not null)
                {
                    existing = keyed;
                    plan.Notes.Add($"Service {id} is already linked to {spec.Key}; its --adopt-service option is not needed.");
                }
                else if (services.SingleOrDefault(s => s.Id == id) is not { } row)
                {
                    plan.Conflicts.Add($"--adopt-service {spec.Key}={id}: no service has this id.");
                    continue;
                }
                else if (row.ProvisioningKey is not null)
                {
                    plan.Conflicts.Add($"--adopt-service {spec.Key}={id}: this service is already linked to '{row.ProvisioningKey}'.");
                    continue;
                }
                else
                {
                    existing = row;
                    adopt = true;
                    plan.Changes.Add($"adopt service {row.Id} as {spec.Key} (id, appointments and history kept)");
                }
            }
            else if (keyed is not null)
            {
                existing = keyed;
            }
            else if (services.Where(s => s.ProvisioningKey is null && SameName(s.Name, spec.Name)).ToList() is { Count: > 0 } sameName)
            {
                plan.Conflicts.Add($"A service named \"{spec.Name}\" already exists without a provisioning key: {Describe(sameName)}. Nothing is created while it exists. " +
                                   $"Reuse it with --adopt-service {spec.Key}=<id> (its id and appointments are kept; an inactive service must first be reactivated in the admin UI), " +
                                   "or rename it in the admin UI if it is a different, retired record.");
                continue;
            }
            else
            {
                plan.Changes.Add($"create service {spec.Key} \"{spec.Name}\" {spec.DurationMinutes} min + {spec.BufferMinutes} min buffer, price NULL (active)");
            }

            if (existing is not null)
            {
                if (services.Where(s => s.Id != existing.Id && SameName(s.Name, spec.Name)).ToList() is { Count: > 0 } duplicates)
                {
                    plan.Conflicts.Add($"Other service rows also carry the approved name \"{spec.Name}\" next to {existing.Id} ({spec.Key}): {Describe(duplicates)}. " +
                                       "Rename them in the admin UI so the approved identity is unambiguous; this command never merges, deactivates or edits them.");
                }

                CheckService(plan, spec, existing);
            }

            plan.Services.Add((spec, existing, adopt));
        }
    }

    private static void CheckService(ProvisioningPlan plan, ServiceSpec spec, Service existing)
    {
        var differences = new List<string>();
        if (!SameName(existing.Name, spec.Name))
        {
            differences.Add($"name \"{existing.Name}\" (approved \"{spec.Name}\")");
        }

        if (existing.DurationMinutes != spec.DurationMinutes)
        {
            differences.Add($"duration {existing.DurationMinutes} min (approved {spec.DurationMinutes})");
        }

        if (existing.BufferMinutes != spec.BufferMinutes)
        {
            differences.Add($"buffer {existing.BufferMinutes} min (approved {spec.BufferMinutes})");
        }

        if (existing.Price is not null)
        {
            differences.Add("a stored price (approved: none, NULL)");
        }

        if (!existing.IsActive)
        {
            differences.Add("inactive");
        }

        if (differences.Count > 0)
        {
            plan.Conflicts.Add($"Service {existing.Id} ({spec.Key}) differs from the approved catalog: {string.Join("; ", differences)}. " +
                               "Edit or activate it in the admin UI (it checks upcoming appointments) or correct docs/CLINIC_PROFILE.md; this command never edits existing values.");
        }
    }

    private static async Task PlanHoursAsync(ClinicDbContext db, ProvisioningPlan plan, Doctor? doctor, string doctorLabel, CancellationToken cancellationToken)
    {
        var existing = doctor is null
            ? []
            : await db.DoctorWorkingHours.AsNoTracking().Where(h => h.DoctorId == doctor.Id).OrderBy(h => h.Weekday).ThenBy(h => h.StartLocalTime).ToListAsync(cancellationToken);
        foreach (var window in ApprovedClinicProfile.WorkingHours)
        {
            if (!existing.Any(h => h.Weekday == window.Weekday && h.StartLocalTime == window.Start && h.EndLocalTime == window.End))
            {
                plan.HoursToAdd.Add(window);
                plan.Changes.Add($"add working hours {window.Weekday} {Time(window.Start)}-{Time(window.End)} to {doctorLabel}");
            }
        }

        foreach (var extra in existing.Where(h => !ApprovedClinicProfile.WorkingHours.Any(w => w.Weekday == h.Weekday && w.Start == h.StartLocalTime && w.End == h.EndLocalTime)))
        {
            plan.Conflicts.Add($"Doctor {doctor!.Id} has working hours {extra.Weekday} {Time(extra.StartLocalTime)}-{Time(extra.EndLocalTime)} (id {extra.Id}) outside the approved schedule. " +
                               "Change or delete them in the admin UI (Schedule; it refuses changes that would invalidate booked appointments), then rerun.");
        }

        if (doctor is not null && await db.DoctorScheduleExceptions.CountAsync(e => e.DoctorId == doctor.Id, cancellationToken) is > 0 and var closures)
        {
            plan.Notes.Add($"{closures} closure(s) of this doctor are kept as they are (closures and calendar blocks are how an ad-hoc break is added).");
        }
    }

    /// <summary>Last start and starts per day of each approved service inside one approved window on the policy grid (occupancy must end by closing).</summary>
    internal static IEnumerable<string> FitSummary(int slotIncrementMinutes)
    {
        foreach (var spec in ApprovedClinicProfile.Services)
        {
            var window = ApprovedClinicProfile.WorkingHours[0];
            var windowMinutes = (int)(window.End - window.Start).TotalMinutes;
            var occupied = spec.DurationMinutes + spec.BufferMinutes;
            var starts = occupied > windowMinutes ? 0 : ((windowMinutes - occupied) / slotIncrementMinutes) + 1;
            var last = window.Start.AddMinutes((starts - 1) * slotIncrementMinutes);
            yield return starts == 0
                ? $"{spec.Number}. {spec.Name}: {spec.DurationMinutes} + {spec.BufferMinutes} min does not fit {Time(window.Start)}-{Time(window.End)}"
                : $"{spec.Number}. {spec.Name}: {spec.DurationMinutes} + {spec.BufferMinutes} min -> starts {Time(window.Start)}-{Time(last)} every {slotIncrementMinutes} min ({starts} a day), last one ends {Time(last.AddMinutes(occupied))}";
        }
    }

    /// <summary>Exact name equality after Unicode normalization (NFC). Never fuzzy: used to detect, not to adopt.</summary>
    private static bool SameName(string a, string b) => string.Equals(a.Trim().Normalize(), b.Trim().Normalize(), StringComparison.Ordinal);

    private static string Describe(IEnumerable<Doctor> rows) => string.Join(", ", rows.Select(d => $"{d.Id} ({(d.IsActive ? "active" : "inactive")})"));

    private static string Describe(IEnumerable<Service> rows) => string.Join(", ", rows.Select(s => $"{s.Id} ({(s.IsActive ? "active" : "inactive")})"));

    private static string Label(string key, Guid? id) => id is null ? $"{key} (new)" : $"{key} ({id})";

    private static string Time(TimeOnly t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    [LoggerMessage(Level = LogLevel.Information, Message = "Clinic provisioning applied {Changes} change(s), plan {Fingerprint}.")]
    private static partial void LogApplied(ILogger logger, int changes, string fingerprint);
}
