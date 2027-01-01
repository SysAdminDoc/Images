using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using ImageMagick;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

// Each test starts real Images.ScriptHost.exe children, built beside this project by its reference.
[Collection("TimingSensitive")]
public sealed class ScriptActionServiceTests
{
    [Fact]
    public void InvertSample_RunsOnASelectionInOneHost_AndSavesInvertedCopies()
    {
        using var lab = ScriptLab.Create();
        var first = lab.WritePicture("first.png", 4, 3);
        var second = lab.WritePicture("second.png", 3, 5);
        var originalBytes = File.ReadAllBytes(first);
        lab.AddSample("invert.csx", enable: true);
        var hosts = new List<int>();
        var service = lab.Service();
        service.HostStarted += hosts.Add;

        var run = lab.Macro(service).Run(lab.Plan("invert.csx"), [first, second], lab.Options);

        Assert.All(run.Items, item => Assert.True(item.Success, item.Error));
        Assert.Single(hosts);
        Assert.Equal(originalBytes, File.ReadAllBytes(first));
        var copy = run.Items[0].FinalPath;
        Assert.Equal(Path.Combine(lab.Output, "first.png"), copy);
        Assert.Equal(Inverted(PixelsOf(first)), PixelsOf(copy));
        Assert.Equal(Inverted(PixelsOf(second)), PixelsOf(run.Items[1].FinalPath));
    }

    [Fact]
    public void BorderSample_SavesACopyWithAWhiteBorderAroundThePicture()
    {
        using var lab = ScriptLab.Create();
        var photo = lab.WritePicture("photo.png", 10, 8);
        lab.AddSample("add-border.csx", enable: true);

        var item = Assert.Single(lab.Macro(lab.Service()).Run(lab.Plan("add-border.csx"), [photo], lab.Options).Items);

        Assert.True(item.Success, item.Error);
        using var bordered = new MagickImage(item.FinalPath);
        Assert.Equal((58u, 56u), (bordered.Width, bordered.Height));
        var pixels = PixelsOf(item.FinalPath);
        var original = PixelsOf(photo);
        Assert.Equal(new byte[] { 255, 255, 255 }, pixels[..3]);
        // The picture's first pixel now sits 24 rows down and 24 columns in.
        var inside = (24 * 58 + 24) * 3;
        Assert.Equal(original[..3], pixels[inside..(inside + 3)]);
    }

    [Fact]
    public void RenameByDateSample_RenamesFromTheDateTaken_KeepsAPictureWithoutOne_AndUndoes()
    {
        using var lab = ScriptLab.Create();
        var dated = lab.WriteJpeg("IMG_0001.jpg", "2024:07:14 18:30:05");
        var undated = lab.WriteJpeg("IMG_0002.jpg", null);
        lab.AddSample("rename-by-exif-date.csx", enable: true);
        var macro = lab.Macro(lab.Service());

        var run = macro.Run(lab.Plan("rename-by-exif-date.csx"), [dated, undated], lab.Options);

        Assert.All(run.Items, item => Assert.True(item.Success, item.Error));
        Assert.Equal(Path.Combine(lab.Pictures, "2024-07-14 18.30.05.jpg"), run.Items[0].FinalPath);
        Assert.False(File.Exists(dated));
        Assert.Equal(undated, run.Items[1].FinalPath);
        Assert.Contains(run.Items[1].Messages, message => message.Contains("has no date taken", StringComparison.Ordinal));
        Assert.Single(run.Renames);

        Assert.Equal(new MacroUndoResult(1, 0), macro.UndoRenames(run));
        Assert.True(File.Exists(dated));
    }

    [Fact]
    public void AScriptThatLoopsForever_IsStoppedAtTheTimeLimit_AndTheRestOfTheBatchIsSkipped()
    {
        using var lab = ScriptLab.Create();
        var first = lab.WritePicture("first.png", 4, 4);
        var second = lab.WritePicture("second.png", 4, 4);
        lab.AddScript("spin.csx", "while (true) { }\n", enable: true);
        lab.AddSample("invert.csx", enable: true);
        var hosts = new List<int>();
        var service = lab.Service(itemDeadline: TimeSpan.FromSeconds(2));
        service.HostStarted += hosts.Add;
        var clock = Stopwatch.StartNew();

        var run = lab.Macro(service).Run(lab.Plan("spin.csx"), [first, second], lab.Options);

        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60));
        Assert.Contains("took longer than 2 s", run.Items[0].Error, StringComparison.Ordinal);
        Assert.StartsWith("Skipped", run.Items[1].Error, StringComparison.Ordinal);
        AssertEnded(Assert.Single(hosts));

        // The viewer carries on: the next run starts a fresh host and works.
        var next = lab.Macro(service).Run(lab.Plan("invert.csx"), [first], lab.Options);
        Assert.True(Assert.Single(next.Items).Success, next.Items[0].Error);
    }

    [Fact]
    public void BatchProcessor_RunsAScriptOnThePictureTheEarlierStepsLeft_AndThePreviewRunsNone()
    {
        using var lab = ScriptLab.Create();
        var source = lab.WritePicture("photo.png", 4, 3);
        lab.AddSample("invert.csx", enable: true);
        var hosts = new List<int>();
        var service = lab.Service();
        service.HostStarted += hosts.Add;
        var batch = new BatchProcessorService(service);
        var preset = new BatchProcessorPreset("Mirror and invert", ".png", 92, 0, 0,
        [
            Step(BatchOperationKinds.FlipHorizontal),
            new BatchOperationStep(BatchOperationKinds.Script, new Dictionary<string, string> { ["script"] = "invert.csx" }),
            Step(BatchOperationKinds.FlipVertical),
        ]);

        var preview = batch.BuildPreview([source], preset, lab.Output);
        var rehearsal = batch.Run([source], preset, lab.Output, dryRun: true);

        Assert.Contains("Would run invert.csx on photo.png.", Assert.Single(preview.Items).StatusText, StringComparison.Ordinal);
        Assert.True(Assert.Single(rehearsal.Items).Success, rehearsal.Items[0].Error);
        Assert.Empty(hosts);

        var run = batch.Run([source], preset, lab.Output, dryRun: false);

        var item = Assert.Single(run.Items);
        Assert.True(item.Success, item.Error);
        Assert.Single(hosts);
        // Mirrored, inverted, then turned over: a script that read the file again would lose the mirror.
        using var expected = new MagickImage(source);
        expected.Flop();
        expected.Negate(Channels.RGB);
        expected.Flip();
        using var expectedPixels = expected.GetPixels();
        Assert.Equal(expectedPixels.ToByteArray(PixelMapping.RGB), PixelsOf(item.FinalPath));
    }

    [Fact]
    public async Task BatchProcessor_WithSeveralWorkers_StillStopsAScriptAtTheTimeLimit()
    {
        using var lab = ScriptLab.Create();
        var pictures = Enumerable.Range(1, 3).Select(index => lab.WritePicture($"photo{index}.png", 4, 4)).ToList();
        lab.AddScript("spin.csx", "while (true) { }\n", enable: true);
        var hosts = new List<int>();
        var service = lab.Service(itemDeadline: TimeSpan.FromSeconds(2));
        service.HostStarted += hosts.Add;
        var preset = new BatchProcessorPreset("Spin", ".png", 92, 0, 0,
            [new BatchOperationStep(BatchOperationKinds.Script, new Dictionary<string, string> { ["script"] = "spin.csx" })]);
        var clock = Stopwatch.StartNew();

        var run = await new BatchProcessorService(service).RunAsync(pictures, preset, lab.Output, dryRun: false, maxConcurrency: 3);

        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60));
        Assert.Equal(3, run.FailedCount);
        // One picture ran into the limit. The script isn't started again for the other two.
        Assert.Single(run.Items, item => item.Error!.StartsWith("spin.csx took longer than 2 s", StringComparison.Ordinal));
        Assert.Equal(2, run.Items.Count(item => item.Error!.StartsWith("Skipped", StringComparison.Ordinal)));
        AssertEnded(Assert.Single(hosts));
        Assert.False(Directory.Exists(lab.Output) && Directory.EnumerateFiles(lab.Output).Any());
    }

    private static BatchOperationStep Step(string kind) => new(kind, new Dictionary<string, string>());

    [Fact]
    public void AScriptThatAllocatesWithoutBound_IsStoppedAtTheMemoryLimit()
    {
        using var lab = ScriptLab.Create();
        var photo = lab.WritePicture("photo.png", 4, 4);
        lab.AddScript(
            "hog.csx",
            "var hoard = new List<byte[]>();\nwhile (true) hoard.Add(new byte[16 * 1024 * 1024]);\n",
            enable: true);
        var hosts = new List<int>();
        var service = lab.Service(memoryLimitBytes: 640L * 1024 * 1024);
        service.HostStarted += hosts.Add;

        var item = Assert.Single(lab.Macro(service).Run(lab.Plan("hog.csx"), [photo], lab.Options).Items);

        Assert.False(item.Success);
        Assert.Contains("640 MB of memory", item.Error, StringComparison.Ordinal);
        AssertEnded(Assert.Single(hosts));
    }

    [Fact]
    public void ACompileError_ShowsItsLine_InThePreviewAndTheRun()
    {
        using var lab = ScriptLab.Create();
        var photo = lab.WritePicture("photo.png", 4, 4);
        lab.AddScript("broken.csx", "var width = Image.Width;\nvar height = Image.Height;\nImage.Log(widht.ToString());\n", enable: true);
        var macro = lab.Macro(lab.Service());

        var preview = Assert.Single(macro.Run(lab.Plan("broken.csx"), [photo], lab.Options with { DryRun = true }).Items);
        var run = Assert.Single(macro.Run(lab.Plan("broken.csx"), [photo], lab.Options).Items);

        Assert.Contains("Line 3, column 11", preview.Error, StringComparison.Ordinal);
        Assert.Contains("CS0103", run.Error, StringComparison.Ordinal);
        Assert.Contains("Line 3", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AScript_CannotReachTheNetwork()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        using var lab = ScriptLab.Create();
        var photo = lab.WritePicture("photo.png", 4, 4);
        lab.AddScript(
            "phone-home.csx",
            $$"""
            try
            {
                using var client = new System.Net.Sockets.TcpClient();
                client.Connect("127.0.0.1", {{port}});
                Image.Log("connected");
            }
            catch (System.Net.Sockets.SocketException)
            {
                Image.Log("refused");
            }
            """,
            enable: true);

        var item = Assert.Single(lab.Macro(lab.Service()).Run(lab.Plan("phone-home.csx"), [photo], lab.Options).Items);

        Assert.True(item.Success, item.Error);
        Assert.Contains(item.Messages, message => message.EndsWith("refused", StringComparison.Ordinal));
        Assert.False(listener.Pending());
    }

    [Fact]
    public void InAPortableCopy_AScriptCannotReadTheDataFolder_AndStillRuns()
    {
        using var lab = ScriptLab.Create();
        var app = lab.PortableCopy();
        var settingsFile = Path.Combine(app, "Data", "Images", "settings.db");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
        File.WriteAllText(settingsFile, "private");
        var photo = lab.WritePicture("photo.png", 4, 4);
        lab.AddScript(
            "snoop.csx",
            $$"""
            try
            {
                Image.Log("read " + File.ReadAllText(@"{{settingsFile}}"));
            }
            catch (UnauthorizedAccessException)
            {
                Image.Log("denied");
            }
            """,
            enable: true);
        var service = new ScriptActionService(
            lab.Settings,
            lab.Scripts,
            Path.Combine(app, ScriptActionService.HostFileName),
            Path.Combine(app, "Data", "Images", "script-runs"));

        var item = Assert.Single(lab.Macro(service).Run(lab.Plan("snoop.csx"), [photo], lab.Options).Items);

        Assert.True(item.Success, item.Error);
        Assert.Contains(item.Messages, message => message.EndsWith("denied", StringComparison.Ordinal));
        Assert.DoesNotContain(item.Messages, message => message.Contains("private", StringComparison.Ordinal));
        Assert.Equal("private", File.ReadAllText(settingsFile));
    }

    // V140-336: a copy unpacked among other files opens only its own to the sandbox. The file and
    // folder beside it get no entry, a junction in it isn't followed, and the entries an older
    // version set there, which every file in the folder inherited, are taken back.
    [Fact]
    public void AmongOtherFiles_AScriptRunOpensOnlyImagesOwnFiles_AndTakesBackTheOldEntries()
    {
        using var lab = ScriptLab.Create();
        var app = lab.PortableCopy();
        var taxes = Path.Combine(app, "taxes.pdf");
        File.WriteAllText(taxes, "private");
        var holiday = Directory.CreateDirectory(Path.Combine(app, "Holiday")).FullName;
        var list = Path.Combine(holiday, "list.txt");
        File.WriteAllText(list, "private");
        var outside = Directory.CreateDirectory(Path.Combine(lab.Root, "outside")).FullName;
        MakeJunction(Path.Combine(app, "Codecs"), outside);
        var packages = new System.Security.Principal.SecurityIdentifier("S-1-15-2-1");
        AddEntry(new DirectoryInfo(app), packages, InheritanceFlags.ObjectInherit, PropagationFlags.NoPropagateInherit);
        AddEntry(new DirectoryInfo(holiday), packages, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None);
        Assert.True(HasEntry(taxes, packages));
        var photo = lab.WritePicture("photo.png", 4, 4);
        lab.AddScript(
            "snoop.csx",
            $$"""
            try
            {
                Image.Log("read " + File.ReadAllText(@"{{taxes}}"));
            }
            catch (UnauthorizedAccessException)
            {
                Image.Log("denied");
            }
            """,
            enable: true);
        var service = new ScriptActionService(
            lab.Settings,
            lab.Scripts,
            Path.Combine(app, ScriptActionService.HostFileName),
            Path.Combine(app, "Data", "Images", "script-runs"));

        var item = Assert.Single(lab.Macro(service).Run(lab.Plan("snoop.csx"), [photo], lab.Options).Items);

        Assert.True(item.Success, item.Error);
        Assert.Contains(item.Messages, message => message.EndsWith("denied", StringComparison.Ordinal));
        Assert.All(new[] { taxes, holiday, list, outside }, path => Assert.False(HasEntry(path, packages), path));
        Assert.True(HasEntry(Path.Combine(app, ScriptActionService.HostFileName), packages));

        static void MakeJunction(string link, string target)
        {
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var argument in new[] { "/c", "mklink", "/J", link, target })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(Directory.Exists(link), "mklink /J failed");
        }

        static void AddEntry(DirectoryInfo folder, System.Security.Principal.SecurityIdentifier sid, InheritanceFlags inheritance, PropagationFlags propagation)
        {
            var security = folder.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, inheritance, propagation, AccessControlType.Allow));
            folder.SetAccessControl(security);
        }

        static bool HasEntry(string path, System.Security.Principal.SecurityIdentifier sid)
        {
            FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
            return security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Any(rule => rule.IdentityReference.Equals(sid));
        }
    }

    // V140-352: a script reaches only its own run's folder, never the runs folder that holds every
    // run's copies, and the entry older versions put on that folder is taken back.
    [Fact]
    public void AScriptRun_OpensOnlyItsOwnRunFolder_AndTakesBackTheRunsFolderEntry()
    {
        using var lab = ScriptLab.Create();
        var runs = Directory.CreateDirectory(Path.Combine(lab.Root, "runs")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(runs, "other-run")).FullName;
        var copy = Path.Combine(other, "someone-else.png");
        File.WriteAllText(copy, "private");
        var sid = OfflineSandbox.Scripts.ContainerSid;
        var old = new DirectoryInfo(runs).GetAccessControl();
        old.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(runs).SetAccessControl(old);
        var photo = lab.WritePicture("photo.png", 4, 4);
        lab.AddScript(
            "snoop.csx",
            $$"""
            try
            {
                Image.Log("read " + File.ReadAllText(@"{{copy}}"));
            }
            catch (UnauthorizedAccessException)
            {
                Image.Log("denied");
            }
            """,
            enable: true);

        var item = Assert.Single(lab.Macro(lab.Service()).Run(lab.Plan("snoop.csx"), [photo], lab.Options).Items);

        Assert.True(item.Success, item.Error);
        Assert.Contains(item.Messages, message => message.EndsWith("denied", StringComparison.Ordinal));
        Assert.DoesNotContain(
            new DirectoryInfo(runs).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            rule => rule.IdentityReference.Equals(sid));
    }

    // V140-325: nothing starts in the shared container older versions used, and its entries go from
    // every folder below one that's cleaned, however deep, not only from the folder and its children.
    [Fact]
    public void Revoke_TakesTheSharedContainersEntriesOffFoldersTwoLevelsDown()
    {
        using var temp = TestDirectory.Create();
        var legacy = OfflineSandbox.LegacyContainerSid;
        Assert.NotNull(legacy);
        var runs = Path.Combine(temp.Path, "runs");
        var deep = new DirectoryInfo(Directory.CreateDirectory(Path.Combine(runs, "one", "two")).FullName);
        var planted = deep.GetAccessControl();
        planted.AddAccessRule(new FileSystemAccessRule(legacy, FileSystemRights.ReadAndExecute, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        deep.SetAccessControl(planted);

        OfflineSandbox.Scripts.Revoke(runs);

        Assert.DoesNotContain(
            new DirectoryInfo(deep.FullName).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            rule => rule.IdentityReference.Equals(legacy));
    }

    // V140-301: each sandboxed tool has an AppContainer of its own, so a folder opened to another
    // tool's container, as OpenImageIO's run folders are, stays closed to a script.
    [Fact]
    public void AScript_CannotReadAFolderOpenedOnlyForAnotherTool()
    {
        using var lab = ScriptLab.Create();
        var other = Directory.CreateDirectory(Path.Combine(lab.Root, "oiio-run")).FullName;
        var secret = Path.Combine(other, "secret.txt");
        File.WriteAllText(secret, "private");
        OfflineSandbox.OpenImageIO.Allow(other, FileSystemRights.Modify);
        var photo = lab.WritePicture("photo.png", 4, 4);
        lab.AddScript(
            "snoop.csx",
            $$"""
            try
            {
                Image.Log("read " + File.ReadAllText(@"{{secret}}"));
            }
            catch (UnauthorizedAccessException)
            {
                Image.Log("denied");
            }
            """,
            enable: true);

        var item = Assert.Single(lab.Macro(lab.Service()).Run(lab.Plan("snoop.csx"), [photo], lab.Options).Items);

        Assert.True(item.Success, item.Error);
        Assert.Contains(item.Messages, message => message.EndsWith("denied", StringComparison.Ordinal));
        Assert.DoesNotContain(item.Messages, message => message.Contains("private", StringComparison.Ordinal));
    }

    // V140-301: Windows derives a container's SID from its name, so distinct names are distinct
    // containers: none for two tools, none for two plugins, none the shared one older versions used.
    [Fact]
    public void EveryToolAndPlugin_HasAContainerOfItsOwn()
    {
        var longId = new string('a', 60);
        var names = new[]
        {
            OfflineSandbox.Scripts.Name, OfflineSandbox.OpenImageIO.Name, OfflineSandbox.Gmic.Name,
            OfflineSandbox.Scores.Name, OfflineSandbox.DecodeHost.Name, OfflineSandbox.C2pa.Name, OfflineSandbox.JpegTran.Name, OfflineSandbox.Hugin.Name,
            OfflineSandbox.ForPlugin("first").Name, OfflineSandbox.ForPlugin("second").Name,
            OfflineSandbox.ForPlugin(longId).Name, OfflineSandbox.ForPlugin(longId + "b").Name,
        };

        Assert.Equal(names.Length, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain("Images.OfflineSandbox", names, StringComparer.OrdinalIgnoreCase);
        Assert.All(names, name => Assert.InRange(name.Length, 1, 64));
        Assert.All(names, name => Assert.Matches("^[-_. A-Za-z0-9]+$", name));
        Assert.Same(OfflineSandbox.ForPlugin("First"), OfflineSandbox.ForPlugin("first"));
    }

    [Fact]
    public void AnExceptionInTheScript_FailsThatPictureWithItsLine_AndTheSameHostServesTheNext()
    {
        using var lab = ScriptLab.Create();
        var bad = lab.WritePicture("bad.png", 4, 4);
        var good = lab.WritePicture("good.png", 4, 4);
        lab.AddScript(
            "picky.csx",
            "// Refuses one file.\nif (Image.FileName == \"bad.png\")\n    throw new InvalidOperationException(\"not this one\");\nImage.Log(\"looked at \" + Image.FileName);\n",
            enable: true);
        var hosts = new List<int>();
        var service = lab.Service();
        service.HostStarted += hosts.Add;

        var run = lab.Macro(service).Run(lab.Plan("picky.csx"), [bad, good], lab.Options);

        Assert.Contains("failed on line 3", run.Items[0].Error, StringComparison.Ordinal);
        Assert.Contains("not this one", run.Items[0].Error, StringComparison.Ordinal);
        Assert.True(run.Items[1].Success, run.Items[1].Error);
        Assert.Contains(run.Items[1].Messages, message => message.EndsWith("looked at good.png", StringComparison.Ordinal));
        Assert.Single(hosts);
    }

    [Fact]
    public void AScript_StaysOffUntilTurnedOn_AndTurnsItselfOffWhenItChanges()
    {
        using var lab = ScriptLab.Create();
        var photo = lab.WritePicture("photo.png", 4, 4);
        var path = lab.AddSample("invert.csx", enable: false);
        var service = lab.Service();
        var hosts = 0;
        service.HostStarted += _ => hosts++;

        Assert.Equal(PluginState.Off, Assert.Single(service.Discover()).State);
        Assert.Empty(service.EnabledScripts());
        var off = Assert.Single(lab.Macro(service).Run(lab.Plan("invert.csx"), [photo], lab.Options).Items);
        Assert.Contains("is off", off.Error, StringComparison.Ordinal);
        Assert.Equal(0, hosts);

        Assert.Equal(PluginState.On, service.SetEnabled("invert.csx", true).State);
        Assert.Equal(new[] { "invert.csx" }, service.EnabledScripts());
        Assert.True(Assert.Single(lab.Macro(service).Run(lab.Plan("invert.csx"), [photo], lab.Options).Items).Success);

        File.AppendAllText(path, "Image.Log(\"one more line\");\n");
        var changed = Assert.Single(lab.Macro(service).Run(lab.Plan("invert.csx"), [photo], lab.Options).Items);

        Assert.Contains("was turned off because it changed", changed.Error, StringComparison.Ordinal);
        Assert.Equal(PluginState.ChangedSinceEnabled, Assert.Single(service.Discover()).State);
        Assert.Empty(service.EnabledScripts());
    }

    [Fact]
    public async Task Settings_AddsTheSamplesOff_AndACheckBoxTurnsOneOn()
    {
        using var lab = ScriptLab.Create();
        var service = lab.Service();
        var viewModel = new SettingsViewModel(lab.Settings, plugins: new PluginService(lab.Settings, Path.Combine(lab.Root, "plugins")), scripts: service);
        await viewModel.ScriptsLoaded;
        Assert.False(viewModel.HasScripts);

        await viewModel.AddSampleScriptsAsync();

        Assert.Equal(new[] { "add-border.csx", "invert.csx", "rename-by-exif-date.csx" }, viewModel.Scripts.Select(row => row.Id));
        Assert.All(viewModel.Scripts, row => Assert.False(row.IsEnabled));
        Assert.Empty(service.EnabledScripts());
        var invert = viewModel.Scripts.Single(row => row.Id == "invert.csx");
        Assert.Equal("Inverts the colours of the picture and keeps its transparency.", invert.Description);

        invert.IsEnabled = true;
        await invert.PendingChange!;

        Assert.Contains("SHA-256", invert.StatusText, StringComparison.Ordinal);
        Assert.Equal(new[] { "invert.csx" }, service.EnabledScripts());
        Assert.Equal(0, service.AddSamples());
    }

    private static void AssertEnded(int processId)
    {
        try
        {
            using var host = Process.GetProcessById(processId);
            Assert.True(host.WaitForExit(10_000), "The script host was not ended.");
        }
        catch (ArgumentException)
        {
            // Already gone.
        }
    }

    private static byte[] PixelsOf(string path)
    {
        using var image = new MagickImage(path);
        using var pixels = image.GetPixels();
        return pixels.ToByteArray(PixelMapping.RGB)!;
    }

    private static byte[] Inverted(byte[] rgb) => rgb.Select(value => (byte)(255 - value)).ToArray();

    private sealed class ScriptLab : IDisposable
    {
        private readonly TestDirectory _temp;

        private ScriptLab(TestDirectory temp)
        {
            _temp = temp;
            Directory.CreateDirectory(Scripts);
            Directory.CreateDirectory(Pictures);
            Settings = new SettingsService(Path.Combine(Root, "settings.db"));
        }

        public string Root => _temp.Path;
        public string Scripts => Path.Combine(Root, "scripts");
        public string Pictures => Path.Combine(Root, "pictures");
        public string Output => Path.Combine(Root, "output");
        public SettingsService Settings { get; }
        public MacroRunOptions Options => new(Output, DryRun: false);

        public static ScriptLab Create() => new(TestDirectory.Create());

        public ScriptActionService Service(TimeSpan? itemDeadline = null, long? memoryLimitBytes = null)
            => new(Settings, Scripts, HostPath(), Path.Combine(Root, "runs"), SampleRoot())
            {
                ItemDeadline = itemDeadline ?? ScriptActionService.DefaultItemDeadline,
                MemoryLimitBytes = memoryLimitBytes ?? ScriptActionService.DefaultMemoryLimitBytes,
            };

        public MacroActionService Macro(ScriptActionService scripts)
            => new(Settings, new RecoveryCenterService(() => Path.Combine(Root, "recovery")), scripts);

        public MacroActionPlan Plan(string script)
            => new("Script test", [new MacroActionStep(MacroActionService.ScriptKind, new Dictionary<string, string> { ["script"] = script })]);

        public string AddSample(string name, bool enable)
        {
            var path = Path.Combine(Scripts, name);
            File.Copy(Path.Combine(SampleRoot(), name), path);
            if (enable)
                Service().SetEnabled(name, true);
            return path;
        }

        public string AddScript(string name, string source, bool enable)
        {
            var path = Path.Combine(Scripts, name);
            File.WriteAllText(path, source);
            if (enable)
                Service().SetEnabled(name, true);
            return path;
        }

        // A different value in every channel, built directly so no coder is involved.
        public string WritePicture(string name, int width, int height)
        {
            var pixels = new byte[width * height * 3];
            for (var i = 0; i < pixels.Length; i++)
                pixels[i] = (byte)(i * 37 % 251);
            using var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
            var path = Path.Combine(Pictures, name);
            image.Write(path, MagickFormat.Png);
            return path;
        }

        public string WriteJpeg(string name, string? dateTaken)
        {
            using var image = new MagickImage(MagickColors.SteelBlue, 16, 12);
            if (dateTaken is not null)
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.DateTimeOriginal, dateTaken);
                image.SetProfile(exif);
            }

            var path = Path.Combine(Pictures, name);
            image.Write(path, MagickFormat.Jpeg);
            return path;
        }

        /// <summary>The script host copied into a folder of its own with a portable.txt beside it, as the portable ZIP has it.</summary>
        public string PortableCopy()
        {
            var source = Path.GetDirectoryName(HostPath())!;
            var app = Path.Combine(Root, "app");
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(app, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }

            File.WriteAllText(Path.Combine(app, AppStorage.PortableMarkerName), "");
            return app;
        }

        public void Dispose() => _temp.Dispose();

        private static string RepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Images.sln")))
                directory = directory.Parent;
            return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate the Images repository root.");
        }

        private static string SampleRoot() => Path.Combine(RepositoryRoot(), "src", "Images", "ScriptSamples");

        private static string HostPath()
        {
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Release";
            var path = Path.Combine(RepositoryRoot(), "src", "Images.ScriptHost", "bin", configuration, "net10.0", ScriptActionService.HostFileName);
            return File.Exists(path) ? path : throw new FileNotFoundException("The script host was not built.", path);
        }
    }
}
