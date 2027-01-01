using System.IO;
using System.Text.Json;
using Images.Services;

if (args is not (["image" or "archive", _] or ["archive", _, _]))
{
    Console.Error.WriteLine("Usage: Images.CodecProbe <image|archive> <path> [archive-host]");
    return 64;
}

var mode = args[0];
var path = Path.GetFullPath(args[1]);

DecodeHostPool.AllowInProcessDecodeForTests = args.Length == 2;
try
{
    CodecRuntime.Configure();
    ProbeResult result;
    if (mode == "archive")
    {
        using var host = args.Length == 3 ? new DecodeHostPool(args[2], maxHosts: 1) : null;
        using var chosen = ViewDecoder.UsePool(host);
        var requests = 0;
        if (host is not null)
        {
            var report = CodecCapabilityService.BuildProvenance();
            if (report.SharpCompressVersion == "unknown" || report.SharpCompressAssemblyPath is null)
                throw new InvalidDataException("Missing archive reader version or location.");
            host.RequestSent += _ => requests++;
        }
        var names = ArchiveBookService.ListPageNames(path);
        string? detail = null;
        if (host is not null)
        {
            var page = ArchiveBookService.LoadPage(path, 1);
            var spread = ArchiveBookService.LoadSpread(path, 1);
            if (requests != 3 || page.PageCount != names.Count || page.EntryName != names[page.PageIndex] ||
                !spread.Pages.Select(p => p.EntryName).SequenceEqual(names.Skip(spread.PageIndex).Take(spread.PageSpan)))
                throw new InvalidDataException("The host's archive pages did not match its listing.");
            if (AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "SharpCompress"))
                detail = "SharpCompress";
        }
        else if (names.Count > 0)
        {
            _ = ArchiveBookService.LoadPage(path, 0);
        }
        result = new ProbeResult("Decoded", detail, names.Count, null, null);
    }
    else
    {
        var image = ImageLoader.Load(path);
        result = new ProbeResult(
            "Decoded",
            image.DecoderUsed,
            null,
            image.PixelWidth,
            image.PixelHeight);
    }

    Console.Out.Write(JsonSerializer.Serialize(result));
    return 0;
}
catch (Exception ex)
{
    var result = new ProbeResult("Rejected", ex.GetType().Name, null, null, null);
    Console.Out.Write(JsonSerializer.Serialize(result));
    return 0;
}

internal sealed record ProbeResult(
    string Classification,
    string? Detail,
    int? PageCount,
    int? Width,
    int? Height);
