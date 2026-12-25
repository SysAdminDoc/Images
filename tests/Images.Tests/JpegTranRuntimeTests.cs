using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class JpegTranRuntimeTests
{
    [Fact]
    public void ReleaseDiagnostics_ExpectsTheJpegTranThatTheBundleScriptStages()
    {
        var scripts = Path.Combine(ExportEncoderRuntimeTests.RepositoryRoot(), "scripts");
        var pinned = DefaultSha256(File.ReadAllText(Path.Combine(scripts, "Prepare-JpegTranBundle.ps1")));

        Assert.Equal(pinned, DefaultSha256(File.ReadAllText(Path.Combine(scripts, "Test-ReleaseDiagnostics.ps1"))));
    }

    [Fact]
    public async Task BundleScript_StagesTheLicenceTextsAsGitTracksThem_AndRefusesAChangedOne()
    {
        using var temp = TestDirectory.Create();
        var root = ExportEncoderRuntimeTests.RepositoryRoot();
        var tracked = Path.Combine(root, "src", "Images", "Codecs", "JpegTran");
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "installer")).FullName;
        var staged = Path.Combine(temp.Path, "JpegTran");
        var exe = temp.WriteFile(Path.Combine("installer", "jpegtran.exe"), "pinned test jpegtran");
        var dll = temp.WriteFile(Path.Combine("installer", "jpeg62.dll"), "pinned test jpeg62");
        // The installer ships both texts with CRLF line endings.
        foreach (var name in new[] { "LICENSE.md", "README.ijg" })
            File.WriteAllBytes(Path.Combine(source, name), WithLineEndings(File.ReadAllBytes(Path.Combine(tracked, name)), "\r\n"));
        string[] arguments =
        [
            "-Source", source, "-Destination", staged, "-Force",
            "-ExpectedJpegTranSha256", ExportEncoderRuntimeTests.Sha256Of(exe),
            "-ExpectedJpeg62Sha256", ExportEncoderRuntimeTests.Sha256Of(dll),
        ];
        var script = Path.Combine(root, "scripts", "Prepare-JpegTranBundle.ps1");

        var result = await EncoderBundleScriptTests.RunPowerShellAsync(script, arguments);

        Assert.True(result.ExitCode == 0, result.Output);
        foreach (var name in new[] { "LICENSE.md", "README.ijg" })
            Assert.Equal(WithLineEndings(File.ReadAllBytes(Path.Combine(tracked, name)), "\n"), File.ReadAllBytes(Path.Combine(staged, name)));

        File.AppendAllText(Path.Combine(source, "LICENSE.md"), "One more clause.\r\n");
        var changed = await EncoderBundleScriptTests.RunPowerShellAsync(script, arguments);

        Assert.NotEqual(0, changed.ExitCode);
        Assert.Contains("LICENSE.md SHA-256 mismatch", changed.Output, StringComparison.Ordinal);
    }

    // The tracked copies are LF in git; a checkout may hold them either way.
    private static byte[] WithLineEndings(byte[] text, string ending)
        => System.Text.Encoding.Latin1.GetBytes(
            System.Text.Encoding.Latin1.GetString(text).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", ending, StringComparison.Ordinal));

    private static string DefaultSha256(string script)
        => System.Text.RegularExpressions.Regex.Match(script, @"\$ExpectedJpegTranSha256 = ""([0-9a-f]{64})""").Groups[1].Value;

    [Fact]
    public void Inspect_WhenRuntimeMissing_DoesNotSearchPath()
    {
        using var temp = TestDirectory.Create();

        var status = JpegTranRuntime.Inspect(temp.Path, environmentExecutablePath: null);

        Assert.False(status.Available);
        Assert.Null(status.ExecutablePath);
        Assert.Equal("Not found", status.Source);
        Assert.Contains("Codecs\\JpegTran", status.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void Inspect_ResolvesAppLocalRuntimeAndReportsHash()
    {
        using var temp = TestDirectory.Create();
        var runtimeDir = Directory.CreateDirectory(Path.Combine(temp.Path, "Codecs", "JpegTran")).FullName;
        var exe = Path.Combine(runtimeDir, "jpegtran.exe");
        File.WriteAllText(exe, "fake jpegtran");
        File.WriteAllText(Path.Combine(runtimeDir, "jpeg62.dll"), "fake jpeg62");

        var status = JpegTranRuntime.Inspect(
            temp.Path,
            environmentExecutablePath: null,
            versionReader: _ => "libjpeg-turbo 3.1.4.1");

        Assert.True(status.Available);
        Assert.Equal(exe, status.ExecutablePath);
        Assert.Equal("app-local Codecs\\JpegTran", status.Source);
        Assert.Equal("libjpeg-turbo 3.1.4.1", status.Version);
        Assert.Equal(JpegTranRuntime.GetSha256(exe), status.Sha256);
    }

    [Fact]
    public void Inspect_AppLocalRuntimeMissingJpeg62Dll_DoesNotStartJpegTran()
    {
        using var temp = TestDirectory.Create();
        var runtimeDir = Directory.CreateDirectory(Path.Combine(temp.Path, "Codecs", "JpegTran")).FullName;
        File.WriteAllText(Path.Combine(runtimeDir, "jpegtran.exe"), "fake jpegtran");

        var versionReaderCalled = false;
        var status = JpegTranRuntime.Inspect(
            temp.Path,
            environmentExecutablePath: null,
            versionReader: _ =>
            {
                versionReaderCalled = true;
                return "should not run";
            });

        Assert.False(status.Available);
        Assert.False(versionReaderCalled);
        Assert.Contains("jpeg62.dll", status.StatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Inspect_EnvironmentOverrideWinsOverAppLocalRuntime()
    {
        using var temp = TestDirectory.Create();
        var runtimeDir = Directory.CreateDirectory(Path.Combine(temp.Path, "Codecs", "JpegTran")).FullName;
        File.WriteAllText(Path.Combine(runtimeDir, "jpegtran.exe"), "app local");
        var overrideExe = temp.WriteFile("override-jpegtran.exe", "override");

        var status = JpegTranRuntime.Inspect(
            temp.Path,
            overrideExe,
            versionReader: _ => "override version");

        Assert.True(status.Available);
        Assert.Equal(overrideExe, status.ExecutablePath);
        Assert.Equal(JpegTranRuntime.EnvironmentVariable, status.Source);
        Assert.Equal("override version", status.Version);
    }

    [Fact]
    public void Inspect_InvalidEnvironmentOverrideDoesNotFallBackToAppLocalRuntime()
    {
        using var temp = TestDirectory.Create();
        var runtimeDir = Directory.CreateDirectory(Path.Combine(temp.Path, "Codecs", "JpegTran")).FullName;
        File.WriteAllText(Path.Combine(runtimeDir, "jpegtran.exe"), "app local");

        var status = JpegTranRuntime.Inspect(
            temp.Path,
            Path.Combine(temp.Path, "missing", "jpegtran.exe"));

        Assert.False(status.Available);
        Assert.Null(status.ExecutablePath);
        Assert.Equal("Not found", status.Source);
        Assert.Contains(JpegTranRuntime.EnvironmentVariable, status.StatusText, StringComparison.Ordinal);
    }
}
