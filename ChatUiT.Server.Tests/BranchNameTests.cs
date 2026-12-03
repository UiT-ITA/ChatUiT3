using ChatUiT.Server.Services;

namespace ChatUiT.Server.Tests;

public class BranchNameTests
{
    private static string Name(string name, params string[] taken) =>
        ChatService.BranchName(name, taken.ToHashSet(StringComparer.Ordinal));

    [Fact]
    public void BranchName_AddsTwoToAName()
    {
        Assert.Equal("Budsjett (2)", Name("Budsjett", "Budsjett"));
    }

    [Fact]
    public void BranchName_TakesTheFirstFreeNumber()
    {
        Assert.Equal("Budsjett (4)", Name("Budsjett", "Budsjett", "Budsjett (2)", "Budsjett (3)"));
    }

    [Fact]
    public void BranchName_CountsUpANumberedName()
    {
        Assert.Equal("Budsjett (3)", Name("Budsjett (2)", "Budsjett", "Budsjett (2)"));
    }

    [Fact]
    public void BranchName_TakesTheFirstFreeNumberAfterANumberedName()
    {
        Assert.Equal("Budsjett (5)", Name("Budsjett (2)", "Budsjett (2)", "Budsjett (3)", "Budsjett (4)"));
    }

    [Fact]
    public void BranchName_LeavesBracketsThatAreNotANumber()
    {
        Assert.Equal("Budsjett (utkast) (2)", Name("Budsjett (utkast)"));
    }

    [Fact]
    public void BranchName_NeedsASpaceBeforeTheNumber()
    {
        Assert.Equal("Budsjett(2) (2)", Name("Budsjett(2)"));
    }
}
