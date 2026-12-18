using Neoplex.Core.MsgPack;
using Neoplex.Core.Nvim;

namespace Neoplex.Core.Tests;

public class ClipboardProviderTests
{
    private sealed class FakeClipboard : IClipboardStore
    {
        public (string Text, string RegType) Contents = ("", "");
        public (string Text, string RegType) Get() { lock (this) return Contents; }
        public void Set(string text, string regType) { lock (this) Contents = (text, regType); }
    }

    [Fact]
    public void CopiesWithCrlf() => Assert.Equal("a\r\nb\r\n", ClipboardProvider.Text(["a", "b", ""]));

    [Fact]
    public void PastesEitherLineEnding()
    {
        Assert.Equal(["a", "b", ""], ClipboardProvider.Lines("a\r\nb\r\n"));
        Assert.Equal(["a", "b"], ClipboardProvider.Lines("a\nb"));
        Assert.Equal(["a", "b", "c"], ClipboardProvider.Lines("a\r\nb\nc"));
    }

    /// <summary><c>"+</c> round-trips through the GUI's clipboard requests, keeping the register type and CRLF.</summary>
    [Fact]
    public async Task GoesThroughTheGui()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        var board = new FakeClipboard();
        using var client = new NvimClient(new NvimClient.Options
        {
            Spec = new(HostId.Windows, "", nvim),
            ExtraArguments = ["--clean", "-n"],
            AllowOlderNvim = true,
            InstallClipboard = true,
        })
        {
            RequestHandler = (method, args) => ClipboardProvider.Handle(board, method, args),
        };
        await client.StartAsync();

        async Task<MsgPackValue> Lua(string code) => await client.Rpc.RequestAsync("nvim_exec_lua", code, MsgPackValue.EmptyArray);

        await Lua("vim.api.nvim_buf_set_lines(0, 0, -1, false, {'one', 'two'}); vim.cmd('normal! gg\"+yj')");
        Assert.Equal(("one\r\ntwo\r\n", "V"), board.Get());

        board.Set("from <another> app", "");
        var pasted = await Lua("return {vim.fn.getreg('+'), vim.fn.getregtype('+')}");
        Assert.Equal("from <another> app", pasted[0]?.StringValue);
        Assert.Equal("v", pasted[1]?.StringValue);

        // CRLF text from another app pastes linewise, with no ^M left over.
        board.Set("x\r\ny\r\n", "");
        pasted = await Lua("return {vim.fn.getreg('+'), vim.fn.getregtype('+')}");
        Assert.Equal("x\ny\n", pasted[0]?.StringValue);
        Assert.Equal("V", pasted[1]?.StringValue);

        // And "+p puts it in the buffer as two lines.
        await Lua("vim.api.nvim_buf_set_lines(0, 0, -1, false, {}); vim.cmd('normal! \"+P')");
        var lines = await Lua("return vim.api.nvim_buf_get_lines(0, 0, -1, false)");
        Assert.Equal(["x", "y", ""], lines.ArrayValue!.Select(l => l.StringValue));
    }
}
