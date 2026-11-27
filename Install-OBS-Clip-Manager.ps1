[CmdletBinding()]
param([string] $PortableObsPath = '')

$ErrorActionPreference = 'Stop'
function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not $PortableObsPath -and -not (Test-Administrator)) {
    $arguments = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    $process = Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait -PassThru -ArgumentList $arguments
    exit $process.ExitCode
}
if (Get-Process -Name obs64 -ErrorAction SilentlyContinue) {
    throw 'OBS Studio est encore ouvert. Fermez-le complètement, y compris dans la zone de notification, puis recommencez.'
}

$payload = Join-Path $PSScriptRoot 'payload'
$sourceDll = Join-Path $payload 'obs-clip-manager.dll'
$sourceData = Join-Path $payload 'data'
if (-not (Test-Path -LiteralPath $sourceDll) -or -not (Test-Path -LiteralPath $sourceData)) {
    throw 'Le paquet est incomplet : le dossier payload est introuvable ou endommagé.'
}

if ($PortableObsPath) {
    $obsRoot = (Resolve-Path -LiteralPath $PortableObsPath).Path
    $targetRoot = Join-Path $obsRoot 'plugins\obs-clip-manager'
} else {
    $targetRoot = Join-Path $env:ProgramData 'obs-studio\plugins\obs-clip-manager'
}

New-Item -ItemType Directory -Force -Path $targetRoot | Out-Null
Copy-Item -LiteralPath $sourceDll -Destination (Join-Path $targetRoot 'obs-clip-manager.dll') -Force
$targetData = Join-Path $targetRoot 'data'
New-Item -ItemType Directory -Force -Path $targetData | Out-Null
Get-ChildItem -LiteralPath $sourceData -Force | Copy-Item -Destination $targetData -Recurse -Force

$legacyNested = Join-Path $targetData 'obs-clip-manager'
if (Test-Path -LiteralPath $legacyNested) { Remove-Item -LiteralPath $legacyNested -Recurse -Force }

Write-Host "OBS Clip Manager a été installé dans : $targetRoot" -ForegroundColor Green
Write-Host 'Redémarrez OBS, puis ouvrez Docks > OBS Clip Manager.'
