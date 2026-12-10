<#
.SYNOPSIS
  Builds Clipt, packs it with Velopack (installer + update packages) and publishes it as a GitHub release.

.EXAMPLE
  .\release.ps1 0.5.0 -Notes "Eerste versie voor vrienden"      # build, pack and publish
  .\release.ps1 0.5.0 -NoUpload                                  # build and pack only (test the installer locally)

.NOTES
  Needs: the portable .NET SDK in D:\dotnet, a GitHub token (GITHUB_TOKEN, gh, or Git's saved login), FFmpeg 9 shared build on PATH (or -FfmpegDir).
  Output: releases\Clipt-win-Setup.exe (test builds: releases-test\) (send this to friends the first time) + the update packages.
  Friends with Clipt installed get the update popup at their next start (the repo must be public).
#>
param(
    [Parameter(Mandatory = $true, Position = 0)][string]$Version,
    [string]$Notes = "",
    [string]$FfmpegDir = "",
    [switch]$NoUpload
)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$repo = "https://github.com/Tim-Bolhoeve/Clipt"

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Versie moet x.y.z zijn, bijv. 0.5.0" }

# Portable SDK, everything on D:
$env:DOTNET_CLI_HOME = "D:\dotnet\home"
$env:NUGET_PACKAGES = "D:\dotnet\nuget-packages"
$env:TEMP = "D:\dotnet\_tmp"; $env:TMP = "D:\dotnet\_tmp"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_ROLL_FORWARD = "Major"   # vpk targets an older runtime; run it on .NET 11
$dotnet = "D:\dotnet\dotnet.exe"

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Check($what) { if ($LASTEXITCODE -ne 0) { throw "$what mislukt (exit $LASTEXITCODE)" } }

# --- sanity checks ---
Set-Location $root
if (-not $NoUpload) {
    if (git status --porcelain) { throw "Er staan nog niet-gecommitte wijzigingen. Commit eerst." }
    # GitHub token: $env:GITHUB_TOKEN, else gh, else the one Git already uses for pushing (Git Credential Manager).
    $token = $env:GITHUB_TOKEN
    if (-not $token -and (Get-Command gh -ErrorAction SilentlyContinue)) { $token = (gh auth token) }
    if (-not $token) {
        # Windows PowerShell pipes mangle stdin for native tools, so write it directly.
        $psi = New-Object System.Diagnostics.ProcessStartInfo "git", "credential fill"
        $psi.UseShellExecute = $false; $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.CreateNoWindow = $true
        $p = [System.Diagnostics.Process]::Start($psi)
        $p.StandardInput.NewLine = "`n"
        $p.StandardInput.WriteLine("protocol=https"); $p.StandardInput.WriteLine("host=github.com"); $p.StandardInput.WriteLine("")
        $p.StandardInput.Close()
        $cred = $p.StandardOutput.ReadToEnd() -split "`n"
        $p.WaitForExit()
        $token = ($cred | Where-Object { $_ -like "password=*" } | Select-Object -First 1) -replace '^password=', ''
    }
    if (-not $token) { throw "Geen GitHub-token gevonden (zet GITHUB_TOKEN, of log in met gh / git push)." }
    $token = $token.Trim()
    if (git tag --list "v$Version") { throw "Tag v$Version bestaat al." }
}

# --- FFmpeg (shared build: DLLs for the app + ffmpeg.exe for clips/exports) ---
if (-not $FfmpegDir) {
    $exe = (Get-Command ffmpeg.exe -ErrorAction SilentlyContinue).Source
    if (-not $exe) { throw "ffmpeg.exe niet gevonden op PATH; geef -FfmpegDir op." }
    $FfmpegDir = Split-Path $exe
}
if (-not (Get-ChildItem $FfmpegDir -Filter "avcodec-*.dll")) { throw "Geen avcodec-*.dll in $FfmpegDir (shared build nodig)." }

# --- publish both apps into one folder (self-contained: friends need no .NET install) ---
$pub = Join-Path $root "publish\app"
if (Test-Path $pub) { Remove-Item $pub -Recurse -Force }
foreach ($p in "Clipt.Recorder", "Clipt") {
    Step "Publish $p $Version"
    & $dotnet publish "src\$p\$p.csproj" -c Release -r win-x64 --self-contained true -p:UseAppHost=true `
        -p:Version=$Version -p:DebugType=none -o $pub -v q -nologo
    Check "publish $p"
}

Step "FFmpeg uit $FfmpegDir"
$ff = New-Item -ItemType Directory -Force (Join-Path $pub "ffmpeg")
Get-ChildItem $FfmpegDir -Filter "*.dll" | Copy-Item -Destination $ff
Copy-Item (Join-Path $FfmpegDir "ffmpeg.exe") $ff
$license = Join-Path (Split-Path $FfmpegDir) "LICENSE"
if (Test-Path $license) { Copy-Item $license (Join-Path $ff "LICENSE.txt") }
Set-Content (Join-Path $ff "README.txt") -Encoding utf8 -Value @"
FFmpeg (https://ffmpeg.org), shared build by gyan.dev (https://www.gyan.dev/ffmpeg/builds/), licensed under the GPL v3 (see LICENSE.txt).
Source code: https://ffmpeg.org/download.html and https://github.com/GyanD/codexffmpeg
"@

$mb = [math]::Round(((Get-ChildItem $pub -Recurse | Measure-Object Length -Sum).Sum) / 1MB)
Write-Host "Publish-map: $mb MB"

# --- release notes ---
# Test builds (-NoUpload) go to a separate folder that starts empty, so they never block the real release.
$out = Join-Path $root ($(if ($NoUpload) { "releases-test" } else { "releases" }))
if ($NoUpload -and (Test-Path $out)) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null
$notesFile = Join-Path $out "notes-$Version.md"
if (-not $Notes) { $Notes = "Clipt $Version" }
Set-Content $notesFile -Encoding utf8 -Value $Notes

& $dotnet tool restore | Out-Null; Check "dotnet tool restore"

# Previous release, so Velopack can make a small delta update.
if (-not $NoUpload) {
    Step "Vorige release ophalen (voor delta-update)"
    & $dotnet vpk download github --repoUrl $repo --token $token -o $out
    if ($LASTEXITCODE -ne 0) { Write-Host "(nog geen vorige release, prima)" }
}

Step "Inpakken met Velopack"
& $dotnet vpk pack --packId Clipt --packVersion $Version --packDir $pub --mainExe Clipt.Recorder.exe --runtime win-x64 `
    --packTitle Clipt --packAuthors "Tim" --icon (Join-Path $root "assets\clipt.ico") `
    --splashImage (Join-Path $root "assets\splash.png") --releaseNotes $notesFile `
    --shortcuts "Desktop,StartMenuRoot" -o $out
Check "vpk pack"

if ($NoUpload) {
    Write-Host "`nKlaar (niet geüpload). Installer: $out\Clipt-win-Setup.exe" -ForegroundColor Green
    exit 0
}

Step "Publiceren op GitHub als v$Version"
& $dotnet vpk upload github --repoUrl $repo --token $token -o $out --publish `
    --releaseName "Clipt $Version" --tag "v$Version" --targetCommitish (git rev-parse HEAD)
Check "vpk upload"
git fetch --tags | Out-Null

Write-Host "`nRelease v$Version staat online: $repo/releases/tag/v$Version" -ForegroundColor Green
Write-Host "Nieuwe vrienden: stuur ze Clipt-win-Setup.exe. Wie Clipt al heeft, krijgt de update-popup bij de volgende start."
