using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Images.Benchmarks;

// Images.Benchmarks compares Magick.NET, the engine the app ships, with NetVips (libvips) on the
// app's batch work. Every timed run is its own child process, so neither engine warms a cache or
// a heap for the other, and each run reports its own peak memory.
//
//   prepare <inputDir> <thumbFiles> <batchFiles> <tiffEdge>
//   suite   <inputDir> <workDir> <runs> <batchConcurrency>
//   run     <engine> <workload> <inputDir> <outputDir> <batchConcurrency>
//   quality <inputDir> <workDir> <samples>
//   formats <workDir>
//   webp-prepare <fixtureDir>
//   webp    <fixtureDir> <webp.wasm> <Images.DecodeHost.exe> <runs>

Images.Services.DecodeHostPool.AllowInProcessDecodeForTests = true;
try
{
    return args switch
    {
        ["prepare", var input, var thumbs, var batch, var edge] =>
            Inputs.Prepare(input, Number(thumbs), Number(batch), Number(edge)),
        ["suite", var input, var work, var runs, var concurrency] =>
            Suite(input, work, Number(runs), Number(concurrency)),
        ["run", var engine, var workload, var input, var output, var concurrency] =>
            RunOnce(engine, workload, input, output, Number(concurrency)),
        ["quality", var input, var work, var samples] => Quality.Run(input, work, Number(samples)),
        ["formats", var work] => Formats.Check(work),
        ["webp-prepare", var fixtures] => WebpSandbox.Prepare(fixtures),
        ["webp", var fixtures, var module, var host, var runs] => WebpSandbox.Run(fixtures, module, host, Number(runs)),
        _ => Usage(),
    };
}
catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or FormatException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static int Number(string text) => int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

static int Usage()
{
    Console.Error.WriteLine("Usage: Images.Benchmarks prepare <inputDir> <thumbFiles> <batchFiles> <tiffEdge>");
    Console.Error.WriteLine("       Images.Benchmarks suite <inputDir> <workDir> <runs> <batchConcurrency>");
    Console.Error.WriteLine("       Images.Benchmarks run <engine> <workload> <inputDir> <outputDir> <batchConcurrency>");
    Console.Error.WriteLine("       Images.Benchmarks quality <inputDir> <workDir> <samples>");
    Console.Error.WriteLine("       Images.Benchmarks formats <workDir>");
    Console.Error.WriteLine("       Images.Benchmarks webp-prepare <fixtureDir>");
    Console.Error.WriteLine("       Images.Benchmarks webp <fixtureDir> <webp.wasm> <Images.DecodeHost.exe> <runs>");
    return 64;
}

static int RunOnce(string engine, string workload, string input, string output, int concurrency)
{
    // The app's logs and settings go under the run's own folder, never the signed-in profile.
    if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("IMAGES_DATA_ROOT")))
        Environment.SetEnvironmentVariable("IMAGES_DATA_ROOT", Path.Combine(output, ".data"));
    Directory.CreateDirectory(output);

    // Each engine loads its native library before the clock starts.
    var engineInfo = Workloads.Warm(engine);
    using var self = Process.GetCurrentProcess();
    var cpuBefore = self.TotalProcessorTime;
    var clock = Stopwatch.StartNew();
    var produced = Workloads.Run(engine, workload, input, output, concurrency);
    clock.Stop();
    self.Refresh();

    var result = new RunResult(
        engine,
        workload,
        engineInfo,
        clock.Elapsed.TotalMilliseconds,
        (self.TotalProcessorTime - cpuBefore).TotalMilliseconds,
        self.PeakWorkingSet64,
        self.PeakPagedMemorySize64,
        produced.Files,
        produced.Bytes);
    Console.Out.WriteLine(JsonSerializer.Serialize(result));
    return 0;
}

static int Suite(string input, string work, int runs, int concurrency)
{
    var self = Environment.ProcessPath ?? throw new InvalidOperationException("The benchmark cannot find its own exe.");
    Directory.CreateDirectory(work);
    (string Workload, string[] Engines)[] plan =
    [
        ("thumbs", ["magick", "magick-hint", "vips"]),
        ("resize", ["magick", "vips"]),
        ("pyramid", ["magick", "vips"]),
        ("batch", ["magick", "vips"]),
    ];

    Console.WriteLine($"machine: {Environment.ProcessorCount} logical processors; {Load.Take(sampleMs: 0)}");
    var results = new List<(RunResult Result, Load Load)>();
    var failures = new List<(string Workload, string Engine, int Run, string Reason)>();
    for (var run = 1; run <= runs; run++)
    {
        foreach (var (workload, engines) in plan)
        {
            // Alternate the order so drift in the neighbours' load does not always favour one engine.
            foreach (var engine in run % 2 == 0 ? Enumerable.Reverse(engines) : engines)
            {
                var load = Load.Take(sampleMs: 1000);
                var output = Path.Combine(work, $"{workload}-{engine}-{run}");
                if (Directory.Exists(output))
                    Directory.Delete(output, recursive: true);

                // An engine that cannot do a job at this size is a result, not a reason to stop.
                RunResult result;
                try
                {
                    result = RunChild(self, engine, workload, input, output, concurrency, Path.Combine(work, "data"));
                }
                catch (InvalidOperationException ex)
                {
                    failures.Add((workload, engine, run, ex.Message));
                    Console.WriteLine($"run {run} {workload,-8} {engine,-12} failed: {ex.Message}  | before: {load}");
                    if (Directory.Exists(output))
                        Directory.Delete(output, recursive: true);
                    continue;
                }

                Directory.Delete(output, recursive: true);
                results.Add((result, load));
                Console.WriteLine(
                    $"run {run} {workload,-8} {engine,-12} {result.WallMs,9:F0} ms  cpu {result.CpuMs,9:F0} ms  " +
                    $"peak private {Mb(result.PeakPrivateBytes),5} MB  peak ws {Mb(result.PeakWorkingSetBytes),5} MB  " +
                    $"files {result.Files}  out {Mb(result.Bytes)} MB  | before: {load}");
            }
        }
    }

    Console.WriteLine();
    Console.WriteLine("| Workload | Engine | Min wall ms | CPU ms (that run) | Peak private MB (max) | Peak working set MB (max) | Files | Output MB |");
    Console.WriteLine("|---|---|---:|---:|---:|---:|---:|---:|");
    foreach (var group in results.GroupBy(r => (r.Result.Workload, r.Result.Engine)))
    {
        var fastest = group.MinBy(r => r.Result.WallMs).Result;
        Console.WriteLine(
            $"| {group.Key.Workload} | {group.Key.Engine} | {fastest.WallMs:F0} | {fastest.CpuMs:F0} | " +
            $"{Mb(group.Max(r => r.Result.PeakPrivateBytes))} | {Mb(group.Max(r => r.Result.PeakWorkingSetBytes))} | " +
            $"{fastest.Files} | {Mb(fastest.Bytes)} |");
    }

    foreach (var group in failures.GroupBy(f => (f.Workload, f.Engine)))
        Console.WriteLine($"| {group.Key.Workload} | {group.Key.Engine} | failed in {group.Count()} of {runs} runs: {group.First().Reason} | | | | | |");

    var loads = results.Select(r => r.Load).ToList();
    Console.WriteLine();
    Console.WriteLine(
        $"load before each run: available {loads.Min(l => l.AvailableMb)}-{loads.Max(l => l.AvailableMb)} MB, " +
        $"commit headroom {loads.Min(l => l.CommitHeadroomMb)}-{loads.Max(l => l.CommitHeadroomMb)} MB, " +
        $"busy CPU {loads.Min(l => l.CpuBusyPercent):F0}-{loads.Max(l => l.CpuBusyPercent):F0}%");
    Console.WriteLine($"engines: {string.Join("; ", results.Select(r => $"{r.Result.Engine}={r.Result.EngineInfo}").Distinct())}");
    return 0;
}

static RunResult RunChild(string self, string engine, string workload, string input, string output, int concurrency, string dataRoot)
{
    var start = new ProcessStartInfo(self)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    foreach (var argument in new[] { "run", engine, workload, input, output, concurrency.ToString(CultureInfo.InvariantCulture) })
        start.ArgumentList.Add(argument);
    start.Environment["IMAGES_DATA_ROOT"] = dataRoot;

    using var child = Process.Start(start) ?? throw new InvalidOperationException("The benchmark child did not start.");
    var errors = child.StandardError.ReadToEndAsync();
    var lines = child.StandardOutput.ReadToEnd();
    child.WaitForExit();
    if (child.ExitCode != 0)
        throw new InvalidOperationException($"{workload}/{engine} exited {child.ExitCode}: {errors.Result.Trim()}");

    var last = lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1];
    return JsonSerializer.Deserialize<RunResult>(last)
           ?? throw new InvalidOperationException($"{workload}/{engine} printed no result.");
}

static long Mb(long bytes) => bytes / (1024 * 1024);

internal sealed record RunResult(
    string Engine,
    string Workload,
    string EngineInfo,
    double WallMs,
    double CpuMs,
    long PeakWorkingSetBytes,
    long PeakPrivateBytes,
    int Files,
    long Bytes);
