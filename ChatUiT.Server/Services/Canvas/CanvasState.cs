using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace ChatUiT.Server.Services.Canvas;

/// <summary>What the <c>state</c> of a Canvas sign-in carries: who started it and the redirect URI it used.</summary>
public sealed record CanvasSignInState(string UserId, string RedirectUri);

/// <summary>Signs and opens the <c>state</c> of a Canvas sign-in with Data Protection. A state lives for <see cref="Lifetime"/>.</summary>
public sealed class CanvasStateProtector
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private const string Purpose = "ChatUiT.Canvas.SignInState";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ITimeLimitedDataProtector _protector;

    public CanvasStateProtector(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector(Purpose).ToTimeLimitedDataProtector();
    }

    public string Protect(string userId, string redirectUri) => Protect(userId, redirectUri, DateTimeOffset.UtcNow + Lifetime);

    public string Protect(string userId, string redirectUri, DateTimeOffset expiration)
        => _protector.Protect(JsonSerializer.Serialize(new CanvasSignInState(userId, redirectUri), Json), expiration);

    /// <summary>Null when the state was altered, signed with another key ring, or has expired.</summary>
    public CanvasSignInState? Unprotect(string? state)
    {
        if (string.IsNullOrEmpty(state))
        {
            return null;
        }

        try
        {
            var opened = JsonSerializer.Deserialize<CanvasSignInState>(_protector.Unprotect(state), Json);
            return opened is { UserId.Length: > 0, RedirectUri.Length: > 0 } ? opened : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }
    }
}
