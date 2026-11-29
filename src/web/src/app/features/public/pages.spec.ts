import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { routes } from '../../app.routes';
import { DEFAULT_BRAND } from '../../core/brand/brand.config';
import { provideBrand } from '../../core/brand/provide-brand';
import { settle } from '../../testing/public-testing';

/**
 * Home, doctor, contact and privacy pages with the approved identity (docs/CLINIC_PROFILE.md). The services catalog is
 * covered by services/services-page.spec.ts and the booking flows by their own specs.
 */
describe('public pages', () => {
  const QUALIFICATION = 'حاصل على بكالوريوس طب وجراحة الفم والأسنان من جامعة طنطا';
  const ADDRESS = 'مدخل فيشا الكبرى، الشارع الكبير، بجوار البريد، فوق محل سفنكس، مركز منوف، محافظة المنوفية، مصر';
  const MAP = 'https://maps.app.goo.gl/Dkr94qJhJzeNHVop9';
  let harness: RouterTestingHarness;
  const http = () => TestBed.inject(HttpTestingController);

  beforeEach(async () => {
    TestBed.configureTestingModule({
      providers: [provideRouter(routes), provideBrand(), provideHttpClient(), provideHttpClientTesting()],
    });
    harness = await RouterTestingHarness.create();
  });

  afterEach(() => http().match(() => true));

  const root = () => harness.fixture.nativeElement as HTMLElement;
  const page = (selector: string) => root().querySelector(selector)!;
  const main = () => page('main');
  const links = (scope: Element) => [...scope.querySelectorAll('a')].map((a) => a.getAttribute('href'));

  async function open(url: string): Promise<void> {
    await harness.navigateByUrl(url);
    await settle();
  }

  async function answerCapabilities(body: unknown): Promise<void> {
    http().expectOne('/api/booking/capabilities').flush(body as object);
    await settle();
  }

  function expectPhones(scope: Element): void {
    const booking = scope.querySelector<HTMLAnchorElement>('a[href="tel:+201016033698"]')!;
    const emergency = scope.querySelector<HTMLAnchorElement>('a[href="tel:+201025937307"]')!;
    expect(booking.querySelector('.dc-ltr')?.textContent).toBe('01016033698');
    expect(emergency.querySelector('.dc-ltr')?.textContent).toBe('01025937307');
  }

  function expectMapLink(scope: Element): void {
    const map = scope.querySelector<HTMLAnchorElement>(`a[href="${MAP}"]`)!;
    expect(map.getAttribute('target')).toBe('_blank');
    expect(map.getAttribute('rel')).toBe('noopener noreferrer');
    expect(map.textContent).toContain('يفتح في نافذة جديدة');
    expect(scope.querySelector('iframe')).toBeNull(); // linked, never embedded
  }

  describe('home', () => {
    beforeEach(async () => open('/'));

    it('introduces the clinic and doctor with the approved facts only', async () => {
      await answerCapabilities({ onlineBooking: false });

      expect(page('dc-home-page h1').textContent?.trim()).toBe(DEFAULT_BRAND.name);
      expect(page('.hero__lead').textContent?.trim()).toBe(`د. أحمد هاشم، ${QUALIFICATION}.`);
      const info = page('#clinic-info');
      expect(info.querySelector('address')?.textContent).toBe(ADDRESS);
      expectMapLink(info);
      expectPhones(info);
      const hours = [...info.querySelectorAll('.hours div')].map((row) => row.textContent?.replace(/\s+/g, ' ').trim());
      expect(hours).toEqual(['من الأحد إلى الخميس من 4:00 مساءً إلى 10:00 مساءً', 'الجمعة والسبت مغلق']);
      expect(info.textContent).toContain('المواعيد المتاحة للحجز يحددها نظام');
      expect(info.textContent).toContain('لا يعني رقم الطوارئ والتواصل توفّر خدمة على مدار الساعة');
      expect(links(page('dc-home-page'))).toEqual(
        expect.arrayContaining(['/book', '/doctor', '/services', '/contact']),
      );
      expect(root().textContent).not.toContain('قريبًا');
      expect(root().querySelector('dc-home-page img')).toBeNull();
    });

    it('does not claim online booking before the server answered: booking page and phone', () => {
      const hero = page('.hero');
      expect(hero.querySelector('.dc-btn--primary')?.getAttribute('href')).toBe('/book');
      expect(hero.querySelector('.dc-btn--primary')?.textContent?.trim()).toBe('صفحة الحجز');
      expect(hero.querySelector('[role="status"]')?.textContent).toContain('بالاتصال بالعيادة');
      expect(hero.textContent).not.toContain('احجز موعدًا إلكترونيًا');
      expect(hero.querySelector('a[href="tel:+201016033698"]')).not.toBeNull();
    });

    it('says online confirmation is unavailable and offers the phone when the server says so', async () => {
      await answerCapabilities({ onlineBooking: false });

      const hero = page('.hero');
      expect(hero.querySelector('[role="status"]')?.textContent).toContain('تأكيد الحجز الإلكتروني غير متاح حاليًا');
      expect(hero.querySelector('[role="status"]')?.classList).toContain('dc-notice--warning');
      expect(hero.querySelector('.dc-btn--primary')?.textContent?.trim()).toBe('صفحة الحجز');
      expect(hero.querySelector('a[href="tel:+201016033698"]')?.textContent).toContain('01016033698');
    });

    it('offers online booking only on an explicit onlineBooking: true', async () => {
      await answerCapabilities({ onlineBooking: true });

      const hero = page('.hero');
      expect(hero.querySelector('[role="status"]')?.textContent).toContain('متاح من صفحة الحجز');
      expect(hero.querySelector('.dc-btn--primary')?.textContent?.trim()).toBe('احجز موعدًا إلكترونيًا');
      expect(hero.querySelector('.dc-btn--primary')?.getAttribute('href')).toBe('/book');
    });

    it('treats an answer without onlineBooking: true as unavailable (fail closed)', async () => {
      await answerCapabilities({ onlineBooking: 'yes' });

      expect(page('.hero [role="status"]').textContent).toContain('غير متاح حاليًا');
      expect(page('.hero').textContent).not.toContain('احجز موعدًا إلكترونيًا');
    });

    it('keeps working when the API is down: it says availability could not be checked', async () => {
      http().expectOne('/api/booking/capabilities').error(new ProgressEvent('error'));
      await settle();

      expect(page('.hero [role="status"]').textContent).toContain('تعذّر التحقق');
      expect(page('.hero').textContent).not.toContain('احجز موعدًا إلكترونيًا');
      expect(page('.hero a[href="tel:+201016033698"]')).not.toBeNull();
      expect(page('#clinic-info address').textContent).toBe(ADDRESS);
    });

    it('asks the server for booking capabilities once and for nothing else', () => {
      const requests = http().match(() => true);
      expect(requests.map((r) => r.request.url)).toEqual(['/api/booking/capabilities']);
    });

    it('keeps the booking steps in order, described as applying only when online booking is available', () => {
      const steps = [...page('#how-it-works').querySelectorAll('ol > li h3')].map((h) => h.textContent?.trim());
      expect(steps).toEqual(['اختر الخدمة', 'اختر الموعد', 'أكّد رقم هاتفك', 'استلم رقم الحجز']);
      expect(page('#how-it-works').textContent).toContain('عندما يكون تأكيد الحجز الإلكتروني متاحًا');
    });

    it('keeps the decorative hero illustration out of the accessibility tree', () => {
      expect(page('.hero__visual').getAttribute('aria-hidden')).toBe('true');
    });
  });

  describe('doctor', () => {
    beforeEach(async () => open('/doctor'));

    it('shows the approved name and the exact qualification, and links onward', async () => {
      await answerCapabilities({ onlineBooking: false });

      expect(page('dc-doctor-page h1').textContent?.trim()).toBe('د. أحمد هاشم');
      expect(page('.qualification__text').textContent?.trim()).toBe(QUALIFICATION);
      expect(links(page('dc-doctor-page'))).toEqual(
        expect.arrayContaining(['/services', '/contact', '/book', 'tel:+201016033698']),
      );
      expect(root().querySelector('dc-doctor-page img')).toBeNull();
    });
  });

  describe('contact', () => {
    beforeEach(async () => open('/contact'));

    it('shows the address, safe map link, both labelled numbers and the normal week, with no form', async () => {
      await answerCapabilities({ onlineBooking: false });
      const contact = page('dc-contact-page');

      expect(contact.querySelector('address')?.textContent).toBe(ADDRESS);
      expectMapLink(contact);
      expectPhones(contact);
      expect(contact.querySelector('a[href="tel:+201016033698"]')?.textContent).toContain('للحجز والاستفسار');
      expect(contact.querySelector('a[href="tel:+201025937307"]')?.textContent).toContain('للطوارئ والتواصل');
      expect(contact.querySelector('.hours')?.textContent).toContain('من الأحد إلى الخميس');
      expect(contact.querySelector('form, input, textarea, select')).toBeNull();
      expect(links(contact)).toContain('/manage-booking');
    });
  });

  describe('privacy', () => {
    beforeEach(async () => open('/privacy'));

    it('is clearly a draft awaiting owner and legal approval, listing what is still open', () => {
      const privacy = page('dc-privacy-page');

      expect(privacy.querySelector('h1')?.textContent).toContain('مسودة');
      expect(privacy.querySelector('[role="note"]')?.textContent).toContain('لم يعتمد مالك العيادة ولا مراجع قانوني');
      expect(privacy.querySelector('#privacy-pending')?.parentElement?.querySelectorAll('li').length).toBeGreaterThan(3);
      expect(privacy.querySelector('a[href="tel:+201016033698"]')).not.toBeNull();
    });

    it('promises nothing that was not verified: no compliance, encryption or retention claims', () => {
      const text = page('dc-privacy-page').textContent ?? '';

      expect(text).not.toMatch(/GDPR|HIPAA|ISO|تشفير|مشفّر|مشفر|متوافق|ملتزمون|نضمن/);
      expect(text).not.toMatch(/\d+\s*(يوم|يومًا|أيام|شهر|أشهر|سنة|سنوات)/); // no invented retention periods
      expect(text).toContain('لم تُعتمد بعد مدد الاحتفاظ');
      expect(text).toContain('لم يُعتمد بعد مزوّد لإرسال الرسائل');
    });

    it('makes no request', () => {
      expect(http().match(() => true)).toEqual([]);
    });
  });
});
