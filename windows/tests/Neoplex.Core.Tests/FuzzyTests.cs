using Neoplex.Core.Model;

namespace Neoplex.Core.Tests;

/// <summary>The server picker's matching.</summary>
public class FuzzyTests
{
    [Fact]
    public void MatchesCharactersInOrderIgnoringCase()
    {
        Assert.NotNull(Fuzzy.Score("npx", "Neoplex"));
        Assert.NotNull(Fuzzy.Score("NEO", "neoplex"));
        Assert.Null(Fuzzy.Score("xn", "neoplex"));
        Assert.Equal(0, Fuzzy.Score("", "anything"));
    }

    [Fact]
    public void EachWordMustMatch()
    {
        Assert.NotNull(Fuzzy.Score("neo main", "neoplex · main"));
        Assert.Null(Fuzzy.Score("neo dev", "neoplex · main"));
    }

    [Fact]
    public void PrefersTightAndEarlyMatches()
    {
        Assert.True(Fuzzy.Score("plex", "neoplex") < Fuzzy.Score("plex", "p-l-e-x"));
        Assert.True(Fuzzy.Score("neo", "neoplex") < Fuzzy.Score("neo", "my neoplex"));
        // A later, tighter match beats an earlier, looser one.
        Assert.Equal(4, Fuzzy.Score("ab", "a-x-ab"));
    }

    [Fact]
    public void FiltersBestFirstAndKeepsOrderOtherwise()
    {
        string[] items = ["p-l-e-x", "neoplex", "other", "plex"];
        Assert.Equal(["plex", "neoplex", "p-l-e-x"], Fuzzy.Filter("plex", items, s => s));
        Assert.Equal(items, Fuzzy.Filter("  ", items, s => s));
    }
}
