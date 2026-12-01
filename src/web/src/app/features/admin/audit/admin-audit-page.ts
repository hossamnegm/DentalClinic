import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, DestroyRef, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import {
  ACCESS_AUDIT_URL,
  ACTION_LABELS,
  AUDIT_ERROR_TEXT,
  AccessAuditItem,
  AccessAuditPage,
  AuditError,
  AuditFilter,
  NO_FILTER,
  RESOURCE_LABELS,
  auditError,
  auditParams,
  isStaffAccountId,
} from './admin-audit-api';

/**
 * /admin/audit (EDHR-002A): the owner's read-only view of the access audit. Only the latest request may change the
 * page; nothing is stored in the browser and the rows are dropped when the page is left.
 */
@Component({
  selector: 'dc-admin-audit-page',
  imports: [EmptyState, Icon, SectionHeading],
  templateUrl: './admin-audit-page.html',
  styleUrl: './admin-audit-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminAuditPage {
  private readonly http = inject(HttpClient);
  private requestId = 0;
  private applied: AuditFilter = NO_FILTER;

  protected readonly actions = Object.entries(ACTION_LABELS);
  protected readonly outcome = signal('');
  protected readonly action = signal('');
  protected readonly staffAccountId = signal('');
  protected readonly items = signal<readonly AccessAuditItem[]>([]);
  protected readonly nextCursor = signal<string | null>(null);
  protected readonly loading = signal(true);
  protected readonly loadingMore = signal(false);
  protected readonly error = signal<AuditError | null>(null);
  protected readonly problem = signal<string | null>(null);

  protected readonly errorText = computed(() => (this.error() ? AUDIT_ERROR_TEXT[this.error()!] : ''));
  protected readonly status = computed(() => (this.loading() ? 'جارٍ تحميل السجل' : `عدد السطور المعروضة: ${this.items().length}`));

  constructor() {
    void this.load();
    inject(DestroyRef).onDestroy(() => {
      this.requestId++;
      this.items.set([]);
    });
  }

  protected apply(event: Event): void {
    event.preventDefault();
    const staffAccountId = this.staffAccountId().trim();
    if (staffAccountId && !isStaffAccountId(staffAccountId)) {
      this.problem.set('معرّف الموظف غير صحيح. انسخه كما يظهر في السجل.');
      return;
    }
    this.problem.set(null);
    this.applied = { outcome: this.outcome(), action: this.action(), staffAccountId };
    void this.load();
  }

  protected reset(): void {
    this.outcome.set('');
    this.action.set('');
    this.staffAccountId.set('');
    this.problem.set(null);
    this.applied = NO_FILTER;
    void this.load();
  }

  protected retry(): void {
    void (this.items().length ? this.loadMore() : this.load());
  }

  protected async load(): Promise<void> {
    const id = ++this.requestId;
    this.loading.set(true);
    this.loadingMore.set(false);
    this.error.set(null);
    this.items.set([]);
    this.nextCursor.set(null);
    try {
      const page = await this.fetch(null);
      if (id !== this.requestId) return;
      this.items.set(page.items);
      this.nextCursor.set(page.nextCursor);
    } catch (error) {
      if (id === this.requestId) this.error.set(auditError(error));
    } finally {
      if (id === this.requestId) this.loading.set(false);
    }
  }

  protected async loadMore(): Promise<void> {
    const cursor = this.nextCursor();
    if (!cursor || this.loadingMore()) return;
    const id = this.requestId;
    this.loadingMore.set(true);
    this.error.set(null);
    try {
      const page = await this.fetch(cursor);
      if (id !== this.requestId) return;
      this.items.update((items) => [...items, ...page.items]);
      this.nextCursor.set(page.nextCursor);
    } catch (error) {
      if (id === this.requestId) this.error.set(auditError(error));
    } finally {
      if (id === this.requestId) this.loadingMore.set(false);
    }
  }

  private fetch(cursor: string | null): Promise<AccessAuditPage> {
    return firstValueFrom(this.http.get<AccessAuditPage>(ACCESS_AUDIT_URL, { params: auditParams(this.applied, cursor) }));
  }

  protected actionLabel(code: string): string {
    return ACTION_LABELS[code] ?? code;
  }

  protected resourceLabel(code: string): string {
    return RESOURCE_LABELS[code] ?? code;
  }

  /** yyyy-MM-dd HH:mm:ss of the UTC instant (labelled UTC on the page). */
  protected time(utc: string): string {
    return utc.slice(0, 19).replace('T', ' ');
  }
}
