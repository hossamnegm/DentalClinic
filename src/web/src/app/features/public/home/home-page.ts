import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { BRAND } from '../../../core/brand/brand.config';
import { BrandMark } from '../../../shared/ui/brand-mark/brand-mark';
import { CallLink } from '../../../shared/ui/call-link/call-link';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { BookingCta } from '../shared/booking-cta';
import { BookingSteps } from '../shared/booking-steps';
import { ClinicInfo } from '../shared/clinic-info';

/**
 * Public landing page. It states only approved facts (docs/CLINIC_PROFILE.md) and plain instructions: no marketing
 * claims, photographs, prices or service list (services come from the API on /services).
 */
@Component({
  selector: 'dc-home-page',
  imports: [RouterLink, BrandMark, CallLink, Icon, SectionHeading, BookingCta, BookingSteps, ClinicInfo],
  templateUrl: './home-page.html',
  styleUrl: './home-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class HomePage {
  protected readonly brand = inject(BRAND);
}
