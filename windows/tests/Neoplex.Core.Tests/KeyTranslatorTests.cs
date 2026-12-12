using System.Text.Json;
using Neoplex.Core.Input;

namespace Neoplex.Core.Tests;

/// <summary>The Windows cases in fixtures/keys.json, shared with the Mac tests.</summary>
public class KeyTranslatorTests
{
    private static readonly JsonElement Table =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "fixtures", "keys.json"))).RootElement;

    public static IEnumerable<object[]> WindowsCases() =>
        Table.GetProperty("windows").EnumerateArray().Select((c, i) => new object[] { i, Label(c) });

    public static IEnumerable<object[]> EscapeCases() =>
        Table.GetProperty("escape").EnumerateArray().Select(c => new object[] { c.GetProperty("text").GetString()!, c.GetProperty("expect").GetString()! });

    [Theory]
    [MemberData(nameof(WindowsCases))]
    public void Translates(int index, string label)
    {
        var c = Table.GetProperty("windows")[index];
        var mods = KeyModifiers.None;
        if (c.TryGetProperty("mods", out var list))
            foreach (var m in list.EnumerateArray())
                mods |= m.GetString() switch
                {
                    "shift" => KeyModifiers.Shift,
                    "control" => KeyModifiers.Control,
                    "alt" => KeyModifiers.Alt,
                    "windows" => KeyModifiers.Windows,
                    var other => throw new InvalidDataException($"unknown modifier {other} in {label}"),
                };
        var press = new KeyPress(
            c.GetProperty("vk").GetInt32(), mods,
            Optional(c, "chars"), Optional(c, "shifted"),
            c.TryGetProperty("altGr", out var altGr) && altGr.GetBoolean());
        var action = KeyTranslator.Translate(press);
        var actual = action switch
        {
            KeyAction.Input i => i.Keys,
            KeyAction.Text => "text",
            KeyAction.AppShortcut => "app",
            _ => null,
        };
        Assert.Equal(c.GetProperty("expect").GetString(), actual);
        if (c.TryGetProperty("command", out var command))
            Assert.Equal(command.GetString(), (action as KeyAction.AppShortcut)?.Command.ToString());
    }

    [Theory]
    [MemberData(nameof(EscapeCases))]
    public void Escapes(string text, string expected) => Assert.Equal(expected, KeyTranslator.Escape(text));

    private static string? Optional(JsonElement c, string name) =>
        c.TryGetProperty(name, out var v) ? v.GetString() : null;

    private static string Label(JsonElement c)
    {
        var mods = c.TryGetProperty("mods", out var list) ? string.Join("+", list.EnumerateArray().Select(m => m.GetString())) + "+" : "";
        return mods + c.GetProperty("name").GetString();
    }
}
