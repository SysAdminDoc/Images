using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace Images.Scripting;

/// <summary>A line the viewer sends: compile a script, or run it on one picture.</summary>
public sealed class ScriptHostRequest
{
    public string Type { get; set; } = "";
    public string? ScriptName { get; set; }
    public string? Source { get; set; }
    public string? FileName { get; set; }
    public string? CopyPath { get; set; }
    public string? PixelsPath { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? OutputPixelsPath { get; set; }
    public Dictionary<string, string>? Metadata { get; set; }
}

public sealed class ScriptCompileError
{
    public int Line { get; set; }
    public int Column { get; set; }
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>A line the host answers with.</summary>
public sealed class ScriptHostReply
{
    public string Type { get; set; } = "";
    public bool Ok { get; set; }
    public List<ScriptCompileError>? Errors { get; set; }
    public string? Error { get; set; }
    public int? ErrorLine { get; set; }
    public bool OutOfMemory { get; set; }
    public bool PixelsChanged { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? NewName { get; set; }
    public List<string>? Log { get; set; }
}

/// <summary>
/// Reads one JSON request per line and answers each with one JSON line. The first request
/// compiles the script; each later one runs it on one picture. The viewer starts the host in its
/// job object inside the offline AppContainer, so a script has no network and reaches only the
/// folders opened to it, and the viewer can end it at any time.
/// </summary>
public static class ScriptHostServer
{
    public const int MaxErrors = 10;
    public const int MaxPixels = 100_000_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static int Run(TextReader input, TextWriter output)
    {
        ScriptRunner<object>? script = null;
        string scriptName = "script.csx";
        while (input.ReadLine() is { } line)
        {
            ScriptHostRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<ScriptHostRequest>(line, Json);
            }
            catch (JsonException)
            {
                return 2;
            }

            if (request is null)
                return 2;

            switch (request.Type)
            {
                case "compile":
                    scriptName = string.IsNullOrWhiteSpace(request.ScriptName) ? scriptName : request.ScriptName;
                    var compiled = Compile(request.Source ?? "", scriptName, out script);
                    Write(output, compiled);
                    break;
                case "run" when script is not null:
                    var reply = RunOne(script, scriptName, request);
                    Write(output, reply);
                    // Memory is not to be trusted after this; the viewer starts a fresh host.
                    if (reply.OutOfMemory)
                        return 3;
                    break;
                default:
                    Write(output, new ScriptHostReply { Type = "done", Error = "The script was not compiled." });
                    break;
            }
        }

        return 0;
    }

    public static ScriptHostReply Compile(string source, string scriptName, out ScriptRunner<object>? runner)
    {
        runner = null;
        var options = ScriptOptions.Default
            .WithFilePath(scriptName)
            .WithFileEncoding(System.Text.Encoding.UTF8)
            .WithEmitDebugInformation(true)
            .WithOptimizationLevel(OptimizationLevel.Release)
            .AddReferences(typeof(IImageContext).Assembly, typeof(Enumerable).Assembly)
            .AddImports("System", "System.Collections.Generic", "System.Globalization", "System.IO", "System.Linq", "System.Text", "Images.Scripting");

        var script = CSharpScript.Create<object>(source, options, typeof(ScriptGlobals));
        ImmutableArray<Diagnostic> diagnostics = script.Compile();
        var errors = diagnostics
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Take(MaxErrors)
            .Select(diagnostic =>
            {
                var position = diagnostic.Location.GetLineSpan().StartLinePosition;
                return new ScriptCompileError
                {
                    Line = position.Line + 1,
                    Column = position.Character + 1,
                    Code = diagnostic.Id,
                    Message = diagnostic.GetMessage(CultureInfo.InvariantCulture),
                };
            })
            .ToList();
        if (errors.Count > 0)
            return new ScriptHostReply { Type = "compiled", Errors = errors };

        runner = script.CreateDelegate();
        return new ScriptHostReply { Type = "compiled", Ok = true };
    }

    private static ScriptHostReply RunOne(ScriptRunner<object> script, string scriptName, ScriptHostRequest request)
    {
        var context = new ImageContext(request);
        try
        {
            script(new ScriptGlobals(context)).GetAwaiter().GetResult();
            context.Commit(request.OutputPixelsPath);
        }
        catch (OutOfMemoryException)
        {
            return new ScriptHostReply { Type = "done", Error = "The script ran out of memory.", OutOfMemory = true, Log = context.Lines };
        }
        catch (Exception ex)
        {
            var failure = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            return new ScriptHostReply
            {
                Type = "done",
                Error = $"{failure.GetType().Name}: {failure.Message}",
                ErrorLine = LineIn(failure, scriptName),
                Log = context.Lines,
            };
        }

        return new ScriptHostReply
        {
            Type = "done",
            Ok = true,
            PixelsChanged = context.PixelsChanged,
            Width = context.Width,
            Height = context.Height,
            NewName = context.NewName,
            Log = context.Lines,
        };
    }

    private static int? LineIn(Exception exception, string scriptName)
    {
        foreach (var frame in new StackTrace(exception, fNeedFileInfo: true).GetFrames())
        {
            if (string.Equals(frame.GetFileName(), scriptName, StringComparison.OrdinalIgnoreCase) && frame.GetFileLineNumber() > 0)
                return frame.GetFileLineNumber();
        }

        return null;
    }

    private static void Write(TextWriter output, ScriptHostReply reply)
    {
        output.Write(JsonSerializer.Serialize(reply, Json));
        output.Write('\n');
        output.Flush();
    }

    private sealed class ImageContext(ScriptHostRequest request) : IImageContext
    {
        private const int MaxLogLines = 50;
        private const int MaxLogChars = 500;
        private byte[]? _pixels;
        private bool _changed;

        public string FileName { get; } = request.FileName ?? "";
        public string TempCopyPath { get; } = request.CopyPath ?? "";
        public int Width { get; private set; } = request.Width;
        public int Height { get; private set; } = request.Height;
        public IReadOnlyDictionary<string, string> Metadata { get; } =
            new Dictionary<string, string>(request.Metadata ?? [], StringComparer.OrdinalIgnoreCase);
        public string? NewName { get; set; }
        public bool PixelsChanged => _changed;
        public List<string> Lines { get; } = [];

        // Each call reads a fresh copy, so the picture's pixels are held only while the script holds them.
        public byte[] GetPixels() => _pixels is null ? ReadInput() : (byte[])_pixels.Clone();

        public void SetPixels(int width, int height, byte[] bgra)
        {
            ArgumentNullException.ThrowIfNull(bgra);
            ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
            ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
            if ((long)width * height > MaxPixels)
                throw new ArgumentException($"A picture can have at most {MaxPixels:N0} pixels.");
            if (bgra.LongLength != (long)width * height * 4)
                throw new ArgumentException($"{width} x {height} pixels need {(long)width * height * 4:N0} bytes, not {bgra.LongLength:N0}.", nameof(bgra));

            _pixels = bgra;
            Width = width;
            Height = height;
            _changed = true;
        }

        public void Log(string message)
        {
            if (Lines.Count >= MaxLogLines || string.IsNullOrWhiteSpace(message))
                return;
            var line = message.ReplaceLineEndings(" ").Trim();
            Lines.Add(line.Length <= MaxLogChars ? line : line[..MaxLogChars]);
        }

        public void Commit(string? outputPath)
        {
            if (_changed && _pixels is not null && !string.IsNullOrEmpty(outputPath))
                File.WriteAllBytes(outputPath, _pixels);
        }

        private byte[] ReadInput()
        {
            var expected = (long)request.Width * request.Height * 4;
            var bytes = string.IsNullOrEmpty(request.PixelsPath) ? [] : File.ReadAllBytes(request.PixelsPath);
            if (bytes.LongLength != expected)
                throw new InvalidDataException($"The viewer sent {bytes.LongLength:N0} bytes for {request.Width} x {request.Height} pixels.");
            return bytes;
        }
    }
}
