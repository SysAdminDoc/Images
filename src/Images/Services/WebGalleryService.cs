using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <param name="Title">The page title and heading.</param>
/// <param name="StripLocation">Removes GPS from the copies; on by default since a shared folder travels.</param>
public sealed record WebGalleryOptions(
    string Title,
    uint LargeSize = 2048,
    uint ThumbnailSize = 400,
    uint Quality = 85,
    bool StripLocation = true);

public sealed record WebGalleryItem(string Source, string LargePath, string ThumbnailPath, string Caption, uint Width, uint Height);

public sealed record WebGalleryFailure(string Source, string Message);

public sealed record WebGalleryResult(
    string IndexPath,
    IReadOnlyList<WebGalleryItem> Items,
    IReadOnlyList<WebGalleryFailure> Failed,
    int RemovedOldFiles)
{
    /// <summary>
    /// The folder made inside the chosen one, when the chosen one already held an
    /// <c>index.html</c> or pictures this exporter didn't write. Null when the gallery is where it was asked for.
    /// </summary>
    public string? Subfolder { get; init; }
}

/// <summary>
/// V50-32: exports photos as a folder anyone can open: large and thumbnail JPEG copies and one
/// <c>index.html</c> with inline CSS and a small inline lightbox (click, arrow keys, swipe). Nothing
/// on the page points outside the folder, so it works from <c>file://</c> with no network request.
/// A manifest lists what the export wrote; exporting to the same folder again replaces those
/// files and removes the ones no longer needed, and never touches anything else. A folder that
/// already holds files under the names it would write, and no manifest listing them, gets the
/// gallery in a new subfolder.
/// </summary>
public static class WebGalleryService
{
    public const string IndexName = "index.html";
    public const string ManifestName = ".images-gallery.json";
    private const string LargeFolder = "large";
    private const string ThumbnailFolder = "thumbs";
    private const string SubfolderName = "gallery";
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(WebGalleryService));

    public static WebGalleryResult Export(
        IReadOnlyList<string> photos,
        string folder,
        WebGalleryOptions options,
        IProgress<(int Done, int Total, string Name)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var names = photos.Select((source, i) => $"{i + 1:0000}-{SafeStem(source)}.jpg").ToList();
        var chosen = Path.GetFullPath(folder);
        var root = OwnFolder(chosen, names);
        Directory.CreateDirectory(Path.Combine(root, LargeFolder));
        Directory.CreateDirectory(Path.Combine(root, ThumbnailFolder));
        var previous = ReadManifest(root);

        var items = new List<WebGalleryItem>();
        var failed = new List<WebGalleryFailure>();
        for (var i = 0; i < photos.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = photos[i];
            progress?.Report((i, photos.Count, Path.GetFileName(source)));
            try
            {
                items.Add(WriteCopies(source, root, names[i], options));
            }
            catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log.LogWarning(ex, "Web gallery skipped {Path}", source);
                failed.Add(new WebGalleryFailure(source, ex.Message));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var indexPath = Path.Combine(root, IndexName);
        WriteText(indexPath, BuildHtml(options.Title, items, root));

        var written = items
            .SelectMany(item => new[] { item.LargePath, item.ThumbnailPath })
            .Append(indexPath)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removed = RemoveStale(root, previous, written);
        WriteText(Path.Combine(root, ManifestName), JsonSerializer.Serialize(new Manifest(written.Order(StringComparer.Ordinal).ToList())));
        progress?.Report((photos.Count, photos.Count, ""));
        return new WebGalleryResult(indexPath, items, failed, removed)
        {
            Subfolder = string.Equals(root, chosen, StringComparison.OrdinalIgnoreCase) ? null : Path.GetFileName(root)
        };
    }

    /// <summary>
    /// The chosen folder, unless a file this export would write is already there and no manifest
    /// says an earlier export wrote it. Then the first "gallery" subfolder that is free or ours.
    /// </summary>
    private static string OwnFolder(string chosen, IReadOnlyList<string> names)
    {
        var candidate = chosen;
        for (var number = 2; HoldsSomeoneElsesFiles(candidate, names); number++)
            candidate = Path.Combine(chosen, number == 2 ? SubfolderName : $"{SubfolderName}-{number - 1}");
        return candidate;
    }

    private static bool HoldsSomeoneElsesFiles(string root, IReadOnlyList<string> names)
    {
        if (!Directory.Exists(root))
            return false;

        var ours = ReadManifest(root).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names
            .SelectMany(name => new[] { LargeFolder + "/" + name, ThumbnailFolder + "/" + name })
            .Append(IndexName)
            .Any(relative => !ours.Contains(relative) && File.Exists(Path.Combine(root, relative)));
    }

    private static WebGalleryItem WriteCopies(string source, string root, string name, WebGalleryOptions options)
    {
        using var image = MagickSafeReader.Read(source, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
        image.AutoOrient();
        if (options.StripLocation)
            MetadataEditService.StripMetadata(image, MetadataStripCategory.Gps);
        if (image.HasAlpha)
        {
            image.BackgroundColor = MagickColors.White;
            image.Alpha(AlphaAction.Remove);
        }
        // The thumbnail carries no profile, so the numbers themselves have to be sRGB.
        if (image.GetColorProfile() is not null)
            image.TransformColorSpace(ColorProfiles.SRGB);
        image.ColorSpace = ColorSpace.sRGB;

        var largePath = Path.Combine(root, LargeFolder, name);
        uint width, height;
        using (var large = image.Clone())
        {
            Fit(large, options.LargeSize);
            width = large.Width;
            height = large.Height;
            WriteJpeg(large, largePath, options.Quality);
        }

        var thumbnailPath = Path.Combine(root, ThumbnailFolder, name);
        using (var thumbnail = image.Clone())
        {
            Fit(thumbnail, options.ThumbnailSize);
            // A thumbnail needs no metadata at all, and it keeps the page light.
            thumbnail.Strip();
            WriteJpeg(thumbnail, thumbnailPath, options.Quality);
        }

        return new WebGalleryItem(source, largePath, thumbnailPath, Caption(source), width, height);
    }

    private static void Fit(IMagickImage<float> image, uint size)
        => image.Resize(new MagickGeometry(size, size) { IgnoreAspectRatio = false, Greater = true });

    // Written beside the target and moved over it, so a failed photo never leaves half a file.
    private static void WriteJpeg(IMagickImage<float> image, string path, uint quality)
    {
        image.Quality = Math.Clamp(quality, 1, 100);
        var partial = path + ".partial";
        image.Write(partial, MagickFormat.Jpeg);
        File.Move(partial, path, overwrite: true);
    }

    private static void WriteText(string path, string text)
    {
        var partial = path + ".partial";
        File.WriteAllText(partial, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(partial, path, overwrite: true);
    }

    /// <summary>The photo's title when it has one, otherwise its file name without the extension.</summary>
    internal static string Caption(string source)
    {
        try
        {
            if (MetadataWriteService.Read(source).TryGetValue(MetadataField.Title, out var title) && !string.IsNullOrWhiteSpace(title))
                return title.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException or System.Xml.XmlException)
        {
            Log.LogInformation(ex, "No title read from {Path}", source);
        }
        return Path.GetFileNameWithoutExtension(source);
    }

    internal static string SafeStem(string path)
    {
        var builder = new StringBuilder();
        foreach (var c in Path.GetFileNameWithoutExtension(path))
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
                builder.Append(c);
            else if (builder.Length > 0 && builder[^1] != '-')
                builder.Append('-');
            if (builder.Length >= 60)
                break;
        }
        var stem = builder.ToString().Trim('-');
        return stem.Length == 0 ? "photo" : stem;
    }

    private static int RemoveStale(string root, IReadOnlyList<string> previous, IReadOnlySet<string> written)
    {
        var removed = 0;
        foreach (var relative in previous)
        {
            if (written.Contains(relative))
                continue;
            var full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                continue;
            try
            {
                File.Delete(full);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.LogInformation(ex, "Could not remove the old gallery file {Path}", full);
            }
        }
        return removed;
    }

    private static IReadOnlyList<string> ReadManifest(string root)
    {
        var path = Path.Combine(root, ManifestName);
        if (!File.Exists(path))
            return [];
        try
        {
            return (JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path))?.Files ?? []).Where(IsOwnName).ToList();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.LogInformation(ex, "Ignoring an unreadable gallery manifest in {Folder}", root);
            return [];
        }
    }

    /// <summary>
    /// Only the names this exporter makes: the page, or one JPEG straight inside one of its two
    /// picture folders. Anything else in a manifest was edited in and is ignored.
    /// </summary>
    internal static bool IsOwnName(string? relative)
    {
        if (relative is null)
            return false;
        if (relative == IndexName)
            return true;

        var slash = relative.IndexOf('/');
        if (slash < 0)
            return false;
        var name = relative[(slash + 1)..];
        return relative[..slash] is LargeFolder or ThumbnailFolder
               && name.Length > 4
               && name.IndexOfAny(['/', '\\', ':']) < 0
               && !name.Contains("..", StringComparison.Ordinal)
               && name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Manifest(List<string> Files);

    private static string Url(string root, string path)
        => string.Join('/', Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));

    internal static string BuildHtml(string title, IReadOnlyList<WebGalleryItem> items, string root)
    {
        static string H(string text) => WebUtility.HtmlEncode(text);
        var html = new StringBuilder();
        html.Append("<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
            .Append("<meta name=\"generator\" content=\"Images\">\n")
            .Append("<title>").Append(H(title)).Append("</title>\n<style>\n").Append(Css).Append("</style>\n</head>\n<body>\n")
            .Append("<header><h1>").Append(H(title)).Append("</h1><p>")
            .Append(H(Strings.FormatPlural("WebGalleryPhotoCountFormat", items.Count, items.Count.ToString(CultureInfo.InvariantCulture))))
            .Append("</p></header>\n<main class=\"grid\">\n");
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            html.Append("<a class=\"tile\" href=\"").Append(H(Url(root, item.LargePath)))
                .Append("\" data-index=\"").Append(i.ToString(CultureInfo.InvariantCulture))
                .Append("\"><img src=\"").Append(H(Url(root, item.ThumbnailPath)))
                .Append("\" alt=\"").Append(H(item.Caption)).Append("\" loading=\"lazy\"><span>")
                .Append(H(item.Caption)).Append("</span></a>\n");
        }
        html.Append("</main>\n")
            .Append("<div class=\"lightbox\" hidden role=\"dialog\" aria-modal=\"true\" aria-label=\"Photo\">\n")
            .Append("<button class=\"close\" type=\"button\" aria-label=\"Close\">&#x2715;</button>\n")
            .Append("<button class=\"prev\" type=\"button\" aria-label=\"Previous photo\">&#x2039;</button>\n")
            // Not draggable, so a mouse swipe isn't taken over by the browser's image drag.
            .Append("<figure><img alt=\"\" draggable=\"false\"><figcaption></figcaption></figure>\n")
            .Append("<button class=\"next\" type=\"button\" aria-label=\"Next photo\">&#x203A;</button>\n")
            .Append("</div>\n<script>\n").Append(Script).Append("</script>\n</body>\n</html>\n");
        return html.ToString();
    }

    private const string Css = """
        :root { color-scheme: dark; --bg: #11111b; --panel: #1e1e2e; --text: #cdd6f4; --muted: #a6adc8; --accent: #89b4fa; }
        * { box-sizing: border-box; }
        body { margin: 0; background: var(--bg); color: var(--text); font: 15px/1.4 "Segoe UI", system-ui, sans-serif; }
        header { padding: 24px 24px 8px; }
        h1 { margin: 0; font-size: 24px; font-weight: 600; }
        header p { margin: 4px 0 0; color: var(--muted); }
        .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(220px, 1fr)); gap: 12px; padding: 16px 24px 32px; }
        .tile { display: block; background: var(--panel); border-radius: 8px; overflow: hidden; color: inherit; text-decoration: none; }
        .tile:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
        .tile img { display: block; width: 100%; aspect-ratio: 4 / 3; object-fit: cover; }
        .tile span { display: block; padding: 8px 10px; color: var(--muted); font-size: 13px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
        .lightbox { position: fixed; inset: 0; background: rgba(0, 0, 0, .92); display: flex; align-items: center; justify-content: center; touch-action: pan-y; }
        .lightbox[hidden] { display: none; }
        .lightbox figure { margin: 0; max-width: 92vw; max-height: 92vh; text-align: center; }
        .lightbox img { max-width: 92vw; max-height: 84vh; object-fit: contain; }
        .lightbox figcaption { margin-top: 8px; color: var(--muted); }
        .lightbox button { position: absolute; background: rgba(30, 30, 46, .7); color: var(--text); border: 0; border-radius: 999px; width: 48px; height: 48px; font-size: 28px; cursor: pointer; }
        .lightbox button:focus-visible { outline: 2px solid var(--accent); }
        .close { top: 16px; right: 16px; font-size: 20px !important; }
        .prev { left: 16px; top: 50%; transform: translateY(-50%); }
        .next { right: 16px; top: 50%; transform: translateY(-50%); }

        """;

    private const string Script = """
        (function () {
          var tiles = Array.prototype.slice.call(document.querySelectorAll('.tile'));
          var box = document.querySelector('.lightbox');
          var img = box.querySelector('img');
          var caption = box.querySelector('figcaption');
          var current = -1, opener = null, startX = null, swiped = false;
          function show(index) {
            current = (index + tiles.length) % tiles.length;
            var tile = tiles[current];
            img.src = tile.getAttribute('href');
            img.alt = tile.querySelector('span').textContent;
            caption.textContent = img.alt;
            [current - 1, current + 1].forEach(function (n) {
              var next = tiles[(n + tiles.length) % tiles.length];
              if (next) { new Image().src = next.getAttribute('href'); }
            });
          }
          function open(index) { opener = document.activeElement; box.hidden = false; show(index); box.querySelector('.close').focus(); }
          function close() { box.hidden = true; img.removeAttribute('src'); if (opener) { opener.focus(); } }
          tiles.forEach(function (tile, index) {
            tile.addEventListener('click', function (e) { e.preventDefault(); open(index); });
          });
          box.querySelector('.prev').addEventListener('click', function () { show(current - 1); });
          box.querySelector('.next').addEventListener('click', function () { show(current + 1); });
          box.querySelector('.close').addEventListener('click', close);
          // A mouse drag that ends on the backdrop also clicks it; that click belongs to the swipe.
          box.addEventListener('click', function (e) {
            if (swiped) { swiped = false; return; }
            if (e.target === box) { close(); }
          });
          document.addEventListener('keydown', function (e) {
            if (box.hidden) { return; }
            if (e.key === 'Escape') { close(); }
            else if (e.key === 'ArrowLeft') { show(current - 1); }
            else if (e.key === 'ArrowRight') { show(current + 1); }
          });
          box.addEventListener('pointerdown', function (e) { startX = e.clientX; });
          box.addEventListener('pointerup', function (e) {
            if (startX === null) { return; }
            var dx = e.clientX - startX;
            startX = null;
            swiped = Math.abs(dx) > 50;
            if (swiped) { show(current + (dx < 0 ? 1 : -1)); }
          });
        })();

        """;
}
