using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using ChatUiT.Server.Controllers;
using ChatUiT.Server.Errors;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services;
using ChatUiT.Server.Services.Canvas;
using ChatUiT.Server.Services.Canvas.Functions;
using ChatUiT.Server.Services.Files;
using ChatUiT.Server.Services.Tools;
using ChatUiT.Server.Telemetry;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace ChatUiT.Server.Tests;

public class CanvasTests
{
    private const string BaseUrl = "https://canvas.example.edu";
    private const string Alice = "alice@uit.no";
    private const string Bob = "bob@uit.no";

    private readonly FakeHttp _http = new();
    private readonly CanvasDatabase _database = new();
    private readonly CanvasStateProtector _state = new(new EphemeralDataProtectionProvider());
    private readonly CanvasClient _canvas;

    public CanvasTests()
    {
        _canvas = new CanvasClient(_http, new FakeSettings(), _database.Service, TimeProvider.System);
    }

    // ---- state ----

    [Fact]
    public void A_signed_state_opens_with_the_user_and_redirect_uri()
    {
        var state = _state.Protect(Alice, "https://localhost:54979/api/canvas/callback");

        Assert.Equal(new CanvasSignInState(Alice, "https://localhost:54979/api/canvas/callback"), _state.Unprotect(state));
    }

    [Fact]
    public void An_altered_state_does_not_open()
    {
        var state = _state.Protect(Alice, "https://localhost:54979/api/canvas/callback");

        Assert.Null(_state.Unprotect(state[..^2] + (state[^2] == 'A' ? "BB" : "AA")));
        Assert.Null(_state.Unprotect("not a state"));
        Assert.Null(_state.Unprotect(null));
    }

    [Fact]
    public void An_expired_state_does_not_open()
    {
        var state = _state.Protect(Alice, "https://localhost:54979/api/canvas/callback", DateTimeOffset.UtcNow.AddSeconds(-1));

        Assert.Null(_state.Unprotect(state));
    }

    [Fact]
    public void A_state_signed_with_another_key_ring_does_not_open()
    {
        var other = new CanvasStateProtector(new EphemeralDataProtectionProvider());

        Assert.Null(_state.Unprotect(other.Protect(Alice, "https://localhost:54979/api/canvas/callback")));
    }

    // ---- complete ----

    [Fact]
    public async Task Complete_rejects_a_user_who_did_not_start_the_sign_in()
    {
        var state = _state.Protect(Alice, "https://localhost:54979/api/canvas/callback");
        var controller = Controller(Bob);

        var result = await controller.Complete(new CanvasCompleteRequestDto { Code = "code", State = state }, default);

        Assert.Equal(ErrorCodes.CanvasStateInvalid.Code, ErrorCodeOf(result.Result));
        Assert.Empty(_http.Requests);
        Assert.Empty(_database.Connections);
    }

    [Fact]
    public async Task Complete_rejects_an_expired_state()
    {
        var state = _state.Protect(Alice, "https://localhost:54979/api/canvas/callback", DateTimeOffset.UtcNow.AddSeconds(-1));

        var result = await Controller(Alice).Complete(new CanvasCompleteRequestDto { Code = "code", State = state }, default);

        Assert.Equal(ErrorCodes.CanvasStateInvalid.Code, ErrorCodeOf(result.Result));
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task Complete_exchanges_the_code_with_the_redirect_uri_from_the_state_and_stores_the_sign_in()
    {
        _http.Respond(request => Json("""{"access_token":"access-1","refresh_token":"refresh-1","expires_in":3600,"user":{"id":42,"name":"Alice"}}"""));
        var state = _state.Protect(Alice, "https://localhost:54980/api/canvas/callback");

        var result = await Controller(Alice).Complete(new CanvasCompleteRequestDto { Code = "the-code", State = state }, default);

        Assert.IsType<OkObjectResult>(result.Result);
        var form = _http.Bodies[0];
        Assert.Contains("grant_type=authorization_code", form);
        Assert.Contains("code=the-code", form);
        Assert.Contains("redirect_uri=https%3A%2F%2Flocalhost%3A54980%2Fapi%2Fcanvas%2Fcallback", form);
        var stored = _database.Connections[Alice];
        Assert.Equal(("42", "Alice", "refresh-1"), (stored.CanvasUserId, stored.CanvasUserName, stored.RefreshToken));
    }

    [Fact]
    public void Authorize_url_asks_for_every_scope()
    {
        var url = CanvasClient.AuthorizeUrl(new CanvasConfig(BaseUrl, "client", "secret"), "https://localhost:54979/api/canvas/callback", "s");

        Assert.StartsWith($"{BaseUrl}/login/oauth2/auth?client_id=client&response_type=code&redirect_uri=", url);
        Assert.Contains("scope=" + Uri.EscapeDataString(string.Join(' ', CanvasScopes.All)), url);
        Assert.Equal(14, CanvasScopes.All.Count);
    }

    // ---- tokens ----

    [Fact]
    public async Task The_access_token_is_renewed_with_the_stored_refresh_token_and_kept_in_memory()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"fresh","expires_in":3600}"""));
        _http.Respond(request => Json("""[{"id":1}]"""));
        _http.Respond(request => Json("""[{"id":2}]"""));

        await _canvas.GetAsync(Alice, "/api/v1/courses", default);
        await _canvas.GetAsync(Alice, "/api/v1/courses", default);

        Assert.Equal($"{BaseUrl}/login/oauth2/token", _http.Requests[0].RequestUri!.ToString());
        Assert.Contains("grant_type=refresh_token", _http.Bodies[0]);
        Assert.Contains("refresh_token=stored-refresh", _http.Bodies[0]);
        Assert.Equal(3, _http.Requests.Count);
        Assert.All(_http.Requests.Skip(1), request => Assert.Equal("Bearer fresh", request.Headers.Authorization!.ToString()));
    }

    [Fact]
    public async Task Without_a_stored_sign_in_the_user_is_not_connected()
    {
        await Assert.ThrowsAsync<CanvasNotConnectedException>(() => _canvas.GetAsync(Alice, "/api/v1/courses", default));
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task A_refused_refresh_token_signs_the_user_out()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"error":"invalid_grant","error_description":"refresh_token not found"}""", HttpStatusCode.BadRequest));

        await Assert.ThrowsAsync<CanvasNotConnectedException>(() => _canvas.GetAsync(Alice, "/api/v1/courses", default));
        Assert.Empty(_database.Connections);
    }

    // ---- 401 and 403 ----

    [Fact]
    public async Task A_401_with_the_canvas_realm_renews_the_token_and_sends_again()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => InvalidToken());
        _http.Respond(request => Json("""{"access_token":"second","expires_in":3600}"""));
        _http.Respond(request => Json("""{"id":1}"""));

        var course = await _canvas.GetAsync(Alice, "/api/v1/courses/1", default);

        Assert.Equal(1, course.GetProperty("id").GetInt32());
        Assert.Equal("Bearer second", _http.Requests[3].Headers.Authorization!.ToString());
        Assert.Single(_database.Connections);
    }

    [Fact]
    public async Task A_401_with_the_canvas_realm_signs_the_user_out_when_renewal_is_refused()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => InvalidToken());
        _http.Respond(request => Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest));

        await Assert.ThrowsAsync<CanvasNotConnectedException>(() => _canvas.GetAsync(Alice, "/api/v1/courses/1", default));
        Assert.Empty(_database.Connections);
    }

    [Fact]
    public async Task A_401_without_the_header_is_a_missing_scope_and_keeps_the_sign_in()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => Json("""{"status":"unauthorized","errors":[{"message":"user not authorized to perform that action"}]}""", HttpStatusCode.Unauthorized));

        var error = await Assert.ThrowsAsync<CanvasRequestException>(() => _canvas.GetAsync(Alice, "/api/v1/courses/1", default));

        Assert.Equal(HttpStatusCode.Unauthorized, error.Status);
        Assert.Equal(2, _http.Requests.Count);
        Assert.Single(_database.Connections);
    }

    [Fact]
    public async Task A_403_is_no_access()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => Json("""{"errors":[{"message":"user not authorized"}]}""", HttpStatusCode.Forbidden));

        await Assert.ThrowsAsync<CanvasAccessDeniedException>(() => _canvas.GetAsync(Alice, "/api/v1/courses/1", default));
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task A_403_with_rate_limit_exceeded_is_sent_again()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => RateLimited());
        _http.Respond(request => RateLimited());
        _http.Respond(request => Json("""{"id":1}"""));

        var course = await _canvas.GetAsync(Alice, "/api/v1/courses/1", default);

        Assert.Equal(1, course.GetProperty("id").GetInt32());
        Assert.Equal(4, _http.Requests.Count);
    }

    [Fact]
    public async Task A_429_is_sent_again()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => WithRetryAfterZero(new HttpResponseMessage(HttpStatusCode.TooManyRequests)));
        _http.Respond(request => Json("""{"id":1}"""));

        await _canvas.GetAsync(Alice, "/api/v1/courses/1", default);

        Assert.Equal(3, _http.Requests.Count);
    }

    // ---- paging ----

    [Fact]
    public async Task Lists_are_read_100_per_page_following_next_links_on_the_canvas_host()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => WithLink(Json("""[{"id":1},{"id":2}]"""), $"<{BaseUrl}/api/v1/courses?page=2&per_page=100>; rel=\"next\", <{BaseUrl}/api/v1/courses?page=1&per_page=100>; rel=\"first\""));
        _http.Respond(request => WithLink(Json("""[{"id":3}]"""), "<https://evil.example.com/api/v1/courses?page=3>; rel=\"next\""));

        var items = await _canvas.GetAllAsync(Alice, "/api/v1/courses?enrollment_state=active", default);

        Assert.Equal([1, 2, 3], items.Select(item => item.GetProperty("id").GetInt32()));
        Assert.Equal($"{BaseUrl}/api/v1/courses?enrollment_state=active&per_page=100", _http.Requests[1].RequestUri!.ToString());
        Assert.Equal($"{BaseUrl}/api/v1/courses?page=2&per_page=100", _http.Requests[2].RequestUri!.ToString());
        Assert.Equal(3, _http.Requests.Count);
    }

    // ---- canvas_list_assignments status ----

    [Theory]
    [InlineData("""{"due_at":"2026-12-01T10:00:00Z"}""", """{"workflow_state":"unsubmitted","missing":false,"late":false,"submitted_at":null}""", new[] { "upcoming" })]
    [InlineData("""{"due_at":"2026-11-01T10:00:00Z"}""", """{"workflow_state":"unsubmitted","missing":true,"late":false,"submitted_at":null}""", new[] { "missing" })]
    [InlineData("""{"due_at":"2026-11-01T10:00:00Z"}""", """{"workflow_state":"submitted","missing":false,"late":true,"submitted_at":"2026-11-02T10:00:00Z"}""", new[] { "submitted", "late" })]
    [InlineData("""{"due_at":"2026-12-01T10:00:00Z"}""", """{"workflow_state":"graded","missing":false,"late":false,"submitted_at":"2026-11-20T10:00:00Z"}""", new[] { "submitted", "graded" })]
    [InlineData("""{"due_at":null}""", """{"workflow_state":"unsubmitted","missing":false,"late":false,"submitted_at":null}""", new string[0])]
    public void Assignment_statuses_come_from_the_submission(string assignment, string submission, string[] expected)
    {
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

        var statuses = ListAssignmentsFunction.Statuses(JsonDocument.Parse(assignment).RootElement, JsonDocument.Parse(submission).RootElement, now);

        Assert.Equal(expected, statuses);
    }

    [Fact]
    public async Task List_assignments_filters_on_status()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => Json("""
            [
              {"id":1,"name":"Done","due_at":"2020-01-01T00:00:00Z","submission":{"workflow_state":"graded","submitted_at":"2019-12-31T00:00:00Z"}},
              {"id":2,"name":"Forgot","due_at":"2020-01-01T00:00:00Z","submission":{"workflow_state":"unsubmitted","missing":true}},
              {"id":3,"name":"Next","due_at":"2999-01-01T00:00:00Z","submission":{"workflow_state":"unsubmitted"}}
            ]
            """));

        var result = await Execute(new ListAssignmentsFunction(_canvas, TimeProvider.System), """{"course_id":"7","status":"missing"}""", chatId: "chat");

        Assert.False(result.IsError, result.Content);
        var names = JsonDocument.Parse(result.Content).RootElement.GetProperty("assignments").EnumerateArray().Select(a => a.GetProperty("name").GetString());
        Assert.Equal(["Forgot"], names);
        Assert.Equal($"{BaseUrl}/api/v1/courses/7/assignments?include[]=submission&per_page=100", _http.Requests[1].RequestUri!.OriginalString);
    }

    // ---- sign-in as a confirmation ----

    [Fact]
    public async Task In_a_chat_a_call_without_a_sign_in_waits_for_the_canvas_sign_in()
    {
        var events = await RunAsync(new ListCoursesFunction(_canvas), "{}", chatId: "chat");

        var deferred = Assert.IsType<ToolExecutionEvent.Deferred>(Assert.Single(events));
        var confirmation = Assert.IsType<DeferredStep.Confirmation>(deferred.Step);
        Assert.Equal(ToolPreviewKind.CanvasSignIn, confirmation.Preview.Kind);
        Assert.False(confirmation.Preview.AllowEdit);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task A_call_from_a_signed_in_student_runs_at_once()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => Json("""[{"id":1,"name":"Math","course_code":"MAT-1001","term":{"name":"Høst 2026"}}]"""));

        var events = await RunAsync(new ListCoursesFunction(_canvas), "{}", chatId: "chat");

        var completed = Assert.IsType<ToolExecutionEvent.Completed>(Assert.Single(events));
        Assert.Equal(ToolCallStatus.Completed, completed.Status);
        Assert.Contains("MAT-1001", completed.Result.Content);
    }

    [Fact]
    public async Task After_the_sign_in_the_approved_call_runs()
    {
        var tool = new ListCoursesFunction(_canvas);
        Assert.IsType<ToolExecutionEvent.Deferred>(Assert.Single(await RunAsync(tool, "{}", chatId: "chat")));
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => Json("""[{"id":1,"name":"Math","course_code":"MAT-1001"}]"""));

        var events = await ResumeAsync(tool, "{}", new ResumeInput.Commit(JsonDocument.Parse("{}").RootElement));

        var completed = Assert.IsType<ToolExecutionEvent.Completed>(events.Last());
        Assert.Equal(ToolCallStatus.Completed, completed.Status);
        Assert.Contains("MAT-1001", completed.Result.Content);
    }

    [Fact]
    public async Task Closing_the_sign_in_rejects_the_call()
    {
        var events = await ResumeAsync(new ListCoursesFunction(_canvas), "{}", new ResumeInput.Declined());

        var completed = Assert.IsType<ToolExecutionEvent.Completed>(Assert.Single(events));
        Assert.Equal(ToolCallStatus.Rejected, completed.Status);
        Assert.Equal(ToolExecutor.DeclinedText, completed.Result.Content);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task Without_a_chat_a_call_without_a_sign_in_tells_the_model_to_sign_in_through_chatuit_on_the_web()
    {
        var events = await RunAsync(new ListCoursesFunction(_canvas), "{}", chatId: null);

        var completed = Assert.IsType<ToolExecutionEvent.Completed>(Assert.Single(events));
        Assert.Equal(ToolCallStatus.Error, completed.Status);
        Assert.Equal(CanvasFunction<ListCoursesArgs>.NotConnectedWithoutChat, completed.Result.Content);
    }

    [Fact]
    public async Task An_approved_call_without_a_sign_in_does_not_tell_the_user_to_ask_again()
    {
        var events = await ResumeAsync(new ListCoursesFunction(_canvas), "{}", new ResumeInput.Commit(JsonDocument.Parse("{}").RootElement));

        var completed = Assert.IsType<ToolExecutionEvent.Completed>(events.Last());
        Assert.Equal(CanvasFunction<ListCoursesArgs>.NotConnectedInChat, completed.Result.Content);
        Assert.DoesNotContain("ask again", completed.Result.Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_canvas_toolbox_is_not_shown_as_asking_before_every_call()
    {
        var toolbox = new Toolbox { Id = "canvas", DisplayName = "Canvas", Description = "d", Tools = [new ListCoursesFunction(_canvas)] };

        Assert.False(ToolMapping.ToDto(toolbox, []).RequiresConfirmation);
    }

    // ---- files ----

    [Theory]
    [InlineData("https://canvas.example.edu/files/5/download?download_frd=1&verifier=abc", true)]
    [InlineData("https://canvas.example.edu/files/5/download?download_frd=1", false)]
    [InlineData("https://canvas.example.edu/files/5/download?verifier=", false)]
    [InlineData("https://other.example.com/files/5/download?verifier=abc", false)]
    [InlineData("http://canvas.example.edu/files/5/download?verifier=abc", false)]
    [InlineData(null, false)]
    public void Only_https_canvas_file_addresses_with_a_verifier_are_downloaded(string? url, bool expected)
    {
        Assert.Equal(expected, CanvasClient.IsVerifiedFileUrl(url, new Uri(BaseUrl), out _));
    }

    [Fact]
    public async Task A_file_whose_address_has_no_verifier_cannot_be_read()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => Json($$"""{"id":5,"display_name":"notes.pdf","content-type":"application/pdf","size":1000,"url":"{{BaseUrl}}/files/5/download?download_frd=1"}"""));

        var result = await Execute(new ReadContentFunction(_canvas, new FileConversionService()), """{"course_id":"7","type":"file","id":"5"}""", chatId: "chat");

        Assert.False(result.IsError, result.Content);
        Assert.Equal(ReadContentFunction.FileUnreadable, JsonDocument.Parse(result.Content).RootElement.GetProperty("note").GetString());
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task A_file_with_a_verifier_is_downloaded_without_a_token_and_converted()
    {
        Connect(Alice);
        _http.Respond(request => Json("""{"access_token":"first","expires_in":3600}"""));
        _http.Respond(request => Json($$"""{"id":5,"display_name":"notes.txt","content-type":"text/plain","size":5,"url":"{{BaseUrl}}/files/5/download?download_frd=1&verifier=abc"}"""));
        _http.Respond(request => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("hello", Encoding.UTF8, "text/plain") });

        var result = await Execute(new ReadContentFunction(_canvas, new FileConversionService()), """{"course_id":"7","type":"file","id":"5"}""", chatId: "chat");

        Assert.Equal("hello", JsonDocument.Parse(result.Content).RootElement.GetProperty("content").GetString());
        Assert.Null(_http.Requests[2].Headers.Authorization);
    }

    // ---- page ranges ----

    [Fact]
    public async Task A_pdf_page_range_converts_only_those_pages()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (var number = 1; number <= 4; number++)
        {
            builder.AddPage(595, 842).AddText($"Page {number}", 12, new PdfPoint(50, 780), font);
        }

        var parts = (await new FileConversionService().ConvertAsync(FileKind.Pdf, new MemoryStream(builder.Build()), default, new PageRange(2, 3))).Parts;

        Assert.Equal([new ConvertedText("Page 2\n\nPage 3\n\n")], parts);
    }

    [Fact]
    public async Task A_pdf_page_range_past_the_end_stops_at_the_last_page()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(595, 842).AddText("Page 1", 12, new PdfPoint(50, 780), font);
        builder.AddPage(595, 842).AddText("Page 2", 12, new PdfPoint(50, 780), font);

        var parts = (await new FileConversionService().ConvertAsync(FileKind.Pdf, new MemoryStream(builder.Build()), default, new PageRange(2, 9))).Parts;

        Assert.Equal([new ConvertedText("Page 2\n\n")], parts);
    }

    [Fact]
    public async Task A_pptx_slide_range_converts_only_those_slides()
    {
        var parts = (await new FileConversionService().ConvertAsync(FileKind.Pptx, new MemoryStream(Pptx("One", "Two", "Three")), default, new PageRange(2, 2))).Parts;

        Assert.Equal([new ConvertedText("Two\n\n")], parts);
    }

    [Fact]
    public async Task Without_a_range_every_pptx_slide_is_converted()
    {
        var parts = (await new FileConversionService().ConvertAsync(FileKind.Pptx, new MemoryStream(Pptx("One", "Two")), default)).Parts;

        Assert.Equal([new ConvertedText("One\n\nTwo\n\n")], parts);
    }

    [Theory]
    [InlineData("3", 3, 3)]
    [InlineData("2-7", 2, 7)]
    [InlineData(" 2 - 7 ", 2, 7)]
    public void Page_ranges_parse(string text, int first, int last)
    {
        Assert.Equal(new PageRange(first, last), PageRange.Parse(text));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("7-2")]
    [InlineData("a")]
    [InlineData("1-2-3")]
    [InlineData("-3")]
    [InlineData("")]
    public void Invalid_page_ranges_do_not_parse(string text)
    {
        Assert.Null(PageRange.Parse(text));
    }

    // ---- helpers ----

    private void Connect(string userId) => _database.Connections[userId] = new CanvasConnection
    {
        UserId = userId,
        CanvasUserId = "42",
        CanvasUserName = "Alice",
        RefreshToken = "stored-refresh",
        ConnectedAt = DateTime.UtcNow
    };

    private CanvasController Controller(string userId)
    {
        var controller = new CanvasController(_canvas, _state, _database.Service, new UserService(new AppTelemetry(NullLogger<AppTelemetry>.Instance)));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Upn, userId)], "test"))
            }
        };
        return controller;
    }

    private static string? ErrorCodeOf(IActionResult? result)
    {
        var body = Assert.IsAssignableFrom<ObjectResult>(result).Value;
        return body switch
        {
            IDictionary<string, object?> dictionary => dictionary["errorCode"] as string,
            _ => JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web).GetProperty("errorCode").GetString()
        };
    }

    private static async Task<ToolResult> Execute(ITool tool, string arguments, string? chatId)
    {
        using var document = JsonDocument.Parse(arguments);
        var context = new ToolExecutionContext
        {
            UserId = Alice,
            ChatId = chatId,
            MessageId = "message",
            Access = UserAccess.None,
            Tokens = NoUserTokenProvider.Instance
        };
        return await tool.ExecuteAsync(new ToolInvocation("call", document.RootElement, context), default);
    }

    private static ToolExecutor Executor() => new(
        DispatchProxy.Create<IToolAccessService, ThrowingProxy>(),
        Microsoft.Extensions.Options.Options.Create(new ToolOptions()),
        new EmptyToolboxRegistry(),
        new AppTelemetry(NullLogger<AppTelemetry>.Instance));

    private static ToolExecutionContext Context(string? chatId) => new()
    {
        UserId = Alice,
        ChatId = chatId,
        MessageId = "message",
        Access = UserAccess.None,
        Tokens = NoUserTokenProvider.Instance,
        EnforceToolAccess = false
    };

    private static async Task<List<ToolExecutionEvent>> RunAsync(ITool tool, string arguments, string? chatId)
    {
        var events = new List<ToolExecutionEvent>();
        await foreach (var evt in Executor().ExecuteAsync(tool, new ChatUiT.Server.Services.AiProviders.AiStreamEvent.ToolCall("call", tool.Id, arguments), Context(chatId), default))
        {
            events.Add(evt);
        }

        return events;
    }

    private static async Task<List<ToolExecutionEvent>> ResumeAsync(ITool tool, string arguments, ResumeInput input)
    {
        var events = new List<ToolExecutionEvent>();
        await foreach (var evt in Executor().ResumeAsync(tool, new ChatUiT.Server.Services.AiProviders.AiStreamEvent.ToolCall("call", tool.Id, arguments), Context("chat"), input, default))
        {
            events.Add(evt);
        }

        return events;
    }

    public class ThrowingProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => throw new NotSupportedException(method?.Name);
    }

    private sealed class EmptyToolboxRegistry : IToolboxRegistry
    {
        public IReadOnlyList<IToolbox> Toolboxes => [];
        public IReadOnlyList<IToolbox> All => [];
        public IToolbox? Find(string id) => null;
        public IToolbox? ParentOf(string id) => null;
        public IReadOnlyList<string> Invalid(IEnumerable<string> selectedIds) => [];
        public IReadOnlyList<ResolvedToolbox> Resolve(IEnumerable<string> selectedIds) => [];
        public IReadOnlyList<IToolbox> Containing(string toolId) => [];
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage InvalidToken()
    {
        var response = Json("""{"errors":[{"message":"Invalid access token."}]}""", HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ParseAdd("Bearer realm=\"canvas-lms\"");
        return response;
    }

    private static HttpResponseMessage RateLimited()
        => WithRetryAfterZero(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("403 Forbidden (Rate Limit Exceeded)\n") });

    private static HttpResponseMessage WithRetryAfterZero(HttpResponseMessage response)
    {
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
        return response;
    }

    private static HttpResponseMessage WithLink(HttpResponseMessage response, string link)
    {
        response.Headers.TryAddWithoutValidation("Link", link);
        return response;
    }

    private static byte[] Pptx(params string[] slideTexts)
    {
        var stream = new MemoryStream();
        using (var document = PresentationDocument.Create(stream, PresentationDocumentType.Presentation))
        {
            var presentation = document.AddPresentationPart();
            presentation.Presentation = new P.Presentation();
            for (var index = 0; index < slideTexts.Length; index++)
            {
                var slide = presentation.AddNewPart<SlidePart>($"rId{index + 1}");
                slide.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(
                    new P.Shape(new P.TextBody(new A.BodyProperties(), new A.Paragraph(new A.Run(new A.Text(slideTexts[index]))))))));
            }
        }

        return stream.ToArray();
    }

    /// <summary>Answers requests in order with the queued responses and records each request and its body.</summary>
    private sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        public void Respond(Func<HttpRequestMessage, HttpResponseMessage> response) => _responses.Enqueue(response);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException($"No response queued for {request.RequestUri}.");
            }

            var response = _responses.Dequeue()(request);
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed class FakeSettings : ISettingsService
    {
        private readonly AppSettings _settings = new() { CanvasBaseUrl = BaseUrl, CanvasClientId = "client", CanvasClientSecret = "secret" };

        public Task<AppSettings> GetAppSettingsAsync() => Task.FromResult(_settings);

        public Task<AppSettings> GetEffectiveAppSettingsAsync() => Task.FromResult(_settings);

        public Task UpdateAppSettingsAsync(AppSettings settings) => throw new NotSupportedException();
    }

    /// <summary>An <see cref="IDatabaseService"/> that holds Canvas sign-ins in memory. Every other method throws.</summary>
    private sealed class CanvasDatabase
    {
        public Dictionary<string, CanvasConnection> Connections { get; } = [];

        public IDatabaseService Service { get; }

        public CanvasDatabase()
        {
            Service = DispatchProxy.Create<IDatabaseService, Proxy>();
            ((Proxy)Service).Owner = this;
        }

        public class Proxy : DispatchProxy
        {
            public CanvasDatabase Owner { get; set; } = null!;

            protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
            {
                nameof(IDatabaseService.GetCanvasConnectionAsync) => Task.FromResult(Owner.Connections.GetValueOrDefault((string)args![0]!)),
                nameof(IDatabaseService.SaveCanvasConnectionAsync) => Save((CanvasConnection)args![0]!),
                nameof(IDatabaseService.DeleteCanvasConnectionAsync) => Task.FromResult(Owner.Connections.Remove((string)args![0]!)),
                _ => throw new NotSupportedException(method.Name)
            };

            private Task Save(CanvasConnection connection)
            {
                Owner.Connections[connection.UserId] = connection;
                return Task.CompletedTask;
            }
        }
    }
}
