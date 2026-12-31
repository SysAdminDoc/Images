using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class C2paToolRuntimeTests
{
    [Fact]
    public void StagedTool_ReadsAnUnknownSignerAsUntrustedAndATamperedCopyAsInvalid()
    {
        var staged = Path.Combine(AppContext.BaseDirectory, "Codecs", "C2paTool", "c2patool.exe");
        if (!File.Exists(staged) || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("IMAGES_C2PATOOL_EXE")))
            Assert.Skip("c2patool isn't staged here; scripts/Prepare-C2paToolBundle.ps1 stages it.");

        using var temp = TestDirectory.Create();
        var signed = Path.Combine(temp.Path, "C.jpg");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "c2pa", "C.jpg"), signed);
        var bytes = File.ReadAllBytes(signed);
        bytes[^100] ^= 0xFF; // inside the picture data the signature covers
        var tampered = Path.Combine(temp.Path, "C-tampered.jpg");
        File.WriteAllBytes(tampered, bytes);

        var untrusted = C2paManifestService.Read(signed);
        var invalid = C2paManifestService.Read(tampered);

        Assert.True(untrusted.HasCredentials, untrusted.ErrorMessage);
        Assert.Equal(C2paTrustLevel.SignedUntrusted, untrusted.TrustLevel);
        Assert.Equal(C2paTrustLevel.Invalid, invalid.TrustLevel);
    }

    [Fact]
    public void Inspect_WhenRuntimeMissing_ReportsNotFound()
    {
        using var temp = TestDirectory.Create();

        var status = C2paToolRuntime.Inspect(temp.Path, environmentExecutablePath: null);

        Assert.False(status.Available);
        Assert.Null(status.ExecutablePath);
        Assert.Equal("Not found", status.Source);
        Assert.Contains("c2patool not found", status.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void Inspect_ResolvesAppLocalRuntimeAndReportsHash()
    {
        using var temp = TestDirectory.Create();
        var runtimeDir = Directory.CreateDirectory(Path.Combine(temp.Path, "Codecs", "C2paTool")).FullName;
        var exe = Path.Combine(runtimeDir, "c2patool.exe");
        File.WriteAllText(exe, "fake c2patool");

        var status = C2paToolRuntime.Inspect(
            temp.Path,
            environmentExecutablePath: null,
            versionReader: _ => "c2patool 0.38.0");

        Assert.True(status.Available);
        Assert.Equal(exe, status.ExecutablePath);
        Assert.Equal("app-local Codecs\\C2paTool", status.Source);
        Assert.Equal("c2patool 0.38.0", status.Version);
        Assert.Equal(C2paToolRuntime.GetSha256(exe), status.Sha256);
    }

    [Fact]
    public void Inspect_ForTwentyFiles_HashesAndProbesTheToolOnceUntilItChanges()
    {
        using var temp = TestDirectory.Create();
        var runtimeDir = Directory.CreateDirectory(Path.Combine(temp.Path, "Codecs", "C2paTool")).FullName;
        var exe = Path.Combine(runtimeDir, "c2patool.exe");
        File.WriteAllText(exe, "fake c2patool");
        var hashes = 0;
        var probes = 0;
        C2paToolRuntimeStatus InspectOnce() => C2paToolRuntime.Inspect(
            temp.Path,
            environmentExecutablePath: null,
            versionReader: _ => { probes++; return "c2patool 0.29.1"; },
            hasher: _ => { hashes++; return "sha256:test"; });

        var statuses = Enumerable.Range(0, 20).Select(_ => InspectOnce()).ToList();

        Assert.All(statuses, status => Assert.Equal("c2patool 0.29.1", status.Version));
        Assert.Equal(1, hashes);
        Assert.Equal(1, probes);

        File.WriteAllText(exe, "a different fake c2patool");
        InspectOnce();

        Assert.Equal(2, hashes);
        Assert.Equal(2, probes);
    }

    [Fact]
    public void Run_StartsC2paToolInsideAJobThatAllowsNoSecondProcess()
    {
        var result = C2paToolRuntime.Run(
            RedirectedStart(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c", "cmd.exe /c echo inner-ran"),
            10_000,
            BoundedProcessRunner.VersionProbeOutputLimitBytes);

        Assert.Equal(BoundedProcessStatus.Completed, result.Status);
        Assert.DoesNotContain("inner-ran", result.StandardOutput, StringComparison.Ordinal);
    }

    // V140-334: c2patool runs offline in a container of its own, which can't open the user's files.
    [Fact]
    public void Run_StartsC2paToolInItsOwnContainer_WhichCantReadTheUsersFiles()
    {
        using var temp = TestDirectory.Create();
        var secret = temp.WriteFile("secret.txt", "user-secret-text");

        var result = C2paToolRuntime.Run(
            RedirectedStart(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c", $"type {secret} & echo container-ran"),
            10_000,
            BoundedProcessRunner.VersionProbeOutputLimitBytes);

        Assert.Equal(BoundedProcessStatus.Completed, result.Status);
        Assert.Contains("container-ran", result.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("user-secret-text", result.StandardOutput, StringComparison.Ordinal);
        Assert.Equal("Images.Sandbox.C2pa", OfflineSandbox.C2pa.Name);
    }

    [Fact]
    public void Run_CapsC2paToolMemory()
    {
        // 1.5 GB is under .NET Framework's 2 GB array limit, so only the job's cap can refuse it.
        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var result = C2paToolRuntime.Run(
            RedirectedStart(powershell, "-NoProfile", "-Command", "$ErrorActionPreference = 'Stop'; $block = [byte[]]::new(1500MB); 'allocated ' + $block.Length"),
            120_000,
            BoundedProcessRunner.VersionProbeOutputLimitBytes);

        Assert.Equal(BoundedProcessStatus.Completed, result.Status);
        Assert.True(1500L * 1024 * 1024 > C2paToolRuntime.MemoryLimitBytes);
        Assert.DoesNotContain("allocated", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("OutOfMemory", result.StandardError, StringComparison.Ordinal);
    }

    private static System.Diagnostics.ProcessStartInfo RedirectedStart(string program, params string[] arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = program,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
        return psi;
    }

    [Fact]
    public void Inspect_EnvironmentOverrideWinsOverAppLocal()
    {
        using var temp = TestDirectory.Create();
        var runtimeDir = Directory.CreateDirectory(Path.Combine(temp.Path, "Codecs", "C2paTool")).FullName;
        File.WriteAllText(Path.Combine(runtimeDir, "c2patool.exe"), "app local");
        var overrideExe = temp.WriteFile("override-c2patool.exe", "override");

        var status = C2paToolRuntime.Inspect(
            temp.Path,
            overrideExe,
            versionReader: _ => "override version");

        Assert.True(status.Available);
        Assert.Equal(overrideExe, status.ExecutablePath);
        Assert.Equal(C2paToolRuntime.EnvironmentVariable, status.Source);
        Assert.Equal("override version", status.Version);
    }

    [Fact]
    public void Inspect_EnvironmentOverrideToMissingFile_ReportsExplicitError()
    {
        using var temp = TestDirectory.Create();
        var missingPath = Path.Combine(temp.Path, "does-not-exist.exe");

        var status = C2paToolRuntime.Inspect(temp.Path, missingPath);

        Assert.False(status.Available);
        Assert.Contains(C2paToolRuntime.EnvironmentVariable, status.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveExecutable_WithoutAppLocalOrOverride_DoesNotSearchPath()
    {
        using var temp = TestDirectory.Create();
        var pathDir = Directory.CreateDirectory(Path.Combine(temp.Path, "PathBin")).FullName;
        File.WriteAllText(Path.Combine(pathDir, "c2patool.exe"), "fake path runtime");
        var previousPath = Environment.GetEnvironmentVariable("PATH");

        try
        {
            Environment.SetEnvironmentVariable("PATH", pathDir);

            var location = C2paToolRuntime.ResolveExecutable(temp.Path, environmentExecutablePath: null);

            Assert.Null(location);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
        }
    }
}
