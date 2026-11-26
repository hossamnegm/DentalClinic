import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import {
  BOOKING_SETTINGS_URL,
  BookingSettings,
  BookingSettingsSaveResult,
  LoadProblem,
  SETTING_FIELDS,
  SaveProblem,
  SettingField,
  formatUpdatedAt,
  loadProblem,
  saveProblem,
  validateSetting,
} from './booking-settings-api';

type Form = Readonly<Record<SettingField, string>>;

const UNITS: Readonly<Record<SettingField, string>> = {
  slotIncrementMinutes: 'دقيقة',
  minimumLeadTimeMinutes: 'دقيقة',
  maximumDaysAhead: 'يومًا',
};

/**
 * /admin/booking-settings (MVP-012, DEC-024): the clinic's booking policy from the server (slot grid, minimum lead
 * time, booking horizon; the clinic time zone is read-only). Saves send the loaded `expectedVersion`; a 412 or an
 * uncertain outcome never retries by itself: the admin must reload the persisted values first, so another admin's
 * change is never overwritten silently. Nothing is kept in browser storage.
 */
@Component({
  selector: 'dc-admin-booking-settings-page',
  imports: [Icon, RouterLink, SectionHeading],
  templateUrl: './admin-booking-settings-page.html',
  styleUrls: ['../clinic/clinic-admin.scss', './admin-booking-settings-page.scss'],
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminBookingSettingsPage {
  private readonly http = inject(HttpClient);
  /** Every load/save gets an id; a response for an older id is ignored (out-of-order safety). */
  private request = 0;

  protected readonly fields = SETTING_FIELDS;
  protected readonly loading = signal(true);
  protected readonly loadError = signal<LoadProblem | null>(null);
  protected readonly settings = signal<BookingSettings | null>(null);
  protected readonly form = signal<Form>({ slotIncrementMinutes: '', minimumLeadTimeMinutes: '', maximumDaysAhead: '' });
  protected readonly saving = signal(false);
  protected readonly submitted = signal(false);
  protected readonly notice = signal('');
  protected readonly problem = signal<SaveProblem | null>(null);

  protected readonly updatedAt = computed(() => {
    const s = this.settings();
    return s ? formatUpdatedAt(s) : '';
  });
  protected readonly dirty = computed(() => {
    const s = this.settings();
    const f = this.form();
    return !!s && SETTING_FIELDS.some((field) => f[field].trim() !== String(s[field]));
  });
  protected readonly errors = computed<Partial<Record<SettingField, string>>>(() => {
    const s = this.settings();
    if (!s) return {};
    const f = this.form();
    const result: Partial<Record<SettingField, string>> = {};
    for (const field of SETTING_FIELDS) {
      const error = validateSetting(f[field], s.limits[field], UNITS[field]);
      if (error) result[field] = error;
    }
    const server = this.problem()?.fields ?? [];
    for (const field of SETTING_FIELDS) {
      if (!result[field] && server.includes(field)) result[field] = 'رفض الخادم هذه القيمة.';
    }
    return result;
  });
  protected readonly blocked = computed(() => this.problem()?.mustReload === true);

  constructor() {
    void this.load();
    inject(DestroyRef).onDestroy(() => this.request++);
  }

  protected async load(): Promise<void> {
    const id = ++this.request;
    this.loading.set(true);
    this.loadError.set(null);
    this.problem.set(null);
    this.submitted.set(false);
    try {
      const settings = await firstValueFrom(this.http.get<BookingSettings>(BOOKING_SETTINGS_URL));
      if (id !== this.request) return;
      this.apply(settings);
    } catch (error) {
      if (id !== this.request) return;
      this.settings.set(null);
      this.loadError.set(loadProblem(error));
    } finally {
      if (id === this.request) this.loading.set(false);
    }
  }

  protected setField(field: SettingField, value: string): void {
    this.form.update((f) => ({ ...f, [field]: value }));
    this.notice.set('');
    if (this.problem() && !this.problem()!.mustReload) this.problem.set(null);
  }

  /** Back to the values last loaded from the server. */
  protected cancel(): void {
    const s = this.settings();
    if (s) this.form.set(toForm(s));
    this.submitted.set(false);
    if (!this.blocked()) this.problem.set(null);
  }

  protected async save(event: Event): Promise<void> {
    event.preventDefault();
    const settings = this.settings();
    if (!settings || this.saving() || this.blocked()) return; // one save at a time; never after a 412/unknown outcome
    this.submitted.set(true);
    this.notice.set('');
    if (Object.keys(this.errors()).length > 0) return;
    const f = this.form();
    const body = {
      slotIncrementMinutes: Number(f.slotIncrementMinutes.trim()),
      minimumLeadTimeMinutes: Number(f.minimumLeadTimeMinutes.trim()),
      maximumDaysAhead: Number(f.maximumDaysAhead.trim()),
      expectedVersion: settings.version,
    };
    const id = ++this.request;
    this.saving.set(true);
    this.problem.set(null);
    try {
      const result = await firstValueFrom(this.http.put<BookingSettingsSaveResult>(BOOKING_SETTINGS_URL, body));
      if (id !== this.request) return;
      this.notice.set(
        result.changed
          ? `تم حفظ إعدادات الحجز (الإصدار ${result.settings.version}). تنطبق على الحجوزات الجديدة وإعادة الجدولة من الآن.`
          : 'لا تغيير: القيم المحفوظة مطابقة لما أدخلته.',
      );
      this.saving.set(false);
      // Show what the server persisted, read back fresh (never the local form state).
      const notice = this.notice();
      await this.load();
      this.notice.set(notice);
    } catch (error) {
      if (id !== this.request) return;
      this.problem.set(saveProblem(error));
    } finally {
      if (id === this.request) this.saving.set(false);
    }
  }

  protected showError(field: SettingField): string | null {
    return (this.submitted() || this.dirty()) ? (this.errors()[field] ?? null) : null;
  }

  private apply(settings: BookingSettings): void {
    this.settings.set(settings);
    this.form.set(toForm(settings));
  }
}

function toForm(s: BookingSettings): Form {
  return {
    slotIncrementMinutes: String(s.slotIncrementMinutes),
    minimumLeadTimeMinutes: String(s.minimumLeadTimeMinutes),
    maximumDaysAhead: String(s.maximumDaysAhead),
  };
}
