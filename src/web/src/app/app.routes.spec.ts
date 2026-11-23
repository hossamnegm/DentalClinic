import { TestBed } from '@angular/core/testing';
import { Title } from '@angular/platform-browser';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from './app.routes';

/** Smoke tests: each placeholder route resolves to the right layout and page. */
describe('app routes', () => {
  let harness: RouterTestingHarness;

  beforeEach(async () => {
    TestBed.configureTestingModule({ providers: [provideRouter(routes)] });
    harness = await RouterTestingHarness.create();
  });

  const text = () => (harness.routeNativeElement as HTMLElement).textContent ?? '';
  const query = (selector: string) => (harness.fixture.nativeElement as HTMLElement).querySelector(selector);

  it('renders the public home page inside the public layout', async () => {
    await harness.navigateByUrl('/');

    expect(query('dc-public-layout')).not.toBeNull();
    expect(query('dc-home-page h1')?.textContent).toContain('عيادة الأسنان');
    expect(TestBed.inject(Title).getTitle()).toBe('عيادة الأسنان');
  });

  it('renders the booking placeholder inside the public layout', async () => {
    await harness.navigateByUrl('/book');

    expect(query('dc-public-layout')).not.toBeNull();
    expect(query('dc-booking-page h1')?.textContent).toContain('حجز موعد');
  });

  it('renders the admin dashboard placeholder inside the admin layout', async () => {
    await harness.navigateByUrl('/admin');

    expect(query('dc-admin-layout')).not.toBeNull();
    expect(query('dc-public-layout')).toBeNull();
    expect(query('dc-admin-dashboard-page h1')?.textContent).toContain('لوحة الإدارة');
  });

  it('renders the not-found page for unknown public URLs', async () => {
    await harness.navigateByUrl('/no-such-page');

    expect(query('dc-not-found-page')).not.toBeNull();
    expect(text()).toContain('الصفحة غير موجودة');
  });

  it('keeps unknown admin URLs inside the admin layout', async () => {
    await harness.navigateByUrl('/admin/no-such-page');

    expect(query('dc-admin-layout')).not.toBeNull();
    expect(query('dc-not-found-page')).not.toBeNull();
  });
});
