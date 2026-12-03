using System.Security.Claims;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.AiProviders;
using ChatUiT.Server.Services.Tools;

namespace ChatUiT.Server.Services;

public interface IChatService
{    
    // Chat Management
    Task<List<ChatHeader>> GetChatListAsync(string userId);
    /// <summary>The chat without its messages.</summary>
    Task<ChatHeader?> GetChatHeaderAsync(string userId, string chatId);
    /// <summary>Messages that wait for their files (status New) are left out.</summary>
    Task<Chat?> GetChatByIdAsync(string userId, string chatId, bool includeFileContent = true);
    /// <summary>A file on a message of the chat, with its content.</summary>
    Task<ChatFile?> GetChatFileAsync(string userId, string chatId, string fileId);
    Task<Chat> CreateChatAsync(string userId, string assistantId, bool redEnabled = false);
    Task UpdateChatAsync(string userId, string chatId, string? newTitle, string? newAssistantId = null);
    Task SetChatFavoriteAsync(string userId, string chatId, bool isFavorite);
    /// <summary>Allows red data in the chat, and switches it to <paramref name="assistantId"/> when given.</summary>
    Task EnableRedAsync(string userId, string chatId, string? assistantId);
    Task DeleteChatAsync(string userId, string chatId);
    /// <summary>Deletes every chat of the user with its files. Returns the number of chats deleted.</summary>
    Task<int> DeleteAllChatsAsync(string userId);
    /// <summary>Deletes the user's chats, other than favourites, last updated before <paramref name="cutoff"/>, with their files. Returns the number of chats deleted.</summary>
    Task<int> DeleteChatsNotUpdatedSinceAsync(string userId, DateTime cutoff);
    
    // Message Operations
    Task SendMessageAsync(string userId, string chatId, ChatMessage message, PromptUserContext promptUser);
    Task SendMessageAsync(string userId, string chatId, ChatMessage message, string? assistantId, PromptUserContext promptUser);
    Task SendStreamingMessageAsync(string userId, string chatId, ChatMessage message, PromptUserContext promptUser);
    Task SendStreamingMessageAsync(string userId, string chatId, ChatMessage message, string assistantId, PromptUserContext promptUser);
    /// <param name="answers">Answers the user gave to calls a message waits on before writing this message instead.</param>
    Task SendStreamingMessageAsync(string userId, string chatId, ChatMessage message, string? assistantId, PromptUserContext promptUser, ToolSessionInput tools, IReadOnlyList<PendingAnswerDto>? answers = null);
    /// <summary>Stores a user message that waits for its files (status New). No reply is started. Null when the chat does not exist.</summary>
    Task<ChatMessage?> CreateNewMessageAsync(string userId, string chatId, string content);
    /// <summary>Sends a message that waited for its files and starts the reply. False when the chat has no such message.</summary>
    /// <param name="answers">Answers the user gave to calls a message waits on before writing this message instead.</param>
    Task<bool> SendNewMessageAsync(string userId, string chatId, string messageId, string? assistantId, PromptUserContext promptUser, ToolSessionInput tools, IReadOnlyList<PendingAnswerDto>? answers = null);
    /// <summary>Deletes a message that waits for its files, with the files uploaded to it. False when the chat has no such message.</summary>
    Task<bool> DeleteNewMessageAsync(string userId, string chatId, string messageId);
    Task AddMessageAsync(string userId, string chatId, ChatMessage message);
    /// <summary>Deletes the message with its files.</summary>
    Task DeleteMessageAsync(string userId, string chatId, string messageId);

    /// <summary>
    /// Answers again. For a user message the later messages are deleted. For an assistant message it
    /// and the later messages are deleted, and the user message before it is answered.
    /// </summary>
    Task<MessageActionOutcome> RetryAsync(string userId, string chatId, string messageId, string? assistantId, PromptUserContext promptUser, ToolSessionInput tools);

    /// <summary>
    /// Changes the text and files of a user message, deletes the files it no longer has and the later
    /// messages, and answers it again. <paramref name="fileIds"/> are the files it gets, in order: its
    /// own and those uploaded to <paramref name="uploadMessageId"/>, a message with status New that is deleted.
    /// </summary>
    Task<MessageActionOutcome> EditAsync(string userId, string chatId, string messageId, string content, IReadOnlyList<string> fileIds, string? uploadMessageId, string? assistantId, PromptUserContext promptUser, ToolSessionInput tools);

    /// <summary>
    /// A new chat with a copy of the messages up to and including the message, with their files. It is
    /// red when the chat is red, and is named by <see cref="ChatService.BranchName"/>.
    /// </summary>
    Task<(MessageActionOutcome Outcome, string? ChatId)> BranchAsync(string userId, string chatId, string messageId);

    /// <summary>
    /// Stops a running generation. A new message is undone (Undone true); a message that continued
    /// after waiting keeps what it had. A message that waits on the user is closed: its calls are left
    /// not answered and it keeps what it had. Cancelled is false when no generation was running and the
    /// message did not wait.
    /// </summary>
    Task<(bool Cancelled, bool Undone)> CancelGenerationAsync(string userId, string chatId, string messageId);

    /// <summary>
    /// Answers a tool call a message waits on. The last answer the message waits for continues
    /// the message in the background. Accepted is false when nothing waits under that id.
    /// </summary>
    Task<ToolCallResponseResultDto> RespondToToolCallAsync(string userId, string chatId, string messageId, string toolCallId, ToolCallResponseDto response, PromptUserContext promptUser, ToolSessionInput tools);

    // AI Response
    // The answer is not stored and no tools are offered. A chat response runs on the chat's assistant
    // without user details, with the chat's messages as history.
    /// <summary>The answer to the chat's messages followed by <paramref name="userMessage"/>.</summary>
    Task<string> GetResponseAsync(string userId, string chatId, ChatMessage userMessage);
    /// <summary>The answer to the chat's messages.</summary>
    Task<string> GetResponseAsync(string userId, string chatId);

    // AI Response without chat
    /// <summary>The answer to <paramref name="messages"/> on the model and system prompt of <paramref name="settings"/>.</summary>
    Task<string> GetResponseAsync(string userId, ChatSettings settings, List<ChatMessage> messages);

    // Streaming AI Response
    // The text parts of the answer, which concatenate to the full answer.
    IAsyncEnumerable<string> GetStreamingResponseAsync(string userId, string chatId, ChatMessage userMessage);
    IAsyncEnumerable<string> GetStreamingResponseAsync(string userId, string chatId);

    // Streaming AI Response without chat
    IAsyncEnumerable<string> GetStreamingResponseAsync(string userId, ChatSettings settings, List<ChatMessage> messages);
}

/// <summary>How a retry, edit or branch of a message went.</summary>
public enum MessageActionOutcome
{
    Done,
    ChatNotFound,
    MessageNotFound,
    ChatIsGenerating,
    MessageNotEditable,
    MessageCannotBeRetried,
    FileNotFound,
    UploadMessageNotWaiting
}
