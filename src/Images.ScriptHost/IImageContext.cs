namespace Images.Scripting;

/// <summary>
/// The picture a script action works on. A script sees it as <c>Image</c>:
/// <code>
/// var pixels = Image.GetPixels();
/// for (var i = 0; i &lt; pixels.Length; i += 4) { pixels[i] = (byte)(255 - pixels[i]); }
/// Image.SetPixels(Image.Width, Image.Height, pixels);
/// </code>
/// </summary>
public interface IImageContext
{
    /// <summary>The picture's file name, without its folder.</summary>
    string FileName { get; }

    /// <summary>A copy of the picture's file. Changing it changes nothing.</summary>
    string TempCopyPath { get; }

    /// <summary>Width of the current pixels.</summary>
    int Width { get; }

    /// <summary>Height of the current pixels.</summary>
    int Height { get; }

    /// <summary>The metadata Images read from the picture, such as <c>DateTimeOriginal</c>. Read-only.</summary>
    IReadOnlyDictionary<string, string> Metadata { get; }

    /// <summary>
    /// A new file name for the picture, without folder or extension. Images renames the file
    /// after the script ends, never over another file, and the rename can be undone.
    /// </summary>
    string? NewName { get; set; }

    /// <summary>
    /// A new copy of the current pixels on each call: blue, green, red and alpha bytes, row by row
    /// from the top. Changing the copy changes nothing until it is passed to <see cref="SetPixels"/>.
    /// </summary>
    byte[] GetPixels();

    /// <summary>
    /// Replaces the pixels. <paramref name="bgra"/> holds <c>width * height * 4</c> bytes and is kept
    /// as it is, not copied. Images saves the result as a copy, never over the original.
    /// </summary>
    void SetPixels(int width, int height, byte[] bgra);

    /// <summary>Adds a line to the run's log in the macro window.</summary>
    void Log(string message);
}

/// <summary>What a script can see by name.</summary>
public sealed class ScriptGlobals(IImageContext image)
{
    public IImageContext Image { get; } = image;
}
