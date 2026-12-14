using DentalClinic.Modules.Booking.Features.CreateAppointment;
using DentalClinic.Modules.Booking.Features.PatientSelfService;
using DentalClinic.Modules.Booking.Features.StaffBooking;
using DentalClinic.Modules.IdentityAccess.Contracts;
using DentalClinic.Modules.IdentityAccess.Domain;
using DentalClinic.Modules.Patients.Domain;
using DentalClinic.Modules.Patients.Identity;
using DentalClinic.Modules.Patients.Operations;
using DentalClinic.Modules.Patients.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DentalClinic.Api.Tests.Identity;

/// <summary>EDHR-002B rules that need no database (Issue #41): AC-PAT-01 vectors, matching, fingerprints, gates.</summary>
public sealed class IdentityRuleTests
{
    [Theory]
    [InlineData(1L, "P-0000013")]
    [InlineData(2L, "P-0000021")]
    [InlineData(572L, "P-0005724")] // the published Damm example 572 → 4
    [InlineData(999999L, "P-9999990")] // by the table: 0→2→9→0→2→9→0
    [InlineData(1234567L, "P-12345671")] // longer than six digits: never truncated
    public void Record_numbers_use_the_pinned_Damm_table_and_never_truncate(long sequence, string expected)
    {
        var actual = RecordNumberFormat.Format(sequence);

        Assert.Equal(expected, actual);
        Assert.Equal(0, RecordNumberFormat.CheckDigit(actual[2..])); // a number with its check digit validates to 0
    }

    [Fact]
    public void The_Damm_table_is_a_quasigroup_with_a_zero_diagonal_and_detects_every_single_digit_error_and_transposition()
    {
        var table = RecordNumberFormat.DammTable;
        Assert.Equal(100, table.Length);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal('0', table[(i * 10) + i]);
            Assert.Equal(10, table.Substring(i * 10, 10).Distinct().Count());
            Assert.Equal(10, Enumerable.Range(0, 10).Select(row => table[(row * 10) + i]).Distinct().Count());
        }

        foreach (var number in new[] { "0000013", "0005724", "12345671" })
        {
            for (var position = 0; position < number.Length; position++)
            {
                foreach (var digit in "0123456789".Where(d => d != number[position]))
                {
                    var wrong = number[..position] + digit + number[(position + 1)..];
                    Assert.NotEqual(0, RecordNumberFormat.CheckDigit(wrong));
                }

                if (position + 1 < number.Length && number[position] != number[position + 1])
                {
                    var swapped = number[..position] + number[position + 1] + number[position] + number[(position + 2)..];
                    Assert.NotEqual(0, RecordNumberFormat.CheckDigit(swapped));
                }
            }
        }
    }

    [Theory]
    [InlineData("  أحمد   علي ", "احمد علي")]
    [InlineData("أَحْمَدُ علي", "احمد علي")]
    [InlineData("احـــمد علي", "أحمد علي")]
    [InlineData("إيمان", "ايمان")]
    [InlineData("آمنة", "امنه")]
    [InlineData("منى", "مني")]
    [InlineData("أحمد", "احمد")] // decomposed hamza
    [InlineData("Test\tPatient", "Test Patient")]
    public void Names_match_after_the_documented_normalization(string left, string right) =>
        Assert.Equal(PatientNameNormalizer.Normalize(left), PatientNameNormalizer.Normalize(right));

    [Theory]
    [InlineData("Ahmed", "ahmed")] // letter case is not folded
    [InlineData("مؤمن", "مومن")]
    [InlineData("محمد علي", "محمدعلي")]
    [InlineData("سارة", "ساره احمد")]
    public void Names_outside_the_documented_rules_stay_different(string left, string right) =>
        Assert.NotEqual(PatientNameNormalizer.Normalize(left), PatientNameNormalizer.Normalize(right));

    [Fact]
    public void Legacy_booking_and_cancellation_fingerprints_are_byte_identical()
    {
        var doctor = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var service = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var staff = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var start = new DateTime(2030, 1, 6, 8, 0, 0, DateTimeKind.Utc);
        static byte[] Hash(string text) => System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        const string startText = "2030-01-06T08:00:00.0000000Z";

        Assert.Equal(Hash($"v1|{doctor:D}|{service:D}|{startText}"),
            CreateAppointmentHandler.Fingerprint(new CreateAppointmentCommand(doctor, service, start, "token", "key")));
        Assert.Equal(Hash("v1|patient_cancel|DC-AAAAA-BBBBB|1"),
            PatientBookingHandler.Fingerprint(new PatientCancelCommand("DC-AAAAA-BBBBB", "token", "key", 1)));
        var normal = new StaffBookingCommand(staff, "key", doctor, service, start, "+15550100001", "Test Patient");
        Assert.Equal(Hash($"v1|staff_booking|{doctor:D}|{service:D}|{startText}|+15550100001|Test Patient"), StaffBookingHandler.Fingerprint(normal));
        var immediate = normal with { ImmediateReason = "walk in" };
        Assert.Equal(
            Hash($"v2:staff_booking:immediate\n36:{doctor:D}\n36:{service:D}\n28:{startText}\n12:+15550100001\n12:Test Patient\n7:walk in\n"),
            StaffBookingHandler.Fingerprint(immediate));
    }

    [Fact]
    public void Every_new_staff_booking_field_changes_the_fingerprint_in_its_own_domain()
    {
        var command = new StaffBookingCommand(Guid.NewGuid(), "key", Guid.NewGuid(), Guid.NewGuid(),
            new DateTime(2030, 1, 6, 8, 0, 0, DateTimeKind.Utc), "+15550100001", "Test Patient");
        var selected = command with { SelectedPatientId = Guid.NewGuid() };
        StaffBookingCommand[] variants =
        [
            command,
            selected,
            selected with { SelectedPatientId = Guid.NewGuid() },
            selected with { AllowPhoneSelfService = true, GrantReason = "a" },
            selected with { AllowPhoneSelfService = true, GrantReason = "b" },
            command with { CreateNewPatient = true },
            command with { CreateNewPatient = true, AcknowledgeDuplicate = true },
            command with { CreateNewPatient = true, ImmediateReason = "walk in" },
        ];

        Assert.Equal(variants.Length, variants.Select(v => Convert.ToHexString(StaffBookingHandler.Fingerprint(v))).Distinct().Count());
    }

    [Fact]
    public void Phone_sharing_activation_is_closed_in_this_release() => Assert.False(new ClosedPhoneSharingActivationGate().IsOpen);

    [Fact]
    public void Owner_alone_has_no_patient_or_subject_permission_and_no_clinical_permission_exists()
    {
        string[] added =
        [
            StaffPermissions.PatientsRead, StaffPermissions.PatientsChannelManage, StaffPermissions.PatientsIdentityVerify,
            StaffPermissions.AppointmentsSubjectAssign,
        ];

        Assert.Empty(RolePermissions.For(StaffRoles.Owner).Intersect(added));
        foreach (var role in new[] { StaffRoles.Doctor, StaffRoles.Receptionist, StaffRoles.ClinicAdmin })
        {
            Assert.All(added, permission => Assert.Contains(permission, RolePermissions.For(role)));
        }

        Assert.DoesNotContain(StaffPermissions.All, p => p.StartsWith("clinical", StringComparison.Ordinal));

        // EDHR-002C (OD-AUTH-05): the owner alone gets none of the directory permissions; merge is doctor-only.
        string[] directory = [StaffPermissions.PatientsWrite, StaffPermissions.PatientsArchive, StaffPermissions.PatientsMerge];
        Assert.Empty(RolePermissions.For(StaffRoles.Owner).Intersect(directory));
        Assert.Equal([StaffRoles.Doctor], StaffRoles.All.Where(r => RolePermissions.For(r).Contains(StaffPermissions.PatientsMerge)));
        // EDHR-002C-V (OD-VER-01): in-person confirmation is doctor and clinic_admin only; never receptionist or owner alone.
        Assert.Equal([StaffRoles.ClinicAdmin, StaffRoles.Doctor],
            StaffRoles.All.Where(r => RolePermissions.For(r).Contains(StaffPermissions.PatientsIdentityAttest)).Order(StringComparer.Ordinal));
        Assert.Equal([StaffRoles.ClinicAdmin, StaffRoles.Doctor],
            StaffRoles.All.Where(r => RolePermissions.For(r).Contains(StaffPermissions.PatientsArchive)).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(StaffPermissions.PatientsArchive, RolePermissions.For(StaffRoles.Receptionist));
        Assert.DoesNotContain(StaffPermissions.AppointmentsManage, RolePermissions.For(StaffRoles.Doctor)); // lookup grants no booking
    }

    [Fact]
    public void Verified_status_exists_only_with_current_confirmation_evidence()
    {
        using var db = new PatientsDbContext(new DbContextOptionsBuilder<PatientsDbContext>().UseNpgsql("Host=127.0.0.1;Database=design_only").Options);
        var script = db.Database.GenerateCreateScript();

        // EDHR-002C-V (DEC-034): verified exists only with current in-person confirmation evidence and complete details.
        Assert.Contains("identity_status IN ('unverified', 'provisional', 'quarantined', 'verified')", script, StringComparison.Ordinal);
        Assert.Contains("(identity_status = 'verified') = (current_verification_id IS NOT NULL)", script, StringComparison.Ordinal);
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.DoesNotContain(IdentityMarkerNames.All, name => name == "verified");
    }

    /// <summary>
    /// EF orders the writes before it opens a connection: a self-referencing new record (canonical = itself) with its
    /// contact, grant and case must reach the connection attempt rather than fail as a circular dependency.
    /// </summary>
    [Fact]
    public async Task A_new_record_that_is_its_own_canonical_record_can_be_ordered_for_insert()
    {
        await using var db = new PatientsDbContext(new DbContextOptionsBuilder<PatientsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=design_only;Timeout=2").Options);
        var now = DateTime.UtcNow;
        var patient = new Patient("Test Patient", "+15550100001", PatientRegistrationSource.Otp, null, IdentityStatuses.Unverified, now);
        db.Patients.Add(patient);
        db.ContactPoints.Add(new ContactPoint(patient.Id, "+15550100001", isPrimary: true, now, staffId: null));
        db.ChannelGrants.Add(new ChannelGrant(patient.Id, "+15550100001", GrantSources.Otp, now));
        db.ReviewCases.Add(new ReviewCase(patient.Id, ReviewKinds.NameMismatch, ReviewSignals.NameMismatch, "key", now));

        var error = await Record.ExceptionAsync(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));

        var chain = new List<Exception>();
        for (var current = error; current is not null; current = current.InnerException)
        {
            chain.Add(current);
        }

        Assert.Contains(chain, e => e is Npgsql.NpgsqlException);
        Assert.DoesNotContain(chain, e => e.Message.Contains("circular dependency", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// EF translates a query to SQL before it connects, so against an unreachable server a translatable query fails with
    /// the connection error and an untranslatable one with an <see cref="InvalidOperationException"/> saying so.
    /// </summary>
    [Fact]
    public async Task The_new_identity_queries_translate_to_SQL()
    {
        await using var db = new PatientsDbContext(new DbContextOptionsBuilder<PatientsDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=1;Database=design_only;Timeout=2").Options);
        const string phone = "+15550100001";
        var ids = db.ChannelGrants.Where(g => g.PhoneE164 == phone).Select(g => g.PatientId)
            .Union(db.ContactPoints.Where(c => c.Value == phone).Select(c => c.PatientId))
            .Union(db.Patients.Where(p => p.PhoneE164 == phone).Select(p => p.Id));
        var flagged = new List<Guid> { Guid.NewGuid() };

        // The shapes used by the lookup, the reassignment, the contact reader, the resolver and the case candidates.
        string[] sql =
        [
            db.Patients.Where(p => ids.Contains(p.Id)).OrderBy(p => p.CreatedAtUtc).Take(21)
                .Select(p => new { Patient = p, SelfService = db.ChannelGrants.Any(g => g.PatientId == p.Id) }).ToQueryString(),
            ids.ToQueryString(),
            db.Patients.Where(p => flagged.Contains(p.Id)
                    && db.ChannelGrants.Any(g => g.PatientId == p.Id && g.Source == GrantSources.LegacyBackfill)
                    && !db.ReviewCases.Any(c => c.PatientId == p.Id))
                .Select(p => p.Id).ToQueryString(),
        ];
        Assert.All(sql, text => Assert.Contains("SELECT", text, StringComparison.Ordinal)); // ToQueryString would have thrown

        var contacts = new DentalClinic.Modules.Patients.Otp.PatientContactReader(
            new SingleService(db));
        var resolver = new PublicIdentityResolver(db, Microsoft.Extensions.Options.Options.Create(new IdentityOptions()));
        foreach (var run in new Func<Task>[]
                 {
                     () => contacts.GetContactsAsync(flagged, TestContext.Current.CancellationToken),
                     () => resolver.ResolveAsync(phone, "Test Patient", DateTime.UtcNow, TestContext.Current.CancellationToken),
                 })
        {
            var error = await Record.ExceptionAsync(run);
            Assert.NotNull(error);
            Assert.DoesNotContain("could not be translated", error.ToString(), StringComparison.Ordinal);
            Assert.Contains("Npgsql.NpgsqlException", error.ToString(), StringComparison.Ordinal);
        }
    }

    private sealed class SingleService(PatientsDbContext db) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(PatientsDbContext) ? db : null;
    }

    [Fact]
    public void The_booking_model_matches_its_migrations()
    {
        using var db = new DentalClinic.Modules.Booking.Persistence.BookingDbContext(
            new DbContextOptionsBuilder<DentalClinic.Modules.Booking.Persistence.BookingDbContext>()
                .UseNpgsql("Host=127.0.0.1;Database=design_only").Options);

        Assert.False(db.Database.HasPendingModelChanges());
    }
}
