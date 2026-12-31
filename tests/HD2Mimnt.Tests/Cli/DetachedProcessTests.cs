using HD2Mimnt.Cli;

namespace HD2Mimnt.Tests.Cli;

public sealed class DetachedProcessTests
{
    [Fact]
    public void SplitArguments_Empty_ReturnsNoTokens()
    {
        Assert.Empty(DetachedProcess.SplitArguments(string.Empty));
        Assert.Empty(DetachedProcess.SplitArguments("   "));
    }

    [Fact]
    public void SplitArguments_SingleToken_ReturnsToken()
    {
        Assert.Equal(["serve"], DetachedProcess.SplitArguments("serve"));
    }

    [Fact]
    public void SplitArguments_QuotedToken_KeepsInnerWhitespace()
    {
        Assert.Equal(["run-once", "--", "a b", "c"], DetachedProcess.SplitArguments("run-once -- \"a b\" c"));
    }

    [Fact]
    public void SplitArguments_EmptyQuotedToken_KeepsEmptyArgument()
    {
        Assert.Equal(["run-once", "", "--"], DetachedProcess.SplitArguments("run-once \"\" --"));
    }
}
