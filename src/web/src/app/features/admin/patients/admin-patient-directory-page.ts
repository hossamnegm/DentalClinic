import { HttpClient } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, OnInit, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { AdminAuth } from '../auth/admin-auth';
import { DIRECTORY_RECENT_URL, DIRECTORY_SEARCH_URL, DirectoryItem, DirectoryPage, RECORD_STATUS_LABEL } from './directory-api';
import { IDENTITY_STATUS_LABEL, patientProblemText } from './patients-api';

type StatusFilter = 'active' | 'archived' | 'all';

/**
 * Patient directory (EDHR-002C, FR-PAT-05): bounded search by record number, phone digits or name (Arabic forms fold on
 * the server), keyset "more" paging, no total. The term goes in the request body, never the URL, and is kept in memory
 * only. Without a search the page shows the bounded recent list, never "all patients".
 */
@Component({
  selector: 'dc-admin-patient-directory-page',
  imports: [RouterLink],
  template: `
    <h1>دليل المرضى</h1>
    <p class="dc-hint">بيانات إدارية فقط. لا شيء هنا يوثّق الهوية أو يعرض بيانات طبية.</p>
    @if (auth.can('patients.write')) {
      <a class="dc-btn dc-btn--primary" routerLink="/admin/patients/new">تسجيل مريض جديد</a>
    }
    <form class="directory__search" role="search" novalidate (submit)="search($event)">
      <label class="dc-label" for="directory-query">رقم السجل أو رقم الجوال أو الاسم</label>
      <input id="directory-query" class="dc-input" type="search" autocomplete="off" maxlength="100" [value]="query()"
        (input)="query.set($any($event.target).value)" />
      <label class="dc-label" for="directory-status">الحالة</label>
      <select id="directory-status" class="dc-input" [value]="status()" (change)="status.set($any($event.target).value)">
        <option value="active">النشطة</option>
        <option value="archived">المؤرشفة</option>
        <option value="all">الكل</option>
      </select>
      <button type="submit" class="dc-btn dc-btn--secondary" [disabled]="busy() || !query().trim()">ابحث</button>
    </form>

    <h2 id="directory-results">{{ searched() ? 'نتائج البحث' : 'آخر السجلات التي تغيّرت' }}</h2>
    @if (ageUnavailable()) {
      <p class="dc-hint">الأعمار غير متاحة الآن.</p>
    }
    <ul class="directory__list" aria-labelledby="directory-results">
      @for (item of items(); track item.id) {
        <li>
          <a [routerLink]="['/admin/patients/record', item.id]">
            <bdi class="dc-ltr" dir="ltr">{{ item.recordNumber }}</bdi> — {{ item.fullName }}
          </a>
          <span class="dc-hint">
            · {{ statusLabel[item.recordStatus] }} · {{ identityLabel[item.identityStatus] }} ·
            {{ item.ageYears === null ? 'العمر غير معروف' : 'العمر ' + item.ageYears + (item.dobPrecision === 'estimated' ? ' تقريبًا' : '') }}
            @if (item.primaryPhone) {
              · <bdi class="dc-ltr" dir="ltr">{{ item.primaryPhone }}</bdi>
            }
          </span>
        </li>
      } @empty {
        @if (loaded()) {
          <li class="dc-hint">لا توجد سجلات مطابقة.</li>
        }
      }
    </ul>
    @if (cursor()) {
      <button type="button" class="dc-btn dc-btn--ghost" [disabled]="busy()" (click)="more()">المزيد</button>
    }
    @if (error(); as e) {
      <p class="directory__error" role="alert">{{ e }}</p>
    }
  `,
  styles: `
    :host { display: grid; gap: 0.75rem; justify-items: start; }
    .directory__search { display: grid; gap: 0.5rem; justify-items: start; }
    .directory__list { display: grid; gap: 0.25rem; padding: 0; list-style: none; }
    .directory__error { color: var(--dc-color-danger, #b3261e); }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AdminPatientDirectoryPage implements OnInit {
  private readonly http = inject(HttpClient);
  protected readonly auth = inject(AdminAuth);
  private request = 0;
  private lastQuery = '';
  private lastStatus: StatusFilter = 'active';

  protected readonly query = signal('');
  protected readonly status = signal<StatusFilter>('active');
  protected readonly items = signal<readonly DirectoryItem[]>([]);
  protected readonly cursor = signal<string | null>(null);
  protected readonly searched = signal(false);
  protected readonly loaded = signal(false);
  protected readonly ageUnavailable = signal(false);
  protected readonly busy = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly statusLabel = RECORD_STATUS_LABEL;
  protected readonly identityLabel = IDENTITY_STATUS_LABEL;

  ngOnInit(): void {
    void this.load(() => this.http.get<DirectoryPage>(DIRECTORY_RECENT_URL), false);
  }

  protected search(event: Event): void {
    event.preventDefault();
    this.lastQuery = this.query().trim();
    this.lastStatus = this.status();
    if (!this.lastQuery) return;
    void this.load(() => this.http.post<DirectoryPage>(DIRECTORY_SEARCH_URL, { query: this.lastQuery, status: this.lastStatus }), false);
  }

  protected more(): void {
    const cursor = this.cursor();
    if (!cursor) return;
    void this.load(() => this.http.post<DirectoryPage>(DIRECTORY_SEARCH_URL, { query: this.lastQuery, status: this.lastStatus, cursor }), true);
  }

  private async load(call: () => ReturnType<HttpClient['get']>, append: boolean): Promise<void> {
    const request = ++this.request;
    this.busy.set(true);
    this.error.set(null);
    if (!append) {
      this.items.set([]);
      this.cursor.set(null);
      this.loaded.set(false);
    }

    try {
      const page = (await firstValueFrom(call())) as DirectoryPage;
      if (request !== this.request) return;
      this.items.update((current) => (append ? [...current, ...page.items] : page.items));
      this.cursor.set(page.nextCursor);
      this.searched.set(page.matchedBy !== 'recent');
      this.ageUnavailable.set(page.ageUnavailable);
      this.loaded.set(true);
    } catch (failure) {
      if (request === this.request) this.error.set(patientProblemText(failure));
    } finally {
      if (request === this.request) this.busy.set(false);
    }
  }
}
