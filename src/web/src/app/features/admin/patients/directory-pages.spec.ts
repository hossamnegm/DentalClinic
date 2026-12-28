import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { of } from 'rxjs';
import { routes } from '../../../app.routes';
import { provideBrand } from '../../../core/brand/provide-brand';
import { TEST_SESSION, navigateAs, settle } from '../../../testing/admin-testing';
import { AdminAuth, AdminPermission, AdminSession, adminHttpInterceptor } from '../auth/admin-auth';
import { AdminPatientDirectoryPage } from './admin-patient-directory-page';
import { AdminPatientMergePage } from './admin-patient-merge-page';
import { AdminPatientProfilePage } from './admin-patient-profile-page';
import { AdminPatientRegisterPage } from './admin-patient-register-page';
import { PatientProfile, profileAgeText } from './directory-api';

/** EDHR-002C directory pages (Issue #47). Fictional data only. */
const RECORD = { id: 'p-1', recordNumber: 'P-0000013', fullName: 'Fictional Patient', identityStatus: 'unverified' as const, ageYears: null, version: 3 };
const PROFILE: PatientProfile = {
  patient: RECORD,
  recordStatus: 'active',
  canonicalPatientId: 'p-1',
  canonicalRecordNumber: null,
  dateOfBirth: null,
  dobPrecision: null,
  ageStatus: 'unknown',
  email: null,
  address: null,
  createdAtUtc: '2030-01-01T08:00:00Z',
  contacts: [{ id: 'c-1', phone: '+15550100001', isPrimary: true, onlineSelfService: false, createdAtUtc: '2030-01-01T08:00:00Z', endedAtUtc: null }],
  selfServicePhones: [],
  relationships: [],
  relatedToThisRecord: [],
  clusterMembers: [],
  merges: [],
  phoneSharingEnabled: false,
};

function session(roles: string[], permissions: AdminPermission[]): AdminSession {
  return { ...TEST_SESSION, roles, permissions, linkedDoctorId: null, calendarBlockScope: 'none' };
}

const OWNER = session(['owner'], ['accounts.manage', 'audit.read', 'booking.configure', 'clinic.configure', 'reports.read']);
const RECEPTIONIST = session(['receptionist'], ['appointments.read', 'patients.read', 'patients.write', 'patients.identity.verify']);

describe('EDHR-002C directory routes', () => {
  let harness: RouterTestingHarness;
  let http: HttpTestingController;

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideBrand(), provideRouter(routes), provideHttpClient(withInterceptors([adminHttpInterceptor])), provideHttpClientTesting()],
    });
    harness = await RouterTestingHarness.create();
    http = TestBed.inject(HttpTestingController);
  });

  for (const [url, who, label] of [
    ['/admin/patients/directory', OWNER, 'owner'],
    ['/admin/patients/record/p-1', OWNER, 'owner'],
    ['/admin/patients/new', OWNER, 'owner'],
    ['/admin/patients/merge?source=p-1', RECEPTIONIST, 'receptionist'],
    ['/admin/patients/merge?source=p-1', OWNER, 'owner'],
  ] as const) {
    it(`refuses ${url} to ${label} by direct navigation, requesting nothing`, async () => {
      await navigateAs(harness, url, who);

      expect(TestBed.inject(Router).url).toBe('/admin/forbidden');
      expect(http.match((r) => r.url.startsWith('/api/'))).toEqual([]);
    });
  }

  it('shows the directory link only with patients.read', async () => {
    await navigateAs(harness, '/admin', OWNER);
    http.match(() => true).forEach((r) => r.flush({}, { status: 503, statusText: 'x' }));
    await settle();
    const links = Array.from(harness.routeNativeElement!.querySelectorAll('#admin-nav a')).map((a) => a.getAttribute('href'));
    expect(links).not.toContain('/admin/patients/directory');
  });
});

describe('EDHR-002C directory pages', () => {
  let http: HttpTestingController;

  function configure(params: Record<string, string> = {}, query: Record<string, string> = {}): void {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        {
          provide: ActivatedRoute,
          useValue: { paramMap: of(convertToParamMap(params)), snapshot: { queryParamMap: convertToParamMap(query), paramMap: convertToParamMap(params) } },
        },
      ],
    });
    http = TestBed.inject(HttpTestingController);
  }

  afterEach(() => http.verify());

  async function signIn(permissions: readonly AdminPermission[]): Promise<void> {
    const pending = TestBed.inject(AdminAuth).ensureSession();
    http.expectOne('/api/admin/auth/me').flush({ ...TEST_SESSION, permissions });
    await pending;
  }

  const element = (fixture: ComponentFixture<unknown>) => fixture.nativeElement as HTMLElement;
  const text = (fixture: ComponentFixture<unknown>) => element(fixture).textContent ?? '';
  const button = (fixture: ComponentFixture<unknown>, label: string) =>
    Array.from(element(fixture).querySelectorAll('button')).find((b) => b.textContent?.trim() === label);

  function type(fixture: ComponentFixture<unknown>, selector: string, value: string): void {
    const input = element(fixture).querySelector(selector) as HTMLInputElement;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }

  function check(fixture: ComponentFixture<unknown>, selector: string): void {
    const box = element(fixture).querySelector(selector) as HTMLInputElement;
    box.checked = true;
    box.dispatchEvent(new Event('change'));
    fixture.detectChanges();
  }

  it('searches with the term in the body, pages by cursor and never asks for a total', async () => {
    configure();
    await signIn(['patients.read']);
    const fixture = TestBed.createComponent(AdminPatientDirectoryPage);
    fixture.detectChanges();
    http.expectOne('/api/admin/patients/recent').flush({ items: [], nextCursor: null, matchedBy: 'recent', ageUnavailable: false });
    await settle();
    fixture.detectChanges();
    expect(text(fixture)).not.toContain('تسجيل مريض جديد'); // no patients.write

    type(fixture, '#directory-query', 'احمد');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const search = http.expectOne('/api/admin/patients/search');
    expect(search.request.method).toBe('POST');
    expect(search.request.urlWithParams).toBe('/api/admin/patients/search');
    expect(search.request.body).toEqual({ query: 'احمد', status: 'active' });
    search.flush({ items: [{ ...RECORD, recordStatus: 'active', dobPrecision: null, primaryPhone: '+15550100001', canonicalPatientId: 'p-1' }], nextCursor: 'next-1', matchedBy: 'name', ageUnavailable: false });
    await settle();
    fixture.detectChanges();
    expect(text(fixture)).toContain('Fictional Patient');
    expect(text(fixture)).toContain('العمر غير معروف');

    button(fixture, 'المزيد')!.click();
    const more = http.expectOne('/api/admin/patients/search');
    expect(more.request.body).toEqual({ query: 'احمد', status: 'active', cursor: 'next-1' });
    more.flush({ items: [], nextCursor: null, matchedBy: 'name', ageUnavailable: false });
    await settle();
    fixture.detectChanges();
    expect(button(fixture, 'المزيد')).toBeUndefined();
    expect(text(fixture)).toContain('Fictional Patient'); // appended, not replaced
  });

  it('requires acknowledging exactly the returned candidates and resends with the same key', async () => {
    configure();
    await signIn(['patients.read', 'patients.write']);
    const fixture = TestBed.createComponent(AdminPatientRegisterPage);
    fixture.detectChanges();
    type(fixture, '#reg-name', 'Fictional Newcomer');
    type(fixture, '#reg-phone', '+1 555 010 0009');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const first = http.expectOne('/api/admin/patients');
    const key = first.request.headers.get('Idempotency-Key');
    expect(key).toBeTruthy();
    expect(first.request.body).toEqual(expect.objectContaining({ fullName: 'Fictional Newcomer', phone: '+15550100009', dateOfBirth: null, acknowledgedCandidateIds: [] }));
    first.flush(
      { code: 'patients.duplicate_candidates', candidates: [{ id: 'p-1', recordNumber: 'P-0000013', fullName: 'Fictional Patient', recordStatus: 'active', identityStatus: 'unverified', dateOfBirth: null, rules: ['same_phone'] }] },
      { status: 409, statusText: 'Conflict' },
    );
    await settle();
    fixture.detectChanges();
    expect(text(fixture)).toContain('نفس رقم الجوال');
    expect(button(fixture, 'تسجيل')!.disabled).toBe(true);

    check(fixture, '.register__candidates input[type="checkbox"]');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const second = http.expectOne('/api/admin/patients');
    expect(second.request.headers.get('Idempotency-Key')).toBe(key);
    expect(second.request.body.acknowledgedCandidateIds).toEqual(['p-1']);
    second.flush({ code: 'patients.phone_sharing_not_enabled' }, { status: 409, statusText: 'Conflict' });
    await settle();
    fixture.detectChanges();
    expect(element(fixture).querySelector('[role="alert"]')!.textContent).toContain('مشاركة رقم');

    // Editing the data drops the old candidates and the old key.
    type(fixture, '#reg-name', 'Fictional Other');
    expect(element(fixture).querySelector('.register__candidates')).toBeNull();
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const third = http.expectOne('/api/admin/patients');
    expect(third.request.headers.get('Idempotency-Key')).not.toBe(key);
    third.flush({ code: 'patients.invalid_request' }, { status: 400, statusText: 'Bad Request' });
    await settle();
  });

  it('shows an unavailable booking summary as unavailable, and offers only permitted actions', async () => {
    configure({ id: 'p-1' });
    await signIn(['patients.read', 'appointments.read']);
    const fixture = TestBed.createComponent(AdminPatientProfilePage);
    fixture.detectChanges();
    http.expectOne('/api/admin/patients/p-1/profile').flush(PROFILE);
    await settle();
    http.expectOne('/api/admin/appointments/patient-summaries').flush({}, { status: 503, statusText: 'Unavailable' });
    await settle();
    fixture.detectChanges();

    expect(text(fixture)).toContain('العمر غير معروف');
    expect(text(fixture)).toContain('ملخص المواعيد غير متاح الآن');
    expect(text(fixture)).not.toContain('القادمة: 0');
    expect(button(fixture, 'تعديل البيانات')).toBeUndefined();
    expect(button(fixture, 'أرشفة السجل')).toBeUndefined();
    expect(text(fixture)).not.toContain('دمج هذا السجل');
  });

  it('freezes a merged record and links its canonical record', async () => {
    configure({ id: 'p-2' });
    await signIn(['patients.read', 'patients.write', 'patients.archive', 'patients.merge']);
    const fixture = TestBed.createComponent(AdminPatientProfilePage);
    fixture.detectChanges();
    http.expectOne('/api/admin/patients/p-2/profile').flush({
      ...PROFILE,
      patient: { ...RECORD, id: 'p-2', recordNumber: 'P-0000021' },
      recordStatus: 'merged',
      canonicalPatientId: 'p-1',
      canonicalRecordNumber: 'P-0000013',
    });
    await settle();
    fixture.detectChanges();

    expect(text(fixture)).toContain('دُمج هذا السجل في السجل');
    expect(text(fixture)).toContain('P-0000013');
    expect(button(fixture, 'تعديل البيانات')).toBeUndefined();
    expect(button(fixture, 'إضافة رقم')).toBeUndefined();
    expect(button(fixture, 'إنهاء هذا الرقم')).toBeUndefined();
    expect(text(fixture)).not.toContain('دمج هذا السجل في سجل آخر');
  });

  it('shows numbers that still manage bookings online without being a contact, and warns that ending a contact keeps that access', async () => {
    configure({ id: 'p-1' });
    await signIn(['patients.read', 'patients.write']);
    const fixture = TestBed.createComponent(AdminPatientProfilePage);
    fixture.detectChanges();
    http.expectOne('/api/admin/patients/p-1/profile').flush({
      ...PROFILE,
      contacts: [
        { id: 'c-1', phone: '+15550100001', isPrimary: true, onlineSelfService: true, createdAtUtc: '2030-01-01T08:00:00Z', endedAtUtc: null },
        { id: 'c-2', phone: '+15550100002', isPrimary: false, onlineSelfService: false, createdAtUtc: '2030-01-01T08:00:00Z', endedAtUtc: null },
        { id: 'c-3', phone: '+15550100003', isPrimary: false, onlineSelfService: false, createdAtUtc: '2030-01-01T08:00:00Z', endedAtUtc: '2030-01-02T08:00:00Z' },
      ],
      selfServicePhones: ['+15550100001', '+15550100003'],
    });
    await settle();
    fixture.detectChanges();

    // +...03's contact ended, but its 002B grant was not revoked: staff must see it.
    const grantOnly = element(fixture).querySelector('.profile__grant-only')!;
    expect(grantOnly.textContent).toContain('+15550100003');
    expect(grantOnly.textContent).not.toContain('+15550100001');

    const endButtons = Array.from(element(fixture).querySelectorAll('button')).filter((b) => b.textContent?.trim() === 'إنهاء هذا الرقم');
    endButtons[0].click(); // c-1: a contact that manages bookings online
    fixture.detectChanges();
    expect(element(fixture).querySelector('.profile__keeps-grant')).not.toBeNull();
    endButtons[1].click(); // c-2: a contact only
    fixture.detectChanges();
    expect(element(fixture).querySelector('.profile__keeps-grant')).toBeNull();
  });

  it('sums the booking summaries of a whole cluster in batches of 50, and shows unavailable when one batch fails', async () => {
    const members = Array.from({ length: 119 }, (_, i) => ({ id: `m-${i}`, recordNumber: `P-${1000 + i}`, fullName: 'Fictional Member' }));
    const summary = (patientId: string, upcoming: number) =>
      ({ patientId, appointments: upcoming, upcoming, lastVisitStartUtc: null, nextAppointmentStartUtc: null, latestCreatedAtUtc: null });

    for (const failSecond of [false, true]) {
      TestBed.resetTestingModule();
      configure({ id: 'p-1' });
      await signIn(['patients.read', 'appointments.read']);
      const fixture = TestBed.createComponent(AdminPatientProfilePage);
      fixture.detectChanges();
      http.expectOne('/api/admin/patients/p-1/profile').flush({ ...PROFILE, clusterMembers: members });
      await settle();
      const batches = http.match('/api/admin/appointments/patient-summaries');
      expect(batches.map((b) => b.request.body.patientIds.length)).toEqual([50, 50, 20]);
      batches.forEach((b, i) => {
        // Only the last member (in the third batch) has upcoming bookings.
        if (failSecond && i === 1) b.flush({}, { status: 503, statusText: 'Unavailable' });
        else b.flush({ items: (b.request.body.patientIds as string[]).map((id) => summary(id, id === 'm-118' ? 2 : 0)) });
      });
      await settle();
      fixture.detectChanges();
      if (failSecond) {
        expect(text(fixture)).toContain('ملخص المواعيد غير متاح الآن');
        expect(text(fixture)).not.toContain('القادمة: 2');
      } else {
        expect(text(fixture)).toContain('القادمة: 2');
      }
      http.verify();
    }
  });

  it('archives with a reason and the loaded version, warning that upcoming bookings stay', async () => {
    configure({ id: 'p-1' });
    await signIn(['patients.read', 'patients.archive', 'appointments.read']);
    const fixture = TestBed.createComponent(AdminPatientProfilePage);
    fixture.detectChanges();
    http.expectOne('/api/admin/patients/p-1/profile').flush(PROFILE);
    await settle();
    http.expectOne('/api/admin/appointments/patient-summaries').flush({
      items: [{ patientId: 'p-1', appointments: 3, upcoming: 2, lastVisitStartUtc: null, nextAppointmentStartUtc: '2030-01-07T08:00:00Z', latestCreatedAtUtc: null }],
    });
    await settle();
    fixture.detectChanges();

    button(fixture, 'أرشفة السجل')!.click();
    fixture.detectChanges();
    expect(text(fixture)).toContain('2 موعد قادم سيبقى قائمًا');
    expect(button(fixture, 'حفظ')!.disabled).toBe(true);
    type(fixture, '#action-reason', 'Fictional: moved away');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const archive = http.expectOne('/api/admin/patients/p-1/archive');
    expect(archive.request.body).toEqual({ reason: 'Fictional: moved away', expectedVersion: 3 });
    archive.flush({ code: 'patients.version_mismatch' }, { status: 409, statusText: 'Conflict' });
    await settle();
    http.expectOne('/api/admin/patients/p-1/profile').flush({ ...PROFILE, patient: { ...RECORD, version: 4 } });
    await settle();
    http.expectOne('/api/admin/appointments/patient-summaries').flush({ items: [] });
    await settle();
    fixture.detectChanges();
    expect(element(fixture).querySelector('[role="alert"]')!.textContent).toContain('تغيّر السجل');
  });

  it('merges only after the side-by-side confirmation, with both expected versions', async () => {
    configure({}, { source: 'p-2' });
    await signIn(['patients.read', 'patients.merge']);
    const fixture = TestBed.createComponent(AdminPatientMergePage);
    fixture.detectChanges();
    type(fixture, '#merge-target', 'P-0000013');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    http.expectOne('/api/admin/patients/search').flush({
      items: [{ ...RECORD, recordStatus: 'active', dobPrecision: null, primaryPhone: null, canonicalPatientId: 'p-1' }], nextCursor: null, matchedBy: 'record_number', ageUnavailable: false,
    });
    await settle();
    const preview = http.expectOne('/api/admin/patients/merge-preview');
    expect(preview.request.body).toEqual({ sourceId: 'p-2', targetId: 'p-1' });
    const source = { ...PROFILE, patient: { ...RECORD, id: 'p-2', recordNumber: 'P-0000021', version: 5 } };
    preview.flush({ source: { profile: source, clusterIds: ['p-2'], appointments: null }, target: { profile: PROFILE, clusterIds: ['p-1'], appointments: { patientId: 'p-1', appointments: 1, upcoming: 0, lastVisitStartUtc: null, nextAppointmentStartUtc: null, latestCreatedAtUtc: null } }, warnings: ['source_archived'] });
    await settle();
    fixture.detectChanges();
    expect(text(fixture)).toContain('ملخص المواعيد غير متاح الآن');
    expect(text(fixture)).toContain('السجل المصدر مؤرشف');
    expect(button(fixture, 'دمج')!.disabled).toBe(true);

    type(fixture, '#merge-reason', 'Fictional duplicate');
    expect(button(fixture, 'دمج')!.disabled).toBe(true);
    check(fixture, '.merge__confirm input[type="checkbox"]');
    element(fixture).querySelectorAll('form')[1].dispatchEvent(new Event('submit'));
    const merge = http.expectOne('/api/admin/patients/merges');
    expect(merge.request.body).toEqual({
      sourceId: 'p-2', targetId: 'p-1', expectedSourceVersion: 5, expectedTargetVersion: 3, reason: 'Fictional duplicate', comparisonConfirmed: true,
    });
    merge.flush({ code: 'patients.version_mismatch' }, { status: 409, statusText: 'Conflict' });
    await settle();
    fixture.detectChanges();
    expect(element(fixture).querySelector('.merge__confirm')).toBeNull(); // compare again before merging
  });

  it('compares confirmation status and sex without suggesting a transfer of confirmation during merge', async () => {
    configure({}, { source: 'p-2' }); await signIn(['patients.read', 'patients.merge']);
    const fixture = TestBed.createComponent(AdminPatientMergePage); fixture.detectChanges();
    type(fixture, '#merge-target', 'P-0000013');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    http.expectOne('/api/admin/patients/search').flush({ items: [RECORD], matchedBy: 'record_number', nextCursor: null });
    await settle();
    http.expectOne('/api/admin/patients/merge-preview').flush({
      source: { profile: { ...PROFILE, sex: 'male', patient: { ...RECORD, id: 'p-2', identityStatus: 'verified' } }, clusterIds: ['p-2'], appointments: null },
      target: { profile: { ...PROFILE, sex: 'female' }, clusterIds: ['p-1'], appointments: null }, warnings: [],
    });
    await settle(); fixture.detectChanges();
    const sides = element(fixture).querySelectorAll('.merge__compare section');
    expect(sides[0].textContent).toContain('تم تأكيد بيانات المريض');
    expect(sides[0].textContent).toContain('ذكر');
    expect(sides[1].textContent).toContain('لم يتم تأكيد بيانات المريض');
    expect(sides[1].textContent).toContain('أنثى');
    expect(text(fixture)).toContain('الدمج لا يؤكد بيانات المريض ولا ينقل التأكيد');
  });

  it('records optional sex explicitly without a registration default or implicit confirmation', async () => {
    configure(); await signIn(['patients.read', 'patients.write']);
    const fixture = TestBed.createComponent(AdminPatientRegisterPage); fixture.detectChanges();
    const sex = element(fixture).querySelector<HTMLSelectElement>('#reg-sex')!;
    expect(sex.value).toBe('');
    type(fixture, '#reg-name', 'Fictional Newcomer'); type(fixture, '#reg-phone', '+15550100009');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const first = http.expectOne('/api/admin/patients');
    expect(first.request.body.sex).toBeNull();
    expect(first.request.body.identityStatus).toBeUndefined();
    const oldKey = first.request.headers.get('Idempotency-Key');
    first.flush({ code: 'patients.invalid_request' }, { status: 400, statusText: 'Bad Request' });
    await settle();
    sex.value = 'female'; sex.dispatchEvent(new Event('change')); fixture.detectChanges();
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const recorded = http.expectOne('/api/admin/patients');
    expect(recorded.request.body.sex).toBe('female');
    expect(recorded.request.headers.get('Idempotency-Key')).not.toBe(oldKey);
    recorded.flush({ code: 'patients.invalid_request' }, { status: 400, statusText: 'Bad Request' }); await settle();
  });

  it('uses clearSex when removing a previously recorded sex from an unconfirmed profile', async () => {
    configure({ id: 'p-1' }); await signIn(['patients.read', 'patients.write']);
    const fixture = TestBed.createComponent(AdminPatientProfilePage); fixture.detectChanges();
    http.expectOne('/api/admin/patients/p-1/profile').flush({ ...PROFILE, sex: 'male' });
    await settle(); fixture.detectChanges();
    button(fixture, 'تعديل البيانات')!.click(); fixture.detectChanges();
    const sex = element(fixture).querySelector<HTMLSelectElement>('#edit-sex')!;
    expect(sex.value).toBe('male'); sex.value = ''; sex.dispatchEvent(new Event('change')); fixture.detectChanges();
    element(fixture).querySelector('.profile__form')!.dispatchEvent(new Event('submit'));
    const request = http.expectOne('/api/admin/patients/p-1/demographics');
    expect(request.request.body).toEqual(expect.objectContaining({ sex: null, clearSex: true, expectedVersion: 3 }));
    request.flush({}); await settle();
    http.expectOne('/api/admin/patients/p-1/profile').flush({ ...PROFILE, sex: null, patient: { ...RECORD, version: 4 } }); await settle();
  });

  it('locks confirmed DOB and sex while preserving ordinary email and address editing', async () => {
    configure({ id: 'p-1' }); await signIn(['patients.read', 'patients.write']);
    const fixture = TestBed.createComponent(AdminPatientProfilePage); fixture.detectChanges();
    const confirmed = { ...PROFILE, dateOfBirth: '2000-02-03', dobPrecision: 'exact', sex: 'female', patient: { ...RECORD, identityStatus: 'verified' } };
    http.expectOne('/api/admin/patients/p-1/profile').flush(confirmed);
    await settle(); fixture.detectChanges(); button(fixture, 'تعديل البيانات')!.click(); fixture.detectChanges();
    expect(element(fixture).querySelector<HTMLInputElement>('#edit-dob')!.disabled).toBe(true);
    expect(element(fixture).querySelector<HTMLSelectElement>('#edit-sex')!.disabled).toBe(true);
    type(fixture, '#edit-email', 'fictional@example.invalid');
    element(fixture).querySelector('.profile__form')!.dispatchEvent(new Event('submit'));
    const request = http.expectOne('/api/admin/patients/p-1/demographics');
    expect(request.request.body).toEqual(expect.objectContaining({ dateOfBirth: '2000-02-03', dobPrecision: 'exact', sex: 'female', clearSex: false, email: 'fictional@example.invalid' }));
    request.flush({}); await settle();
    http.expectOne('/api/admin/patients/p-1/profile').flush({ ...confirmed, patient: { ...confirmed.patient, version: 4 } }); await settle();
  });

  it('never guesses an age and flags an estimated one', () => {
    expect(profileAgeText({ ageStatus: 'unknown', dobPrecision: null, patient: RECORD })).toBe('العمر غير معروف');
    expect(profileAgeText({ ageStatus: 'unavailable', dobPrecision: 'exact', patient: RECORD })).toBe('العمر غير متاح الآن');
    expect(profileAgeText({ ageStatus: 'known', dobPrecision: 'estimated', patient: { ...RECORD, ageYears: 41 } })).toBe('العمر 41 تقريبًا');
  });
});
