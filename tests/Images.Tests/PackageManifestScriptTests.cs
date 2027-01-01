using System.Diagnostics;
using System.IO;

namespace Images.Tests;

public sealed class PackageManifestScriptTests
{
    [Fact]
    public async Task TestPackageManifestHashes_AllZeroCommittedScoopHash_Fails()
    {
        using var temp = TestDirectory.Create();
        var root = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(root);
        var scoopDir = Directory.CreateDirectory(Path.Combine(root, "packaging", "scoop")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(scoopDir, "images.json"),
            """
            {
              "version": "9.9.9",
              "architecture": {
                "64bit": {
                  "url": "https://github.com/SysAdminDoc/Images/releases/download/v9.9.9/Images-v9.9.9-win-x64.zip",
                  "hash": "0000000000000000000000000000000000000000000000000000000000000000"
                }
              }
            }
            """);

        var result = await RunPowerShellAsync(
            ScriptPath("Test-PackageManifestHashes.ps1"),
            "-RepositoryRoot",
            root,
            "-Version",
            "9.9.9");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("placeholder SHA-256", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task NewPackageManifests_AllZeroChecksum_FailsBeforeWriting()
    {
        using var temp = TestDirectory.Create();
        var checksumFile = temp.WriteFile(
            "checksums.txt",
            """
            0000000000000000000000000000000000000000000000000000000000000000  Images-v9.9.9-win-x64.zip
            1111111111111111111111111111111111111111111111111111111111111111  Images-v9.9.9-setup-win-x64.exe
            """);
        var outputDir = Path.Combine(temp.Path, "out");
        Directory.CreateDirectory(outputDir);

        var result = await RunPowerShellAsync(
            ScriptPath("New-PackageManifests.ps1"),
            "-Version",
            "9.9.9",
            "-ChecksumFile",
            checksumFile,
            "-OutputDir",
            outputDir);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("placeholder SHA-256", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(outputDir, "scoop", "images.json")));
    }

    [Fact]
    public async Task NewPackageManifests_ScoopManifestKeepsData_AndTheCommittedCheckWantsThat()
    {
        using var temp = TestDirectory.Create();
        var checksumFile = temp.WriteFile(
            "checksums.txt",
            """
            0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF  Images-v9.9.9-win-x64.zip
            FEDCBA9876543210FEDCBA9876543210FEDCBA9876543210FEDCBA9876543210  Images-v9.9.9-setup-win-x64.exe
            """);
        var root = Path.Combine(temp.Path, "repo");
        var scoopDir = Directory.CreateDirectory(Path.Combine(root, "packaging", "scoop")).FullName;

        var generated = await RunPowerShellAsync(
            ScriptPath("New-PackageManifests.ps1"),
            "-Version", "9.9.9", "-ChecksumFile", checksumFile, "-OutputDir", Path.Combine(temp.Path, "out"));
        Assert.True(generated.ExitCode == 0, generated.Output);
        var manifest = await File.ReadAllTextAsync(Path.Combine(temp.Path, "out", "scoop", "images.json"));
        using (var json = System.Text.Json.JsonDocument.Parse(manifest))
        {
            Assert.Equal("Images-v9.9.9-win-x64", json.RootElement.GetProperty("extract_dir").GetString());
            Assert.Equal("Data", json.RootElement.GetProperty("persist").GetString());
            Assert.Contains("$persist_dir", json.RootElement.GetProperty("pre_install")[0].GetString(), StringComparison.Ordinal);
            Assert.Contains("--remove-sandboxes", json.RootElement.GetProperty("pre_uninstall")[0].GetString(), StringComparison.Ordinal);
            // Scoop runs the old manifest's pre_uninstall during an update too.
            Assert.Contains("$subCommand -ne 'update'", json.RootElement.GetProperty("pre_uninstall")[0].GetString(), StringComparison.Ordinal);
            Assert.Equal("Images-v$version-win-x64", json.RootElement.GetProperty("autoupdate").GetProperty("extract_dir").GetString());
        }

        await File.WriteAllTextAsync(Path.Combine(scoopDir, "images.json"), manifest);
        var passed = await RunPowerShellAsync(ScriptPath("Test-PackageManifestHashes.ps1"), "-RepositoryRoot", root, "-Version", "9.9.9");
        await File.WriteAllTextAsync(Path.Combine(scoopDir, "images.json"), manifest.Replace("\"persist\": \"Data\",", "", StringComparison.Ordinal));
        var failed = await RunPowerShellAsync(ScriptPath("Test-PackageManifestHashes.ps1"), "-RepositoryRoot", root, "-Version", "9.9.9");

        Assert.True(passed.ExitCode == 0, passed.Output);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.Contains("does not persist the Data folder", failed.Output, StringComparison.Ordinal);
    }

    private static string ScriptPath(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "scripts", fileName);
            if (File.Exists(candidate))
                return candidate;

            directory = directory.Parent;
        }

        throw new InvalidOperationException($"Could not locate scripts\\{fileName}.");
    }

    private static async Task<ProcessResult> RunPowerShellAsync(string scriptPath, params string[] arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // A PowerShell 7 parent leaves its own PSModulePath behind, and Windows PowerShell 5.1 then
        // can't load Microsoft.PowerShell.Utility (Get-FileHash and the rest); let it use its own.
        start.Environment.Remove("PSModulePath");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(scriptPath);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask + await errorTask;
        return new ProcessResult(process.ExitCode, output);
    }

    private sealed record ProcessResult(int ExitCode, string Output);
}
