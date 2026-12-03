import React, { useEffect, useRef, useState } from 'react'
import { createResizableController, Resizable, ResizableHandle, ResizablePanel, resizableStorageKey } from '@ui-sdk/react/resizable'
import { useLocation, useNavigate } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import ChatHistory from './ChatHistory'
import ChatInput from './ChatInput'
import ConversationPanel from './ConversationPanel'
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
import { sizeToken } from '../../utils/cssTokens';
import { layoutStorage } from '../../utils/layoutStorage';
import './ChatSurface.css';

// A column that fills the remaining space of its parent and clips its content
const PANE = { gap: 'none', expand: true, minHeight: '0', overflow: 'hidden' } as const

const CHAT_PANE = 'chat-pane'
const OVERVIEW_PANEL = 'conversation-panel'
const AUTO_SAVE_ID = 'conversation-panel'
// The panels in the order they are rendered
const PANELS = [CHAT_PANE, OVERVIEW_PANEL]
const OVERVIEW_INDEX = PANELS.indexOf(OVERVIEW_PANEL)
// The layout with the overview closed and the other panels sharing the width
const CLOSED_LAYOUT = PANELS.map((id) => (id === OVERVIEW_PANEL ? 0 : 100 / (PANELS.length - 1)))

/** The overview's share of the width in the saved layout, in percent, or undefined when no open width is saved. */
const savedOverviewShare = (storage: { getItem: (key: string) => string | null }): number | undefined => {
  try {
    const share = JSON.parse(storage.getItem(resizableStorageKey(AUTO_SAVE_ID)) ?? '{}')?.[PANELS.join(',')]?.[OVERVIEW_INDEX]
    return typeof share === 'number' && share > 0 ? share : undefined
  } catch {
    return undefined
  }
}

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

  // The conversation overview is a resizable panel: open from the header toggle on a wide screen with a chat open
  const showPanel = chatId !== undefined && conversationPanelOpenSignal.value && isWide
  const [panel] = useState(createResizableController)
  const panelOpen = useRef(showPanel)
  // Saves the layout only while the panel is open, so the saved width is the open width
  const [storage] = useState(() => layoutStorage(() => panel.getLayout()[OVERVIEW_INDEX] > 0))
  // The panel's sizes, read once: it opens at the saved width, or at its token width when none is saved
  const [sizes] = useState(() => ({
    default: savedOverviewShare(storage) ?? sizeToken('--size-xs'),
    min: sizeToken('--size-xs'),
    max: sizeToken('--size-md'),
  }))

  useEffect(() => {
    panelOpen.current = showPanel
    if (showPanel) panel.expand(OVERVIEW_PANEL)
    // Closes the panel by giving the chat pane the full width, also while the surface is hidden and has no width
    else panel.setLayout(CLOSED_LAYOUT)
  }, [showPanel, panel])

  return (
    <Stack gap="none" height="full" width="full" overflow="hidden" hidden={hidden}>
      <Resizable
        controller={panel}
        autoSaveId={AUTO_SAVE_ID}
        storage={storage}
        className="chat-surface"
        // Dragging the panel closed, or Enter on its edge, closes it as the header toggle does
        onLayoutChange={() => { if (panelOpen.current && panel.isCollapsed(OVERVIEW_PANEL)) conversationPanelOpenSignal.value = false }}
      >
        <ResizablePanel id={CHAT_PANE} className="chat-surface__pane">
          <Stack {...PANE}>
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
        </ResizablePanel>
        <ResizableHandle aria-label={t('chat.panel.resize')} className="resize-handle" disabled={!showPanel} />
        <ResizablePanel id={OVERVIEW_PANEL} defaultSize={sizes.default} minSize={sizes.min} maxSize={sizes.max} collapsible className="chat-surface__pane">
          {showPanel && <ConversationPanel chatId={chatId} />}
        </ResizablePanel>
      </Resizable>
    </Stack>
  )
}

export default ChatSurface
