<#
.SYNOPSIS
    Starts the whole MeshCore platform on this computer: MeshCore.Api (the radio and the data), then MeshCore.Web (the
    website), then opens the website in your browser. With -Bridge also MeshCore.Bridge, the radio bridge, between the
    radio and the API (layout D of docs\BRIDGE-PLAN.md: all three programs on one computer).

.DESCRIPTION
    Works in two places:
    - the unpacked release folder (api\MeshCore.Api.exe and web\MeshCore.Web.exe; no .NET install needed);
    - the source repository (src\MeshCore.Api and src\MeshCore.Web; needs the .NET 10 SDK, builds them first).

    By default each program gets its own window, so you can read its log; the API's window also has the console chat.
    Ctrl+C in a window stops that program. With -SameWindow both run in this window and Ctrl+C stops both.

    Ports: the website listens on 5080 (HTTP) and 5443 (HTTPS), the API on 127.0.0.1:5081 and 127.0.0.1:5082 (this
    computer only), and with -Bridge on 127.0.0.1:5083 for the bridge. They must be free: stop MeshCore 1.x first if it
    runs here, or use -PortOffset. -ThisComputerOnly keeps the website on this computer too (HTTP on 127.0.0.1 only).

    The website reaches the API with the website password. If either program has none it can use, this script sets
    one up before starting them: the API makes it and the website stores it, both encrypted in their settings. The
    password is never shown, never on a command line and never written to disk unencrypted. -NewWebsitePassword
    makes a new one. See docs\WEBSITE-PASSWORD.md. With -Bridge the bridge password is set up the same way, from the
    API to the bridge (-NewBridgePassword makes a new one).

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
.EXAMPLE
    .\start-platform.ps1 -Simulator -Bridge           # all three programs: the bridge holds the (simulated) radio
.EXAMPLE
    .\start-platform.ps1 -Bridge -Radio COM11         # the bridge holds the USB radio; the API reaches it through the bridge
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
    [switch] $NewWebsitePassword,
    # Run the radio bridge too: it holds the radio (-Simulator, -Radio, or Bridge:Radio:Connection in its settings) and
    # the API reaches the radio through it.
    [switch] $Bridge,
    # With -Bridge: make a new bridge password for the API and the bridge before starting them.
    [switch] $NewBridgePassword,
    # The website listens on 127.0.0.1 only (HTTP, no HTTPS for other devices): nothing is reachable from the network.
    [switch] $ThisComputerOnly
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($Simulator -and $Radio) { throw "Use either -Simulator or -Radio, not both." }
if ($NewBridgePassword -and -not $Bridge) { throw "-NewBridgePassword goes with -Bridge." }
$onWindows = $env:OS -eq "Windows_NT"
if (-not $onWindows -and -not $SameWindow) {
    Write-Host "Not on Windows: running both programs in this window (-SameWindow)."
    $SameWindow = $true
}

$ports = @{ Web = 5080 + $PortOffset; Https = 5443 + $PortOffset; Local = 5081 + $PortOffset; Internal = 5082 + $PortOffset; Bridge = 5083 + $PortOffset }
$apiHealth = "http://127.0.0.1:$($ports.Local)/healthz"
$siteUrl = "http://localhost:$($ports.Web)/"
$exe = if ($onWindows) { ".exe" } else { "" }

# ---- Where are we: a release folder or the source repository? ---------------------------------------------------
$root = $PSScriptRoot
$apiExe = Join-Path $root "api/MeshCore.Api$exe"
$webExe = Join-Path $root "web/MeshCore.Web$exe"
$bridgeExe = Join-Path $root "bridge/MeshCore.Bridge$exe"
if ((Test-Path $apiExe) -and (Test-Path $webExe)) {
    $mode = "release"
    $api = @{ File = $apiExe; Prefix = @(); Args = @(); Dir = Split-Path $apiExe -Parent }
    $web = @{ File = $webExe; Prefix = @(); Args = @(); Dir = Split-Path $webExe -Parent }
    if ($Bridge -and -not (Test-Path $bridgeExe)) { throw "This release has no radio bridge (bridge\MeshCore.Bridge$exe). Use a newer release, or run from the source repository." }
    $bridgeProgram = @{ File = $bridgeExe; Prefix = @(); Args = @(); Dir = Split-Path $bridgeExe -Parent }
} elseif (Test-Path (Join-Path $root "src/MeshCore.Api/MeshCore.Api.csproj")) {
    $mode = "source"
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "Running from source needs the .NET 10 SDK (https://dotnet.microsoft.com/download). Or use a release, which needs nothing installed."
    }
    $projects = @("src/MeshCore.Api", "src/MeshCore.Web") + $(if ($Bridge) { @("src/MeshCore.Bridge") } else { @() })
    Write-Host "==> Building $(($projects | ForEach-Object { Split-Path $_ -Leaf }) -join ', ')"
    foreach ($project in $projects) {
        $output = dotnet build (Join-Path $root $project) --nologo -v q 2>&1
        if ($LASTEXITCODE -ne 0) { $output | Write-Host; throw "Build of $project failed." }
    }
    $api = @{ File = "dotnet"; Prefix = @("run", "--no-build", "--project", (Join-Path $root "src/MeshCore.Api"), "--"); Args = @(); Dir = $root }
    $web = @{ File = "dotnet"; Prefix = @("run", "--no-build", "--project", (Join-Path $root "src/MeshCore.Web"), "--"); Args = @(); Dir = $root }
    $bridgeProgram = @{ File = "dotnet"; Prefix = @("run", "--no-build", "--project", (Join-Path $root "src/MeshCore.Bridge"), "--"); Args = @(); Dir = $root }
} else {
    throw "Can't find the programs. Run this script from the unpacked release folder (with api\ and web\) or from the repository root."
}

# ---- Settings for this run --------------------------------------------------------------------------------------
if ($Simulator) { $api.Args += "--MeshCore:DataDirectory=data-sim" } # simulated messages apart from real ones, also via a bridge
if ($Bridge) {
    # The API takes the radio from the bridge, on this computer only; the bridge holds the radio.
    $api.Args += @("--MeshCore:Connection=bridge", "--Kestrel:Endpoints:Bridge:Url=http://127.0.0.1:$($ports.Bridge)")
    $bridgeProgram.Args += "--Bridge:ApiUrl=ws://127.0.0.1:$($ports.Bridge)"
    if ($Simulator) { $bridgeProgram.Args += "--Bridge:Radio:Connection=simulator" }
    if ($Radio) { $bridgeProgram.Args += "--Bridge:Radio:Connection=$Radio" }
} else {
    if ($Simulator) { $api.Args += "--MeshCore:Connection=simulator" }
    if ($Radio) { $api.Args += "--MeshCore:Connection=$Radio" }
}
if ($SameWindow) { $api.Args += "--MeshCore:ConsoleChat=false" } # one keyboard, two programs
$webAddress = if ($ThisComputerOnly) { "127.0.0.1" } else { "0.0.0.0" }
if ($PortOffset) {
    $api.Args += @("--Kestrel:Endpoints:Local:Url=http://127.0.0.1:$($ports.Local)", "--Kestrel:Endpoints:Internal:Url=http://127.0.0.1:$($ports.Internal)")
    $web.Args += @("--Web:Https:Port=$($ports.Https)", "--Web:ApiBaseUrl=http://127.0.0.1:$($ports.Internal)")
}
if ($PortOffset -or $ThisComputerOnly) { $web.Args += "--Kestrel:Endpoints:Web:Url=http://$($webAddress):$($ports.Web)" }
if ($ThisComputerOnly) { $web.Args += "--Web:Https:Enabled=false" } # its HTTPS is for other devices, on all addresses

# ---- The ports must be free ---------------------------------------------------------------------------------------
function Test-PortFree([System.Net.IPAddress] $address, [int] $port) {
    $listener = [System.Net.Sockets.TcpListener]::new($address, $port)
    try { $listener.Start(); return $true } catch { return $false } finally { $listener.Stop() }
}
$webIp = if ($ThisComputerOnly) { [System.Net.IPAddress]::Loopback } else { [System.Net.IPAddress]::Any }
$wanted = @(
    @{ Port = $ports.Local; Address = [System.Net.IPAddress]::Loopback; Who = "API" },
    @{ Port = $ports.Internal; Address = [System.Net.IPAddress]::Loopback; Who = "API (website link)" },
    @{ Port = $ports.Web; Address = $webIp; Who = "website" }
)
if (-not $ThisComputerOnly) { $wanted += @{ Port = $ports.Https; Address = [System.Net.IPAddress]::Any; Who = "website HTTPS" } }
if ($Bridge) { $wanted += @{ Port = $ports.Bridge; Address = [System.Net.IPAddress]::Loopback; Who = "API (bridge link)" } }
$busy = $wanted | Where-Object { -not (Test-PortFree $_.Address $_.Port) }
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
    $encoding = $OutputEncoding
    try {
        $OutputEncoding = [System.Text.UTF8Encoding]::new($false) # no byte order mark in front of the password
        & $api.File @apiArguments | & $web.File @webArguments | Out-Null # its "saved" line; the status check below says whether it worked
    } finally { $OutputEncoding = $encoding; Pop-Location }
}

function Set-BridgePassword {
    # The same way as the website password: made by the API, stored by the bridge, through this pipe only.
    $apiArguments = @($api.Prefix) + @("bridge-password", "--quiet") + @($api.Args)
    $bridgeArguments = @($bridgeProgram.Prefix) + @("api-password", "--stdin") + @($bridgeProgram.Args)
    Push-Location -LiteralPath $root
    $encoding = $OutputEncoding
    try {
        $OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        & $api.File @apiArguments | & $bridgeProgram.File @bridgeArguments | Out-Null
    } finally { $OutputEncoding = $encoding; Pop-Location }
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

if ($Bridge) {
    $apiBridge = Get-PasswordStatus $api "bridge-password"
    $bridgeSide = Get-PasswordStatus $bridgeProgram "api-password"
    if ($NewBridgePassword -or $apiBridge.Code -ne 0 -or $bridgeSide.Code -ne 0) {
        $why = if ($NewBridgePassword) { "-NewBridgePassword" } else {
            (@(@{ Who = "API"; S = $apiBridge }, @{ Who = "bridge"; S = $bridgeSide } | Where-Object { $_.S.Code -ne 0 } |
                ForEach-Object { "$($_.Who): $($_.S.Message)" })) -join "; " }
        Write-Host "==> Setting up the bridge password ($why)"
        Set-BridgePassword
        $apiBridge = Get-PasswordStatus $api "bridge-password"
        $bridgeSide = Get-PasswordStatus $bridgeProgram "api-password"
        if ($apiBridge.Code -ne 0 -or $bridgeSide.Code -ne 0) {
            throw "Setting up the bridge password didn't work (API: $($apiBridge.Message) Bridge: $($bridgeSide.Message)) See docs\BRIDGE-PLAN.md to do it by hand."
        }
        Write-Host "    Done: the API and the bridge have it, encrypted. It isn't shown anywhere."
    }
}

$processes = @()
try {
    $what = if ($Simulator) { "the simulator" } elseif ($Radio) { "the radio at $Radio" } else { "the radio in its settings" }
    if ($Bridge) {
        $what = if ($Simulator -or $Radio) { "$what, through the radio bridge" } else { "through the radio bridge, with the radio in the bridge's settings" }
    }
    Write-Host "==> Starting MeshCore.Api ($mode, $what)"
    $apiProcess = Start-Program $api "MeshCore.Api"
    $processes += $apiProcess
    if (-not (Wait-Http $apiHealth 90 $apiProcess)) {
        throw "MeshCore.Api didn't answer on $apiHealth within 90 seconds. Look at its window (or the output above) for the reason."
    }
    $state = try { (Invoke-RestMethod $apiHealth -TimeoutSec 5).state } catch { "unknown" }
    Write-Host "    API is up. Radio: $state"

    if ($Bridge) {
        Write-Host "==> Starting MeshCore.Bridge"
        $bridgeProcess = Start-Program $bridgeProgram "MeshCore.Bridge"
        $processes += $bridgeProcess
        $linked = $false
        for ($i = 0; $i -lt 60 -and -not $linked; $i++) {
            $health = try { Invoke-RestMethod $apiHealth -TimeoutSec 3 } catch { $null }
            $linked = $health -and $health.PSObject.Properties["bridge"] -and $health.bridge -eq "Linked"
            if (-not $linked) {
                if ($SameWindow -and $bridgeProcess.HasExited) { break }
                Start-Sleep -Seconds 1
            }
        }
        if (-not $linked) {
            throw "MeshCore.Bridge didn't link to the API within 60 seconds. Look at its window (or the output above) for the reason."
        }
        Start-Sleep -Seconds 2 # the radio opens through the bridge just after the link
        $state = try { (Invoke-RestMethod $apiHealth -TimeoutSec 5).state } catch { "unknown" }
        Write-Host "    Bridge is linked. Radio: $state"
    }

    Write-Host "==> Starting MeshCore.Web"
    $webProcess = Start-Program $web "MeshCore.Web"
    $processes += $webProcess
    if (-not (Wait-Http $siteUrl 60 $webProcess)) {
        throw "MeshCore.Web didn't answer on $siteUrl within 60 seconds. Look at its window (or the output above) for the reason."
    }
    if ($ThisComputerOnly) {
        Write-Host "    Website is up: $siteUrl (this computer only)"
    } else {
        Write-Host "    Website is up: $siteUrl (and https://localhost:$($ports.Https)/; other devices use this computer's address)"
    }
    if (-not $NoBrowser) { Start-Process $siteUrl }
} catch {
    # Leave nothing half-started behind.
    foreach ($p in $processes) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
    throw
}

if (-not $SameWindow) {
    Write-Host ""
    $all = if ($Bridge) { "All three programs run" } else { "Both programs run" }
    Write-Host "$all in their own windows. To stop them, press Ctrl+C in each window (website first), or close it."
    return
}

Write-Host ""
Write-Host "$(if ($Bridge) { 'All three programs run' } else { 'Both programs run' }) in this window. Press Ctrl+C to stop them."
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
