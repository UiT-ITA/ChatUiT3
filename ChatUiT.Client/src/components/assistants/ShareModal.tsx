import React, { useState } from 'react';
import { useTranslation } from 'react-i18next';
import type { FullAssistantDto } from '../../types/assistantModels';
import { createShareLink } from '../../services/assistantService';
import { Dialog } from '../common/Dialog';
import Field from '../common/Field';
import TextInput from '../common/TextInput';
import IconButton from '../common/IconButton';
import Button from '../common/Button';
import SegmentedControl from '../common/SegmentedControl';
import Select from '../common/Select';
import DatePicker from '../common/DatePicker';
import Stack from '../common/Stack';
import InputRow from '../common/InputRow';
import Text from '../common/Text';

interface ShareModalProps {
  /** The assistant to share, or null when the dialog is closed. */
  assistant: FullAssistantDto | null;
  onClose: () => void;
}

type Usage = 'once' | 'unlimited';
type Expiry = 'day' | 'week' | 'month' | 'never' | 'custom';

/** Today's date in Norway, as an ISO date. */
const todayInNorway = (): string => new Intl.DateTimeFormat('en-CA', { timeZone: 'Europe/Oslo' }).format(new Date());

/** The ISO date the given number of months and days after the ISO date. A day past the end of the month becomes its last day. */
function addToDate(isoDate: string, months: number, days: number): string {
  const [year, month, day] = isoDate.split('-').map(Number);
  const lastDayOfMonth = new Date(Date.UTC(year, month - 1 + months + 1, 0)).getUTCDate();
  return new Date(Date.UTC(year, month - 1 + months, Math.min(day, lastDayOfMonth) + days)).toISOString().slice(0, 10);
}

/** The last day the link works, or null when it does not expire. */
function expiresOn(expiry: Expiry, customDate: string | null): string | null {
  const today = todayInNorway();
  switch (expiry) {
    case 'day': return addToDate(today, 0, 1);
    case 'week': return addToDate(today, 0, 7);
    case 'month': return addToDate(today, 1, 0);
    case 'never': return null;
    case 'custom': return customDate;
  }
}

const ShareForm: React.FC<{ assistant: FullAssistantDto }> = ({ assistant }) => {
  const { t } = useTranslation();
  const [usage, setUsage] = useState<Usage>('once');
  const [expiry, setExpiry] = useState<Expiry>('week');
  const [customDate, setCustomDate] = useState<string | null>(null);
  const [inviteId, setInviteId] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);

  const changeUsage = (value: Usage) => { setUsage(value); setInviteId(null); };
  const changeExpiry = (value: Expiry) => { setExpiry(value); setInviteId(null); };
  const changeCustomDate = (value: string | null) => { setCustomDate(value); setInviteId(null); };

  const create = async () => {
    setCreating(true);
    try {
      setInviteId(await createShareLink(assistant.id, usage === 'once', expiresOn(expiry, customDate)));
    } catch (error) {
      console.error('Failed to create share link:', error);
    } finally {
      setCreating(false);
    }
  };

  const fields = inviteId ? [
    { label: t('assistants.shareLink'), value: `${window.location.origin}/assistants?add=${inviteId}`, copyLabel: t('assistants.actions.copyLink') },
    { label: t('assistants.inviteId'), value: inviteId, copyLabel: t('assistants.actions.copyId') },
  ] : [];

  return (
    <Stack gap="xl" mobileGap="lg">
      <Text as="p" variant="body" tone="default" leading="base">
        {t('assistants.shareDescription', { name: assistant.name })}
      </Text>
      <Stack gap="xs">
        <Text as="div" variant="label" aria-hidden>{t('assistants.share.usage')}</Text>
        <SegmentedControl
          label={t('assistants.share.usage')}
          value={usage}
          onChange={changeUsage}
          options={[
            { value: 'once', label: t('assistants.share.once') },
            { value: 'unlimited', label: t('assistants.share.unlimited') },
          ]}
        />
      </Stack>
      <Select
        label={t('assistants.share.expiry')}
        value={expiry}
        onChange={value => changeExpiry(value as Expiry)}
        options={[
          { value: 'day', label: t('assistants.share.oneDay') },
          { value: 'week', label: t('assistants.share.oneWeek') },
          { value: 'month', label: t('assistants.share.oneMonth') },
          { value: 'never', label: t('assistants.share.never') },
          { value: 'custom', label: t('assistants.share.customDate') },
        ]}
      />
      {expiry === 'custom' && (
        <DatePicker
          label={t('assistants.share.lastDay')}
          value={customDate}
          onChange={changeCustomDate}
          min={todayInNorway()}
        />
      )}
      <div>
        <Button variant="primary" onClick={create} disabled={creating || (expiry === 'custom' && !customDate)}>
          {t('assistants.share.createLink')}
        </Button>
      </div>
      {fields.map(({ label, value, copyLabel }) => (
        <Field key={label} label={`${label}:`}>
          <InputRow>
            <TextInput
              monospace
              value={value}
              readOnly
              grow
              onFocus={(e) => e.currentTarget.select()}
            />
            <IconButton
              icon="copy"
              label={copyLabel}
              variant="primary"
              size="large"
              onClick={() => navigator.clipboard.writeText(value)}
            />
          </InputRow>
        </Field>
      ))}
    </Stack>
  );
};

const ShareModal: React.FC<ShareModalProps> = ({ assistant, onClose }) => {
  const { t } = useTranslation();
  if (!assistant) return null;

  return (
    <Dialog
      isOpen
      onClose={onClose}
      title={t('assistants.actions.shareAssistant')}
      size="medium"
    >
      <ShareForm assistant={assistant} />
    </Dialog>
  );
};

export default ShareModal;
