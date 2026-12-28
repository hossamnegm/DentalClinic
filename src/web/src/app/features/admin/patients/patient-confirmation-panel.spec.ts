import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Component } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { TEST_SESSION, settle } from '../../../testing/admin-testing';
import { AdminAuth, AdminPermission } from '../auth/admin-auth';
import { ConfirmationEvent } from './confirmation-api';
import { PatientProfile } from './directory-api';
import { PatientConfirmationPanel } from './patient-confirmation-panel';

@Component({ template: '' })
class TestLoginPage {}

const PROFILE: PatientProfile = {
  patient: { id: 'p-1', recordNumber: 'P-0000013', fullName: 'Fictional Patient', identityStatus: 'unverified', ageYears: 30, version: 3 },
  recordStatus: 'active', canonicalPatientId: 'p-1', canonicalRecordNumber: null,
  dateOfBirth: '2000-02-03', dobPrecision: 'exact', ageStatus: 'known', sex: 'female', patientConfirmationEnabled: true,
  email: null, address: null, createdAtUtc: '2030-01-01T08:00:00Z', contacts: [], selfServicePhones: [],
  relationships: [], relatedToThisRecord: [], clusterMembers: [], merges: [], phoneSharingEnabled: false,
};
const EVENT: ConfirmationEvent = {
  id: 'event-1', patientVersion: 3, action: 'verified', method: 'in_person_patient_confirmation', inPersonConfirmed: true,
  fullName: 'Fictional Patient', dateOfBirth: '2000-02-03', dobPrecision: 'exact', sex: 'female',
  reasonCode: null, reason: null, note: null, actorStaffId: 'staff-1', createdAtUtc: '2030-01-01T08:00:00Z',
};
const PERMISSIONS: AdminPermission[] = ['patients.read', 'patients.write', 'patients.identity.attest'];
const BASE = '/api/admin/patients/p-1/identity-verification';
const RESULT = { eventId: 'event-1', version: 4, identityStatus: 'verified', reviewCaseId: null, replayed: false };

describe('V-2 in-person patient confirmation', () => {
  let http: HttpTestingController;
  let fixture: ComponentFixture<PatientConfirmationPanel>;
  const element = () => fixture.nativeElement as HTMLElement;
  const text = () => element().textContent ?? '';
  const buttons = () => Array.from(element().querySelectorAll('button'));
  const button = (label: string) => buttons().find(b => b.textContent?.trim() === label);
  const save = () => element().querySelector<HTMLButtonElement>('dialog button[type=submit]')!;

  beforeEach(() => {
    TestBed.configureTestingModule({
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([{ path: 'admin/login', component: TestLoginPage }])],
    });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => { fixture?.destroy(); http.verify(); });

  async function mount(profile = PROFILE, permissions = PERMISSIONS, roles = ['doctor']): Promise<void> {
    const pending = TestBed.inject(AdminAuth).ensureSession();
    http.expectOne('/api/admin/auth/me').flush({ ...TEST_SESSION, permissions, roles });
    await pending;
    fixture = TestBed.createComponent(PatientConfirmationPanel);
    fixture.componentRef.setInput('profile', profile);
    fixture.detectChanges();
    await settle();
    http.match(r => r.url === BASE + 's').forEach(r => r.flush({ items: [EVENT], nextCursor: null }));
    await settle();
    fixture.detectChanges();
    // jsdom omits native dialog methods. Modal focus trapping and Escape still require a real-browser check.
    const dialog = element().querySelector('dialog');
    if (dialog && !dialog.showModal) {
      dialog.showModal = function () { this.open = true; };
      dialog.close = function () { this.open = false; this.dispatchEvent(new Event('close')); };
    }
  }

  function change(selector: string, value: string, event = 'input'): void {
    const control = element().querySelector<HTMLInputElement>(selector)!;
    control.value = value;
    control.dispatchEvent(new Event(event));
    fixture.detectChanges();
  }

  function present(): void {
    const box = element().querySelector<HTMLInputElement>('#confirmation-present')!;
    box.checked = true;
    box.dispatchEvent(new Event('change'));
    fixture.detectChanges();
  }

  function open(label = 'تأكيد بيانات المريض'): void { button(label)!.click(); fixture.detectChanges(); }
  function submit(): void { element().querySelector('dialog form')!.dispatchEvent(new Event('submit', { cancelable: true })); fixture.detectChanges(); }
  async function finish(): Promise<void> { await settle(); fixture.detectChanges(); }

  for (const role of ['doctor', 'clinic_admin']) {
    it(`${role} confirms only after explicitly attesting presence, with a version and idempotency key`, async () => {
      await mount(PROFILE, PERMISSIONS, [role]);
      const updated = vi.fn(); fixture.componentInstance.updated.subscribe(updated);
      open();
      expect(save().disabled).toBe(true);
      expect(element().querySelector('#confirmation-name')).toBeNull(); // confirmation shows stored details read-only
      expect(text()).toContain('Fictional Patient');
      present();
      change('#confirmation-note', 'Synthetic note');
      submit(); submit(); // no double write
      const request = http.expectOne(BASE);
      expect(request.request.headers.get('Idempotency-Key')).toBeTruthy();
      expect(request.request.body).toEqual({
        expectedVersion: 3, method: 'in_person_patient_confirmation', inPersonConfirmed: true,
        fullName: 'Fictional Patient', dateOfBirth: '2000-02-03', dobPrecision: 'exact', sex: 'female', note: 'Synthetic note',
      });
      request.flush(RESULT);
      await finish();
      expect(updated).toHaveBeenCalledOnce();
      expect(element().querySelector('dialog')!.open).toBe(false);
      expect(text()).toContain('تم حفظ إجراء تأكيد البيانات.');
    });
  }

  it('reception sees the status with no confirmation controls or evidence requests', async () => {
    await mount(PROFILE, ['patients.read', 'patients.write', 'patients.identity.verify'], ['receptionist']);
    expect(text()).toContain('لم يتم تأكيد بيانات المريض');
    expect(buttons()).toEqual([]);
    http.expectNone(r => r.url.startsWith(BASE));
  });

  it('owner sees no panel or protected requests', async () => {
    await mount(PROFILE, ['audit.read', 'accounts.manage'], ['owner']);
    expect(element().querySelector('section')).toBeNull();
    http.expectNone(r => r.url.startsWith(BASE));
  });

  for (const gate of [false, undefined]) {
    it(`gate ${gate} fails closed and offers no confirmation write`, async () => {
      await mount({ ...PROFILE, patientConfirmationEnabled: gate });
      expect(text()).toContain('تأكيد بيانات المريض غير مفعّل');
      expect(button('تأكيد بيانات المريض')).toBeUndefined();
      expect(button('تسجيل عدم تطابق')).toBeUndefined();
      http.expectNone(r => r.url.startsWith(BASE));
    });
  }

  for (const incomplete of [{ sex: null }, { dateOfBirth: null }, { dobPrecision: 'estimated' as const }]) {
    it(`blocks incomplete or estimated details (${Object.keys(incomplete)[0]}) without silently completing them`, async () => {
      await mount({ ...PROFILE, ...incomplete });
      const edit = vi.fn(); fixture.componentInstance.editDemographics.subscribe(edit);
      open(); present(); submit();
      expect(save().disabled).toBe(true);
      http.expectNone(BASE);
      element().querySelector<HTMLButtonElement>('dialog button[type=button]')!.click();
      expect(edit).toHaveBeenCalledOnce();
      expect(element().querySelector('dialog')!.open).toBe(false);
    });
  }

  for (const profile of [{ ...PROFILE, recordStatus: 'archived' as const }, { ...PROFILE, recordStatus: 'merged' as const }, { ...PROFILE, patient: { ...PROFILE.patient, identityStatus: 'quarantined' as const } }]) {
    it(`does not confirm ${profile.recordStatus}/${profile.patient.identityStatus} records`, async () => {
      await mount(profile);
      expect(button('تأكيد بيانات المريض')).toBeUndefined();
      expect(button('تسجيل عدم تطابق')).toBeUndefined();
    });
  }

  it('corrects confirmed fields through the dedicated endpoint and requires a reason and renewed presence', async () => {
    await mount({ ...PROFILE, patient: { ...PROFILE.patient, identityStatus: 'verified' } });
    expect(button('تأكيد بيانات المريض')).toBeUndefined();
    open('تصحيح بيانات مؤكَّدة');
    change('#confirmation-name', 'Fictional Corrected');
    change('#confirmation-reason', 'Synthetic correction');
    expect(save().disabled).toBe(true);
    present(); submit();
    const request = http.expectOne(BASE + '/correction');
    expect(request.request.body).toEqual(expect.objectContaining({ expectedVersion: 3, fullName: 'Fictional Corrected', reason: 'Synthetic correction', inPersonConfirmed: true, dobPrecision: 'exact' }));
    http.expectNone(r => r.url.endsWith('/demographics'));
    request.flush(RESULT); await finish();
  });

  it('allows revocation, including on an archived confirmed record, with a required reason', async () => {
    await mount({ ...PROFILE, recordStatus: 'archived', patient: { ...PROFILE.patient, identityStatus: 'verified' } });
    expect(button('تصحيح بيانات مؤكَّدة')).toBeUndefined();
    open('إلغاء التأكيد');
    expect(save().disabled).toBe(true);
    change('#confirmation-reason', 'Synthetic revocation'); submit();
    const request = http.expectOne(BASE + '/revocation');
    expect(request.request.body).toEqual({ expectedVersion: 3, reason: 'Synthetic revocation' });
    request.flush({ ...RESULT, identityStatus: 'unverified' }); await finish();
  });

  it('records a mismatch without confirming and requires a note for other', async () => {
    await mount();
    open('تسجيل عدم تطابق');
    change('#confirmation-reason-code', 'other', 'change');
    expect(save().disabled).toBe(true);
    change('#confirmation-note', 'Synthetic mismatch'); submit();
    const request = http.expectOne(BASE + '/rejection');
    expect(request.request.body).toEqual({ expectedVersion: 3, reasonCode: 'other', note: 'Synthetic mismatch' });
    expect(request.request.body.inPersonConfirmed).toBeUndefined();
    request.flush({ ...RESULT, identityStatus: 'unverified', reviewCaseId: 'case-1' }); await finish();
    expect(text()).toContain('قائمة المراجعة');
  });

  it('does not reject a confirmed record before revoking it', async () => {
    await mount({ ...PROFILE, patient: { ...PROFILE.patient, identityStatus: 'verified' } });
    expect(button('تسجيل عدم تطابق')).toBeUndefined();
    expect(text()).toContain('ألغِ التأكيد أولًا');
  });

  it('retains the same idempotency key for an explicit retry after an uncertain response', async () => {
    await mount(); open(); present(); submit();
    const first = http.expectOne(BASE); const key = first.request.headers.get('Idempotency-Key'); const body = first.request.body;
    first.flush({}, { status: 503, statusText: 'Unavailable' }); await finish();
    http.expectNone(BASE); // no automatic retry
    submit(); const retry = http.expectOne(BASE);
    expect(retry.request.headers.get('Idempotency-Key')).toBe(key);
    expect(retry.request.body).toEqual(body);
    retry.flush({ ...RESULT, replayed: true }); await finish();
  });

  it('uses a new key if a failed form is edited before retrying', async () => {
    await mount(); open(); present(); submit();
    const first = http.expectOne(BASE); const key = first.request.headers.get('Idempotency-Key');
    first.flush({}, { status: 503, statusText: 'Unavailable' }); await finish();
    change('#confirmation-note', 'Changed synthetic note'); submit();
    const changed = http.expectOne(BASE);
    expect(changed.request.headers.get('Idempotency-Key')).not.toBe(key);
    changed.flush(RESULT); await finish();
  });

  it('focuses a safe error and requires reload after a stale version, without silently resubmitting', async () => {
    await mount(); const updated = vi.fn(); fixture.componentInstance.updated.subscribe(updated);
    open(); present(); submit();
    http.expectOne(BASE).flush({ code: 'patients.version_mismatch', detail: 'Sensitive server detail' }, { status: 409, statusText: 'Conflict' });
    await finish();
    expect(save().disabled).toBe(true);
    expect(text()).not.toContain('Sensitive server detail');
    expect(document.activeElement).toBe(element().querySelector('[role=alert]'));
    submit(); http.expectNone(BASE);
    button('إعادة تحميل السجل')!.click();
    expect(updated).toHaveBeenCalledOnce();
  });

  it('stops writing when the server reports a disabled gate despite an older profile', async () => {
    await mount(); open(); present(); submit();
    http.expectOne(BASE).flush({ code: 'patients.verification_disabled' }, { status: 409, statusText: 'Conflict' });
    await finish();
    expect(text()).toContain('تأكيد بيانات المريض غير مفعّل');
    expect(save().disabled).toBe(true);
    submit(); http.expectNone(BASE);
  });

  it('pages evidence with a bounded limit and an opaque cursor, showing the last confirmation and actor', async () => {
    await mount({ ...PROFILE, patient: { ...PROFILE.patient, identityStatus: 'verified' } });
    expect(text()).toContain('آخر تأكيد'); expect(text()).toContain('staff-1');
    button('عرض سجل التأكيد')!.click();
    const first = http.expectOne(r => r.url === BASE + 's');
    expect(first.request.params.get('limit')).toBe('20');
    first.flush({ items: [EVENT], nextCursor: 'opaque-cursor' }); await finish();
    button('المزيد من سجل التأكيد')!.click();
    const next = http.expectOne(r => r.url === BASE + 's');
    expect(next.request.params.get('cursor')).toBe('opaque-cursor');
    next.flush({ items: [{ ...EVENT, id: 'event-older', action: 'rejected', fullName: null }], nextCursor: null }); await finish();
    expect(element().querySelectorAll('.confirmation__history li')).toHaveLength(2);
    expect(button('المزيد من سجل التأكيد')).toBeUndefined();
  });

  it('discards a late history response and all form data when the record changes', async () => {
    await mount(); open(); present(); change('#confirmation-note', 'Private draft');
    button('عرض سجل التأكيد')!.click();
    const old = http.expectOne(r => r.url === BASE + 's');
    fixture.componentRef.setInput('profile', { ...PROFILE, patient: { ...PROFILE.patient, id: 'p-2', fullName: 'Other Fictional Patient' } });
    fixture.detectChanges(); await finish();
    old.flush({ items: [EVENT], nextCursor: null }); await finish();
    expect(element().querySelector('dialog')!.open).toBe(false);
    expect(text()).not.toContain('Private draft');
    expect(text()).not.toContain('Fictional Patient');
    expect(text()).not.toContain('staff-1');
  });

  it('clears the panel on logout and ignores late responses without writing to browser storage', async () => {
    const storage = vi.spyOn(Storage.prototype, 'setItem');
    await mount(); open(); present(); change('#confirmation-note', 'Private draft'); submit();
    const pending = http.expectOne(BASE);
    expect(pending.request.urlWithParams).not.toContain('Fictional');
    expect(pending.request.urlWithParams).not.toContain('2000-02-03');
    TestBed.inject(AdminAuth).handleSessionEnded(); await finish();
    pending.flush(RESULT); await finish();
    expect(element().querySelector('section')).toBeNull();
    expect(storage).not.toHaveBeenCalled();
    storage.mockRestore();
  });
});
