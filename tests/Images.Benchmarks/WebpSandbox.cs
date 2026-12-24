using System.Diagnostics;
using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Benchmarks;

/// <summary>
/// Paranoid Mode measurement: still WebP decodes through Magick.NET (the app's path), through
/// libwebp compiled to WebAssembly (WasmDecodeSandbox) and through the decode host process. Each
/// fixture is decoded <c>runs</c> times per engine after one warm-up and the fastest time is kept;
/// the sandbox's pixels are compared with Magick.NET's.
/// </summary>
internal static class WebpSandbox
{
    public static int Prepare(string directory)
    {
        Directory.CreateDirectory(directory);
        (string Name, int Edge, bool Lossless, bool Alpha)[] plan =
        [
            ("photo-0256-lossy", 256, false, false), ("photo-0256-lossless", 256, true, false),
            ("photo-0512-lossy", 512, false, false), ("photo-0512-alpha", 512, false, true),
            ("photo-0800-lossy", 800, false, false), ("photo-0800-lossless", 800, true, false),
            ("photo-1024-lossy", 1024, false, false), ("photo-1024-alpha", 1024, false, true),
            ("photo-1280-lossy", 1280, false, false), ("photo-1280-lossless", 1280, true, true),
            ("photo-1600-lossy", 1600, false, false), ("photo-1600-alpha", 1600, false, true),
            ("photo-2048-lossy", 2048, false, false), ("photo-2048-lossless", 2048, true, false),
            ("photo-2560-lossy", 2560, false, false), ("photo-2560-alpha", 2560, false, true),
            ("photo-3000-lossy", 3000, false, false), ("photo-3000-lossless", 3000, true, false),
            ("photo-4000-lossy", 4000, false, false), ("photo-4000-alpha", 4000, false, true),
        ];

        var seed = 1;
        foreach (var (name, edge, lossless, alpha) in plan)
        {
            // A plasma fractal has photo-like detail at every scale; the alpha cases fade out.
            MagickNET.SetRandomSeed((ulong)seed++);
            using var image = new MagickImage("plasma:fractal", new MagickReadSettings { Width = (uint)edge, Height = (uint)(edge * 3 / 4) });
            if (alpha)
            {
                using var mask = new MagickImage("gradient:white-black", (uint)edge, (uint)(edge * 3 / 4));
                image.HasAlpha = true;
                image.Composite(mask, CompositeOperator.CopyAlpha);
            }

            image.Settings.SetDefine(MagickFormat.WebP, "lossless", lossless ? "true" : "false");
            image.Quality = 85;
            image.Write(Path.Combine(directory, name + ".webp"), MagickFormat.WebP);
        }

        Console.WriteLine($"wrote {plan.Length} WebP fixtures to {directory}");
        return 0;
    }

    public static int Run(string directory, string modulePath, string hostPath, int runs)
    {
        WasmDecodeSandbox.ModuleOverride = Path.GetFullPath(modulePath);
        using var pool = new DecodeHostPool(hostPath, maxHosts: 1);
        var files = Directory.GetFiles(directory, "*.webp").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        Console.WriteLine($"{"file",-22} {"pixels",11} {"magick ms",10} {"wasm ms",9} {"host ms",9} {"wasm/magick",12} {"max diff",9}");

        double magickTotal = 0, wasmTotal = 0, hostTotal = 0;
        foreach (var file in files)
        {
            var bytes = File.ReadAllBytes(file);
            var magick = Fastest(runs, () => DecodeWithMagick(file));
            var wasm = Fastest(runs, () => WasmDecodeSandbox.TryDecode(bytes) ?? throw new InvalidDataException("animated"));
            var host = Fastest(runs, () => pool.Decode(file, DecodeHostPool.MaxEdge));

            var difference = MaxDifference(magick.Result, wasm.Result.Bgra);
            magickTotal += magick.Ms;
            wasmTotal += wasm.Ms;
            hostTotal += host.Ms;
            Console.WriteLine(
                $"{Path.GetFileNameWithoutExtension(file),-22} {wasm.Result.Width * wasm.Result.Height,11:N0} {magick.Ms,10:F1} {wasm.Ms,9:F1} {host.Ms,9:F1} {wasm.Ms / magick.Ms,12:F2} {difference,9}");
        }

        Console.WriteLine($"{"total",-22} {"",11} {magickTotal,10:F1} {wasmTotal,9:F1} {hostTotal,9:F1} {wasmTotal / magickTotal,12:F2}");
        return 0;
    }

    private static byte[] DecodeWithMagick(string file)
    {
        using var image = new MagickImage(file);
        return image.GetPixelsUnsafe().ToByteArray(PixelMapping.BGRA) ?? [];
    }

    private static (T Result, double Ms) Fastest<T>(int runs, Func<T> decode)
    {
        var result = decode();
        var best = double.MaxValue;
        for (var i = 0; i < runs; i++)
        {
            var clock = Stopwatch.StartNew();
            result = decode();
            best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
        }

        return (result, best);
    }

    private static int MaxDifference(byte[] expected, byte[] actual)
    {
        if (expected.Length != actual.Length)
            return -1;

        var max = 0;
        for (var i = 0; i < expected.Length; i++)
        {
            // Fully transparent pixels carry no colour, so only their alpha is compared.
            if (i % 4 != 3 && expected[i - i % 4 + 3] == 0 && actual[i - i % 4 + 3] == 0)
                continue;
            max = Math.Max(max, Math.Abs(expected[i] - actual[i]));
        }

        return max;
    }
}
