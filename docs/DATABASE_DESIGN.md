# PostgreSQL booking data model (draft)

## Core entities
- Doctors: Id, Name, IsActive, Version, ProvisioningKey? (the clinic time zone is the global policy, DEC-024).
- Services: Id, Name, DurationMinutes, BufferMinutes, Price? (NULL = not set; no currency), IsActive, Version, ProvisioningKey?.
- ProvisioningKey (MVP-013, DEC-025): stable reconciliation key of the approved clinic profile (`doctor.ahmed-hashem`,
  `service.root-canal`, …), set only by the owner-run `clinic provision` command; NULL for admin-created rows; unique
  partial index and a format CHECK. See [CLINIC_PROFILE.md](CLINIC_PROFILE.md).
- DoctorServices: DoctorId, ServiceId; composite key.
- DoctorWorkingHours: Id, DoctorId, Weekday, StartLocalTime, EndLocalTime; support split shifts.
- DoctorScheduleExceptions: Id, DoctorId, LocalDate, StartLocalTime?, EndLocalTime?, Kind (closed/override/open), reason.
- Patients (EDHR-002B, DEC-031): Id and RecordNumber (immutable), FullName, PhoneE164? (legacy anchor, unique),
  IdentityStatus (unverified/provisional/quarantined), CanonicalPatientId (= Id), Version, CreatedAtUtc, UpdatedAtUtc.
- ContactPoints, ChannelGrants (immutable except one revocation; one active grant per phone before activation),
  ReviewCases, PatientNameRevisions and ChannelChanges (append-only), IdentityMarkers (one-way).
- AppointmentSubjects (`booking`): AppointmentId, Sequence, SubjectPatientId, Reason?, actor, time; append-only; only
  while confirmed or checked in.
- CalendarEntries: Id, DoctorId, StartAtUtc, EndAtUtc, Kind (appointment/block), IsActive, BlockReason?, CreatedAtUtc.
- Appointments: Id, PatientId, DoctorId, ServiceId, CalendarEntryId (unique FK), Status, BookingReference (unique), CreatedAtUtc, UpdatedAtUtc, Version.
- AppointmentStatusHistory: Id, AppointmentId, PreviousStatus, NewStatus, ActorType, ActorId?, ChangedAtUtc, Reason?.
- Appointment statuses (CHECK): confirmed, checked_in, in_progress, completed, cancelled, no_show (MVP-014, DEC-026;
  no_show keeps its calendar entry active).
- StaffBookings (MVP-010; MVP-014): append-only creation record + idempotency; BookingMode ('regular' default,
  'immediate') and ImmediateReason (required exactly for immediate, 1-500 chars) tied by a CHECK.
- BookingIdempotency: Id, KeyScope, Key, Fingerprint, AppointmentId?, ResponseData?, ExpiresAtUtc. Unique (KeyScope, Key).
- OtpChallenges: Id, PhoneE164, HashedCode, ExpiresAtUtc, Attempts, ConsumedAtUtc, CreatedAtUtc.
- OutboxMessages: Id, Type, Payload, OccurredAtUtc, ProcessedAtUtc?, Attempts, LastError?.
- BookingPolicy (MVP-012, DEC-024; `booking.booking_policy`): single row id 1 — TimeZoneId (IANA, read-only),
  SlotIncrementMinutes (5–240), MinimumLeadTimeMinutes (0–10080), MaximumDaysAhead (0–90), Version, UpdatedAtUtc,
  UpdatedByStaffId? (null only for the migration baseline). Triggers: no DELETE; UPDATE = version + 1, staff actor, same
  zone, committed with its audit row.
- BookingPolicyHistory (`booking.booking_policy_history`): append-only — FromVersion, ToVersion (unique), ChangedByStaffId,
  ChangedAtUtc, TimeZoneId, From/To for each of the three values.

## Proposed EDHR data model (not implemented)
The clinical and later patient tables proposed under Issue #37 (DEC-029) are described only in
[edhr/DATABASE_DESIGN.md](edhr/DATABASE_DESIGN.md) and are not implemented. The identity entities above (EDHR-002B) are
the current model.

## Non-overlap invariant
Enable btree_gist extension. Add a CHECK that EndAtUtc > StartAtUtc. Add a partial exclusion constraint on CalendarEntries with DoctorId equality and tstzrange(StartAtUtc, EndAtUtc, '[)') overlap, WHERE IsActive = true. Applies to appointment occupations and blocks; overlapping different doctors remain valid.

Illustrative migration SQL (adjust identifier quoting/naming to actual schema):

    CREATE EXTENSION IF NOT EXISTS btree_gist;
    ALTER TABLE calendar_entries ADD CONSTRAINT ck_valid_interval
      CHECK (end_at_utc > start_at_utc);
    ALTER TABLE calendar_entries ADD CONSTRAINT ex_doctor_no_overlap
      EXCLUDE USING gist (
        doctor_id WITH =,
        tstzrange(start_at_utc, end_at_utc, '[)') WITH &&
      ) WHERE (is_active);

Use timestamptz columns and UTC instants consistently. Verify Npgsql mappings in actual migrations. Prefer explicit soft deactivation only for historical occupation, never silent deletion of appointment audit history.

## Additional database safeguards
- Unique booking reference, unique appointment-calendar-entry mapping and appropriate foreign keys.
- DoctorServices unique pair, positive service duration, nonnegative buffer, unique patient phone policy subject to business approval.
- Indices on (DoctorId, StartAtUtc) for calendar querying; (PatientId, CreatedAtUtc) for history.
- Ensure idempotency row creation is concurrency-safe using database uniqueness and transaction handling.
- Record schedule changes with audit history when admin updates schedules.

## Open questions
Working day definitions, schedule exception semantics, overrun/buffer rules, timezone ownership and patient data retention to be confirmed before implementing full policy.
