import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { BRAND } from '../../../core/brand/brand.config';
import { Icon } from '../../../shared/ui/icon/icon';
import { BookingCta } from '../shared/booking-cta';
import { PageHeader } from '../shared/page-header';

/** The doctor: the approved name and qualification only. No portrait, specialty or experience claim is approved. */
@Component({
  selector: 'dc-doctor-page',
  imports: [RouterLink, Icon, PageHeader, BookingCta],
  templateUrl: './doctor-page.html',
  styleUrl: './doctor-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DoctorPage {
  protected readonly brand = inject(BRAND);
}
