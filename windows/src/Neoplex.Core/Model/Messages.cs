using System.Text;

namespace Neoplex.Core.Model;

/// <summary>One piece of highlighted text from a <c>msg_*</c> or <c>cmdline_*</c> event: <c>[attr_id, text, hl_id]</c>.</summary>
/// <param name="AttrId">The highlight attributes id, as in <c>hl_attr_define</c>; 0 is the default colors.</param>
public readonly record struct StyledChunk(int AttrId, string Text);

/// <summary>Helpers for runs of <see cref="StyledChunk"/>.</summary>
public static class StyledText
{
    public static string Plain(IReadOnlyList<StyledChunk> chunks)
    {
        if (chunks.Count == 1) return chunks[0].Text;
        var sb = new StringBuilder();
        foreach (var c in chunks) sb.Append(c.Text);
        return sb.ToString();
    }

    /// <summary>Splits the chunks into lines at each "\n", keeping each piece's highlight.</summary>
    public static List<List<StyledChunk>> Lines(IReadOnlyList<StyledChunk> chunks)
    {
        var lines = new List<List<StyledChunk>> { new() };
        foreach (var chunk in chunks)
        {
            var parts = chunk.Text.Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) lines.Add([]);
                if (parts[i].Length > 0) lines[^1].Add(chunk with { Text = parts[i] });
            }
        }
        return lines;
    }
}

/// <summary>How the app shows a message, decided by its kind and size.</summary>
public enum MessageLevel { Info, Warning, Error }

/// <summary>
/// One message from <c>msg_show</c> (<c>ext_messages</c>).
/// </summary>
/// <param name="Serial">Set by the model and new each time the message changes, so the app can restart its timer.</param>
/// <param name="Id">nvim's id for the message, as text: a later <c>msg_show</c> with the same id replaces it.</param>
public sealed record Message(long Serial, string Kind, IReadOnlyList<StyledChunk> Content, string Id, bool History)
{
    public string Text => StyledText.Plain(Content);

    public int LineCount => Text.TrimEnd('\n').Count(c => c == '\n') + 1;

    public MessageLevel Level => LevelOf(Kind);

    public static MessageLevel LevelOf(string kind) => kind switch
    {
        "emsg" or "echoerr" or "lua_error" or "rpc_error" or "shell_err" => MessageLevel.Error,
        "wmsg" => MessageLevel.Warning,
        _ => MessageLevel.Info,
    };

    /// <summary>
    /// True for output the user reads and moves on from in their own time:
    /// lists, shell output, long messages and the question before a prompt.
    /// The app shows these in a panel that stays, not a toast that fades.
    /// </summary>
    public bool IsLong => Kind is "list_cmd" or "shell_out" or "shell_err" or "shell_ret" or "confirm" or "wildlist" or "verbose"
        || LineCount > 3;
}

/// <summary>One entry of <c>msg_history_show</c>.</summary>
public sealed record MessageHistoryEntry(string Kind, IReadOnlyList<StyledChunk> Content, bool Append);

/// <summary>
/// One level of nvim's command line (<c>ext_cmdline</c>). Levels nest:
/// <c>&lt;C-r&gt;=</c> from <c>:</c> opens level 2 over level 1.
/// </summary>
/// <param name="Pos">The cursor, as a byte offset into the UTF-8 content.</param>
/// <param name="FirstChar">':', '/', '?', '=' and so on; empty for an <c>input()</c> prompt.</param>
/// <param name="Prompt">The <c>input()</c> or <c>confirm()</c> prompt, or empty.</param>
/// <param name="SpecialChar">A pending character such as '^' after <c>&lt;C-v&gt;</c>, shown at the cursor; empty for none.</param>
/// <param name="SpecialShift">True when the special character goes before the cursor's character, false when it covers it.</param>
public sealed record Cmdline(
    IReadOnlyList<StyledChunk> Content, int Pos, string FirstChar, string Prompt, int Indent, int Level,
    int PromptHlId = 0, string SpecialChar = "", bool SpecialShift = false)
{
    public string Text => StyledText.Plain(Content);

    /// <summary>The cursor as an index into <see cref="Text"/> (UTF-16), from nvim's byte offset.</summary>
    public int CursorIndex => ByteToCharIndex(Text, Pos);

    internal static int ByteToCharIndex(string text, int bytes)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (count >= bytes) return i;
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length) { count += 4; i++; if (count >= bytes) return i + 1; continue; }
            count += c < 0x80 ? 1 : c < 0x800 ? 2 : 3;
        }
        return text.Length;
    }
}
