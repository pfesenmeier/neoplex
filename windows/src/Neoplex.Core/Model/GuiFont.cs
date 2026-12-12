using System.Globalization;
using System.Text;

namespace Neoplex.Core.Model;

/// <summary>
/// The <c>guifont</c> option, parsed. A port of the Mac app's GuiFont.swift.
/// </summary>
/// <remarks>
/// A comma-separated list of fonts, the first preferred and the rest used
/// for characters it lacks. Each entry is a name followed by
/// <c>:</c>-separated options: <c>hN</c> is the size in points (decimals
/// allowed), <c>b</c> and <c>i</c> ask for bold and italic. In a name
/// <c>_</c> stands for a space, and <c>\,</c> or <c>\:</c> for a literal
/// comma or colon. Other options (<c>w</c>, <c>c</c>, <c>q</c>, …) are kept
/// so they survive a size change, but have no effect.
/// </remarks>
public sealed record GuiFont(IReadOnlyList<GuiFont.Entry> Entries)
{
    public sealed record Entry(string Name, double? Size = null, bool Bold = false, bool Italic = false)
    {
        /// <summary>Options this GUI doesn't use, without their leading ":".</summary>
        public IReadOnlyList<string> OtherOptions { get; init; } = [];

        public bool Equals(Entry? other) =>
            other is not null && Name == other.Name && Size == other.Size && Bold == other.Bold && Italic == other.Italic
            && OtherOptions.SequenceEqual(other.OtherOptions);

        public override int GetHashCode() => HashCode.Combine(Name, Size, Bold, Italic, OtherOptions.Count);
    }

    public static readonly GuiFont Default = new([]);

    public bool Equals(GuiFont? other) => other is not null && Entries.SequenceEqual(other.Entries);

    public override int GetHashCode() => Entries.Count == 0 ? 0 : Entries[0].GetHashCode();

    /// <summary>The size of the first font that names one.</summary>
    public double? Size => Entries.Select(e => e.Size).FirstOrDefault(s => s is not null);

    /// <summary>
    /// Parses an option value. An empty value, or <c>*</c> (which asks other
    /// GUIs for a font picker), means the default font and gives no entries.
    /// </summary>
    public static GuiFont Parse(string value)
    {
        var entries = new List<Entry>();
        foreach (var part in Split(value, ','))
        {
            var fields = Split(part, ':');
            var name = Unescape(fields[0]).Replace('_', ' ').Trim();
            if (name.Length == 0 || name == "*") continue;
            var entry = new Entry(name);
            var others = new List<string>();
            foreach (var raw in fields.Skip(1))
            {
                var option = raw.Trim();
                if (option == "b") entry = entry with { Bold = true };
                else if (option == "i") entry = entry with { Italic = true };
                else if (option.StartsWith('h')
                         && double.TryParse(option.AsSpan(1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var size)
                         && size > 0)
                    entry = entry with { Size = size };
                else if (option.Length > 0) others.Add(option);
            }
            entries.Add(entry with { OtherOptions = others });
        }
        return new GuiFont(entries);
    }

    /// <summary>
    /// Back to option syntax. Spaces in names are written as <c>_</c>, which is
    /// how they have to be typed after <c>:set guifont=</c>.
    /// </summary>
    public string OptionValue => string.Join(",", Entries.Select(e =>
    {
        var parts = new List<string> { e.Name.Replace(",", "\\,").Replace(":", "\\:").Replace(' ', '_') };
        if (e.Size is double size) parts.Add("h" + Format(size));
        if (e.Bold) parts.Add("b");
        if (e.Italic) parts.Add("i");
        parts.AddRange(e.OtherOptions);
        return string.Join(":", parts);
    }));

    /// <summary>The same fonts at another size. Every entry gets it, so fallbacks stay in step.</summary>
    public GuiFont WithSize(double size) => new(Entries.Select(e => e with { Size = size }).ToList());

    /// <summary>Whole sizes without a decimal point, others with at most two places.</summary>
    public static string Format(double size)
    {
        var rounded = Math.Round(size * 100) / 100;
        return rounded.ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>Splits on the separator, except where a backslash escapes it. The backslash stays.</summary>
    private static List<string> Split(string s, char separator)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        bool escaped = false;
        foreach (var c in s)
        {
            if (escaped)
            {
                current.Append(c);
                escaped = false;
            }
            else if (c == '\\')
            {
                current.Append(c);
                escaped = true;
            }
            else if (c == separator)
            {
                parts.Add(current.ToString());
                current.Clear();
            }
            else current.Append(c);
        }
        parts.Add(current.ToString());
        return parts;
    }

    private static string Unescape(string s)
    {
        var result = new StringBuilder();
        bool escaped = false;
        foreach (var c in s)
        {
            if (!escaped && c == '\\')
            {
                escaped = true;
                continue;
            }
            result.Append(c);
            escaped = false;
        }
        return result.ToString();
    }
}
