import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { TEST_SESSION, settle } from '../../../testing/admin-testing';
import { AdminAuth, AdminPermission } from '../auth/admin-auth';
import { AdminPatientReviewsPage } from './admin-patient-reviews-page';
import { AdminPatientsPage } from './admin-patients-page';
import { PatientRecord, REVIEW_KIND_LABEL, ReviewCase, reviewTitle } from './patients-api';

describe('EDHR-002B patient pages', () => {
  const record: PatientRecord = {
    id: 'p-1',
    recordNumber: 'P-0000013',
    fullName: 'Fictional Patient',
    identityStatus: 'unverified',
    ageYears: null,
    version: 3,
  };
  const detail = {
    patient: record,
    phones: [{ phone: '+15550100001', isContact: true, isPrimaryContact: true, onlineSelfService: true }],
  };
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  async function signIn(permissions: readonly AdminPermission[]): Promise<void> {
    const session = TestBed.inject(AdminAuth).ensureSession();
    http.expectOne('/api/admin/auth/me').flush({ ...TEST_SESSION, permissions });
    await session;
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

  async function openRecord(fixture: ComponentFixture<AdminPatientsPage>, loaded = detail): Promise<void> {
    fixture.detectChanges();
    type(fixture, '#patients-phone', '+15550100001');
    await settle();
    button(fixture, 'ابحث عن سجلات هذا الرقم')!.click();
    http
      .expectOne('/api/admin/patients/lookup')
      .flush({ items: [{ patient: record, onlineSelfService: true }], truncated: false, phoneSharingEnabled: false });
    await settle();
    fixture.detectChanges();
    (element(fixture).querySelector('input[type="radio"]') as HTMLInputElement).dispatchEvent(new Event('change'));
    http.expectOne('/api/admin/patients/p-1').flush(loaded);
    await settle();
    fixture.detectChanges();
  }

  it('lists inside the change form the numbers that will keep managing the bookings', async () => {
    await signIn(['patients.read', 'patients.channel.manage']);
    const fixture = TestBed.createComponent(AdminPatientsPage);
    await openRecord(fixture, {
      patient: record,
      phones: [
        { phone: '+15550100001', isContact: true, isPrimaryContact: true, onlineSelfService: true },
        { phone: '+15550100003', isContact: false, isPrimaryContact: false, onlineSelfService: true },
        { phone: '+15550100004', isContact: true, isPrimaryContact: false, onlineSelfService: false },
      ],
    });
    button(fixture, 'تغيير رقم الجوال')!.click();
    fixture.detectChanges();
    const kept = () => Array.from(element(fixture).querySelectorAll('.patients__kept li')).map((li) => li.textContent!.trim());

    type(fixture, '#new-phone', '+15550100002');
    expect(kept()).toEqual(['+15550100001', '+15550100003']); // a contact without a grant is never listed

    type(fixture, '#old-phone', '+1 555 010 0001'); // replacing a granted number takes it off the list
    expect(kept()).toEqual(['+15550100003']);

    const keep = element(fixture).querySelector('.patients__action input[type="checkbox"]') as HTMLInputElement;
    keep.checked = true;
    keep.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(kept()).toEqual(['+15550100001', '+15550100003']);

    type(fixture, '#new-phone', '+15550100003'); // the number being set is not listed as an older one
    expect(kept()).toEqual(['+15550100001']);
  });

  it('hides legacy name correction and quarantine on a confirmed record without attest permission', async () => {
    await signIn(['patients.read', 'patients.identity.verify']);
    const fixture = TestBed.createComponent(AdminPatientsPage);
    await openRecord(fixture, { ...detail, patient: { ...record, identityStatus: 'verified' } });
    expect(text(fixture)).toContain('تم تأكيد بيانات المريض');
    expect(button(fixture, 'تصحيح الاسم')).toBeUndefined();
    expect(button(fixture, 'عزل السجل للمراجعة')).toBeUndefined();
  });

  it('offers only the actions the signed-in permissions allow', async () => {
    await signIn(['patients.read']);
    const fixture = TestBed.createComponent(AdminPatientsPage);

    await openRecord(fixture);

    expect(text(fixture)).toContain('P-0000013');
    expect(button(fixture, 'تصحيح الاسم')).toBeUndefined();
    expect(button(fixture, 'تغيير رقم الجوال')).toBeUndefined();
    expect(button(fixture, 'انتقل هذا الرقم إلى شخص آخر')).toBeUndefined();
  });

  it('sends a name correction only after the in-person confirmation, with the loaded version', async () => {
    await signIn(['patients.read', 'patients.identity.verify']);
    const fixture = TestBed.createComponent(AdminPatientsPage);
    await openRecord(fixture);

    button(fixture, 'تصحيح الاسم')!.click();
    fixture.detectChanges();
    type(fixture, '#new-name', 'Corrected Patient');
    type(fixture, '#action-reason', 'Synthetic spelling');
    expect(button(fixture, 'حفظ')!.disabled).toBe(true);

    const confirmation = element(fixture).querySelector('.patients__action input[type="checkbox"]') as HTMLInputElement;
    confirmation.checked = true;
    confirmation.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));

    // The anti-forgery token is added by the app's interceptor, which this component test does not install.
    const request = http.expectOne('/api/admin/patients/p-1/name-correction');
    expect(request.request.body).toEqual({
      newName: 'Corrected Patient',
      reason: 'Synthetic spelling',
      expectedVersion: 3,
      confirmedInPerson: true,
    });
    request.flush({ code: 'patients.version_mismatch' }, { status: 409, statusText: 'Conflict' });
    await settle();
    http.expectOne('/api/admin/patients/p-1').flush({ ...detail, patient: { ...record, version: 4 } });
    await settle();
    fixture.detectChanges();
    // The record is read again and the lookup results found before the conflict are gone.
    expect(element(fixture).querySelector('[role="alert"]')!.textContent).toContain('تغيّر السجل');
    expect(element(fixture).querySelector('input[type="radio"]')).toBeNull();
    expect(element(fixture).querySelector('form')).toBeNull();

    button(fixture, 'تصحيح الاسم')!.click();
    fixture.detectChanges();
    type(fixture, '#new-name', 'Corrected Patient');
    type(fixture, '#action-reason', 'Synthetic spelling');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const retry = http.expectOne('/api/admin/patients/p-1/name-correction');
    expect(retry.request.body.expectedVersion).toBe(4);
    retry.flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    http.expectOne('/api/admin/patients/p-1').flush(detail);
  });

  it('drops the lookup results after a saved phone change, so a revoked number is not shown as active', async () => {
    await signIn(['patients.read', 'patients.channel.manage']);
    const fixture = TestBed.createComponent(AdminPatientsPage);
    await openRecord(fixture);
    expect(text(fixture)).toContain('هذا الرقم يدير حجوزاته');

    button(fixture, 'تغيير رقم الجوال')!.click();
    fixture.detectChanges();
    type(fixture, '#old-phone', '+15550100001');
    type(fixture, '#new-phone', '+15550100002');
    type(fixture, '#action-reason', 'Synthetic change');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    http.expectOne('/api/admin/patients/p-1/phone-change').flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    http.expectOne('/api/admin/patients/p-1').flush({
      patient: { ...record, version: 4 },
      phones: [{ phone: '+15550100002', isContact: true, isPrimaryContact: true, onlineSelfService: true }],
    });
    await settle();
    fixture.detectChanges();

    expect(text(fixture)).not.toContain('هذا الرقم يدير حجوزاته');
    expect(text(fixture)).toContain('+15550100002');
  });

  it('explains a refused phone change that would silently keep another number', async () => {
    await signIn(['patients.read', 'patients.channel.manage']);
    const fixture = TestBed.createComponent(AdminPatientsPage);
    await openRecord(fixture);

    button(fixture, 'تغيير رقم الجوال')!.click();
    fixture.detectChanges();
    type(fixture, '#new-phone', '+15550100002');
    type(fixture, '#action-reason', 'Synthetic addition');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const request = http.expectOne('/api/admin/patients/p-1/phone-change');
    expect(request.request.body.keepOldGrant).toBe(false);
    request.flush({ code: 'patients.grant_decision_required' }, { status: 409, statusText: 'Conflict' });
    await settle();
    fixture.detectChanges();

    expect(element(fixture).querySelector('[role="alert"]')!.textContent).toContain('يوجد رقم آخر يدير حجوزات هذا السجل');
    expect(element(fixture).querySelector('form')).not.toBeNull();
  });

  it('titles a contact-only duplicate case by its signal, not as a legacy record', () => {
    const item = { kind: 'legacy_ambiguous', signal: 'contact_only_record' } as ReviewCase;

    expect(reviewTitle(item)).toContain('جهة اتصال');
    expect(reviewTitle({ ...item, signal: 'booking_signals' })).toBe(REVIEW_KIND_LABEL.legacy_ambiguous);
  });

  it('closes a review case with the case version and reloads the queue', async () => {
    const item = {
      id: 'c-1',
      kind: 'name_mismatch',
      signal: 'name_mismatch',
      status: 'open',
      patient: record,
      phone: '+15550100001',
      declaredName: 'Typed Name',
      note: null,
      occurrences: 2,
      openedAtUtc: '2030-01-05T10:00:00Z',
      version: 2,
    };
    const fixture = TestBed.createComponent(AdminPatientReviewsPage);
    fixture.detectChanges();
    http.expectOne('/api/admin/patients/review-cases').flush({ items: [item], nextCursor: null });
    await settle();
    fixture.detectChanges();
    expect(text(fixture)).toContain('Typed Name');
    // DEC-012: the phone stays left-to-right inside the Arabic queue ("+" before the digits).
    const phone = Array.from(element(fixture).querySelectorAll('.reviews bdi')).find((b) => b.textContent === '+15550100001');
    expect(phone?.getAttribute('dir')).toBe('ltr');
    expect(phone?.classList.contains('dc-ltr')).toBe(true);

    button(fixture, 'إغلاق الحالة')!.click();
    fixture.detectChanges();
    expect(button(fixture, 'حفظ')!.disabled).toBe(true);
    type(fixture, '#resolution-reason', 'Synthetic review');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));

    const stale = http.expectOne('/api/admin/patients/review-cases/c-1/resolution');
    expect(stale.request.body).toEqual({ resolution: 'reviewed', reason: 'Synthetic review', expectedVersion: 2 });
    stale.flush({ code: 'patients.version_mismatch' }, { status: 409, statusText: 'Conflict' });
    await settle();
    // The queue is read again, so the next attempt carries the current version.
    http.expectOne('/api/admin/patients/review-cases').flush({ items: [{ ...item, version: 3 }], nextCursor: null });
    await settle();
    fixture.detectChanges();
    expect(element(fixture).querySelector('form')).toBeNull();

    button(fixture, 'إغلاق الحالة')!.click();
    fixture.detectChanges();
    type(fixture, '#resolution-reason', 'Synthetic review');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));
    const request = http.expectOne('/api/admin/patients/review-cases/c-1/resolution');
    expect(request.request.body.expectedVersion).toBe(3);
    request.flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    http.expectOne('/api/admin/patients/review-cases').flush({ items: [], nextCursor: null });
    await settle();
    fixture.detectChanges();
    expect(text(fixture)).toContain('لا توجد حالات مفتوحة');
  });
});
