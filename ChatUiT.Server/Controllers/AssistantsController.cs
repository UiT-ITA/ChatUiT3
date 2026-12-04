using ChatUiT.Server.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using ChatUiT.Server.Services;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.Tools;
using ChatUiT.Server.Services.Knowledge;
using ChatUiT.Server.Services.TokenCounting;
using Microsoft.AspNetCore.SignalR;
using ChatUiT.Server.Hubs;
using ChatUiT.Server.Services.Files;

namespace ChatUiT.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class AssistantsController : ControllerBase
{
    private readonly IAssistantService _assistantService;
    private readonly UserService _userService;
    private readonly IModelService _modelService;
    private readonly IToolAccessService _toolAccess;
    private readonly IKnowledgeSourceRegistry _knowledgeSources;
    private readonly IHubContext<AppHub, IAppHubClient> _hubContext;
    private readonly FileService _fileService;

    public AssistantsController(
        IAssistantService assistantService,
        UserService userService,
        IModelService modelService,
        IToolAccessService toolAccess,
        IKnowledgeSourceRegistry knowledgeSources,
        IHubContext<AppHub, IAppHubClient> hubContext,
        FileService fileService)
    {
        _fileService = fileService;
        _assistantService = assistantService;
        _userService = userService;
        _modelService = modelService;
        _toolAccess = toolAccess;
        _knowledgeSources = knowledgeSources;
        _hubContext = hubContext;
    }

    /// <summary>
    /// The picker only offers allowed tools, so a disallowed or unknown id means a stale client
    /// or a hand-made request. Rejecting beats silently saving something the user did not see.
    /// Users of a shared assistant are filtered again at generation time, so this check is
    /// about the owner, not about who may later chat with it.
    /// </summary>
    private async Task<ActionResult?> RejectDisallowedToolsAsync(List<string>? toolIds)
    {
        if (toolIds == null || toolIds.Count == 0)
        {
            return null;
        }

        var check = await _toolAccess.CheckToolIdsAsync(toolIds, _userService.GetUserAccess(User));
        if (check.Ok)
        {
            return null;
        }

        return ApiErrors.BadRequest(ErrorCodes.AssistantToolsNotAllowed, fields: new
        {
            error = "tools_not_allowed",
            invalidToolIds = check.Invalid,
            disallowedToolIds = check.Disallowed
        });
    }

    /// <summary>Same reasoning as <see cref="RejectDisallowedToolsAsync"/>, for knowledge sources.</summary>
    private ActionResult? RejectDisallowedKnowledgeSources(List<string>? sourceIds)
    {
        if (sourceIds == null || sourceIds.Count == 0)
        {
            return null;
        }

        var check = _knowledgeSources.Check(sourceIds, _userService.GetUserAccess(User));
        if (check.Ok)
        {
            return null;
        }

        return ApiErrors.BadRequest(ErrorCodes.AssistantKnowledgeSourcesNotAllowed, fields: new
        {
            error = "knowledge_sources_not_allowed",
            unknownKnowledgeSourceIds = check.Unknown,
            disallowedKnowledgeSourceIds = check.Disallowed
        });
    }

    private string GetCurrentUserId()
    {
        return _userService.GetCurrentUserId(User);
    }

    [HttpGet]
    public async Task<ActionResult<object>> GetAssistants()
    {
        var assistants = await _assistantService.GetUserAssistantsDtoAsync(_userService.GetUserIdentity(User), _userService.GetUserAccess(User));
        return Ok(assistants);
    }

    /// <summary>Whether the caller may change the assistant and its files: its owner, or an admin for a system assistant.</summary>
    private async Task<bool> CanEditAssistantAsync(string assistantId)
    {
        var assistant = await _assistantService.GetAssistantByIdAsync(assistantId);
        return assistant != null && (assistant.IsSystem ? User.IsInRole("Admin") : assistant.OwnerId == GetCurrentUserId());
    }

    /// <summary>
    /// Uploads one file to the assistant as multipart form data, with the form fields
    /// <c>category</c> and <c>description</c> before the file. Answers when the original is stored
    /// and converted and the file is added to the assistant, with the file and its parts.
    /// </summary>
    [HttpPost("{assistantId}/files")]
    [Consumes("multipart/form-data")]
    [DisableFormValueModelBinding]
    public async Task<ActionResult<AssistantFileDto>> UploadAssistantFile(string assistantId, CancellationToken cancellationToken)
    {
        if (!await CanEditAssistantAsync(assistantId))
        {
            return ApiErrors.NotFound(ErrorCodes.AssistantNotFound);
        }

        try
        {
            return Ok(await FileTransfer.ReadFileAsync(
                Request,
                (upload, content) => _assistantService.UploadFileAsync(
                    assistantId,
                    upload.Fields.GetValueOrDefault("category") ?? AssistantFileCategories.AlwaysLoaded,
                    upload.Fields.GetValueOrDefault("description"),
                    upload.FileName,
                    upload.ContentType,
                    content,
                    cancellationToken),
                cancellationToken));
        }
        catch (FileRequestException ex)
        {
            return FileTransfer.Error(ex);
        }
    }

    /// <summary>Whether the caller may read the assistant's files: an editor, or a user who added the shared assistant.</summary>
    private async Task<bool> CanReadAssistantFilesAsync(string assistantId)
    {
        if (await CanEditAssistantAsync(assistantId))
        {
            return true;
        }

        var assistant = await _assistantService.GetAssistantByIdAsync(assistantId);
        return assistant != null
            && !assistant.IsSystem
            && await _assistantService.IsInUserListAsync(assistant, GetCurrentUserId(), _userService.GetUserAccess(User));
    }

    /// <summary>The original of an assistant file, shown inline, or saved as a file with download=true.</summary>
    [HttpGet("{assistantId}/files/{fileId}/content")]
    public async Task<IActionResult> GetAssistantFileContent(string assistantId, string fileId, [FromQuery] bool download, CancellationToken cancellationToken)
    {
        if (!await CanReadAssistantFilesAsync(assistantId))
        {
            return ApiErrors.NotFound(ErrorCodes.AssistantFileNotFound);
        }

        try
        {
            var file = await _fileService.OpenAssistantFileAsync(assistantId, fileId);
            return file == null
                ? ApiErrors.NotFound(ErrorCodes.AssistantFileNotFound)
                : await FileTransfer.WriteAsync(Response, file, download, cancellationToken);
        }
        catch (FileRequestException ex)
        {
            return FileTransfer.Error(ex);
        }
    }

    [HttpPost]
    public async Task<ActionResult<object>> CreateAssistant([FromBody] CreateAssistantDto createDto)
    {
        try
        {
            var userId = GetCurrentUserId();
            if (await RejectDisallowedToolsAsync(createDto.AvailableToolIds) is { } rejected)
            {
                return rejected;
            }

            if (RejectDisallowedKnowledgeSources(createDto.KnowledgeSourceIds) is { } rejectedSources)
            {
                return rejectedSources;
            }

            var id = await _assistantService.CreateAssistantAsync(createDto, userId);

            // Notify all clients that assistant data has changed
            await _hubContext.Clients.Group(userId).AssistantsUpdated();

            return Ok(new { id });
        }
        catch (AssistantValidationException ex)
        {
            return ApiErrors.BadRequest(ex.Error, ex.Message);
        }
    }

    [HttpPut]
    public async Task<ActionResult> UpdateAssistant([FromBody] UpdateAssistantDto updateDto)
    {
        try
        {
            var userId = GetCurrentUserId();
            if (await RejectDisallowedToolsAsync(updateDto.AvailableToolIds) is { } rejected)
            {
                return rejected;
            }

            if (RejectDisallowedKnowledgeSources(updateDto.KnowledgeSourceIds) is { } rejectedSources)
            {
                return rejectedSources;
            }

            await _assistantService.UpdateAssistantAsync(updateDto, userId);

            // Notify all clients that assistant data has changed
            await _hubContext.Clients.Group(userId).AssistantsUpdated();

            return Ok();
        }
        catch (AssistantValidationException ex)
        {
            return ApiErrors.BadRequest(ex.Error, ex.Message);
        }
    }

    [HttpDelete("{assistantId}")]
    public async Task<ActionResult> DeleteAssistant(string assistantId)
    {
        var userId = GetCurrentUserId();
        await _assistantService.DeleteAssistantAsync(assistantId, userId);

        // Notify all clients that assistant data has changed
        await _hubContext.Clients.Group(userId).AssistantsUpdated();

        return Ok();
    }

    [HttpPost("{assistantId}/visibility")]
    public async Task<ActionResult> ToggleAssistantVisibility(string assistantId)
    {
        var userId = GetCurrentUserId();
        await _assistantService.ToggleAssistantVisibilityAsync(assistantId, userId);

        // Notify all clients that assistant data has changed
        await _hubContext.Clients.Group(userId).AssistantsUpdated();

        return Ok();
    }

    // Pinning is gated on the assistant's model carrying Model.AllowedAsDefault, so an expensive
    // model cannot become someone's always-on default for every new chat. It does not gate access
    // to the model itself — that is Model.AllowedRoles, enforced in ChatsController.
    [HttpPost("{assistantId}/default")]
    public async Task<ActionResult> SetDefaultAssistant(string assistantId)
    {
        var userId = GetCurrentUserId();
        var success = await _assistantService.SetDefaultAssistantAsync(assistantId, userId, _userService.GetUserRoles(User));

        if (!success)
        {
            return ApiErrors.BadRequest(ErrorCodes.AssistantCannotBeDefault);
        }

        await _hubContext.Clients.Group(userId).AssistantsUpdated();

        return Ok();
    }

    [HttpDelete("default")]
    public async Task<ActionResult> ClearDefaultAssistant()
    {
        var userId = GetCurrentUserId();
        await _assistantService.ClearDefaultAssistantAsync(userId);

        await _hubContext.Clients.Group(userId).AssistantsUpdated();

        return Ok();
    }

    [HttpPost("{assistantId}/favorite")]
    public async Task<ActionResult> ToggleAssistantFavorite(string assistantId)
    {
        var userId = GetCurrentUserId();
        await _assistantService.ToggleAssistantFavoriteAsync(assistantId, userId);

        // Notify all clients that assistant data has changed
        await _hubContext.Clients.Group(userId).AssistantsUpdated();

        return Ok();
    }

    [HttpGet("shared/{inviteId}")]
    public async Task<ActionResult<AssistantSummaryDto>> GetSharedAssistant(string inviteId)
    {
        try
        {
            return Ok(await _assistantService.GetAssistantInviteSummaryAsync(inviteId, _userService.GetUserIdentity(User), _userService.GetUserAccess(User)));
        }
        catch (AssistantInviteException ex)
        {
            return ApiErrors.BadRequest(ex.Error);
        }
        catch (SharedAssistantRefusedException ex)
        {
            return ApiErrors.BadRequest(ErrorCodes.SharedAssistantToolsNotAllowed, ex.Message, new { error = "tools_not_allowed", disallowedTools = ex.DisallowedToolNames });
        }
    }

    [HttpPost("shared/{inviteId}")]
    public async Task<ActionResult> AddSharedAssistant(string inviteId)
    {
        try
        {
            var userId = GetCurrentUserId();
            if (!await _assistantService.AddSharedAssistantAsync(inviteId, userId, _userService.GetUserAccess(User)))
            {
                return ApiErrors.Result(StatusCodes.Status500InternalServerError, ErrorCodes.InternalServerError);
            }

            // Notify all clients that assistant data has changed
            await _hubContext.Clients.Group(userId).AssistantsUpdated();

            return Ok();
        }
        catch (AssistantInviteException ex)
        {
            return ApiErrors.BadRequest(ex.Error);
        }
        catch (SharedAssistantRefusedException ex)
        {
            return ApiErrors.BadRequest(ErrorCodes.SharedAssistantToolsNotAllowed, ex.Message, new { error = "tools_not_allowed", disallowedTools = ex.DisallowedToolNames });
        }
    }

    [HttpDelete("shared/{assistantId}")]
    public async Task<ActionResult> RemoveSharedAssistant(string assistantId)
    {
        var userId = GetCurrentUserId();
        await _assistantService.RemoveSharedAssistantAsync(assistantId, userId);

        // Notify all clients that assistant data has changed
        await _hubContext.Clients.Group(userId).AssistantsUpdated();

        return Ok();
    }

    [HttpPost("{assistantId}/share-link")]
    public async Task<ActionResult<string>> GenerateShareLink(string assistantId, [FromBody] CreateAssistantInviteDto choices)
    {
        var userId = GetCurrentUserId();
        var inviteId = await _assistantService.GenerateShareLinkAsync(assistantId, userId, choices);
        return Ok(inviteId);
    }

    [HttpGet("models")]
    public async Task<ActionResult<object>> GetAvailableModels()
    {
        // Only models whose AllowedRoles match the caller's roles are returned.
        var models = await _modelService.GetModelsForUserAsync<LanguageModel>(_userService.GetUserRoles(User));
        var modelDtos = models.Select(m => new UserLanguageModelDto
        {
            Id = m.Id,
            ModelName = m.ModelName,
            Description = m.Description,
            Maker = m.Maker,
            AllowedAsDefault = m.AllowedAsDefault,
            Classification = m.Classification,
            Capabilities = new UserLanguageModelCapabilitiesDto
            {
                Vision = m.Capabilities.SupportsVision,
                Tools = m.Capabilities.SupportsFunctionCalling,
                AssistantEfforts = Assistant.Efforts(m.Capabilities),
                ContextSize = m.Capabilities.MaxContextTokens,
                MaxOutputTokens = m.Capabilities.MaxOutputTokens,
                KnowledgeCutoff = m.Capabilities.KnowledgeCutoff?.ToString("yyyy-MM"),
                TokenCountingScheme = TokenCountingSchemes.IdFor(m.Capabilities)
            }
        }).ToArray();
        return Ok(modelDtos);
    }

    [HttpGet("tools")]
    public async Task<ActionResult<object>> GetAvailableTools()
    {
        var access = _userService.GetUserAccess(User);
        var result = new List<ToolDto>();
        foreach (var toolbox in await _toolAccess.GetToolboxesForUserAsync(access))
        {
            result.Add(await ToToolDtoAsync(toolbox, access));
        }

        return Ok(result);
    }

    /// <summary>A toolbox with the child toolboxes this user may use.</summary>
    private async Task<ToolDto> ToToolDtoAsync(IToolbox toolbox, UserAccess access)
    {
        var children = new List<ToolDto>();
        foreach (var child in toolbox.Children)
        {
            if (await _toolAccess.CanUseAsync(child, access))
            {
                children.Add(await ToToolDtoAsync(child, access));
            }
        }

        return ToolMapping.ToDto(toolbox, children);
    }
}
