using Neoplex.Core.Replay;

namespace Neoplex.Core.Tests;

public class RecordingTests
{
    [Fact]
    public void AWrittenRecordingReadsBackTheSame()
    {
        var path = Path.Combine(Path.GetTempPath(), $"neoplex-{Guid.NewGuid():N}.nvrec");
        try
        {
            byte[] fromNvim = [0x93, 0x02, 0xA6, .. "redraw"u8, 0x90];
            byte[] toNvim = [0x94, 0x00, 0x01, 0xAA, .. "nvim_input"u8, 0x91, 0xA1, (byte)'j'];
            using (var writer = new RecordingWriter(path))
            {
                writer.Record(Recording.Direction.FromNvim, fromNvim);
                writer.Record(Recording.Direction.ToNvim, toNvim.AsSpan());
                writer.Record(Recording.Direction.FromNvim, ReadOnlySpan<byte>.Empty);
                writer.MarkConnection("\\\\.\\pipe\\nvim.1234.0");
                // A slice of a larger buffer, as the reader thread passes it.
                writer.Record(Recording.Direction.FromNvim, new byte[] { 9, 9, 1, 2, 3, 9 }.AsSpan(2, 3));
            }

            var entries = Recording.Read(path);
            Assert.Equal(
                [Recording.Direction.FromNvim, Recording.Direction.ToNvim, Recording.Direction.FromNvim,
                 Recording.Direction.Connection, Recording.Direction.FromNvim],
                entries.Select(e => e.Direction));
            Assert.Equal(fromNvim, entries[0].Bytes);
            Assert.Equal(toNvim, entries[1].Bytes);
            Assert.Empty(entries[2].Bytes);
            Assert.Equal("\\\\.\\pipe\\nvim.1234.0"u8.ToArray(), entries[3].Bytes);
            Assert.Equal([1, 2, 3], entries[4].Bytes);
            Assert.True(entries.Zip(entries.Skip(1)).All(p => p.First.Timestamp <= p.Second.Timestamp));

            // Byte for byte the same file as Recording.Encode builds from the entries.
            byte[] expected = [.. Recording.Magic, .. entries.SelectMany(Recording.Encode)];
            Assert.Equal(expected, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
