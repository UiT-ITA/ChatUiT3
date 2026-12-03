using ChatUiT.Server.Errors;
using ChatUiT.Server.Models;

namespace ChatUiT.Server.Tests;

public class AssistantInviteTests
{
    private static readonly DateOnly Today = new(2026, 12, 3);

    [Fact]
    public void Check_RefusesAMissingInvite()
    {
        Assert.Equal(ErrorCodes.AssistantInviteInvalid, AssistantInvite.Check(null, Today));
    }

    [Fact]
    public void Check_AcceptsAnInviteWithoutExpiry()
    {
        Assert.Null(AssistantInvite.Check(new AssistantInvite(), Today));
    }

    [Fact]
    public void Check_AcceptsAnInviteOnItsLastDay()
    {
        Assert.Null(AssistantInvite.Check(new AssistantInvite { ExpiresOn = Today }, Today));
    }

    [Fact]
    public void Check_RefusesAnInviteTheDayAfterItsLastDay()
    {
        Assert.Equal(ErrorCodes.AssistantInviteExpired, AssistantInvite.Check(new AssistantInvite { ExpiresOn = Today.AddDays(-1) }, Today));
    }

    [Fact]
    public void Check_RefusesAUsedSingleUseInvite()
    {
        Assert.Equal(ErrorCodes.AssistantInviteUsed, AssistantInvite.Check(new AssistantInvite { SingleUse = true, Used = true }, Today));
    }

    [Fact]
    public void Check_AcceptsAnUnusedSingleUseInvite()
    {
        Assert.Null(AssistantInvite.Check(new AssistantInvite { SingleUse = true }, Today));
    }

    [Fact]
    public void Check_AcceptsAnUnlimitedInviteThatHasBeenUsed()
    {
        Assert.Null(AssistantInvite.Check(new AssistantInvite { SingleUse = false, Used = true }, Today));
    }
}
