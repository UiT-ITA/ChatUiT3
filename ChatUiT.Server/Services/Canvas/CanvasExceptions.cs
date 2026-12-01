using System.Net;

namespace ChatUiT.Server.Services.Canvas;

/// <summary>Canvas address, client id or client secret is missing in the admin settings.</summary>
public sealed class CanvasNotConfiguredException() : Exception("Canvas is not configured.");

/// <summary>The user has no Canvas sign-in, or Canvas no longer accepts it.</summary>
public sealed class CanvasNotConnectedException() : Exception("The user is not signed in to Canvas.");

/// <summary>Canvas answered 403: the user has no access to what was asked for.</summary>
public sealed class CanvasAccessDeniedException(string detail) : Exception($"Canvas denied access: {detail}"), Telemetry.IContentCarryingException;

/// <summary>Any other failed Canvas request.</summary>
public sealed class CanvasRequestException(HttpStatusCode? status, string detail)
    : Exception(status == null ? $"Canvas request failed: {detail}" : $"Canvas returned {(int)status} {status}: {detail}"), Telemetry.IContentCarryingException
{
    public HttpStatusCode? Status { get; } = status;
}
