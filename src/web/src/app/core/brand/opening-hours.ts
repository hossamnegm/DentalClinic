/** Arabic weekday names, indexed like the clinic database: 0 = Sunday … 6 = Saturday. */
const WEEKDAY_NAMES = ['الأحد', 'الاثنين', 'الثلاثاء', 'الأربعاء', 'الخميس', 'الجمعة', 'السبت'] as const;

/** "من الأحد إلى الخميس" for three or more consecutive days, otherwise "الجمعة والسبت". */
export function weekdaysLabel(weekdays: readonly number[]): string {
  const names = weekdays.map((day) => WEEKDAY_NAMES[day]);
  const isRun = weekdays.length >= 3 && weekdays.every((day, i) => i === 0 || day === weekdays[i - 1] + 1);
  return isRun ? `من ${names[0]} إلى ${names[names.length - 1]}` : names.join(' و');
}

/** A clinic-local "HH:mm" as patients read it, with Latin digits (DEC-012): "16:00" → "4:00" + "مساءً". */
export function clockTime(value: string): { readonly digits: string; readonly period: string } {
  const [hours, minutes] = value.split(':').map(Number);
  return {
    digits: `${hours % 12 || 12}:${String(minutes).padStart(2, '0')}`,
    period: hours < 12 ? 'صباحًا' : 'مساءً',
  };
}
