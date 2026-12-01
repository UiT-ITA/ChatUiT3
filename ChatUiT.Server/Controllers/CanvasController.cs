using ChatUiT.Server.Errors;
using ChatUiT.Server.Services;
using ChatUiT.Server.Services.Canvas;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ChatUiT.Server.Controllers;

/// <summary>
/// The student's Canvas sign-in. The client asks for the sign-in address and opens it in a
/// window. Canvas sends that window to <c>callback</c>, which hands the code to the tab that
/// opened it. The tab sends the code to <c>complete</c>, which checks that the signed-in user
/// started the sign-in and stores it.
/// </summary>
[ApiController]
[Route("api/canvas")]
[Authorize]
public class CanvasController : ControllerBase
{
    public const string CallbackPath = "/api/canvas/callback";

    private const int MaxCodeLength = 4096;
    private const int MaxStateLength = 4096;

    private readonly CanvasClient _canvas;
    private readonly CanvasStateProtector _state;
    private readonly IDatabaseService _database;
    private readonly UserService _userService;

    public CanvasController(CanvasClient canvas, CanvasStateProtector state, IDatabaseService database, UserService userService)
    {
        _canvas = canvas;
        _state = state;
        _database = database;
        _userService = userService;
    }

    /// <summary>The address that starts the sign-in. The redirect URI is the client's own address plus the callback path.</summary>
    [HttpPost("authorize-url")]
    public async Task<ActionResult<CanvasAuthorizeUrlDto>> AuthorizeUrl([FromBody] CanvasAuthorizeUrlRequestDto request)
    {
        if (!TryGetOrigin(request.Origin, out var origin))
        {
            return ApiErrors.BadRequest(ErrorCodes.CanvasOriginInvalid);
        }

        var config = await _canvas.GetConfigOrDefaultAsync();
        if (config == null)
        {
            return ApiErrors.BadRequest(ErrorCodes.CanvasNotConfigured);
        }

        var redirectUri = origin + CallbackPath;
        var state = _state.Protect(_userService.GetCurrentUserId(User), redirectUri);
        return Ok(new CanvasAuthorizeUrlDto { Url = CanvasClient.AuthorizeUrl(config, redirectUri, state) });
    }

    /// <summary>A page that posts <c>code</c>, <c>state</c>, <c>error</c> and <c>error_description</c> to the window that opened it, on the same origin, and closes.</summary>
    [HttpGet("callback")]
    [AllowAnonymous]
    public ContentResult Callback()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers.ContentSecurityPolicy = $"default-src 'none'; script-src '{CallbackScriptHash}'; style-src 'unsafe-inline'";
        return Content(CallbackHtml, "text/html; charset=utf-8");
    }

    /// <summary>Exchanges the code for tokens and stores the sign-in, when the signed-in user is the one who started it.</summary>
    [HttpPost("complete")]
    public async Task<ActionResult<CanvasStatusDto>> Complete([FromBody] CanvasCompleteRequestDto request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(request.Code) || request.Code.Length > MaxCodeLength ||
            string.IsNullOrEmpty(request.State) || request.State.Length > MaxStateLength)
        {
            return ApiErrors.BadRequest(ErrorCodes.RequestInvalid);
        }

        var userId = _userService.GetCurrentUserId(User);
        var state = _state.Unprotect(request.State);
        if (state == null || !string.Equals(state.UserId, userId, StringComparison.Ordinal))
        {
            return ApiErrors.BadRequest(ErrorCodes.CanvasStateInvalid);
        }

        if (await _canvas.GetConfigOrDefaultAsync() == null)
        {
            return ApiErrors.BadRequest(ErrorCodes.CanvasNotConfigured);
        }

        try
        {
            await _canvas.CompleteSignInAsync(userId, request.Code, state.RedirectUri, cancellationToken);
        }
        catch (CanvasRequestException)
        {
            return ApiErrors.BadRequest(ErrorCodes.CanvasSignInFailed);
        }

        return Ok(new CanvasStatusDto { Configured = true, Connected = true });
    }

    [HttpGet("status")]
    public async Task<ActionResult<CanvasStatusDto>> Status()
    {
        var configured = await _canvas.GetConfigOrDefaultAsync() != null;
        var connected = configured && await _database.GetCanvasConnectionAsync(_userService.GetCurrentUserId(User)) != null;
        return Ok(new CanvasStatusDto { Configured = configured, Connected = connected });
    }

    /// <summary>An http or https origin: scheme, host and port, with no path, query or fragment.</summary>
    public static bool TryGetOrigin(string? value, out string origin)
    {
        origin = string.Empty;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || !string.IsNullOrEmpty(uri.UserInfo) ||
            value!.TrimEnd('/') != uri.GetLeftPart(UriPartial.Authority))
        {
            return false;
        }

        origin = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    private const string CallbackScript = """
        const params = new URLSearchParams(window.location.search);
        if (window.opener) {
          window.opener.postMessage({ type: 'chatuit-canvas-sign-in', code: params.get('code'), state: params.get('state'), error: params.get('error'), errorDescription: params.get('error_description') }, window.location.origin);
          window.close();
        } else {
          document.getElementById('message').hidden = false;
        }
        """;

    private static readonly string CallbackScriptHash =
        "sha256-" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(CallbackScript)));

    private static readonly string CallbackHtml = $$"""
        <!doctype html>
        <html lang="nb">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Canvas</title>
        </head>
        <body style="font-family: system-ui, sans-serif; padding: 2rem;">
        <p id="message" hidden>Gå tilbake til ChatUiT og prøv igjen.</p>
        <script>{{CallbackScript}}</script>
        </body>
        </html>
        """;
}

public sealed class CanvasAuthorizeUrlRequestDto
{
    public string? Origin { get; init; }
}

public sealed class CanvasAuthorizeUrlDto
{
    public required string Url { get; init; }
}

public sealed class CanvasCompleteRequestDto
{
    public string? Code { get; init; }
    public string? State { get; init; }
}

public sealed class CanvasStatusDto
{
    public bool Configured { get; init; }
    public bool Connected { get; init; }
}
