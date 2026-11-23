-- =====================================================================================================
-- LOCAL DEVELOPMENT ONLY — fictional sample data for the Clinic catalog.
-- Never run against staging or production. Migrations and application startup never apply this file.
-- Real doctors, services, durations, prices and working hours come from the clinic owner (PRD: unresolved).
-- Idempotent: fixed ids + ON CONFLICT DO NOTHING, so it can be re-run safely.
-- Usage: see "Local sample data" in README.md.
-- =====================================================================================================

BEGIN;

INSERT INTO clinic.doctors (id, name, is_active) VALUES
    ('00000000-0000-7000-8000-00000000d001', 'د. طبيب تجريبي', true)
ON CONFLICT (id) DO NOTHING;

INSERT INTO clinic.services (id, name, duration_minutes, buffer_minutes, price, is_active) VALUES
    ('00000000-0000-7000-8000-00000000a001', 'كشف (تجريبي)', 30, 10, NULL, true),
    ('00000000-0000-7000-8000-00000000a002', 'تنظيف الأسنان (تجريبي)', 45, 15, NULL, true),
    ('00000000-0000-7000-8000-00000000a003', 'خدمة موقوفة (تجريبي)', 60, 0, NULL, false)
ON CONFLICT (id) DO NOTHING;

INSERT INTO clinic.doctor_services (doctor_id, service_id) VALUES
    ('00000000-0000-7000-8000-00000000d001', '00000000-0000-7000-8000-00000000a001'),
    ('00000000-0000-7000-8000-00000000d001', '00000000-0000-7000-8000-00000000a002'),
    ('00000000-0000-7000-8000-00000000d001', '00000000-0000-7000-8000-00000000a003')
ON CONFLICT DO NOTHING;

-- Weekday uses 0 = Sunday … 6 = Saturday. Sunday has a split shift.
INSERT INTO clinic.doctor_working_hours (id, doctor_id, weekday, start_local_time, end_local_time) VALUES
    ('00000000-0000-7000-8000-00000000b001', '00000000-0000-7000-8000-00000000d001', 0, '10:00', '14:00'),
    ('00000000-0000-7000-8000-00000000b002', '00000000-0000-7000-8000-00000000d001', 0, '17:00', '21:00'),
    ('00000000-0000-7000-8000-00000000b003', '00000000-0000-7000-8000-00000000d001', 1, '10:00', '14:00')
ON CONFLICT (id) DO NOTHING;

COMMIT;
