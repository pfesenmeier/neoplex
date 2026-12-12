#:project ../src/Neoplex.Core/Neoplex.Core.csproj

using Neoplex.Core.Replay;
using Neoplex.Core.Rpc;

// dotnet run tools/neoplex-replay.cs -- session.nvrec          the grid snapshot the recording ends with
// dotnet run tools/neoplex-replay.cs -- --sent session.nvrec   every request and notification the UI sent to nvim
bool sent = args.Length == 2 && args[0] == "--sent";
if (args.Length != (sent ? 2 : 1))
{
    Console.Error.WriteLine("usage: neoplex-replay [--sent] <session.nvrec>");
    return 2;
}
try
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    var entries = Recording.Read(args[^1]);
    if (!sent)
    {
        Console.Write(Replayer.ReplayModel(entries).TextSnapshot());
        return 0;
    }
    foreach (var m in Replayer.Messages(entries))
    {
        if (m.Direction != Recording.Direction.ToNvim) continue;
        var line = m.Rpc switch
        {
            RpcMessage.Request r => $"{r.Method} [{string.Join(", ", r.Params)}]",
            RpcMessage.Notification n => $"notify {n.Method} [{string.Join(", ", n.Params)}]",
            RpcMessage.Response r => $"response {r.Id}",
            _ => "",
        };
        Console.WriteLine($"{m.Timestamp / 1_000_000,8}ms {line}");
    }
    return 0;
}
catch (Exception e) when (e is IOException or Recording.ReadException or RpcException)
{
    Console.Error.WriteLine($"neoplex-replay: {e.Message}");
    return 1;
}
