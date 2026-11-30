import { HttpTestingController } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';

export async function settle(): Promise<void> {
  TestBed.tick();
  await new Promise((resolve) => setTimeout(resolve));
  TestBed.tick();
}

/** Answers the public pages' pending reads with an empty catalog and online booking switched off. */
export async function answerPublicRequests(): Promise<void> {
  await settle();
  const http = TestBed.inject(HttpTestingController);
  for (const request of http.match(() => true)) {
    if (request.cancelled) continue;
    if (request.request.url === '/api/booking/capabilities') request.flush({ onlineBooking: false, manageBooking: false });
    else request.flush({ items: [] });
  }
  await settle();
}
