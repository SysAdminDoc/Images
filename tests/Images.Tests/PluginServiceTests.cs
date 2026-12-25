using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

// The sample export action is a small console program compiled here with the C# compiler that
// ships with the .NET Framework in Windows, so no binary is checked in.
[Collection("TimingSensitive")]
public sealed class PluginServiceTests
{
    private const string PluginId = "sample-export";

    [Fact]
    public async Task AnInstalledAction_IsListedButOff_AndDoesNotRunUntilTurnedOn()
    {
        using var lab = PluginLab.Create();
        var source = lab.WritePicture("photo.png");
        var service = lab.Service();
        var started = 0;
        service.ProcessStarted += _ => started++;

        var plugin = Assert.Single(service.Discover());
        var result = await service.RunExportActionAsync(PluginId, source);

        Assert.Equal(PluginState.Off, plugin.State);
        Assert.Equal("Sample export", plugin.DisplayName);
        Assert.Equal(PluginRunOutcome.NotEnabled, result.Outcome);
        Assert.Equal(0, started);
        Assert.Empty(service.EnabledExportActions());
        Assert.Equal(["photo.png"], Directory.GetFiles(lab.Pictures).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ATurnedOnAction_GetsATempCopy_AndWhatItMakesLandsBesideThePicture()
    {
        using var lab = PluginLab.Create();
        var source = lab.WritePicture("photo.png");
        var service = lab.Service();

        var enabled = service.SetEnabled(PluginId, true);
        var result = await service.RunExportActionAsync(PluginId, source);

        Assert.Equal(PluginState.On, enabled.State);
        Assert.Equal(PluginRunOutcome.Succeeded, result.Outcome);
        Assert.Equal("Exported photo.png", result.Message);
        var exported = Path.Combine(lab.Pictures, "photo-exported.png");
        Assert.Contains(exported, result.SavedFiles);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(exported));
        var received = File.ReadAllText(Path.Combine(lab.Pictures, "received.txt"));
        Assert.NotEqual(Path.GetFullPath(source), Path.GetFullPath(received), StringComparer.OrdinalIgnoreCase);
        Assert.StartsWith(lab.Runs, received, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("photo.png", Path.GetFileName(received));
        // The copy and its folder are gone once the action ends.
        Assert.Empty(Directory.GetFileSystemEntries(lab.Runs));
        Assert.Equal(new PluginMenuItem(PluginId, "Sample export"), Assert.Single(service.EnabledExportActions()));
        Assert.Contains("photo-exported.png", PluginService.Describe("Sample export", result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyPicturesSidecarsAndText_AreSavedBesideThePicture_AndTheRestIsNamed()
    {
        using var lab = PluginLab.Create("mixed");
        var source = lab.WritePicture("photo.png");
        var service = lab.Service();
        service.SetEnabled(PluginId, true);

        var result = await service.RunExportActionAsync(PluginId, source);

        Assert.Equal(PluginRunOutcome.Succeeded, result.Outcome);
        Assert.Equal(["page.url", "shortcut.lnk", "tool.exe"], result.Refused);
        Assert.Equal(
            ["note.txt", "photo-exported.png", "photo.png", "received.txt"],
            Directory.GetFiles(lab.Pictures).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Contains("shortcut.lnk", PluginService.Describe("Sample export", result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARunCannotListTheOtherRunFolders()
    {
        using var lab = PluginLab.Create("peek");
        var source = lab.WritePicture("photo.png");
        Directory.CreateDirectory(Path.Combine(lab.Runs, "another-run"));
        var service = lab.Service();
        service.SetEnabled(PluginId, true);

        var result = await service.RunExportActionAsync(PluginId, source);

        Assert.Equal(PluginRunOutcome.Succeeded, result.Outcome);
        Assert.Equal("denied", File.ReadAllText(Path.Combine(lab.Pictures, "peek.txt")));
    }

    [Fact]
    public async Task ARunNeverOverwritesAFileBesideThePicture()
    {
        using var lab = PluginLab.Create();
        var source = lab.WritePicture("photo.png");
        var existing = Path.Combine(lab.Pictures, "photo-exported.png");
        File.WriteAllText(existing, "mine");
        var service = lab.Service();
        service.SetEnabled(PluginId, true);

        var result = await service.RunExportActionAsync(PluginId, source);

        Assert.Equal(PluginRunOutcome.Succeeded, result.Outcome);
        Assert.Equal("mine", File.ReadAllText(existing));
        Assert.Contains(Path.Combine(lab.Pictures, "photo-exported (2).png"), result.SavedFiles);
    }

    [Fact]
    public async Task ASlowAction_DoesNotHoldTheCaller_HoldsItsFiles_AndIsKilledAtItsTimeLimit()
    {
        using var lab = PluginLab.Create(mode: "sleep", timeoutSeconds: 2);
        var source = lab.WritePicture("photo.png");
        var service = lab.Service();
        service.SetEnabled(PluginId, true);
        var pid = 0;
        using var running = new ManualResetEventSlim();
        service.ProcessStarted += id =>
        {
            pid = id;
            running.Set();
        };

        var clock = Stopwatch.StartNew();
        var run = service.RunExportActionAsync(PluginId, source);
        var returnedAfter = clock.Elapsed;
        Assert.True(running.Wait(TimeSpan.FromSeconds(60)), "The action never started.");
        Assert.False(run.IsCompleted);
        // Nothing can swap the program between its hash check and its end.
        Assert.ThrowsAny<IOException>(() => File.AppendAllText(Path.Combine(lab.PluginFolder, "mode.txt"), "copy"));
        var result = await run;

        Assert.True(returnedAfter < TimeSpan.FromSeconds(1), $"The call took {returnedAfter.TotalMilliseconds:0} ms.");
        Assert.Equal(PluginRunOutcome.TimedOut, result.Outcome);
        Assert.Equal(2, result.TimeoutSeconds);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"The run took {clock.Elapsed.TotalSeconds:0} s.");
        Assert.True(HasEnded(pid), "The action outlived its time limit.");
        Assert.Contains("2 s", PluginService.Describe("Sample export", result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangedFile_TurnsTheActionOff_AndChangingItBackDoesNotTurnItOn()
    {
        using var lab = PluginLab.Create();
        var source = lab.WritePicture("photo.png");
        var service = lab.Service();
        var started = 0;
        service.ProcessStarted += _ => started++;
        service.SetEnabled(PluginId, true);
        var program = Path.Combine(lab.PluginFolder, "sample-export.exe");
        var original = File.ReadAllBytes(program);

        File.WriteAllBytes(program, [.. original, 0]);
        var result = await service.RunExportActionAsync(PluginId, source);
        File.WriteAllBytes(program, original);
        var plugin = Assert.Single(service.Discover());

        Assert.Equal(PluginRunOutcome.TurnedOffBecauseChanged, result.Outcome);
        Assert.Equal(0, started);
        Assert.Equal(PluginState.ChangedSinceEnabled, plugin.State);
        Assert.Empty(service.EnabledExportActions());
        Assert.Equal(PluginRunOutcome.TurnedOffBecauseChanged, (await service.RunExportActionAsync(PluginId, source)).Outcome);
        Assert.Equal(PluginState.On, service.SetEnabled(PluginId, true).State);
    }

    [Fact]
    public void AFileAddedToTheFolder_AlsoTurnsTheActionOff()
    {
        using var lab = PluginLab.Create();
        var service = lab.Service();
        service.SetEnabled(PluginId, true);

        File.WriteAllText(Path.Combine(lab.PluginFolder, "helper.dll"), "new");

        Assert.Equal(PluginState.ChangedSinceEnabled, Assert.Single(service.Discover()).State);
    }

    [Fact]
    public async Task AFailingAction_ReportsItsExitCodeAndLastError()
    {
        using var lab = PluginLab.Create(mode: "fail");
        var source = lab.WritePicture("photo.png");
        var service = lab.Service();
        service.SetEnabled(PluginId, true);

        var result = await service.RunExportActionAsync(PluginId, source);

        Assert.Equal(PluginRunOutcome.Failed, result.Outcome);
        Assert.Equal(3, result.ExitCode);
        Assert.Equal("the picture was not what I wanted", result.Message);
        Assert.Empty(result.SavedFiles);
    }

    [Fact]
    public async Task AnAction_CannotStartAnotherProgram()
    {
        using var lab = PluginLab.Create(mode: "spawn");
        var source = lab.WritePicture("photo.png");
        var service = lab.Service();
        service.SetEnabled(PluginId, true);

        var result = await service.RunExportActionAsync(PluginId, source);

        Assert.Equal(PluginRunOutcome.Succeeded, result.Outcome);
        Assert.Equal("refused", File.ReadAllText(Path.Combine(lab.Pictures, "spawn.txt")));
    }

    [Fact]
    public async Task AnAction_CannotReachTheNetwork_ButWritesInItsRunFolder()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var lab = PluginLab.Create(mode: "connect");
        File.WriteAllText(Path.Combine(lab.PluginFolder, "port.txt"), ((System.Net.IPEndPoint)listener.LocalEndpoint).Port.ToString());
        var source = lab.WritePicture("photo.png");
        var service = lab.Service();
        service.SetEnabled(PluginId, true);

        var result = await service.RunExportActionAsync(PluginId, source);

        Assert.Equal(PluginRunOutcome.Succeeded, result.Outcome);
        Assert.Equal("refused", File.ReadAllText(Path.Combine(lab.Pictures, "connect.txt")));
        Assert.False(listener.Pending());
    }

    [Theory]
    [InlineData("..\\outside.exe", PluginProblem.Executable)]
    [InlineData("C:\\Windows\\System32\\cmd.exe", PluginProblem.Executable)]
    [InlineData("missing.exe", PluginProblem.Executable)]
    [InlineData("mode.txt", PluginProblem.Executable)]
    public void AnExecutableOutsideTheFolderOrMissing_IsRefused(string executable, PluginProblem expected)
    {
        using var lab = PluginLab.Create();
        lab.WriteManifest(new { id = PluginId, name = "Sample export", kind = "export-action", executable });
        var service = lab.Service();

        var enabled = service.SetEnabled(PluginId, true);

        Assert.Equal(PluginState.Unusable, enabled.State);
        Assert.Equal(expected, enabled.Problem);
        Assert.Empty(service.EnabledExportActions());
    }

    [Fact]
    public void AnotherKindOfPlugin_IsListedAsNotRunnableYet()
    {
        using var lab = PluginLab.Create();
        lab.WriteManifest(new { id = PluginId, name = "Sample reader", kind = "reader", executable = "sample-export.exe" });

        var plugin = Assert.Single(lab.Service().Discover());

        Assert.Equal(PluginState.Unusable, plugin.State);
        Assert.Equal(PluginProblem.UnsupportedKind, plugin.Problem);
        Assert.Contains("reader", PluginService.DescribeProblem(plugin.Problem, plugin.ProblemDetail), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"id":"another-name","name":"Sample","kind":"export-action","executable":"sample-export.exe"}""")]
    [InlineData("""{"id":"sample-export","name":"","kind":"export-action","executable":"sample-export.exe"}""")]
    [InlineData("""{"id":"sample-export","name":"Sample","kind":"marketplace","executable":"sample-export.exe"}""")]
    [InlineData("""not json""")]
    public void ABrokenManifest_IsRefused(string manifest)
    {
        using var lab = PluginLab.Create();
        File.WriteAllText(Path.Combine(lab.PluginFolder, PluginService.ManifestFileName), manifest);

        var plugin = Assert.Single(lab.Service().Discover());

        Assert.Equal(PluginState.Unusable, plugin.State);
        Assert.Equal(PluginProblem.Manifest, plugin.Problem);
    }

    [Fact]
    public void ManifestLimits_AreClampedToTheHostsBounds()
    {
        using var lab = PluginLab.Create();
        lab.WriteManifest(new
        {
            id = PluginId,
            name = "Sample export",
            kind = "export-action",
            executable = "sample-export.exe",
            timeoutSeconds = 100_000,
            memoryLimitMegabytes = 1,
        });

        var manifest = Assert.Single(lab.Service().Discover()).Manifest!;

        Assert.Equal(PluginService.MaxTimeoutSeconds, manifest.TimeoutSeconds);
        Assert.Equal(PluginService.MinMemoryLimitMegabytes, manifest.MemoryLimitMegabytes);
    }

    [Fact]
    public void AFolderHoldingALink_IsRefused_AndALinkAddedLaterTurnsTheActionOff()
    {
        using var lab = PluginLab.Create();
        var service = lab.Service();
        service.SetEnabled(PluginId, true);
        var elsewhere = Directory.CreateDirectory(Path.Combine(lab.Root, "elsewhere")).FullName;

        CreateJunction(Path.Combine(lab.PluginFolder, "linked"), elsewhere);
        var plugin = Assert.Single(service.Discover());

        Assert.Equal(PluginState.ChangedSinceEnabled, plugin.State);
        Assert.Equal(PluginProblem.Links, plugin.Problem);
        Assert.Equal(PluginState.Unusable, service.SetEnabled(PluginId, true).State);
    }

    [Fact]
    public void NoPluginsFolder_ListsNothing_AndDoesNotCreateIt()
    {
        using var temp = TestDirectory.Create();
        var root = Path.Combine(temp.Path, "plugins");
        var service = new PluginService(new SettingsService(Path.Combine(temp.Path, "settings.db")), root, Path.Combine(temp.Path, "runs"));

        Assert.Empty(service.Discover());
        Assert.Empty(service.EnabledExportActions());
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task Settings_ListsTheAction_AndItsCheckBoxTurnsItOnAndOff()
    {
        using var lab = PluginLab.Create();
        var service = lab.Service();
        var viewModel = new SettingsViewModel(lab.Settings, plugins: service);
        await viewModel.PluginsLoaded;

        var row = Assert.Single(viewModel.Plugins);
        Assert.True(viewModel.HasPlugins);
        Assert.False(row.IsEnabled);
        Assert.True(row.CanEnable);
        Assert.Equal("Sample export 1.0.0", row.DisplayName);
        Assert.Equal(Images.Localization.Strings.SettingsPluginStateOff, row.StatusText);

        row.IsEnabled = true;
        await row.PendingChange!;
        Assert.True(row.IsEnabled);
        Assert.Contains("SHA-256", row.StatusText, StringComparison.Ordinal);
        Assert.Single(service.EnabledExportActions());

        row.IsEnabled = false;
        await row.PendingChange!;
        Assert.Empty(service.EnabledExportActions());
        Assert.Equal(Images.Localization.Strings.SettingsPluginStateOff, row.StatusText);
    }

    [Fact]
    public async Task Settings_ShowsWhyAnActionWasTurnedOff_AndCantTurnOnABrokenOne()
    {
        using var lab = PluginLab.Create();
        var service = lab.Service();
        service.SetEnabled(PluginId, true);
        File.AppendAllText(Path.Combine(lab.PluginFolder, "mode.txt"), " ");
        var broken = Directory.CreateDirectory(Path.Combine(lab.PluginRoot, "broken")).FullName;
        File.WriteAllText(Path.Combine(broken, PluginService.ManifestFileName), "{}");

        var viewModel = new SettingsViewModel(lab.Settings, plugins: service);
        await viewModel.PluginsLoaded;

        var changed = Assert.Single(viewModel.Plugins, row => row.Id == PluginId);
        var unusable = Assert.Single(viewModel.Plugins, row => row.Id == "broken");
        Assert.False(changed.IsEnabled);
        Assert.Equal(Images.Localization.Strings.SettingsPluginStateChanged, changed.StatusText);
        Assert.False(unusable.CanEnable);
        Assert.Contains("plugin.json", unusable.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void TheOutputMenu_ListsTheActionsThatAreOn()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Images.sln")))
            root = root.Parent!;
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var window = XDocument.Load(Path.Combine(root.FullName, "src", "Images", "MainWindow.xaml"));

        var menu = Assert.Single(window.Descendants(presentation + "MenuItem"),
            item => (string?)item.Attribute("ItemsSource") == "{Binding ExportActions}");

        Assert.Equal("{Binding ExportActions.Count, Converter={StaticResource BoolToVis}}", (string?)menu.Attribute("Visibility"));
        Assert.Contains(menu.Descendants(presentation + "Setter"),
            setter => ((string?)setter.Attribute("Value"))?.Contains("RunExportActionCommand", StringComparison.Ordinal) == true);
    }

    private static bool HasEnded(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.WaitForExit(10_000);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static void CreateJunction(string link, string target)
    {
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe")
        {
            ArgumentList = { "/c", "mklink", "/J", link, target },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        mklink.WaitForExit(30_000);
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "The junction was not created.");
    }

    /// <summary>A plugins folder holding the sample export action, a pictures folder and a run folder.</summary>
    private sealed class PluginLab : IDisposable
    {
        private static readonly Lazy<byte[]> SampleProgram = new(CompileSample);
        private readonly TestDirectory _temp;

        private PluginLab(TestDirectory temp)
        {
            _temp = temp;
            Settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
            PluginRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "plugins")).FullName;
            PluginFolder = Directory.CreateDirectory(Path.Combine(PluginRoot, PluginId)).FullName;
            Pictures = Directory.CreateDirectory(Path.Combine(temp.Path, "pictures")).FullName;
            Runs = Path.Combine(temp.Path, "runs");
        }

        public string Root => _temp.Path;
        public SettingsService Settings { get; }
        public string PluginRoot { get; }
        public string PluginFolder { get; }
        public string Pictures { get; }
        public string Runs { get; }

        public static PluginLab Create(string mode = "copy", int timeoutSeconds = 60)
        {
            var lab = new PluginLab(TestDirectory.Create());
            File.WriteAllBytes(Path.Combine(lab.PluginFolder, "sample-export.exe"), SampleProgram.Value);
            File.WriteAllText(Path.Combine(lab.PluginFolder, "mode.txt"), mode);
            lab.WriteManifest(new
            {
                id = PluginId,
                name = "Sample export",
                version = "1.0.0",
                kind = "export-action",
                executable = "sample-export.exe",
                description = "Copies the picture.",
                timeoutSeconds,
                memoryLimitMegabytes = 256,
            });
            return lab;
        }

        public PluginService Service() => new(Settings, PluginRoot, Runs);

        public void WriteManifest(object manifest)
            => File.WriteAllText(Path.Combine(PluginFolder, PluginService.ManifestFileName), JsonSerializer.Serialize(manifest));

        public string WritePicture(string name)
        {
            var path = Path.Combine(Pictures, name);
            File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4]);
            return path;
        }

        public void Dispose() => _temp.Dispose();

        private static byte[] CompileSample()
        {
            var compiler = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
            Assert.True(File.Exists(compiler), "The .NET Framework C# compiler is required to build the sample plugin.");

            using var temp = TestDirectory.Create();
            var source = temp.WriteFile("Program.cs", SampleSource);
            var output = Path.Combine(temp.Path, "sample-export.exe");
            using var csc = Process.Start(new ProcessStartInfo(compiler)
            {
                ArgumentList = { "/nologo", "/target:exe", "/out:" + output, source },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            var log = csc.StandardOutput.ReadToEnd();
            Assert.True(csc.WaitForExit(120_000) && csc.ExitCode == 0, log);
            return File.ReadAllBytes(output);
        }

        // C# 5, the language of the Framework compiler.
        private const string SampleSource = """
            using System;
            using System.Diagnostics;
            using System.IO;
            using System.Threading;

            static class Program
            {
                static int Main(string[] args)
                {
                    var folder = AppDomain.CurrentDomain.BaseDirectory;
                    var mode = File.ReadAllText(Path.Combine(folder, "mode.txt")).Trim();
                    string input = null, output = null;
                    for (var i = 1; i + 1 < args.Length; i++)
                    {
                        if (args[i] == "--input") input = args[i + 1];
                        if (args[i] == "--output") output = args[i + 1];
                    }

                    if (args.Length == 0 || args[0] != "export" || input == null || output == null)
                    {
                        Console.Error.WriteLine("usage: export --input <file> --output <folder>");
                        return 2;
                    }

                    if (mode == "sleep")
                    {
                        Thread.Sleep(120000);
                        return 0;
                    }

                    if (mode == "fail")
                    {
                        Console.Error.WriteLine("the picture was not what I wanted");
                        return 3;
                    }

                    if (mode == "spawn")
                    {
                        string outcome;
                        try
                        {
                            var start = new ProcessStartInfo("cmd.exe", "/c exit");
                            start.UseShellExecute = false;
                            start.CreateNoWindow = true;
                            Process.Start(start).WaitForExit();
                            outcome = "started";
                        }
                        catch (Exception)
                        {
                            outcome = "refused";
                        }

                        File.WriteAllText(Path.Combine(output, "spawn.txt"), outcome);
                        return 0;
                    }

                    if (mode == "connect")
                    {
                        var port = int.Parse(File.ReadAllText(Path.Combine(folder, "port.txt")).Trim());
                        string outcome;
                        try
                        {
                            using (var client = new System.Net.Sockets.TcpClient())
                                client.Connect("127.0.0.1", port);
                            outcome = "connected";
                        }
                        catch (Exception)
                        {
                            outcome = "refused";
                        }

                        // Written through the run folder's temp, then into the output folder.
                        var scratch = Path.Combine(Environment.GetEnvironmentVariable("TEMP"), "outcome.txt");
                        File.WriteAllText(scratch, outcome);
                        File.WriteAllText(Path.Combine(output, "connect.txt"), File.ReadAllText(scratch));
                        return 0;
                    }

                    if (mode == "mixed")
                    {
                        foreach (var other in new[] { "shortcut.lnk", "page.url", "tool.exe", "note.txt" })
                            File.WriteAllText(Path.Combine(output, other), "made by the plugin");
                    }

                    if (mode == "peek")
                    {
                        // The runs folder around this run's own folder must stay shut.
                        var runs = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(input)));
                        string outcome;
                        try
                        {
                            outcome = Directory.GetDirectories(runs).Length.ToString();
                        }
                        catch (UnauthorizedAccessException)
                        {
                            outcome = "denied";
                        }

                        File.WriteAllText(Path.Combine(output, "peek.txt"), outcome);
                        return 0;
                    }

                    var name = Path.GetFileNameWithoutExtension(input) + "-exported" + Path.GetExtension(input);
                    File.Copy(input, Path.Combine(output, name));
                    File.WriteAllText(Path.Combine(output, "received.txt"), input);
                    Console.WriteLine("Exported " + Path.GetFileName(input));
                    return 0;
                }
            }
            """;
    }
}
