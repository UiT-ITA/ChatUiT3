import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { FileInput, FileInputDropzone, FileInputTrigger } from '@ui-sdk/react/file-input';
import Box from '../common/Box';
import Button from '../common/Button';
import IconButton from '../common/IconButton';
import Stack from '../common/Stack';
import TextArea from '../common/TextArea';
import FileThumbnail from './FileThumbnail';
import { MAX_MESSAGE_FILES, acceptComposerFiles, warnTypeNotSupported } from './composerFiles';
import { SUPPORTED_IMPORT_ACCEPT } from '../../utils/fileUtils';
import type { ChatFileDto } from '../../types/chatModels';
import type { ComposerFile } from '../../types/fileModels';
import './Composer.css';

/** A user message being edited: its text, the files of the message it keeps, and the files added. */
export interface EditDraft {
  text: string;
  kept: ChatFileDto[];
  added: ComposerFile[];
}

interface MessageEditorProps {
  chatId: string;
  draft: EditDraft;
  /** Sending is disabled, while the chat generates a response. */
  disabled: boolean;
  onCancel: () => void;
  onSubmit: (draft: EditDraft) => void;
}

const NO_FILES: File[] = [];

/** The editing field of a user message: the text and the attachments, which are changed as in the composer. */
export default function MessageEditor({ chatId, draft, disabled, onCancel, onSubmit }: MessageEditorProps) {
  const { t } = useTranslation();
  const textareaRef = useRef<HTMLTextAreaElement>(null);
  const [text, setText] = useState(draft.text);
  const [kept, setKept] = useState(draft.kept);
  const [added, setAdded] = useState(draft.added);

  const empty = text.trim().length === 0 && kept.length === 0 && added.length === 0;

  // Adds the files that are of a supported type and within the size limit, up to the limit of a message
  const addFiles = (files: File[]) => {
    const accepted = acceptComposerFiles(files);
    if (accepted.length === 0) return;
    setAdded(prev => [...prev, ...accepted].slice(0, Math.max(0, MAX_MESSAGE_FILES - kept.length)));
  };

  const handleSubmit = (e: React.FormEvent) => {
    e.preventDefault();
    if (disabled || empty) return;
    onSubmit({ text: text.trim(), kept, added });
  };

  return (
    <FileInput
      multiple
      accept={SUPPORTED_IMPORT_ACCEPT}
      value={NO_FILES}
      onValueChange={(_, details) => {
        addFiles(details.added);
        if (details.reason === 'drop') textareaRef.current?.focus();
      }}
      onReject={rejected => rejected.forEach(({ file }) => warnTypeNotSupported(file))}
    >
      <FileInputDropzone render={<form className="composer-card" onSubmit={handleSubmit} />} pasteTarget={() => textareaRef.current}>
        {kept.length + added.length > 0 && (
          <Stack direction="row" wrap gap="sm" pt="md" px="md">
            {kept.map((file) => (
              <FileThumbnail key={file.id} chatId={chatId} file={file} onRemove={() => setKept(prev => prev.filter(f => f.id !== file.id))} />
            ))}
            {added.map((file) => (
              <FileThumbnail key={file.id} file={file.file} onRemove={() => setAdded(prev => prev.filter(f => f.id !== file.id))} />
            ))}
          </Stack>
        )}

        <TextArea
          ref={textareaRef}
          variant="unstyled"
          size="large"
          autoResize
          minRows={1}
          maxRows={12}
          defaultValue={draft.text}
          autoFocus
          submitOnEnter
          onChange={setText}
        />

        <div className="composer-toolbar">
          <FileInputTrigger render={<IconButton icon="attach" label={t('chat.attachFile')} variant="subtle" size="small" />} />
          <Box grow />
          <Button variant="ghost" size="small" onClick={onCancel}>{t('common.cancel')}</Button>
          <IconButton
            type="submit"
            icon="send"
            label={t('chat.sendMessage')}
            variant={empty ? 'outline' : 'primary'}
            size="small"
            disabled={disabled}
          />
        </div>
      </FileInputDropzone>
    </FileInput>
  );
}
