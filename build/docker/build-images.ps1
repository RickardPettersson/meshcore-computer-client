<#
.SYNOPSIS
    Builds the two container images (docs/KUBERNETES-PLAN.md, K-04) for one Linux platform from the package's programs,
    and with -Test runs them as a pod would and checks them.

.DESCRIPTION
    1. build/package.ps1 publishes and stages the Linux package (tests and its own smoke test skipped).
    2. Its api and web folders are copied to artifacts/docker/<arch>/, the context both Dockerfiles copy from.
    3. docker build makes meshcore-computer-client-api:<version> and meshcore-computer-client-web:<version> for this
       platform (no emulation: the Dockerfiles only copy files).
    With -Test, on the same platform:
    - the API with a read-only root file system and SQLite with nowhere to write stops at once and says why;
    - the API (SQLite on a tmpfs, the simulator radio, a setup code) and the website, both read-only with only /tmp
      writable, on one Docker network: both answer /healthz, the website reaches the API over plain HTTP with the website
      password, its setup page asks for the setup code, the Admin is made with the code, the website's keys are in the
      API's database, both run as uid 1654, and neither logs an error.

.EXAMPLE
    ./build/docker/build-images.ps1 -Version 2.4.0 -Runtime linux-x64 -Test
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [ValidateSet("linux-x64", "linux-arm64")] [string] $Runtime = "linux-x64",
    [switch] $SkipPackage,
    [switch] $Test
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Set-Location $root

$arch = @{ "linux-x64" = "amd64"; "linux-arm64" = "arm64" }[$Runtime]
$apiImage = "meshcore-computer-client-api:$Version"
$webImage = "meshcore-computer-client-web:$Version"

function Invoke-Step([string] $title, [scriptblock] $block) {
    Write-Host "==> $title"
    & $block
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "$title failed (exit $LASTEXITCODE)" }
}

if (-not $SkipPackage) {
    Invoke-Step "Package $Runtime" { & (Join-Path $root "build/package.ps1") -Version $Version -Runtime $Runtime -SkipTests -SkipSmokeTest }
}
$stage = Join-Path $root "artifacts/stage/MeshCoreComputerClient-$Version-$Runtime"
if (-not (Test-Path "$stage/api/MeshCore.Api")) { throw "No staged package at ${stage}: run without -SkipPackage" }

$context = Join-Path $root "artifacts/docker"
foreach ($part in "api", "web") {
    $target = Join-Path $context "$arch/$part"
    Remove-Item $target -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Force -Path $target | Out-Null
    Copy-Item "$stage/$part/*" $target -Recurse
}
Invoke-Step "Build $apiImage ($arch)" {
    docker build --platform "linux/$arch" --build-arg "VERSION=$Version" -f build/docker/api.Dockerfile -t $apiImage $context
}
Invoke-Step "Build $webImage ($arch)" {
    docker build --platform "linux/$arch" --build-arg "VERSION=$Version" -f build/docker/web.Dockerfile -t $webImage $context
}
docker image ls --format "{{.Repository}}:{{.Tag}} {{.Size}}" | Select-String "meshcore-computer-client" | Out-Host
if (-not $Test) { return }

# ---- Run them as a pod would --------------------------------------------------------------------------------------
$network = "mcc-image-test"
$api = "mcc-api"
$web = "mcc-web"
$setupCode = "Code-" + [guid]::NewGuid().ToString("n") # this test's only, never shown
$websitePassword = "Pw-" + [guid]::NewGuid().ToString("n") + [guid]::NewGuid().ToString("n")
$podLike = @("--read-only", "--tmpfs", "/tmp:exec", "--cap-drop", "ALL", "--security-opt", "no-new-privileges")

function Wait-Until([string] $what, [int] $seconds, [scriptblock] $condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        try { if (& $condition) { Write-Host "    ok: $what"; return } } catch { }
        Start-Sleep -Seconds 2
    }
    throw "Image test failed: $what (waited $seconds s)"
}

function Remove-TestContainers {
    docker rm -f $api $web 2>$null | Out-Null
    docker network rm $network 2>$null | Out-Null
    $global:LASTEXITCODE = 0
}

Remove-TestContainers
try {
    Write-Host "==> The API refuses SQLite with nowhere to write"
    $out = (docker run --rm @podLike -e MeshCore__Connection=simulator $apiImage 2>&1) -join "`n"
    if ($LASTEXITCODE -eq 0) { throw "Image test failed: the API started with SQLite on a read-only file system" }
    if ($out -notmatch "Container mode with SQLite") { throw "Image test failed: the API stopped without saying why: $out" }
    $global:LASTEXITCODE = 0
    Write-Host "    ok: it stopped and said to use MySQL or a volume"

    Invoke-Step "Start the API and the website" {
        docker network create $network | Out-Null
        docker run -d --name $api --network $network @podLike --tmpfs "/data:uid=1654,gid=1654,mode=0700" `
            -e MeshCore__DataDirectory=/data -e MeshCore__Connection=simulator -e MeshCore__ConsoleChat=false `
            -e "MeshCore__SetupCode=$setupCode" -e "Api__Website__Password=$websitePassword" `
            -p 127.0.0.1:18080:8080 $apiImage | Out-Null
        docker run -d --name $web --network $network @podLike `
            -e "Web__ApiBaseUrl=http://${api}:8080" -e "Web__Api__Password=$websitePassword" `
            -p 127.0.0.1:18081:8080 $webImage | Out-Null
    }
    Wait-Until "the API's /healthz says the radio is connected and the database ready" 90 {
        $h = Invoke-RestMethod "http://127.0.0.1:18080/healthz" -TimeoutSec 5
        $h.state -eq "Connected" -and $h.database -eq "Ready"
    }
    Wait-Until "the website's /healthz answers" 60 { (Invoke-RestMethod "http://127.0.0.1:18081/healthz" -TimeoutSec 5).state -eq "Running" }
    Wait-Until "the website's setup page comes from the API and asks for the setup code" 60 {
        (Invoke-WebRequest "http://127.0.0.1:18081/Account/Setup" -TimeoutSec 10).Content -match "Setup code"
    }

    $basic = @{ Authorization = "Basic " + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("website:$websitePassword")) }
    $admin = @{ username = "admin"; password = "Pw-" + [guid]::NewGuid().ToString("n") }
    try {
        Invoke-RestMethod "http://127.0.0.1:18080/api/v1/auth/setup" -Method Post -Headers $basic -ContentType "application/json" `
            -Body (($admin + @{ setupCode = "not the code" }) | ConvertTo-Json) -TimeoutSec 10 | Out-Null
        throw "Image test failed: a wrong setup code made the Admin"
    } catch [Microsoft.PowerShell.Commands.HttpResponseException] {
        if ($_.Exception.Response.StatusCode -ne 403) { throw "Image test failed: a wrong setup code got $($_.Exception.Response.StatusCode), not 403" }
    }
    $token = (Invoke-RestMethod "http://127.0.0.1:18080/api/v1/auth/setup" -Method Post -Headers $basic -ContentType "application/json" `
        -Body (($admin + @{ setupCode = $setupCode }) | ConvertTo-Json) -TimeoutSec 10).accessToken
    if (-not $token) { throw "Image test failed: the setup code didn't make the Admin" }
    Write-Host "    ok: a wrong setup code is refused, the right one makes the Admin"
    $keys = @(Invoke-RestMethod "http://127.0.0.1:18080/api/v1/website/keys" -Headers $basic -TimeoutSec 10)
    if ($keys.Count -lt 1) { throw "Image test failed: the website's keys aren't in the API's database" }
    Write-Host "    ok: the website keeps its keys in the API's database"

    foreach ($name in $api, $web) {
        $user = docker inspect --format "{{.Config.User}}" $name
        if ($user -ne "1654") { throw "Image test failed: $name runs as '$user', not 1654" }
        $logs = (docker logs $name 2>&1) -join "`n"
        $errors = $logs -split "`n" | Where-Object { $_ -match " (EROR|FTL|FATL) " }
        if ($errors) { throw "Image test failed: $name logged errors:`n$($errors -join "`n")" }
    }
    $apiLogs = (docker logs $api 2>&1) -join "`n"
    if ($apiLogs -notmatch " AUDIT Refused a wrong setup code") { throw "Image test failed: the wrong setup code isn't in the API's AUDIT lines" }
    Write-Host "    ok: both run as uid 1654, log no errors, and the audit events are marked AUDIT"
    Write-Host "Image test passed ($arch)"
} catch {
    foreach ($name in $api, $web) {
        Write-Host "--- docker logs $name"
        docker logs --tail 60 $name 2>&1 | Out-Host
        if ($env:GITHUB_ACTIONS) {
            # Also as an annotation, readable without signing in. Each line shortened; no secrets are logged.
            $state = (docker inspect --format "{{.State.Status}} exit={{.State.ExitCode}}" $name 2>&1) -join " "
            $tail = @(docker logs --tail 25 $name 2>&1 | ForEach-Object { "$_".Substring(0, [Math]::Min(300, "$_".Length)) })
            $text = (@("state: $state") + $tail) -join "`n"
            $text = $text.Replace("%", "%25").Replace("`r", "%0D").Replace("`n", "%0A")
            Write-Host "::error title=docker logs $name::$text"
        }
    }
    $global:LASTEXITCODE = 0
    throw
} finally {
    Remove-TestContainers
}
