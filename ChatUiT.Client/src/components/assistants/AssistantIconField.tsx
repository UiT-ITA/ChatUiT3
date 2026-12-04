import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Popover, PopoverContent, PopoverTrigger } from '@ui-sdk/react/popover';
import { Radio, RadioGroup } from '@ui-sdk/react/radio';
import Field from '../common/Field';
import Text from '../common/Text';
import { SelectChevron } from '../common/Select';
import { floatingPanelClass } from '../common/floatingPanel';
import { spacePx } from '../common/layout';
import { ASSISTANT_ICONS, type AssistantIconId } from '../../types/assistantModels';
import AssistantIcon from './AssistantIcon';
import './AssistantIconField.css';

const DEFAULT_ICON: AssistantIconId = 'robot';

interface AssistantIconFieldProps {
  value: AssistantIconId | null;
  onChange: (icon: AssistantIconId) => void;
  disabled?: boolean;
}

/** The assistant's icon: a button that shows the chosen icon and opens the others; picking one closes them. */
const AssistantIconField: React.FC<AssistantIconFieldProps> = ({ value, onChange, disabled }) => {
  const { t } = useTranslation();
  const [open, setOpen] = useState(false);
  const icon = value ?? DEFAULT_ICON;
  const label = t('assistants.form.icon');
  return (
    <Field label={label}>
      <Popover open={open} onOpenChange={setOpen}>
        <PopoverTrigger
          disabled={disabled}
          className="input-box input-box--medium input-box--full-width select-button t-body"
        >
          <span className="select-button__value">
            <AssistantIcon icon={icon} size="sm" />
            <Text truncate grow>{t(`assistants.icons.${icon}`)}</Text>
          </span>
          <SelectChevron />
        </PopoverTrigger>
        <PopoverContent side="bottom" align="start" sideOffset={spacePx('xs')} className={floatingPanelClass()} aria-label={label}>
          <RadioGroup
            value={icon}
            onValueChange={next => { if (next) onChange(next as AssistantIconId); }}
            aria-label={label}
            className="assistant-icon-field"
          >
            {ASSISTANT_ICONS.map(option => (
              <Radio
                key={option}
                value={option}
                aria-label={t(`assistants.icons.${option}`)}
                title={t(`assistants.icons.${option}`)}
                className="assistant-icon-field__option"
                onClick={() => setOpen(false)}
              >
                <AssistantIcon icon={option} size="md" />
              </Radio>
            ))}
          </RadioGroup>
        </PopoverContent>
      </Popover>
    </Field>
  );
};

export default AssistantIconField;
