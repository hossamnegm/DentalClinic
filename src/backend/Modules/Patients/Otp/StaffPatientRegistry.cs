using System.Data.Common;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Patients.Contracts;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace DentalClinic.Modules.Patients.Otp;

/// <summary>
/// Patients' implementation of <see cref="IStaffPatientRegistry"/> (MVP-010, EDHR-002B). Runs its SQL on the caller's
/// connection and transaction (Booking's booking transaction), against Patients' own tables only:
/// the per-phone lock, then the holders of the phone, then the chosen record row (<c>FOR SHARE</c>, or <c>FOR UPDATE</c>
/// when a grant is added), then the writes. Every refusal returns before any write. Nothing here logs or returns a name
/// or phone.
/// </summary>
internal sealed partial class StaffPatientRegistry(IServiceProvider services, TimeProvider clock) : IStaffPatientRegistry
{
    /// <summary>A record holds a phone through an active grant or an active contact.</summary>
    private const string HoldersSql =
        "SELECT patient_id FROM patients.channel_grants WHERE phone_e164 = @phone AND revoked_at_utc IS NULL " +
        "UNION SELECT patient_id FROM patients.contact_points WHERE value = @phone AND kind = 'phone' AND ended_at_utc IS NULL";

    public async Task<StaffPatientRegistration> RegisterAsync(StaffPatientRegistrationRequest request, DbTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (transaction is not NpgsqlTransaction { Connection: { } connection } npgsql)
        {
            throw new ArgumentException("An open PostgreSQL transaction of the same database is required.", nameof(transaction));
        }

        var name = request.FullName.Trim();
        if (!E164().IsMatch(request.PhoneE164))
        {
            throw new ArgumentException("The phone must be normalized E.164.", nameof(request));
        }

        if (name.Length is < PatientIdentityRules.FullNameMinLength or > PatientIdentityRules.FullNameMaxLength || name.Any(char.IsControl))
        {
            throw new ArgumentException("The name is outside the allowed length or contains control characters.", nameof(request));
        }

        if (request.StaffAccountId == Guid.Empty)
        {
            throw new ArgumentException("The staff account is required.", nameof(request));
        }

        var reason = request.GrantReason?.Trim();
        if (request.AllowPhoneSelfService && !PatientIdentityRules.IsValidReason(reason))
        {
            throw new ArgumentException("A grant needs a reason.", nameof(request));
        }

        if (request.SelectedPatientId is not null && request.CreateNewPatient)
        {
            throw new ArgumentException("Select a record or create one, not both.", nameof(request));
        }

        var session = new Session(connection, npgsql, request.PhoneE164, cancellationToken);
        await PatientChannelLock.AcquireAsync(connection, npgsql, request.PhoneE164, cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime; // after the lock: a grant is never dated before it can be seen

        var holders = await session.ListAsync(HoldersSql);
        var activated = await session.ExistsAsync("SELECT 1 FROM patients.identity_markers WHERE marker = 'phone_sharing_activation'");

        if (request.SelectedPatientId is { } selected)
        {
            return await SelectAsync(session, selected, activated, request, reason, now);
        }

        if (request.CreateNewPatient)
        {
            if (holders.Count > 0)
            {
                if (!activated)
                {
                    return StaffPatientRegistration.Refused(StaffPatientOutcome.PhoneSharingNotEnabled);
                }

                if (!request.AcknowledgeDuplicate)
                {
                    return StaffPatientRegistration.Refused(StaffPatientOutcome.DuplicateAcknowledgementRequired);
                }
            }

            // Explicit creation: a grant only through the explicit option.
            return await CreateAsync(session, name, request.StaffAccountId, request.AllowPhoneSelfService ? reason : null, now);
        }

        if (holders.Count > 1)
        {
            return StaffPatientRegistration.Refused(StaffPatientOutcome.SelectionRequired);
        }

        if (holders.Count == 1)
        {
            if (request.AllowPhoneSelfService)
            {
                return await SelectAsync(session, holders[0], activated, request, reason, now);
            }

            // Reused exactly as before: share-locked, never renamed, nothing granted. EDHR-002C: never a merged record.
            if (await session.ScalarAsync("SELECT record_status FROM patients.patients WHERE id = @patient FOR SHARE", holders[0]) is "merged")
            {
                return StaffPatientRegistration.Refused(StaffPatientOutcome.RecordMerged);
            }

            return new StaffPatientRegistration(holders[0], StaffPatientOutcome.Reused);
        }

        // Nobody holds the phone: the record, contact and grant of the pre-EDHR behaviour.
        return await CreateAsync(session, name, request.StaffAccountId, reason ?? "staff_booking_new_patient", now);
    }

    public async Task<bool> HasActiveGrantAsync(Guid patientId, string phoneE164, CancellationToken cancellationToken) =>
        await services.GetRequiredService<PatientsDbContext>().ChannelGrants
            .AnyAsync(g => g.PatientId == patientId && g.PhoneE164 == phoneE164 && g.RevokedAtUtc == null, cancellationToken);

    private static async Task<StaffPatientRegistration> SelectAsync(
        Session session, Guid patientId, bool activated, StaffPatientRegistrationRequest request, string? reason, DateTime now)
    {
        var lockClause = request.AllowPhoneSelfService ? "FOR UPDATE" : "FOR SHARE";
        var status = await session.ScalarAsync(
            $"SELECT CASE WHEN record_status = 'merged' THEN 'merged' ELSE identity_status END FROM patients.patients WHERE id = @patient {lockClause}",
            patientId) as string;
        if (status is null)
        {
            return StaffPatientRegistration.Refused(StaffPatientOutcome.PatientNotFound);
        }

        if (status == "merged")
        {
            return StaffPatientRegistration.Refused(StaffPatientOutcome.RecordMerged);
        }

        if (!request.AllowPhoneSelfService
            || await session.ExistsAsync(
                "SELECT 1 FROM patients.channel_grants WHERE patient_id = @patient AND phone_e164 = @phone AND revoked_at_utc IS NULL", patientId))
        {
            return new StaffPatientRegistration(patientId, StaffPatientOutcome.Reused);
        }

        if (status == "quarantined")
        {
            return StaffPatientRegistration.Refused(StaffPatientOutcome.RecordQuarantined);
        }

        // Before activation a phone belongs to one record: another holder by grant OR contact refuses (the contact
        // itself never gives access, it only keeps the number from being attached elsewhere).
        if (!activated && await session.ExistsAsync($"SELECT 1 FROM ({HoldersSql}) AS h WHERE h.patient_id <> @patient", patientId))
        {
            return StaffPatientRegistration.Refused(StaffPatientOutcome.PhoneSharingNotEnabled);
        }

        await session.ExecuteAsync(
            "INSERT INTO patients.contact_points (id, patient_id, kind, value, belongs_to, is_primary, created_at_utc, created_by_staff_id) " +
            "SELECT @id, @patient, 'phone', @phone, 'unknown', " +
            "NOT EXISTS (SELECT 1 FROM patients.contact_points WHERE patient_id = @patient AND is_primary AND ended_at_utc IS NULL), @now, @staff " +
            "WHERE NOT EXISTS (SELECT 1 FROM patients.contact_points WHERE patient_id = @patient AND value = @phone AND ended_at_utc IS NULL)",
            patientId, ("id", Guid.CreateVersion7()), ("now", now), ("staff", request.StaffAccountId));
        await InsertGrantAsync(session, patientId, request.StaffAccountId, reason!, now);
        // The anchor follows only when the record has none and the phone is free. Either way the version advances.
        await session.ExecuteAsync(
            "UPDATE patients.patients SET phone_e164 = CASE WHEN phone_e164 IS NULL AND NOT EXISTS (SELECT 1 FROM patients.patients o WHERE o.phone_e164 = @phone) " +
            "THEN @phone ELSE phone_e164 END, version = version + 1, updated_at_utc = @now WHERE id = @patient",
            patientId, ("now", now));
        return new StaffPatientRegistration(patientId, StaffPatientOutcome.Reused) { GrantAdded = true };
    }

    private static async Task<StaffPatientRegistration> CreateAsync(Session session, string name, Guid staffId, string? grantReason, DateTime now)
    {
        var id = Guid.CreateVersion7();
        var anchor = grantReason is not null && !await session.ExistsAsync("SELECT 1 FROM patients.patients WHERE phone_e164 = @phone");
        await session.ExecuteAsync(
            "INSERT INTO patients.patients (id, full_name, phone_e164, created_at_utc, updated_at_utc, registered_via, registered_by_staff_id) " +
            "VALUES (@patient, @name, CASE WHEN @anchor THEN @phone END, @now, @now, 'staff', @staff)",
            id, ("name", name), ("anchor", anchor), ("now", now), ("staff", staffId));
        await session.ExecuteAsync(
            "INSERT INTO patients.contact_points (id, patient_id, kind, value, belongs_to, is_primary, created_at_utc, created_by_staff_id) " +
            "VALUES (@id, @patient, 'phone', @phone, 'unknown', true, @now, @staff)",
            id, ("id", Guid.CreateVersion7()), ("now", now), ("staff", staffId));
        if (grantReason is not null)
        {
            await InsertGrantAsync(session, id, staffId, grantReason, now);
        }

        return new StaffPatientRegistration(id, StaffPatientOutcome.Created) { GrantAdded = grantReason is not null };
    }

    private static Task InsertGrantAsync(Session session, Guid patientId, Guid staffId, string reason, DateTime now) =>
        session.ExecuteAsync(
            "INSERT INTO patients.channel_grants (id, patient_id, phone_e164, source, granted_at_utc, granted_by_staff_id, grant_reason) " +
            "VALUES (@id, @patient, @phone, 'staff', @now, @staff, @reason)",
            patientId, ("id", Guid.CreateVersion7()), ("now", now), ("staff", staffId), ("reason", reason));

    /// <summary>Commands on the caller's transaction; every one binds <c>@phone</c> and, when given, <c>@patient</c>.</summary>
    private sealed class Session(NpgsqlConnection connection, NpgsqlTransaction transaction, string phone, CancellationToken cancellationToken)
    {
        public async Task ExecuteAsync(string sql, Guid patientId, params (string Name, object Value)[] parameters)
        {
            await using var command = Command(sql, patientId, parameters);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        public async Task<object?> ScalarAsync(string sql, Guid? patientId = null)
        {
            await using var command = Command(sql, patientId, []);
            return await command.ExecuteScalarAsync(cancellationToken);
        }

        public async Task<bool> ExistsAsync(string sql, Guid? patientId = null) => await ScalarAsync(sql, patientId) is not null;

        public async Task<List<Guid>> ListAsync(string sql)
        {
            await using var command = Command(sql, null, []);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var result = new List<Guid>();
            while (await reader.ReadAsync(cancellationToken))
            {
                result.Add(reader.GetGuid(0));
            }

            return result;
        }

        private NpgsqlCommand Command(string sql, Guid? patientId, (string Name, object Value)[] parameters)
        {
            var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("phone", phone);
            if (patientId is { } id)
            {
                command.Parameters.AddWithValue("patient", id);
            }

            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            return command;
        }
    }

    [GeneratedRegex(PatientIdentityRules.E164Pattern)]
    private static partial Regex E164();
}
