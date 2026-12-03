import { signal, Signal, computed } from "@preact/signals-react";
import type { ChatDto, ChatFileDto, ChatHeaderDto, ChatMessageDto, ChatStreamChunk, CreateChatDto, MessageActivityDto, ActivityEntryDto, UpdateChatDto, ToolCallResponseDto, ToolCallResponseResultDto, RespondToToolCallDto } from "../types/chatModels";
import { getClientToolDeclarations } from "./clientTools/clientToolRegistry";
import { abortClientToolCalls, runWaitingClientCalls } from "./clientTools/clientToolRunner";
import apiService, { ApiError } from "./apiService";
import type { EditMessageDto, PendingAnswerDto, RetryMessageDto, SendMessageDto } from "../types/chatModels";
import { TERMINAL_TOOL_STATUSES } from "../types/chatModels";
import { getAssistants, getAssistant } from "./assistantService";
import { getAppDefaults } from "./appSettingsService";
import type { AssistantDto, AssistantSummaryDto, FullAssistantDto } from "../types/assistantModels";
import type { ComposerFile, FileUpload } from "../types/fileModels";
import { fileErrorText, uploadMessageFile } from "./fileService";
import { ErrorCode } from "../errors/errorCodes";
import i18n from "i18next";

/**
 * Thrown when a message could not be sent. `failures` says which files could not be uploaded
 * and why, and is empty when something else failed.
 */
export class MessageNotSentError extends Error {
  constructor(readonly failures: { name: string; error: string }[], options?: { cause?: unknown }) {
    super("The message was not sent", options);
    this.name = "MessageNotSentError";
  }
}

const chatListSignal = signal<ChatHeaderDto[] | undefined>(undefined);
const currentChatIdSignal = signal<string | undefined>(undefined);
const userSelectedAssistantIdSignal = signal<string | undefined>(undefined);
// Red switched on before the first message of a new chat; sent when the chat is created.
const pendingRedEnabledSignal = signal<boolean>(false);

const chatCache = new Map<string, Signal<ChatDto | undefined>>();
const messageStreamCache = new Map<string, Signal<string>>();
const messageActivityCache = new Map<string, Signal<LiveActivity>>();
// Which chat a streaming message belongs to; needed to answer its tool calls.
const messageChatIds = new Map<string, string>();
const chatNotFoundCache = new Map<string, Signal<boolean>>();

const OPTIMISTIC_USER_MESSAGE_ID = "optimistic-user";
const OPTIMISTIC_REPLY_ID = "optimistic-reply";

// Chunk throttling buffers
const chunkBuffers = new Map<string, ChatStreamChunk[]>();
const flushTimers = new Map<string, ReturnType<typeof setTimeout>>();

let chatListLoadingPromise: Promise<void> | null = null;
let streamMessageCallback: ((messageId: string) => void) | null = null;

export function setStreamMessageCallback(callback: (messageId: string) => void): void {
    streamMessageCallback = callback;
}

export function getChats(): Signal<ChatHeaderDto[] | undefined> {
  if (chatListSignal.value === undefined && !chatListLoadingPromise) {
    invalidateChats();
  }
  return chatListSignal;
}

export async function invalidateChats(): Promise<void> {
  if (chatListLoadingPromise) {
    return chatListLoadingPromise;
  }

  chatListLoadingPromise = (async () => {
    try {
      const chats = await apiService<ChatHeaderDto[]>("/api/Chats");
      chatListSignal.value = chats;
    } catch (error) {
      console.error("Error invalidating chats:", error);
    } finally {
      chatListLoadingPromise = null;
    }
  })();

  return chatListLoadingPromise;
}

async function createChat(assistantId: string): Promise<ChatDto> {
  const createChatDto: CreateChatDto = { assistantId, redEnabled: pendingRedEnabledSignal.peek() };
  return apiService.post<ChatDto>("/api/Chats", createChatDto);
}

/** The reply shown as generating until the server's reply arrives. */
function buildOptimisticReply(assistantId: string, timestamp: string): ChatMessageDto {
  return {
    id: OPTIMISTIC_REPLY_ID,
    role: "Assistant",
    timestamp,
    content: "",
    status: "Generating",
    files: [],
    assistantId,
    assistantName: getAssistant(assistantId).peek()?.name ?? "",
    tokenCounts: {},
    fileTokenCounts: {},
    optimistic: true
  };
}

/** The uploads of the files, each waiting. */
function waitingUploads(files: ComposerFile[]): FileUpload[] {
  return files.map(file => ({ id: file.id, name: file.file.name, status: "waiting", progress: 0 }));
}

function buildOptimisticMessages(content: string, files: ComposerFile[], assistantId: string): ChatMessageDto[] {
  const timestamp = new Date().toISOString();
  const uploads = waitingUploads(files);

  return [
    {
      id: OPTIMISTIC_USER_MESSAGE_ID,
      role: "User",
      timestamp,
      content,
      status: "Success",
      files: [],
      uploads,
      assistantId: "",
      assistantName: "",
      tokenCounts: {},
      fileTokenCounts: {},
      optimistic: true
    },
    buildOptimisticReply(assistantId, timestamp)
  ];
}

function removeOptimisticMessages(chatId: string): void {
  const chatSignal = chatCache.get(chatId);
  if (chatSignal?.value) {
    chatSignal.value = { ...chatSignal.value, messages: chatSignal.value.messages.filter(m => !m.optimistic) };
  }
}

/** Changes the upload of one file on the chat's optimistic user message. */
function setUpload(chatId: string, fileId: string, change: Partial<FileUpload>): void {
  const chatSignal = chatCache.get(chatId);
  if (!chatSignal?.value) return;
  chatSignal.value = {
    ...chatSignal.value,
    messages: chatSignal.value.messages.map(message => message.uploads
      ? { ...message, uploads: message.uploads.map(upload => upload.id === fileId ? { ...upload, ...change } : upload) }
      : message)
  };
}

/**
 * Uploads the files to the message, one at a time, so the message gets them in the order they
 * were picked. Each file's progress shows on the message that shows the uploads. Returns the ids
 * of the stored files. Throws MessageNotSentError, naming the file that failed and why, at the
 * first one that fails.
 */
async function uploadFiles(chatId: string, messageId: string, files: ComposerFile[]): Promise<string[]> {
  const ids: string[] = [];
  for (const file of files) {
    setUpload(chatId, file.id, { status: "uploading", progress: 0 });
    try {
      const stored = await uploadMessageFile(chatId, messageId, file.file, (progress) => {
        setUpload(chatId, file.id, progress < 1 ? { status: "uploading", progress } : { status: "converting", progress: 1 });
      });
      setUpload(chatId, file.id, { status: "done", progress: 1, name: stored.sourceFilename });
      ids.push(stored.id);
    } catch (error) {
      console.error(`Failed to upload file ${file.file.name}:`, error);
      throw new MessageNotSentError([{ name: file.file.name, error: fileErrorText(error, ErrorCode.UploadFailed, i18n.t("files.uploadFailed")) }]);
    }
  }
  return ids;
}

/**
 * Creates the chat, opens it through `onCreated` with the optimistic messages, and sends the
 * message. Throws MessageNotSentError when the message could not be sent: the caller deletes the chat.
 */
export async function sendNewChatMessage(
  content: string,
  files: ComposerFile[],
  assistantId: string,
  onCreated: (chatId: string) => void
): Promise<void> {
  const created = await createChat(assistantId);

  chatCache.set(created.id, signal<ChatDto | undefined>({
    ...created,
    messages: buildOptimisticMessages(content, files, assistantId)
  }));
  onCreated(created.id);

  await postMessage(created.id, content, files, assistantId);
}

// The server broadcasts ChatListUpdated after each of these, which refetches the list.
// The local signal writes below only exist so the UI does not lag a round-trip.

export async function renameChat(chatId: string, name: string): Promise<void> {
  const trimmed = name.trim();

  try {
    const update: UpdateChatDto = { name: trimmed };
    await apiService(`/api/Chats/${chatId}`, {
      method: 'PATCH',
      body: JSON.stringify(update),
    });

    chatListSignal.value = chatListSignal.value?.map(chat =>
      chat.id === chatId ? { ...chat, name: trimmed } : chat
    );

    // The main header reads the name off the full chat, not the list header.
    const chatSignal = chatCache.get(chatId);
    if (chatSignal?.value) {
      chatSignal.value = { ...chatSignal.value, name: trimmed };
    }
  } catch (error) {
    console.error(`Error renaming chat ${chatId}:`, error);
    throw error;
  }
}

export async function setChatFavorite(chatId: string, isFavorite: boolean): Promise<void> {
  try {
    const update: UpdateChatDto = { isFavorite };
    await apiService(`/api/Chats/${chatId}`, {
      method: 'PATCH',
      body: JSON.stringify(update),
    });

    chatListSignal.value = chatListSignal.value?.map(chat =>
      chat.id === chatId ? { ...chat, isFavorite } : chat
    );

    const chatSignal = chatCache.get(chatId);
    if (chatSignal?.value) {
      chatSignal.value = { ...chatSignal.value, isFavorite };
    }
  } catch (error) {
    console.error(`Error updating favorite for chat ${chatId}:`, error);
    throw error;
  }
}

// Drops every local trace of a chat that no longer exists on the server.
function purgeChatCaches(chatId: string): void {
  chatListSignal.value = chatListSignal.value?.filter(chat => chat.id !== chatId);

  chatCache.delete(chatId);
  chatNotFoundCache.delete(chatId);
  for (const key of Array.from(fileContentCache.keys())) {
    if (key.startsWith(`${chatId}/`)) {
      fileContentCache.delete(key);
    }
  }
}

/** Aborts the client tool calls running for the messages of a chat. */
function abortChatClientToolCalls(chatId: string): void {
  for (const message of chatCache.get(chatId)?.value?.messages ?? []) {
    abortClientToolCalls(message.id);
  }
}

export async function deleteChat(chatId: string): Promise<void> {
  try {
    await apiService(`/api/Chats/${chatId}`, { method: 'DELETE' });

    abortChatClientToolCalls(chatId);
    purgeChatCaches(chatId);
  } catch (error) {
    console.error(`Error deleting chat ${chatId}:`, error);
    throw error;
  }
}

/** Deletes every chat of the user on the server, favourites included, and every local trace of them. */
export async function deleteAllChats(): Promise<void> {
  await apiService.delete('/api/Chats');

  chatListSignal.value = [];
  chatCache.clear();
  chatNotFoundCache.clear();
  fileContentCache.clear();
}

/** Downloads every chat of the user as a zip: all chats in one file in the format, and the chats' files. */
export async function exportChats(format: 'json' | 'markdown' | 'txt'): Promise<void> {
  const blob = await apiService.getBlob(`/api/Chats/export?format=${encodeURIComponent(format)}`);
  const url = URL.createObjectURL(blob);
  const link = document.createElement('a');
  link.href = url;
  link.download = `chatuit-export-${new Date().toISOString().split('T')[0]}.zip`;
  document.body.appendChild(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 60_000);
}

/**
 * Sends the message with its files. `answers` are answers the user gave to calls the chat waits
 * on, sent with it. Throws MessageNotSentError when the message could not be sent.
 */
export async function sendMessage(chatId: string, content: string, files: ComposerFile[], answers: PendingAnswerDto[] = []): Promise<void> {
  const assistantId = getCurrentAssistantId().value;
  if (!assistantId) {
    throw new Error("No assistant selected");
  }

  const chatSignal = getChat(chatId);
  if (chatSignal.value) {
    chatSignal.value = {
      ...chatSignal.value,
      messages: [...chatSignal.value.messages, ...buildOptimisticMessages(content, files, assistantId)]
    };
  }

  try {
    await postMessage(chatId, content, files, assistantId, answers);
  } catch (error) {
    removeOptimisticMessages(chatId);
    throw error;
  }
}

/**
 * Creates the message on the server, uploads its files to it, and starts the reply. When a step
 * fails, the message is deleted on the server with the files uploaded to it, and
 * MessageNotSentError is thrown.
 */
async function postMessage(chatId: string, content: string, files: ComposerFile[], assistantId: string, answers: PendingAnswerDto[] = []): Promise<void> {
  let messageId: string | undefined;
  try {
    messageId = (await apiService.post<{ id: string }>(`/api/Chats/${chatId}/messages`, { content })).id;
    await uploadFiles(chatId, messageId, files);

    const messageDto: SendMessageDto = {
      assistantId,
      clientTools: getClientToolDeclarations(),
      timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
      answers: answers.length > 0 ? answers : null,
    };
    await apiService.post(`/api/Chats/${chatId}/messages/${messageId}/send`, messageDto);
  } catch (error) {
    if (messageId !== undefined) {
      await apiService.delete(`/api/Chats/${chatId}/messages/${messageId}`).catch(() => {});
    }
    throw error instanceof MessageNotSentError ? error : new MessageNotSentError([], { cause: error });
  }
}

/** What the server needs to answer a message again: the assistant, the client's tools and its time zone. */
function replyRequest(): RetryMessageDto {
  const assistantId = getCurrentAssistantId().value;
  if (!assistantId) {
    throw new Error("No assistant selected");
  }
  return {
    assistantId,
    clientTools: getClientToolDeclarations(),
    timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
  };
}

/**
 * Shows the chat up to the user message at `userIndex`, changed by `change`, with the reply as
 * generating, until the server's chat arrives.
 */
function showAnswerAgain(chatId: string, userIndex: number, assistantId: string, change: (message: ChatMessageDto) => ChatMessageDto): void {
  const chatSignal = getChat(chatId);
  const chat = chatSignal.value;
  if (!chat) return;
  const kept = chat.messages.slice(0, userIndex + 1);
  kept[userIndex] = change(kept[userIndex]);
  chatSignal.value = { ...chat, messages: [...kept, buildOptimisticReply(assistantId, new Date().toISOString())] };
}

/** Puts back the chat as the server has it, after an answer again failed. */
async function restoreChat(chatId: string): Promise<void> {
  removeOptimisticMessages(chatId);
  await invalidateChat(chatId);
}

/**
 * Answers a message again: a user message, or the user message before an assistant message. The
 * later messages are replaced by the new reply.
 */
export async function retryMessage(chatId: string, messageId: string): Promise<void> {
  const request = replyRequest();
  const messages = getChat(chatId).value?.messages ?? [];
  const index = messages.findIndex(m => m.id === messageId);
  const userIndex = messages[index]?.role === "User" ? index : messages.slice(0, Math.max(index, 0)).map(m => m.role).lastIndexOf("User");
  if (userIndex >= 0) {
    showAnswerAgain(chatId, userIndex, request.assistantId, message => message);
  }

  try {
    await apiService.post(`/api/Chats/${chatId}/messages/${messageId}/retry`, request);
  } catch (error) {
    await restoreChat(chatId);
    throw error;
  }
}

/**
 * Changes the text and files of a user message and answers it again. `keptFiles` are the files of
 * the message it keeps, `newFiles` the files added. The new files are uploaded to a created message
 * first, which the server deletes. Throws MessageNotSentError when the message could not be changed.
 */
export async function editMessage(chatId: string, messageId: string, content: string, keptFiles: ChatFileDto[], newFiles: ComposerFile[]): Promise<void> {
  const request = replyRequest();
  const userIndex = getChat(chatId).value?.messages.findIndex(m => m.id === messageId) ?? -1;
  if (userIndex >= 0) {
    showAnswerAgain(chatId, userIndex, request.assistantId, message => ({ ...message, content, files: keptFiles, uploads: waitingUploads(newFiles) }));
  }

  let uploadMessageId: string | undefined;
  try {
    let uploadedIds: string[] = [];
    if (newFiles.length > 0) {
      uploadMessageId = (await apiService.post<{ id: string }>(`/api/Chats/${chatId}/messages`, { content: "" })).id;
      uploadedIds = await uploadFiles(chatId, uploadMessageId, newFiles);
    }

    const edit: EditMessageDto = { ...request, content, fileIds: [...keptFiles.map(file => file.id), ...uploadedIds], uploadMessageId: uploadMessageId ?? null };
    await apiService.post(`/api/Chats/${chatId}/messages/${messageId}/edit`, edit);
  } catch (error) {
    if (uploadMessageId !== undefined) {
      await apiService.delete(`/api/Chats/${chatId}/messages/${uploadMessageId}`).catch(() => {});
    }
    await restoreChat(chatId);
    throw error instanceof MessageNotSentError ? error : new MessageNotSentError([], { cause: error });
  }
}

/** Creates a new chat with a copy of the chat up to and including the message. Returns the new chat's id. */
export async function branchChat(chatId: string, messageId: string): Promise<string> {
  const { id } = await apiService.post<{ id: string }>(`/api/Chats/${chatId}/messages/${messageId}/branch`, {});
  await invalidateChats();
  return id;
}

/**
 * Stops a running generation. For a new message the server undoes the whole send (`undone`) —
 * both the assistant message and the user message that triggered it are deleted, and the chat too
 * if it is left empty — so the caller is responsible for putting the text back in the composer. A
 * message that continued after waiting is stopped and keeps what it had, and a message that waits
 * on the user is closed and keeps what it had: the server no longer waits on its calls.
 *
 * `cancelled` is false when the generation had already finished: leave the chat alone.
 * The client tool calls running for the message are aborted once the server has answered. When
 * the request fails they keep running.
 */
export async function cancelGeneration(chatId: string, messageId: string): Promise<{ cancelled: boolean; undone: boolean }> {
  try {
    const response = await apiService.post<{ cancelled: boolean; undone: boolean }>(
      `/api/Chats/${chatId}/messages/${messageId}/cancel`,
      {}
    );
    abortClientToolCalls(messageId);
    return { cancelled: response?.cancelled === true, undone: response?.undone === true };
  } catch (error) {
    console.error(`Error cancelling generation for message ${messageId}:`, error);
    throw error;
  }
}

// The chat is gone server-side once its last exchange is cancelled away; drop it locally too
// instead of waiting for a refetch that would 404, and abort its running client tool calls.
export function forgetChat(chatId: string): void {
  abortChatClientToolCalls(chatId);
  purgeChatCaches(chatId);
}

// Chat file content is loaded on demand (the chat DTO only carries file metadata).
const fileContentCache = new Map<string, Promise<ChatFileDto>>();

export function fetchChatFile(chatId: string, fileId: string): Promise<ChatFileDto> {
  const cacheKey = `${chatId}/${fileId}`;
  let pending = fileContentCache.get(cacheKey);

  if (!pending) {
    pending = apiService<ChatFileDto>(`/api/Chats/${chatId}/files/${fileId}`);
    fileContentCache.set(cacheKey, pending);
    pending.catch(() => fileContentCache.delete(cacheKey));
  }

  return pending;
}

export function getChat(chatId: string): Signal<ChatDto | undefined> {
  let chatSignal = chatCache.get(chatId);

  if (!chatSignal) {
    chatSignal = signal<ChatDto | undefined>(undefined);
    chatCache.set(chatId, chatSignal);

    invalidateChat(chatId);
  }

  return chatSignal;
}


// Counts can arrive after the message itself (a backfill on a later read), so the merge
// compares them and must not treat a newly counted message as unchanged.
function sameTokenCounts(a: Record<string, number> | undefined, b: Record<string, number> | undefined): boolean {
  const aKeys = Object.keys(a ?? {});
  const bKeys = Object.keys(b ?? {});
  return aKeys.length === bKeys.length && aKeys.every(key => a![key] === b?.[key]);
}

// A message that waits changes only in its activity when one of its calls is answered; other
// messages change their activity only together with their status or content.
function sameActivity(existing: ChatMessageDto, next: ChatMessageDto): boolean {
  if (existing.status !== "AwaitingUser" && next.status !== "AwaitingUser") {
    return true;
  }
  return JSON.stringify(existing.activity ?? null) === JSON.stringify(next.activity ?? null);
}

export async function invalidateChat(chatId: string): Promise<void> {
  try {
    const chatSignal = chatCache.get(chatId);
    const currentChat = chatSignal?.value;
    
    const chat = await apiService<ChatDto>(`/api/Chats/${chatId}`);
    
    // Smart merge: preserve object references for unchanged messages to prevent unnecessary rerenders
    if (currentChat) {
      const mergedMessages = chat.messages.map(newMessage => {
        const existingMessage = currentChat.messages.find(m => m.id === newMessage.id);
        
        if (existingMessage && 
            existingMessage.content === newMessage.content &&
            existingMessage.status === newMessage.status &&
            existingMessage.timestamp === newMessage.timestamp &&
            existingMessage.assistantName === newMessage.assistantName &&
            sameTokenCounts(existingMessage.tokenCounts, newMessage.tokenCounts) &&
            sameActivity(existingMessage, newMessage)) {
          return existingMessage;
        }
        
        return newMessage;
      });
      
      chat.messages = mergedMessages;
      
      // Clean up stream caches for messages that are no longer generating — including
      // messages that vanished entirely, which is what a cancelled generation leaves behind.
      currentChat.messages.forEach(oldMessage => {
        const newMessage = mergedMessages.find(m => m.id === oldMessage.id);
        if (oldMessage.status === "Generating" && (!newMessage || newMessage.status !== "Generating")) {
          messageStreamCache.delete(oldMessage.id);
          messageActivityCache.delete(oldMessage.id);
          messageChatIds.delete(oldMessage.id);
        }
      });
    }
    
    const optimisticMessages = chatSignal?.value?.messages.filter(m => m.optimistic) ?? [];
    const messagesBeforeSend = (chatSignal?.value?.messages.length ?? 0) - optimisticMessages.length;
    if (optimisticMessages.length > 0 && chat.messages.length <= messagesBeforeSend) {
      chat.messages = [...chat.messages, ...optimisticMessages];
    }

    if (chatSignal) {
      chatSignal.value = chat;
    } else {
      chatCache.set(chatId, signal(chat));
    }
    runWaitingClientCalls(chat);

    // clear any prior not-found flag
    const nf = chatNotFoundCache.get(chatId);
    if (nf) nf.value = false;
  } catch (error: unknown) {
    const msg = error instanceof Error ? error.message : "";
    const status = error instanceof ApiError ? error.status : undefined;
    const is404 = status === 404 || msg.startsWith("API call failed: 404");
    if (!is404) {
      console.error(`Error invalidating chat ${chatId}:`, error);
    }
    let nf = chatNotFoundCache.get(chatId);
    if (!nf) {
      nf = signal<boolean>(false);
      chatNotFoundCache.set(chatId, nf);
    }
    nf.value = !!is404;

    if (!chatCache.get(chatId)) {
      chatCache.set(chatId, signal<ChatDto | undefined>(undefined));
    }
  }
}

export function getStreamSignal(messageId: string, chatId?: string): Signal<string> {
  if (chatId) messageChatIds.set(messageId, chatId);
  let streamSignal = messageStreamCache.get(messageId);
  
  if (!streamSignal) {
    streamSignal = signal<string>("");
    messageStreamCache.set(messageId, streamSignal);

    if (streamMessageCallback) {
      streamMessageCallback(messageId);
    }
  }
  
  return streamSignal;
}

/** What the message's generation is doing right now. */
export type GenerationPhase = "starting" | "thinking" | "tool" | "writing" | "done";

/**
 * The activity of a message as it streams in, rebuilt chunk by chunk. `final` is set once the
 * server sends its summary; until then the totals are derived from the entries.
 */
export interface LiveActivity {
  entries: ActivityEntryDto[];
  phase: GenerationPhase;
  /** Server-side time when the current phase began, ms since generation start. */
  phaseStartedMs: number;
  /** Server-side time of the latest chunk, ms since generation start. */
  lastElapsedMs: number;
  /** Local clock (Date.now) when the latest chunk was applied; lets the UI count on between chunks. */
  receivedAt: number;
  /** True once any message text has arrived. */
  hasText: boolean;
  final: MessageActivityDto | null;
  /** The chat this message belongs to, once known. */
  chatId: string | null;
}

const EMPTY_ACTIVITY: LiveActivity = {
  entries: [],
  phase: "starting",
  phaseStartedMs: 0,
  lastElapsedMs: 0,
  receivedAt: 0,
  hasText: false,
  final: null,
  chatId: null,
};

/**
 * The live activity of a generating message. `stored` is the activity the message already has:
 * a message that continues after waiting starts from it.
 */
export function getActivitySignal(messageId: string, chatId?: string, stored?: MessageActivityDto | null): Signal<LiveActivity> {
  if (chatId) messageChatIds.set(messageId, chatId);
  let activitySignal = messageActivityCache.get(messageId);
  if (!activitySignal) {
    // Anchored to now so the counter ticks from when the message appeared until the first
    // chunk brings the server's own timing.
    activitySignal = signal<LiveActivity>({
      ...EMPTY_ACTIVITY,
      receivedAt: Date.now(),
      ...(stored ? { entries: stored.entries, phase: "tool" as GenerationPhase, phaseStartedMs: stored.totalMs, lastElapsedMs: stored.totalMs } : {}),
    });
    messageActivityCache.set(messageId, activitySignal);
  }
  return activitySignal;
}

function applyChunk(activity: LiveActivity, chunk: ChatStreamChunk): LiveActivity {
  const entries = activity.entries;
  const last = entries[entries.length - 1];
  const base = { ...activity, lastElapsedMs: chunk.elapsedMs, receivedAt: Date.now() };

  // Updates the tool entry the chunk refers to; entries are immutable so the signal changes.
  const updateTool = (patch: Partial<ActivityEntryDto>): ActivityEntryDto[] =>
    entries.map(entry =>
      entry.type === "Tool" && entry.toolCallId === chunk.toolCallId && !TERMINAL_TOOL_STATUSES.has(entry.status)
        ? { ...entry, ...patch }
        : entry);

  switch (chunk.kind) {
    case "Text":
      return base.phase === "writing"
        ? { ...base, hasText: true }
        : { ...base, hasText: true, phase: "writing", phaseStartedMs: chunk.elapsedMs };
    case "Thinking": {
      const delta = chunk.text ?? "";
      if (base.phase === "thinking" && last && last.type === "Thinking" && last.endedMs === null) {
        const updated: ActivityEntryDto = { ...last, text: (last.text ?? "") + delta };
        return { ...base, entries: [...entries.slice(0, -1), updated] };
      }
      const entry: ActivityEntryDto = {
        type: "Thinking",
        startedMs: chunk.elapsedMs,
        endedMs: null,
        text: delta,
        toolCallId: null,
        toolName: null,
        argumentsJson: null,
        result: null,
        isError: false,
        execution: "server",
        status: "running",
        preview: null,
        questions: null,
        response: null,
      };
      return { ...base, entries: [...closeOpenEntries(entries, chunk.elapsedMs), entry], phase: "thinking", phaseStartedMs: chunk.elapsedMs };
    }
    case "ToolStart": {
      const entry: ActivityEntryDto = {
        type: "Tool",
        startedMs: chunk.elapsedMs,
        endedMs: null,
        text: null,
        toolCallId: chunk.toolCallId,
        toolName: chunk.toolName,
        argumentsJson: chunk.argumentsJson,
        result: null,
        isError: false,
        execution: chunk.execution ?? "server",
        status: "running",
        preview: null,
        questions: null,
        response: null,
      };
      return { ...base, entries: [...closeOpenEntries(entries, chunk.elapsedMs), entry], phase: "tool", phaseStartedMs: chunk.elapsedMs };
    }
    case "ToolConfirmationRequested":
      return { ...base, entries: updateTool({ status: "awaitingConfirmation", preview: chunk.preview, argumentsJson: chunk.argumentsJson ?? undefined }) };
    case "ToolQuestionRequested":
      return { ...base, entries: updateTool({ status: "awaitingAnswer", questions: chunk.questions }) };
    case "ToolClientCallRequested":
      return { ...base, entries: updateTool({ status: "awaitingClient", argumentsJson: chunk.argumentsJson ?? undefined }) };
    case "ToolStatus":
      return { ...base, entries: updateTool({ status: chunk.status ?? "running", argumentsJson: chunk.argumentsJson ?? undefined }) };
    case "ToolEnd":
      return {
        ...base,
        entries: updateTool({
          endedMs: chunk.elapsedMs,
          result: chunk.result,
          isError: chunk.isError,
          status: chunk.status ?? (chunk.isError ? "error" : "completed"),
        }),
      };
    case "Continued":
      return { ...base, entries: chunk.activity?.entries ?? entries, phase: "tool", phaseStartedMs: chunk.elapsedMs };
    case "Done":
    case "AwaitingUser":
      return {
        ...base,
        entries: chunk.activity?.entries ?? closeOpenEntries(entries, chunk.elapsedMs),
        phase: "done",
        phaseStartedMs: chunk.elapsedMs,
        final: chunk.activity,
      };
    default: {
      // An unknown kind from a newer server must not corrupt the activity; ignore it.
      const _exhaustive: never = chunk.kind;
      void _exhaustive;
      return base;
    }
  }
}

function closeOpenEntries(entries: ActivityEntryDto[], endedMs: number): ActivityEntryDto[] {
  return entries.map(entry => (entry.endedMs === null ? { ...entry, endedMs } : entry));
}

function flushBuffer(messageId: string): void {
  const buffer = chunkBuffers.get(messageId);
  if (!buffer || buffer.length === 0) return;

  let text = "";
  let activity = getActivitySignal(messageId).value;
  for (const chunk of buffer) {
    if (chunk.kind === "Text") {
      text += chunk.text ?? "";
    }
    activity = applyChunk(activity, chunk);
  }
  const chatId = messageChatIds.get(messageId) ?? activity.chatId;
  activity = { ...activity, chatId: chatId ?? null };

  // One signal write per flush, so a burst of chunks costs one render. The signal is created
  // directly rather than through getStreamSignal: a chunk means the hub stream is already
  // subscribed, and subscribing again would replay it.
  if (text.length > 0) {
    let streamSignal = messageStreamCache.get(messageId);
    if (!streamSignal) {
      streamSignal = signal<string>("");
      messageStreamCache.set(messageId, streamSignal);
    }
    streamSignal.value += text;
  }
  getActivitySignal(messageId).value = activity;

  chunkBuffers.delete(messageId);
  flushTimers.delete(messageId);
}

/**
 * Answers a tool call a message waits on, then reloads the chat: the entry now holds the
 * answer, and the last answer the message waited for sets it generating again. A 409 means
 * the call no longer waits (another tab answered, or a new message left it unanswered); it is
 * returned as not accepted, not raised, and the client tool calls running for the message are aborted.
 */
export async function respondToToolCall(
  chatId: string,
  messageId: string,
  toolCallId: string,
  response: ToolCallResponseDto,
): Promise<ToolCallResponseResultDto> {
  const endpoint = `/api/Chats/${chatId}/messages/${messageId}/tool-calls/${toolCallId}/respond`;
  const body: RespondToToolCallDto = {
    ...response,
    clientTools: getClientToolDeclarations(),
    timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
  };
  try {
    return await apiService.post<ToolCallResponseResultDto>(endpoint, body);
  } catch (error) {
    if (error instanceof ApiError && error.status === 409) {
      abortClientToolCalls(messageId);
      return { accepted: false, continued: false };
    }
    throw error;
  } finally {
    void invalidateChat(chatId);
  }
}

export function receiveMessageChunk(messageId: string, chunk: ChatStreamChunk): void {
  let buffer = chunkBuffers.get(messageId);
  if (!buffer) {
    buffer = [];
    chunkBuffers.set(messageId, buffer);
  }
  buffer.push(chunk);
  
  if (!flushTimers.has(messageId)) {
    const timer = setTimeout(() => flushBuffer(messageId), 250);
    flushTimers.set(messageId, timer);
  }
}

export function clearStreamCache(messageId?: string): void {
  if (messageId) {
    messageStreamCache.delete(messageId);
    messageActivityCache.delete(messageId);
    messageChatIds.delete(messageId);
    
    const timer = flushTimers.get(messageId);
    if (timer) {
      clearTimeout(timer);
      flushTimers.delete(messageId);
    }
    chunkBuffers.delete(messageId);
  } else {
    messageStreamCache.clear();
    messageActivityCache.clear();
    messageChatIds.clear();
    
    flushTimers.forEach(timer => clearTimeout(timer));
    flushTimers.clear();
    chunkBuffers.clear();
  }
}

/** Whether the current chat, or the new chat being started, allows red data. */
export function getRedEnabled(): Signal<boolean> {
  return computed(() => {
    const chatId = currentChatIdSignal.value;
    if (!chatId) return pendingRedEnabledSignal.value;
    return getChat(chatId).value?.redEnabled
      ?? chatListSignal.value?.find(chat => chat.id === chatId)?.redEnabled
      ?? false;
  });
}

/**
 * Switches red data on or off for the new chat being started, or allows red data in the current
 * chat. In an existing chat the server also switches the chat to the assistant the user has
 * picked, since that is the one it checks is red.
 */
export async function toggleRed(): Promise<void> {
  const chatId = currentChatIdSignal.peek();
  if (!chatId) {
    pendingRedEnabledSignal.value = !pendingRedEnabledSignal.peek();
    return;
  }

  const assistantId = userSelectedAssistantIdSignal.peek();
  try {
    const update: UpdateChatDto = { redEnabled: true, assistantId };
    await apiService(`/api/Chats/${chatId}`, {
      method: 'PATCH',
      body: JSON.stringify(update),
    });

    const changes = assistantId ? { redEnabled: true, assistantId } : { redEnabled: true };
    chatListSignal.value = chatListSignal.value?.map(chat =>
      chat.id === chatId ? { ...chat, ...changes } : chat
    );

    const chatSignal = chatCache.get(chatId);
    if (chatSignal?.value) {
      chatSignal.value = { ...chatSignal.value, ...changes };
    }
  } catch (error) {
    console.error(`Error allowing red data in chat ${chatId}:`, error);
  }
}

export function getChatNotFound(chatId: string): Signal<boolean> {
  let nf = chatNotFoundCache.get(chatId);
  if (!nf) {
    nf = signal<boolean>(false);
    chatNotFoundCache.set(chatId, nf);
  }
  return nf;
}

export function getStreamCacheInfo(): { size: number; messageIds: string[] } {
  return {
    size: messageStreamCache.size,
    messageIds: Array.from(messageStreamCache.keys())
  };
}

export function getCurrentChatId(): Signal<string | undefined> {
  return currentChatIdSignal;
}

export function setCurrentChatId(chatId: string | undefined): void {
  currentChatIdSignal.value = chatId;
  userSelectedAssistantIdSignal.value = undefined;
  pendingRedEnabledSignal.value = false;
}

/**
 * Where a new chat starts, in order: the assistant this user pinned, the org-wide default an
 * admin chose, then the first system assistant as a last resort.
 *
 * A pin is re-checked here on every read rather than being cleared when it stops being usable,
 * so switching a pinned assistant's model to one that is not default-eligible makes the pin
 * inactive, and switching it back makes it work again. Visibility is deliberately not part of
 * this: hiding an assistant from the selector must not silently unset the pin.
 */
function getResolvedDefaultAssistantId(): Signal<string | undefined> {
  return computed(() => {
    const assistantList = getAssistants().value;
    if (!assistantList) return undefined;

    const all = [...assistantList.owned, ...assistantList.system, ...assistantList.shared];

    const pinned = assistantList.defaultAssistantId
      ? all.find(a => a.id === assistantList.defaultAssistantId)
      : undefined;
    if (pinned?.canBeDefault) return pinned.id;

    const orgDefaultId = getAppDefaults().value?.defaultAssistantId;
    const orgDefault = orgDefaultId ? all.find(a => a.id === orgDefaultId) : undefined;
    if (orgDefault) return orgDefault.id;

    return assistantList.system[0]?.id;
  });
}

function getAutomaticAssistantId(): Signal<string | undefined> {
  return computed(() => {
    const chatId = currentChatIdSignal.value;

    // An existing chat keeps the assistant it was created with.
    if (chatId && chatId !== "new") {
      const chats = chatListSignal.value;
      const chatHeader = chats?.find(c => c.id === chatId);
      if (chatHeader?.assistantId) return chatHeader.assistantId;
    }

    return getResolvedDefaultAssistantId().value;
  });
}

export function getCurrentAssistantId(): Signal<string | undefined> {
  return computed(() => {
    return userSelectedAssistantIdSignal.value || getAutomaticAssistantId().value;
  });
}

/** Picks the assistant for the current chat. While red is allowed, only red assistants are taken. */
export function setUserSelectedAssistantId(assistantId: string): void {
  if (getRedEnabled().peek() && getAssistant(assistantId).peek()?.classification !== 'Red') return;
  userSelectedAssistantIdSignal.value = assistantId;
}

export function clearUserSelectedAssistantId(): void {
  userSelectedAssistantIdSignal.value = undefined;
}

export function getRecentAssistants(): Signal<AssistantDto[]> {
  return computed(() => {
    const defaultId = getResolvedDefaultAssistantId().value;
    const chats = [...(chatListSignal.value ?? [])].sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt));
    const ids = [...new Set(chats.map(c => c.assistantId))].filter(id => id !== defaultId);
    return ids
      .map(id => getAssistant(id).value)
      .filter((a): a is AssistantDto => !!a?.isVisible)
      .slice(0, 3);
  });
}

export function getSelectableAssistants(): Signal<AssistantDto[]> {
  return computed(() => {
    const assistantList = getAssistants().value;
    const currentAssistantId = getCurrentAssistantId().value;

    if (!assistantList) return [];

    // The wire format carries the category as the bucket an assistant sits in;
    // tag each one so consumers can still tell owned/system/shared apart after
    // the buckets are flattened.
    const tag = (
      assistants: (FullAssistantDto | AssistantSummaryDto)[],
      type: AssistantDto['type']
    ): AssistantDto[] => assistants.map(a => ({ ...a, type } as AssistantDto));

    // Always include whichever assistant a new chat actually starts on, so it can never be
    // missing from the picker. getAssistant resolves the category for us.
    const resolvedDefaultId = getResolvedDefaultAssistantId().value;
    const defaultAssistant = resolvedDefaultId ? getAssistant(resolvedDefaultId).value : undefined;

    const visibleAssistants = [
      ...tag(assistantList.owned.filter(a => a.isVisible), 'owned'),
      ...tag(assistantList.system.filter(a => a.isVisible), 'system'),
      ...tag(assistantList.shared.filter(a => a.isVisible), 'shared')
    ];

    let hiddenCurrentAssistant = null;
    if (currentAssistantId) {
      const currentAssistant = getAssistant(currentAssistantId).value;
      if (currentAssistant && !currentAssistant.isVisible) {
        hiddenCurrentAssistant = currentAssistant;
      }
    }

    const allAssistants = [defaultAssistant, ...visibleAssistants, hiddenCurrentAssistant].filter(Boolean) as AssistantDto[];
    return Array.from(new Map(allAssistants.map(a => [a.id, a])).values());
  });
}
