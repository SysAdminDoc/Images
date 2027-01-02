#Requires -Version 7.0
<#
.SYNOPSIS
Checks that a new setup upgrades the previous release while Explorer's thumbnail helper holds the
thumbnail handler, the way v0.2.34's installer failed to.

.DESCRIPTION
Installs the previous release silently with the Explorer thumbnails task, asks the shell for a
thumbnail so Explorer's COM surrogate (dllhost) loads Images.ThumbnailProvider.dll, then runs the
new setup silently. Fails unless setup exits 0, the installed handler matches the built one, no
Images file waits in PendingFileRenameOperations, and a fresh thumbnail request succeeds.

This changes the PC's own Images install. It always ends by installing -RestoreSetup (the new setup
by default) with the Explorer thumbnails task set the way it was before, so the PC is never left on
the older release. Every window stays hidden. Setup asks for elevation itself.

.EXAMPLE
gh release download v0.2.35 -R SysAdminDoc/Images -p '*setup*' -D $env:TEMP\old
pwsh -NoProfile -File scripts\Test-InstallerUpgrade.ps1 `
    -OldSetup $env:TEMP\old\Images-v0.2.35-setup-win-x64.exe `
    -NewSetup artifacts\Images-v0.2.36-setup-win-x64.exe `
    -NewProvider artifacts\publish\Images.ThumbnailProvider.dll
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OldSetup,
    [Parameter(Mandatory)][string]$NewSetup,
    [Parameter(Mandatory)][string]$NewProvider,
    [string]$RestoreSetup = '',
    [string]$Sample = '',
    [string]$Work = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$OldSetup = (Resolve-Path -LiteralPath $OldSetup).Path
$NewSetup = (Resolve-Path -LiteralPath $NewSetup).Path
$NewProvider = (Resolve-Path -LiteralPath $NewProvider).Path
$RestoreSetup = if ($RestoreSetup) { (Resolve-Path -LiteralPath $RestoreSetup).Path } else { $NewSetup }
if (-not $Sample) { $Sample = Join-Path $repoRoot 'tests\Images.Tests\Fixtures\codec-corpus\20110626_213900.psd' }
$Sample = (Resolve-Path -LiteralPath $Sample).Path
if (-not $Work) { $Work = Join-Path ([IO.Path]::GetTempPath()) ('images-upgrade-check-' + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
New-Item -ItemType Directory -Force -Path $Work | Out-Null
$log = Join-Path $Work 'upgrade-check.log'
'' | Out-File $log -Encoding utf8

$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{C6B0A2A4-4F3E-4F6B-8F9A-1A2B3C4D5E6F}_is1'
$thumbnailKey = 'Registry::HKEY_LOCAL_MACHINE\SOFTWARE\Classes\.psd\ShellEx\{e357fccd-a995-4576-b01f-234630154e96}'
$pendingKey = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Threading;

public static class UpgradeCheckThumbnail
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(Size size, int flags, out IntPtr bitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size { public int Width; public int Height; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid id,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    // SIIGBF_THUMBNAILONLY: the registered handler draws it, in Explorer's surrogate, as Explorer asks.
    public static int Request(string path)
    {
        var result = 0;
        var thread = new Thread(() =>
        {
            var id = new Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b");
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref id, out var factory);
            result = factory.GetImage(new Size { Width = 256, Height = 256 }, 0x8, out var bitmap);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }
}
'@

$failures = New-Object System.Collections.Generic.List[string]

function Write-Note([string]$line) {
    $line | Out-File $log -Append -Encoding utf8
    Write-Host $line
}

function Test-Check([string]$name, [bool]$passed, [string]$detail) {
    $word = if ($passed) { 'PASS' } else { 'FAIL' }
    Write-Note "$word $name ($detail)"
    if (-not $passed) { $failures.Add($name) }
}

function Get-InstallFolder {
    $location = (Get-ItemProperty $uninstallKey -Name InstallLocation -ErrorAction SilentlyContinue).InstallLocation
    if ($location) { return $location.TrimEnd('\') }
    return Join-Path $env:ProgramFiles 'Images'
}

function Invoke-Setup([string]$setup, [string]$name, [string]$tasks) {
    $setupLog = Join-Path $Work "$name.log"
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$setupLog`"", "/MERGETASKS=`"$tasks`"")
    $process = Start-Process -FilePath $setup -ArgumentList $arguments -PassThru -WindowStyle Hidden
    if (-not $process.WaitForExit(600000)) {
        $process.Kill($true)
        Write-Note "$name timed out after 10 minutes"
        return -1
    }
    Write-Note "$name exit=$($process.ExitCode)"
    return $process.ExitCode
}

function Request-Thumbnail([string]$label) {
    $folder = Join-Path $Work 'thumbs'
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $copy = Join-Path $folder ('thumb-' + [Guid]::NewGuid().ToString('N') + [IO.Path]::GetExtension($Sample))
    Copy-Item -LiteralPath $Sample -Destination $copy
    $hr = [UpgradeCheckThumbnail]::Request($copy)
    Write-Note ('{0} thumbnail: 0x{1:X8}' -f $label, $hr)
    return $hr
}

$hadThumbnails = Test-Path $thumbnailKey
$restoreTasks = if ($hadThumbnails) { 'explorerthumbnails' } else { '!explorerthumbnails' }
Write-Note "Explorer thumbnails registered before the check: $hadThumbnails"

try {
    $oldExit = Invoke-Setup $OldSetup 'install-old' 'explorerthumbnails'
    Test-Check 'previous release installs' ($oldExit -eq 0) "exit $oldExit"
    if ($oldExit -ne 0) { throw 'The previous release did not install, so the upgrade cannot be checked.' }

    $provider = Join-Path (Get-InstallFolder) 'Images.ThumbnailProvider.dll'
    Write-Note ('previous handler: {0}' -f (Get-FileHash -LiteralPath $provider -Algorithm SHA256).Hash.Substring(0, 12))
    [void](Request-Thumbnail 'before the upgrade')
    $holders = (tasklist /m Images.ThumbnailProvider.dll /fo csv /nh) -join ' '
    Test-Check 'a surrogate holds the old handler' ($holders -match 'dllhost') $holders

    $newExit = Invoke-Setup $NewSetup 'upgrade' 'explorerthumbnails'
    Test-Check 'setup exits 0' ($newExit -eq 0) "exit $newExit"

    $provider = Join-Path (Get-InstallFolder) 'Images.ThumbnailProvider.dll'
    $installed = (Get-FileHash -LiteralPath $provider -Algorithm SHA256).Hash
    $built = (Get-FileHash -LiteralPath $NewProvider -Algorithm SHA256).Hash
    Test-Check 'the installed handler is the new one' ($installed -eq $built) "installed $($installed.Substring(0, 12)), built $($built.Substring(0, 12))"

    $pending = (Get-ItemProperty $pendingKey -Name PendingFileRenameOperations -ErrorAction SilentlyContinue).PendingFileRenameOperations
    $waiting = @($pending | Where-Object { $_ -match 'Images' })
    Test-Check 'nothing waits for a restart' ($waiting.Count -eq 0) "$($waiting.Count) pending rename(s)"

    $after = Request-Thumbnail 'after the upgrade'
    Test-Check 'a fresh thumbnail draws' ($after -eq 0) ('0x{0:X8}' -f $after)
}
catch {
    Write-Note "stopped: $($_.Exception.Message)"
    $failures.Add('stopped early')
}
finally {
    # Back to the newest build, with Explorer thumbnails as they were before the check.
    $restoreExit = Invoke-Setup $RestoreSetup 'restore' $restoreTasks
    if ($restoreExit -ne 0) { Write-Note "WARNING the restore install exited $restoreExit; reinstall $RestoreSetup by hand" }
}

Write-Note "log folder: $Work"
if ($failures.Count -gt 0) {
    Write-Note "RESULT FAIL: $($failures -join ', ')"
    exit 1
}
Write-Note 'RESULT PASS'
exit 0
