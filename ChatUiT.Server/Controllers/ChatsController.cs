using ChatUiT.Server.Errors;
using ChatUiT.Server.Authentication;
using ChatUiT.Server.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using ChatUiT.Server.Hubs;
using ChatUiT.Server.Models;
using ChatUiT.Server.Extentions;
using ChatUiT.Server.Services.Tools;
using ChatUiT.Server.Services.Files;
using ChatUiT.Server.Services.MediaGenerations;
using ChatUiT.Server.Telemetry;

namespace ChatUiT.Server.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class ChatsController : ControllerBase
{
    private const int MaxChatNameLength = 200;

    private readonly IChatService _chatService;
    private readonly UserService _userService;
    private readonly AppTelemetry _telemetry;
    private readonly IDatabaseService _databaseService;
    private readonly IHubContext<AppHub, IAppHubClient> _hubContext;
    private readonly IAssistantService _assistantService;
    private readonly IModelService _modelService;
    private readonly IUserTokenProviderFactory _tokenProviders;
    private readonly FileService _fileService;
    private readonly ChatExportService _chatExportService;
    private readonly MediaGenerationService _mediaGenerations;

    public ChatsController(
        IChatService chatService,
        UserService userService,
        AppTelemetry telemetry,
        IDatabaseService databaseService,
        IHubContext<AppHub, IAppHubClient> hubContext,
        IAssistantService assistantService,
        IModelService modelService,
        IUserTokenProviderFactory tokenProviders,
        FileService fileService,
        ChatExportService chatExportService,
        MediaGenerationService mediaGenerations)
    {
        _chatExportService = chatExportService;
        _mediaGenerations = mediaGenerations;
        _tokenProviders = tokenProviders;
        _fileService = fileService;
        _chatService = chatService;
        _userService = userService;
        _telemetry = telemetry;
        _databaseService = databaseService;
        _hubContext = hubContext;
        _assistantService = assistantService;
        _modelService = modelService;
    }

    /// <summary>
    /// Whether the caller may use the model behind an assistant. Filtering the model picker
    /// is not enough on its own — an assistant id can be posted directly.
    /// </summary>
    private async Task<bool> CanUseAssistantAsync(string? assistantId)
    {
        if (string.IsNullOrWhiteSpace(assistantId))
        {
            return true; // Missing assistant is handled downstream with its own error.
        }

        var assistant = await _assistantService.GetAssistantByIdAsync(assistantId);
        var modelId = assistant?.ChatSettings?.Model?.Id;

        if (string.IsNullOrWhiteSpace(modelId))
        {
            return true;
        }

        return await _modelService.GetModelForUserAsync<LanguageModel>(modelId, _userService.GetUserRoles(User)) != null;
    }

    /// <summary>
    /// Null when the assistant may hold red data in a chat of this user, otherwise the response
    /// refusing it: forbidden when it is not in the user's list, bad request when it is not red.
    /// </summary>
    private async Task<ActionResult?> RefuseRedAssistantAsync(string userId, string? assistantId)
    {
        var assistant = string.IsNullOrWhiteSpace(assistantId) ? null : await _assistantService.GetAssistantByIdAsync(assistantId);
        if (assistant == null || !await _assistantService.IsInUserListAsync(assistant, userId, _userService.GetUserAccess(User)))
        {
            return Forbid();
        }

        return _assistantService.ClassificationOf(assistant) == DataClassification.Red
            ? null
            : ApiErrors.BadRequest(ErrorCodes.RedChatNeedsRedAssistant);
    }

    private string GetCurrentUserId()
    {
        return _userService.GetCurrentUserId(User);
    }

    /// <summary>
    /// What the background generation needs from this request for tools: the caller's roles and
    /// groups, a token provider bound to their assertion, the client tools they declared, and
    /// their time zone.
    /// </summary>
    private ToolSessionInput BuildToolSession(List<ClientToolDeclarationDto>? clientTools, string? timeZone)
    {
        var identity = _userService.GetUserIdentity(User);
        return new ToolSessionInput
        {
            Access = _userService.GetUserAccess(User),
            Tokens = _tokenProviders.Create(User, Request.BearerToken()),
            ClientTools = clientTools ?? [],
            UserDisplayName = identity.DisplayName,
            UserPrincipalName = identity.Username,
            TimeZone = timeZone
        };
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<ChatHeaderDto>>> GetChats()
    {
        var userId = GetCurrentUserId();
        var chats = await _chatService.GetChatListAsync(userId);
        var chatDtos = chats.Select(MapToHeaderDto);
        return Ok(chatDtos);
    }

    /// <summary>Deletes every chat of the caller, favourites included, with their files, and every generation with its images.</summary>
    [HttpDelete]
    public async Task<ActionResult> DeleteAllChats()
    {
        var userId = GetCurrentUserId();
        var deleted = await _chatService.DeleteAllChatsAsync(userId);
        var deletedGenerations = await _mediaGenerations.DeleteAllAsync(userId);
        _telemetry.AllChatsDeleted(deleted, deletedGenerations);
        return NoContent();
    }

    /// <summary>
    /// Every chat of the caller as a zip: all chats in one file in the format (json, markdown or
    /// txt), and the originals of their files under files/. The zip is written to a temporary
    /// file, then sent.
    /// </summary>
    [HttpGet("export")]
    public async Task<IActionResult> ExportChats([FromQuery] string format, CancellationToken cancellationToken)
    {
        if (format == null || !ChatExportService.FileExtensions.ContainsKey(format))
        {
            return ApiErrors.BadRequest(ErrorCodes.RequestInvalid, "The format must be json, markdown or txt.");
        }

        var zip = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            await _chatExportService.WriteAsync(GetCurrentUserId(), format, zip, cancellationToken);
            zip.Position = 0;
        }
        catch
        {
            await zip.DisposeAsync();
            throw;
        }

        return File(zip, "application/zip", $"chatuit-export-{DateTime.UtcNow:yyyy-MM-dd}.zip");
    }

    [HttpGet("{chatId}")]
    public async Task<ActionResult<ChatDto>> GetChat(string chatId)
    {
        var userId = GetCurrentUserId();
        var chat = await _chatService.GetChatByIdAsync(userId, chatId, includeFileContent: false);

        if (chat == null)
        {
            return ApiErrors.NotFound(ErrorCodes.ChatNotFound);
        }

        return Ok(MapToDto(chat));
    }

    /// <summary>A file of the chat with its content: its text and images.</summary>
    [HttpGet("{chatId}/files/{fileId}")]
    public async Task<ActionResult<ChatFileDto>> GetChatFile(string chatId, string fileId)
    {
        var userId = GetCurrentUserId();
        var file = await _chatService.GetChatFileAsync(userId, chatId, fileId);

        if (file == null)
        {
            return ApiErrors.NotFound(ErrorCodes.ChatFileNotFound);
        }

        return Ok(ChatFileDto.From(file, includeContent: true));
    }

    /// <summary>The original of a chat file, shown inline, or saved as a file with download=true.</summary>
    [HttpGet("{chatId}/files/{fileId}/content")]
    public async Task<IActionResult> GetChatFileContent(string chatId, string fileId, [FromQuery] bool download, CancellationToken cancellationToken)
    {
        try
        {
            var file = await _fileService.OpenChatFileAsync(GetCurrentUserId(), chatId, fileId);
            return file == null
                ? ApiErrors.NotFound(ErrorCodes.ChatFileNotFound)
                : await FileTransfer.WriteAsync(Response, file, download, cancellationToken);
        }
        catch (FileRequestException ex)
        {
            return FileTransfer.Error(ex);
        }
    }

    [HttpPost]
    public async Task<ActionResult<ChatDto>> CreateChat([FromBody] CreateChatDto request)
    {
        var userId = GetCurrentUserId();

        if (!await CanUseAssistantAsync(request.AssistantId))
        {
            return Forbid();
        }

        if (request.RedEnabled && await RefuseRedAssistantAsync(userId, request.AssistantId) is { } refused)
        {
            return refused;
        }

        var chat = await _chatService.CreateChatAsync(userId, request.AssistantId, request.RedEnabled);
        _telemetry.ChatCreated(chat.Id, request.AssistantId);
        if (request.RedEnabled)
        {
            _telemetry.ChatRedEnabled(chat.Id, request.AssistantId);
        }

        await _hubContext.Clients.Group(userId).ChatListUpdated();

        return CreatedAtAction(nameof(GetChat), new { chatId = chat.Id }, MapToDto(chat));
    }

    /// <summary>
    /// Stores a message that waits for its files. No reply is started: the files are uploaded to
    /// the message, and the message is then sent.
    /// </summary>
    [HttpPost("{chatId}/messages")]
    public async Task<ActionResult<object>> CreateMessage(string chatId, [FromBody] CreateMessageDto request)
    {
        var message = await _chatService.CreateNewMessageAsync(GetCurrentUserId(), chatId, request.Content);
        return message == null ? ApiErrors.NotFound(ErrorCodes.ChatNotFound) : Ok(new { id = message.Id });
    }

    /// <summary>
    /// Uploads one file to a message that is not sent yet, as multipart form data. Answers when
    /// the original is stored and converted, with the file and its parts.
    /// </summary>
    [HttpPost("{chatId}/messages/{messageId}/files")]
    [Consumes("multipart/form-data")]
    [DisableFormValueModelBinding]
    public async Task<ActionResult<ChatFileDto>> UploadMessageFile(string chatId, string messageId, CancellationToken cancellationToken)
    {
        try
        {
            var userId = GetCurrentUserId();
            var file = await FileTransfer.ReadFileAsync(
                Request,
                (upload, content) => _fileService.UploadChatFileAsync(userId, chatId, messageId, upload.FileName, upload.ContentType, content, cancellationToken),
                cancellationToken);
            return Ok(ChatFileDto.From(file, includeContent: false));
        }
        catch (FileRequestException ex)
        {
            return FileTransfer.Error(ex);
        }
    }

    /// <summary>Sends a message that was created, with its files uploaded, and starts the reply.</summary>
    [HttpPost("{chatId}/messages/{messageId}/send")]
    public async Task<ActionResult<object>> SendMessage(string chatId, string messageId, [FromBody] SendMessageDto request)
    {
        try
        {
            var userId = GetCurrentUserId();

            if (!await CanUseAssistantAsync(request.AssistantId))
            {
                return Forbid();
            }

            var promptUser = await _assistantService.GetPromptUserContextAsync(_userService.GetUserIdentity(User));

            // Uses the same streaming path as the SignalR hub, so both entry points behave alike.
            if (!await _chatService.SendNewMessageAsync(userId, chatId, messageId, request.AssistantId, promptUser, BuildToolSession(request.ClientTools, request.TimeZone), request.Answers))
            {
                return ApiErrors.NotFound(ErrorCodes.MessageNotWaitingForFiles);
            }

            await _hubContext.Clients.Group(userId).ChatUpdated(chatId);

            return Ok(new { success = true });
        }
        catch (ToolArgumentException ex)
        {
            return ApiErrors.BadRequest(ErrorCodes.ClientToolsInvalid, ex.Message, new { error = "invalid_client_tools" });
        }
        catch (ArgumentException ex)
        {
            return ApiErrors.BadRequest(ErrorCodes.ToolCallResponseInvalid, ex.Message, new { error = "invalid_response" });
        }
    }

    /// <summary>Deletes a message that is not sent, with the files uploaded to it. Does nothing to a message that is sent.</summary>
    [HttpDelete("{chatId}/messages/{messageId}")]
    public async Task<ActionResult> DeleteNewMessage(string chatId, string messageId)
    {
        await _chatService.DeleteNewMessageAsync(GetCurrentUserId(), chatId, messageId);
        return NoContent();
    }

    /// <summary>Answers a message again: a user message, or the user message before an assistant message. The later messages are deleted.</summary>
    [HttpPost("{chatId}/messages/{messageId}/retry")]
    public async Task<ActionResult<object>> RetryMessage(string chatId, string messageId, [FromBody] RetryMessageDto request)
    {
        try
        {
            var userId = GetCurrentUserId();

            if (!await CanUseAssistantAsync(request.AssistantId))
            {
                return Forbid();
            }

            var promptUser = await _assistantService.GetPromptUserContextAsync(_userService.GetUserIdentity(User));
            var outcome = await _chatService.RetryAsync(userId, chatId, messageId, request.AssistantId, promptUser, BuildToolSession(request.ClientTools, request.TimeZone));
            if (MessageActionError(outcome) is { } error)
            {
                return error;
            }

            await _hubContext.Clients.Group(userId).ChatUpdated(chatId);
            return Ok(new { success = true });
        }
        catch (ToolArgumentException ex)
        {
            return ApiErrors.BadRequest(ErrorCodes.ClientToolsInvalid, ex.Message, new { error = "invalid_client_tools" });
        }
    }

    /// <summary>
    /// Changes the text and files of a user message, deletes the later messages and answers it
    /// again. New files are uploaded first to a created message, which is deleted.
    /// </summary>
    [HttpPost("{chatId}/messages/{messageId}/edit")]
    public async Task<ActionResult<object>> EditMessage(string chatId, string messageId, [FromBody] EditMessageDto request)
    {
        try
        {
            var userId = GetCurrentUserId();

            request.FileIds ??= new List<string>();
            if (string.IsNullOrWhiteSpace(request.Content) && request.FileIds.Count == 0)
            {
                return ApiErrors.BadRequest(ErrorCodes.EditedMessageEmpty);
            }

            if (!await CanUseAssistantAsync(request.AssistantId))
            {
                return Forbid();
            }

            var promptUser = await _assistantService.GetPromptUserContextAsync(_userService.GetUserIdentity(User));
            var outcome = await _chatService.EditAsync(userId, chatId, messageId, request.Content, request.FileIds, request.UploadMessageId, request.AssistantId, promptUser, BuildToolSession(request.ClientTools, request.TimeZone));
            if (MessageActionError(outcome) is { } error)
            {
                return error;
            }

            await _hubContext.Clients.Group(userId).ChatUpdated(chatId);
            return Ok(new { success = true });
        }
        catch (ToolArgumentException ex)
        {
            return ApiErrors.BadRequest(ErrorCodes.ClientToolsInvalid, ex.Message, new { error = "invalid_client_tools" });
        }
    }

    /// <summary>Creates a new chat with a copy of the messages up to and including the message. Returns the new chat's id.</summary>
    [HttpPost("{chatId}/messages/{messageId}/branch")]
    public async Task<ActionResult<object>> BranchChat(string chatId, string messageId)
    {
        var userId = GetCurrentUserId();

        var chat = await _chatService.GetChatHeaderAsync(userId, chatId);
        if (chat == null)
        {
            return ApiErrors.NotFound(ErrorCodes.ChatNotFound);
        }

        if (!await CanUseAssistantAsync(chat.AssistantId))
        {
            return Forbid();
        }

        var (outcome, branchId) = await _chatService.BranchAsync(userId, chatId, messageId);
        if (MessageActionError(outcome) is { } error)
        {
            return error;
        }

        await _hubContext.Clients.Group(userId).ChatListUpdated();
        return Ok(new { id = branchId });
    }

    /// <summary>The response refusing a retry, edit or branch, or null when it was done.</summary>
    private static ActionResult? MessageActionError(MessageActionOutcome outcome) => outcome switch
    {
        MessageActionOutcome.Done => null,
        MessageActionOutcome.ChatNotFound => ApiErrors.NotFound(ErrorCodes.ChatNotFound),
        MessageActionOutcome.MessageNotFound => ApiErrors.NotFound(ErrorCodes.MessageNotFound),
        MessageActionOutcome.ChatIsGenerating => ApiErrors.Conflict(ErrorCodes.ChatIsGenerating),
        MessageActionOutcome.MessageNotEditable => ApiErrors.BadRequest(ErrorCodes.MessageNotEditable),
        MessageActionOutcome.MessageCannotBeRetried => ApiErrors.BadRequest(ErrorCodes.MessageCannotBeRetried),
        MessageActionOutcome.FileNotFound => ApiErrors.NotFound(ErrorCodes.ChatFileNotFound),
        MessageActionOutcome.UploadMessageNotWaiting => ApiErrors.NotFound(ErrorCodes.MessageNotWaitingForFiles),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    [HttpPost("{chatId}/messages/{messageId}/cancel")]
    public async Task<ActionResult<object>> CancelMessage(string chatId, string messageId)
    {
        var userId = GetCurrentUserId();

        // False means the generation already finished and the message did not wait (or was never this
        // user's): the client leaves the completed message alone instead of restoring the composer.
        var (cancelled, undone) = await _chatService.CancelGenerationAsync(userId, chatId, messageId);

        return Ok(new { cancelled, undone });
    }

    /// <summary>
    /// Answers a tool call a message waits on: approve or reject a confirmation, answer a
    /// question, or deliver a client tool's result. The last answer the message waits for
    /// continues it on a new stream. 409 when nothing waits under that id any more (another tab
    /// answered, or a new message left it unanswered).
    /// </summary>
    [HttpPost("{chatId}/messages/{messageId}/tool-calls/{toolCallId}/respond")]
    public async Task<ActionResult<ToolCallResponseResultDto>> RespondToToolCall(
        string chatId, string messageId, string toolCallId, [FromBody] RespondToToolCallDto response)
    {
        try
        {
            var userId = GetCurrentUserId();
            var promptUser = await _assistantService.GetPromptUserContextAsync(_userService.GetUserIdentity(User));
            var result = await _chatService.RespondToToolCallAsync(
                userId, chatId, messageId, toolCallId, response, promptUser, BuildToolSession(response.ClientTools, response.TimeZone));

            return result.Accepted ? Ok(result) : ApiErrors.Conflict(ErrorCodes.ToolCallNotWaiting, fields: result);
        }
        catch (ToolArgumentException ex)
        {
            return ApiErrors.BadRequest(ErrorCodes.ClientToolsInvalid, ex.Message, new { error = "invalid_client_tools" });
        }
        catch (ArgumentException ex)
        {
            return ApiErrors.BadRequest(ErrorCodes.ToolCallResponseInvalid, ex.Message, new { error = "invalid_response" });
        }
    }

    private ChatHeaderDto MapToHeaderDto(ChatHeader chat)
    {
        return new ChatHeaderDto
        {
            Id = chat.Id,
            Name = chat.Name,
            CreatedAt = chat.CreatedAt,
            UpdatedAt = chat.UpdatedAt,
            Status = chat.Status,
            IsFavorite = chat.IsFavorite,
            RedEnabled = chat.RedEnabled,
            AssistantId = chat.AssistantId,
            LoadedFiles = MapLoadedFiles(chat.LoadedFiles)
        };
    }

    private static List<ChatLoadedFileDto> MapLoadedFiles(List<ChatLoadedFile> files)
        => files.Select(f => new ChatLoadedFileDto
        {
            FileId = f.FileId,
            SourceFilename = f.SourceFilename,
            TokenCounts = new Dictionary<string, int>(f.TokenCounts)
        }).ToList();

    private ChatDto MapToDto(Chat chat)
    {
        return new ChatDto
        {
            Id = chat.Id,
            Name = chat.Name,
            CreatedAt = chat.CreatedAt,
            UpdatedAt = chat.UpdatedAt,
            Status = chat.Status,
            IsFavorite = chat.IsFavorite,
            RedEnabled = chat.RedEnabled,
            AssistantId = chat.AssistantId,
            LoadedFiles = MapLoadedFiles(chat.LoadedFiles),
            // System messages (the knowledge sources read at the start of the chat) are for the model only.
            Messages = chat.Messages.Where(m => m.Role != AiChatRole.System).Select(MapMessageToDto).ToList()
        };
    }

    private ChatMessageDto MapMessageToDto(ChatMessage message)
    {
        return new ChatMessageDto
        {
            Id = message.Id,
            Role = message.Role,
            Timestamp = message.Timestamp,
            Content = message.Content,
            Status = message.Status,
            Files = message.Files.Select(file => ChatFileDto.From(file, includeContent: false)).ToList(),
            AssistantId = message.AssistantId,
            AssistantName = message.AssistantName,
            Activity = message.Activity,
            TokenCounts = message.TokenCounts,
            FileTokenCounts = message.FileTokenCounts
        };
    }

    [HttpPatch("{chatId}")]
    public async Task<ActionResult> UpdateChat(string chatId, [FromBody] UpdateChatDto request)
    {
        var userId = GetCurrentUserId();

        string? newName = null;
        if (request.Name != null)
        {
            newName = request.Name.Trim();
            if (newName.Length == 0)
            {
                return ApiErrors.BadRequest(ErrorCodes.ChatNameEmpty);
            }
            if (newName.Length > MaxChatNameLength)
            {
                return ApiErrors.BadRequest(ErrorCodes.ChatNameTooLong, $"Chat name cannot be longer than {MaxChatNameLength} characters.");
            }
        }

        var enableRed = false;
        if (request.RedEnabled.HasValue)
        {
            var chat = await _chatService.GetChatHeaderAsync(userId, chatId);
            if (chat == null)
            {
                return NotFound();
            }

            if (!request.RedEnabled.Value && chat.RedEnabled)
            {
                return ApiErrors.BadRequest(ErrorCodes.RedCannotBeSwitchedOff);
            }

            if (request.RedEnabled.Value && !chat.RedEnabled)
            {
                var assistantId = string.IsNullOrWhiteSpace(request.AssistantId) ? chat.AssistantId : request.AssistantId;
                if (!await CanUseAssistantAsync(assistantId))
                {
                    return Forbid();
                }
                if (await RefuseRedAssistantAsync(userId, assistantId) is { } refused)
                {
                    return refused;
                }
                enableRed = true;
            }
        }

        if (newName != null)
        {
            await _chatService.UpdateChatAsync(userId, chatId, newName);
        }

        if (enableRed)
        {
            await _chatService.EnableRedAsync(userId, chatId, request.AssistantId);
            _telemetry.ChatRedEnabled(chatId, request.AssistantId);
        }

        if (request.IsFavorite.HasValue)
        {
            await _chatService.SetChatFavoriteAsync(userId, chatId, request.IsFavorite.Value);
        }

        var newAssistantId = enableRed && !string.IsNullOrWhiteSpace(request.AssistantId) ? request.AssistantId : null;
        if (newName != null || request.IsFavorite.HasValue || newAssistantId != null)
        {
            _telemetry.ChatUpdated(chatId, newName, request.IsFavorite, newAssistantId);
        }

        return NoContent();
    }

    [HttpDelete("{chatId}")]
    public async Task<ActionResult> DeleteChat(string chatId)
    {
        var userId = GetCurrentUserId();
        var existing = await _databaseService.GetChatByIdAsync(userId, chatId);
        await _chatService.DeleteChatAsync(userId, chatId);
        _telemetry.ChatDeleted(
            chatId,
            existing?.Name,
            existing?.Messages.Count(m => m.Role != AiChatRole.System),
            existing == null ? null : (int)(DateTime.UtcNow - existing.CreatedAt).TotalDays);
        
        await _hubContext.Clients.Group(userId).ChatListUpdated();
        
        return NoContent();
    }
}
