using Neoplex.Core.Model;
using Neoplex.Core.Nvim;
using Neoplex.Core.Redraw;
using V = Neoplex.Core.MsgPack.MsgPackValue;

namespace Neoplex.Core.Tests;

public class MessagesTests
{
    private static V Chunks(params (int Attr, string Text)[] chunks) =>
        V.Array([.. chunks.Select(c => V.Array(V.Int(c.Attr), c.Text, V.Int(0)))]);

    private static RedrawEvent.MsgShow Show(string kind, string text, string id, bool replaceLast = false, bool append = false) =>
        new(kind, [new StyledChunk(0, text)], replaceLast, false, append, id);

    [Fact]
    public void DecodesMsgShowWithAnIntegerOrStringId()
    {
        var e = Assert.IsType<RedrawEvent.MsgShow>(RedrawEvent.Decode("msg_show", [
            "emsg", Chunks((3, "E492: "), (0, "Not an editor command")), false, true, false, V.Int(7), "typed_cmd",
        ]));
        Assert.Equal(("emsg", "7", true), (e.Kind, e.Id, e.History));
        Assert.Equal([new StyledChunk(3, "E492: "), new StyledChunk(0, "Not an editor command")], e.Content);
        var named = Assert.IsType<RedrawEvent.MsgShow>(RedrawEvent.Decode("msg_show",
            ["progress", Chunks((0, "50%")), false, false, false, "nvim.bufwrite"]));
        Assert.Equal("nvim.bufwrite", named.Id);
        Assert.IsType<RedrawEvent.Malformed>(RedrawEvent.Decode("msg_show", ["echo", V.Array(V.Int(1))]));
    }

    [Fact]
    public void DecodesCmdlineEvents()
    {
        var show = Assert.IsType<RedrawEvent.CmdlineShow>(RedrawEvent.Decode("cmdline_show",
            [Chunks((0, "abc")), V.Int(3), "", "Name: ", V.Int(0), V.Int(1), V.Int(-1)])).Cmdline;
        Assert.Equal(("abc", 3, "", "Name: ", 1), (show.Text, show.Pos, show.FirstChar, show.Prompt, show.Level));
        Assert.Equal(new RedrawEvent.CmdlinePos(2, 1), RedrawEvent.Decode("cmdline_pos", [V.Int(2), V.Int(1)]));
        Assert.Equal(new RedrawEvent.CmdlineHide(1, true), RedrawEvent.Decode("cmdline_hide", [V.Int(1), true]));
        Assert.Equal(new RedrawEvent.CmdlineSpecialChar("^", true, 1), RedrawEvent.Decode("cmdline_special_char", ["^", true, V.Int(1)]));
        var block = Assert.IsType<RedrawEvent.CmdlineBlockShow>(RedrawEvent.Decode("cmdline_block_show",
            [V.Array(Chunks((0, "function! Foo()")))]));
        Assert.Equal("function! Foo()", StyledText.Plain(block.Lines[0]));
        var history = Assert.IsType<RedrawEvent.MsgHistoryShow>(RedrawEvent.Decode("msg_history_show",
            [V.Array(V.Array("emsg", Chunks((0, "E1")), false)), true]));
        Assert.Equal("emsg", history.Entries[0].Kind);
        Assert.True(history.PrevCmd);
    }

    [Fact]
    public void MessagesStackReplaceAppendAndClear()
    {
        var m = new UiModel();
        m.Apply(Show("echo", "one", "1"));
        m.Apply(Show("emsg", "two", "2"));
        Assert.Equal(["one", "two"], m.Messages.Select(x => x.Text));
        var serial = m.Messages[1].Serial;
        // replace_last takes the most recent one's place; the others stay.
        m.Apply(Show("search_count", "[1/3]", "3", replaceLast: true));
        Assert.Equal(["one", "[1/3]"], m.Messages.Select(x => x.Text));
        Assert.NotEqual(serial, m.Messages[1].Serial);
        // :echon appends to the last one.
        m.Apply(Show("echo", "!", "4", append: true));
        Assert.Equal("[1/3]!", m.Messages[1].Text);
        // A message with the id of one on screen replaces it where it is.
        m.Apply(Show("progress", "50%", "nvim.bufwrite"));
        m.Apply(Show("progress", "100%", "nvim.bufwrite"));
        Assert.Equal(["one", "[1/3]!", "100%"], m.Messages.Select(x => x.Text));
        // :echo "" clears them, as does msg_clear.
        m.Apply(Show("empty", "", "-1"));
        Assert.Empty(m.Messages);
        m.Apply(Show("echo", "again", "5"));
        m.Apply(RedrawEvent.MsgClear.Instance);
        Assert.Empty(m.Messages);
    }

    [Fact]
    public void OnlyTheNewestMessagesAreKept()
    {
        var m = new UiModel();
        for (int i = 0; i < UiModel.MaxMessages + 5; i++) m.Apply(Show("echo", $"{i}", $"{i}"));
        Assert.Equal(UiModel.MaxMessages, m.Messages.Count);
        Assert.Equal("5", m.Messages[0].Text);
    }

    [Fact]
    public void CmdlinesNestByLevelAndTheConfirmQuestionGoesWithItsPrompt()
    {
        var m = new UiModel();
        var before = m.TextSnapshot();
        m.Apply(Show("confirm", "Save changes?", "1"));
        m.Apply(new RedrawEvent.CmdlineShow(new Cmdline([], 0, "", "[Y]es, (N)o: ", 0, 1)));
        m.Apply(new RedrawEvent.CmdlineSpecialChar("\"", true, 1));
        Assert.Equal("\"", m.Cmdline?.SpecialChar);
        m.Apply(new RedrawEvent.CmdlineShow(new Cmdline([new StyledChunk(0, "1+")], 2, "=", "", 0, 2)));
        Assert.Equal(2, m.Cmdlines.Count);
        Assert.Equal("=", m.Cmdline?.FirstChar);
        m.Apply(new RedrawEvent.CmdlinePos(1, 2));
        Assert.Equal(1, m.Snapshot().Cmdline?.Pos);
        m.Apply(new RedrawEvent.CmdlineHide(2, false));
        Assert.Equal(1, m.Cmdline?.Level);
        Assert.Single(m.Messages);
        m.Apply(new RedrawEvent.CmdlineHide(1, false));
        Assert.Null(m.Cmdline);
        Assert.Empty(m.Messages);
        Assert.Equal(before, m.TextSnapshot());
    }

    [Fact]
    public void ABlockCollectsLinesUntilHidden()
    {
        var m = new UiModel();
        m.Apply(new RedrawEvent.CmdlineBlockShow([[new StyledChunk(0, "function! Foo()")]]));
        m.Apply(new RedrawEvent.CmdlineBlockAppend([new StyledChunk(0, "  echo 1")]));
        Assert.Equal(2, m.Snapshot().CmdlineBlock.Count);
        m.Apply(RedrawEvent.CmdlineBlockHide.Instance);
        Assert.Empty(m.CmdlineBlock);
    }

    [Theory]
    [InlineData("abc", 2, 2)]
    [InlineData("é1", 2, 1)]
    [InlineData("é1", 3, 2)]
    [InlineData("😀x", 4, 2)]
    [InlineData("😀x", 5, 3)]
    [InlineData("ab", 9, 2)]
    public void TheCursorByteOffsetBecomesACharIndex(string text, int bytes, int index) =>
        Assert.Equal(index, new Cmdline([new StyledChunk(0, text)], bytes, ":", "", 0, 1).CursorIndex);

    [Fact]
    public void LinesSplitChunksAtNewlines()
    {
        var lines = StyledText.Lines([new StyledChunk(1, "a\nb"), new StyledChunk(2, "c\n")]);
        Assert.Equal(3, lines.Count);
        Assert.Equal([new StyledChunk(1, "b"), new StyledChunk(2, "c")], lines[1]);
        Assert.Empty(lines[2]);
    }

    [Theory]
    [InlineData("list_cmd", "x", true)]
    [InlineData("echo", "1\n2\n3\n4", true)]
    [InlineData("echo", "1\n2", false)]
    [InlineData("emsg", "E1", false)]
    public void LongMessagesGoToThePanel(string kind, string text, bool isLong) =>
        Assert.Equal(isLong, new Message(1, kind, [new StyledChunk(0, text)], "1", false).IsLong);

    [Fact]
    public void AttachAsksForExternalMessagesAndTheCmdline()
    {
        var options = NvimClient.AttachOptions(new NvimClient.Options { ExtMessages = true });
        Assert.Equal(true, options["ext_messages"]?.BoolValue);
        Assert.Equal(true, options["ext_cmdline"]?.BoolValue);
        Assert.Equal(true, NvimClient.AttachOptions(new NvimClient.Options { ExtCmdline = true })["ext_cmdline"]?.BoolValue);
        Assert.Null(NvimClient.AttachOptions(new NvimClient.Options())["ext_messages"]);
    }

    /// <summary>
    /// With ext_messages, errors, :ls, confirm prompts, input() and :messages
    /// arrive as msg and cmdline events, and nvim draws none of them into the grid.
    /// </summary>
    [Fact]
    public async Task MessagesAndTheCmdlineArriveAsEvents()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        var cancel = TestContext.Current.CancellationToken;

        using var client = new NvimClient(new NvimClient.Options
        {
            Spec = new(HostId.Windows, "", nvim),
            Columns = 40,
            Rows = 10,
            ExtraArguments = ["--clean", "-n"],
            AllowOlderNvim = true,
            ExtMessages = true,
        });
        var model = new UiModel();
        var flushed = new SemaphoreSlim(0);
        client.Redraw += batch =>
        {
            lock (model) model.Apply(batch);
            flushed.Release();
        };
        await client.StartAsync();
        Assert.Equal("", client.MessagesOwner);

        async Task<T> Until<T>(Func<UiModel, T> read, Func<T, bool> done)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                lock (model) { var value = read(model); if (done(value)) return value; }
                await flushed.WaitAsync(TimeSpan.FromSeconds(1), cancel);
            }
            lock (model) return read(model);
        }
        string Rows() { lock (model) return string.Join("\n", model.Grids[1].Rows.Select(r => string.Concat(r.Select(c => c.Text)))); }

        client.Input(":nosuchcmd");
        var cmdline = await Until(m => m.Cmdline, c => c?.Text == "nosuchcmd");
        Assert.Equal((":", 9), (cmdline?.FirstChar, cmdline?.Pos));
        Assert.DoesNotContain("nosuchcmd", Rows());
        client.Input("<CR>");
        var error = await Until(m => m.Messages.LastOrDefault(), x => x?.Kind == "emsg");
        Assert.Contains("E492", error?.Text);
        Assert.Equal(MessageLevel.Error, error?.Level);
        Assert.Null(model.Snapshot().Cmdline);
        Assert.DoesNotContain("E492", Rows());

        client.Input(":ls<CR>");
        var list = await Until(m => m.Messages.LastOrDefault(), x => x?.Kind == "list_cmd");
        Assert.True(list?.IsLong);

        client.Input("ix<Esc>:confirm qa<CR>");
        var prompt = await Until(m => m.Cmdline, c => c?.Prompt.Length > 0);
        Assert.Contains("(C)ancel", prompt?.Prompt);
        Assert.Contains(model.Snapshot().Messages, x => x.Kind == "confirm");
        client.Input("c");
        await Until(m => m.Cmdline, c => c is null);
        Assert.DoesNotContain(model.Snapshot().Messages, x => x.Kind == "confirm");

        client.Input(":messages<CR>");
        var history = await Until(m => m.MessageHistory, h => h is not null);
        Assert.Contains(history!.Value.Entries, x => x.Kind == "emsg");

        client.Input("qq");
        Assert.Equal("recording @q", await Until(m => StyledText.Plain(m.Showmode), s => s.Length > 0));
        client.Input("q");

        client.Terminate();
    }
}

public class MessagesOwnerTests
{
    /// <summary>A config that loads noice.nvim takes over messages, and the client hears of it.</summary>
    [Fact]
    public async Task TheClientHearsWhenNoiceIsLoaded()
    {
        var nvim = NvimLocator.Find();
        Assert.SkipWhen(nvim is null, "no nvim on PATH");
        using var client = new NvimClient(new NvimClient.Options
        {
            Spec = new(HostId.Windows, "", nvim),
            Columns = 40,
            Rows = 10,
            ExtraArguments = ["--clean", "-n", "--cmd", "lua package.loaded.noice = {}"],
            AllowOlderNvim = true,
            ExtMessages = true,
        });
        var owner = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.MessagesOwnerChanged += o => owner.TrySetResult(o);
        await client.StartAsync();
        var result = client.MessagesOwner == "noice"
            ? "noice"
            : await owner.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("noice", result);
        Assert.Equal("noice", client.MessagesOwner);
        client.Terminate();
    }
}
