using System.IO;

namespace Images.Tests;

internal sealed class TestDirectory : IDisposable
{
    private TestDirectory(string path) => Path = path;

    public string Path { get; }

    public static TestDirectory Create()
        => CreateUnder(System.IO.Path.GetTempPath());

    /// <summary>
    /// A relative path can't cross drives, so a test that reaches a file relative to
    /// <paramref name="directory"/> needs the folder on that drive. This uses %TEMP% when it
    /// is there, then the folder holding the test binaries, then <paramref name="directory"/> itself.
    /// </summary>
    public static TestDirectory CreateOnDriveOf(string directory)
    {
        var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(directory));
        string[] candidates = [System.IO.Path.GetTempPath(), AppContext.BaseDirectory, directory];
        var parent = candidates.First(candidate => string.Equals(
            System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(candidate)),
            root,
            StringComparison.OrdinalIgnoreCase));
        return CreateUnder(parent);
    }

    private static TestDirectory CreateUnder(string parent)
    {
        var path = System.IO.Path.Combine(parent, "Images.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return new TestDirectory(path);
    }

    public string WriteFile(string fileName, string contents = "test")
    {
        var path = System.IO.Path.Combine(Path, fileName);
        File.WriteAllText(path, contents);
        return path;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
        catch
        {
            // Test cleanup is best-effort; failed deletes land under %TEMP%\Images.Tests.
        }
    }
}
