using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Images.Tests;

public sealed class LocalizationGateTests
{
    [Fact]
    public async Task Gate_PassesOnThisRepository()
    {
        var result = await RunGateAsync();

        Assert.True(result.ExitCode == 0, result.Output);
    }

    [Fact]
    public async Task Gate_FlagsLiteralTextInAnyXamlFileToastsMessageBoxesAndEnglishPlurals()
    {
        using var temp = TestDirectory.Create();
        var resources = Directory.CreateDirectory(Path.Combine(temp.Path, "Localization")).FullName;
        await File.WriteAllTextAsync(Path.Combine(resources, "Strings.resx"), """
            <?xml version="1.0" encoding="utf-8"?>
            <root>
              <data name="Ok" xml:space="preserve"><value>OK</value></data>
              <data name="FilesFormat_One" xml:space="preserve"><value>{0} file</value></data>
              <data name="FilesFormat_Other" xml:space="preserve"><value>{0} files</value></data>
              <data name="GluedFormat" xml:space="preserve"><value>Moved {0} file{1}.</value></data>
              <data name="ParenFormat" xml:space="preserve"><value>{0} item(s) left</value></data>
            </root>
            """);
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "src")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "Tools"));
        await File.WriteAllTextAsync(Path.Combine(source, "Tools", "ToolWindow.xaml"), """
            <Window xmlns:loc="clr-namespace:Images.Localization">
              <StackPanel>
                <TextBlock Text="Hello there" />
                <Button ToolTip="Open the file" Content="{loc:Loc Ok}" />
                <TextBlock Text="RGB" />
                <TextBlock>Inline words</TextBlock>
              </StackPanel>
            </Window>
            """);
        await File.WriteAllTextAsync(Path.Combine(source, "Tools", "Thing.cs"), """
            class Thing
            {
                void Run(int count)
                {
                    Toast("Saved the copy");
                    MessageBox.Show(Strings.Get("Ok"), "Images");
                    ShowToast($"Moved {count} things");
                    var ending = count == 1 ? "" : "s";
                    Toast(Strings.FormatPlural("FilesFormat", count));
                    Toast(Strings.FormatPlural("MissingFormat", count));
                }
            }
            """);
        Directory.CreateDirectory(Path.Combine(source, "bin"));
        await File.WriteAllTextAsync(Path.Combine(source, "bin", "Leftover.xaml"), """<TextBlock Text="Build output words" />""");

        var result = await RunGateAsync("-ResourcesRoot", resources, "-SourceRoot", source, "-SkipPseudoLocale");
        var output = Regex.Replace(result.Output, @"\s+", " ");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("ToolWindow.xaml:3 Text=\"Hello there\"", output, StringComparison.Ordinal);
        Assert.Contains("ToolTip=\"Open the file\"", output, StringComparison.Ordinal);
        Assert.Contains("<TextBlock>Inline words", output, StringComparison.Ordinal);
        Assert.Contains("\"Saved the copy\"", output, StringComparison.Ordinal);
        Assert.Contains("$\"Moved {count} things\"", output, StringComparison.Ordinal);
        Assert.Contains("Thing.cs:8", output, StringComparison.Ordinal);
        Assert.Contains("GluedFormat", output, StringComparison.Ordinal);
        Assert.Contains("ParenFormat", output, StringComparison.Ordinal);
        Assert.Contains("MissingFormat", output, StringComparison.Ordinal);
        Assert.DoesNotContain("RGB", output, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Images\"", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Build output words", output, StringComparison.Ordinal);
        Assert.DoesNotContain("\"FilesFormat\"", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_FlagsEnglishProseInServicesThatKeepTheirTextInResources()
    {
        using var temp = TestDirectory.Create();
        var resources = Directory.CreateDirectory(Path.Combine(temp.Path, "Localization")).FullName;
        await File.WriteAllTextAsync(Path.Combine(resources, "Strings.resx"), """
            <?xml version="1.0" encoding="utf-8"?>
            <root>
              <data name="Ok" xml:space="preserve"><value>OK</value></data>
            </root>
            """);
        var services = Directory.CreateDirectory(Path.Combine(temp.Path, "src", "Services")).FullName;
        await File.WriteAllTextAsync(Path.Combine(services, "FaceReviewService.cs"), """
            class FaceReviewService
            {
                void Run(string path, int count)
                {
                    var reason = "Every face needs a name.";
                    Log.LogWarning(ex, "Could not read the sidecar {Path}", path);
                    Log.LogDebug(
                        "Skipped the region for {Path}",
                        path);
                    XNamespace x = "adobe:ns:meta/";
                    var temporary = $"{path}.{count}.tmp";
                    // A comment with "quoted words" is not text the user sees.
                    throw new InvalidDataException($"The sidecar holds {count} regions.");
                }
            }
            """);
        await File.WriteAllTextAsync(Path.Combine(services, "UnlistedService.cs"), """
            class UnlistedService
            {
                string Text => "Plain English here";
            }
            """);

        var result = await RunGateAsync("-ResourcesRoot", resources, "-SourceRoot", Path.Combine(temp.Path, "src"), "-SkipPseudoLocale");
        var output = Regex.Replace(result.Output, @"\s+", " ");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("FaceReviewService.cs:5 \"Every face needs a name.\"", output, StringComparison.Ordinal);
        Assert.Contains("FaceReviewService.cs:13 $\"The sidecar holds {count} regions.\"", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Could not read the sidecar", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Skipped the region", output, StringComparison.Ordinal);
        Assert.DoesNotContain("adobe:ns:meta/", output, StringComparison.Ordinal);
        Assert.DoesNotContain(".tmp", output, StringComparison.Ordinal);
        Assert.DoesNotContain("quoted words", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Plain English here", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gate_FlagsATranslationMissingAPluralFormItsLanguageNeeds()
    {
        using var temp = TestDirectory.Create();
        var resources = Directory.CreateDirectory(Path.Combine(temp.Path, "Localization")).FullName;
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "src")).FullName;
        await File.WriteAllTextAsync(Path.Combine(resources, "Strings.resx"), Resx(("Ok", "OK"), ("FilesFormat_One", "{0} file"), ("FilesFormat_Other", "{0} files")));
        await File.WriteAllTextAsync(Path.Combine(resources, "Strings.pl.resx"), Resx(
            ("Ok", "OK"), ("FilesFormat_One", "{0} plik"), ("FilesFormat_Few", "{0} pliki"), ("FilesFormat_Other", "{0} pliku")));
        await File.WriteAllTextAsync(Path.Combine(resources, "Strings.de.resx"), Resx(
            ("Ok", "OK"), ("FilesFormat_One", "{0} Datei"), ("FilesFormat_Other", "{0} Dateien")));

        var result = await RunGateAsync("-ResourcesRoot", resources, "-SourceRoot", source, "-SkipPseudoLocale");
        var output = Regex.Replace(result.Output, @"\s+", " ");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Strings.pl.resx is missing plural forms pl needs (Few, Many): FilesFormat_Many", output, StringComparison.Ordinal);
        Assert.DoesNotContain("unknown keys", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Strings.de.resx", output, StringComparison.Ordinal);
    }

    private static string Resx(params (string Name, string Value)[] entries)
        => "<?xml version=\"1.0\" encoding=\"utf-8\"?><root>" +
           string.Concat(entries.Select(entry => $"<data name=\"{entry.Name}\" xml:space=\"preserve\"><value>{entry.Value}</value></data>")) +
           "</root>";

    private static async Task<ProcessResult> RunGateAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // A PowerShell 7 parent leaves its own PSModulePath behind, which Windows PowerShell 5.1 can't use.
        start.Environment.Remove("PSModulePath");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(ScriptPath());
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, await outputTask + await errorTask);
    }

    private static string ScriptPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "scripts", "Test-LocalizationResources.ps1");
            if (File.Exists(candidate))
                return candidate;
        }

        throw new InvalidOperationException(@"Could not locate scripts\Test-LocalizationResources.ps1.");
    }

    private sealed record ProcessResult(int ExitCode, string Output);
}
