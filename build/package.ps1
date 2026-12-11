<#
.SYNOPSIS
    Builds a release package for one platform: the two programs, each self-contained and single-file (no .NET install
    needed), in their own folders: api/MeshCore.Api (the radio, the database and the REST API) and web/MeshCore.Web (the
    website). Plus meshcore-cli and the docs, with a SHA-256 checksum.
    Windows gets a .zip; Linux and macOS get a .tar.gz (it keeps the executable bit).
    Used by .github/workflows/release.yml; run it locally to get the same result.

    When this computer can run the build (same OS and CPU, or an Intel Mac build on Apple silicon with Rosetta),
    it also runs a smoke test: "--self-check" for both programs (SQLite, SkiaSharp and certificates), then starts the
    API with the simulator, waits for /healthz, starts the website and loads a page through it.

    Until S-20 (two services) the package has no service scripts and Linux gets no .deb.

.EXAMPLE
    ./build/package.ps1 -Version 1.0.0                       # Windows x64
    ./build/package.ps1 -Version 1.0.0 -Runtime linux-arm64  # Raspberry Pi (64-bit OS)
    ./build/package.ps1 -Version 1.0.0 -Runtime osx-arm64    # Mac with Apple silicon
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [ValidateSet("win-x64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64")] [string] $Runtime = "win-x64",
    [string] $OutputDir = "artifacts/release",
    [switch] $SkipTests,
    [switch] $SkipSmokeTest
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root

# Version numbers must look like 1.2.3 or 1.2.3-beta.1 for .NET.
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "Version '$Version' isn't like 1.2.3 or 1.2.3-beta.1" }
$name = "MeshCoreComputerClient-$Version-$Runtime"
$stage = Join-Path $root "artifacts/stage/$name"
$isWindowsBuild = $Runtime.StartsWith("win-")
$isMacBuild = $Runtime.StartsWith("osx-")
$exe = if ($isWindowsBuild) { ".exe" } else { "" }

function Invoke-Step([string] $title, [scriptblock] $block) {
    Write-Host "==> $title"
    & $block
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "$title failed (exit $LASTEXITCODE)" }
}

# The platform this script runs on, as a .NET runtime identifier (works in Windows PowerShell 5.1 and pwsh 7).
function Get-HostRuntime {
    $arch = "$([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)".ToLowerInvariant()
    if ($env:OS -eq "Windows_NT") { return "win-$arch" }
    $os = if ((uname -s) -eq "Darwin") { "osx" } else { "linux" }
    return "$os-$arch"
}

if (-not $SkipTests) {
    Write-Host "==> Test"
    & (Join-Path $PSScriptRoot "test.ps1")
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "Tests failed (exit $LASTEXITCODE)" }
}

# Single file, self-contained, native libraries (SQLite, SkiaSharp) inside, no symbol or XML doc files next to it.
function Publish-SingleFile([string] $project, [string] $output) {
    dotnet publish $project -c Release -r $Runtime --self-contained -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=embedded `
        -p:AllowedReferenceRelatedFileExtensions=none -p:PublishDocumentationFiles=false `
        -p:Version=$Version -o $output --nologo -v q
}

$apiOut = "artifacts/publish/api-$Runtime"
$webOut = "artifacts/publish/web-$Runtime"
$cliOut = "artifacts/publish/cli-$Runtime"
foreach ($dir in $apiOut, $webOut, $cliOut) { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue }
Invoke-Step "Publish MeshCore.Api ($Runtime, single file, self-contained)" { Publish-SingleFile src/MeshCore.Api $apiOut }
Invoke-Step "Publish MeshCore.Web ($Runtime, single file, self-contained)" { Publish-SingleFile src/MeshCore.Web $webOut }
Invoke-Step "Publish meshcore-cli ($Runtime, single file, self-contained)" { Publish-SingleFile tools/MeshCore.Cli $cliOut }

Write-Host "==> Stage $name"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stage | Out-Null
$apiExe = "$apiOut/MeshCore.Api$exe"
$webExe = "$webOut/MeshCore.Web$exe"
$cliExe = "$cliOut/meshcore-cli$exe"
foreach ($file in $apiExe, $webExe, $cliExe) {
    if (-not (Test-Path $file)) { throw "Publish produced no $file" }
}
foreach ($part in @(@{ From = $apiOut; To = "api" }, @{ From = $webOut; To = "web" })) {
    New-Item -ItemType Directory -Force -Path "$stage/$($part.To)" | Out-Null
    Copy-Item "$($part.From)/*" "$stage/$($part.To)" -Recurse -Exclude "data", "appsettings.Development.json", "web.config"
}
Copy-Item $cliExe $stage
New-Item -ItemType Directory -Force -Path "$stage/docs" | Out-Null
Copy-Item "docs/SETUP.md", "docs/RUN-LOCAL.md", "docs/WEBSITE-PASSWORD.md", "docs/install-*.md", "docs/HELTEC-V4-WIFI.md" "$stage/docs"
Copy-Item "README.md", "LICENSE" $stage
if ($isWindowsBuild) { Copy-Item "start-platform.ps1" $stage } # starts both programs (docs/RUN-LOCAL.md)

# A release must never ship someone's data, keys or users.
$leaks = Get-ChildItem $stage -Recurse -File | Where-Object { $_.Name -match '\.(db|pfx|key)$' -or $_.Name -eq 'appsettings.auth.json' -or $_.Name -eq 'appsettings.Local.json' }
if ($leaks) { throw "Refusing to package private files: $($leaks.FullName -join ', ')" }

# Apple silicon refuses to run unsigned code. The SDK signs macOS builds ad hoc when it runs on a Mac; check that, and
# sign them ad hoc if it didn't. (A build made on Windows or Linux can't be checked here: build Mac packages on a Mac.)
if ($isMacBuild -and (Get-HostRuntime).StartsWith("osx-")) {
    foreach ($file in "$stage/api/MeshCore.Api", "$stage/web/MeshCore.Web", "$stage/meshcore-cli") {
        codesign --verify $file 2>$null
        if ($LASTEXITCODE -ne 0) {
            Invoke-Step "Sign $(Split-Path $file -Leaf) (ad hoc)" { codesign --force --sign - $file }
        }
    }
}

# ---- Smoke test: does the packaged app run on this platform? ------------------------------------------------------
$hostRuntime = Get-HostRuntime
$launcher = @()
$canRun = $hostRuntime -eq $Runtime
if (-not $canRun -and $hostRuntime -eq "osx-arm64" -and $Runtime -eq "osx-x64") {
    /usr/bin/arch -x86_64 /usr/bin/true 2>$null
    if ($LASTEXITCODE -eq 0) { $canRun = $true; $launcher = @("/usr/bin/arch", "-x86_64") } # Rosetta 2
}
if ($SkipSmokeTest) {
    Write-Host "==> Smoke test skipped (-SkipSmokeTest)"
} elseif (-not $canRun) {
    Write-Host "==> Smoke test skipped: a $Runtime build can't run on this $hostRuntime computer"
} else {
    $apiBinary = Join-Path $stage "api/MeshCore.Api$exe"
    $webBinary = Join-Path $stage "web/MeshCore.Web$exe"
    if (-not $isWindowsBuild) { chmod +x $apiBinary $webBinary (Join-Path $stage "meshcore-cli") }

    foreach ($binary in $apiBinary, $webBinary) {
        Invoke-Step "Smoke test: $(Split-Path $binary -Leaf) --self-check" {
            if ($launcher) { & $launcher[0] $launcher[1] $binary --self-check | Out-Host } else { & $binary --self-check | Out-Host }
        }
    }

    # Starts one program from the package; its log goes to a temp file.
    function Start-Program([string] $binary, [string[]] $programArgs, [string] $log) {
        $file = if ($launcher) { $launcher[0] } else { $binary }
        $fileArgs = if ($launcher) { @($launcher[1], $binary) + $programArgs } else { $programArgs }
        Start-Process -FilePath $file -ArgumentList $fileArgs -WorkingDirectory (Split-Path $binary -Parent) -PassThru `
            -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    }

    function Show-Log([string] $log) {
        Get-Content $log, "$log.err" -ErrorAction SilentlyContinue | Select-Object -Last 40 | ForEach-Object { Write-Host "    $_" }
    }

    Write-Host "==> Smoke test: start the API with the simulator and wait for /healthz, then the website"
    $data = Join-Path ([System.IO.Path]::GetTempPath()) "meshcore-smoke-$([guid]::NewGuid().ToString('n'))"
    $apiLog = Join-Path ([System.IO.Path]::GetTempPath()) "meshcore-smoke-api-$Runtime.log"
    $webLog = Join-Path ([System.IO.Path]::GetTempPath()) "meshcore-smoke-web-$Runtime.log"
    # Both programs need the same website password (S-13). A throwaway one, through the environment, so nothing is
    # written into the staged appsettings.json files.
    $env:Api__Website__Password = $env:Web__Api__Password = -join ((1..48) | ForEach-Object { [char](Get-Random -Minimum 97 -Maximum 123) })
    $api = Start-Program $apiBinary @("--MeshCore:Connection=simulator", "--MeshCore:DataDirectory=$data/api",
        "--MeshCore:ConsoleChat=false", "--BatteryLog:Enabled=false",
        "--Kestrel:Endpoints:Local:Url=http://127.0.0.1:5981", "--Kestrel:Endpoints:Internal:Url=http://127.0.0.1:5982") $apiLog
    $web = $null
    try {
        $healthy = $false
        $health = $null
        for ($i = 0; $i -lt 60 -and -not $api.HasExited; $i++) {
            Start-Sleep -Seconds 1
            try {
                $health = Invoke-RestMethod "http://127.0.0.1:5981/healthz" -TimeoutSec 5
                if ("$($health.state)" -eq "Connected") { $healthy = $true; break }
            } catch { }
        }
        if (-not $healthy) {
            Show-Log $apiLog
            throw "Smoke test failed: the API didn't report a connected (simulated) radio within 60 s (last /healthz: $($health | ConvertTo-Json -Compress))"
        }

        $web = Start-Program $webBinary @("--Web:DataDirectory=$data/web", "--Web:ApiBaseUrl=http://127.0.0.1:5982",
            "--Kestrel:Endpoints:Web:Url=http://127.0.0.1:5980", "--Web:Https:Port=5943", "--Web:Https:RedirectHttp=false") $webLog
        # No users yet, so the website asks the API and sends the browser to the setup page: that page proves both work.
        $page = $null
        for ($i = 0; $i -lt 30 -and -not $web.HasExited; $i++) {
            Start-Sleep -Seconds 1
            try { $page = Invoke-WebRequest "http://127.0.0.1:5980/" -UseBasicParsing -TimeoutSec 10; break } catch { }
        }
        if (-not $page -or $page.StatusCode -ne 200 -or $page.Content -notmatch 'Welcome to MeshCore') {
            Show-Log $webLog
            $status = if ($page) { $page.StatusCode } else { "no answer" }
            throw "Smoke test failed: the website didn't show its setup page within 30 s (status: $status)"
        }
        $httpsMade = Test-Path (Join-Path $data "web/https")
        Write-Host "    API and website are up, the radio (simulator) is connected; HTTPS certificate made: $httpsMade"
    } finally {
        foreach ($process in $web, $api) {
            if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force }
            if ($process) { $process.WaitForExit() }
        }
        Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue
        Remove-Item Env:Api__Website__Password, Env:Web__Api__Password -ErrorAction SilentlyContinue
    }
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

# ---- Archive --------------------------------------------------------------------------------------------------------
if ($isWindowsBuild) {
    $archive = Join-Path $OutputDir "$name.zip"
    Remove-Item $archive -ErrorAction SilentlyContinue
    Compress-Archive -Path "$stage/*" -DestinationPath $archive -CompressionLevel Optimal
} else {
    # Everything under one folder, with both programs and meshcore-cli executable.
    $archive = Join-Path $OutputDir "$name.tar.gz"
    Remove-Item $archive -ErrorAction SilentlyContinue
    $executables = @("api/MeshCore.Api", "web/MeshCore.Web", "meshcore-cli")
    Invoke-Step "Pack $name.tar.gz" { dotnet run (Join-Path $PSScriptRoot "pack-tar.cs") -- $stage $archive $name @executables }
}
$archiveName = Split-Path $archive -Leaf
$hash = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$archive.sha256" -Value "$hash  $archiveName" -Encoding ascii -NoNewline

Write-Host "==> $archive ($([math]::Round((Get-Item $archive).Length / 1MB, 1)) MB)"
Write-Host "    SHA-256 $hash"
if ($env:GITHUB_OUTPUT) {
    "archive=$archive" >> $env:GITHUB_OUTPUT
    "name=$name" >> $env:GITHUB_OUTPUT
}
