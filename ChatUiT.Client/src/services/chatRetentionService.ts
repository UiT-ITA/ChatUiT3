import { signal, Signal } from "@preact/signals-react";
import apiService from "./apiService";

export type ChatRetentionPeriod = '1week' | '1month' | '3months' | '1year' | 'forever';

export const CHAT_RETENTION_PERIODS: ChatRetentionPeriod[] = ['1week', '1month', '3months', '1year', 'forever'];

/** How long the user's chats are kept. With autoDelete on, the server deletes chats, other than favourites, not updated within the period. */
export interface ChatRetention {
    period: ChatRetentionPeriod;
    autoDelete: boolean;
}

const RETENTION_ENDPOINT = "/api/users/me/chat-retention";

const chatRetentionSignal = signal<ChatRetention | undefined>(undefined);

let loadingPromise: Promise<void> | null = null;

export function getChatRetention(): Signal<ChatRetention | undefined> {
    if (chatRetentionSignal.value === undefined && !loadingPromise) {
        loadingPromise = apiService<ChatRetention>(RETENTION_ENDPOINT)
            .then((retention) => { chatRetentionSignal.value = retention; })
            .catch((error) => console.error("Failed to load chat retention:", error))
            .finally(() => { loadingPromise = null; });
    }
    return chatRetentionSignal;
}

/** Shows the change at once, saves it, and puts the previous value back when the save fails. */
export async function updateChatRetention(patch: Partial<ChatRetention>): Promise<void> {
    const previous = chatRetentionSignal.value ?? { period: 'forever', autoDelete: false };
    const next = { ...previous, ...patch };
    chatRetentionSignal.value = next;
    try {
        await apiService.put<ChatRetention>(RETENTION_ENDPOINT, next);
    } catch (error) {
        if (chatRetentionSignal.value === next) {
            chatRetentionSignal.value = previous;
        }
        throw error;
    }
}
