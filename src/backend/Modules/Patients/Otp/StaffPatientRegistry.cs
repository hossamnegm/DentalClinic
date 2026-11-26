using System.Data.Common;
using System.Text.RegularExpressions;
using DentalClinic.Modules.Patients.Contracts;
using Npgsql;

namespace DentalClinic.Modules.Patients.Otp;

/// <summary>
/// Patients' implementation of <see cref="IStaffPatientRegistry"/> (MVP-010, DEC-023). Runs its SQL on the caller's
/// connection and transaction (Booking's booking transaction), against Patients' own table only.
/// <list type="number">
/// <item><c>INSERT … ON CONFLICT (phone_e164) DO NOTHING RETURNING id</c>: a new phone creates the patient (staff entry,
///   the staff account recorded). A concurrent uncommitted insert of the same phone (another staff booking or an OTP
///   verification) makes this statement wait for that transaction, so there is never a second row.</item>
/// <item>Otherwise <c>SELECT id … FOR SHARE</c>: the existing patient is reused, its name untouched, and the row stays
///   share-locked until the booking commits or rolls back (an OTP upsert of the same phone waits meanwhile).</item>
/// </list>
/// Nothing here logs or returns a name or phone.
/// </summary>
internal sealed partial class StaffPatientRegistry(TimeProvider clock) : IStaffPatientRegistry
{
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

        var now = clock.GetUtcNow().UtcDateTime;
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO patients.patients (id, full_name, phone_e164, created_at_utc, updated_at_utc, registered_via, registered_by_staff_id) " +
            "VALUES (@id, @name, @phone, @now, @now, 'staff', @staff) ON CONFLICT (phone_e164) DO NOTHING RETURNING id",
            connection, npgsql))
        {
            insert.Parameters.AddWithValue("id", Guid.CreateVersion7());
            insert.Parameters.AddWithValue("name", name);
            insert.Parameters.AddWithValue("phone", request.PhoneE164);
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("staff", request.StaffAccountId);
            if (await insert.ExecuteScalarAsync(cancellationToken) is Guid created)
            {
                return new StaffPatientRegistration(created, StaffPatientOutcome.Created);
            }
        }

        await using var select = new NpgsqlCommand("SELECT id FROM patients.patients WHERE phone_e164 = @phone FOR SHARE", connection, npgsql);
        select.Parameters.AddWithValue("phone", request.PhoneE164);
        return await select.ExecuteScalarAsync(cancellationToken) is Guid existing
            ? new StaffPatientRegistration(existing, StaffPatientOutcome.Reused)
            : throw new InvalidOperationException("The patient row for this phone could not be read."); // patients are never deleted
    }

    [GeneratedRegex(PatientIdentityRules.E164Pattern)]
    private static partial Regex E164();
}
