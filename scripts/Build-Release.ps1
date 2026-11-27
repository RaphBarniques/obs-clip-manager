[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $FfmpegPath,
    [ValidateSet('Release', 'MinSizeRel')] [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$spec = Get-Content -LiteralPath (Join-Path $projectRoot 'buildspec.json') -Raw | ConvertFrom-Json
$version = $spec.version
$ffmpeg = (Resolve-Path -LiteralPath $FfmpegPath).Path
$engineOutput = Join-Path $projectRoot 'data\engine'
$buildRoot = Join-Path $projectRoot 'build_x64'
$runRoot = Join-Path $buildRoot "rundir\$Configuration"
$releaseRoot = Join-Path $projectRoot 'release'
$packageName = "OBS-Clip-Manager-$version-windows-x64"
$packageRoot = Join-Path $releaseRoot $packageName
$zipPath = Join-Path $releaseRoot "$packageName.zip"

dotnet publish (Join-Path $projectRoot 'engine\OBSClipManager.Engine.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $engineOutput
if ($LASTEXITCODE -ne 0) { throw 'La publication du moteur a échoué.' }
Get-ChildItem -LiteralPath $engineOutput -Filter '*.pdb' -File | Remove-Item -Force
$engineBin = Join-Path $engineOutput 'bin'
New-Item -ItemType Directory -Force -Path $engineBin | Out-Null
Copy-Item -LiteralPath $ffmpeg -Destination (Join-Path $engineBin 'ffmpeg.exe') -Force

cmake --preset windows-x64
if ($LASTEXITCODE -ne 0) { throw 'La configuration CMake a échoué.' }
cmake --build $buildRoot --config $Configuration --parallel
if ($LASTEXITCODE -ne 0) { throw 'La compilation du plugin a échoué.' }

if (Test-Path -LiteralPath $packageRoot) { Remove-Item -LiteralPath $packageRoot -Recurse -Force }
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
$payload = Join-Path $packageRoot 'payload'
New-Item -ItemType Directory -Force -Path (Join-Path $payload 'data') | Out-Null
Copy-Item -LiteralPath (Join-Path $runRoot 'obs-clip-manager.dll') -Destination (Join-Path $payload 'obs-clip-manager.dll')
Get-ChildItem -LiteralPath (Join-Path $runRoot 'obs-clip-manager') -Force | Copy-Item -Destination (Join-Path $payload 'data') -Recurse -Force
Get-ChildItem -LiteralPath $payload -Filter '*.pdb' -File -Recurse | Remove-Item -Force

Copy-Item -LiteralPath (Join-Path $projectRoot 'Install-OBS-Clip-Manager.ps1') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'Uninstall-OBS-Clip-Manager.ps1') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\Install.cmd') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'scripts\Uninstall.cmd') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD-PARTY-NOTICES.md') -Destination $packageRoot

& $ffmpeg -version 2>&1 | Out-File -LiteralPath (Join-Path $packageRoot 'FFMPEG-BUILD.txt') -Encoding utf8
$ffmpegDistribution = Split-Path -Parent (Split-Path -Parent $ffmpeg)
$ffmpegLicense = Join-Path $ffmpegDistribution 'LICENSE'
$ffmpegReadme = Join-Path $ffmpegDistribution 'README.txt'
if (Test-Path -LiteralPath $ffmpegLicense) { Copy-Item -LiteralPath $ffmpegLicense -Destination (Join-Path $packageRoot 'FFMPEG-LICENSE.txt') }
if (Test-Path -LiteralPath $ffmpegReadme) { Copy-Item -LiteralPath $ffmpegReadme -Destination (Join-Path $packageRoot 'FFMPEG-README.txt') }
Compress-Archive -LiteralPath $packageRoot -DestinationPath $zipPath -CompressionLevel Optimal
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
"$hash  $packageName.zip" | Set-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS.txt') -Encoding ascii
Write-Host "Paquet créé : $zipPath" -ForegroundColor Green
Write-Host "SHA-256 : $hash"
