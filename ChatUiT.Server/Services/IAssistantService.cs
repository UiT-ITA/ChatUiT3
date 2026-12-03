using ChatUiT.Server.Models;
using ChatUiT.Server.Services.AiProviders;

namespace ChatUiT.Server.Services;
public interface IAssistantService
{
    Task<UserAssistantsResult> GetUserAssistantsAsync(string userId, UserAccess access);
    /// <summary>With <paramref name="includeFileContent"/> every file has its content loaded.</summary>
    Task<Assistant?> GetAssistantByIdAsync(string assistantId, bool includeFileContent = false);
    /// <summary>
    /// Uploads a file to the assistant and adds it to the assistant's files. The caller has checked
    /// that the user may edit the assistant.
    /// </summary>
    /// <exception cref="Files.FileRequestException">The file is refused, cannot be converted, or does not fit the always-loaded limit.</exception>
    Task<AssistantFileDto> UploadFileAsync(string assistantId, string category, string? description, string fileName, string? contentType, Stream content, CancellationToken cancellationToken);
    /// <summary>Creates the assistant without files and returns its id. Files are uploaded to it and added with an update.</summary>
    Task<string> CreateAssistantAsync(CreateAssistantDto createDto, string userId);
    Task<bool> UpdateAssistantAsync(UpdateAssistantDto updateDto, string userId);
    Task<bool> DeleteAssistantAsync(string assistantId, string userId);
    /// <summary>Adds the assistant of the invite to the user's shared assistants, and marks a single-use invite as used.</summary>
    /// <exception cref="AssistantInviteException">The invite cannot be used, or the user owns or already has the assistant.</exception>
    /// <exception cref="SharedAssistantRefusedException">The assistant carries tools the user may not use.</exception>
    Task<bool> AddSharedAssistantAsync(string inviteId, string userId, UserAccess access);
    /// <summary>The assistant of the invite, when the user may add it with the invite.</summary>
    /// <exception cref="AssistantInviteException">The invite cannot be used, or the user owns or already has the assistant.</exception>
    /// <exception cref="SharedAssistantRefusedException">The assistant carries tools the user may not use.</exception>
    Task<AssistantSummaryDto> GetAssistantInviteSummaryAsync(string inviteId, UserIdentity identity, UserAccess access);
    /// <summary>Display names of the assistant's tools this user may not use.</summary>
    Task<IReadOnlyList<string>> DisallowedToolNamesAsync(Assistant assistant, UserAccess access);
    /// <summary>The lowest classification of the assistant's model and the tools of its selected toolboxes.</summary>
    DataClassification ClassificationOf(Assistant assistant);
    /// <summary>Whether the assistant is in the user's list: owned, a system assistant they may use, or shared with them.</summary>
    Task<bool> IsInUserListAsync(Assistant assistant, string userId, UserAccess access);
    Task<bool> RemoveSharedAssistantAsync(string assistantId, string userId);
    Task<bool> ToggleAssistantVisibilityAsync(string assistantId, string userId);
    Task<bool> SetDefaultAssistantAsync(string assistantId, string userId, List<UserRole> roles);
    Task<bool> ClearDefaultAssistantAsync(string userId);
    Task<bool> ToggleAssistantFavoriteAsync(string assistantId, string userId);
    /// <summary>Creates an invite for the assistant and returns its id.</summary>
    Task<string> GenerateShareLinkAsync(string assistantId, string userId, CreateAssistantInviteDto choices);
    Task<AssistantListDto> GetUserAssistantsDtoAsync(UserIdentity identity, UserAccess access);
    /// <summary>The user facts prompt snippets may read, from the stored profile with claims as fallback.</summary>
    Task<PromptUserContext> GetPromptUserContextAsync(UserIdentity identity);
    Task<List<FullAssistantDto>> GetSystemAssistantsForAdminAsync();
    Task<FullAssistantDto?> GetSystemAssistantForAdminAsync(string assistantId);
    Task<FullAssistantDto> CreateSystemAssistantAsync(CreateAssistantDto createDto);
    Task<FullAssistantDto?> UpdateSystemAssistantAsync(string assistantId, UpdateAssistantDto updateDto);
    Task<bool> DeleteSystemAssistantAsync(string assistantId);
}
