import { signal, Signal, computed } from "@preact/signals-react";
import type { AssistantDto, AssistantFileDto, AssistantFileCategory, CreateAssistantDto, UpdateAssistantDto, AssistantListDto, AssistantSummaryDto } from "../types/assistantModels";
import apiService from "./apiService";

/**
 * Uploads a file to an assistant, which adds it to the assistant's files. Resolves once the
 * server has stored and converted it. The server refuses an always loaded file that does not
 * fit the model's limit.
 */
export function uploadAssistantFile(
    assistantId: string,
    file: File,
    category: AssistantFileCategory,
    description: string | undefined,
    onProgress: (fraction: number) => void
): Promise<AssistantFileDto> {
    return apiService.uploadFile<AssistantFileDto>(`/api/Assistants/${assistantId}/files`, file, onProgress, { category, description: description ?? '' });
}

const assistantListSignal = signal<AssistantListDto | undefined>(undefined);

let assistantListLoadingPromise: Promise<void> | null = null;

export function getAssistants(): Signal<AssistantListDto | undefined> {
    if (assistantListSignal.value === undefined && !assistantListLoadingPromise) {
        invalidateAssistants();
    }
    return assistantListSignal;
}

export async function invalidateAssistants(): Promise<void> {
    if (assistantListLoadingPromise) {
        return assistantListLoadingPromise;
    }

    assistantListLoadingPromise = (async () => {
        try {
            const response = await apiService<AssistantListDto>("/api/Assistants");
            assistantListSignal.value = response;
        } catch (error) {
            console.error("Failed to invalidate assistants:", error);
            assistantListSignal.value = { owned: [], system: [], shared: [], defaultAssistantId: null };
        } finally {
            assistantListLoadingPromise = null;
        }
    })();

    return assistantListLoadingPromise;
}

export function getAssistant(assistantId: string): Signal<AssistantDto | undefined> {
    return computed(() => {
        const list = assistantListSignal.value;

        if (list === undefined) {
            return undefined;
        }

        const foundAssistant =
            list.owned.find(a => a.id === assistantId) ||
            list.system.find(a => a.id === assistantId) ||
            list.shared.find(a => a.id === assistantId);

        if (foundAssistant) {
            const type: AssistantDto["type"] = list.system.some(a => a.id === assistantId)
                ? 'system'
                : (list.shared.some(a => a.id === assistantId) ? 'shared' : 'owned');
            return { ...foundAssistant, type };
        }
        return undefined;
    });
}

/** Creates the assistant without files and returns its id. */
export async function createAssistant(assistant: CreateAssistantDto): Promise<{ id: string }> {
    try {
        const response = await apiService<{ id: string }>("/api/Assistants", {
            method: 'POST',
            body: JSON.stringify(assistant),
        });
        return response;
    } catch (error) {
        console.error("Failed to create assistant:", error);
        throw error;
    }
}

export async function updateAssistant(assistant: UpdateAssistantDto): Promise<AssistantDto> {
    try {
        const response = await apiService<AssistantDto>("/api/Assistants", {
            method: 'PUT',
            body: JSON.stringify(assistant),
        });
        return response;
    } catch (error) {
        console.error("Failed to update assistant:", error);
        throw error;
    }
}

export async function deleteAssistant(id: string): Promise<void> {
    try {
        await apiService(`/api/Assistants/${id}`, {
            method: 'DELETE',
        });
    } catch (error) {
        console.error(`Failed to delete assistant with ID ${id}:`, error);
        throw error;
    }
}

export async function toggleVisibility(id: string): Promise<void> {
    try {
        await apiService(`/api/Assistants/${id}/visibility`, {
            method: 'POST',
        });
    } catch (error) {
        console.error(`Failed to toggle visibility for assistant with ID ${id}:`, error);
        throw error;
    }
}

// Pinning only ever flips one field, so both of these apply it locally first and put the old
// value back if the request fails. The server's AssistantsUpdated push reconciles the list
// afterwards, so the pin reacts without waiting for that round trip.
function applyDefaultAssistantLocally(id: string | null): string | null | undefined {
    const current = assistantListSignal.value;
    if (!current) return undefined;

    const previous = current.defaultAssistantId;
    assistantListSignal.value = { ...current, defaultAssistantId: id };
    return previous;
}

function revertDefaultAssistant(previous: string | null | undefined): void {
    if (previous === undefined) return;

    const current = assistantListSignal.value;
    if (current) {
        assistantListSignal.value = { ...current, defaultAssistantId: previous };
    }
}

export async function setDefaultAssistant(id: string): Promise<void> {
    const previous = applyDefaultAssistantLocally(id);

    try {
        await apiService(`/api/Assistants/${id}/default`, {
            method: 'POST',
        });
    } catch (error) {
        revertDefaultAssistant(previous);
        console.error(`Failed to set default assistant with ID ${id}:`, error);
        throw error;
    }
}

export async function clearDefaultAssistant(): Promise<void> {
    const previous = applyDefaultAssistantLocally(null);

    try {
        await apiService('/api/Assistants/default', {
            method: 'DELETE',
        });
    } catch (error) {
        revertDefaultAssistant(previous);
        console.error("Failed to clear default assistant:", error);
        throw error;
    }
}

/**
 * Flips isFavorite in the cached list first so the star reacts immediately, then
 * writes to the server. The server's AssistantsUpdated push refetches the list
 * and confirms it; a failure rolls the local flip back.
 */
export async function toggleFavorite(id: string): Promise<void> {
    const apply = (isFavorite: boolean) => {
        const list = assistantListSignal.value;
        if (!list) return;

        const set = <T extends { id: string; isFavorite: boolean }>(assistants: T[]): T[] =>
            assistants.map(a => (a.id === id ? { ...a, isFavorite } : a));

        assistantListSignal.value = {
            ...list,
            owned: set(list.owned),
            system: set(list.system),
            shared: set(list.shared),
        };
    };

    const list = assistantListSignal.value;
    const current = [...(list?.owned ?? []), ...(list?.system ?? []), ...(list?.shared ?? [])]
        .find(a => a.id === id)?.isFavorite ?? false;

    apply(!current);

    try {
        await apiService(`/api/Assistants/${id}/favorite`, {
            method: 'POST',
        });
    } catch (error) {
        apply(current);
        console.error(`Failed to toggle favorite for assistant with ID ${id}:`, error);
        throw error;
    }
}

/** Adds the assistant of the invite. With quiet, an error shows no toast. */
export async function addSharedAssistant(inviteId: string, quiet = false): Promise<void> {
    try {
        await apiService(`/api/Assistants/shared/${inviteId}`, {
            method: 'POST',
        }, quiet);
    } catch (error) {
        console.error(`Failed to add shared assistant with invite ${inviteId}:`, error);
        throw error;
    }
}

/** The assistant of the invite, when the user may add it. An error shows no toast. */
export async function getSharedAssistant(inviteId: string): Promise<AssistantSummaryDto> {
    return apiService<AssistantSummaryDto>(`/api/Assistants/shared/${inviteId}`, {}, true);
}

/** Creates a share link for the assistant and returns the invite id. */
export async function createShareLink(assistantId: string, singleUse: boolean, expiresOn: string | null): Promise<string> {
    return apiService.post<string>(`/api/Assistants/${assistantId}/share-link`, { singleUse, expiresOn });
}

export async function removeSharedAssistant(assistantId: string): Promise<void> {
    try {
        await apiService(`/api/Assistants/shared/${assistantId}`, {
            method: 'DELETE',
        });
    } catch (error) {
        console.error(`Failed to remove shared assistant with ID ${assistantId}:`, error);
        throw error;
    }
}
