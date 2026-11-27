[CmdletBinding()]
param([string] $PortableObsPath = '', [switch] $RemoveUserData)

$ErrorActionPreference = 'Stop'
function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not $PortableObsPath -and -not (Test-Administrator)) {
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    if ($RemoveUserData) { $arguments += ' -RemoveUserData' }
    $process = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -ArgumentList $arguments
    exit $process.ExitCode
}
if (Get-Process -Name obs64 -ErrorAction SilentlyContinue) {
    throw 'OBS Studio est encore ouvert. Fermez-le complètement avant la désinstallation.'
}

if ($PortableObsPath) {
    $obsRoot = (Resolve-Path -LiteralPath $PortableObsPath).Path
    $targetRoot = Join-Path $obsRoot 'plugins\obs-clip-manager'
} else {
    $targetRoot = Join-Path $env:ProgramData 'obs-studio\plugins\obs-clip-manager'
}

if (Test-Path -LiteralPath $targetRoot) {
    Remove-Item -LiteralPath $targetRoot -Recurse -Force
    Write-Host "Plugin supprimé : $targetRoot" -ForegroundColor Green
} else { Write-Host 'Le plugin n’était pas installé.' -ForegroundColor Yellow }

if ($RemoveUserData) {
    $userData = Join-Path $env:APPDATA 'obs-studio\plugin_config\obs-clip-manager'
    if (Test-Path -LiteralPath $userData) {
        Remove-Item -LiteralPath $userData -Recurse -Force
        Write-Host "Données utilisateur supprimées : $userData" -ForegroundColor Green
    }
}
