using System.Diagnostics;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

// V30-34: saves a real player from the export window and runs it, so the picture format, the
// manifest and the player's own reader are all checked against each other.
[Collection("WpfSmoke")]
public sealed class SlideshowPlayerExportTests
{
    [Fact]
    public void SavedPlayer_HoldsTheReadablePicturesInOrder_UprightAndSized_AndPlaysThemFromItsOwnFile()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var wide = Path.Combine(temp.Path, "a-wide.jpg");
            using (var image = new MagickImage(MagickColors.SteelBlue, 3000, 1500))
                image.Write(wide);
            // TIFF keeps its Orientation tag; turned a quarter clockwise, 400 x 300 shows as 300 x 400.
            var turned = Path.Combine(temp.Path, "b-turned.tif");
            using (var image = new MagickImage(MagickColors.Orange, 400, 300))
            {
                image.Orientation = Orientation.RightTop;
                image.Write(turned);
            }
            var clear = Path.Combine(temp.Path, "c-clear.png");
            using (var image = new MagickImage(MagickColors.Transparent, 200, 100))
                image.Write(clear);
            var broken = Path.Combine(temp.Path, "d-broken.jpg");
            File.WriteAllBytes(broken, [0xFF, 0xD8, 0xFF, 0x00, 1, 2, 3, 4]);
            var output = Path.Combine(temp.Path, "Show.exe");

            var window = new SlideshowExportWindow([wide, turned, clear, broken], 4, loop: false, () => output, _ => { });
            try
            {
                var viewModel = window.ViewModel;
                Assert.Equal(4, viewModel.SecondsPerPicture);
                Assert.False(viewModel.Loop);
                viewModel.Size = viewModel.Sizes[0];
                await viewModel.SaveAsync();

                Assert.Equal(ToolStatusTone.Warning, viewModel.StatusTone);
                Assert.StartsWith("Saved Show.exe (", viewModel.StatusText, StringComparison.Ordinal);
                Assert.EndsWith("with 3 pictures. 1 couldn't be read and were left out.", viewModel.StatusText, StringComparison.Ordinal);
                Assert.True(viewModel.ShowInFolderCommand.CanExecute(null));
            }
            finally
            {
                window.Close();
            }

            Assert.Empty(Directory.GetFiles(temp.Path, "*.partial"));
            var (exitCode, lines) = RunCheck(output);
            Assert.Equal(0, exitCode);
            Assert.Equal(
                new[] { "pictures=3", "interval-ms=4000", "loop=false", "hint=" + Strings.SlideshowExportPlayerHint, "picture=1920x960", "picture=300x400", "picture=200x100" },
                lines);
        });

    [Fact]
    public void ThePlayer_ReferencesNothingThatCouldReachANetwork()
    {
        var player = SlideshowPlayerExportService.LoadPlayer();
        Assert.NotNull(player);
        using var pe = new PEReader(new MemoryStream(player));
        var metadata = pe.GetMetadataReader();

        var assemblies = metadata.AssemblyReferences
            .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
            .ToArray();
        Assert.All(assemblies, name => Assert.Contains(name, new[] { "mscorlib", "System", "System.Core", "System.Drawing", "System.Windows.Forms" }));
        var namespaces = metadata.TypeReferences
            .Select(handle => metadata.GetString(metadata.GetTypeReference(handle).Namespace))
            .ToArray();
        Assert.DoesNotContain(namespaces, name => name.StartsWith("System.Net", StringComparison.Ordinal));
        // One native call of its own, the power request that keeps the screen on (V140-152), so
        // no socket or WinINet entry point either.
        var imports = metadata.MethodDefinitions
            .Select(handle => metadata.GetMethodDefinition(handle).GetImport())
            .Where(import => !import.Module.IsNil)
            .Select(import => $"{metadata.GetString(metadata.GetModuleReference(import.Module).Name)}!{metadata.GetString(import.Name)}")
            .ToArray();
        Assert.Equal(new[] { "kernel32.dll!SetThreadExecutionState" }, imports);
        Assert.Equal(1, metadata.GetTableRowCount(TableIndex.ModuleRef));
    }

    private static (int ExitCode, string[] Lines) RunCheck(string exe)
    {
        using var process = Process.Start(new ProcessStartInfo(exe, "--check")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8
        })!;
        var text = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(60_000));
        return (process.ExitCode, text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
