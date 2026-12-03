import React, { useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { useSignals } from '@preact/signals-react/runtime';
import i18n from 'i18next';
import { addSharedAssistant, getSharedAssistant, invalidateAssistants } from '../../services/assistantService';
import { addNotification } from '../../services/notificationService';
import { ApiError } from '../../services/apiService';
import { CodedError, formatError } from '../../errors/errorCodes';
import { getModels } from '../../services/modelService';
import { getTools } from '../../services/toolService';
import { withDescendants, type AssistantSummaryDto } from '../../types/assistantModels';
import { Dialog } from '../common/Dialog';
import DescriptionList from '../common/DescriptionList';
import Button from '../common/Button';
import Text from '../common/Text';

interface AddSharedAssistantDialogProps {
  /** The invite id from the share link. */
  inviteId: string;
  onClose: () => void;
}

/** The texts of the server's invite errors. */
const INVITE_ERRORS: Record<string, string> = {
  E4038: 'assistants.addShared.errors.invalid',
  E4039: 'assistants.addShared.errors.expired',
  E4040: 'assistants.addShared.errors.used',
  E4041: 'assistants.addShared.errors.ownAssistant',
  E4042: 'assistants.addShared.errors.alreadyAdded',
};

/** The text to show for a failed request. */
function errorText(error: unknown): string {
  if (error instanceof ApiError) {
    const key = INVITE_ERRORS[error.errorCode];
    return key ? formatError(i18n.t(key), error.errorCode, error.ref) : error.displayMessage;
  }
  if (error instanceof CodedError) return error.displayMessage;
  return error instanceof Error ? error.message : String(error);
}

/** Asks whether to add the assistant of a share link, with a short summary of it. */
const AddSharedAssistantDialog: React.FC<AddSharedAssistantDialogProps> = ({ inviteId, onClose }) => {
  useSignals();
  const { t } = useTranslation();
  const models = getModels().value ?? [];
  const tools = (getTools().value ?? []).flatMap(withDescendants);
  const [assistant, setAssistant] = useState<AssistantSummaryDto | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);

  useEffect(() => {
    let current = true;
    getSharedAssistant(inviteId)
      .then(result => { if (current) setAssistant(result); })
      .catch(err => { if (current) setError(errorText(err)); });
    return () => { current = false; };
  }, [inviteId]);

  const add = async () => {
    if (!assistant) return;
    setAdding(true);
    try {
      await addSharedAssistant(inviteId, true);
      await invalidateAssistants();
      addNotification({ level: 'Success', message: t('assistants.addShared.added', { name: assistant.name }) });
      onClose();
    } catch (err) {
      setError(errorText(err));
      setAssistant(null);
    } finally {
      setAdding(false);
    }
  };

  const toolNames = assistant?.availableToolIds.map(id => tools.find(tool => tool.id === id)?.name ?? id) ?? [];

  const footer = assistant ? (
    <>
      <Button variant="secondary" onClick={onClose} disabled={adding}>{t('common.no')}</Button>
      <Button variant="primary" onClick={add} disabled={adding}>{t('common.yes')}</Button>
    </>
  ) : error ? (
    <Button variant="secondary" onClick={onClose}>{t('common.close')}</Button>
  ) : undefined;

  return (
    <Dialog isOpen onClose={onClose} title={t('assistants.addShared.title')} size="medium" footer={footer}>
      {error ? (
        <Text as="p" variant="body" tone="default">{error}</Text>
      ) : assistant ? (
        <>
          <Text as="p" variant="body" tone="default" mb="lg">{t('assistants.addShared.question')}</Text>
          <DescriptionList
            items={[
              { term: t('assistants.addShared.name'), details: assistant.name },
              { term: t('assistants.addShared.description'), details: assistant.description || '—' },
              { term: t('assistants.createdBy'), details: assistant.createdBy || '—' },
              { term: t('assistants.addShared.model'), details: models.find(m => m.id === assistant.modelId)?.modelName || assistant.modelId || '—' },
              { term: t('assistants.form.tools'), details: toolNames.length > 0 ? toolNames.join(', ') : t('assistants.noToolsSelected') },
              { term: t('assistants.addShared.files'), details: String(assistant.files?.length ?? 0) },
            ]}
          />
        </>
      ) : (
        <Text as="p" variant="body" tone="muted">{t('common.loading')}</Text>
      )}
    </Dialog>
  );
};

export default AddSharedAssistantDialog;
