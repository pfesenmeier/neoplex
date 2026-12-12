using System.Text;
using Neoplex.Core.Replay;

namespace Neoplex.Core.Tests;

/// <summary>
/// The Mac app's recordings in fixtures/replay, replayed into the C# model.
/// Each must give the same text as nvim's own screen (.screen) and a
/// byte-identical .snapshot to the Swift model (docs/windows.md, Conformance).
/// </summary>
public class ReplayFixtureTests
{
    public static IEnumerable<object[]> Recordings() =>
        Directory.GetFiles(TestPaths.Fixtures, "*.nvrec").Order().Select(p => new object[] { Path.GetFileName(p) });

    [Fact]
    public void FixturesExist() => Assert.NotEmpty(Recordings());

    [Theory]
    [MemberData(nameof(Recordings))]
    public void ReplaysToNvimsScreen(string name)
    {
        var model = Replayer.ReplayModel(Recording.Read(Path.Combine(TestPaths.Fixtures, name)));
        var grid = model.Grids[1];
        var rows = grid.Rows.Select(row => string.Concat(row.Select(c => c.Text)));
        var expected = File.ReadAllText(Path.ChangeExtension(Path.Combine(TestPaths.Fixtures, name), ".screen"), Encoding.UTF8);
        Assert.Equal(expected, string.Join("\n", rows) + "\n");
    }

    [Theory]
    [MemberData(nameof(Recordings))]
    public void ReplaysToTheSwiftSnapshot(string name)
    {
        var model = Replayer.ReplayModel(Recording.Read(Path.Combine(TestPaths.Fixtures, name)));
        var expected = File.ReadAllBytes(Path.ChangeExtension(Path.Combine(TestPaths.Fixtures, name), ".snapshot"));
        var actual = Encoding.UTF8.GetBytes(model.TextSnapshot());
        Assert.Equal(Encoding.UTF8.GetString(expected), Encoding.UTF8.GetString(actual));
        Assert.True(expected.AsSpan().SequenceEqual(actual), "snapshot differs byte for byte");
    }
}

internal static class TestPaths
{
    /// <summary>The repo root: the first parent of the test binary that holds Package.swift.</summary>
    public static string RepoRoot { get; } = FindRoot();

    public static string Fixtures => Path.Combine(RepoRoot, "fixtures", "replay");

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Package.swift"))) return dir.FullName;
        throw new InvalidOperationException("repo root (Package.swift) not found above " + AppContext.BaseDirectory);
    }
}
