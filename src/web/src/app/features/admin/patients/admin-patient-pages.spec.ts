import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { TEST_SESSION, settle } from '../../../testing/admin-testing';
import { AdminAuth, AdminPermission } from '../auth/admin-auth';
import { AdminPatientReviewsPage } from './admin-patient-reviews-page';
import { AdminPatientsPage } from './admin-patients-page';
import { PatientRecord } from './patients-api';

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

  async function openRecord(fixture: ComponentFixture<AdminPatientsPage>): Promise<void> {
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
    http.expectOne('/api/admin/patients/p-1').flush(detail);
    await settle();
    fixture.detectChanges();
  }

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
    fixture.detectChanges();
    expect(element(fixture).querySelector('[role="alert"]')!.textContent).toContain('تغيّر السجل');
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

    button(fixture, 'إغلاق الحالة')!.click();
    fixture.detectChanges();
    expect(button(fixture, 'حفظ')!.disabled).toBe(true);
    type(fixture, '#resolution-reason', 'Synthetic review');
    element(fixture).querySelector('form')!.dispatchEvent(new Event('submit'));

    const request = http.expectOne('/api/admin/patients/review-cases/c-1/resolution');
    expect(request.request.body).toEqual({ resolution: 'reviewed', reason: 'Synthetic review', expectedVersion: 2 });
    request.flush(null, { status: 204, statusText: 'No Content' });
    await settle();
    http.expectOne('/api/admin/patients/review-cases').flush({ items: [], nextCursor: null });
    await settle();
    fixture.detectChanges();
    expect(text(fixture)).toContain('لا توجد حالات مفتوحة');
  });
});
