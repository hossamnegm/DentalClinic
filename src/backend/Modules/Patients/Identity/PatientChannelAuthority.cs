using System.Data.Common;
using DentalClinic.Modules.Patients.Contracts;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Modules.Patients.Identity;

/// <summary>
/// Patients' implementation of <see cref="IPatientChannelAuthority"/>: a proof of phone P created at t may act on record
/// R only through a grant (P, R) with <c>granted_at &lt;= t</c> that is not revoked now. Inside a caller transaction the
/// grant row is share-locked, so a revocation waits for that commit (and a revocation committed first is seen).
/// A <c>legacy</c> management proof is additionally limited to the patient it recorded: one that recorded none never
/// gains access, even though the backfilled grants are dated at record creation.
/// </summary>
internal sealed class PatientChannelAuthority(IServiceProvider services) : IPatientChannelAuthority
{
    private const string BookingSql =
        "SELECT g.id FROM patients.verification_proofs p " +
        "JOIN patients.otp_challenges c ON c.id = p.challenge_id " +
        "JOIN patients.channel_grants g ON g.phone_e164 = c.phone_e164 AND g.patient_id = p.patient_id " +
        "WHERE p.id = @proof AND p.patient_id = @patient AND g.granted_at_utc <= p.created_at_utc AND g.revoked_at_utc IS NULL";

    private const string ManagementSql =
        "SELECT g.id FROM patients.management_proofs p " +
        "JOIN patients.otp_challenges c ON c.id = p.challenge_id " +
        "JOIN patients.channel_grants g ON g.phone_e164 = c.phone_e164 AND g.patient_id = @patient " +
        "WHERE p.id = @proof AND g.granted_at_utc <= p.created_at_utc AND g.revoked_at_utc IS NULL " +
        "AND (p.authority = 'grants' OR p.patient_id = @patient)";

    /// <summary>
    /// After phone-sharing activation no new booking attaches to a quarantined record (before it, the sole record still
    /// books, as approved). EDHR-002C: no new booking ever attaches to a merged record (its grants are neither copied nor
    /// widened to the canonical record; staff use the explicit grant workflow). An archived record books as before. The
    /// row lock re-reads a concurrent quarantine or merge and makes a later one wait for this commit.
    /// </summary>
    private const string BookableRecordSql =
        "SELECT p.id FROM patients.patients p WHERE p.id = @patient AND p.record_status <> 'merged' AND (p.identity_status <> 'quarantined' " +
        "OR NOT EXISTS (SELECT 1 FROM patients.identity_markers WHERE marker = 'phone_sharing_activation')) FOR SHARE OF p";

    public async Task<bool> MayBookAsync(Guid verificationProofId, Guid patientId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (transaction is not NpgsqlTransaction { Connection: { } connection } npgsql)
        {
            throw new ArgumentException("An open PostgreSQL transaction of the same database is required.", nameof(transaction));
        }

        // Lock order: record row, then grant row (as the staff commands take them).
        await using (var record = new NpgsqlCommand(BookableRecordSql, connection, npgsql))
        {
            record.Parameters.AddWithValue("patient", patientId);
            if (await record.ExecuteScalarAsync(cancellationToken) is null)
            {
                return false;
            }
        }

        return await CheckAsync(BookingSql, verificationProofId, patientId, npgsql, cancellationToken);
    }

    public Task<bool> MayManageAsync(Guid managementProofId, Guid bookingPatientId, DbTransaction? transaction, CancellationToken cancellationToken) =>
        CheckAsync(ManagementSql, managementProofId, bookingPatientId, transaction, cancellationToken);

    private async Task<bool> CheckAsync(string sql, Guid proofId, Guid patientId, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            if (transaction is not NpgsqlTransaction { Connection: { } shared } npgsql)
            {
                throw new ArgumentException("An open PostgreSQL transaction of the same database is required.", nameof(transaction));
            }

            return await ExecuteAsync(shared, npgsql, sql + " FOR SHARE OF g", proofId, patientId, cancellationToken);
        }

        var db = services.GetRequiredService<PatientsDbContext>();
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            return await ExecuteAsync((NpgsqlConnection)db.Database.GetDbConnection(), null, sql, proofId, patientId, cancellationToken);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<bool> ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, Guid proofId, Guid patientId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("proof", proofId);
        command.Parameters.AddWithValue("patient", patientId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken);
    }
}

/// <summary>Patients' implementation of <see cref="IPatientRecordGuard"/>.</summary>
internal sealed class PatientRecordGuard : IPatientRecordGuard
{
    public async Task<bool> LockUsableRecordAsync(Guid patientId, DbTransaction transaction, CancellationToken cancellationToken)
    {
        if (transaction is not NpgsqlTransaction { Connection: { } connection } npgsql)
        {
            throw new ArgumentException("An open PostgreSQL transaction of the same database is required.", nameof(transaction));
        }

        // The row lock is taken first and re-evaluated after any concurrent quarantine commits.
        await using var command = new NpgsqlCommand(
            "SELECT id FROM patients.patients WHERE id = @patient AND identity_status <> 'quarantined' AND canonical_patient_id = id FOR SHARE",
            connection, npgsql);
        command.Parameters.AddWithValue("patient", patientId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }
}
