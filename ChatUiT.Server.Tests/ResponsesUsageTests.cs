using System.Runtime.CompilerServices;
using System.Text.Json;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services.AiProviders;
using ChatUiT.Server.Services.AiProviders.Images;
using ChatUiT.Server.Services.ApiCatalog;
using ChatUiT.Server.Services.ResponsesApi;
using ChatUiT.Server.Services.Tools;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ChatUiT.Server.Tests;

/// <summary>Checks the <c>usage</c> of a Responses API response, from the turns a fake provider reports.</summary>
public class ResponsesUsageTests
{
    [Fact]
    public async Task Completed_response_reports_the_tokens_of_its_turn()
    {
        var response = await RunAsync(
        [
            [new AiStreamEvent.Text("Hi"), new AiStreamEvent.TurnEnded(100, 20, 40, 0, "stop")]
        ]);

        Assert.Equal("completed", response.Status);
        Assert.NotNull(response.Usage);
        Assert.Equal(100, response.Usage.InputTokens);
        Assert.Equal(40, response.Usage.InputTokensDetails.CachedTokens);
        Assert.Equal(20, response.Usage.OutputTokens);
        Assert.Equal(120, response.Usage.TotalTokens);
    }

    [Fact]
    public async Task Usage_sums_every_turn_of_the_response()
    {
        var response = await RunAsync(
        [
            [new AiStreamEvent.ToolCall("call_1", "missing_tool", "{}"), new AiStreamEvent.TurnEnded(100, 10, 0, 0, "tool_calls")],
            [new AiStreamEvent.Text("Done"), new AiStreamEvent.TurnEnded(150, 30, 90, 0, "stop")]
        ]);

        Assert.Equal("completed", response.Status);
        Assert.NotNull(response.Usage);
        Assert.Equal(250, response.Usage.InputTokens);
        Assert.Equal(90, response.Usage.InputTokensDetails.CachedTokens);
        Assert.Equal(40, response.Usage.OutputTokens);
        Assert.Equal(290, response.Usage.TotalTokens);
    }

    [Fact]
    public async Task Usage_is_written_in_the_OpenAI_format()
    {
        var response = await RunAsync(
        [
            [new AiStreamEvent.Text("Hi"), new AiStreamEvent.TurnEnded(100, 20, 40, 0, "stop")]
        ]);

        var usage = JsonSerializer.SerializeToElement(response, ResponsesJson.Options).GetProperty("usage");

        Assert.Equal(100, usage.GetProperty("input_tokens").GetInt64());
        Assert.Equal(40, usage.GetProperty("input_tokens_details").GetProperty("cached_tokens").GetInt64());
        Assert.Equal(20, usage.GetProperty("output_tokens").GetInt64());
        Assert.Equal(120, usage.GetProperty("total_tokens").GetInt64());
    }

    [Fact]
    public async Task Failed_response_has_no_usage()
    {
        var response = await RunAsync(
        [
            [new AiStreamEvent.TurnEnded(100, 20, 0, 0, "stop"), new AiStreamEvent.Text("never")]
        ], fail: true);

        Assert.Equal("failed", response.Status);
        Assert.Null(response.Usage);
    }

    private static async Task<ResponseObject> RunAsync(List<List<AiStreamEvent>> turns, bool fail = false)
    {
        var model = new LanguageModel { Id = "model-row", ModelId = "test-model" };
        var endpoint = new ModelEndpoint { EndpointType = EndpointType.AzureOpenAI };
        var runner = new ResponsesRunner(
            new FakeRegistry(new FakeConversation(turns, fail)),
            new UnusedExecutor(),
            new ItemSealer(new EphemeralDataProtectionProvider()),
            NullLogger<ResponsesRunner>.Instance);

        var request = new MappedRequest
        {
            History = [new AiInputItem.Message(new ChatMessage { Role = AiChatRole.User, Content = "Hello" })],
            Resumes = [],
            RoundsSinceUserMessage = 0,
            ClientTools = [],
            ServerTools = [],
            MaxRounds = null,
            SystemPrompt = string.Empty,
            Parameters = new ResolvedChatParameters()
        };
        var context = new ToolExecutionContext
        {
            UserId = "user",
            ChatId = null,
            MessageId = "message",
            Access = ToolSessionInput.Anonymous.Access,
            Tokens = ToolSessionInput.Anonymous.Tokens
        };
        var writer = new ResponsesEventWriter(new ResponseObject { Id = "resp_test", Model = "test-model" }, null);

        await runner.RunAsync(new ApiTarget("test-model", DateTime.UtcNow, model, endpoint, null), request, context, writer, CancellationToken.None);
        return writer.Response;
    }

    private sealed class FakeConversation(List<List<AiStreamEvent>> turns, bool fail) : IAiConversation
    {
        private int _turn;

        public async IAsyncEnumerable<AiStreamEvent> StreamTurnAsync(bool allowToolCalls = true, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var streamEvent in turns[_turn++])
            {
                await Task.Yield();
                yield return streamEvent;
                if (fail && streamEvent is AiStreamEvent.TurnEnded)
                {
                    throw new InvalidOperationException("The provider failed.");
                }
            }
        }

        public void AppendToolResults(IReadOnlyList<AiToolResult> results)
        {
        }
    }

    private sealed class FakeRegistry(IAiConversation conversation) : IAiProviderRegistry, IAiProvider
    {
        public EndpointType EndpointType => EndpointType.AzureOpenAI;

        public IAiProvider For(EndpointType endpointType) => this;

        public bool Supports(EndpointType endpointType) => true;

        public IAiConversation StartConversation(AiRequest request) => conversation;

        public Task<string> GenerateChatNameAsync(AiRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<ImageStreamEvent> GenerateImagesAsync(ImageRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class UnusedExecutor : IToolExecutor
    {
        public IAsyncEnumerable<ToolExecutionEvent> ExecuteAsync(ITool tool, AiStreamEvent.ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<ToolExecutionEvent> ResumeAsync(ITool tool, AiStreamEvent.ToolCall call, ToolExecutionContext context, ResumeInput input, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
