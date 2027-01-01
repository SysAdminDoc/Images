using System.Diagnostics;
using System.IO;
using Images.Services;

namespace Images.Tests;

// Tests here assert on child-process, HTTP-stream, cancellation, and concurrency-counter timing.
// Under full parallel load on high-core machines these get CPU-starved and flake, so the whole
// group is serialized (and does not race the parallel bucket) via this non-parallel collection.
[CollectionDefinition("TimingSensitive", DisableParallelization = true)]
public sealed class TimingSensitiveCollection { }

[Collection("TimingSensitive")]
public sealed class CodecRuntimeTests
{
    [Fact]
    public void Status_IsNotNull()
    {
        var status = CodecRuntime.Status;

        Assert.NotNull(status);
    }

    [Fact]
    public void Configure_ReturnsCodecRuntimeStatus()
    {
        var status = CodecRuntime.Configure();

        Assert.NotNull(status);
        Assert.IsType<CodecRuntimeStatus>(status);
    }

    [Fact]
    public void Status_HasNonNullMagickStatus()
    {
        var status = CodecRuntime.Status;

        Assert.NotNull(status.MagickStatus);
        Assert.NotEmpty(status.MagickStatus);
    }

    [Fact]
    public void Status_HasNonNullDocumentStatus()
    {
        var status = CodecRuntime.Status;

        Assert.NotNull(status.DocumentStatus);
        Assert.NotEmpty(status.DocumentStatus);
    }

    [Fact]
    public void RunVersionProbe_DrainsStderrWhileWaiting()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add("$payload = 'x' * 200000; [Console]::Error.Write($payload); [Console]::Out.Write('10.02.1')");

        var version = CodecRuntime.RunVersionProbe(psi, timeoutMs: 5000);

        Assert.Equal("10.02.1", version);
    }

    [Fact]
    public void EnumerateGhostscriptInstalls_PutsNewestVersionFirst()
    {
        using var temp = new GhostscriptInstallFixture("gs9.26", "gs9.56.1", "gs10.01.2", "gs10.08.1", "gs10.10.0");

        var order = CodecRuntime.EnumerateGhostscriptInstalls(temp.Root)
            .Select(Path.GetFileName)
            .Where(name => !string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Equal(["gs10.10.0", "gs10.08.1", "gs10.01.2", "gs9.56.1", "gs9.26"], order);
    }

    [Fact]
    public void SelectGhostscript_TakesTheNewerInstallWhenAnOlderOneSitsBesideIt()
    {
        using var temp = new GhostscriptInstallFixture("gs9.56.1", "gs10.08.1");
        var candidates = CodecRuntime.EnumerateGhostscriptInstalls(temp.Root)
            .Select(path => (path, "installed Ghostscript"));

        var selection = CodecRuntime.SelectGhostscript(candidates);

        Assert.Equal(temp.BinOf("gs10.08.1"), selection.Directory);
        Assert.Equal(new Version(10, 8, 1), selection.Version);
        Assert.Empty(selection.Rejections);
    }

    [Fact]
    public void SelectGhostscript_RefusesAnOldInstallAndSaysWhy()
    {
        using var temp = new GhostscriptInstallFixture("gs9.56.1");
        var candidates = CodecRuntime.EnumerateGhostscriptInstalls(temp.Root)
            .Select(path => (path, "installed Ghostscript"));

        var selection = CodecRuntime.SelectGhostscript(candidates);

        Assert.Null(selection.Directory);
        var reason = Assert.Single(selection.Rejections);
        Assert.Contains("installed Ghostscript 9.56.1", reason, StringComparison.Ordinal);
        Assert.Contains("older than 10.08.1", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectGhostscript_PassesOverAnOldOverrideAndFallsBackToTheNextCopy()
    {
        using var temp = new GhostscriptInstallFixture("override", "bundled");
        var overrideDir = temp.BinOf("override");
        var bundledDir = temp.BinOf("bundled");
        (string Path, string Source)[] candidates =
        [
            (overrideDir, "IMAGES_GHOSTSCRIPT_DIR"),
            (bundledDir, "bundled Ghostscript"),
        ];

        var selection = CodecRuntime.SelectGhostscript(
            candidates,
            directory => directory == overrideDir ? new Version(9, 56, 1) : new Version(10, 8, 1));

        Assert.Equal(bundledDir, selection.Directory);
        Assert.Equal("bundled Ghostscript", selection.Source);
        var reason = Assert.Single(selection.Rejections);
        Assert.Contains("IMAGES_GHOSTSCRIPT_DIR 9.56.1", reason, StringComparison.Ordinal);
        Assert.Contains(overrideDir, reason, StringComparison.Ordinal);
    }

    // V140-324: only a Ghostscript IMAGES_GHOSTSCRIPT_DIR picked is opened to the decoder's
    // container; the bundled copy and Program Files are readable to it already.
    [Fact]
    public void GhostscriptFolderToOpen_IsTheOverrideFolder_OnlyWhenTheOverrideIsInUse()
    {
        using var temp = TestDirectory.Create();
        static CodecRuntimeStatus Using(string source, string? directory)
            => new(directory is not null, directory, source, "", "");

        Assert.Equal(Path.GetFullPath(temp.Path),
            CodecRuntime.GhostscriptFolderToOpen(Using("IMAGES_GHOSTSCRIPT_DIR", Path.Combine(temp.Path, "bin")), temp.Path));
        Assert.Null(CodecRuntime.GhostscriptFolderToOpen(Using("bundled Ghostscript", Path.Combine(temp.Path, "bin")), temp.Path));
        Assert.Null(CodecRuntime.GhostscriptFolderToOpen(Using("Not found", null), temp.Path));
        Assert.Null(CodecRuntime.GhostscriptFolderToOpen(Using("IMAGES_GHOSTSCRIPT_DIR", temp.Path), Path.Combine(temp.Path, "gone")));

        Assert.True(OfflineSandbox.DecodeHost.Allow(temp.Path, System.Security.AccessControl.FileSystemRights.ReadAndExecute));
        Assert.True(OfflineSandbox.DecodeHost.Allows(
            new DirectoryInfo(temp.Path).GetAccessControl(System.Security.AccessControl.AccessControlSections.Access),
            System.Security.AccessControl.FileSystemRights.ReadAndExecute));
    }

    [Fact]
    public void SelectGhostscript_RefusesACopyWhoseVersionCannotBeRead()
    {
        using var temp = new GhostscriptInstallFixture("custom-build");
        (string Path, string Source)[] candidates = [(temp.BinOf("custom-build"), "IMAGES_GHOSTSCRIPT_DIR")];

        var selection = CodecRuntime.SelectGhostscript(candidates);

        Assert.Null(selection.Directory);
        Assert.Contains("version could not be read", Assert.Single(selection.Rejections), StringComparison.Ordinal);
    }

    [Fact]
    public void SelectGhostscript_ReportsTheSameFolderOnce()
    {
        using var temp = new GhostscriptInstallFixture("gs9.56.1");
        var versionFolder = Path.GetDirectoryName(temp.BinOf("gs9.56.1"))!;
        (string Path, string Source)[] candidates =
        [
            (versionFolder, "installed Ghostscript"),
            (temp.BinOf("gs9.56.1"), "installed Ghostscript"),
        ];

        var selection = CodecRuntime.SelectGhostscript(candidates);

        Assert.Single(selection.Rejections);
    }

    /// <summary>
    /// Lays out <c>&lt;root&gt;\gs\gsX.Y.Z\bin\gsdll64.dll</c> the way Artifex's installer does.
    /// The library files are empty, so their version comes from the folder name.
    /// </summary>
    private sealed class GhostscriptInstallFixture : IDisposable
    {
        public GhostscriptInstallFixture(params string[] versionFolders)
        {
            Root = Path.Combine(Path.GetTempPath(), "images-gs-" + Guid.NewGuid().ToString("N"));
            foreach (var folder in versionFolders)
            {
                var bin = Path.Combine(Root, "gs", folder, "bin");
                Directory.CreateDirectory(bin);
                File.WriteAllBytes(Path.Combine(bin, "gsdll64.dll"), []);
            }
        }

        public string Root { get; }

        public string BinOf(string versionFolder) => Path.Combine(Root, "gs", versionFolder, "bin");

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
