import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Icon } from '../../../shared/ui/icon/icon';
import { SectionHeading } from '../../../shared/ui/section-heading/section-heading';
import { BookingSteps } from '../shared/booking-steps';

/**
 * Presentation of the upcoming patient booking flow. Booking is NOT implemented here: services, availability,
 * phone verification and confirmation arrive with later issues. Every form control is disabled, there is no
 * <form> element, and the page makes no HTTP calls.
 */
@Component({
  selector: 'dc-booking-page',
  imports: [RouterLink, Icon, SectionHeading, BookingSteps],
  templateUrl: './booking-page.html',
  styleUrl: './booking-page.scss',
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class BookingPage {}
