import React, { useEffect, useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Dialog } from '../common/Dialog';
import Button from '../common/Button';
import Stack from '../common/Stack';
import Text from '../common/Text';
import { ErrorCode, errorText } from '../../errors/errorCodes';
import {
  CANVAS_SIGN_IN_MESSAGE,
  completeCanvasSignIn,
  getCanvasAuthorizeUrl,
  getCanvasStatus,
} from '../../services/canvasService';

type Step = 'loading' | 'ready' | 'waiting' | 'completing' | 'error';

interface CanvasSignInMessage {
  type: string;
  code: string | null;
  state: string | null;
  error: string | null;
  errorDescription: string | null;
}

interface CanvasSignInDialogProps {
  /** True while the answer to the waiting call is being sent. */
  busy: boolean;
  /** The error from sending the answer. */
  error: string | null;
  /** Approves the waiting call. */
  onSignedIn: () => Promise<unknown>;
  /** Rejects the waiting call. */
  onCancel: () => Promise<unknown>;
}

/** Fetches a new sign-in address into setUrl, or null when that fails. */
const renewUrl = (setUrl: (url: string | null) => void) => {
  getCanvasAuthorizeUrl().then(setUrl, () => setUrl(null));
};

/**
 * The Canvas sign-in a Canvas tool call waits on. A user who is already signed in approves the
 * call at once. Otherwise the sign-in address is fetched when the dialog opens, so the button
 * opens the Canvas window directly from the click. The window posts the code back on this
 * origin; once the server has stored the sign-in, the call is approved and runs. Closing the
 * dialog rejects the call.
 */
const CanvasSignInDialog: React.FC<CanvasSignInDialogProps> = ({ busy, error, onSignedIn, onCancel }) => {
  const { t } = useTranslation();
  const [step, setStep] = useState<Step>('loading');
  const [url, setUrl] = useState<string | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  const popup = useRef<Window | null>(null);
  const signedIn = useRef(onSignedIn);
  useEffect(() => { signedIn.current = onSignedIn; }, [onSignedIn]);

  useEffect(() => {
    let cancelled = false;
    getCanvasStatus()
      .then(async status => {
        if (cancelled) return;
        if (status.connected) {
          await signedIn.current();
          return;
        }
        const next = await getCanvasAuthorizeUrl();
        if (!cancelled) {
          setUrl(next);
          setStep('ready');
        }
      })
      .catch((err: unknown) => {
        if (!cancelled) {
          setFailure(errorText(err, ErrorCode.CanvasSignInFailed, t('canvas.signIn.failed')));
          setStep('error');
        }
      });
    return () => { cancelled = true; };
  }, [t]);

  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (event.origin !== window.location.origin || event.source !== popup.current) return;
      const data = event.data as Partial<CanvasSignInMessage> | null;
      if (!data || data.type !== CANVAS_SIGN_IN_MESSAGE) return;
      popup.current = null;

      if (data.error || !data.code || !data.state) {
        setFailure(data.error === 'access_denied'
          ? t('canvas.signIn.cancelled')
          : [t('canvas.signIn.failed'), data.errorDescription].filter(Boolean).join(' '));
        setStep('error');
        renewUrl(setUrl);
        return;
      }

      setStep('completing');
      completeCanvasSignIn(data.code, data.state)
        .then(() => signedIn.current())
        .then(() => setStep('ready'))
        .catch((err: unknown) => {
          setFailure(errorText(err, ErrorCode.CanvasSignInFailed, t('canvas.signIn.failed')));
          setStep('error');
        })
        .finally(() => renewUrl(setUrl));
    };
    window.addEventListener('message', onMessage);
    return () => window.removeEventListener('message', onMessage);
  }, [t]);

  const signIn = () => {
    if (!url) return;
    const opened = window.open(url, 'chatuit-canvas-sign-in', 'popup,width=600,height=720');
    if (!opened) {
      setFailure(t('canvas.signIn.popupBlocked'));
      setStep('error');
      return;
    }
    popup.current = opened;
    setFailure(null);
    setStep('waiting');
  };

  const locked = busy || step === 'completing';

  const cancel = () => {
    if (locked) return;
    popup.current = null;
    void onCancel();
  };

  const shownError = failure ?? error;

  return (
    <Dialog
      isOpen
      onClose={cancel}
      title={t('canvas.signIn.title')}
      size="small"
      footer={(
        <>
          <Button variant="secondary" onClick={cancel} disabled={locked}>{t('common.cancel')}</Button>
          <Button variant="primary" onClick={signIn} disabled={!url || locked || step === 'loading'} autoFocus>
            {t('canvas.signIn.button')}
          </Button>
        </>
      )}
    >
      <Stack gap="md">
        <Text as="p" variant="body">{t('canvas.signIn.body')}</Text>
        {step === 'waiting' && <Text as="p" variant="body" tone="secondary">{t('canvas.signIn.waiting')}</Text>}
        {shownError && <Text as="p" variant="body" tone="danger">{shownError}</Text>}
      </Stack>
    </Dialog>
  );
};

export default CanvasSignInDialog;
