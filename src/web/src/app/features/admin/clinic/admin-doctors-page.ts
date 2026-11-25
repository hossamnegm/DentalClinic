import { HttpClient, HttpHeaders } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { AdminDoctor, AdminService, AttemptKey, CLINIC_ADMIN, clinicError } from './clinic-admin-api';

/**
 * /admin/doctors: real doctors from the server. Create (Idempotency-Key per attempt), rename and (de)activate with the
 * loaded version, and assign services. Every change re-reads from the server; nothing is shown as saved early.
 */
@Component({
  selector: 'dc-admin-doctors-page',
  imports: [EmptyState, Icon, RouterLink, SectionHeading],
  templateUrl: './admin-doctors-page.html',
  styleUrl: './clinic-admin.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminDoctorsPage {
  private readonly http = inject(HttpClient);
  private request = 0;
  private readonly createKey = new AttemptKey();

  protected readonly loading = signal(true);
  protected readonly loadFailed = signal(false);
  protected readonly doctors = signal<readonly AdminDoctor[]>([]);
  protected readonly services = signal<readonly AdminService[]>([]);
  protected readonly busy = signal<string | null>(null);
  protected readonly error = signal<{ message: string; stale: boolean; references: string[] } | null>(null);
  protected readonly notice = signal('');
  protected readonly newName = signal('');
  protected readonly editing = signal<{ id: string; name: string } | null>(null);
  protected readonly confirming = signal<string | null>(null);

  protected readonly serviceName = computed(() => new Map(this.services().map((s) => [s.id, s.name] as const)));

  constructor() {
    void this.load();
  }

  protected async load(): Promise<void> {
    const id = ++this.request;
    this.loading.set(true);
    this.loadFailed.set(false);
    try {
      const [doctors, services] = await Promise.all([
        firstValueFrom(this.http.get<{ items: AdminDoctor[] }>(`${CLINIC_ADMIN}/doctors`)),
        firstValueFrom(this.http.get<{ items: AdminService[] }>(`${CLINIC_ADMIN}/services`)),
      ]);
      if (id !== this.request) return; // a newer load superseded this one
      this.doctors.set(doctors.items);
      this.services.set(services.items);
    } catch {
      if (id === this.request) this.loadFailed.set(true);
    } finally {
      if (id === this.request) this.loading.set(false);
    }
  }

  protected setNewName(value: string): void {
    this.newName.set(value);
    this.createKey.reset();
  }

  protected async create(event: Event): Promise<void> {
    event.preventDefault();
    const name = this.newName().trim();
    if (!name) {
      this.error.set({ message: 'اكتب اسم الطبيب.', stale: false, references: [] });
      return;
    }
    await this.run('create', 'تمت إضافة الطبيب.', () =>
      this.http.post(`${CLINIC_ADMIN}/doctors`, { name }, { headers: new HttpHeaders({ 'Idempotency-Key': this.createKey.get() }) }),
    );
    if (!this.error()) {
      this.newName.set('');
      this.createKey.reset();
    }
  }

  protected startRename(doctor: AdminDoctor): void {
    this.editing.set({ id: doctor.id, name: doctor.name });
  }

  protected setEditName(value: string): void {
    const current = this.editing();
    if (current) this.editing.set({ ...current, name: value });
  }

  protected async saveRename(event: Event, doctor: AdminDoctor): Promise<void> {
    event.preventDefault();
    const name = this.editing()?.name.trim() ?? '';
    if (!name) {
      this.error.set({ message: 'اكتب اسم الطبيب.', stale: false, references: [] });
      return;
    }
    await this.run(doctor.id, 'تم حفظ الاسم.', () =>
      this.http.put(`${CLINIC_ADMIN}/doctors/${doctor.id}`, { name, expectedVersion: doctor.version }),
    );
    if (!this.error()) this.editing.set(null);
  }

  protected async setActive(doctor: AdminDoctor, active: boolean): Promise<void> {
    this.confirming.set(null);
    await this.run(doctor.id, active ? 'تم تفعيل الطبيب.' : 'تم إيقاف الطبيب.', () =>
      this.http.post(`${CLINIC_ADMIN}/doctors/${doctor.id}/${active ? 'activate' : 'deactivate'}`, { expectedVersion: doctor.version }),
    );
  }

  protected async toggleService(doctor: AdminDoctor, serviceId: string, assign: boolean): Promise<void> {
    const url = `${CLINIC_ADMIN}/doctors/${doctor.id}/services/${serviceId}`;
    await this.run(doctor.id, assign ? 'تم ربط الخدمة بالطبيب.' : 'تم فصل الخدمة عن الطبيب.', () =>
      assign ? this.http.put(url, null) : this.http.delete(url),
    );
  }

  /** One change at a time; on success reload from the server, on failure keep the form and explain. */
  private async run(target: string, success: string, call: () => import('rxjs').Observable<unknown>): Promise<void> {
    if (this.busy()) return;
    this.busy.set(target);
    this.error.set(null);
    this.notice.set('');
    try {
      await firstValueFrom(call());
      this.notice.set(success);
      await this.load();
    } catch (error) {
      this.error.set(clinicError(error));
    } finally {
      this.busy.set(null);
    }
  }
}
