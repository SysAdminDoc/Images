using System.IO;
using System.Text.RegularExpressions;

namespace Images.Tests;

/// <summary>Toasts and status lines come from the string resources, so every language can translate them.</summary>
public sealed class NoLiteralStatusTextTests
{
    // A toast or status call whose message, or either branch of a simple condition, is a string literal.
    // An empty literal clears the line and is allowed.
    private static readonly Regex LiteralMessage = new(
        @"\b(?:Toast|ToastWithUndo|ShowToast|SetStatus|ShowUpdateStatus)\(\s*(?:[\w.!]+\s*\?\s*)?(?:\$@|@\$|\$|@)?""(?!"")",
        RegexOptions.CultureInvariant);

    [Fact]
    public void AppSource_PassesNoLiteralTextToToastOrStatusCalls()
    {
        var root = Path.Combine(RepositoryRoot(), "src", "Images");
        var offenders = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .SelectMany(path =>
            {
                var text = File.ReadAllText(path);
                return LiteralMessage.Matches(text).Select(match =>
                {
                    var line = text.AsSpan(0, match.Index).Count('\n') + 1;
                    var end = text.IndexOf('\n', match.Index);
                    var snippet = (end < 0 ? text[match.Index..] : text[match.Index..end]).Trim();
                    return $"{Path.GetRelativePath(root, path)}:{line}: {snippet}";
                });
            })
            .ToArray();

        Assert.Empty(offenders);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
            directory = directory.Parent;

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
    }
}
