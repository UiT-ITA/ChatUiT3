import i18n from 'i18next';
import { MAX_FILE_BYTES } from '../../services/fileService';
import { addNotification } from '../../services/notificationService';
import { ErrorCode, formatError } from '../../errors/errorCodes';
import { formatFileSize, isValidFileType } from '../../utils/fileUtils';
import type { ComposerFile } from '../../types/fileModels';

/** How many files a message can have. */
export const MAX_MESSAGE_FILES = 10;

/** Shows a warning that the file's type is not supported. */
export function warnTypeNotSupported(file: File): void {
  addNotification({ level: 'Warning', message: `${file.name}: ${formatError(i18n.t('files.typeNotSupported'), ErrorCode.FileTypeNotSupported)}` });
}

/** The files that are of a supported type and within the size limit. Shows a warning for each other file. */
export function acceptComposerFiles(files: File[]): ComposerFile[] {
  const accepted: ComposerFile[] = [];
  for (const file of files) {
    if (!isValidFileType(file)) {
      warnTypeNotSupported(file);
    } else if (file.size > MAX_FILE_BYTES) {
      addNotification({ level: 'Warning', message: `${file.name}: ${formatError(i18n.t('files.tooLarge', { limit: formatFileSize(MAX_FILE_BYTES) }), ErrorCode.FileTooLarge)}` });
    } else {
      accepted.push({ id: crypto.randomUUID(), file });
    }
  }
  return accepted;
}
