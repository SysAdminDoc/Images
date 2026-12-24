using System.IO;

namespace Images.Tests;

/// <summary>Actions run at once and offer Undo; nothing in the app asks first.</summary>
public sealed class NoConfirmationDialogTests
{
    private static readonly string[] Forbidden =
    [
        "MessageBoxButton.YesNo",
        "MessageBoxButton.OKCancel",
        "ConfirmDialog",
    ];

    [Fact]
    public void AppSource_ShowsNoYesNoOrOkCancelQuestions()
    {
        var root = Path.Combine(RepositoryRoot(), "src", "Images");
        var offenders = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            .Where(path => Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, number: index + 1)))
            .Where(entry => Forbidden.Any(text => entry.line.Contains(text, StringComparison.Ordinal)))
            .Select(entry => $"{Path.GetRelativePath(root, entry.path)}:{entry.number}: {entry.line.Trim()}")
            .ToArray();

        Assert.Empty(offenders);
        Assert.False(File.Exists(Path.Combine(root, "ConfirmDialog.xaml")));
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
