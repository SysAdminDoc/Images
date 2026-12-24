using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace Images.Tests;

/// <summary>
/// The installer's optional OCR download: it must never start on its own, never ask Windows
/// Update about a language that is already here, never hold setup open, and the privacy policy
/// must name every language it can ask for.
/// </summary>
public sealed class InstallerOcrTaskTests
{
    private static readonly InstallerScript Script = InstallerScript.Load();

    private static string OcrScriptPath
        => Path.Combine(InstallerScript.RepositoryRoot(), "installer", "Install-OcrCapability.ps1");

    [Fact]
    public void SilentInstall_RunsTheOcrStepOnlyWhenTheCommandLineNamesIt()
    {
        // UsePreviousTasks brings back a tick from an earlier install, so the task being selected
        // is not enough when nobody is there to see it.
        var routine = Script.Routine("InstallOcrCapability");

        Assert.Matches(new Regex(@"if WizardSilent and not CommandLineNamesTask\('windowsocr'\) then\s+begin\s+Log\([^;]*\);\s+Exit;", RegexOptions.Singleline), routine);
        Assert.True(
            routine.IndexOf("WizardIsTaskSelected('windowsocr')", StringComparison.Ordinal) <
            routine.IndexOf("CommandLineNamesTask('windowsocr')", StringComparison.Ordinal));
    }

    [Fact]
    public void CommandLineCheck_ReadsBothSwitchesAndHonoursAnExclusion()
    {
        var routine = Script.Routine("CommandLineNamesTask");

        Assert.Contains("'/TASKS='", routine, StringComparison.Ordinal);
        Assert.Contains("'/MERGETASKS='", routine, StringComparison.Ordinal);
        Assert.Contains("'!' + Name", routine, StringComparison.Ordinal);
        Assert.Contains("'*' + Name", routine, StringComparison.Ordinal);
        Assert.Contains("ParamCount", routine, StringComparison.Ordinal);
    }

    [Fact]
    public void InteractiveUpgrade_ShowsTheOcrBoxUntickedEveryTime()
    {
        var routine = Script.Routine("CurPageChanged");

        Assert.Matches(new Regex(@"CurPageID = wpSelectTasks\) and not OcrTaskReset", RegexOptions.Singleline), routine);
        Assert.Contains("OcrTaskReset := True;", routine, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"if not CommandLineNamesTask\('windowsocr'\) then\s+WizardSelectTasks\('!windowsocr'\);", RegexOptions.Singleline), routine);
    }

    [Fact]
    public void OcrScript_AnswersFromThisPcBeforeAskingWindowsUpdate()
    {
        var text = File.ReadAllText(OcrScriptPath);
        var queries = Regex.Matches(text, @"Get-WindowsCapability[^\r\n]*");

        Assert.NotEmpty(queries);
        Assert.All(queries, query => Assert.Contains("-LimitAccess", query.Value, StringComparison.Ordinal));
    }

    [Fact]
    public void OcrScript_StopsWaitingAtItsTimeLimitAndSaysSo()
    {
        var folder = Directory.CreateTempSubdirectory("images-ocr-timeout-");
        try
        {
            // The real script, with the Windows calls swapped for a worker that never finishes.
            var text = File.ReadAllText(OcrScriptPath);
            var stubbed = Regex.Replace(
                text,
                @"function Add-OcrCapabilities \{.*?\r?\n\}\r?\n",
                "function Add-OcrCapabilities {\n    Start-Sleep -Seconds 600\n    return $true\n}\n",
                RegexOptions.Singleline);
            Assert.NotEqual(text, stubbed);
            var script = Path.Combine(folder.FullName, "Install-OcrCapability.ps1");
            File.WriteAllText(script, stubbed);
            var log = Path.Combine(folder.FullName, "ocr.log");

            var watch = Stopwatch.StartNew();
            var exitCode = RunWindowsPowerShell(script, $"-LogPath \"{log}\" -TimeoutSeconds 3");
            watch.Stop();

            Assert.Equal(2, exitCode);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(120), $"setup waited {watch.Elapsed}");
            Assert.Contains("did not finish within", File.ReadAllText(log), StringComparison.Ordinal);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void OcrScript_DefaultTimeLimitIsFifteenMinutes()
    {
        var text = File.ReadAllText(OcrScriptPath);

        Assert.Matches(new Regex(@"\[int\]\$TimeoutSeconds = 900\b"), text);
    }

    [Fact]
    public void SetupResult_ForTheTimeLimitHasItsOwnMessage()
    {
        var routine = Script.Routine("InstallOcrCapability");

        Assert.Matches(new Regex(@"if ResultCode = 2 then\s+begin\s+Log\([^;]*\);\s+OcrFailureMessage := '[^']*15 minutes[^']*';", RegexOptions.Singleline), routine);
    }

    [Fact]
    public void PrivacyPolicy_NamesEveryLanguageTheOcrStepCanAskFor()
    {
        var policy = File.ReadAllText(Path.Combine(InstallerScript.RepositoryRoot(), "docs", "privacy-policy.md"));
        var section = policy[policy.IndexOf("### Installer OCR task", StringComparison.Ordinal)..];
        section = section[..section.IndexOf("\n## ", StringComparison.Ordinal)];
        var script = File.ReadAllText(OcrScriptPath);

        Assert.Contains("CurrentUICulture", script, StringComparison.Ordinal);
        Assert.Contains("display language", section, StringComparison.Ordinal);
        Assert.Contains("CurrentCulture.Name", script, StringComparison.Ordinal);
        Assert.Contains("regional format", section, StringComparison.Ordinal);
        Assert.Contains("'en-US'", script, StringComparison.Ordinal);
        Assert.Contains("US English", section, StringComparison.Ordinal);
        Assert.Contains("15 minutes", section, StringComparison.Ordinal);
        Assert.Contains("already installed", section, StringComparison.Ordinal);
    }

    private static int RunWindowsPowerShell(string script, string arguments)
    {
        var powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        using var process = Process.Start(new ProcessStartInfo(
            powerShell,
            $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" {arguments}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.StandardOutput.ReadToEndAsync();
        process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(180)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("The OCR script was still running after 180 seconds.");
        }

        return process.ExitCode;
    }
}
