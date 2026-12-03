import React from 'react';
import { useTranslation } from 'react-i18next';
import {
  CalendarDay,
  CalendarGrid,
  CalendarHeading,
  CalendarNext,
  CalendarPrevious,
  CalendarWeekday,
  CalendarWeekdays,
  CalendarWeeks,
  DatePicker as UiDatePicker,
  DatePickerContent,
  DatePickerInput,
  DatePickerTrigger,
} from '@ui-sdk/react/date-picker';
import { Icon } from './Icon';
import { useInputBase, type InputBaseProps } from './inputBase';
import { floatingPanelClass } from './floatingPanel';
import { cx, spacePx } from './layout';
import './DatePicker.css';

export interface DatePickerProps extends InputBaseProps {
  // An ISO date such as "2026-10-16", or null
  value: string | null;
  onChange: (value: string | null) => void;
  // The earliest date that can be picked
  min?: string;
  'aria-label'?: string;
}

/** The app's date field, typed or chosen from a calendar. */
const DatePicker: React.FC<DatePickerProps> = (props) => {
  const { t, i18n } = useTranslation();
  const { rest, invalid, boxClass, boxStyle, frame } = useInputBase(props);
  const { value, onChange, min, 'aria-label': ariaLabel } = rest;

  return frame(
    <UiDatePicker
      value={value}
      onValueChange={next => onChange(typeof next === 'string' ? next : null)}
      min={min}
      disabled={props.disabled}
      locale={i18n.language}
    >
      <div className={boxClass('date-picker')} style={boxStyle}>
        <DatePickerInput className="input-box__input t-body" aria-label={ariaLabel} aria-invalid={invalid || undefined} />
        <DatePickerTrigger className="input-box__button date-picker__trigger" aria-label={t('datePicker.open')}>
          <Icon name="calendar" size="md" />
        </DatePickerTrigger>
      </div>
      <DatePickerContent className={cx(floatingPanelClass(), 'date-picker__content')} sideOffset={spacePx('xs')} aria-label={t('datePicker.open')}>
        <div className="date-picker__header">
          <CalendarPrevious className="date-picker__nav" aria-label={t('datePicker.previousMonth')}>
            <Icon name="chevronLeft" size="md" />
          </CalendarPrevious>
          <CalendarHeading className="date-picker__heading t-body-strong" />
          <CalendarNext className="date-picker__nav" aria-label={t('datePicker.nextMonth')}>
            <Icon name="chevronRight" size="md" />
          </CalendarNext>
        </div>
        <CalendarGrid className="date-picker__grid">
          <CalendarWeekdays>
            {(index) => <CalendarWeekday index={index} className="date-picker__weekday t-caption" />}
          </CalendarWeekdays>
          <CalendarWeeks>
            {(cell) => <CalendarDay value={cell.date} className="date-picker__day t-body" />}
          </CalendarWeeks>
        </CalendarGrid>
      </DatePickerContent>
    </UiDatePicker>,
  );
};

export default DatePicker;
