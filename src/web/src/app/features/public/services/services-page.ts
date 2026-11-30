import { isPlatformBrowser } from '@angular/common';
import { httpResource } from '@angular/common/http';
import { ChangeDetectionStrategy, Component, PLATFORM_ID, computed, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { BRAND } from '../../../core/brand/brand.config';
import { CallLink } from '../../../shared/ui/call-link/call-link';
import { EmptyState } from '../../../shared/ui/empty-state/empty-state';
import { Icon } from '../../../shared/ui/icon/icon';
import { ItemsResponse, PublicDoctor, PublicService, formatMinutes } from '../booking/booking-api';
import { BookingCta } from '../shared/booking-cta';
import { PageHeader } from '../shared/page-header';

type CatalogState = 'loading' | 'error' | 'empty' | 'ready';

interface ServiceCard {
  readonly id: string;
  readonly name: string;
  /** Appointment length from the API (the buffer between appointments is never public). */
  readonly duration: string;
  readonly doctors: readonly string[];
}

/**
 * The services that can be booked, exactly as the public catalog API returns them (GET /api/services, doctor names from
 * GET /api/doctors). There is no built-in list: before the clinic data is provisioned, or when the API is down, the
 * page says so and offers the phone. Only name, duration and doctors are shown, whatever else a response carries.
 * Both requests are made in the browser only, so no catalog is ever written into the prerendered page.
 */
@Component({
  selector: 'dc-services-page',
  imports: [RouterLink, Icon, EmptyState, CallLink, PageHeader, BookingCta],
  templateUrl: './services-page.html',
  styleUrl: './services-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ServicesPage {
  protected readonly brand = inject(BRAND);
  private readonly inBrowser = isPlatformBrowser(inject(PLATFORM_ID));

  private readonly services = httpResource<ItemsResponse<PublicService>>(() => (this.inBrowser ? '/api/services' : undefined));
  private readonly doctors = httpResource<ItemsResponse<PublicDoctor>>(() => (this.inBrowser ? '/api/doctors' : undefined));

  /** `null` until a usable answer arrived (value() throws while a resource is in error). */
  private readonly items = computed<readonly PublicService[] | null>(() => {
    const items = this.services.hasValue() ? this.services.value()?.items : null;
    return Array.isArray(items) ? items : null;
  });

  protected readonly state = computed<CatalogState>(() => {
    const items = this.items();
    if (items) return items.length > 0 ? 'ready' : 'empty';
    return this.services.hasValue() || this.services.error() ? 'error' : 'loading';
  });

  protected readonly cards = computed<ServiceCard[]>(() => {
    // Doctor names are a detail: when that request fails the services are still listed, without names.
    const answer = this.doctors.hasValue() ? this.doctors.value()?.items : null;
    const doctors: readonly PublicDoctor[] = Array.isArray(answer) ? answer : [];
    const names = new Map(doctors.map((d) => [d.id, d.name]));
    return (this.items() ?? []).map((service) => ({
      id: service.id,
      name: service.name,
      duration: formatMinutes(service.durationMinutes),
      doctors: (service.doctorIds ?? []).map((id) => names.get(id)).filter((name): name is string => !!name),
    }));
  });

  /** Announced through an aria-live region. */
  protected readonly status = computed(() => {
    switch (this.state()) {
      case 'loading':
        return 'جارٍ تحميل قائمة الخدمات.';
      case 'ready':
        return `عدد الخدمات المعروضة: ${this.cards().length}.`;
      case 'empty':
        return 'لا تتوفر قائمة خدمات حاليًا.';
      default:
        return ''; // the error notice is an alert of its own
    }
  });

  protected retry(): void {
    this.services.reload();
    this.doctors.reload();
  }
}
