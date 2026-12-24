#Requires -Version 5.1

# Adds the Windows OCR capability for the display language, the regional format and en-US.
#
# Setup runs this only when the OCR task was chosen. Nothing here may hold setup up or fail it:
# the Windows calls run in a second PowerShell that is stopped at the time limit, and every
# outcome ends up in the log.
#
# Exit codes: 0 when at least one OCR language is installed, 1 when none is, 2 at the time limit.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$LogPath,

    [ValidateRange(1, 7200)]
    [int]$TimeoutSeconds = 900,

    [switch]$AddCapabilities
)

$ErrorActionPreference = 'Stop'

function Write-Log {
    param([string]$Message)

    $line = '{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $Message
    Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 -ErrorAction SilentlyContinue
}

function Add-OcrCapabilities {
    $languages = @(
        [System.Globalization.CultureInfo]::CurrentUICulture.Name
        [System.Globalization.CultureInfo]::CurrentCulture.Name
        'en-US'
    ) | Where-Object { $_ } | Select-Object -Unique
    Write-Log ("Languages to check: {0}." -f ($languages -join ', '))

    foreach ($language in $languages) {
        $name = "Language.OCR~~~$language~0.0.1.0"

        # -LimitAccess answers from this PC, so a language that is already here costs no request.
        $capability = Get-WindowsCapability -Online -Name $name -LimitAccess -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($capability -and $capability.State -eq 'Installed') {
            Write-Log "$name is already installed."
            continue
        }

        try {
            Write-Log "Asking Windows Update for $name."
            $result = Add-WindowsCapability -Online -Name $name
            Write-Log "$name was added. Restart needed: $($result.RestartNeeded)."
        }
        catch {
            Write-Log "Windows could not add ${name}: $($_.Exception.Message)"
        }
    }

    $installed = @(Get-WindowsCapability -Online -Name 'Language.OCR*' -LimitAccess |
        Where-Object { $_.State -eq 'Installed' })
    if ($installed.Count -eq 0) {
        Write-Log 'No Windows OCR language is installed. Images works without it, but text recognition stays off.'
        return $false
    }

    Write-Log "Installed OCR languages: $($installed.Name -join ', ')."
    return $true
}

try {
    if ($AddCapabilities) {
        if (Add-OcrCapabilities) { exit 0 }
        exit 1
    }

    $logDirectory = Split-Path -Parent $LogPath
    if (-not [string]::IsNullOrWhiteSpace($logDirectory)) {
        New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
    }

    Set-Content -LiteralPath $LogPath -Value 'Windows OCR setup for Images' -Encoding UTF8
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "{0}" -LogPath "{1}" -AddCapabilities' -f $PSCommandPath, $LogPath
    $worker = Start-Process -FilePath "$PSHOME\powershell.exe" -ArgumentList $arguments -NoNewWindow -PassThru
    # Windows PowerShell only reports ExitCode later on if the handle was read while the process ran.
    $null = $worker.Handle

    if (-not $worker.WaitForExit($TimeoutSeconds * 1000)) {
        try { $worker.Kill() } catch { }
        $limit = if ($TimeoutSeconds % 60 -eq 0) { '{0} minutes' -f ($TimeoutSeconds / 60) } else { '{0} seconds' -f $TimeoutSeconds }
        Write-Log "Windows did not finish within $limit, so setup stopped waiting. Windows may still finish the download in the background."
        exit 2
    }

    exit $worker.ExitCode
}
catch {
    Write-Log "Adding Windows OCR failed: $($_.Exception.Message)"
    exit 1
}
