import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { AppointmentSubjectSection } from './appointment-subject';
import { PatientPicker } from './patient-picker';
import { ageText, PatientRecord } from './patients-api';

describe('EDHR-002B patient selection', () => {
  const record: PatientRecord = {
    id: 'p-1',
    recordNumber: 'P-0000013',
    fullName: 'Fictional Patient',
    identityStatus: 'unverified',
    ageYears: null,
    version: 1,
  };
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
    http = TestBed.inject(HttpTestingController);
  });

  afterEach(() => http.verify());

  const text = (fixture: ComponentFixture<unknown>) => (fixture.nativeElement as HTMLElement).textContent ?? '';
  const settle = async (fixture: ComponentFixture<unknown>) => {
    await fixture.whenStable();
    fixture.detectChanges();
  };

  it('shows an unknown age honestly', () => {
    expect(ageText(record)).toBe('العمر غير معروف');
  });

  it('looks a phone up only on request, sends it in the body and drops the results when the phone changes', async () => {
    const fixture = TestBed.createComponent(PatientPicker);
    fixture.componentRef.setInput('phone', '+15550100001');
    fixture.detectChanges();
    http.expectNone('/api/admin/patients/lookup');

    (fixture.nativeElement.querySelector('button') as HTMLButtonElement).click();
    const request = http.expectOne('/api/admin/patients/lookup');
    expect(request.request.method).toBe('POST');
    expect(request.request.urlWithParams).not.toContain('15550100001');
    expect(request.request.body).toEqual({ phone: '+15550100001' });
    request.flush({ items: [{ patient: record, onlineSelfService: false }], truncated: false, phoneSharingEnabled: false });
    await settle(fixture);
    expect(text(fixture)).toContain('P-0000013');
    expect(text(fixture)).toContain('العمر غير معروف');

    fixture.componentRef.setInput('phone', '+15550100002');
    await settle(fixture);
    expect(text(fixture)).not.toContain('Fictional Patient');
  });

  it('labels a booking without a recorded subject as unconfirmed and offers assignment only when the server allows it', () => {
    const fixture = TestBed.createComponent(AppointmentSubjectSection);
    fixture.componentRef.setInput('reference', 'DC-AAAAA-BBBBB');
    fixture.componentRef.setInput('bookingPatientId', 'p-1');
    fixture.componentRef.setInput('subject', { state: 'unconfirmed', sequence: 0, patient: null, canAssign: false, history: [] });
    fixture.detectChanges();

    expect(text(fixture)).toContain('غير مؤكّد');
    expect(fixture.nativeElement.querySelector('button')).toBeNull();
  });
});
