using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;
using Neoplex.Benchmarks;

// dotnet run -c Release --project windows/tools/Neoplex.Benchmarks              run every benchmark
// dotnet run -c Release --project windows/tools/Neoplex.Benchmarks -- --filter '*Decode*'
// dotnet run -c Release --project windows/tools/Neoplex.Benchmarks -- record    re-record the input
if (args is ["record", ..])
    return await ScrollRecorder.RunAsync(args.Length > 1 ? args[1] : Paths.Recording);

if (!File.Exists(Paths.Recording))
{
    Console.Error.WriteLine($"no recording at {Paths.Recording}; make one with the 'record' argument");
    return 1;
}
// In process: BenchmarkDotNet 0.15 can't generate a project for net11.0 yet.
// That also means the build is the one `dotnet run -c Release` made.
var config = DefaultConfig.Instance.AddJob(Job.Default.WithToolchain(InProcessEmitToolchain.Instance).AsDefault());
var summaries = BenchmarkSwitcher.FromAssembly(typeof(RedrawBenchmarks).Assembly)
    .Run(args.Length == 0 ? ["--filter", "*"] : args, config);
return summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)) ? 1 : 0;

namespace Neoplex.Benchmarks
{
    internal static class Paths
    {
        /// <summary>fixtures/bench/scroll-large.nvrec, found by walking up from the binary or the working directory.</summary>
        public static string Recording { get; } = Find();

        private static string Find()
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            {
                for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                {
                    var candidate = Path.Combine(dir.FullName, "fixtures", "bench", "scroll-large.nvrec");
                    if (File.Exists(candidate) || Directory.Exists(Path.Combine(dir.FullName, "fixtures", "replay")))
                        return candidate;
                }
            }
            return Path.GetFullPath(Path.Combine("fixtures", "bench", "scroll-large.nvrec"));
        }
    }
}
