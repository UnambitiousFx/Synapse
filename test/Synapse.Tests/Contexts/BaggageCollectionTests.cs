using JetBrains.Annotations;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Contexts;

namespace UnambitiousFx.Synapse.Tests.Contexts;

[TestSubject(typeof(BaggageCollection))]
public sealed class BaggageCollectionTests
{
    // "k=value" plus its separator: what is left for the value when one entry fills the whole budget.
    private const int LargestValue = BaggageLimits.MaxTotalBytes - 3;

    [Fact]
    public void SetRange_WithInvalidEntries_SkipsThemAndKeepsTheOthers()
    {
        // Arrange (Given)
        var baggage = new BaggageCollection();

        // Act (When)
        baggage.SetRange(new Dictionary<string, string>
        {
            ["bad key"] = "v",
            ["bad.value"] = "\u0001",
            ["good"] = "v"
        });

        // Assert (Then)
        Assert.Equal(new Dictionary<string, string> { ["good"] = "v" }, baggage.Entries);
    }

    [Theory]
    [InlineData(LargestValue, 1)]
    [InlineData(LargestValue + 1, 0)]
    public void SetRange_AtTheByteLimit_AcceptsOnlyWhatFits(int valueLength, int expectedCount)
    {
        // Arrange (Given)
        var baggage = new BaggageCollection();

        // Act (When)
        baggage.SetRange(new Dictionary<string, string> { ["k"] = new('a', valueLength) });

        // Assert (Then)
        Assert.Equal(expectedCount, baggage.Entries.Count);
    }

    [Fact]
    public void SetRange_ReplacingAnEntry_GivesItsBytesBack()
    {
        // Arrange (Given) — the old and the new value do not fit together, only one after the other
        var baggage = new BaggageCollection();
        baggage.Set("k", new string('a', 5_000));
        var replacement = new string('b', 6_000);

        // Act (When)
        baggage.SetRange(new Dictionary<string, string> { ["k"] = replacement });

        // Assert (Then)
        Assert.Equal(replacement, baggage.Entries["k"]);
    }
}
