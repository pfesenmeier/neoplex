using Neoplex.Core.MsgPack;
using Neoplex.Core.Rpc;

namespace Neoplex.Core.Nvim;

/// <summary>The system clipboard as the provider sees it: text, plus nvim's register type if nvim put the text there.</summary>
public interface IClipboardStore
{
    /// <summary>The clipboard text and the register type stored with it, or "" when the text came from another app.</summary>
    (string Text, string RegType) Get();
    void Set(string text, string regType);
}

/// <summary>
/// The <c>g:clipboard</c> provider that routes <c>"+</c> and <c>"*</c> to the
/// GUI, the C# side of Sources/NeoplexCore/Lua/clipboard.lua (the Mac app's
/// ClipboardProvider). nvim asks with <see cref="SetMethod"/> and
/// <see cref="GetMethod"/> requests.
/// </summary>
/// <remarks>
/// Windows text uses CRLF, so copied lines are joined with "\r\n" and pasted
/// text is split on either ending. Notepad and other apps then see normal
/// line breaks, and nvim never gets a stray ^M.
/// </remarks>
public static class ClipboardProvider
{
    public const string SetMethod = "neoplex.clipboard_set";
    public const string GetMethod = "neoplex.clipboard_get";

    /// <summary>The text to put on the system clipboard. A linewise register already ends with an empty line, so the text ends with a line break.</summary>
    public static string Text(IEnumerable<string> lines) => string.Join("\r\n", lines);

    /// <summary>
    /// The lines of clipboard text. nvim drops the empty last line itself for a
    /// linewise register; with an empty regtype it decides, and text ending in a
    /// line break pastes linewise.
    /// </summary>
    public static string[] Lines(string text) => text.ReplaceLineEndings("\n").Split('\n');

    /// <summary>Answers one provider request. Anything else is an error back to nvim.</summary>
    public static MsgPackValue Handle(IClipboardStore store, string method, IReadOnlyList<MsgPackValue> args)
    {
        switch (method)
        {
            case SetMethod:
                var lines = args.Count > 0 && args[0].ArrayValue is { } list
                    ? list.Select(l => l.StringValue ?? "")
                    : [];
                store.Set(Text(lines), args.Count > 1 ? args[1].StringValue ?? "v" : "v");
                return MsgPackValue.Nil;
            case GetMethod:
                var (text, regType) = store.Get();
                return MsgPackValue.Array(MsgPackValue.Array([.. Lines(text).Select(l => (MsgPackValue)l)]), regType);
            default:
                throw new RpcException.Remote(RpcException.ErrorObject($"neoplex does not handle {method}"));
        }
    }
}
