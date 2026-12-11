<#
.SYNOPSIS
    Starts the whole MeshCore platform on this computer: MeshCore.Api (the radio and the data), then MeshCore.Web (the
    website), then opens the website in your browser.

.DESCRIPTION
    Works in two places:
    - the unpacked release folder (api\MeshCore.Api.exe and web\MeshCore.Web.exe; no .NET install needed);
    - the source repository (src\MeshCore.Api and src\MeshCore.Web; needs the .NET 10 SDK, builds them first).

    By default each program gets its own window, so you can read its log; the API's window also has the console chat.
    Ctrl+C in a window stops that program. With -SameWindow both run in this window and Ctrl+C stops both.

    Ports: the website listens on 5080 (HTTP) and 5443 (HTTPS), the API on 127.0.0.1:5081 and 127.0.0.1:5082 (this
    computer only). They must be free: stop MeshCore 1.x first if it runs here, or use -PortOffset.

    The website reaches the API with the website password. If either program has none it can use, this script sets
    one up before starting them: the API makes it and the website stores it, both encrypted in their settings. The
    password is never shown, never on a command line and never written to disk unencrypted. -NewWebsitePassword
    makes a new one. See docs\WEBSITE-PASSWORD.md.

    See docs\RUN-LOCAL.md.

.EXAMPLE
    .\start-platform.ps1                              # the radio set in the API's appsettings.json
.EXAMPLE
    .\start-platform.ps1 -Radio 192.168.1.212:5000    # a WiFi companion; or -Radio COM11 for USB
.EXAMPLE
    .\start-platform.ps1 -Simulator                   # no radio needed; keeps its data apart (data-sim)
.EXAMPLE
    .\start-platform.ps1 -Simulator -SameWindow       # both programs in this window; Ctrl+C stops both
.EXAMPLE
    .\start-platform.ps1 -Simulator -PortOffset 10000 # ports 15080, 15443, 15081, 15082: next to a running 1.x
.EXAMPLE
    .\start-platform.ps1 -NewWebsitePassword          # a new website password for both programs, then start them
#>
[CmdletBinding()]
param(
    # Use the built-in radio simulator. Its data goes in the API's data-sim folder, apart from your real data.
    [switch] $Simulator,
    # The radio's address, e.g. 192.168.1.212:5000 (WiFi/TCP) or COM11 (USB). Default: MeshCore:Connection in the
    # API's appsettings.json.
    [string] $Radio,
    # Run both programs in this window instead of one window each. The console chat is off then.
    [switch] $SameWindow,
    # Don't open the browser.
    [switch] $NoBrowser,
    # Add this to all four ports (5080, 5443, 5081, 5082), e.g. 10000 to run next to MeshCore 1.x.
    [ValidateRange(0, 60000)] [int] $PortOffset = 0,
    # Make a new website password for both programs before starting them, even if they have one.
    [switch] $NewWebsitePassword
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($Simulator -and $Radio) { throw "Use either -Simulator or -Radio, not both." }
$onWindows = $env:OS -eq "Windows_NT"
if (-not $onWindows -and -not $SameWindow) {
    Write-Host "Not on Windows: running both programs in this window (-SameWindow)."
    $SameWindow = $true
}

$ports = @{ Web = 5080 + $PortOffset; Https = 5443 + $PortOffset; Local = 5081 + $PortOffset; Internal = 5082 + $PortOffset }
$apiHealth = "http://127.0.0.1:$($ports.Local)/healthz"
$siteUrl = "http://localhost:$($ports.Web)/"
$exe = if ($onWindows) { ".exe" } else { "" }

# ---- Where are we: a release folder or the source repository? ---------------------------------------------------
$root = $PSScriptRoot
$apiExe = Join-Path $root "api/MeshCore.Api$exe"
$webExe = Join-Path $root "web/MeshCore.Web$exe"
if ((Test-Path $apiExe) -and (Test-Path $webExe)) {
    $mode = "release"
    $api = @{ File = $apiExe; Prefix = @(); Args = @(); Dir = Split-Path $apiExe -Parent }
    $web = @{ File = $webExe; Prefix = @(); Args = @(); Dir = Split-Path $webExe -Parent }
} elseif (Test-Path (Join-Path $root "src/MeshCore.Api/MeshCore.Api.csproj")) {
    $mode = "source"
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "Running from source needs the .NET 10 SDK (https://dotnet.microsoft.com/download). Or use a release, which needs nothing installed."
    }
    Write-Host "==> Building MeshCore.Api and MeshCore.Web"
    foreach ($project in "src/MeshCore.Api", "src/MeshCore.Web") {
        $output = dotnet build (Join-Path $root $project) --nologo -v q 2>&1
        if ($LASTEXITCODE -ne 0) { $output | Write-Host; throw "Build of $project failed." }
    }
    $api = @{ File = "dotnet"; Prefix = @("run", "--no-build", "--project", (Join-Path $root "src/MeshCore.Api"), "--"); Args = @(); Dir = $root }
    $web = @{ File = "dotnet"; Prefix = @("run", "--no-build", "--project", (Join-Path $root "src/MeshCore.Web"), "--"); Args = @(); Dir = $root }
} else {
    throw "Can't find the programs. Run this script from the unpacked release folder (with api\ and web\) or from the repository root."
}

# ---- Settings for this run --------------------------------------------------------------------------------------
if ($Simulator) { $api.Args += @("--MeshCore:Connection=simulator", "--MeshCore:DataDirectory=data-sim") }
if ($Radio) { $api.Args += "--MeshCore:Connection=$Radio" }
if ($SameWindow) { $api.Args += "--MeshCore:ConsoleChat=false" } # one keyboard, two programs
if ($PortOffset) {
    $api.Args += @("--Kestrel:Endpoints:Local:Url=http://127.0.0.1:$($ports.Local)", "--Kestrel:Endpoints:Internal:Url=http://127.0.0.1:$($ports.Internal)")
    $web.Args += @("--Kestrel:Endpoints:Web:Url=http://0.0.0.0:$($ports.Web)", "--Web:Https:Port=$($ports.Https)",
        "--Web:ApiBaseUrl=http://127.0.0.1:$($ports.Internal)")
}

# ---- The ports must be free ---------------------------------------------------------------------------------------
function Test-PortFree([System.Net.IPAddress] $address, [int] $port) {
    $listener = [System.Net.Sockets.TcpListener]::new($address, $port)
    try { $listener.Start(); return $true } catch { return $false } finally { $listener.Stop() }
}
$busy = @(
    @{ Port = $ports.Local; Address = [System.Net.IPAddress]::Loopback; Who = "API" },
    @{ Port = $ports.Internal; Address = [System.Net.IPAddress]::Loopback; Who = "API (website link)" },
    @{ Port = $ports.Web; Address = [System.Net.IPAddress]::Any; Who = "website" },
    @{ Port = $ports.Https; Address = [System.Net.IPAddress]::Any; Who = "website HTTPS" }
) | Where-Object { -not (Test-PortFree $_.Address $_.Port) }
if ($busy) {
    $list = ($busy | ForEach-Object { "$($_.Port) ($($_.Who))" }) -join ", "
    $which = if (@($busy).Count -gt 1) { "Ports $list are" } else { "Port $list is" }
    throw "$which already in use. Is MeshCore already running here (1.x, a service, or another window)? Stop it first, or use -PortOffset."
}

# ---- Starting a program -------------------------------------------------------------------------------------------
function ConvertTo-PsLiteral([string] $text) { "'" + $text.Replace("'", "''") + "'" }

function Start-Program([hashtable] $program, [string] $title) {
    $arguments = @($program.Prefix) + @($program.Args)
    if ($SameWindow) {
        return Start-Process -FilePath $program.File -ArgumentList $arguments -WorkingDirectory $program.Dir -NoNewWindow -PassThru
    }
    # Its own window, titled, that stays open if the program stops (so an error stays readable).
    $command = "`$Host.UI.RawUI.WindowTitle = $(ConvertTo-PsLiteral $title); Set-Location -LiteralPath $(ConvertTo-PsLiteral $program.Dir); " +
        "& $(ConvertTo-PsLiteral $program.File) $(($arguments | ForEach-Object { ConvertTo-PsLiteral $_ }) -join ' '); " +
        "Write-Host ''; Write-Host '$title has stopped. Close this window.'"
    $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($command))
    $shell = (Get-Process -Id $PID).Path
    return Start-Process -FilePath $shell -ArgumentList "-NoLogo", "-NoProfile", "-NoExit", "-EncodedCommand", $encoded -PassThru
}

# Any HTTP answer counts (the website answers HTTP with a redirect to HTTPS).
function Get-HttpStatus([string] $url) {
    try {
        $request = [System.Net.HttpWebRequest]::Create($url)
        $request.AllowAutoRedirect = $false
        $request.Timeout = 3000
        $response = $request.GetResponse()
        try { return [int]$response.StatusCode } finally { $response.Dispose() }
    } catch [System.Net.WebException] {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return $null
    }
}

function Wait-Http([string] $url, [int] $seconds, [System.Diagnostics.Process] $process) {
    for ($i = 0; $i -lt $seconds; $i++) {
        if (Get-HttpStatus $url) { return $true }
        if ($SameWindow -and $process.HasExited) { return $false }
        Start-Sleep -Seconds 1
    }
    return $false
}

# ---- The website password ------------------------------------------------------------------------------------------
# A program's password command with --status: 0 = it has one it can use, 3 = none, 4 = one it can't use (for example
# encrypted with another data folder's keys, after switching -Simulator on or off). The settings for this run go
# along, so the API checks with the same data folder it will use. Nothing secret is printed.
function Get-PasswordStatus([hashtable] $program, [string] $command) {
    Push-Location -LiteralPath $program.Dir
    try {
        $arguments = @($program.Prefix) + @($command, "--status") + @($program.Args)
        $output = @(& $program.File @arguments)
        return @{ Code = $LASTEXITCODE; Message = ($output | Where-Object { "$_".Trim() } | Select-Object -Last 1) }
    } finally { Pop-Location }
}

function Set-WebsitePassword {
    # The API makes the password and prints only it; the website reads the last line (from source, dotnet run prints a
    # line of its own first). It goes from one program to the other through this pipe only.
    $apiArguments = @($api.Prefix) + @("website-password", "--quiet") + @($api.Args)
    $webArguments = @($web.Prefix) + @("api-password", "--stdin") + @($web.Args)
    Push-Location -LiteralPath $root
    try {
        & $api.File @apiArguments | & $web.File @webArguments | Out-Null # its "saved" line; the status check below says whether it worked
    } finally { Pop-Location }
}

$apiPassword = Get-PasswordStatus $api "website-password"
$webPassword = Get-PasswordStatus $web "api-password"
if ($NewWebsitePassword -or $apiPassword.Code -ne 0 -or $webPassword.Code -ne 0) {
    $why = if ($NewWebsitePassword) { "-NewWebsitePassword" } else {
        (@(@{ Who = "API"; S = $apiPassword }, @{ Who = "website"; S = $webPassword } | Where-Object { $_.S.Code -ne 0 } |
            ForEach-Object { "$($_.Who): $($_.S.Message)" })) -join "; " }
    Write-Host "==> Setting up the website password ($why)"
    Set-WebsitePassword
    $apiPassword = Get-PasswordStatus $api "website-password"
    $webPassword = Get-PasswordStatus $web "api-password"
    if ($apiPassword.Code -ne 0 -or $webPassword.Code -ne 0) {
        throw "Setting up the website password didn't work (API: $($apiPassword.Message) Website: $($webPassword.Message)) See docs\WEBSITE-PASSWORD.md to do it by hand."
    }
    Write-Host "    Done: both programs have it, encrypted. It isn't shown anywhere."
}

$processes = @()
try {
    $what = if ($Simulator) { "the simulator" } elseif ($Radio) { "the radio at $Radio" } else { "the radio in its settings" }
    Write-Host "==> Starting MeshCore.Api ($mode, $what)"
    $apiProcess = Start-Program $api "MeshCore.Api"
    $processes += $apiProcess
    if (-not (Wait-Http $apiHealth 90 $apiProcess)) {
        throw "MeshCore.Api didn't answer on $apiHealth within 90 seconds. Look at its window (or the output above) for the reason."
    }
    $state = try { (Invoke-RestMethod $apiHealth -TimeoutSec 5).state } catch { "unknown" }
    Write-Host "    API is up. Radio: $state"

    Write-Host "==> Starting MeshCore.Web"
    $webProcess = Start-Program $web "MeshCore.Web"
    $processes += $webProcess
    if (-not (Wait-Http $siteUrl 60 $webProcess)) {
        throw "MeshCore.Web didn't answer on $siteUrl within 60 seconds. Look at its window (or the output above) for the reason."
    }
    Write-Host "    Website is up: $siteUrl (and https://localhost:$($ports.Https)/; other devices use this computer's address)"
    if (-not $NoBrowser) { Start-Process $siteUrl }
} catch {
    # Leave nothing half-started behind.
    foreach ($p in $processes) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
    throw
}

if (-not $SameWindow) {
    Write-Host ""
    Write-Host "Both programs run in their own windows. To stop them, press Ctrl+C in each window (website first), or close it."
    return
}

Write-Host ""
Write-Host "Both programs run in this window. Press Ctrl+C to stop them."
try {
    while (-not ($processes | Where-Object HasExited)) { Start-Sleep -Milliseconds 500 }
    $stopped = ($processes | Where-Object HasExited | ForEach-Object { $_.ProcessName }) -join ", "
    Write-Host "$stopped stopped, so the platform is stopping."
} finally {
    # Ctrl+C reaches both programs too (same console) and they stop cleanly; give them a moment, then make sure.
    foreach ($p in $processes) {
        if (-not $p.HasExited -and -not $p.WaitForExit(10000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
}
