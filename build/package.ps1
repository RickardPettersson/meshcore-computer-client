<#
.SYNOPSIS
    Builds a release package for one platform: the programs, each self-contained and single-file (no .NET install
    needed), in their own folders: api/MeshCore.Api (the radio, the database and the REST API), web/MeshCore.Web (the
    website) and bridge/MeshCore.Bridge (the radio bridge, for a radio away from the API). Plus the start scripts
    (start-platform.ps1 in every package, start-platform.sh for Linux and macOS),
    meshcore-cli and the docs, with a SHA-256 checksum.
    Windows gets a .zip; Linux and macOS get a .tar.gz (it keeps the executable bit).
    Used by .github/workflows/release.yml; run it locally to get the same result.

    An osx-arm64 package must be built on a Mac (it gets signed there); osx-x64 can be built anywhere.

    When this computer can run the build (same OS and CPU, or an Intel Mac build on Apple silicon with Rosetta),
    it also runs a smoke test on a copy of the package (the package itself stays without a password):
    "--self-check" for all three programs (SQLite, SkiaSharp and certificates; the bridge's simulator and key ring); the website password set on both sides
    with the programs' own commands; both started with the simulator; then /healthz, the setup page and, after a
    script makes the Admin, the sign-in page, loaded through the website. On Linux and macOS start-platform.sh does
    the password and the starting, as a user would run it.

    Services (S-20): every package has a service/ folder with the installer for its platform (two services,
    meshcore-api and meshcore-web, and meshcore-bridge for a radio bridge). Linux builds made where dpkg-deb exists (the Linux release runners) also get a
    .deb for Ubuntu, Debian and Raspberry Pi OS. -TestInstall then installs the services on THIS computer, checks
    them, updates them and uninstalls them (build/test-install.ps1): meant for the CI and release runners.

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
    [switch] $SkipSmokeTest,
    # Install, check, update and uninstall the services on this computer (needs admin or sudo; for CI runners).
    [switch] $TestInstall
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

# Apple silicon refuses unsigned code, and only a Mac signs it (below). An Intel Mac runs unsigned code.
if ($Runtime -eq "osx-arm64" -and -not (Get-HostRuntime).StartsWith("osx-")) {
    throw "Build osx-arm64 on a Mac: Apple silicon refuses unsigned code, and only a Mac can sign it"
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
$bridgeOut = "artifacts/publish/bridge-$Runtime"
$cliOut = "artifacts/publish/cli-$Runtime"
foreach ($dir in $apiOut, $webOut, $bridgeOut, $cliOut) { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue }
Invoke-Step "Publish MeshCore.Api ($Runtime, single file, self-contained)" { Publish-SingleFile src/MeshCore.Api $apiOut }
Invoke-Step "Publish MeshCore.Web ($Runtime, single file, self-contained)" { Publish-SingleFile src/MeshCore.Web $webOut }
Invoke-Step "Publish MeshCore.Bridge ($Runtime, single file, self-contained)" { Publish-SingleFile src/MeshCore.Bridge $bridgeOut }
Invoke-Step "Publish meshcore-cli ($Runtime, single file, self-contained)" { Publish-SingleFile tools/MeshCore.Cli $cliOut }

Write-Host "==> Stage $name"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $stage | Out-Null
$apiExe = "$apiOut/MeshCore.Api$exe"
$webExe = "$webOut/MeshCore.Web$exe"
$bridgeExe = "$bridgeOut/MeshCore.Bridge$exe"
$cliExe = "$cliOut/meshcore-cli$exe"
foreach ($file in $apiExe, $webExe, $bridgeExe, $cliExe) {
    if (-not (Test-Path $file)) { throw "Publish produced no $file" }
}
foreach ($part in @(@{ From = $apiOut; To = "api" }, @{ From = $webOut; To = "web" }, @{ From = $bridgeOut; To = "bridge" })) {
    New-Item -ItemType Directory -Force -Path "$stage/$($part.To)" | Out-Null
    Copy-Item "$($part.From)/*" "$stage/$($part.To)" -Recurse -Exclude "data", "appsettings.Development.json", "web.config"
}
Copy-Item $cliExe $stage
New-Item -ItemType Directory -Force -Path "$stage/docs" | Out-Null
Copy-Item "docs/SETUP.md", "docs/RUN-LOCAL.md", "docs/WEBSITE-PASSWORD.md", "docs/install-*.md", "docs/HELTEC-V4-WIFI.md",
    "docs/DATABASE.md", "docs/KUBERNETES.md", "docs/UPGRADE-1X.md" "$stage/docs"
Copy-Item "README.md", "LICENSE" $stage
# Start both programs (docs/RUN-LOCAL.md): the PowerShell script everywhere (pwsh runs it on Linux and macOS too), and
# a bash one for Linux and macOS, where PowerShell usually isn't installed.
Copy-Item "start-platform.ps1" $stage
if (-not $isWindowsBuild) { Copy-Item "start-platform.sh" $stage }
# The services' installer for this platform (docs/install-*.md). Linux: the same units and setup script as the .deb.
New-Item -ItemType Directory -Force -Path "$stage/service" | Out-Null
if ($isWindowsBuild) { Copy-Item "tools/service/install-windows-service.ps1" "$stage/service" }
elseif ($isMacBuild) { Copy-Item "tools/service/install-macos-service.sh" "$stage/service" }
else { Copy-Item "tools/service/install-linux-service.sh", "tools/linux/*" "$stage/service" }

# A release must never ship someone's data, keys or users.
$leaks = Get-ChildItem $stage -Recurse -File | Where-Object { $_.Name -match '\.(db|pfx|key)$' -or $_.Name -eq 'appsettings.auth.json' -or $_.Name -eq 'appsettings.Local.json' }
if ($leaks) { throw "Refusing to package private files: $($leaks.FullName -join ', ')" }

# Apple silicon refuses to run unsigned code. The SDK signs macOS builds ad hoc when it runs on a Mac; check that, and
# sign them ad hoc if it didn't. An Intel Mac runs unsigned code, so osx-x64 can be built anywhere (the release builds
# it on Linux); osx-arm64 has to be built on a Mac (checked at the top).
if ($isMacBuild -and (Get-HostRuntime).StartsWith("osx-")) {
    foreach ($file in "$stage/api/MeshCore.Api", "$stage/web/MeshCore.Web", "$stage/bridge/MeshCore.Bridge", "$stage/meshcore-cli") {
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
    $bridgeBinary = Join-Path $stage "bridge/MeshCore.Bridge$exe"
    if (-not $isWindowsBuild) { chmod +x $apiBinary $webBinary $bridgeBinary (Join-Path $stage "meshcore-cli") }

    foreach ($binary in $apiBinary, $webBinary, $bridgeBinary) {
        Invoke-Step "Smoke test: $(Split-Path $binary -Leaf) --self-check" {
            if ($launcher) { & $launcher[0] $launcher[1] $binary --self-check | Out-Host } else { & $binary --self-check | Out-Host }
        }
    }

    # The rest runs on a copy, so setting the password up never touches the package.
    $smoke = Join-Path ([System.IO.Path]::GetTempPath()) "meshcore-smoke-$([guid]::NewGuid().ToString('n'))"
    New-Item -ItemType Directory -Force -Path $smoke | Out-Null
    Copy-Item "$stage/*" $smoke -Recurse
    $apiCopy = Join-Path $smoke "api/MeshCore.Api$exe"
    $webCopy = Join-Path $smoke "web/MeshCore.Web$exe"
    if (-not $isWindowsBuild) { chmod +x $apiCopy $webCopy (Join-Path $smoke "start-platform.sh") }
    $log = Join-Path ([System.IO.Path]::GetTempPath()) "meshcore-smoke-$Runtime.log"
    Remove-Item $log, "$log.err" -ErrorAction SilentlyContinue
    $ports = @{ Web = 5980; Local = 5981; Internal = 5982 } # what start-platform.sh --port-offset 900 uses

    function Show-Log([string[]] $files) {
        foreach ($file in $files) {
            Write-Host "    --- $(Split-Path $file -Leaf)"
            Get-Content $file -ErrorAction SilentlyContinue | Select-Object -Last 40 | ForEach-Object { Write-Host "    $_" }
        }
    }

    # One program from the copy (under Rosetta when needed), its output to a file.
    function Start-Program([string] $binary, [string[]] $programArgs, [string] $out) {
        $file = if ($launcher) { $launcher[0] } else { $binary }
        $fileArgs = if ($launcher) { @($launcher[1], $binary) + $programArgs } else { $programArgs }
        Start-Process -FilePath $file -ArgumentList $fileArgs -WorkingDirectory (Split-Path $binary -Parent) -PassThru `
            -RedirectStandardOutput $out -RedirectStandardError "$out.err"
    }

    # A password command of the copy, in its folder; returns its exit code (the output says nothing secret).
    function Invoke-Copy([string] $binary, [string[]] $programArgs) {
        Push-Location (Split-Path $binary -Parent)
        try {
            if ($launcher) { & $launcher[0] $launcher[1] $binary @programArgs | Out-Host } else { & $binary @programArgs | Out-Host }
            return $LASTEXITCODE
        } finally { Pop-Location }
    }

    $apiArgs = @("--MeshCore:Connection=simulator", "--MeshCore:DataDirectory=data-sim", "--MeshCore:ConsoleChat=false",
        "--BatteryLog:Enabled=false", "--Kestrel:Endpoints:Local:Url=http://127.0.0.1:$($ports.Local)",
        "--Kestrel:Endpoints:Internal:Url=http://127.0.0.1:$($ports.Internal)")
    $webArgs = @("--Web:ApiBaseUrl=http://127.0.0.1:$($ports.Internal)", "--Kestrel:Endpoints:Web:Url=http://127.0.0.1:$($ports.Web)",
        "--Web:Https:Port=6343", "--Web:Https:RedirectHttp=false")
    if ($isWindowsBuild -and $env:GITHUB_ACTIONS -ne "true") {
        # The website's HTTPS port listens on the network, which makes Windows Firewall ask on a desktop: leave it off
        # here. On GitHub Actions it is on, so the release build checks the certificate is made.
        Write-Host "    (local run: the website's HTTPS is off, so Windows Firewall doesn't ask)"
        $webArgs += "--Web:Https:Enabled=false"
    }
    $processes = @()
    $logs = @()
    try {
        if ($isWindowsBuild) {
            # The website password, as a user sets it up by hand (docs/WEBSITE-PASSWORD.md): one line, through a pipe.
            Write-Host "==> Smoke test: set the website password on both sides, then start both with the simulator"
            Push-Location $smoke
            try {
                & $apiCopy website-password --quiet @apiArgs | & $webCopy api-password --stdin @webArgs | Out-Null
            } finally { Pop-Location }
            foreach ($check in @(@{ B = $apiCopy; C = "website-password"; A = $apiArgs }, @{ B = $webCopy; C = "api-password"; A = $webArgs })) {
                $code = Invoke-Copy $check.B (@($check.C, "--status") + $check.A)
                if ($code -ne 0) { throw "Smoke test failed: $(Split-Path $check.B -Leaf) $($check.C) --status gave $code after setting the password" }
            }
            $processes += Start-Program $apiCopy $apiArgs "$log-api"
            $logs += "$log-api", "$log-api.err"
        } else {
            # start-platform.sh, as a user runs it: it sets the password up and starts both.
            Write-Host "==> Smoke test: start-platform.sh --simulator (sets the website password up, starts both)"
            $processes += Start-Process -FilePath "bash" -ArgumentList @((Join-Path $smoke "start-platform.sh"), "--simulator",
                "--no-browser", "--port-offset", "900") -WorkingDirectory $smoke -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
            $logs += $log, "$log.err"
        }

        $healthy = $false
        $health = $null
        for ($i = 0; $i -lt 90 -and -not ($processes | Where-Object HasExited); $i++) {
            Start-Sleep -Seconds 1
            try {
                $health = Invoke-RestMethod "http://127.0.0.1:$($ports.Local)/healthz" -TimeoutSec 5
                if ("$($health.state)" -eq "Connected") { $healthy = $true; break }
            } catch { }
        }
        if (-not $healthy) {
            Show-Log $logs
            throw "Smoke test failed: the API didn't report a connected (simulated) radio within 90 s (last /healthz: $($health | ConvertTo-Json -Compress))"
        }

        if ($isWindowsBuild) {
            $processes += Start-Program $webCopy $webArgs "$log-web"
            $logs += "$log-web", "$log-web.err"
        }
        # No users yet, so the website asks the API and shows its setup page: that page proves the link works.
        # start-platform.sh runs the website as installed, which sends HTTP to HTTPS: load the pages over HTTPS there
        # (its own certificate, made on first start, isn't trusted by this computer).
        $site = if ($isWindowsBuild) { "http://127.0.0.1:$($ports.Web)" } else { "https://127.0.0.1:6343" }
        $pageArgs = @{ UseBasicParsing = $true; TimeoutSec = 10 }
        if (-not $isWindowsBuild) { $pageArgs.SkipCertificateCheck = $true }
        $page = $null
        for ($i = 0; $i -lt 60 -and -not ($processes | Where-Object HasExited); $i++) {
            Start-Sleep -Seconds 1
            try { $page = Invoke-WebRequest "$site/" @pageArgs; break } catch { }
        }
        if (-not $page -or $page.StatusCode -ne 200 -or $page.Content -notmatch 'Welcome to MeshCore') {
            Show-Log $logs
            $status = if ($page) { $page.StatusCode } else { "no answer" }
            throw "Smoke test failed: the website didn't show its setup page within 60 s (status: $status)"
        }

        # A script makes the Admin on the API's own endpoint; then the website shows its sign-in page.
        $admin = @{ username = "smoke-admin"; password = -join ((1..24) | ForEach-Object { [char](Get-Random -Minimum 97 -Maximum 123) }) }
        Invoke-RestMethod "http://127.0.0.1:$($ports.Local)/api/v1/auth/setup" -Method Post -ContentType "application/json" `
            -Body ($admin | ConvertTo-Json) -TimeoutSec 10 | Out-Null
        $login = Invoke-WebRequest "$site/Account/Login" @pageArgs
        if ($login.StatusCode -ne 200 -or $login.Content -notmatch '<h1[^>]*>Sign in</h1>') {
            Show-Log $logs
            throw "Smoke test failed: the website didn't show its sign-in page (status: $($login.StatusCode))"
        }

        # The password is in both copies' settings, encrypted; never in the package.
        foreach ($settings in "api/appsettings.json", "web/appsettings.json") {
            if ((Get-Content (Join-Path $smoke $settings) -Raw) -notmatch '"Password":\s*"enc:v1:') { throw "Smoke test failed: no encrypted password in the copy's $settings" }
        }
        foreach ($settings in "api/appsettings.json", "web/appsettings.json", "bridge/appsettings.json") {
            if ((Get-Content (Join-Path $stage $settings) -Raw) -match 'enc:v1:') { throw "Smoke test failed: the package's $settings has a password" }
        }
        Write-Host "    The website password is set on both sides; API and website are up; the radio (simulator) is connected;"
        Write-Host "    the setup page and, after the Admin was made, the sign-in page load through the website."
    } finally {
        foreach ($process in $processes) {
            if ($process.HasExited) { continue }
            if ($isWindowsBuild) { Stop-Process -Id $process.Id -Force }
            else {
                /bin/kill -TERM $process.Id # start-platform.sh stops both programs on SIGTERM
                if (-not $process.WaitForExit(20000)) { Stop-Process -Id $process.Id -Force }
            }
        }
        foreach ($process in $processes) { $process.WaitForExit() }
        if (-not $isWindowsBuild) {
            # Make sure nothing from the copy keeps running, whatever happened to the script.
            pkill -f ([regex]::Escape($smoke)) 2>$null
        }
        Remove-Item $smoke -Recurse -Force -ErrorAction SilentlyContinue
    }
}

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

# ---- .deb (Ubuntu, Debian, Raspberry Pi OS) ---------------------------------------------------------------------------
# Built where dpkg-deb exists (the Linux release runners). Layout: programs in /opt, settings in /etc/<package>/{api,web}
# (conffiles, kept on upgrade), data in /var/lib/<package>/{api,web}, two systemd services, meshcore-cli on the PATH.
function Write-Unix([string] $path, [string] $text) {
    [System.IO.File]::WriteAllText($path, $text.Replace("`r`n", "`n"), (New-Object System.Text.UTF8Encoding $false))
}

$debArch = @{ "linux-x64" = "amd64"; "linux-arm64" = "arm64" }[$Runtime]
$deb = $null
if ($debArch -and (Get-Command dpkg-deb -ErrorAction SilentlyContinue)) {
    $package = "meshcore-computer-client"
    $debVersion = $Version -replace '-', '~' # 2.0.0-beta.1 → 2.0.0~beta.1, which Debian sorts before 2.0.0
    $tree = Join-Path $root "artifacts/stage/deb-$name"
    Write-Host "==> Stage ${package}_${debVersion}_$debArch.deb"
    Remove-Item $tree -Recurse -Force -ErrorAction SilentlyContinue
    $opt = "$tree/opt/$package"
    $etc = "$tree/etc/$package"
    $doc = "$tree/usr/share/doc/$package"
    foreach ($dir in "$opt/api", "$opt/web", "$opt/bridge", "$etc/api", "$etc/web", "$etc/bridge", $doc, "$tree/usr/bin", "$tree/usr/lib/systemd/system", "$tree/DEBIAN") {
        New-Item -ItemType Directory -Force -Path $dir | Out-Null
    }
    foreach ($part in "api", "web", "bridge") {
        Copy-Item "$stage/$part/*" "$opt/$part" -Recurse -Exclude "appsettings.json"
        Copy-Item "$stage/$part/appsettings.json" "$etc/$part/appsettings.json"
    }
    Copy-Item "$stage/meshcore-cli" $opt
    Copy-Item "tools/linux/configure-services.sh" $opt
    ln -s "/opt/$package/meshcore-cli" "$tree/usr/bin/meshcore-cli"
    Copy-Item "tools/linux/meshcore-api.service", "tools/linux/meshcore-web.service", "tools/linux/meshcore-bridge.service" "$tree/usr/lib/systemd/system/"
    Copy-Item "README.md", "docs/*.md" $doc
    Write-Unix "$doc/copyright" (@"
Format: https://www.debian.org/doc/packaging-manuals/copyright-format/1.0/
Upstream-Name: MeshCore Computer Client
Source: https://github.com/RickardPettersson/meshcore-computer-client

Files: *
License: MIT

"@ + (Get-Content LICENSE -Raw))

    foreach ($script in "postinst", "prerm", "postrm") { Copy-Item "tools/deb/$script" "$tree/DEBIAN/$script" }
    Write-Unix "$tree/DEBIAN/conffiles" "/etc/$package/api/appsettings.json`n/etc/$package/web/appsettings.json`n/etc/$package/bridge/appsettings.json`n"
    $sizeKb = [math]::Ceiling(((Get-ChildItem $tree -Recurse -File | Where-Object { $_.FullName -notlike "*DEBIAN*" } | Measure-Object Length -Sum).Sum) / 1KB)
    # Self-contained .NET needs only the C/C++ runtime, ICU (text handling) and OpenSSL (HTTPS) from the system; the
    # setup script needs useradd (passwd) and runuser (util-linux).
    $icu = (78, 77, 76, 75, 74, 73, 72, 71, 70, 69, 68, 67, 66, 65, 63, 60 | ForEach-Object { "libicu$_" }) -join " | "
    Write-Unix "$tree/DEBIAN/control" @"
Package: $package
Version: $debVersion
Architecture: $debArch
Maintainer: Rickard Pettersson <RickardPettersson@users.noreply.github.com>
Installed-Size: $sizeKb
Depends: libc6, libgcc-s1 | libgcc1, libstdc++6, $icu, libssl3t64 | libssl3 | libssl1.1, ca-certificates, passwd, util-linux
Section: hamradio
Priority: optional
Homepage: https://github.com/RickardPettersson/meshcore-computer-client
Description: Computer client for MeshCore companion radios
 Connects to a MeshCore companion radio over WiFi or USB, stores messages,
 contacts and channels, and serves a website for phones and desktops on your
 network plus a REST API. Runs as two services: meshcore-api (the radio, the
 data and the REST API) and meshcore-web (the website). A third, meshcore-bridge
 (off until you set it up), holds a radio for an API on another computer.
 .
 Settings: /etc/meshcore-computer-client/{api,web,bridge}/appsettings.json
 Data: /var/lib/meshcore-computer-client/{api,web,bridge}

"@

    chmod -R u=rwX,go=rX $tree
    chmod 755 "$opt/api/MeshCore.Api" "$opt/web/MeshCore.Web" "$opt/bridge/MeshCore.Bridge" "$opt/meshcore-cli" "$opt/configure-services.sh" `
        "$tree/DEBIAN/postinst" "$tree/DEBIAN/prerm" "$tree/DEBIAN/postrm"
    $deb = Join-Path $OutputDir "${package}_${debVersion}_$debArch.deb"
    Remove-Item $deb -ErrorAction SilentlyContinue
    Invoke-Step "Build $(Split-Path $deb -Leaf)" { dpkg-deb --root-owner-group -Zxz --build $tree $deb | Out-Host }
    Invoke-Step "Check $(Split-Path $deb -Leaf)" { dpkg-deb --info $deb | Out-Host }
} elseif ($debArch) {
    Write-Host "==> .deb skipped: no dpkg-deb here (it's built on the Linux release runners)"
}

# ---- Archive --------------------------------------------------------------------------------------------------------
if ($isWindowsBuild) {
    $archive = Join-Path $OutputDir "$name.zip"
    Remove-Item $archive -ErrorAction SilentlyContinue
    Compress-Archive -Path "$stage/*" -DestinationPath $archive -CompressionLevel Optimal
} else {
    # Everything under one folder, with both programs and meshcore-cli executable.
    $archive = Join-Path $OutputDir "$name.tar.gz"
    Remove-Item $archive -ErrorAction SilentlyContinue
    $executables = @("api/MeshCore.Api", "web/MeshCore.Web", "bridge/MeshCore.Bridge", "meshcore-cli", "start-platform.sh") +
        @(Get-ChildItem "$stage/service" -Filter *.sh | ForEach-Object { "service/$($_.Name)" })
    Invoke-Step "Pack $name.tar.gz" { dotnet run (Join-Path $PSScriptRoot "pack-tar.cs") -- $stage $archive $name @executables }
}
$archiveName = Split-Path $archive -Leaf
$hash = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -Path "$archive.sha256" -Value "$hash  $archiveName" -Encoding ascii -NoNewline

Write-Host "==> $archive ($([math]::Round((Get-Item $archive).Length / 1MB, 1)) MB)"
Write-Host "    SHA-256 $hash"
if ($deb) {
    $debName = Split-Path $deb -Leaf
    $debHash = (Get-FileHash $deb -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Path "$deb.sha256" -Value "$debHash  $debName" -Encoding ascii -NoNewline
    Write-Host "==> $deb ($([math]::Round((Get-Item $deb).Length / 1MB, 1)) MB)"
    Write-Host "    SHA-256 $debHash"
}

# ---- Install test: the services on this computer ---------------------------------------------------------------------
if ($TestInstall) {
    if ($hostRuntime -ne $Runtime) { throw "-TestInstall needs a $Runtime computer (this is $hostRuntime)" }
    $testArgs = @{ Runtime = $Runtime; Stage = $stage }
    if ($deb) { $testArgs.Deb = $deb }
    & (Join-Path $PSScriptRoot "test-install.ps1") @testArgs
}
if ($env:GITHUB_OUTPUT) {
    "archive=$archive" >> $env:GITHUB_OUTPUT
    "name=$name" >> $env:GITHUB_OUTPUT
}
