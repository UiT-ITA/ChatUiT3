namespace ChatUiT.Server.Models;

/// <summary>A student's Canvas sign-in: who they are in Canvas and the refresh token, in plain text.</summary>
public sealed class CanvasConnection
{
    public required string UserId { get; init; }

    public required string CanvasUserId { get; init; }

    public required string CanvasUserName { get; init; }

    public required string RefreshToken { get; init; }

    public required DateTime ConnectedAt { get; init; }
}
