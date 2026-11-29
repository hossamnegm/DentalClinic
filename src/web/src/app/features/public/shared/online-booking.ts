import { isPlatformBrowser } from '@angular/common';
import { httpResource } from '@angular/common/http';
import { PLATFORM_ID, Signal, computed, inject } from '@angular/core';
import { BookingCapabilities } from '../booking/booking-api';

/** What the public pages may say about online confirmation right now. */
export type OnlineBooking = 'checking' | 'available' | 'unavailable' | 'unknown';

/**
 * Whether the server currently offers online confirmation (GET /api/booking/capabilities). Only the browser asks, so
 * prerendered HTML never states an availability, and anything but an explicit `onlineBooking: true` counts as not
 * available (fail closed). The booking page applies the same rule itself; nothing here can enable booking.
 */
export function injectOnlineBooking(): Signal<OnlineBooking> {
  const inBrowser = isPlatformBrowser(inject(PLATFORM_ID));
  const capabilities = httpResource<BookingCapabilities>(() => (inBrowser ? '/api/booking/capabilities' : undefined));

  return computed(() => {
    if (capabilities.hasValue()) return capabilities.value()?.onlineBooking === true ? 'available' : 'unavailable';
    return capabilities.error() ? 'unknown' : 'checking';
  });
}
