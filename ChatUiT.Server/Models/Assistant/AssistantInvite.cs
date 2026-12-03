using ChatUiT.Server.Errors;

namespace ChatUiT.Server.Models;

/// <summary>A link that lets other users add an assistant.</summary>
public class AssistantInvite
{
    public string Id { get; set; } = string.Empty;
    public string AssistantId { get; set; } = string.Empty;
    public bool SingleUse { get; set; }

    /// <summary>The last day the link works, in Norwegian time. Null means the link does not expire.</summary>
    public DateOnly? ExpiresOn { get; set; }

    public bool Used { get; set; }

    /// <summary>The error that stops <paramref name="invite"/> from being used on <paramref name="today"/>, or null when it can be used.</summary>
    public static ErrorCode? Check(AssistantInvite? invite, DateOnly today)
    {
        if (invite == null) return ErrorCodes.AssistantInviteInvalid;
        if (invite.ExpiresOn < today) return ErrorCodes.AssistantInviteExpired;
        if (invite.SingleUse && invite.Used) return ErrorCodes.AssistantInviteUsed;
        return null;
    }
}

/// <summary>The choices for a new link.</summary>
public class CreateAssistantInviteDto
{
    public bool SingleUse { get; set; }

    /// <summary>The last day the link works. Null means the link does not expire.</summary>
    public DateOnly? ExpiresOn { get; set; }
}

/// <summary>Thrown when an invite cannot be used. The message is safe to show the caller.</summary>
public sealed class AssistantInviteException(ErrorCode error) : Exception(error.Message)
{
    public ErrorCode Error { get; } = error;
}
