import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { BookingCta } from '../shared/booking-cta';
import { ClinicInfo } from '../shared/clinic-info';
import { PageHeader } from '../shared/page-header';

/** Address, map, both phone numbers and the normal week. No form: nothing is collected here. */
@Component({
  selector: 'dc-contact-page',
  imports: [RouterLink, BookingCta, ClinicInfo, PageHeader],
  templateUrl: './contact-page.html',
  styleUrl: './contact-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class ContactPage {}
