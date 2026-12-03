import { signal, type Signal } from "@preact/signals-react";
import type { ActivityEntryDto, ChatDto, ToolPreviewDto } from "../../types/chatModels";
import { respondToToolCall } from "../chatService";
import { getClientTool } from "./clientToolRegistry";
import { trackError } from "../telemetryService";

/** The calls running in this tab, by tool call id, with the message they belong to. */
const inFlight = new Map<string, { messageId: string; controller: AbortController }>();

/** The ids of the messages with calls running in this tab. */
const runningMessageIds = signal<ReadonlySet<string>>(new Set());

function updateRunningMessageIds(): void {
  runningMessageIds.value = new Set(Array.from(inFlight.values(), call => call.messageId));
}

/** The ids of the messages with client tool calls running in this tab. */
export function getRunningClientToolMessageIds(): Signal<ReadonlySet<string>> {
  return runningMessageIds;
}

/** The ids of the calls aborted in this tab. They are not run again. */
const abortedCallIds = new Set<string>();

/** Aborts the running calls of a message, or every running call when no message is given. */
export function abortClientToolCalls(messageId?: string): void {
  for (const [toolCallId, call] of inFlight) {
    if (messageId === undefined || call.messageId === messageId) {
      abortedCallIds.add(toolCallId);
      call.controller.abort();
    }
  }
}

/** The arguments of a call, parsed. Throws when they are not valid JSON. */
function parseArguments(entry: ActivityEntryDto): unknown {
  return entry.argumentsJson && entry.argumentsJson.trim().length > 0
    ? JSON.parse(entry.argumentsJson)
    : {};
}

/** Whether this client runs the tool the entry calls. */
export function isOwnClientTool(entry: ActivityEntryDto): boolean {
  return entry.toolName !== null && getClientTool(entry.toolName) !== undefined;
}

/** Whether the tool the entry calls asks the user before it runs. */
export function needsClientApproval(entry: ActivityEntryDto): boolean {
  return entry.toolName !== null && getClientTool(entry.toolName)?.preview !== undefined;
}

/** The preview the user approves before the call runs. Null when the tool has none or it fails. */
export async function previewClientToolCall(entry: ActivityEntryDto): Promise<ToolPreviewDto | null> {
  const tool = entry.toolName ? getClientTool(entry.toolName) : undefined;
  if (!tool?.preview) {
    return null;
  }

  try {
    return await tool.preview(parseArguments(entry));
  } catch (error) {
    console.error(`Preview of client tool "${entry.toolName}" failed:`, error);
    trackError("client_tool", { message: "A client tool preview failed", error, extra: { "tool.name": entry.toolName } });
    return null;
  }
}

/** Tells the server the user declined a call to a client tool. */
export async function declineClientToolCall(chatId: string, messageId: string, entry: ActivityEntryDto): Promise<void> {
  if (!entry.toolCallId) {
    return;
  }

  await respondToToolCall(chatId, messageId, entry.toolCallId, { kind: "clientResult", result: "", isError: false, decision: "reject" });
}

/**
 * Runs the calls to this client's own tools that a chat's messages wait on, except those that ask
 * the user first: the approval card runs those once approved.
 */
export function runWaitingClientCalls(chat: ChatDto): void {
  for (const message of chat.messages) {
    if (message.status !== "AwaitingUser") continue;
    for (const entry of message.activity?.entries ?? []) {
      if (entry.type === "Tool" && entry.status === "awaitingClient"
        && entry.response === null && isOwnClientTool(entry) && !needsClientApproval(entry)) {
        void runClientToolCall(chat.id, message.id, entry);
      }
    }
  }
}

/**
 * Runs a client tool a message waits on and posts the result. A tool this tab does not know is
 * left alone: another client type may own it. A call already running in this tab, or aborted in
 * it, is not run again. A call that is aborted while it runs posts nothing.
 */
export async function runClientToolCall(chatId: string, messageId: string, entry: ActivityEntryDto): Promise<void> {
  const toolCallId = entry.toolCallId;
  const tool = entry.toolName ? getClientTool(entry.toolName) : undefined;
  if (!toolCallId || !tool || inFlight.has(toolCallId) || abortedCallIds.has(toolCallId)) {
    return;
  }

  const controller = new AbortController();
  inFlight.set(toolCallId, { messageId, controller });
  updateRunningMessageIds();
  let result: string;
  let isError = false;

  try {
    // A parse failure lands in the catch below and is reported to the model as the tool's error.
    const outcome = await tool.handler(parseArguments(entry), {
      chatId,
      messageId,
      toolCallId,
      signal: controller.signal,
    });

    if (typeof outcome === "string") {
      result = outcome;
    } else {
      result = outcome.result;
      isError = outcome.isError === true;
    }
  } catch (error) {
    result = error instanceof Error ? error.message : String(error);
    isError = true;
  }

  try {
    if (!controller.signal.aborted) {
      await respondToToolCall(chatId, messageId, toolCallId, { kind: "clientResult", result, isError });
    }
  } catch (error) {
    console.error(`Failed to deliver client tool result for ${toolCallId}:`, error);
  } finally {
    inFlight.delete(toolCallId);
    updateRunningMessageIds();
  }
}
