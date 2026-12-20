using System.Diagnostics;
using PaperlessAgent.Core.Indexing;
using PaperlessAgent.Tests.Support;
using Xunit.Abstractions;

namespace PaperlessAgent.Tests.Performance;

/// <summary>Runs only when <c>PAPERLESS_AGENT_PERF=1</c> (slow; numbers go into the PR).</summary>
public sealed class PerfFactAttribute : FactAttribute
{
    public PerfFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("PAPERLESS_AGENT_PERF") != "1")
        {
            Skip = "Set PAPERLESS_AGENT_PERF=1 to run resource measurements.";
        }
    }
}

/// <summary>Idle CPU and memory with 100,000 indexed files (#17).</summary>
public sealed class ResourceUsageTests(ITestOutputHelper output)
{
    private const int Files = 100_000;

    [PerfFact]
    public async Task IdleCpuAndMemoryWith100kFiles()
    {
        var setup = Stopwatch.StartNew();
        await using var f = await EngineFixture.StartAsync(beforeStart: fx =>
        {
            for (var i = 0; i < Files; i++)
            {
                var path = Path.Combine(fx.ShareRoot, $"y{i % 20:00}", $"m{i % 12:00}", $"doc{i:000000}.pdf");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
            }
        }, startEngine: false);
        output.WriteLine($"created {Files} files in {setup.Elapsed}");

        var scan = Stopwatch.StartNew();
        await f.Engine.StartAsync();
        await f.ConnectedAsync();
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().Shares[0].IndexState == ShareIndexState.Ready && f.Engine.GetStatus().Shares[0].Files == Files, seconds: 600);
        output.WriteLine($"initial scan: {scan.Elapsed}");
        await EngineFixture.WaitUntilAsync(() => f.Engine.GetStatus().PendingHashes == 0, seconds: 1800);
        output.WriteLine($"scan + hashing: {scan.Elapsed}");

        // Let the agent settle, then measure an idle window.
        await Task.Delay(TimeSpan.FromSeconds(5));
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(30));
        process.Refresh();
        var cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds / wall.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100;
        var managed = GC.GetTotalMemory(forceFullCollection: true) / (1024.0 * 1024);
        var workingSet = process.WorkingSet64 / (1024.0 * 1024);
        var db = new FileInfo(f.Paths.IndexDatabase).Length / (1024.0 * 1024);
        output.WriteLine($"idle CPU (whole test process, all cores): {cpu:0.00} %");
        output.WriteLine($"managed heap: {managed:0.0} MiB, working set (incl. test host): {workingSet:0.0} MiB, index.db: {db:0.0} MiB");

        Assert.True(cpu < 1, $"idle CPU {cpu:0.00} %");
        Assert.True(managed < 100, $"managed heap {managed:0.0} MiB");
    }
}
