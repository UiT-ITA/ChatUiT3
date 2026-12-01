using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using ChatUiT.Server.Models;

namespace ChatUiT.Server.Services.Canvas;

/// <summary>The Canvas instance and developer key from the admin settings.</summary>
public sealed record CanvasConfig(string BaseUrl, string ClientId, string ClientSecret)
{
    public Uri BaseUri => new(BaseUrl);
}

/// <summary>A file downloaded from Canvas: its bytes and media type.</summary>
public sealed record CanvasDownload(byte[] Bytes, string? MediaType);

/// <summary>
/// Canvas HTTP wrapper for the Canvas tools and sign-in. Exchanges sign-in codes, keeps each
/// user's access token in memory and renews it with the stored refresh token, one renewal per
/// user at a time. Reads pages of 100 and follows <c>Link: rel="next"</c> on the Canvas host only.
/// Sends again on 429 and on 403 Rate Limit Exceeded.
/// </summary>
public sealed partial class CanvasClient
{
    public const string HttpClientName = "Canvas";
    public const string FileHttpClientName = "CanvasFiles";

    /// <summary>The User-Agent sent to Canvas, which refuses requests without one.</summary>
    public const string UserAgent = "ChatUiT/1.0";

    private const int PerPage = 100;
    private const int MaxPages = 100;
    private const int MaxAttempts = 3;
    private const string RateLimitText = "Rate Limit Exceeded";
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromMinutes(1);

    private readonly IHttpClientFactory _factory;
    private readonly ISettingsService _settings;
    private readonly IDatabaseService _database;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, CachedToken> _tokens = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    private sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresAt, CanvasConfig Config);

    private sealed record TokenResponse(string AccessToken, string? RefreshToken, TimeSpan Lifetime, string? CanvasUserId, string? CanvasUserName);

    public CanvasClient(IHttpClientFactory factory, ISettingsService settings, IDatabaseService database, TimeProvider time)
    {
        _factory = factory;
        _settings = settings;
        _database = database;
        _time = time;
    }

    /// <summary>The configuration, or null when the address, client id or secret is missing.</summary>
    public async Task<CanvasConfig?> GetConfigOrDefaultAsync()
    {
        var settings = await _settings.GetAppSettingsAsync();
        return string.IsNullOrWhiteSpace(settings.CanvasBaseUrl) || string.IsNullOrWhiteSpace(settings.CanvasClientId) || string.IsNullOrWhiteSpace(settings.CanvasClientSecret)
            ? null
            : new CanvasConfig(settings.CanvasBaseUrl.TrimEnd('/'), settings.CanvasClientId, settings.CanvasClientSecret);
    }

    /// <exception cref="CanvasNotConfiguredException"/>
    public async Task<CanvasConfig> GetConfigAsync() => await GetConfigOrDefaultAsync() ?? throw new CanvasNotConfiguredException();

    /// <summary>Whether the user has a stored Canvas sign-in.</summary>
    public async Task<bool> IsConnectedAsync(string userId) => await _database.GetCanvasConnectionAsync(userId) != null;

    /// <summary>The address that starts the Canvas sign-in.</summary>
    public static string AuthorizeUrl(CanvasConfig config, string redirectUri, string state)
    {
        var query = new Dictionary<string, string>
        {
            ["client_id"] = config.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["state"] = state,
            ["scope"] = CanvasScopes.Parameter
        };
        return $"{config.BaseUrl}/login/oauth2/auth?{string.Join("&", query.Select(pair => $"{pair.Key}={Uri.EscapeDataString(pair.Value)}"))}";
    }

    /// <summary>Exchanges a sign-in code for tokens and stores the user's Canvas sign-in.</summary>
    /// <exception cref="CanvasRequestException">Canvas did not accept the code.</exception>
    public async Task<CanvasConnection> CompleteSignInAsync(string userId, string code, string redirectUri, CancellationToken ct)
    {
        var config = await GetConfigAsync();
        TokenResponse response;
        try
        {
            response = await RequestTokenAsync(config, new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = config.ClientId,
                ["client_secret"] = config.ClientSecret,
                ["redirect_uri"] = redirectUri,
                ["code"] = code
            }, ct);
        }
        catch (CanvasTokenRejectedException)
        {
            throw new CanvasRequestException(HttpStatusCode.BadRequest, "Canvas did not accept the sign-in code.");
        }

        if (response.RefreshToken is not { Length: > 0 } refreshToken || response.CanvasUserId is null)
        {
            throw new CanvasRequestException(null, "Canvas did not return a refresh token and user.");
        }

        var connection = new CanvasConnection
        {
            UserId = userId,
            CanvasUserId = response.CanvasUserId,
            CanvasUserName = response.CanvasUserName ?? string.Empty,
            RefreshToken = refreshToken,
            ConnectedAt = _time.GetUtcNow().UtcDateTime
        };
        await _database.SaveCanvasConnectionAsync(connection);
        _tokens[userId] = new CachedToken(response.AccessToken, _time.GetUtcNow() + response.Lifetime, config);
        return connection;
    }

    /// <summary>One Canvas object, or the first page of a list. <paramref name="path"/> starts with <c>/api/v1/</c>.</summary>
    public async Task<JsonElement> GetAsync(string userId, string path, CancellationToken ct)
    {
        var config = await GetConfigAsync();
        using var response = await SendAsync(userId, config, new Uri(config.BaseUri, path), ct);
        return await ReadJsonAsync(response, ct);
    }

    /// <summary>Every element of a Canvas list, read page by page.</summary>
    public async Task<List<JsonElement>> GetAllAsync(string userId, string path, CancellationToken ct)
    {
        var config = await GetConfigAsync();
        var separator = path.Contains('?') ? '&' : '?';
        Uri? next = new(config.BaseUri, $"{path}{separator}per_page={PerPage}");
        var items = new List<JsonElement>();

        for (var page = 0; next != null && page < MaxPages; page++)
        {
            using var response = await SendAsync(userId, config, next, ct);
            var json = await ReadJsonAsync(response, ct);
            if (json.ValueKind == JsonValueKind.Array)
            {
                items.AddRange(json.EnumerateArray());
            }

            next = NextPage(response, config.BaseUri);
        }

        return items;
    }

    /// <summary>
    /// Downloads a file from its Canvas download address without a token. Null when the address
    /// has no <c>verifier</c>, is not on the Canvas host, the download is refused, or the file is
    /// larger than <paramref name="maxBytes"/>.
    /// </summary>
    public async Task<CanvasDownload?> DownloadFileAsync(string? url, long maxBytes, CancellationToken ct)
    {
        var config = await GetConfigAsync();
        if (!IsVerifiedFileUrl(url, config.BaseUri, out var uri))
        {
            return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await _factory.CreateClient(FileHttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return new CanvasDownload(buffer.ToArray(), mediaType);
    }

    /// <summary>True for an https address on the Canvas host with a <c>verifier</c> in its query.</summary>
    public static bool IsVerifiedFileUrl(string? url, Uri baseUri, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(parsed.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hasVerifier = parsed.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Any(pair => pair[0] == "verifier" && pair.Length == 2 && pair[1].Length > 0);
        if (!hasVerifier)
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>The next page from the Link header, when it is on the Canvas host.</summary>
    public static Uri? NextPage(HttpResponseMessage response, Uri baseUri)
    {
        if (!response.Headers.TryGetValues("Link", out var values))
        {
            return null;
        }

        foreach (Match match in NextLink().Matches(string.Join(",", values)))
        {
            if (Uri.TryCreate(match.Groups[1].Value, UriKind.Absolute, out var next) &&
                next.Scheme == Uri.UriSchemeHttps &&
                string.Equals(next.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase))
            {
                return next;
            }
        }

        return null;
    }

    private async Task<HttpResponseMessage> SendAsync(string userId, CanvasConfig config, Uri uri, CancellationToken ct)
    {
        var token = await GetAccessTokenAsync(userId, config, staleToken: null, ct);
        var (response, body) = await SendWithRetryAsync(uri, token, ct);

        if (response.StatusCode == HttpStatusCode.Unauthorized && IsInvalidToken(response))
        {
            response.Dispose();
            token = await GetAccessTokenAsync(userId, config, staleToken: token, ct);
            (response, body) = await SendWithRetryAsync(uri, token, ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized && IsInvalidToken(response))
            {
                response.Dispose();
                await SignOutAsync(userId);
                throw new CanvasNotConnectedException();
            }
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = response.StatusCode;
        response.Dispose();

        if (status == HttpStatusCode.Unauthorized)
        {
            throw new CanvasRequestException(status, "The Canvas developer key does not allow this request.");
        }

        if (status == HttpStatusCode.Forbidden)
        {
            if (IsRateLimited(body))
            {
                throw new CanvasRequestException(status, "Canvas rate limit exceeded.");
            }

            throw new CanvasAccessDeniedException(ExtractError(body));
        }

        throw new CanvasRequestException(status, ExtractError(body));
    }

    /// <summary>Sends a GET with the token. A 429, or a 403 with Rate Limit Exceeded, is sent again after a pause. The body is read only for a failed response.</summary>
    private async Task<(HttpResponseMessage Response, string? Body)> SendWithRetryAsync(Uri uri, string token, CancellationToken ct)
    {
        var client = _factory.CreateClient(HttpClientName);
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
            {
                return (response, null);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            var throttled = response.StatusCode == HttpStatusCode.TooManyRequests
                || (response.StatusCode == HttpStatusCode.Forbidden && IsRateLimited(body));
            if (!throttled || attempt >= MaxAttempts)
            {
                return (response, body);
            }

            var delay = RetryDelay(response, attempt);
            response.Dispose();
            await Task.Delay(delay, _time, ct);
        }
    }

    /// <summary>
    /// The user's access token. A cached token that is valid and is not <paramref name="staleToken"/>
    /// is returned as is. Otherwise it is renewed with the stored refresh token; when Canvas no
    /// longer accepts that, the sign-in is deleted.
    /// </summary>
    private async Task<string> GetAccessTokenAsync(string userId, CanvasConfig config, string? staleToken, CancellationToken ct)
    {
        if (TryGetCached(userId, config, staleToken, out var cached))
        {
            return cached;
        }

        var gate = _locks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (TryGetCached(userId, config, staleToken, out cached))
            {
                return cached;
            }

            var connection = await _database.GetCanvasConnectionAsync(userId) ?? throw new CanvasNotConnectedException();

            TokenResponse response;
            try
            {
                response = await RequestTokenAsync(config, new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = config.ClientId,
                    ["client_secret"] = config.ClientSecret,
                    ["refresh_token"] = connection.RefreshToken
                }, ct);
            }
            catch (CanvasTokenRejectedException)
            {
                await SignOutAsync(userId);
                throw new CanvasNotConnectedException();
            }

            _tokens[userId] = new CachedToken(response.AccessToken, _time.GetUtcNow() + response.Lifetime, config);
            return response.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryGetCached(string userId, CanvasConfig config, string? staleToken, out string token)
    {
        token = string.Empty;
        if (_tokens.TryGetValue(userId, out var cached) &&
            cached.Config == config &&
            cached.AccessToken != staleToken &&
            cached.ExpiresAt - ExpiryMargin > _time.GetUtcNow())
        {
            token = cached.AccessToken;
            return true;
        }

        return false;
    }

    private async Task SignOutAsync(string userId)
    {
        _tokens.TryRemove(userId, out _);
        await _database.DeleteCanvasConnectionAsync(userId);
    }

    /// <summary>The grant was refused with <c>invalid_grant</c>: the refresh token or code is no longer valid.</summary>
    private sealed class CanvasTokenRejectedException() : Exception("Canvas rejected the grant.");

    private async Task<TokenResponse> RequestTokenAsync(CanvasConfig config, Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{config.BaseUrl}/login/oauth2/token")
        {
            Content = new FormUrlEncodedContent(form)
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _factory.CreateClient(HttpClientName).SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        JsonElement json;
        try
        {
            using var document = JsonDocument.Parse(body);
            json = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new CanvasRequestException(response.StatusCode, Truncate(body));
        }

        if (!response.IsSuccessStatusCode)
        {
            if (Text(json, "error") == "invalid_grant")
            {
                throw new CanvasTokenRejectedException();
            }

            throw new CanvasRequestException(response.StatusCode, Text(json, "error_description") ?? Text(json, "error") ?? Truncate(body));
        }

        var accessToken = Text(json, "access_token");
        if (string.IsNullOrEmpty(accessToken))
        {
            throw new CanvasRequestException(response.StatusCode, "Canvas returned no access token.");
        }

        var lifetime = json.TryGetProperty("expires_in", out var expires) && expires.TryGetInt32(out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromHours(1);
        json.TryGetProperty("user", out var user);
        return new TokenResponse(accessToken, Text(json, "refresh_token"), lifetime, Text(user, "id"), Text(user, "name"));
    }

    private static bool IsInvalidToken(HttpResponseMessage response)
        => response.Headers.WwwAuthenticate.Any(header =>
            string.Equals(header.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) &&
            header.Parameter?.Contains("realm=\"canvas-lms\"", StringComparison.OrdinalIgnoreCase) == true);

    private static bool IsRateLimited(string? body) => body?.Contains(RateLimitText, StringComparison.OrdinalIgnoreCase) == true;

    private static TimeSpan RetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        var delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(attempt));
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return document.RootElement.Clone();
    }

    private static string ExtractError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "No details.";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("errors", out var errors))
                {
                    var messages = errors.ValueKind == JsonValueKind.Array
                        ? errors.EnumerateArray().Select(error => Text(error, "message")).Where(message => !string.IsNullOrWhiteSpace(message)).ToList()
                        : [];
                    if (messages.Count > 0)
                    {
                        return string.Join(" ", messages);
                    }
                }

                if (Text(root, "message") is { Length: > 0 } message)
                {
                    return message;
                }
            }
        }
        catch (JsonException)
        {
        }

        return Truncate(body);
    }

    private static string? Text(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null
            }
            : null;

    private static string Truncate(string text) => text.Length > 300 ? text[..300] : text;

    [GeneratedRegex("<([^>]+)>\\s*;\\s*rel=\"next\"", RegexOptions.IgnoreCase)]
    private static partial Regex NextLink();
}
