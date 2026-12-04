import React, { useEffect } from 'react'
import { useLocation, useNavigate } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import ChatHistory from './ChatHistory'
import ChatInput from './ChatInput'
import ConversationPanel from './ConversationPanel'
import ChatBackdrop from './ChatBackdrop'
import { usePreference } from '@ui-sdk/react/preferences'
import { chatBackground } from '../../services/appearance'
import NewChatWelcome from './NewChatWelcome'
import Stack from '../common/Stack'
import { setCurrentChatId, getChatNotFound } from '../../services/chatService'
import { conversationPanelOpenSignal } from '../../services/uiService'
import { useSignals } from '@preact/signals-react/runtime'
import { addNotification } from '../../services/notificationService'
import { ErrorCode, formatError } from '../../errors/errorCodes'
import { useChatCache } from '../../hooks/useChatCache'
import useMediaQuery from '../../hooks/useMediaQuery'
import { WIDE } from '../common/breakpoints';
import { parseRoute } from '../../utils/routes';
import './ChatSurface.css';

// A column that fills the remaining space of its parent and clips its content
const PANE = { gap: 'none', expand: true, minHeight: '0', overflow: 'hidden' } as const

/**
 * The chat area: the opened chats, the new chat welcome and the composer, and the conversation panel beside them.
 * MainLayout renders it for every route, hidden outside the chat routes. Each opened chat stays mounted,
 * hidden while another chat is shown, until the chat cache evicts it.
 */
const ChatSurface: React.FC<{ hidden?: boolean }> = ({ hidden = false }) => {
  useSignals()
  const { t } = useTranslation()

  const navigate = useNavigate()
  const { chatId } = parseRoute(useLocation().pathname)

  const notFound = chatId ? getChatNotFound(chatId) : undefined
  const cachedIds = useChatCache(chatId)
  const isWide = useMediaQuery(WIDE)
  const showBackground = usePreference(chatBackground).value === 'on'

  useEffect(() => {
    setCurrentChatId(chatId)
  }, [chatId])

  // Goes to "/" when the requested chat does not exist
  useEffect(() => {
    if (chatId && notFound?.value) {
      addNotification({ level: 'Warning', message: formatError(t('chat.chatNotFound'), ErrorCode.ChatNotFound) })
      navigate('/')
    }
  }, [chatId, notFound?.value, navigate, t])

  // The conversation overview: open from the header toggle on a wide screen with a chat open
  const showPanel = chatId !== undefined && conversationPanelOpenSignal.value && isWide

  return (
    <Stack direction="row" gap="none" height="full" width="full" overflow="hidden" hidden={hidden} className="chat-surface">
      <Stack {...PANE} className="chat-column">
        {showBackground && <ChatBackdrop paused={hidden} />}
        {[...cachedIds].sort().map((id) => (
          <Stack key={id} {...PANE} hidden={id !== chatId}>
            <ChatHistory chatId={id} />
          </Stack>
        ))}
        <Stack {...PANE} hidden={chatId !== undefined}>
          <NewChatWelcome />
        </Stack>
        <ChatInput />
      </Stack>
      {showPanel && (
        <Stack direction="row" gap="none" grow={false} shrink={false}>
          <ConversationPanel chatId={chatId} />
        </Stack>
      )}
    </Stack>
  )
}

export default ChatSurface
