import { HttpClient, HttpHeaders } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Observable, firstValueFrom } from 'rxjs';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { AdminDoctor, AdminService, AttemptKey, CLINIC_ADMIN, ServiceUpdateResult, clinicError, minutesLabel } from './clinic-admin-api';

interface ServiceForm {
  readonly name: string;
  readonly durationMinutes: string;
  readonly bufferMinutes: string;
  readonly price: string;
}

const EMPTY: ServiceForm = { name: '', durationMinutes: '', bufferMinutes: '0', price: '' };

/**
 * /admin/services: real services. Create (Idempotency-Key per attempt), edit with the loaded version, (de)activate.
 * Changing duration/buffer never changes booked appointments: the server reports how many keep their booked length.
 */
@Component({
  selector: 'dc-admin-services-page',
  imports: [EmptyState, Icon, RouterLink, SectionHeading],
  templateUrl: './admin-services-page.html',
  styleUrl: './clinic-admin.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminServicesPage {
  private readonly http = inject(HttpClient);
  private request = 0;
  private readonly createKey = new AttemptKey();

  protected readonly loading = signal(true);
  protected readonly loadFailed = signal(false);
  protected readonly services = signal<readonly AdminService[]>([]);
  protected readonly doctors = signal<readonly AdminDoctor[]>([]);
  protected readonly busy = signal<string | null>(null);
  protected readonly error = signal<{ message: string; stale: boolean; references: string[] } | null>(null);
  protected readonly notice = signal('');
  protected readonly form = signal<ServiceForm>(EMPTY);
  /** Service being edited (null = the form creates a new one). */
  protected readonly editingId = signal<string | null>(null);
  protected readonly confirming = signal<string | null>(null);
  protected readonly minutes = minutesLabel;

  protected readonly doctorName = computed(() => new Map(this.doctors().map((d) => [d.id, d.name] as const)));
  protected doctorsOf(service: AdminService): string {
    return service.doctorIds.length ? service.doctorIds.map((id) => this.doctorName().get(id) ?? '—').join('، ') : 'لا أحد بعد';
  }

  protected readonly editing = computed(() => this.services().find((s) => s.id === this.editingId()) ?? null);
  protected readonly dirty = computed(() => {
    const f = this.form();
    const e = this.editing();
    if (!e) return f.name.trim() !== '' || f.durationMinutes !== '' || f.price !== '';
    return f.name !== e.name || f.durationMinutes !== String(e.durationMinutes) || f.bufferMinutes !== String(e.bufferMinutes) || f.price !== (e.price?.toString() ?? '');
  });
  protected readonly lengthChanged = computed(() => {
    const e = this.editing();
    const f = this.form();
    return !!e && (f.durationMinutes !== String(e.durationMinutes) || f.bufferMinutes !== String(e.bufferMinutes));
  });

  constructor() {
    void this.load();
  }

  protected async load(): Promise<void> {
    const id = ++this.request;
    this.loading.set(true);
    this.loadFailed.set(false);
    try {
      const [services, doctors] = await Promise.all([
        firstValueFrom(this.http.get<{ items: AdminService[] }>(`${CLINIC_ADMIN}/services`)),
        firstValueFrom(this.http.get<{ items: AdminDoctor[] }>(`${CLINIC_ADMIN}/doctors`)),
      ]);
      if (id !== this.request) return;
      this.services.set(services.items);
      this.doctors.set(doctors.items);
    } catch {
      if (id === this.request) this.loadFailed.set(true);
    } finally {
      if (id === this.request) this.loading.set(false);
    }
  }

  protected setField(field: keyof ServiceForm, value: string): void {
    this.form.update((f) => ({ ...f, [field]: value }));
    this.createKey.reset();
  }

  protected edit(service: AdminService): void {
    this.editingId.set(service.id);
    this.form.set({
      name: service.name,
      durationMinutes: String(service.durationMinutes),
      bufferMinutes: String(service.bufferMinutes),
      price: service.price?.toString() ?? '',
    });
    this.error.set(null);
  }

  protected cancelEdit(): void {
    this.editingId.set(null);
    this.form.set(EMPTY);
  }

  protected async submit(event: Event): Promise<void> {
    event.preventDefault();
    const f = this.form();
    const duration = Number(f.durationMinutes);
    const buffer = Number(f.bufferMinutes);
    const price = f.price.trim() === '' ? null : Number(f.price);
    if (!f.name.trim() || !Number.isInteger(duration) || duration < 1 || duration > 720 || !Number.isInteger(buffer) || buffer < 0 || buffer > 240
      || (price !== null && (!Number.isFinite(price) || price < 0))) {
      this.error.set({ message: 'تحقّق من الاسم والمدة (1–720 دقيقة) ووقت الفاصل (0–240 دقيقة) والسعر (اختياري، رقم موجب).', stale: false, references: [] });
      return;
    }
    const body = { name: f.name.trim(), durationMinutes: duration, bufferMinutes: buffer, price };
    const editing = this.editing();
    if (editing) {
      await this.run(editing.id, '', () => this.http.put<ServiceUpdateResult>(`${CLINIC_ADMIN}/services/${editing.id}`, { ...body, expectedVersion: editing.version }), (result) => {
        // Server count of upcoming visits whose booked length differs from the NEW values (only those can't move).
        const other = (result as ServiceUpdateResult).upcomingAppointmentsWithOtherLength;
        return other > 0
          ? `تم حفظ الخدمة. ${other} موعدًا قادمًا محجوزًا بمدة مختلفة عن المدة الجديدة؛ يحتفظ بمدته ولا يمكن نقله إلى وقت آخر.`
          : 'تم حفظ الخدمة.';
      });
    } else {
      await this.run('create', 'تمت إضافة الخدمة.', () =>
        this.http.post(`${CLINIC_ADMIN}/services`, body, { headers: new HttpHeaders({ 'Idempotency-Key': this.createKey.get() }) }),
      );
    }
    if (!this.error()) {
      this.cancelEdit();
      this.createKey.reset();
    }
  }

  protected async setActive(service: AdminService, active: boolean): Promise<void> {
    this.confirming.set(null);
    await this.run(service.id, active ? 'تم تفعيل الخدمة.' : 'تم إيقاف الخدمة.', () =>
      this.http.post(`${CLINIC_ADMIN}/services/${service.id}/${active ? 'activate' : 'deactivate'}`, { expectedVersion: service.version }),
    );
  }

  private async run(target: string, success: string, call: () => Observable<unknown>, message?: (result: unknown) => string): Promise<void> {
    if (this.busy()) return;
    this.busy.set(target);
    this.error.set(null);
    this.notice.set('');
    try {
      const result = await firstValueFrom(call());
      this.notice.set(message ? message(result) : success);
      await this.load();
    } catch (error) {
      this.error.set(clinicError(error));
    } finally {
      this.busy.set(null);
    }
  }
}
