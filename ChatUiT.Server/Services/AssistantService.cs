using System.Collections.Concurrent;
using ChatUiT.Server.Models;
using ChatUiT.Server.Hubs;
using ChatUiT.Server.Services.AiProviders;
using ChatUiT.Server.Services.TokenCounting;
using ChatUiT.Server.Services.Tools;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

using ChatUiT.Server.Telemetry;
using ChatUiT.Server.Errors;
using ChatUiT.Server.Services.Files;

namespace ChatUiT.Server.Services
{
    public class AssistantService : IAssistantService
    {
        private readonly IDatabaseService _databaseService;
        private readonly IModelService _modelService;
        private readonly IHubContext<AppHub, IAppHubClient> _hubContext;
        private readonly IToolboxRegistry _toolboxes;
        private readonly IToolAccessService _toolAccess;
        private readonly ITokenCountingService _tokenCounting;
        private readonly ToolOptions _toolOptions;
        private readonly Telemetry.AppTelemetry _telemetry;
        private readonly FileService _fileService;

        // Keyed by assistant id. Invalidated by the assistant's UpdatedAt and by the set of
        // active schemes, so both an edit and a newly registered model recount.
        private readonly ConcurrentDictionary<string, PromptTokenCacheEntry> _promptTokenCache = new();

        private sealed record PromptTokenCacheEntry(DateTime UpdatedAt, string SchemeKey, string UserKey, PromptTokenCounts Counts);

        // Keyed by assistant id, invalidated like the prompt cache. Per file id, per scheme:
        // what each file costs as the message that carries it. Zero for a file with no content.
        private readonly ConcurrentDictionary<string, FileTokenCacheEntry> _fileTokenCache = new();

        private sealed record FileTokenCacheEntry(DateTime UpdatedAt, string SchemeKey, Dictionary<string, Dictionary<string, int>> Counts);

        // Per scheme: the whole fixed cost, and the part of it the knowledge-files section adds.
        // Files holds the file counts from the file cache.
        private sealed record PromptTokenCounts(
            Dictionary<string, int> Prompt,
            Dictionary<string, int> Knowledge,
            Dictionary<string, Dictionary<string, int>> Files);

        public AssistantService(
            IDatabaseService databaseService,
            IModelService modelService,
            IHubContext<AppHub, IAppHubClient> hubContext,
            IToolboxRegistry toolboxes,
            IToolAccessService toolAccess,
            ITokenCountingService tokenCounting,
            IOptions<ToolOptions> toolOptions,
            Telemetry.AppTelemetry telemetry,
            FileService fileService)
        {
            _fileService = fileService;
            _databaseService = databaseService;
            _modelService = modelService;
            _hubContext = hubContext;
            _toolboxes = toolboxes;
            _toolAccess = toolAccess;
            _tokenCounting = tokenCounting;
            _toolOptions = toolOptions.Value;
            _telemetry = telemetry;
        }

        // The fixed cost of every request through this assistant, per scheme. Counted from the
        // same assembled prompt the provider receives. `user` is null on the admin paths, which
        // have no requesting user to render user snippets for.
        private async Task<PromptTokenCounts> GetPromptTokenCountsAsync(Assistant assistant, PromptUserContext? user)
        {
            var schemes = await _tokenCounting.GetActiveSchemeIdsAsync();
            var schemeKey = string.Join(",", schemes);
            var snippets = assistant.ChatSettings.PromptSnippets;
            var userKey = UserCacheKey(snippets, user);

            if (_promptTokenCache.TryGetValue(assistant.Id, out var cached) &&
                cached.UpdatedAt == assistant.UpdatedAt &&
                cached.SchemeKey == schemeKey &&
                cached.UserKey == userKey)
            {
                return cached.Counts;
            }

            var files = assistant.Files;
            var fileCounts = await GetFileTokenCountsAsync(assistant, schemes, schemeKey);

            // Pinned files are per chat and are counted by the client from the chat itself, so
            // the assistant's fixed cost is built with nothing pinned. The always-loaded files
            // are counted as the messages that carry them.
            var noLoadedFiles = new HashSet<string>();
            var canLoadOnDemand = assistant.ChatSettings.Model.Capabilities.SupportsFunctionCalling;
            var prompt = SystemPromptAssembler.Build(assistant.ChatSettings.SystemPrompt, snippets, user, files, noLoadedFiles, canLoadOnDemand);
            // Resolved against the model row rather than the stored tool ids, so a model that
            // lost function calling after the assistant was saved counts no tools.
            var parameters = ChatParameterResolver.Resolve(assistant.ChatSettings.Model.Capabilities, assistant.ChatSettings);
            // A chat starts with the toolbox loader.
            var toolboxes = _toolboxes.Resolve(parameters.ToolIds);
            var tools = new List<ITool>();
            if (toolboxes.Count > 0)
            {
                tools.Add(new LoadToolsTool(toolboxes, [], access: null));
            }

            var onDemandFiles = KnowledgeFileMessages.Loadable(files, noLoadedFiles);
            if (canLoadOnDemand && onDemandFiles.Count > 0)
            {
                tools.Add(new LoadKnowledgeFileTool(assistant.Id, onDemandFiles, _fileService.GetAssistantFileAsync, _databaseService, _tokenCounting, _toolOptions, _telemetry));
            }

            if (canLoadOnDemand)
            {
                tools.Add(new AskUserTool());
            }

            var alwaysLoaded = files
                .Where(f => f.Category == AssistantFileCategories.AlwaysLoaded && fileCounts.ContainsKey(f.Id))
                .ToList();

            var promptCounts = new Dictionary<string, int>();
            var knowledgeCounts = new Dictionary<string, int>();
            foreach (var scheme in schemes)
            {
                var knowledge = alwaysLoaded.Sum(f => fileCounts[f.Id][scheme]);
                promptCounts[scheme] = _tokenCounting.CountSystemPrompt(prompt, tools, scheme) + knowledge;
                knowledgeCounts[scheme] = knowledge;
            }

            var counts = new PromptTokenCounts(promptCounts, knowledgeCounts, fileCounts);
            _promptTokenCache[assistant.Id] = new PromptTokenCacheEntry(assistant.UpdatedAt, schemeKey, userKey, counts);
            return counts;
        }

        // Per file id, per scheme. A file is priced from the counts stored on it. File content is
        // read only on a cache miss, and then only when a file has no stored count for a scheme.
        private async Task<Dictionary<string, Dictionary<string, int>>> GetFileTokenCountsAsync(
            Assistant assistant,
            IReadOnlyList<string> schemes,
            string schemeKey)
        {
            if (_fileTokenCache.TryGetValue(assistant.Id, out var cached) &&
                cached.UpdatedAt == assistant.UpdatedAt &&
                cached.SchemeKey == schemeKey)
            {
                return cached.Counts;
            }

            var files = assistant.Files;
            await _fileService.LoadAssistantFileContentAsync(assistant.Id, files.Where(f => schemes.Any(scheme => !f.TokenCounts.ContainsKey(scheme))));

            var counts = files.ToDictionary(
                f => f.Id,
                f => KnowledgeFileMessages.HasContent(f)
                    ? _tokenCounting.CountMessage(KnowledgeFileMessages.For(f), schemes).Total
                    : schemes.ToDictionary(scheme => scheme, _ => 0));

            _fileTokenCache[assistant.Id] = new FileTokenCacheEntry(assistant.UpdatedAt, schemeKey, counts);
            return counts;
        }

        private async Task<Dictionary<string, Dictionary<string, int>>> GetFileTokenCountsAsync(Assistant assistant)
        {
            var schemes = await _tokenCounting.GetActiveSchemeIdsAsync();
            return await GetFileTokenCountsAsync(assistant, schemes, string.Join(",", schemes));
        }

        // Only the user fields the enabled snippets actually render take part, so assistants
        // without user snippets keep one cache entry for everyone.
        private static string UserCacheKey(IReadOnlyList<string> snippets, PromptUserContext? user)
        {
            if (user == null)
            {
                return string.Empty;
            }

            var parts = new List<string>();
            if (snippets.Contains(PromptSnippets.BasicUserInfo))
            {
                parts.Add($"{user.Name}|{user.JobRole}|{user.Email}");
            }
            if (snippets.Contains(PromptSnippets.AnswerPreferences))
            {
                parts.Add(user.AnswerPreferences);
            }
            return string.Join("\n", parts);
        }

        private async Task<Dictionary<string, PromptTokenCounts>> GetPromptTokenCountsAsync(IEnumerable<Assistant> assistants, PromptUserContext? user)
        {
            var result = new Dictionary<string, PromptTokenCounts>();
            foreach (var assistant in assistants)
            {
                result[assistant.Id] = await GetPromptTokenCountsAsync(assistant, user);
            }
            return result;
        }

        public async Task<PromptUserContext> GetPromptUserContextAsync(UserIdentity identity)
        {
            return BuildPromptUserContext(await _databaseService.GetUserAsync(identity.UserId), identity);
        }

        private static PromptUserContext BuildPromptUserContext(UserInfo? user, UserIdentity identity)
        {
            var profile = user?.Preferences.Profile ?? new UserProfile();
            var name = string.IsNullOrWhiteSpace(profile.DisplayName) ? identity.DisplayName : profile.DisplayName;
            return new PromptUserContext(name, profile.JobRole, identity.Email, profile.AnswerPreferences);
        }

        public async Task<UserAssistantsResult> GetUserAssistantsAsync(string userId, UserAccess access)
        {
            var user = await _databaseService.GetUserAsync(userId);
            return user == null ? new UserAssistantsResult() : await GetUserAssistantsAsync(userId, user, access);
        }

        private async Task<UserAssistantsResult> GetUserAssistantsAsync(string userId, UserInfo user, UserAccess access)
        {
            var ownedAssistants = await _databaseService.GetAssistantsByOwnerAsync(userId);
            var systemAssistants = (await _databaseService.GetSystemAssistantsAsync())
                .Where(a => a.Access == null || a.Access.Allows(access))
                .ToList();
            var sharedAssistants = await _databaseService.GetAssistantsByIdsAsync(user.Preferences.SharedAssistantIds);

            // A shared assistant is only usable while the user may use every tool on it. Policies
            // and the owner's tool list change over time, so the check is repeated on every load.
            var kept = new List<Assistant>();
            foreach (var shared in sharedAssistants)
            {
                var disallowed = await DisallowedToolNamesAsync(shared, access);
                if (disallowed.Count == 0)
                {
                    kept.Add(shared);
                    continue;
                }

                await RemoveSharedAssistantAsync(shared.Id, userId);
                await _hubContext.Clients.Group(userId).Notify(NotifyLevel.Warning, SharedAssistantRemovedMessage(shared, disallowed).Format());
            }

            foreach (var assistant in ownedAssistants.Concat(systemAssistants).Concat(kept))
            {
                await WithModelAsync(assistant);
            }

            return new UserAssistantsResult
            {
                Owned = ownedAssistants,
                System = systemAssistants,
                Shared = kept
            };
        }

        /// <summary>Display names of the tools on the assistant that this user may not use.</summary>
        public async Task<IReadOnlyList<string>> DisallowedToolNamesAsync(Assistant assistant, UserAccess access)
        {
            var check = await _toolAccess.CheckToolIdsAsync(assistant.ChatSettings.AvailableToolIds, access);
            return check.Disallowed.Select(id => _toolboxes.Find(id) is { } toolbox ? Label(toolbox) : id).ToList();

            string Label(IToolbox toolbox)
                => _toolboxes.ParentOf(toolbox.Id) is { } parent ? $"{Label(parent)} › {toolbox.DisplayName}" : toolbox.DisplayName;
        }

        public static ErrorCode SharedAssistantRemovedMessage(Assistant assistant, IReadOnlyList<string> disallowedToolNames)
            => ErrorCodes.SharedAssistantRemoved with { Message = $"The shared assistant \"{assistant.Name}\" was removed from your list: it uses tools you are not allowed to use ({string.Join(", ", disallowedToolNames)})." };

        public async Task<Assistant?> GetAssistantByIdAsync(string assistantId, bool includeFileContent = false)
        {
            var assistant = await _databaseService.GetAssistantByIdAsync(assistantId);
            if (assistant != null && includeFileContent)
            {
                await _fileService.LoadAssistantFileContentAsync(assistantId, assistant.Files);
            }

            return assistant == null ? null : await WithModelAsync(assistant);
        }

        // Assistants come from the database with only the model id; the model itself is read
        // from ModelService, which keeps every model in memory.
        private async Task<Assistant> WithModelAsync(Assistant assistant)
        {
            var model = await _modelService.GetModelAsync<LanguageModel>(assistant.ChatSettings.Model.Id);
            if (model != null)
            {
                assistant.ChatSettings.Model = model;
            }
            return assistant;
        }

        public DataClassification ClassificationOf(Assistant assistant)
        {
            var selected = assistant.ChatSettings.AvailableToolIds.ToHashSet(StringComparer.Ordinal);
            return _toolboxes.Resolve(selected)
                .SelectMany(resolved => WithSelectedChildren(resolved.Toolbox, selected))
                .Select(toolbox => toolbox.Classification)
                .Append(assistant.ChatSettings.Model.Classification)
                .Min();
        }

        private static IEnumerable<IToolbox> WithSelectedChildren(IToolbox toolbox, HashSet<string> selected)
            => toolbox.Children
                .Where(child => selected.Contains(child.Id))
                .SelectMany(child => WithSelectedChildren(child, selected))
                .Prepend(toolbox);

        public async Task<bool> IsInUserListAsync(Assistant assistant, string userId, UserAccess access)
        {
            if (assistant.OwnerId == userId)
            {
                return true;
            }

            if (assistant.IsSystem)
            {
                return assistant.Access == null || assistant.Access.Allows(access);
            }

            var user = await _databaseService.GetUserAsync(userId);
            return user != null && user.Preferences.SharedAssistantIds.Contains(assistant.Id);
        }

        public async Task<AssistantFileDto> UploadFileAsync(string assistantId, string category, string? description, string fileName, string? contentType, Stream content, CancellationToken cancellationToken)
        {
            if (category != AssistantFileCategories.AlwaysLoaded && category != AssistantFileCategories.SelectiveLoaded)
            {
                throw new FileRequestException(ErrorCodes.AssistantFileCategoryInvalid);
            }

            if (category == AssistantFileCategories.SelectiveLoaded && string.IsNullOrWhiteSpace(description))
            {
                throw new FileRequestException(ErrorCodes.OnDemandFileNeedsDescription);
            }

            var file = await _fileService.StoreAssistantFileAsync(assistantId, fileName, contentType, content, cancellationToken);
            file.Category = category;
            file.Description = description?.Trim();

            Assistant assistant;
            Dictionary<string, int> tokenCounts;
            object before;
            try
            {
                var schemes = await _tokenCounting.GetActiveSchemeIdsAsync();
                tokenCounts = KnowledgeFileMessages.HasContent(file)
                    ? _tokenCounting.CountMessage(KnowledgeFileMessages.For(file), schemes).Total
                    : schemes.ToDictionary(scheme => scheme, _ => 0);

                assistant = await _databaseService.GetAssistantByIdAsync(assistantId)
                    ?? throw new FileRequestException(ErrorCodes.AssistantNotFound, StatusCodes.Status404NotFound);
                before = TelemetryView(assistant);
                if (!await AlwaysLoadedFitsWithAsync(assistant, file, tokenCounts))
                {
                    throw new FileRequestException(ErrorCodes.AlwaysLoadedFilesTooLarge);
                }

                if (!await _databaseService.AddAssistantFileAsync(assistantId, file))
                {
                    throw new FileRequestException(ErrorCodes.AssistantNotFound, StatusCodes.Status404NotFound);
                }
            }
            catch
            {
                // A file that is not added to the assistant leaves no blobs behind.
                await _fileService.DeleteFilesAsync(assistantId, [file]);
                throw;
            }

            assistant.Files.Add(file);
            if (assistant.IsSystem)
            {
                var diff = TelemetryDiff.Compute(before, TelemetryView(assistant), ValuelessPaths);
                _telemetry.AdminChanged("system_assistant", assistantId, "updated", diff.Changed, diff.Changes);
            }
            else
            {
                var diff = TelemetryDiff.Compute(before, TelemetryView(assistant), ValuelessPaths, includeOld: false);
                _telemetry.AssistantChanged("updated", await TelemetrySummaryAsync(assistant), diff.Changed, diff.Changes);
            }

            _promptTokenCache.TryRemove(assistantId, out _);
            _fileTokenCache.TryRemove(assistantId, out _);
            if (assistant.IsSystem)
            {
                await NotifyAllUsersAssistantsUpdated();
            }
            else
            {
                await NotifyAssistantsUpdated(assistant.OwnerId);
            }

            return MapAssistantFileDto(file, tokenCounts);
        }

        /// <summary>Whether the assistant's always-loaded files stay within its model's limit with <paramref name="file"/> added.</summary>
        private async Task<bool> AlwaysLoadedFitsWithAsync(Assistant assistant, AssistantFile file, Dictionary<string, int> fileTokenCounts)
        {
            await WithModelAsync(assistant);
            var capabilities = assistant.ChatSettings.Model.Capabilities;
            var schemeId = TokenCountingSchemes.IdFor(capabilities);
            if (file.Category != AssistantFileCategories.AlwaysLoaded || schemeId == null)
            {
                return true;
            }

            var storedCounts = await GetFileTokenCountsAsync(assistant);
            var total = fileTokenCounts.GetValueOrDefault(schemeId) + assistant.Files
                .Where(f => f.Category == AssistantFileCategories.AlwaysLoaded)
                .Sum(f => storedCounts.GetValueOrDefault(f.Id)?.GetValueOrDefault(schemeId) ?? 0);
            return total <= AlwaysLoadedFileLimit.For(capabilities);
        }

        public async Task<string> CreateAssistantAsync(CreateAssistantDto createDto, string userId)
        {
            var assistant = await BuildAssistantAsync(createDto, userId);
            await _databaseService.CreateAssistantAsync(assistant);
            _telemetry.AssistantChanged("created", await TelemetrySummaryAsync(assistant));

            await NotifyAssistantsUpdated(userId);

            return assistant.Id;
        }

        public async Task<bool> UpdateAssistantAsync(UpdateAssistantDto updateDto, string userId)
        {
            var assistant = await _databaseService.GetAssistantByIdAsync(updateDto.Id);
            if (assistant == null || assistant.OwnerId != userId) return false;

            var previousModelId = assistant.ChatSettings.Model.Id;
            var previousFiles = SnapshotFiles(assistant.Files);
            var storedCounts = await GetFileTokenCountsAsync(assistant);
            var before = TelemetryView(assistant);

            var updated = await ApplyAssistantUpdateAsync(assistant, updateDto);
            if (!updated) return false;
            EnsureAlwaysLoadedFits(assistant, previousFiles, storedCounts, assistant.ChatSettings.Model.Id != previousModelId);

            var update = await _databaseService.UpdateAssistantAsync(assistant);
            if (update == null) return false;
            await _fileService.DeleteFilesAsync(assistant.Id, update.RemovedFiles);
            var diff = TelemetryDiff.Compute(before, TelemetryView(assistant), ValuelessPaths, includeOld: false);
            _telemetry.AssistantChanged("updated", await TelemetrySummaryAsync(assistant), diff.Changed, diff.Changes);
            _promptTokenCache.TryRemove(assistant.Id, out _);
            _fileTokenCache.TryRemove(assistant.Id, out _);

            // A model change can invalidate a pin held by someone this assistant was shared
            // with, so notify everyone rather than just the owner's group. Otherwise their open
            // tab keeps its cached list and keeps starting new chats on the old model.
            if (assistant.ChatSettings.Model.Id != previousModelId)
            {
                await NotifyAllUsersAssistantsUpdated();
            }
            else
            {
                await NotifyAssistantsUpdated(userId);
            }

            return true;
        }

        public async Task<bool> DeleteAssistantAsync(string assistantId, string userId)
        {
            var assistant = await _databaseService.GetAssistantByIdAsync(assistantId);
            if (assistant == null || assistant.OwnerId != userId) return false;

            var user = await _databaseService.GetUserAsync(userId);
            if (user != null && ForgetAssistantInPreferences(user, assistantId))
            {
                await _databaseService.UpdateUserAsync(user);
            }

            var success = await _databaseService.DeleteAssistantAsync(assistantId);
            
            if (success)
            {
                await _fileService.DeleteAllAsync(assistantId);
                _telemetry.AssistantChanged("deleted", await TelemetrySummaryAsync(assistant));
                _promptTokenCache.TryRemove(assistantId, out _);
                _fileTokenCache.TryRemove(assistantId, out _);
                await NotifyAssistantsUpdated(userId);
            }

            return success;
        }

        public async Task<bool> AddSharedAssistantAsync(string inviteId, string userId, UserAccess access)
        {
            var (invite, assistant, user) = await UsableInviteAsync(inviteId, userId, access);
            if (user == null) return false;

            if (invite.SingleUse && !await _databaseService.MarkAssistantInviteUsedAsync(invite.Id))
            {
                throw new AssistantInviteException(ErrorCodes.AssistantInviteUsed);
            }

            var saved = false;
            try
            {
                user.Preferences.SharedAssistantIds.Add(assistant.Id);
                saved = await _databaseService.UpdateUserAsync(user);
            }
            finally
            {
                if (!saved && invite.SingleUse)
                {
                    await _databaseService.ReleaseAssistantInviteAsync(invite.Id);
                }
            }

            if (!saved) return false;

            _telemetry.AssistantShared("shared_added", assistant.Id, assistant.Name);

            await NotifyAssistantsUpdated(userId);

            return true;
        }

        public async Task<AssistantSummaryDto> GetAssistantInviteSummaryAsync(string inviteId, UserIdentity identity, UserAccess access)
        {
            var (_, assistant, user) = await UsableInviteAsync(inviteId, identity.UserId, access);

            var eligibleModelIds = await GetDefaultEligibleModelIdsAsync([assistant], access.Roles.ToList());
            var promptTokens = await GetPromptTokenCountsAsync(assistant, BuildPromptUserContext(user, identity));

            return MapToAssistantSummaryDto(assistant, promptTokens, user, eligibleModelIds, includePromptAndFiles: true);
        }

        /// <summary>The invite, its assistant and the user, when the user may add the assistant with the invite.</summary>
        /// <exception cref="AssistantInviteException">The invite cannot be used, or the user owns or already has the assistant.</exception>
        /// <exception cref="SharedAssistantRefusedException">The assistant carries tools the user may not use.</exception>
        private async Task<(AssistantInvite Invite, Assistant Assistant, UserInfo? User)> UsableInviteAsync(string inviteId, string userId, UserAccess access)
        {
            var invite = await _databaseService.GetAssistantInviteAsync(inviteId);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "Europe/Oslo"));
            if (AssistantInvite.Check(invite, today) is { } error)
            {
                throw new AssistantInviteException(error);
            }

            var assistant = await _databaseService.GetAssistantByIdAsync(invite!.AssistantId)
                ?? throw new AssistantInviteException(ErrorCodes.AssistantInviteInvalid);

            if (assistant.OwnerId == userId)
            {
                throw new AssistantInviteException(ErrorCodes.AssistantInviteOwnAssistant);
            }

            var user = await _databaseService.GetUserAsync(userId);
            if (user?.Preferences.SharedAssistantIds.Contains(assistant.Id) == true)
            {
                throw new AssistantInviteException(ErrorCodes.AssistantInviteAlreadyAdded);
            }

            var disallowed = await DisallowedToolNamesAsync(assistant, access);
            if (disallowed.Count > 0)
            {
                throw new SharedAssistantRefusedException(assistant, disallowed);
            }

            return (invite, assistant, user);
        }

        public async Task<bool> RemoveSharedAssistantAsync(string assistantId, string userId)
        {
            var user = await _databaseService.GetUserAsync(userId);
            if (user == null) return false;

            if (user.Preferences.SharedAssistantIds.Contains(assistantId))
            {
                user.Preferences.SharedAssistantIds.RemoveAll(id => id == assistantId);
                ForgetAssistantInPreferences(user, assistantId);
                await _databaseService.UpdateUserAsync(user);
                _telemetry.AssistantShared("shared_removed", assistantId, (await _databaseService.GetAssistantByIdAsync(assistantId))?.Name);
                await NotifyAssistantsUpdated(userId);
            }

            return true;
        }

        public async Task<bool> SetDefaultAssistantAsync(string assistantId, string userId, List<UserRole> roles)
        {
            var user = await _databaseService.GetUserAsync(userId);
            if (user == null) return false;

            // Membership, not existence: GetAssistantByIdAsync has no access check, so any
            // assistant GUID would otherwise be pinnable.
            var assistants = await GetUserAssistantsAsync(userId, new UserAccess(roles, []));
            var assistant = assistants.Owned
                .Concat(assistants.System)
                .Concat(assistants.Shared)
                .FirstOrDefault(a => a.Id == assistantId);

            if (assistant == null) return false;
            if (!await IsModelDefaultEligibleAsync(assistant.ChatSettings.Model.Id, roles)) return false;

            user.Preferences.DefaultAssistantId = assistantId;
            await _databaseService.UpdateUserAsync(user);
            _telemetry.AssistantPreferenceChanged(assistantId, "default", true);
            await NotifyAssistantsUpdated(userId);

            return true;
        }

        public async Task<bool> ClearDefaultAssistantAsync(string userId)
        {
            var user = await _databaseService.GetUserAsync(userId);
            if (user == null) return false;

            if (user.Preferences.DefaultAssistantId != null)
            {
                var previousDefault = user.Preferences.DefaultAssistantId;
                user.Preferences.DefaultAssistantId = null;
                await _databaseService.UpdateUserAsync(user);
                _telemetry.AssistantPreferenceChanged(previousDefault, "default", false);
                await NotifyAssistantsUpdated(userId);
            }

            return true;
        }

        // Drops every reference to an assistant from a user's own preferences. Returns whether
        // anything changed, so the caller writes the user document at most once.
        private static bool ForgetAssistantInPreferences(UserInfo user, string assistantId)
        {
            var changed = user.Preferences.HiddenAssistantIds.Remove(assistantId);

            if (user.Preferences.DefaultAssistantId == assistantId)
            {
                user.Preferences.DefaultAssistantId = null;
                changed = true;
            }

            return changed;
        }

        // Resolved through ModelService rather than off the assistant's embedded Model: only the
        // model id is persisted on an assistant, so a null result covers a deleted model, a model
        // this user's roles cannot reach, and a stale snapshot all at once.
        private async Task<bool> IsModelDefaultEligibleAsync(string? modelId, List<UserRole> roles)
        {
            if (string.IsNullOrWhiteSpace(modelId)) return false;

            var model = await _modelService.GetModelForUserAsync<LanguageModel>(modelId, roles);
            return model?.AllowedAsDefault == true;
        }

        public async Task<bool> ToggleAssistantVisibilityAsync(string assistantId, string userId)
        {
            var user = await _databaseService.GetUserAsync(userId);
            if (user == null) return false;

            if (user.Preferences.HiddenAssistantIds.Contains(assistantId))
            {
                user.Preferences.HiddenAssistantIds.Remove(assistantId);
            }
            else
            {
                user.Preferences.HiddenAssistantIds.Add(assistantId);
            }

            await _databaseService.UpdateUserAsync(user);
            _telemetry.AssistantPreferenceChanged(assistantId, "visibility", user.Preferences.HiddenAssistantIds.Contains(assistantId) ? "hidden" : "visible");

            await NotifyAssistantsUpdated(userId);

            return true;
        }

        public async Task<bool> ToggleAssistantFavoriteAsync(string assistantId, string userId)
        {
            var user = await _databaseService.GetUserAsync(userId);
            if (user == null) return false;

            if (user.Preferences.FavoritedAssistantIds.Contains(assistantId))
            {
                user.Preferences.FavoritedAssistantIds.Remove(assistantId);
            }
            else
            {
                user.Preferences.FavoritedAssistantIds.Add(assistantId);
            }

            await _databaseService.UpdateUserAsync(user);
            _telemetry.AssistantPreferenceChanged(assistantId, "favorite", user.Preferences.FavoritedAssistantIds.Contains(assistantId));

            await NotifyAssistantsUpdated(userId);

            return true;
        }

        public async Task<string> GenerateShareLinkAsync(string assistantId, string userId, CreateAssistantInviteDto choices)
        {
            var assistant = await _databaseService.GetAssistantByIdAsync(assistantId);
            if (assistant == null || assistant.OwnerId != userId) 
            {
                throw new UnauthorizedAccessException("Cannot share assistant that is not owned by user");
            }

            var invite = new AssistantInvite
            {
                Id = Guid.NewGuid().ToString(),
                AssistantId = assistantId,
                SingleUse = choices.SingleUse,
                ExpiresOn = choices.ExpiresOn
            };
            await _databaseService.CreateAssistantInviteAsync(invite);

            _telemetry.AssistantShared("share_link_created", assistantId, assistant.Name);
            return invite.Id;
        }

        // Roles come from the caller's claims, not from the stored user document: nothing ever
        // writes claim roles into a user document, so UserInfo.Roles is empty in production.
        public async Task<AssistantListDto> GetUserAssistantsDtoAsync(UserIdentity identity, UserAccess access)
        {
            var roles = access.Roles.ToList();
            var user = await _databaseService.GetUserAsync(identity.UserId);
            if (user == null) return new AssistantListDto();

            var promptUser = BuildPromptUserContext(user, identity);
            var result = await GetUserAssistantsAsync(identity.UserId, user, access);

            var allAssistants = result.Owned.Concat(result.System).Concat(result.Shared).ToList();
            var eligibleModelIds = await GetDefaultEligibleModelIdsAsync(allAssistants, roles);
            var promptTokens = await GetPromptTokenCountsAsync(allAssistants, promptUser);

            return new AssistantListDto
            {
                Owned = result.Owned.Select(assistant => MapToFullAssistantDto(assistant, promptTokens[assistant.Id], user, eligibleModelIds)).ToList(),
                System = result.System.Select(assistant => MapToAssistantSummaryDto(assistant, promptTokens[assistant.Id], user, eligibleModelIds)).ToList(),
                Shared = result.Shared.Select(assistant => MapToAssistantSummaryDto(assistant, promptTokens[assistant.Id], user, eligibleModelIds, includePromptAndFiles: true)).ToList(),
                DefaultAssistantId = user?.Preferences.DefaultAssistantId
            };
        }

        // Resolved once per distinct model id so the mappers stay synchronous.
        private async Task<HashSet<string>> GetDefaultEligibleModelIdsAsync(
            IEnumerable<Assistant> assistants,
            List<UserRole> roles)
        {
            var modelIds = assistants
                .Select(a => a.ChatSettings.Model.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();

            var eligible = new HashSet<string>();

            foreach (var modelId in modelIds)
            {
                if (await IsModelDefaultEligibleAsync(modelId, roles))
                {
                    eligible.Add(modelId);
                }
            }

            return eligible;
        }

        public async Task<List<FullAssistantDto>> GetSystemAssistantsForAdminAsync()
        {
            var assistants = await _databaseService.GetSystemAssistantsAsync();
            foreach (var assistant in assistants)
            {
                await WithModelAsync(assistant);
            }
            var promptTokens = await GetPromptTokenCountsAsync(assistants, null);
            return assistants.Select(assistant => MapToFullAssistantDto(assistant, promptTokens[assistant.Id])).ToList();
        }

        public async Task<FullAssistantDto?> GetSystemAssistantForAdminAsync(string assistantId)
        {
            var assistant = await _databaseService.GetAssistantByIdAsync(assistantId);
            if (assistant == null || assistant.OwnerId != "System")
            {
                return null;
            }

            await WithModelAsync(assistant);
            return MapToFullAssistantDto(assistant, await GetPromptTokenCountsAsync(assistant, null));
        }

        public async Task<FullAssistantDto> CreateSystemAssistantAsync(CreateAssistantDto createDto)
        {
            var assistant = await BuildAssistantAsync(createDto, "System");
            var createdAssistant = await WithModelAsync(await _databaseService.CreateAssistantAsync(assistant));
            var created = TelemetryDiff.Compute(null, TelemetryView(createdAssistant), ValuelessPaths);
            _telemetry.AdminChanged("system_assistant", createdAssistant.Id, "created", created.Changed, created.Changes);

            await NotifyAllUsersAssistantsUpdated();

            return MapToFullAssistantDto(createdAssistant, await GetPromptTokenCountsAsync(createdAssistant, null));
        }

        public async Task<FullAssistantDto?> UpdateSystemAssistantAsync(string assistantId, UpdateAssistantDto updateDto)
        {
            var assistant = await _databaseService.GetAssistantByIdAsync(assistantId);
            if (assistant == null || assistant.OwnerId != "System")
            {
                return null;
            }

            var previousModelId = assistant.ChatSettings.Model.Id;
            var previousFiles = SnapshotFiles(assistant.Files);
            var storedCounts = await GetFileTokenCountsAsync(assistant);
            var before = TelemetryView(assistant);

            var updated = await ApplyAssistantUpdateAsync(assistant, updateDto);
            if (!updated)
            {
                return null;
            }
            EnsureAlwaysLoadedFits(assistant, previousFiles, storedCounts, assistant.ChatSettings.Model.Id != previousModelId);

            var update = await _databaseService.UpdateAssistantAsync(assistant);
            if (update == null)
            {
                return null;
            }
            var savedAssistant = update.Assistant;
            await _fileService.DeleteFilesAsync(assistant.Id, update.RemovedFiles);

            var diff = TelemetryDiff.Compute(before, TelemetryView(assistant), ValuelessPaths);
            _telemetry.AdminChanged("system_assistant", assistantId, "updated", diff.Changed, diff.Changes);
            _promptTokenCache.TryRemove(assistantId, out _);
            _fileTokenCache.TryRemove(assistantId, out _);
            await NotifyAllUsersAssistantsUpdated();

            await WithModelAsync(savedAssistant);
            return MapToFullAssistantDto(savedAssistant, await GetPromptTokenCountsAsync(savedAssistant, null));
        }

        public async Task<bool> DeleteSystemAssistantAsync(string assistantId)
        {
            var assistant = await _databaseService.GetAssistantByIdAsync(assistantId);
            if (assistant == null || assistant.OwnerId != "System")
            {
                return false;
            }

            var deleted = await _databaseService.DeleteAssistantAsync(assistantId);
            if (deleted)
            {
                await _fileService.DeleteAllAsync(assistantId);
                var removed = TelemetryDiff.Compute(TelemetryView(assistant), null, ValuelessPaths);
                _telemetry.AdminChanged("system_assistant", assistantId, "deleted", removed.Changed, removed.Changes);
                _promptTokenCache.TryRemove(assistantId, out _);
                _fileTokenCache.TryRemove(assistantId, out _);
                await NotifyAllUsersAssistantsUpdated();
            }

            return deleted;
        }

        /// <summary>The paths of <see cref="TelemetryView"/> whose values are never logged.</summary>
        private static readonly IReadOnlySet<string> ValuelessPaths = new HashSet<string> { "instructions" };

        /// <summary>The assistant's metadata as it is compared in telemetry. Instructions appear only as a fingerprint.</summary>
        private static object TelemetryView(Assistant assistant) => new
        {
            name = assistant.Name,
            description = assistant.Description,
            tags = assistant.Tags,
            model = assistant.ChatSettings.Model?.Id,
            reasoningEffort = assistant.ChatSettings.ReasoningEffort.ToString(),
            tools = assistant.ChatSettings.AvailableToolIds,
            promptSnippets = assistant.ChatSettings.PromptSnippets,
            instructions = TelemetryDiff.Fingerprint(assistant.ChatSettings.SystemPrompt),
            files = assistant.Files.Select(f => new { name = f.SourceFilename, category = f.Category, description = f.Description }).ToList(),
            knowledgeSources = assistant.KnowledgeSourceIds,
            access = assistant.Access == null ? null : new
            {
                roles = assistant.Access.AllowedRoles.Select(r => r.ToString()).ToList(),
                groups = assistant.Access.AllowedGroupIds
            }
        };

        private async Task<AssistantSummary> TelemetrySummaryAsync(Assistant assistant)
        {
            var model = string.IsNullOrWhiteSpace(assistant.ChatSettings.Model?.Id)
                ? null
                : await _modelService.GetModelAsync<LanguageModel>(assistant.ChatSettings.Model.Id);
            return new AssistantSummary(
                assistant.Id,
                assistant.Name,
                model?.ModelId,
                assistant.ChatSettings.AvailableToolIds.Count,
                assistant.Files.Count,
                assistant.KnowledgeSourceIds.Count,
                ClassificationOf(assistant).ToString());
        }

        private async Task NotifyAssistantsUpdated(string userId)
        {
            await _hubContext.Clients.Group(userId).AssistantsUpdated();
        }

        // Used when a change can affect users beyond the one who made it: a system assistant,
        // or a model change on an assistant that others have shared or pinned.
        private async Task NotifyAllUsersAssistantsUpdated()
        {
            await _hubContext.Clients.All.AssistantsUpdated();
        }

        private async Task<Assistant> BuildAssistantAsync(CreateAssistantDto createDto, string ownerId)
        {
            var model = await _modelService.GetModelAsync<LanguageModel>(createDto.ModelId);
            if (model == null)
            {
                throw new ArgumentException("Invalid model ID", nameof(createDto.ModelId));
            }

            return new Assistant
            {
                Name = createDto.Name,
                Description = createDto.Description,
                Tags = createDto.Tags,
                Icon = AssistantAppearance.NormalizeIcon(createDto.Icon),
                ChatSettings = BuildChatSettings(
                    model,
                    createDto.SystemPrompt,
                    createDto.ReasoningEffort,
                    createDto.AvailableToolIds,
                    createDto.PromptSnippets),
                KnowledgeSourceIds = NormalizeIds(createDto.KnowledgeSourceIds),
                OwnerId = ownerId,
                Access = ownerId == Assistant.SystemOwnerId ? MapAccess(createDto.Access) : null
            };
        }

        // Rejects a save that leaves the always-loaded files over the model's limit, unless the
        // model is unchanged and the always-loaded files cost no more than before. The files are
        // priced from storedCounts.
        private void EnsureAlwaysLoadedFits(
            Assistant assistant,
            IReadOnlyList<AssistantFile> previousFiles,
            Dictionary<string, Dictionary<string, int>> storedCounts,
            bool modelChanged)
        {
            var capabilities = assistant.ChatSettings.Model.Capabilities;
            var schemeId = TokenCountingSchemes.IdFor(capabilities);
            if (schemeId == null)
            {
                return;
            }

            int Tokens(AssistantFile file)
                => storedCounts.GetValueOrDefault(file.Id)?.GetValueOrDefault(schemeId) ?? 0;

            int AlwaysLoadedTokens(IEnumerable<AssistantFile> files)
                => files.Where(f => f.Category == AssistantFileCategories.AlwaysLoaded).Sum(Tokens);

            var limit = AlwaysLoadedFileLimit.For(capabilities);
            var total = AlwaysLoadedTokens(assistant.Files);
            if (total <= limit || (!modelChanged && total <= AlwaysLoadedTokens(previousFiles)))
            {
                return;
            }

            throw new AssistantValidationException(ErrorCodes.AlwaysLoadedFilesTooLarge,
                $"The always loaded files use {total:N0} tokens, more than the {limit:N0} this model allows. Add the largest files as selective loaded files instead.");
        }

        // Stores only settings the model can actually honour, so an assistant configured
        // against one model cannot carry an impossible combination onto another.
        private ChatSettings BuildChatSettings(
            LanguageModel model,
            string systemPrompt,
            ReasoningEffort requestedEffort,
            List<string>? requestedToolIds,
            List<string>? requestedSnippets)
        {
            var capabilities = model.Capabilities;
            var effort = Assistant.NormalizeEffort(capabilities, requestedEffort);

            return new ChatSettings
            {
                SystemPrompt = systemPrompt,
                ReasoningEffort = effort,
                Model = model,
                AvailableToolIds = capabilities.SupportsFunctionCalling
                    ? (requestedToolIds ?? new List<string>()).Distinct().ToList()
                    : new List<string>(),
                PromptSnippets = PromptSnippets.Normalize(requestedSnippets)
            };
        }

        private async Task<bool> ApplyAssistantUpdateAsync(Assistant assistant, UpdateAssistantDto updateDto)
        {
            var model = await _modelService.GetModelAsync<LanguageModel>(updateDto.ModelId);
            if (model == null)
            {
                return false;
            }

            assistant.Name = updateDto.Name;
            assistant.Description = updateDto.Description;
            assistant.Tags = updateDto.Tags;
            assistant.Icon = AssistantAppearance.NormalizeIcon(updateDto.Icon);
            assistant.ChatSettings = BuildChatSettings(
                model,
                updateDto.SystemPrompt,
                updateDto.ReasoningEffort,
                updateDto.AvailableToolIds,
                updateDto.PromptSnippets);
            assistant.Files = ResolveFiles(updateDto.Files, assistant.Files);
            assistant.KnowledgeSourceIds = NormalizeIds(updateDto.KnowledgeSourceIds);
            if (assistant.IsSystem)
            {
                assistant.Access = MapAccess(updateDto.Access);
            }

            return true;
        }

        private static AssistantAccessPolicy? MapAccess(AssistantAccessPolicyDto? dto)
            => dto == null
                ? null
                : new AssistantAccessPolicy
                {
                    AllowedRoles = dto.AllowedRoles?.Distinct().ToList() ?? new List<UserRole>(),
                    AllowedGroupIds = dto.AllowedGroupIds?.Select(id => id.Trim()).Where(id => id.Length > 0).Distinct().ToList() ?? new List<string>()
                };

        private static AssistantAccessPolicyDto? MapAccess(AssistantAccessPolicy? access)
            => access == null ? null : new AssistantAccessPolicyDto { AllowedRoles = access.AllowedRoles.ToList(), AllowedGroupIds = access.AllowedGroupIds.ToList() };

        // eligibleModelIds is null on the admin paths, which have no user to pin anything for.
        private FullAssistantDto MapToFullAssistantDto(
            Assistant assistant,
            PromptTokenCounts promptTokenCounts,
            UserInfo? user = null,
            HashSet<string>? eligibleModelIds = null)
        {
            return new FullAssistantDto
            {
                PromptTokenCounts = promptTokenCounts.Prompt,
                KnowledgeTokenCounts = promptTokenCounts.Knowledge,
                Id = assistant.Id,
                Name = assistant.Name,
                Description = assistant.Description,
                Tags = assistant.Tags,
                Icon = assistant.Icon,
                ModelId = assistant.ChatSettings.Model.Id,
                Classification = ClassificationOf(assistant),
                SystemPrompt = assistant.ChatSettings.SystemPrompt,
                ReasoningEffort = assistant.ChatSettings.ReasoningEffort,
                AvailableToolIds = assistant.ChatSettings.AvailableToolIds,
                PromptSnippets = assistant.ChatSettings.PromptSnippets,
                IsVisible = !(user?.Preferences.HiddenAssistantIds.Contains(assistant.Id) ?? false),
                IsFavorite = user?.Preferences.FavoritedAssistantIds.Contains(assistant.Id) ?? false,
                CanBeDefault = eligibleModelIds?.Contains(assistant.ChatSettings.Model.Id) ?? false,
                Access = MapAccess(assistant.Access),
                Files = assistant.Files.Select(file => MapAssistantFileDto(file, promptTokenCounts.Files.GetValueOrDefault(file.Id))).ToList(),
                KnowledgeSourceIds = assistant.KnowledgeSourceIds
            };
        }

        private static List<string> NormalizeIds(List<string>? ids)
            => (ids ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct().ToList();

        /// <summary>The files as they are before a save changes their category: what the limit check compares against.</summary>
        private static List<AssistantFile> SnapshotFiles(IEnumerable<AssistantFile> files)
            => files.Select(file => new AssistantFile
            {
                Id = file.Id,
                SourceFilename = file.SourceFilename,
                Category = file.Category
            }).ToList();

        /// <summary>
        /// The files a save keeps, each one a file the assistant has, with the category and
        /// description from the request.
        /// </summary>
        private static List<AssistantFile> ResolveFiles(List<AssistantFileDto>? fileDtos, IReadOnlyList<AssistantFile> known)
        {
            var knownById = known.ToDictionary(file => file.Id);
            var files = new List<AssistantFile>();
            foreach (var dto in fileDtos ?? [])
            {
                if (!knownById.Remove(dto.Id, out var file))
                {
                    throw new AssistantValidationException(ErrorCodes.AssistantFileNotFound, $"File '{dto.SourceFilename}' is not a file of this assistant.");
                }

                if (dto.Category == AssistantFileCategories.SelectiveLoaded && string.IsNullOrWhiteSpace(dto.Description))
                {
                    throw new AssistantValidationException(ErrorCodes.OnDemandFileNeedsDescription, $"On-demand file '{file.SourceFilename}' needs a description.");
                }

                file.Category = dto.Category;
                file.Description = dto.Description?.Trim();
                files.Add(file);
            }

            return files;
        }

        private static AssistantFileDto MapAssistantFileDto(AssistantFile file, Dictionary<string, int>? tokenCounts = null)
        {
            return new AssistantFileDto
            {
                TokenCounts = tokenCounts ?? new Dictionary<string, int>(),
                Id = file.Id,
                SourceFilename = file.SourceFilename,
                Category = file.Category,
                Description = file.Description,
                Chunks = file.Chunks.Select(chunk => ChatFileDto.ChunkFrom(chunk, includeContent: false)).ToList()
            };
        }

        private AssistantSummaryDto MapToAssistantSummaryDto(
            Assistant assistant,
            PromptTokenCounts promptTokenCounts,
            UserInfo? user = null,
            HashSet<string>? eligibleModelIds = null,
            bool includePromptAndFiles = false)
        {
            return new AssistantSummaryDto
            {
                SystemPrompt = includePromptAndFiles ? assistant.ChatSettings.SystemPrompt : null,
                Files = includePromptAndFiles
                    ? assistant.Files.Select(file => MapAssistantFileDto(file, promptTokenCounts.Files.GetValueOrDefault(file.Id))).ToList()
                    : null,
                PromptTokenCounts = promptTokenCounts.Prompt,
                KnowledgeTokenCounts = promptTokenCounts.Knowledge,
                Id = assistant.Id,
                Name = assistant.Name,
                Description = assistant.Description,
                Tags = assistant.Tags,
                Icon = assistant.Icon,
                ModelId = assistant.ChatSettings.Model.Id,
                Classification = ClassificationOf(assistant),
                IsVisible = !(user?.Preferences.HiddenAssistantIds.Contains(assistant.Id) ?? false),
                IsFavorite = user?.Preferences.FavoritedAssistantIds.Contains(assistant.Id) ?? false,
                CanBeDefault = eligibleModelIds?.Contains(assistant.ChatSettings.Model.Id) ?? false,
                CreatedBy = assistant.OwnerId,
                AvailableToolIds = assistant.ChatSettings.AvailableToolIds
            };
        }
    }
}

/// <summary>Thrown when an assistant create or update request fails validation. The message is safe to show the caller.</summary>
public sealed class AssistantValidationException : Exception
{
    public AssistantValidationException(ErrorCode error, string message) : base(message)
    {
        Error = error;
    }

    /// <summary>The kind of validation error.</summary>
    public ErrorCode Error { get; }
}

/// <summary>Thrown when a user tries to add a shared assistant whose tools they may not use.</summary>
public sealed class SharedAssistantRefusedException : Exception
{
    public SharedAssistantRefusedException(Assistant assistant, IReadOnlyList<string> disallowedToolNames)
        : base($"The assistant \"{assistant.Name}\" uses tools you are not allowed to use ({string.Join(", ", disallowedToolNames)}).")
    {
        DisallowedToolNames = disallowedToolNames;
    }

    public IReadOnlyList<string> DisallowedToolNames { get; }
}
