using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.TokenCounting;

namespace ChatUiT.Server.Services.Tools;

/// <summary>
/// One tool the model can call. Provider neutral: adapters read <see cref="Id"/>,
/// <see cref="Description"/> and <see cref="ParametersSchema"/> and nothing else.
///
/// <see cref="Id"/> is also the function name the model sees, so there is one identifier
/// to keep stable. Server tool ids match <c>^[a-z][a-z0-9_]{0,63}$</c> and never start with
/// <c>client_</c>; the registry rejects violations at startup.
/// </summary>
public interface ITool
{
    string Id { get; }

    /// <summary>Shown to people in the assistant editor and the activity panel.</summary>
    string DisplayName { get; }

    /// <summary>Written for the model.</summary>
    string Description { get; }

    /// <summary>Which data may be put into the tool.</summary>
    DataClassification Classification { get; }

    /// <summary>JSON Schema for the arguments. Always an object schema.</summary>
    JsonObject ParametersSchema { get; }

    /// <summary>Ids this tool was stored under before, so existing assistants keep working.</summary>
    IReadOnlyList<string> LegacyIds => [];

    /// <summary>Who may use the tool when no override is stored.</summary>
    ToolAccessPolicy DefaultPolicy { get; }

    /// <summary>Delegated scopes the tool acquires through <see cref="IUserTokenProvider"/>.</summary>
    IReadOnlyList<string> RequiredScopes => [];

    ToolExecution Execution => ToolExecution.Server;

    Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken cancellationToken);
}

/// <summary>
/// A tool with side effects the user must approve first. The executor calls
/// <see cref="PrepareAsync"/> and ends the call with the preview; once the user has approved,
/// the call continues with <see cref="CommitAsync"/>. A null preview continues the call with
/// <see cref="CommitAsync"/> at once, on the call's own arguments. <see cref="ITool.ExecuteAsync"/> is never called.
/// </summary>
public interface IConfirmableTool : ITool
{
    /// <summary>Validates the arguments and builds the preview, or returns null when the call needs no approval. Must have no side effects.</summary>
    Task<ToolPreview?> PrepareAsync(ToolInvocation invocation, CancellationToken cancellationToken);

    /// <summary>Whether every call asks for approval. False for a tool that asks only in some cases.</summary>
    bool AlwaysAsks => true;

    /// <param name="approvedArguments">The arguments the user approved, edited when the preview allowed it.</param>
    Task<ToolResult> CommitAsync(ToolInvocation invocation, JsonElement approvedArguments, CancellationToken cancellationToken);
}

/// <summary>
/// A tool that asks the user one or more questions. The executor calls <see cref="PrepareQuestionsAsync"/>
/// and ends the call with the questions; the user's answers continue it through <see cref="AnswerAsync"/>.
/// <see cref="ITool.ExecuteAsync"/> is never called.
/// </summary>
public interface IQuestionTool : ITool
{
    /// <summary>Validates the arguments and builds the questions. Must have no side effects.</summary>
    Task<IReadOnlyList<UserQuestion>> PrepareQuestionsAsync(ToolInvocation invocation, CancellationToken cancellationToken);

    /// <summary>The result the model gets for the user's answers: one per question, null for a question the user skipped.</summary>
    Task<ToolResult> AnswerAsync(ToolInvocation invocation, IReadOnlyList<UserAnswer?> answers, CancellationToken cancellationToken);
}

/// <summary>
/// A tool that drives its own run and reports through executor events: it may pause for
/// confirmation any number of times and must end with exactly one
/// <see cref="ToolExecutionEvent.Completed"/>. Internal agents use this to surface the
/// pauses of their inner functions under the outer tool call. <see cref="ITool.ExecuteAsync"/>
/// is never called.
/// </summary>
public interface IStreamingTool : ITool
{
    IAsyncEnumerable<ToolExecutionEvent> StreamAsync(ToolInvocation invocation, CancellationToken cancellationToken);
}

/// <summary>
/// What the user sees before approving a confirmable tool. The tool says what kind of action it
/// is and what each field holds; the client owns the layout of each kind.
/// </summary>
public sealed record ToolPreview(
    string Title,
    string? Summary,
    IReadOnlyList<ToolPreviewField> Fields,
    bool AllowEdit = true,
    ToolPreviewKind Kind = ToolPreviewKind.General);

public sealed record ToolPreviewField(string Label, string Value, bool Multiline = false, ToolPreviewFieldRole Role = ToolPreviewFieldRole.None, bool Html = false);

/// <summary>A question for the user, with the answers to choose from. The user may always write their own.</summary>
public sealed record UserQuestion(string Question, IReadOnlyList<UserQuestionOption> Options, bool MultiSelect);

public sealed record UserQuestionOption(string Label, string? Description);

/// <summary>The options the user picked, by label, and what they wrote themselves.</summary>
public sealed record UserAnswer(IReadOnlyList<string> Selected, string? Text);

public sealed record ToolInvocation(string ToolCallId, JsonElement Arguments, ToolExecutionContext Context);

/// <summary>Everything a tool may know about the run it executes in.</summary>
public sealed class ToolExecutionContext
{
    public required string UserId { get; init; }

    /// <summary>Null when the run belongs to no stored chat (the Responses API).</summary>
    public required string? ChatId { get; init; }

    public required string MessageId { get; init; }

    public required UserAccess Access { get; init; }

    public required IUserTokenProvider Tokens { get; init; }

    /// <summary>The signed-in user's display name, when the request boundary knew it.</summary>
    public string? UserDisplayName { get; init; }

    public string? UserPrincipalName { get; init; }

    /// <summary>The model the outer chat runs on. Internal agents fall back to it when no model is configured for them.</summary>
    public LanguageModel? Model { get; init; }

    public ModelEndpoint? Endpoint { get; init; }

    /// <summary>Whether tool calls are checked against the user's tool policies. False for chats on system assistants.</summary>
    public bool EnforceToolAccess { get; init; } = true;

    /// <summary>
    /// The reasoning summary length the outer run asked for, so nested agent runs ask for the same.
    /// Chats leave the default; the Responses API sets it.
    /// </summary>
    public AiProviders.ReasoningSummaryLength ReasoningSummaryLength { get; init; } = AiProviders.ReasoningSummaryLength.Detailed;
}

/// <summary>
/// What a tool returns. <see cref="Content"/> goes to the model; <see cref="Display"/> is
/// what the user sees in the activity panel and defaults to the content.
/// <see cref="LoadedToolIds"/> is set only by <see cref="LoadToolsTool"/>: the tools that
/// become callable from this result on. <see cref="Images"/> go to the model with the content.
/// </summary>
public sealed record ToolResult(string Content, string? Display = null, bool IsError = false, IReadOnlyList<string>? LoadedToolIds = null, IReadOnlyList<ImagePart>? Images = null)
{
    public string DisplayText => Display ?? Content;

    public static ToolResult Ok(object payload, string? display = null)
        => new(JsonSerializer.Serialize(payload, ToolJson.Options), display);

    public static ToolResult Text(string content, string? display = null) => new(content, display);

    public static ToolResult Error(string message) => new(message, message, IsError: true);
}

public static class ToolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
