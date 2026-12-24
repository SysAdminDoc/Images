using System.IO;
using Microsoft.Extensions.Logging;
using Wasmtime;

namespace Images.Services;

public sealed record WasmDecodedImage(int Width, int Height, byte[] Bgra);

/// <summary>
/// Paranoid Mode prototype: decodes still WebP files with libwebp compiled to WebAssembly
/// (<c>Codecs\WasmDecoders\webp.wasm</c>, built by <c>scripts/Build-WebpWasm.ps1</c>). The module
/// must import nothing, so it has no files, network, clock or host calls; every decode gets a fresh
/// instance with a capped linear memory and a time limit, and a decoder memory bug can only damage
/// that instance's own memory.
/// </summary>
public static class WasmDecodeSandbox
{
    private const long MemoryLimitBytes = 1L << 30;
    private const int EpochMilliseconds = 50;
    private static readonly TimeSpan DecodeLimit = TimeSpan.FromSeconds(20);
    private static readonly ILogger LogSink = Log.Get("Images.WasmSandbox");
    private static readonly object LoadSync = new();
    private static volatile bool _enabled;
    private static Engine? _engine;
    private static Module? _module;
    private static string? _loadedPath;
    private static Timer? _epochTimer;

    /// <summary>Set from Settings > Advanced.</summary>
    public static bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    /// <summary>Points the sandbox at another module; for tests and the benchmark.</summary>
    public static string? ModuleOverride { get; set; }

    public static string ModulePath
        => ModuleOverride ?? Path.Combine(AppContext.BaseDirectory, "Codecs", "WasmDecoders", "webp.wasm");

    public static bool IsAvailable => File.Exists(ModulePath);

    public static bool IsActive => Enabled && IsAvailable;

    /// <summary>
    /// The decoded picture, or null when the file is an animation (left to the normal path).
    /// Throws <see cref="InvalidDataException"/> when libwebp rejects the file and
    /// <see cref="TrapException"/> when the module faults or runs past the time limit.
    /// </summary>
    public static WasmDecodedImage? TryDecode(ReadOnlySpan<byte> data)
    {
        var (engine, module) = Load();
        using var store = new Store(engine);
        store.SetLimits(memorySize: MemoryLimitBytes);
        store.SetEpochDeadline((ulong)(DecodeLimit.TotalMilliseconds / EpochMilliseconds));

        var instance = new Instance(store, module);
        instance.GetAction("_initialize")?.Invoke();
        var memory = instance.GetMemory("memory") ?? throw new InvalidDataException("The WebP module has no memory export.");
        var malloc = instance.GetFunction<int, int>("wd_malloc") ?? throw MissingExport("wd_malloc");
        var info = instance.GetFunction<int, int, int, int, int, int>("wd_info") ?? throw MissingExport("wd_info");
        var decode = instance.GetFunction<int, int, int, int, int>("wd_decode") ?? throw MissingExport("wd_decode");

        var input = malloc(data.Length);
        var scratch = malloc(16);
        if (input == 0 || scratch == 0)
            throw new InvalidDataException("The WebP module ran out of memory for the file.");
        data.CopyTo(memory.GetSpan(input, data.Length));

        if (info(input, data.Length, scratch, scratch + 4, scratch + 8) == 0)
            throw new InvalidDataException("libwebp doesn't recognize the file as WebP.");
        if (memory.ReadInt32(scratch + 8) != 0)
            return null;

        var pixels = decode(input, data.Length, scratch, scratch + 4);
        if (pixels == 0)
            throw new InvalidDataException("libwebp couldn't decode the file.");

        var width = memory.ReadInt32(scratch);
        var height = memory.ReadInt32(scratch + 4);
        var length = checked(width * height * 4);
        return new WasmDecodedImage(width, height, memory.GetSpan(pixels, length).ToArray());
    }

    private static (Engine Engine, Module Module) Load()
    {
        lock (LoadSync)
        {
            var path = ModulePath;
            if (_engine is not null && _module is not null && string.Equals(path, _loadedPath, StringComparison.OrdinalIgnoreCase))
                return (_engine, _module);

            _module?.Dispose();
            _engine ??= new Engine(new Config().WithEpochInterruption(true));
            _epochTimer ??= new Timer(_ => _engine.IncrementEpoch(), null, EpochMilliseconds, EpochMilliseconds);

            var module = Module.FromFile(_engine, path);
            // Anything the module imports would be a door out of the sandbox, so none is allowed.
            var importCount = module.Imports.Count;
            if (importCount != 0)
            {
                module.Dispose();
                throw new InvalidDataException($"The WebP module asks for {importCount} imports; a sandboxed decoder may have none.");
            }

            _module = module;
            _loadedPath = path;
            LogSink.LogInformation("Loaded the WebP sandbox module {Path}", path);
            return (_engine, _module);
        }
    }

    private static InvalidDataException MissingExport(string name) => new($"The WebP module has no {name} export.");
}
