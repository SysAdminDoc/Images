using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Images.SlideshowPlayer;

/// <summary>
/// Reads the pictures appended to this exe. The layout, written by Images' SlideshowPlayerExportService:
/// the player exe, then each picture's bytes (JPEG or PNG), then a UTF-8 manifest of key=value lines,
/// then a 20-byte trailer: the manifest's offset (Int64), its length (Int32) and the magic "IMGSHOW1".
/// </summary>
internal sealed class SlideshowPackage : IDisposable
{
    internal const string Magic = "IMGSHOW1";
    private const int TrailerLength = 20;
    private const int MaxManifestLength = 4 * 1024 * 1024;

    private readonly FileStream _file;
    private readonly List<KeyValuePair<long, int>> _pictures;

    private SlideshowPackage(FileStream file, List<KeyValuePair<long, int>> pictures, int intervalMs, bool loop, string hint, string unreadable)
    {
        _file = file;
        _pictures = pictures;
        IntervalMs = intervalMs;
        Loop = loop;
        Hint = hint;
        Unreadable = unreadable;
    }

    public int Count => _pictures.Count;

    public int IntervalMs { get; }

    public bool Loop { get; }

    public string Hint { get; }

    /// <summary>Shown in place of a picture that won't decode, in the language Images was set to.</summary>
    public string Unreadable { get; }

    public static SlideshowPackage Open(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            return Read(file);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static SlideshowPackage Read(FileStream file)
    {
        var length = file.Length;
        if (length < TrailerLength)
            throw new InvalidDataException("No slideshow is packed in this file.");

        var trailer = ReadAt(file, length - TrailerLength, TrailerLength);
        if (Encoding.ASCII.GetString(trailer, 12, 8) != Magic)
            throw new InvalidDataException("No slideshow is packed in this file.");

        var manifestOffset = BitConverter.ToInt64(trailer, 0);
        var manifestLength = BitConverter.ToInt32(trailer, 8);
        if (manifestLength <= 0 || manifestLength > MaxManifestLength || manifestOffset <= 0 || manifestOffset + manifestLength != length - TrailerLength)
            throw new InvalidDataException("The slideshow's index is damaged.");

        var manifest = Encoding.UTF8.GetString(ReadAt(file, manifestOffset, manifestLength));
        var lines = manifest.Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "images-slideshow 1")
            throw new InvalidDataException("This slideshow was made by a newer version of Images.");

        var intervalMs = 5000;
        var loop = true;
        var hint = "";
        var unreadable = "This picture couldn't be shown.";
        var pictures = new List<KeyValuePair<long, int>>();
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var equals = line.IndexOf('=');
            if (equals <= 0)
                continue;

            var key = line.Substring(0, equals);
            var value = line.Substring(equals + 1);
            switch (key)
            {
                case "interval-ms":
                    intervalMs = ParseInt(value);
                    break;
                case "loop":
                    loop = value == "true";
                    break;
                case "hint":
                    hint = value;
                    break;
                case "unreadable":
                    unreadable = value;
                    break;
                case "picture":
                    var comma = value.IndexOf(',');
                    if (comma <= 0)
                        throw new InvalidDataException("The slideshow's index is damaged.");
                    var offset = long.Parse(value.Substring(0, comma), NumberStyles.None, CultureInfo.InvariantCulture);
                    var size = ParseInt(value.Substring(comma + 1));
                    if (offset <= 0 || size <= 0 || offset + size > manifestOffset)
                        throw new InvalidDataException("The slideshow's index is damaged.");
                    pictures.Add(new KeyValuePair<long, int>(offset, size));
                    break;
            }
        }

        if (pictures.Count == 0)
            throw new InvalidDataException("This slideshow has no pictures.");
        if (intervalMs < 500 || intervalMs > 3_600_000)
            throw new InvalidDataException("The slideshow's index is damaged.");

        return new SlideshowPackage(file, pictures, intervalMs, loop, hint, unreadable);
    }

    public byte[] ReadPicture(int index)
    {
        var entry = _pictures[index];
        lock (_file)
            return ReadAt(_file, entry.Key, entry.Value);
    }

    public void Dispose() => _file.Dispose();

    private static int ParseInt(string value)
        => int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);

    private static byte[] ReadAt(FileStream file, long offset, int count)
    {
        var buffer = new byte[count];
        file.Position = offset;
        var read = 0;
        while (read < count)
        {
            var n = file.Read(buffer, read, count - read);
            if (n == 0)
                throw new InvalidDataException("The slideshow file is cut short.");
            read += n;
        }

        return buffer;
    }
}
