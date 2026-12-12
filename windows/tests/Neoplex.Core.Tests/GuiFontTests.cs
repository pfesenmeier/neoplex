using Neoplex.Core.Model;
using Neoplex.Core.Redraw;

namespace Neoplex.Core.Tests;

/// <summary>The Mac app's GuiFontTests, ported.</summary>
public class GuiFontTests
{
    [Fact]
    public void ParsesNameSizeAndStyle()
    {
        var font = GuiFont.Parse("JetBrains_Mono:h14.5:b:i");
        Assert.Equal([new GuiFont.Entry("JetBrains Mono", 14.5, Bold: true, Italic: true)], font.Entries);
        Assert.Equal(14.5, font.Size);
    }

    [Fact]
    public void CommaSeparatedFallbacks()
    {
        var font = GuiFont.Parse("Consolas:h13, Segoe UI Emoji ,Symbols Nerd Font:h12");
        Assert.Equal(["Consolas", "Segoe UI Emoji", "Symbols Nerd Font"], font.Entries.Select(e => e.Name));
        Assert.Equal([13, null, 12], font.Entries.Select(e => e.Size));
        Assert.Equal(13, font.Size);
    }

    [Fact]
    public void SizeComesFromTheFirstEntryThatHasOne() => Assert.Equal(11, GuiFont.Parse("Consolas,Cascadia_Mono:h11").Size);

    [Theory]
    [InlineData("")]
    [InlineData("*")]
    [InlineData(" , ")]
    public void EmptyAndStarMeanTheDefault(string value) => Assert.Empty(GuiFont.Parse(value).Entries);

    [Fact]
    public void SpacesInNamesAreAllowedAsIs() => Assert.Equal("Cascadia Mono", GuiFont.Parse("Cascadia Mono:h12").Entries[0].Name);

    [Fact]
    public void EscapedCommasAndColonsStayInTheName()
    {
        var font = GuiFont.Parse(@"Odd\,Font\:Name:h10,Consolas");
        Assert.Equal(["Odd,Font:Name", "Consolas"], font.Entries.Select(e => e.Name));
        Assert.Equal(10, font.Entries[0].Size);
    }

    [Fact]
    public void IgnoresBadSizesAndKeepsUnknownOptions()
    {
        var font = GuiFont.Parse("Consolas:hbig:h0:w8:cANSI");
        Assert.Null(font.Entries[0].Size);
        Assert.Equal(["hbig", "h0", "w8", "cANSI"], font.Entries[0].OtherOptions);
    }

    [Theory]
    [InlineData("JetBrains_Mono:h14.5:b:i")]
    [InlineData("Consolas:h13,Segoe_UI_Emoji")]
    [InlineData("Consolas:h12:w8")]
    [InlineData(@"Odd\,Font:h10")]
    public void WritesBackWhatItRead(string value) => Assert.Equal(value, GuiFont.Parse(value).OptionValue);

    [Fact]
    public void WithSizeSetsEveryEntry() =>
        Assert.Equal("Consolas:h15:b,Segoe_UI_Emoji:h15", GuiFont.Parse("Consolas:h13:b,Segoe_UI_Emoji").WithSize(15).OptionValue);

    [Theory]
    [InlineData(14, "14")]
    [InlineData(14.5, "14.5")]
    [InlineData(13.25, "13.25")]
    [InlineData(13.333333, "13.33")]
    public void SizesAreWrittenWithoutTrailingZeros(double size, string expected) => Assert.Equal(expected, GuiFont.Format(size));

    [Fact]
    public void ModelReadsGuifontAndLinespaceFromOptionSet()
    {
        var m = new UiModel();
        Assert.Empty(m.GuiFont.Entries);
        Assert.Equal(0, m.Linespace);
        m.Apply([new RedrawEvent.OptionSet("guifont", "Consolas:h15"), new RedrawEvent.OptionSet("linespace", 3)]);
        Assert.Equal(15, m.GuiFont.Size);
        Assert.Equal(3, m.Linespace);
    }
}
