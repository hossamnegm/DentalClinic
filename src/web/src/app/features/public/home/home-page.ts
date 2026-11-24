import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { BRAND, telUri } from '../../../core/brand/brand.config';
import { BrandMark } from '../../../shared/ui/brand-mark/brand-mark';
import { Icon, IconName } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { BookingSteps } from '../shared/booking-steps';

interface Highlight {
  readonly icon: IconName;
  readonly title: string;
  readonly text: string;
}

/**
 * Capabilities of the planned online booking (docs/PRD.md). They describe the website, not the clinic,
 * so no clinic facts (doctors, prices, reviews, address) are invented.
 */
const HIGHLIGHTS: readonly Highlight[] = [
  {
    icon: 'calendar',
    title: 'مواعيد متاحة فعليًا',
    text: 'تُحسب المواعيد من جدول العيادة ومن الحجوزات القائمة، فلا يُعرض عليك وقت محجوز مسبقًا.',
  },
  {
    icon: 'shield',
    title: 'دون حساب أو كلمة مرور',
    text: 'يكفي التحقق من رقم هاتفك لإتمام الحجز.',
  },
  {
    icon: 'ticket',
    title: 'متابعة موعدك بنفسك',
    text: 'رقم مرجعي لكل حجز، مع إمكانية الاطلاع على موعدك وإلغائه بطريقة آمنة.',
  },
];

/** Public landing page. Real clinic content (services, doctor, address) is pending owner input. */
@Component({
  selector: 'dc-home-page',
  imports: [RouterLink, BrandMark, Icon, SectionHeading, BookingSteps],
  templateUrl: './home-page.html',
  styleUrl: './home-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class HomePage {
  protected readonly brand = inject(BRAND);
  protected readonly phoneUri = telUri(this.brand.phoneE164);
  protected readonly highlights = HIGHLIGHTS;
}
