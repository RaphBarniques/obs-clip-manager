[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $FfmpegPath,
    [ValidateSet('Release', 'MinSizeRel')] [string] $Configuration = 'Release',
    [string] $InnoCompiler = ''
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
$packageName = "Clip-Manager-$version-windows-x64"
$packageRoot = Join-Path $releaseRoot $packageName
$zipPath = Join-Path $releaseRoot "$packageName.zip"

$cmakeCommand = Get-Command cmake -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1
if (-not $cmakeCommand) {
    $cmakeCommand = Get-ChildItem -LiteralPath (Join-Path $projectRoot '.tools\cmake') -Filter 'cmake.exe' -File -Recurse -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty FullName -First 1
}
if (-not $cmakeCommand) { throw 'CMake est introuvable.' }

$cmakeCache = Join-Path $buildRoot 'CMakeCache.txt'
if (Test-Path -LiteralPath $cmakeCache) {
    $cachedHome = Get-Content -LiteralPath $cmakeCache | Where-Object { $_ -like 'CMAKE_HOME_DIRECTORY:INTERNAL=*' } | Select-Object -First 1
    if ($cachedHome) {
        $cachedPath = $cachedHome.Substring($cachedHome.IndexOf('=') + 1).Replace('/', '\')
        if (-not [string]::Equals([IO.Path]::GetFullPath($cachedPath), [IO.Path]::GetFullPath($projectRoot), [StringComparison]::OrdinalIgnoreCase)) {
            Write-Host 'Suppression du cache CMake déplacé…' -ForegroundColor Yellow
            Remove-Item -LiteralPath $buildRoot -Recurse -Force
        }
    }
}

Get-ChildItem -LiteralPath $releaseRoot -Filter "OBS-Clip-Manager-$version-*" -Force -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force

Get-ChildItem -LiteralPath $engineOutput -Filter 'OBSClipManager.Engine*' -File -ErrorAction SilentlyContinue | Remove-Item -Force
dotnet publish (Join-Path $projectRoot 'engine\ClipManager.Engine.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $engineOutput
if ($LASTEXITCODE -ne 0) { throw 'La publication du moteur a échoué.' }
Get-ChildItem -LiteralPath $engineOutput -Filter '*.pdb' -File | Remove-Item -Force
$engineBin = Join-Path $engineOutput 'bin'
New-Item -ItemType Directory -Force -Path $engineBin | Out-Null
Copy-Item -LiteralPath $ffmpeg -Destination (Join-Path $engineBin 'ffmpeg.exe') -Force

& $cmakeCommand --preset windows-x64
if ($LASTEXITCODE -ne 0) { throw 'La configuration CMake a échoué.' }
& $cmakeCommand --build $buildRoot --config $Configuration --parallel
if ($LASTEXITCODE -ne 0) { throw 'La compilation du plugin a échoué.' }

if (Test-Path -LiteralPath $packageRoot) { Remove-Item -LiteralPath $packageRoot -Recurse -Force }
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
$pluginRoot = Join-Path $packageRoot 'clip-manager'
New-Item -ItemType Directory -Force -Path (Join-Path $pluginRoot 'data') | Out-Null
Copy-Item -LiteralPath (Join-Path $runRoot 'clip-manager.dll') -Destination (Join-Path $pluginRoot 'clip-manager.dll')
Get-ChildItem -LiteralPath (Join-Path $runRoot 'clip-manager') -Force | Copy-Item -Destination (Join-Path $pluginRoot 'data') -Recurse -Force
Get-ChildItem -LiteralPath $pluginRoot -Filter '*.pdb' -File -Recurse | Remove-Item -Force

Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination $packageRoot
Copy-Item -LiteralPath (Join-Path $projectRoot 'THIRD-PARTY-NOTICES.md') -Destination $packageRoot

& $ffmpeg -version 2>&1 | Out-File -LiteralPath (Join-Path $packageRoot 'FFMPEG-BUILD.txt') -Encoding utf8
$ffmpegDistribution = Split-Path -Parent (Split-Path -Parent $ffmpeg)
$ffmpegLicense = Join-Path $ffmpegDistribution 'LICENSE'
$ffmpegReadme = Join-Path $ffmpegDistribution 'README.txt'
$legalFallback = Join-Path $projectRoot 'installer\ffmpeg'
if (-not (Test-Path -LiteralPath $ffmpegLicense)) { $ffmpegLicense = Join-Path $legalFallback 'FFMPEG-LICENSE.txt' }
if (-not (Test-Path -LiteralPath $ffmpegReadme)) { $ffmpegReadme = Join-Path $legalFallback 'FFMPEG-README.txt' }
if (-not (Test-Path -LiteralPath $ffmpegLicense)) { throw 'La licence FFmpeg est introuvable.' }
if (-not (Test-Path -LiteralPath $ffmpegReadme)) { throw 'Le fichier README FFmpeg est introuvable.' }
Copy-Item -LiteralPath $ffmpegLicense -Destination (Join-Path $packageRoot 'FFMPEG-LICENSE.txt')
Copy-Item -LiteralPath $ffmpegReadme -Destination (Join-Path $packageRoot 'FFMPEG-README.txt')

if (-not $InnoCompiler) {
    $innoCandidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe'),
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
    )
    $InnoCompiler = $innoCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if ($InnoCompiler -and (Test-Path -LiteralPath $InnoCompiler)) {
    & $InnoCompiler "/DAppVersion=$version" "/DPackageRoot=$packageRoot" "/DOutputDir=$releaseRoot" (Join-Path $projectRoot 'installer\Clip-Manager.iss')
    if ($LASTEXITCODE -ne 0) { throw "La creation de l'installateur Inno Setup a echoue." }
} else {
    Write-Warning 'Inno Setup est introuvable; le ZIP a été créé sans installateur EXE.'
}

Compress-Archive -Path (Join-Path $packageRoot '*') -DestinationPath $zipPath -CompressionLevel Optimal
$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$checksums = @("$hash  $packageName.zip")
$setupPath = Join-Path $releaseRoot "Clip-Manager-$version-Setup.exe"
if (Test-Path -LiteralPath $setupPath) {
    $setupHash = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksums += "$setupHash  Clip-Manager-$version-Setup.exe"
}
$checksums | Set-Content -LiteralPath (Join-Path $releaseRoot 'SHA256SUMS.txt') -Encoding ascii
Write-Host "Paquet créé : $zipPath" -ForegroundColor Green
Write-Host "SHA-256 : $hash"
