using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Media.Imaging;
using PSFilterHostDll;

namespace Images.FilterHost;

/// <summary>
/// Two commands, one line of output each:
///   list &lt;folder&gt;  prints one tab-separated line per 64-bit filter: file, entry point, category, title.
///   run &lt;file&gt; &lt;entry point&gt; &lt;input.png&gt; &lt;output.png&gt; &lt;owner hwnd&gt;  runs one filter with its own
///   dialog over the owner window. Exit 0 wrote the output, 2 means the user canceled, 1 is an error
///   with the message on stderr.
/// </summary>
internal static class Program
{
    private const int Ok = 0;
    private const int Failed = 1;
    private const int Canceled = 2;

    [STAThread]
    private static int Main(string[] args)
    {
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var error = new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
        try
        {
            if (args.Length == 2 && args[0] == "list")
                return List(args[1], output);
            if (args.Length == 6 && args[0] == "run")
                return Run(args[1], args[2], args[3], args[4], ParseHandle(args[5]));
            error.WriteLine("usage: list <folder> | run <file> <entry point> <input.png> <output.png> <owner hwnd>");
            return Failed;
        }
        // The process boundary: whatever a filter or its loader throws becomes a message and exit code.
        catch (Exception ex)
        {
            error.WriteLine(ex.GetType().Name + ": " + ex.Message);
            return Failed;
        }
    }

    private static int List(string folder, TextWriter output)
    {
        foreach (var filter in PSFilterHost.EnumerateFilters(folder, SearchOption.AllDirectories))
            output.WriteLine(string.Join("\t", Clean(filter.FileName), Clean(filter.EntryPoint), Clean(filter.Category), Clean(filter.Title)));
        return Ok;
    }

    private static int Run(string file, string entryPoint, string input, string outputPath, IntPtr owner)
    {
        file = Path.GetFullPath(file);
        var filter = PSFilterHost.EnumerateFilters(Path.GetDirectoryName(file)!, SearchOption.TopDirectoryOnly)
            .FirstOrDefault(candidate =>
                string.Equals(candidate.FileName, file, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.EntryPoint, entryPoint, StringComparison.Ordinal));
        if (filter is null)
            throw new InvalidOperationException("The filter is no longer in " + file);

        BitmapSource source;
        using (var stream = File.OpenRead(input))
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            source = decoder.Frames[0];
            source.Freeze();
        }

        using var host = new PSFilterHost(source, owner);
        if (!host.RunFilter(filter))
            return Canceled;

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(host.Dest));
        var partial = outputPath + ".partial";
        using (var stream = File.Create(partial))
            encoder.Save(stream);
        if (File.Exists(outputPath))
            File.Delete(outputPath);
        File.Move(partial, outputPath);
        return Ok;
    }

    private static IntPtr ParseHandle(string text)
        => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? new IntPtr(value) : IntPtr.Zero;

    private static string Clean(string? text) => (text ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}
