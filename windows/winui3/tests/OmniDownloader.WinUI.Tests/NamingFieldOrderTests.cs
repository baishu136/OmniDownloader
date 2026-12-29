using OmniDownloader.WinUI.Core.Models;
using Xunit;

namespace OmniDownloader.WinUI.Tests;

public sealed class NamingFieldOrderTests
{
    [Theory]
    [InlineData(0, -1, 0, 0)] // First field in an empty list
    [InlineData(3, -1, 0, 0)]
    [InlineData(3, -1, 2, 2)]
    [InlineData(3, -1, 3, 3)]
    [InlineData(3, 2, 0, 0)] // Move up
    [InlineData(3, 0, 3, 2)] // Move down past the original position
    [InlineData(3, 1, 1, 1)] // Both adjacent gaps leave the order intact
    [InlineData(3, 1, 2, 1)]
    [InlineData(3, 0, -1, 0)]
    [InlineData(3, 2, 4, 2)]
    public void DropAndArrowKeysProduceValidDestinations(int count, int origin, int slot, int expected)
    {
        Assert.Equal(expected, NamingFieldOrder.Destination(count, origin, slot));
    }

    [Fact]
    public void NamingRuleSelection_DisablesAllOtherEnabledRules()
    {
        var rules = new[]
        {
            ("r1", true),
            ("r2", false),
            ("r3", true),
            ("r4", true),
        };
        Assert.Equal(new[] { "r1", "r4" }, NamingRuleSelection.IdsToDisableForSingleActive(rules, "r3"));
        Assert.Equal(new[] { "r1", "r3", "r4" }, NamingRuleSelection.IdsToDisableForSingleActive(rules, "r2"));
    }
}
