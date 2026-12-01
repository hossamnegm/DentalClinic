using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace DentalClinic.Modules.Patients.Identity;

/// <summary>
/// The per-phone transaction advisory lock <c>patients.channel:{phone}</c>. Every path that chooses, creates, grants or
/// revokes by phone takes it BEFORE reading, and reads its grant/proof timestamps AFTER it, so a grant dated at or
/// before a proof is always committed before that proof is.
/// <para>Lock order: staff account → booking policy → idempotency key → doctor schedule → phone lock(s) in ordinal order
/// → patient row → grant row → review-case key (<see cref="ReviewQueue"/>). The database grant trigger takes the same
/// lock, so no writer can skip it.</para>
/// </summary>
internal static class PatientChannelLock
{
    public const string Prefix = "patients.channel:";

    public static Task AcquireAsync(PatientsDbContext db, string phoneE164, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({Prefix + phoneE164}, 0))", cancellationToken);

    public static async Task AcquireAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string phoneE164, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, transaction);
        command.Parameters.AddWithValue("key", Prefix + phoneE164);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
