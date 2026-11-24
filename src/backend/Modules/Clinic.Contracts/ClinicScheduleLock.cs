namespace DentalClinic.Modules.Clinic.Contracts;

/// <summary>
/// Synchronization contract between Clinic schedule data and Booking validation (MVP-004).
/// </summary>
/// <remarks>
/// <para>Booking validates a requested slot against the doctor's working hours, closures, service eligibility and
/// duration/buffer, then writes the occupancy in its own transaction. To make that validation stay true until the
/// booking commits, both sides use one PostgreSQL transaction-scoped advisory lock per doctor, keyed by
/// <see cref="KeyFor"/> and hashed with <c>hashtextextended(key, 0)</c>:</para>
/// <list type="bullet">
/// <item><b>Booking</b> takes it in <b>shared</b> mode (<c>pg_advisory_xact_lock_shared</c>) inside each commit attempt,
///   before reading the schedule, and holds it until commit. Bookings of the same doctor do not block each other.</item>
/// <item><b>Any writer</b> of data that changes what can be booked for a doctor (working hours, closures/exceptions,
///   doctor activation, doctor-service links, and service duration/buffer/activation for every doctor offering the
///   service) MUST take it in <b>exclusive</b> mode (<c>pg_advisory_xact_lock</c>) in the same transaction as the change,
///   before writing. It then waits for in-flight bookings to commit, and bookings that start later read the new
///   data.</item>
/// </list>
/// <para>There are no Clinic write APIs yet (DEC-007); owner provisioning scripts that change live schedules should
/// follow the same rule (see src/backend/Modules/Clinic/README.md). The calendar exclusion constraint remains the
/// final protection against overlapping occupancy.</para>
/// </remarks>
public static class ClinicScheduleLock
{
    /// <summary>Advisory-lock key text for one doctor's bookable schedule.</summary>
    public static string KeyFor(Guid doctorId) => $"clinic.doctor_schedule:{doctorId:D}";
}
