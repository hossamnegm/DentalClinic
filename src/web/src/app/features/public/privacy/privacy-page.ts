import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { BRAND } from '../../../core/brand/brand.config';
import { CallLink } from '../../../shared/ui/call-link/call-link';
import { Icon } from '../../../shared/ui/icon/icon';
import { PageHeader } from '../shared/page-header';

/**
 * DRAFT privacy notice (Issue #34), pending owner and legal approval before launch.
 *
 * Every statement describes behaviour implemented in this repository (booking, OTP, patient self-service, staff
 * booking, admin sign-in, rate limiting, logging, browser storage). Nothing here may promise what the system does not
 * do: no retention periods, compliance claims, vendors, recipients, encryption guarantees or data rights. Change the
 * text whenever that behaviour changes, and before any messaging provider or host is introduced.
 */
@Component({
  selector: 'dc-privacy-page',
  imports: [CallLink, Icon, PageHeader],
  templateUrl: './privacy-page.html',
  styleUrl: './privacy-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class PrivacyPage {
  protected readonly brand = inject(BRAND);
}
