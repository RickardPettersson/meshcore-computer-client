#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Installs (or updates) MeshCore as two Windows services, meshcore-api and meshcore-web, that start with the computer.

.DESCRIPTION
    Run it from the unpacked release folder, in PowerShell as Administrator:

        .\service\install-windows-service.ps1

    It copies both programs to -InstallFolder (default C:\Program Files\MeshCore Computer Client) and keeps your
    settings and data there on an update. Each service runs as its own virtual account (NT SERVICE\meshcore-api and
    NT SERVICE\meshcore-web), which may write only its own data folder and settings file. The website starts after the
    API, and both restart by themselves if they stop. The website's ports (5080, 5443) are opened in Windows Firewall
    for private networks.

    The website password: an encrypted value can only be read by the account that encrypted it, so each service
    encrypts its own. When either has none, this script makes one, puts it in both settings files (readable only by
    Administrators, SYSTEM and that service) and starts the services, which encrypt it there on their first start,
    within seconds. It is never shown and never on a command line. -NewWebsitePassword makes a new one.

    Running the programs as console apps (start-platform.ps1) stays fully supported; don't run both at once.
    See docs\install-windows.md.

.EXAMPLE
    .\service\install-windows-service.ps1                            # install, or update from a newer release folder
.EXAMPLE
    .\service\install-windows-service.ps1 -Radio 192.168.1.212:5000  # also set the radio (COM11 for USB, or simulator)
.EXAMPLE
    .\service\install-windows-service.ps1 -NewWebsitePassword        # a new website password for both services
.EXAMPLE
    .\service\install-windows-service.ps1 -Uninstall                 # remove both services; settings and data stay
#>
[CmdletBinding()]
param(
    [string] $InstallFolder = (Join-Path $env:ProgramFiles "MeshCore Computer Client"),
    # The radio: MeshCore:Connection in the API's settings, e.g. 192.168.1.212:5000, COM11 or simulator.
    [string] $Radio,
    [switch] $NewWebsitePassword,
    # Don't open the website's ports in Windows Firewall.
    [switch] $NoFirewall,
    [switch] $Uninstall
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$services = @(
    @{ Name = "meshcore-api"; Part = "api"; Exe = "MeshCore.Api.exe"; Display = "MeshCore API"; Key = "Website";
       Description = "MeshCore: the companion radio connection, its data and the REST API (this computer only)." },
    @{ Name = "meshcore-web"; Part = "web"; Exe = "MeshCore.Web.exe"; Display = "MeshCore website"; Key = "Api";
       Description = "MeshCore: the website for browsers and phones, through meshcore-api." }
)
$firewallGroup = "MeshCore website"

function Stop-MeshCoreServices {
    foreach ($s in @($services[1], $services[0])) { # the website first
        $service = Get-Service -Name $s.Name -ErrorAction SilentlyContinue
        if ($service -and $service.Status -ne "Stopped") {
            Stop-Service -Name $s.Name -Force
            $service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
        }
    }
}

if ($Uninstall) {
    Stop-MeshCoreServices
    foreach ($s in $services) {
        if (Get-Service -Name $s.Name -ErrorAction SilentlyContinue) {
            sc.exe delete $s.Name | Out-Null
            Write-Host "Removed the $($s.Name) service."
        }
    }
    Get-NetFirewallRule -Group $firewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Write-Host "Firewall rules removed. The programs, settings and data are still in $InstallFolder (delete it yourself if you want)."
    return
}

# ---- What to install --------------------------------------------------------------------------------------------
$source = Split-Path $PSScriptRoot -Parent
foreach ($s in $services) {
    if (-not (Test-Path (Join-Path $source "$($s.Part)\$($s.Exe)"))) {
        throw "$($s.Part)\$($s.Exe) not found in $source. Run this script from the unpacked release folder (service\install-windows-service.ps1)."
    }
}
if (Get-Service -Name "MeshCoreComputerClient" -ErrorAction SilentlyContinue) {
    throw "MeshCore 1.x is installed as the MeshCoreComputerClient service; it would hold the radio and the ports. Remove it first (its uninstall-windows-service.ps1, or: sc.exe delete MeshCoreComputerClient after stopping it)."
}
$sameFolder = (Resolve-Path $source).Path.TrimEnd('\') -eq [IO.Path]::GetFullPath($InstallFolder).TrimEnd('\')

# ---- Copy (an update keeps settings and data) -------------------------------------------------------------------
$update = [bool](Get-Service -Name $services[0].Name -ErrorAction SilentlyContinue)
Stop-MeshCoreServices
New-Item -ItemType Directory -Force -Path $InstallFolder | Out-Null
if (-not $sameFolder) {
    foreach ($s in $services) {
        $from = Join-Path $source $s.Part
        $to = Join-Path $InstallFolder $s.Part
        New-Item -ItemType Directory -Force -Path $to | Out-Null
        foreach ($item in Get-ChildItem $from -Force) {
            if ($item.Name -in "data", "data-sim", "appsettings.Local.json") { continue }
            if ($item.Name -eq "appsettings.json" -and (Test-Path (Join-Path $to "appsettings.json"))) {
                Write-Host "Kept your $($s.Part)\appsettings.json."
                continue
            }
            $target = Join-Path $to $item.Name
            if (Test-Path $target) { Remove-Item $target -Recurse -Force }
            Copy-Item $item.FullName $target -Recurse
        }
    }
    foreach ($item in Get-ChildItem $source -Force | Where-Object { $_.Name -notin "api", "web" }) {
        $target = Join-Path $InstallFolder $item.Name
        if (Test-Path $target) { Remove-Item $target -Recurse -Force }
        Copy-Item $item.FullName $target -Recurse
    }
}

# ---- Settings ---------------------------------------------------------------------------------------------------
# One string value in a settings file, written in place (the rest of the file stays as it is): the first
# "<name>": value inside the section "<section>": { ... } (or anywhere, without a section).
function Set-SettingValue([string] $file, [string] $section, [string] $name, [string] $value) {
    $text = [IO.File]::ReadAllText($file)
    $literal = ConvertTo-Json $value
    $pattern = if ($section) { "(?s)(`"$section`"\s*:\s*\{[^{}]*?`"$name`"\s*:\s*)(null|`"(?:[^`"\\]|\\.)*`")" }
               else { "(?s)(`"$name`"\s*:\s*)(null|`"(?:[^`"\\]|\\.)*`")" }
    $regex = [regex]::new($pattern)
    if (-not $regex.IsMatch($text)) { throw "Can't find $section`:$name in $file. Set it by hand (docs\WEBSITE-PASSWORD.md)." }
    $text = $regex.Replace($text, { param($m) $m.Groups[1].Value + $literal }, 1)
    [IO.File]::WriteAllText($file, $text, (New-Object System.Text.UTF8Encoding $false))
}

function Get-SettingValue([string] $file, [string] $section, [string] $name) {
    try { $text = [IO.File]::ReadAllText($file) } catch [IO.IOException] { return $null } # the service swapping it in
    $match = [regex]::Match($text, "(?s)`"$section`"\s*:\s*\{[^{}]*?`"$name`"\s*:\s*(null|`"((?:[^`"\\]|\\.)*)`")")
    if ($match.Success -and $match.Groups[2].Success) { return $match.Groups[2].Value }
    return $null
}

if ($Radio) {
    Set-SettingValue (Join-Path $InstallFolder "api\appsettings.json") "MeshCore" "Connection" $Radio
    Write-Host "Radio: $Radio"
}

# ---- Services and what each account may write -----------------------------------------------------------------
foreach ($s in $services) {
    $exe = Join-Path $InstallFolder "$($s.Part)\$($s.Exe)"
    $binPath = "`"$exe`""
    if ($s.Part -eq "api") { $binPath += " --MeshCore:ConsoleChat=false" } # a service has no console to chat in
    $account = "NT SERVICE\$($s.Name)"
    if (-not (Get-Service -Name $s.Name -ErrorAction SilentlyContinue)) {
        New-Service -Name $s.Name -BinaryPathName $binPath -DisplayName $s.Display -Description $s.Description -StartupType Automatic | Out-Null
    } else {
        # The path through the registry: quotes inside an argument don't survive the trip to sc.exe in Windows PowerShell.
        Set-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$($s.Name)" -Name ImagePath -Value $binPath
        Set-Service -Name $s.Name -StartupType Automatic
    }
    # Its own virtual account: no password, its own profile (so its own encryption keys), no rights beyond these.
    sc.exe config $s.Name obj= $account | Out-Null
    # Restart if it stops unexpectedly: after 5 s, 30 s, then every minute.
    sc.exe failure $s.Name reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null

    $folder = Join-Path $InstallFolder $s.Part
    $data = Join-Path $folder "data"
    New-Item -ItemType Directory -Force -Path $data | Out-Null
    icacls $data /grant "${account}:(OI)(CI)M" | Out-Null
    # Settings: the service rewrites appsettings.json once, to encrypt a new website password (a new file next to it,
    # then a swap), so it may add files to its folder and change that one file.
    icacls $folder /grant "${account}:(WD)" | Out-Null
    icacls (Join-Path $folder "appsettings.json") /grant "${account}:M" | Out-Null
}
sc.exe config meshcore-web depend= meshcore-api | Out-Null # the website starts after the API

# ---- The website password -----------------------------------------------------------------------------------------
$apiSettings = Join-Path $InstallFolder "api\appsettings.json"
$webSettings = Join-Path $InstallFolder "web\appsettings.json"
$isEncrypted = { param($v) $v -and $v.StartsWith("enc:v1:") }
$hasPassword = (& $isEncrypted (Get-SettingValue $apiSettings "Website" "Password")) -and (& $isEncrypted (Get-SettingValue $webSettings "Api" "Password"))
$newPassword = $NewWebsitePassword -or -not $hasPassword
if ($newPassword) {
    # 256 random bits, as MeshCore.Api website-password makes them (43 URL-safe characters).
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $password = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    foreach ($s in $services) {
        $file = Join-Path $InstallFolder "$($s.Part)\appsettings.json"
        # Until the service has encrypted it: Administrators, SYSTEM and that service only.
        icacls $file /inheritance:r /grant:r "*S-1-5-32-544:F" "*S-1-5-18:F" "NT SERVICE\$($s.Name):M" | Out-Null
        $section = if ($s.Part -eq "api") { "Website" } else { "Api" }
        Set-SettingValue $file $section "Password" $password
    }
    $password = $null
}

# ---- Firewall and start -------------------------------------------------------------------------------------------
if (-not $NoFirewall) {
    Get-NetFirewallRule -Group $firewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    New-NetFirewallRule -DisplayName "MeshCore website (5080, 5443)" -Group $firewallGroup -Direction Inbound -Protocol TCP `
        -LocalPort 5080, 5443 -Profile Private -Action Allow -Program (Join-Path $InstallFolder "web\MeshCore.Web.exe") | Out-Null
}

Start-Service -Name meshcore-api
Start-Service -Name meshcore-web

if ($newPassword) {
    # Each service encrypts its copy on start; wait for both, so nothing stays unencrypted.
    $until = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $until -and -not ((& $isEncrypted (Get-SettingValue $apiSettings "Website" "Password")) -and (& $isEncrypted (Get-SettingValue $webSettings "Api" "Password")))) {
        Start-Sleep -Milliseconds 500
    }
    foreach ($check in @(@{ F = $apiSettings; S = "Website"; N = "meshcore-api" }, @{ F = $webSettings; S = "Api"; N = "meshcore-web" })) {
        if (-not (& $isEncrypted (Get-SettingValue $check.F $check.S "Password"))) {
            throw "$($check.N) didn't encrypt the website password in $($check.F) within 60 seconds. Its log ($(Split-Path $check.F -Parent)\data\logs) says why. Run this script again to retry."
        }
    }
    Write-Host "The website password is set up: each service encrypted it with its own keys. It isn't shown anywhere."
}

$what = if ($update) { "Updated" } else { "Installed" }
Write-Host "$what in $InstallFolder. meshcore-api and meshcore-web run now and start with Windows."
Write-Host "  Website: http://localhost:5080 (from a phone: https://<this computer>:5443)"
Write-Host "  Radio: $apiSettings (MeshCore:Connection), then: Restart-Service meshcore-api"
Write-Host "  Logs: $InstallFolder\api\data\logs and $InstallFolder\web\data\logs"
