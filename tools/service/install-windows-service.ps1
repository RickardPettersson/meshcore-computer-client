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

    Another database (docs\DATABASE.md): -MigrateDatabase MySql -DatabaseConnection "..." stops the API, copies its data
    to that database and checks it row by row (MeshCore.Api migrate-database), points the API at it and starts it again.
    The database password is asked for (hidden) and written for the service to encrypt with its own keys on its start,
    as the website password. -MigrateDatabase Sqlite goes back. The old database is never changed.

    Running the programs as console apps (start-platform.ps1) stays fully supported; don't run both at once.
    See docs\install-windows.md.

    Upgrading from 1.x (docs\UPGRADE-1X.md): when the 1.x service (MeshCoreComputerClient) is installed, this stops it,
    brings its data over (messages, contacts, users, battery history, the certificate authority phones trust, the
    radio setting) and removes it. The 1.x folder is left as it was. A 1.x you started yourself: -Import1x <its folder>.

    Two computers (docs\SETUP.md, "Two computers"): -Only api on the computer with the radio, -Only web on the other.
    -Only api makes the API's website endpoint HTTPS on the network (port 5082, opened for -WebsiteAddress only) and
    shows the website password once, with the API's certificate thumbprint. -Only web asks for that password and takes
    the API's address and thumbprint.

    A radio bridge (docs\BRIDGE-PLAN.md): the radio stays by a third program, MeshCore.Bridge, on the computer next to
    it, and the API takes it from there. -BridgeAddress on the API's computer turns on its bridge endpoint (HTTPS on port
    5083, opened for that address only), takes the radio through the bridge, and shows a bridge password once, with the
    API's certificate thumbprint. -Only bridge on the radio's computer installs the meshcore-bridge service, asks for that
    password and takes the API's address and thumbprint.

    A bridge for an API in a Kubernetes cluster (docs\KUBERNETES.md): -Only bridge -ApiUrl wss://<host name>/bridge/v1/link
    without a thumbprint. The cluster's certificate is then trusted as a browser trusts it (a public authority such as
    Let's Encrypt, and the host name); -ApiCertificateAuthority <PEM file> for a cluster with an authority of its own.

.EXAMPLE
    .\service\install-windows-service.ps1                            # install, or update from a newer release folder
.EXAMPLE
    .\service\install-windows-service.ps1 -Radio 192.168.1.212:5000  # also set the radio (COM11 for USB, or simulator)
.EXAMPLE
    .\service\install-windows-service.ps1 -NewWebsitePassword        # a new website password for both services
.EXAMPLE
    .\service\install-windows-service.ps1 -Import1x C:\MeshCore      # bring over a 1.x you ran yourself (close it first)
.EXAMPLE
    .\service\install-windows-service.ps1 -Only api -WebsiteAddress 192.168.1.30   # two computers: the one with the radio
.EXAMPLE
    .\service\install-windows-service.ps1 -Only web -ApiUrl https://192.168.1.20:5082 -ApiThumbprint 3F9A...   # the other
.EXAMPLE
    .\service\install-windows-service.ps1 -BridgeAddress 192.168.1.40   # the radio through a bridge on that computer
.EXAMPLE
    .\service\install-windows-service.ps1 -Only bridge -ApiUrl wss://192.168.1.20:5083 -ApiThumbprint 3F9A... -Radio COM11   # the bridge
.EXAMPLE
    .\service\install-windows-service.ps1 -Only bridge -ApiUrl wss://meshcore.example.com/bridge/v1/link -Radio 192.168.1.212:5000   # to a cluster
.EXAMPLE
    .\service\install-windows-service.ps1 -MigrateDatabase MySql -DatabaseConnection "Server=db;Database=meshcore;User=meshcore"   # to MySQL
.EXAMPLE
    .\service\install-windows-service.ps1 -MigrateDatabase Sqlite -ReplaceDatabase   # back to SQLite (meshcore.db in the data folder)
.EXAMPLE
    .\service\install-windows-service.ps1 -Uninstall                 # remove the services; settings and data stay
#>
[CmdletBinding()]
param(
    [string] $InstallFolder = (Join-Path $env:ProgramFiles "MeshCore Computer Client"),
    # The radio: MeshCore:Connection in the API's settings, e.g. 192.168.1.212:5000, COM11 or simulator. With
    # -Only bridge: the bridge's radio (Bridge:Radio:Connection; also auto, for a USB radio found by itself).
    [string] $Radio,
    [switch] $NewWebsitePassword,
    # Don't open the website's ports in Windows Firewall.
    [switch] $NoFirewall,
    # A 1.x folder to bring the data over from (the one with MeshCore.Host.exe, or its data folder). A 1.x service is
    # found by itself.
    [string] $Import1x,
    # Two computers: install only one of the programs here, "api" (with the radio), "web" (the website) or "bridge" (the
    # radio bridge, next to the radio, for an API on another computer).
    [ValidateSet("api", "web", "bridge")] [string] $Only,
    # -Only api: the website computer's address. Port 5082 is opened in Windows Firewall for that address alone.
    [string] $WebsiteAddress,
    # -Only web and -Only bridge: the API's address and its certificate thumbprint, as the API computer's installer
    # showed them (https://<it>:5082 for the website, wss://<it>:5083 for the bridge).
    [string] $ApiUrl,
    [string] $ApiThumbprint,
    # -Only bridge, for an API in a cluster whose certificates come from an authority of its own: that authority's
    # certificate (a PEM file). It's copied next to the bridge. Not with -ApiThumbprint.
    [string] $ApiCertificateAuthority,
    # -Only web: the website password the API computer's installer showed. Asked for (hidden) when not given.
    [securestring] $WebsitePassword,
    # The API's computer: the radio bridge's address. Turns the bridge endpoint on (HTTPS, port 5083, opened in Windows
    # Firewall for that address alone) and takes the radio through the bridge.
    [string] $BridgeAddress,
    # With -BridgeAddress (or a bridge endpoint already on): a new bridge password, shown once.
    [switch] $NewBridgePassword,
    # -Only bridge: the bridge password the API computer's installer showed. Asked for (hidden) when not given.
    [securestring] $BridgePassword,
    # The API's data to another database (docs\DATABASE.md): Sqlite or MySql. The copy is checked row by row; then the
    # API uses it. With -DatabaseConnection (for MySQL: "Server=<host>;Database=meshcore;User=meshcore", no password).
    [ValidateSet("Sqlite", "MySql")] [string] $MigrateDatabase,
    [string] $DatabaseConnection,
    # The new MySQL database's password. Asked for (hidden) when not given.
    [securestring] $DatabasePassword,
    # The password of the MySQL database the API uses now, when moving away from MySQL. Asked for (hidden) when not given.
    [securestring] $CurrentDatabasePassword,
    # The target database isn't empty: replace it (SQLite: the old file is kept, renamed; MySQL: the database is dropped).
    [switch] $ReplaceDatabase,
    [switch] $Uninstall
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$services = @(
    @{ Name = "meshcore-api"; Part = "api"; Exe = "MeshCore.Api.exe"; Display = "MeshCore API"; Key = "Website";
       Description = "MeshCore: the companion radio connection, its data and the REST API (this computer only)." },
    @{ Name = "meshcore-web"; Part = "web"; Exe = "MeshCore.Web.exe"; Display = "MeshCore website"; Key = "Api";
       Description = "MeshCore: the website for browsers and phones, through meshcore-api." },
    @{ Name = "meshcore-bridge"; Part = "bridge"; Exe = "MeshCore.Bridge.exe"; Display = "MeshCore radio bridge"; Key = "Api";
       Description = "MeshCore: holds the radio and passes it to meshcore-api on another computer (it only dials out)." }
)
$firewallGroup = "MeshCore website"
$apiFirewallGroup = "MeshCore API"
$bridgeFirewallGroup = "MeshCore bridge"

function Stop-MeshCoreServices([object[]] $which = $services) {
    foreach ($s in @($services[1], $services[2], $services[0]) | Where-Object { $_.Name -in @($which | ForEach-Object { $_.Name }) }) { # the website first, the API last
        $service = Get-Service -Name $s.Name -ErrorAction SilentlyContinue
        if ($service -and $service.Status -ne "Stopped") {
            Stop-Service -Name $s.Name -Force
            $service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
        }
        # "Stopped" can come a moment before the process has exited and let go of its files: wait for that too, or
        # replacing the program fails with "access denied".
        $exe = Join-Path $InstallFolder "$($s.Part)\$($s.Exe)"
        $until = (Get-Date).AddSeconds(30)
        while ((Get-Date) -lt $until -and (Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($s.Exe)) -ErrorAction SilentlyContinue |
                Where-Object { $_.Path -and $_.Path -eq $exe })) {
            Start-Sleep -Milliseconds 250
        }
    }
}

# ---- Settings files ---------------------------------------------------------------------------------------------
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
    $inSection = if ($section) { "`"$section`"\s*:\s*\{[^{}]*?" } else { "" }
    $match = [regex]::Match($text, "(?s)$inSection`"$name`"\s*:\s*(null|`"((?:[^`"\\]|\\.)*)`")")
    if ($match.Success -and $match.Groups[2].Success) { return $match.Groups[2].Value }
    return $null
}

# Like Set-SettingValue, but adds "<name>": value at the start of the section when it isn't there yet.
function Set-OrAddSettingValue([string] $file, [string] $section, [string] $name, [string] $value) {
    if ([regex]::IsMatch([IO.File]::ReadAllText($file), "(?s)`"$section`"\s*:\s*\{[^{}]*?`"$name`"\s*:")) {
        Set-SettingValue $file $section $name $value
        return
    }
    $text = [IO.File]::ReadAllText($file)
    $regex = [regex]::new("(`"$section`"\s*:\s*\{)")
    if (-not $regex.IsMatch($text)) { throw "Can't find the $section section in $file. Set $section`:$name by hand." }
    $literal = ConvertTo-Json $value
    $text = $regex.Replace($text, { param($m) $m.Groups[1].Value + "`n      `"$name`": $literal," }, 1)
    [IO.File]::WriteAllText($file, $text, (New-Object System.Text.UTF8Encoding $false))
}

if ($Uninstall) {
    Stop-MeshCoreServices
    foreach ($s in $services) {
        if (Get-Service -Name $s.Name -ErrorAction SilentlyContinue) {
            sc.exe delete $s.Name | Out-Null
            Write-Host "Removed the $($s.Name) service."
        }
    }
    Get-NetFirewallRule -Group $firewallGroup, $apiFirewallGroup, $bridgeFirewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Write-Host "Firewall rules removed. The programs, settings and data are still in $InstallFolder (delete it yourself if you want)."
    return
}

# ---- Another database (Phase 12) ----------------------------------------------------------------------------------
# The copy runs here, as Administrator. The password of the database in use is the service's, encrypted with keys only
# the service can read: it's asked for instead, and the copy is told where the data is (--from). The new password is
# written plain, readable by Administrators, SYSTEM and the service only, and the service encrypts it on its start.
if ($MigrateDatabase) {
    $apiFolder = Join-Path $InstallFolder "api"
    $apiExe = Join-Path $apiFolder "MeshCore.Api.exe"
    $apiFile = Join-Path $apiFolder "appsettings.json"
    if (-not (Test-Path $apiExe)) { throw "The API isn't installed in $InstallFolder (api\MeshCore.Api.exe). Install it first, or give -InstallFolder." }
    if ($MigrateDatabase -eq "MySql" -and -not $DatabaseConnection) {
        throw '-MigrateDatabase MySql needs -DatabaseConnection "Server=<host>;Database=meshcore;User=meshcore" (without the password: it is asked for).'
    }
    $unescape = { param($v) if ($v) { ConvertFrom-Json "`"$v`"" } else { $null } } # a JSON string's content, as the program reads it
    $fromProvider = & $unescape (Get-SettingValue $apiFile "Database" "Provider")
    if (-not $fromProvider) { $fromProvider = "Sqlite" }
    $fromConnection = & $unescape (Get-SettingValue $apiFile "Database" "ConnectionString")
    if (-not $fromConnection -and $fromProvider -eq "Sqlite") { $fromConnection = & $unescape (Get-SettingValue $apiFile "ConnectionStrings" "Mesh") }

    $copyArgs = @("migrate-database", "--from", $fromProvider)
    if ($fromConnection) { $copyArgs += @("--from-connection", $fromConnection) }
    $copyArgs += @("--to", $MigrateDatabase)
    if ($DatabaseConnection) { $copyArgs += @("--connection", $DatabaseConnection) }
    if ($ReplaceDatabase) { $copyArgs += @("--force", "--force") }
    $plain = { param($secure) [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)) }
    $lines = @() # the passwords, on the copy's standard input: never on a command line
    $newPassword = $null
    if ($MigrateDatabase -eq "MySql") {
        if (-not $DatabasePassword) { $DatabasePassword = Read-Host "Password of the MySQL user in -DatabaseConnection" -AsSecureString }
        $newPassword = & $plain $DatabasePassword
        $copyArgs += "--password-stdin"
        $lines += $newPassword
    }
    if ($fromProvider -eq "MySql") {
        if (-not $CurrentDatabasePassword) { $CurrentDatabasePassword = Read-Host "Password of the MySQL database the API uses now" -AsSecureString }
        $copyArgs += "--from-password-stdin"
        $lines += (& $plain $CurrentDatabasePassword)
    }

    $wasRunning = @($services | Where-Object { $service = Get-Service -Name $_.Name -ErrorAction SilentlyContinue; $service -and $service.Status -eq "Running" })
    Stop-MeshCoreServices # the website too: it depends on the API
    Push-Location $apiFolder
    try {
        if ($lines) {
            $saved = $OutputEncoding
            $OutputEncoding = New-Object System.Text.UTF8Encoding $false
            try { $lines | & $apiExe @copyArgs } finally { $OutputEncoding = $saved }
        } else {
            & $apiExe @copyArgs
        }
        $copyExit = $LASTEXITCODE
    } finally {
        Pop-Location
        $lines = $null
    }
    if ($copyExit -eq 0) {
        icacls $apiFile /inheritance:r /grant:r "*S-1-5-32-544:F" "*S-1-5-18:F" "NT SERVICE\meshcore-api:M" | Out-Null
        if (-not [regex]::IsMatch([IO.File]::ReadAllText($apiFile), '"Database"\s*:\s*\{')) {
            $text = [IO.File]::ReadAllText($apiFile)
            $text = ([regex]'^\s*\{').Replace($text, "{`n  `"Database`": { `"Provider`": `"Sqlite`", `"ConnectionString`": `"`", `"Password`": `"`" },", 1)
            [IO.File]::WriteAllText($apiFile, $text, (New-Object System.Text.UTF8Encoding $false))
        }
        Set-OrAddSettingValue $apiFile "Database" "Provider" $MigrateDatabase
        Set-OrAddSettingValue $apiFile "Database" "ConnectionString" "$DatabaseConnection" # empty: SQLite's meshcore.db in the data folder
        Set-OrAddSettingValue $apiFile "Database" "Password" "$newPassword"
        if (Get-SettingValue $apiFile "ConnectionStrings" "Mesh") { Set-SettingValue $apiFile "ConnectionStrings" "Mesh" "" } # the old setting
        Write-Host "The API now uses that database."
    }
    $newPassword = $null
    foreach ($s in $services | Where-Object { $_.Name -in @($wasRunning | ForEach-Object { $_.Name }) }) { Start-Service -Name $s.Name }
    if ($copyExit -ne 0) { throw "The copy didn't finish (exit $copyExit): the API keeps its database. See docs\DATABASE.md." }
    if ($MigrateDatabase -eq "MySql" -and ($wasRunning | Where-Object { $_.Part -eq "api" })) {
        $until = (Get-Date).AddSeconds(60)
        while ((Get-Date) -lt $until -and -not "$(Get-SettingValue $apiFile "Database" "Password")".StartsWith("enc:v1:")) { Start-Sleep -Milliseconds 500 }
        if (-not "$(Get-SettingValue $apiFile "Database" "Password")".StartsWith("enc:v1:")) {
            throw "meshcore-api didn't encrypt the database password in $apiFile within 60 seconds. Its log ($apiFolder\data\logs) says why."
        }
        Write-Host "The service encrypted the database password with its own keys."
    } elseif ($MigrateDatabase -eq "MySql") {
        Write-Warning "meshcore-api isn't running: the database password is unencrypted in $apiFile until it starts (Start-Service meshcore-api)."
    }
    return
}

# ---- What to install --------------------------------------------------------------------------------------------
# The API and the website, or with -Only just one program (two computers, or the radio bridge).
$installed = @(if ($Only) { $services | Where-Object { $_.Part -eq $Only } } else { $services | Where-Object { $_.Part -ne "bridge" } }) # always a list
$installs = { param($part) [bool]($installed | Where-Object { $_.Part -eq $part }) }
if (-not $Only -and ($WebsiteAddress -or $ApiUrl -or $ApiThumbprint -or $WebsitePassword -or $BridgePassword)) {
    throw "-WebsiteAddress, -ApiUrl, -ApiThumbprint, -WebsitePassword and -BridgePassword are for two computers: use them with -Only api, -Only web or -Only bridge."
}
if ($ApiCertificateAuthority -and $Only -ne "bridge") { throw "-ApiCertificateAuthority is for the radio bridge: use it with -Only bridge." }
if ($ApiCertificateAuthority -and $ApiThumbprint) {
    throw "Give -ApiThumbprint (the API's own certificate) or -ApiCertificateAuthority (a cluster's own authority), not both."
}
if ($Only -eq "bridge" -and ($WebsiteAddress -or $WebsitePassword -or $NewWebsitePassword -or $BridgeAddress -or $NewBridgePassword -or $Import1x)) {
    throw "-Only bridge installs the radio bridge alone: it takes -ApiUrl, -ApiThumbprint (or -ApiCertificateAuthority), -BridgePassword and -Radio."
}
if ($Only -eq "web" -and ($BridgeAddress -or $NewBridgePassword -or $BridgePassword)) {
    throw "The bridge options are for the API's computer (-BridgeAddress, -NewBridgePassword) and the bridge's (-Only bridge)."
}
if ($Only -ne "bridge" -and $BridgeAddress -and $Radio) {
    throw "With -BridgeAddress the radio is set on the bridge's computer (-Only bridge -Radio ...), not here."
}
$source = Split-Path $PSScriptRoot -Parent
foreach ($s in $installed) {
    if (-not (Test-Path (Join-Path $source "$($s.Part)\$($s.Exe)"))) {
        throw "$($s.Part)\$($s.Exe) not found in $source. Run this script from the unpacked release folder (service\install-windows-service.ps1)."
    }
}
$legacyService = Get-CimInstance Win32_Service -Filter "Name='MeshCoreComputerClient'"
if ($Import1x -and -not (Test-Path $Import1x)) { throw "-Import1x: $Import1x doesn't exist." }
$sameFolder = (Resolve-Path $source).Path.TrimEnd('\') -eq [IO.Path]::GetFullPath($InstallFolder).TrimEnd('\')

# ---- Copy (an update keeps settings and data) -------------------------------------------------------------------
$update = [bool](Get-Service -Name $installed[0].Name -ErrorAction SilentlyContinue)
Stop-MeshCoreServices $installed # with -Only, the other program (if it runs here) keeps running
New-Item -ItemType Directory -Force -Path $InstallFolder | Out-Null
if (-not $sameFolder) {
    foreach ($s in $installed) {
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
    foreach ($item in Get-ChildItem $source -Force | Where-Object { $_.Name -notin "api", "web", "bridge" }) {
        $target = Join-Path $InstallFolder $item.Name
        if (Test-Path $target) { Remove-Item $target -Recurse -Force }
        Copy-Item $item.FullName $target -Recurse
    }
}

# ---- MeshCore 1.x (S-21) ------------------------------------------------------------------------------------------
# The 1.x service, or the folder given with -Import1x: where its data is, and which account can read its keys.
$legacy = $null
if ($legacyService -or $Import1x) {
    if ($legacyService) {
        $legacyExe = if ($legacyService.PathName -match '^"([^"]+)"') { $Matches[1] } else { ($legacyService.PathName -split ' ')[0] }
        $legacyFolder = Split-Path $legacyExe -Parent
    } else {
        $given = (Resolve-Path $Import1x).Path.TrimEnd('\')
        $legacyFolder = if (Test-Path (Join-Path $given "meshcore.db")) { Split-Path $given -Parent } else { $given }
    }
    $legacySettings = Join-Path $legacyFolder "appsettings.json"
    $legacyData = Join-Path $legacyFolder "data"
    if (Test-Path $legacySettings) {
        $configured = Get-SettingValue $legacySettings "MeshCore" "DataDirectory"
        if ($configured) { $legacyData = [IO.Path]::GetFullPath([IO.Path]::Combine($legacyFolder, $configured.Replace('\\', '\'))) }
    }
    if ($Import1x -and (Test-Path (Join-Path $Import1x "meshcore.db"))) { $legacyData = (Resolve-Path $Import1x).Path }
    $legacy = @{ Folder = $legacyFolder; Data = $legacyData; Settings = $legacySettings; Account = $(if ($legacyService) { $legacyService.StartName } else { $null }) }
    if ($legacyService) {
        Write-Host "Found MeshCore 1.x as the MeshCoreComputerClient service ($legacyFolder): stopping it."
        if ($legacyService.State -ne "Stopped") {
            Stop-Service -Name MeshCoreComputerClient -Force
            (Get-Service MeshCoreComputerClient).WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
        }
    } elseif (Get-Process -Name MeshCore.Host -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($legacyFolder, [StringComparison]::OrdinalIgnoreCase) }) {
        throw "MeshCore 1.x is running from $legacyFolder. Close it (Ctrl+C in its window), then run this again."
    }
}

# Like Set-OrAddSettingValue one level down: "<parent>": { "<section>": { "<name>": value } }, adding the section when
# it isn't there yet (an older settings file, kept on update).
function Set-NestedSettingValue([string] $file, [string] $parent, [string] $section, [string] $name, [string] $value) {
    if ([regex]::IsMatch([IO.File]::ReadAllText($file), "(?s)`"$section`"\s*:\s*\{[^{}]*?`"$name`"\s*:")) {
        Set-SettingValue $file $section $name $value
        return
    }
    $text = [IO.File]::ReadAllText($file)
    $regex = [regex]::new("(`"$parent`"\s*:\s*\{)")
    if (-not $regex.IsMatch($text)) { throw "Can't find the $parent section in $file. Set $parent`:$section`:$name by hand." }
    $literal = ConvertTo-Json $value
    $text = $regex.Replace($text, { param($m) $m.Groups[1].Value + "`n      `"$section`": { `"$name`": $literal }," }, 1)
    [IO.File]::WriteAllText($file, $text, (New-Object System.Text.UTF8Encoding $false))
}

$bridgeFile = Join-Path $InstallFolder "bridge\appsettings.json"
if ($Radio) {
    if ($Only -eq "bridge") { Set-SettingValue $bridgeFile "Radio" "Connection" $Radio }
    else { Set-SettingValue (Join-Path $InstallFolder "api\appsettings.json") "MeshCore" "Connection" $Radio }
    Write-Host "Radio: $Radio"
}

# ---- Services and what each account may write -----------------------------------------------------------------
foreach ($s in $installed) {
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
if (-not $Only) {
    sc.exe config meshcore-web depend= meshcore-api | Out-Null # the website starts after the API
}

# ---- Two computers: the link between them -------------------------------------------------------------------------
if ($Only -eq "api") {
    # Over the network the website's endpoint must be HTTPS (the API refuses plain HTTP there). It then uses its own
    # certificate, which the website pins by its thumbprint.
    $apiFile = Join-Path $InstallFolder "api\appsettings.json"
    if ("$(Get-SettingValue $apiFile "Internal" "Url")" -notlike "https://*") {
        Set-SettingValue $apiFile "Internal" "Url" "https://0.0.0.0:5082"
        Write-Host "The website's endpoint (Kestrel:Endpoints:Internal:Url) is now https://0.0.0.0:5082."
    }
}
if ($Only -eq "web") {
    $webFile = Join-Path $InstallFolder "web\appsettings.json"
    $configured = Get-SettingValue $webFile "Web" "ApiBaseUrl"
    if (-not $ApiUrl -and (-not $configured -or $configured -like "http://127.0.0.1:*")) {
        throw "-Only web needs the API's address: -ApiUrl https://<the API computer>:5082 (and -ApiThumbprint, both shown by the API computer's installer)."
    }
    if ($ApiUrl) {
        if ($ApiUrl -notlike "https://*") { throw "-ApiUrl must start with https:// (the website password crosses the network)." }
        if (-not $ApiThumbprint) { throw "-ApiUrl needs -ApiThumbprint too: the API computer's installer showed it." }
        Set-SettingValue $webFile "Web" "ApiBaseUrl" $ApiUrl
    }
    if ($ApiThumbprint) { Set-OrAddSettingValue $webFile "Api" "CertificateThumbprint" ($ApiThumbprint -replace '[:\s]', '').ToUpperInvariant() }
}

# ---- The radio bridge: the API's side and the bridge's ------------------------------------------------------------
$apiFile = Join-Path $InstallFolder "api\appsettings.json"
if ((& $installs "api") -and $BridgeAddress) {
    # The radio through the bridge, whose endpoint is HTTPS on the network (the API refuses plain HTTP there), with the
    # API's own certificate, which the bridge pins by its thumbprint.
    Set-SettingValue $apiFile "MeshCore" "Connection" "bridge"
    if ("$(Get-SettingValue $apiFile "Bridge" "Url")" -notlike "https://*") {
        Set-NestedSettingValue $apiFile "Endpoints" "Bridge" "Url" "https://0.0.0.0:5083"
        Write-Host "The bridge endpoint (Kestrel:Endpoints:Bridge:Url) is now https://0.0.0.0:5083, and the radio comes through the bridge."
    }
}
$bridgeEndpoint = (& $installs "api") -and "$(Get-SettingValue $apiFile "Bridge" "Url")" -like "http*"
if ($NewBridgePassword -and -not $bridgeEndpoint) { throw "-NewBridgePassword: this API has no bridge endpoint yet. Give -BridgeAddress <the bridge's IP address>." }
$bridgeMoved = $false
if ($Only -eq "bridge") {
    $configured = Get-SettingValue $bridgeFile "" "ApiUrl"
    if (-not $ApiUrl -and (-not $configured -or $configured -like "ws://127.0.0.1:*")) {
        throw "-Only bridge needs the API's address: -ApiUrl wss://<the API computer>:5083 (and -ApiThumbprint, both shown by the API computer's installer), or for an API in a cluster -ApiUrl wss://<host name>/bridge/v1/link."
    }
    # A new address is most likely another API, with another bridge password: asked for again below.
    $bridgeMoved = $ApiUrl -and $configured -and $configured -ne $ApiUrl
    $authorityFile = $null
    if ($ApiCertificateAuthority) {
        if (-not (Test-Path $ApiCertificateAuthority -PathType Leaf)) { throw "-ApiCertificateAuthority: $ApiCertificateAuthority doesn't exist." }
        $pem = [IO.File]::ReadAllText((Resolve-Path $ApiCertificateAuthority).Path)
        $blocks = [regex]::Matches($pem, '-----BEGIN CERTIFICATE-----([A-Za-z0-9+/=\s]+)-----END CERTIFICATE-----')
        if ($blocks.Count -eq 0) { throw "-ApiCertificateAuthority: $ApiCertificateAuthority has no PEM certificates (-----BEGIN CERTIFICATE-----)." }
        foreach ($block in $blocks) {
            try { $null = New-Object Security.Cryptography.X509Certificates.X509Certificate2 (, [Convert]::FromBase64String(($block.Groups[1].Value -replace '\s', ''))) }
            catch { throw "-ApiCertificateAuthority: $ApiCertificateAuthority has a certificate that can't be read ($($_.Exception.Message))." }
        }
        $authorityFile = $pem
    }
    if ($ApiUrl) {
        if ($ApiUrl -notmatch '^(wss|https)://') { throw "-ApiUrl must start with wss:// (the bridge password crosses the network)." }
        $hostType = "$(([Uri] $ApiUrl).HostNameType)"
        if (-not $ApiThumbprint -and -not $ApiCertificateAuthority -and $hostType -in "IPv4", "IPv6") {
            # An address, so the API's own certificate (a public one is for a name): it's pinned.
            throw "-ApiUrl needs -ApiThumbprint too: the API computer's installer showed it. (An API in a cluster: its host name, wss://<host name>/bridge/v1/link, without a thumbprint.)"
        }
        Set-SettingValue $bridgeFile "" "ApiUrl" $ApiUrl
    }
    # One way to check the API's certificate; the others are cleared (the bridge refuses a thumbprint and an authority together).
    if ($ApiThumbprint -or $ApiCertificateAuthority -or $ApiUrl) {
        $pin = if ($ApiThumbprint) { ($ApiThumbprint -replace '[:\s]', '').ToUpperInvariant() } else { "" }
        $authorityPath = ""
        if ($authorityFile) {
            $authorityPath = Join-Path $InstallFolder "bridge\api-authority.pem" # kept on update: only the release's own files are replaced
            [IO.File]::WriteAllText($authorityPath, $authorityFile, (New-Object System.Text.UTF8Encoding $false))
        }
        Set-OrAddSettingValue $bridgeFile "Api" "CertificateThumbprint" $pin
        Set-OrAddSettingValue $bridgeFile "Api" "CertificateAuthority" $authorityPath
        if (-not $pin -and -not $authorityPath) {
            Write-Host "The API's certificate is trusted as a browser trusts it: from an authority this computer trusts, for $(([Uri] (Get-SettingValue $bridgeFile '' 'ApiUrl')).Host)."
        }
    }
}

# ---- 1.x data -----------------------------------------------------------------------------------------------------
# MeshCore.Api import-1x copies the database and users, and hands the certificate authority to the website. Its password
# is protected with the 1.x keys, which only the account that ran 1.x can read: for a 1.x service (LocalService) the
# import runs as that account, once, as a scheduled task, into a folder only it and Administrators can use.
if ($legacy -and $Only -ne "web") {
    $apiData = Join-Path $InstallFolder "api\data"
    $webData = Join-Path $InstallFolder "web\data"
    if (Test-Path (Join-Path $apiData "meshcore.db")) {
        Write-Host "The API already has data: the 1.x data isn't imported again."
    } elseif (-not (Test-Path (Join-Path $legacy.Data "meshcore.db"))) {
        throw "No 1.x data in $($legacy.Data) (no meshcore.db). Give its data folder with -Import1x."
    } else {
        $apiExe = Join-Path $InstallFolder "api\MeshCore.Api.exe"
        $serviceAccounts = @{ "NT AUTHORITY\LocalService" = "NT AUTHORITY\LOCALSERVICE"; "NT AUTHORITY\NetworkService" = "NT AUTHORITY\NETWORKSERVICE"
                              "LocalSystem" = "NT AUTHORITY\SYSTEM"; "NT AUTHORITY\SYSTEM" = "NT AUTHORITY\SYSTEM" }
        $runAs = if ($legacy.Account) { $serviceAccounts[$legacy.Account] } else { $null }
        if ($runAs) {
            $stage = Join-Path $env:windir "Temp\meshcore-1x-import-$([guid]::NewGuid().ToString('n'))"
            New-Item -ItemType Directory -Path $stage | Out-Null
            icacls $stage /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "${runAs}:(OI)(CI)M" | Out-Null
            $log = Join-Path $stage "import.log"
            $command = "`"$apiExe`" import-1x --from `"$($legacy.Data)`" --api-data `"$stage\api`" --web-data `"$stage\web`" --no-settings > `"$log`" 2>&1"
            $taskName = "MeshCore 1.x import $([guid]::NewGuid().ToString('n'))"
            $action = New-ScheduledTaskAction -Execute "$env:windir\System32\cmd.exe" -Argument "/s /c `"$command`""
            $principal = New-ScheduledTaskPrincipal -UserId $runAs -LogonType ServiceAccount
            Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal | Out-Null
            try {
                Start-ScheduledTask -TaskName $taskName
                $until = (Get-Date).AddMinutes(5)
                do {
                    Start-Sleep -Seconds 1
                    $info = Get-ScheduledTaskInfo -TaskName $taskName
                    # Not done while it's queued or running, or has no result yet: 267009 running, 267011 not run yet,
                    # 267045 queued (SCHED_S_TASK_*).
                    $state = (Get-ScheduledTask -TaskName $taskName).State
                } while ((Get-Date) -lt $until -and ($state -in "Running", "Queued" -or $info.LastTaskResult -in 267009, 267011, 267045))
                $importExit = $info.LastTaskResult
                if ($importExit -in 267009, 267011, 267045) { throw "The 1.x import didn't finish within 5 minutes." }
            } finally {
                Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
            }
            if (Test-Path $log) { Get-Content $log | Out-Host }
            if ($importExit -in 0, 5) {
                foreach ($part in @(@{ From = "$stage\api"; To = $apiData }, @{ From = "$stage\web"; To = $webData })) {
                    if (Test-Path $part.From) {
                        New-Item -ItemType Directory -Force -Path $part.To | Out-Null
                        Copy-Item (Join-Path $part.From "*") $part.To -Recurse -Force # takes the folder's permissions
                    }
                }
            }
            Remove-Item $stage -Recurse -Force
        } else {
            # A 1.x you ran yourself (or under your own account): you can read its keys, so it runs here.
            & $apiExe import-1x --from $legacy.Data --api-data $apiData --web-data $webData --no-settings | Out-Host
            $importExit = $LASTEXITCODE
        }
        if ($importExit -notin 0, 5) {
            $restart = if ($legacyService) { " To go back: Start-Service MeshCoreComputerClient." } else { "" }
            throw "Importing the 1.x data didn't work (exit $importExit); the 1.x data is unchanged.$restart See docs\UPGRADE-1X.md."
        }
        if ($importExit -eq 5) {
            Write-Warning "The 1.x certificate authority couldn't be brought over: phones need the new certificate once (http://<this computer>:5080/Account/Certificate)."
        }
        if (-not $Radio -and (Test-Path $legacy.Settings)) {
            $legacyRadio = Get-SettingValue $legacy.Settings "MeshCore" "Connection"
            if ($legacyRadio) {
                Set-SettingValue (Join-Path $InstallFolder "api\appsettings.json") "MeshCore" "Connection" $legacyRadio
                Write-Host "Radio from 1.x: $legacyRadio"
            }
        }
    }
    if ($legacyService) {
        sc.exe delete MeshCoreComputerClient | Out-Null
        Get-NetFirewallRule -DisplayName "MeshCore Computer Client (*)" -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        Write-Host "Removed the 1.x service and its firewall rules. Its folder, $($legacy.Folder), is left as it was: delete it once 2.0 works."
    }
}

# ---- The website password -----------------------------------------------------------------------------------------
$apiSettings = Join-Path $InstallFolder "api\appsettings.json"
$webSettings = Join-Path $InstallFolder "web\appsettings.json"
$isEncrypted = { param($v) $v -and $v.StartsWith("enc:v1:") }
$passwordChecks = @(@{ F = $apiSettings; S = "Website"; N = "meshcore-api"; Part = "api" }, @{ F = $webSettings; S = "Api"; N = "meshcore-web"; Part = "web" }) |
    Where-Object { & $installs $_.Part }
$hasPassword = -not ($passwordChecks | Where-Object { -not (& $isEncrypted (Get-SettingValue $_.F $_.S "Password")) })
$newPassword = $NewWebsitePassword -or -not $hasPassword -or ($Only -eq "web" -and $WebsitePassword)
$shownPassword = $null
if ($newPassword) {
    if ($Only -eq "web") {
        # The password the API computer's installer showed, typed or pasted here (hidden).
        if (-not $WebsitePassword) { $WebsitePassword = Read-Host "Website password (from the API computer's installer)" -AsSecureString }
        $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($WebsitePassword))
        if ($password.Trim().Length -lt 32) { throw "That isn't the website password: it has 43 characters. Copy it again from the API computer." }
        $password = $password.Trim()
    } else {
        # 256 random bits, as MeshCore.Api website-password makes them (43 URL-safe characters).
        $bytes = New-Object byte[] 32
        [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        $password = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        if ($Only -eq "api") { $shownPassword = $password } # shown once at the end, for the website computer
    }
    foreach ($s in $installed) {
        $file = Join-Path $InstallFolder "$($s.Part)\appsettings.json"
        # Until the service has encrypted it: Administrators, SYSTEM and that service only.
        icacls $file /inheritance:r /grant:r "*S-1-5-32-544:F" "*S-1-5-18:F" "NT SERVICE\$($s.Name):M" | Out-Null
        $section = if ($s.Part -eq "api") { "Website" } else { "Api" }
        Set-SettingValue $file $section "Password" $password
    }
    $password = $null
}

# ---- The bridge password ------------------------------------------------------------------------------------------
# As the website password: written here, encrypted by each service with its own keys on its first start. The API makes it
# and shows it once (for the bridge's computer); the bridge is given it.
$bridgeChecks = @()
$shownBridgePassword = $null
if ($bridgeEndpoint) { $bridgeChecks += @{ F = $apiSettings; S = "Bridge"; N = "meshcore-api"; Part = "api" } }
if ($Only -eq "bridge") { $bridgeChecks += @{ F = $bridgeFile; S = "Api"; N = "meshcore-bridge"; Part = "bridge" } }
$newBridgePassword = $bridgeChecks -and ($NewBridgePassword -or ($Only -eq "bridge" -and ($BridgePassword -or $bridgeMoved)) -or
    ($bridgeChecks | Where-Object { -not (& $isEncrypted (Get-SettingValue $_.F $_.S "Password")) }))
if ($newBridgePassword) {
    if ($Only -eq "bridge") {
        if (-not $BridgePassword) { $BridgePassword = Read-Host "Bridge password (from the API computer's installer)" -AsSecureString }
        $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($BridgePassword)).Trim()
        if ($password.Length -lt 32 -or $password -match '\s') { throw "That isn't the bridge password: it has 43 characters. Copy it again from the API computer." }
    } else {
        $bytes = New-Object byte[] 32
        [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        $password = [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        $shownBridgePassword = $password # shown once at the end, for the bridge's computer
    }
    foreach ($check in $bridgeChecks) {
        icacls $check.F /inheritance:r /grant:r "*S-1-5-32-544:F" "*S-1-5-18:F" "NT SERVICE\$($check.N):M" | Out-Null
        if ($check.Part -eq "api") { Set-NestedSettingValue $check.F "Api" "Bridge" "Password" $password }
        else { Set-SettingValue $check.F "Api" "Password" $password }
    }
    $password = $null
}

# ---- Firewall and start -------------------------------------------------------------------------------------------
if (-not $NoFirewall) {
    if (& $installs "web") {
        Get-NetFirewallRule -Group $firewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        New-NetFirewallRule -DisplayName "MeshCore website (5080, 5443)" -Group $firewallGroup -Direction Inbound -Protocol TCP `
            -LocalPort 5080, 5443 -Profile Private -Action Allow -Program (Join-Path $InstallFolder "web\MeshCore.Web.exe") | Out-Null
    }
    if ($Only -eq "api" -and $WebsiteAddress) {
        # The website's endpoint, for the website computer only.
        Get-NetFirewallRule -Group $apiFirewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        New-NetFirewallRule -DisplayName "MeshCore API for the website at $WebsiteAddress (5082)" -Group $apiFirewallGroup -Direction Inbound `
            -Protocol TCP -LocalPort 5082 -RemoteAddress $WebsiteAddress -Action Allow -Program (Join-Path $InstallFolder "api\MeshCore.Api.exe") | Out-Null
    } elseif ($Only -eq "api" -and -not (Get-NetFirewallRule -Group $apiFirewallGroup -ErrorAction SilentlyContinue)) {
        Write-Warning "Port 5082 isn't open in Windows Firewall, so the website computer can't reach the API yet. Run this again with -WebsiteAddress <its IP address>."
    }
    if ((& $installs "api") -and $BridgeAddress) {
        # The bridge endpoint, for the bridge's computer only. (The bridge itself only dials out: nothing to open there.)
        Get-NetFirewallRule -Group $bridgeFirewallGroup -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        New-NetFirewallRule -DisplayName "MeshCore API for the radio bridge at $BridgeAddress (5083)" -Group $bridgeFirewallGroup -Direction Inbound `
            -Protocol TCP -LocalPort 5083 -RemoteAddress $BridgeAddress -Action Allow -Program (Join-Path $InstallFolder "api\MeshCore.Api.exe") | Out-Null
    }
}

foreach ($s in $installed) { Start-Service -Name $s.Name }

if ($newPassword) {
    # Each service encrypts its copy on start; wait for them, so nothing stays unencrypted.
    $until = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $until -and ($passwordChecks | Where-Object { -not (& $isEncrypted (Get-SettingValue $_.F $_.S "Password")) })) {
        Start-Sleep -Milliseconds 500
    }
    foreach ($check in $passwordChecks) {
        if (-not (& $isEncrypted (Get-SettingValue $check.F $check.S "Password"))) {
            throw "$($check.N) didn't encrypt the website password in $($check.F) within 60 seconds. Its log ($(Split-Path $check.F -Parent)\data\logs) says why. Run this script again to retry."
        }
    }
    if (-not $shownPassword) { Write-Host "The website password is set up: each service encrypted it with its own keys. It isn't shown anywhere." }
}
if ($newBridgePassword) {
    $until = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $until -and ($bridgeChecks | Where-Object { -not (& $isEncrypted (Get-SettingValue $_.F $_.S "Password")) })) {
        Start-Sleep -Milliseconds 500
    }
    foreach ($check in $bridgeChecks) {
        if (-not (& $isEncrypted (Get-SettingValue $check.F $check.S "Password"))) {
            throw "$($check.N) didn't encrypt the bridge password in $($check.F) within 60 seconds. Its log ($(Split-Path $check.F -Parent)\data\logs) says why. Run this script again to retry."
        }
    }
    if (-not $shownBridgePassword) { Write-Host "The bridge password is set up, encrypted with the service's own keys. It isn't shown anywhere." }
}

# The API's certificate thumbprint, from its log (the API made the certificate on start, with its own keys).
function Get-ApiThumbprint {
    $until = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $until) {
        $line = Get-ChildItem (Join-Path $InstallFolder "api\data\logs\meshcore-*.log") -ErrorAction SilentlyContinue | Sort-Object LastWriteTime |
            Select-String -Pattern "SHA-256 thumbprint ([0-9A-Fa-f]{64})" | Select-Object -Last 1
        if ($line) { return $line.Matches[0].Groups[1].Value }
        Start-Sleep -Milliseconds 500
    }
    return $null
}

$what = if ($update) { "Updated" } else { "Installed" }
$names = ($installed | ForEach-Object { $_.Name }) -join " and "
Write-Host "$what in $InstallFolder. $names run$(if ($installed.Count -eq 1) { 's' }) now and start$(if ($installed.Count -eq 1) { 's' }) with Windows."
if (& $installs "web") { Write-Host "  Website: http://localhost:5080 (from a phone: https://<this computer>:5443)" }
if ((& $installs "api") -and $bridgeEndpoint) { Write-Host "  Radio: through the radio bridge (set it on the bridge's computer)" }
elseif (& $installs "api") { Write-Host "  Radio: $apiSettings (MeshCore:Connection), then: Restart-Service meshcore-api" }
if (& $installs "bridge") {
    Write-Host "  Radio: $bridgeFile (Bridge:Radio:Connection), then: Restart-Service meshcore-bridge"
    # Whether it reached the API: its status, once it has tried.
    $bridgeExe = Join-Path $InstallFolder "bridge\MeshCore.Bridge.exe"
    $until = (Get-Date).AddSeconds(30)
    do {
        Start-Sleep -Seconds 1
        $status = & $bridgeExe --status 2>&1 | Out-String
        $linked = $LASTEXITCODE -eq 0
    } while (-not $linked -and (Get-Date) -lt $until)
    $global:LASTEXITCODE = 0
    Write-Host ($status.TrimEnd() -replace '(?m)^', '  ')
    if (-not $linked) { Write-Warning "The bridge isn't linked to the API yet: the status above says why (Last error)." }
}
Write-Host "  Logs: $(($installed | ForEach-Object { "$InstallFolder\$($_.Part)\data\logs" }) -join ' and ')"

if ($Only -eq "api") {
    $thumbprint = Get-ApiThumbprint
    $address = if ($WebsiteAddress) { "<this computer's address, as $WebsiteAddress reaches it>" } else { "<this computer's address>" }
    Write-Host ""
    Write-Host "On the website computer, in an Administrator PowerShell in the unzipped folder, run:"
    Write-Host ""
    Write-Host "    .\service\install-windows-service.ps1 -Only web -ApiUrl https://${address}:5082 -ApiThumbprint $(if ($thumbprint) { $thumbprint } else { '<see the API log>' })"
    Write-Host ""
    if ($shownPassword) {
        Write-Host "It asks for the website password. Type or paste it there (for example in a remote desktop session); don't send it by mail or chat."
        Write-Host "It is shown only now:"
        Write-Host ""
        Write-Host "    $shownPassword"
        Write-Host ""
    } else {
        Write-Host "The website password is unchanged (it isn't shown again). For a new one to give the website: -Only api -NewWebsitePassword."
    }
    Write-Host "(On a Linux or Mac website computer, see docs\SETUP.md, `"Two computers`".)"
}

if ((& $installs "api") -and $bridgeEndpoint -and ($BridgeAddress -or $shownBridgePassword)) {
    $thumbprint = Get-ApiThumbprint
    $address = if ($BridgeAddress) { "<this computer's address, as $BridgeAddress reaches it>" } else { "<this computer's address>" }
    Write-Host ""
    Write-Host "On the radio bridge's computer (next to the radio), in an Administrator PowerShell in the unzipped folder, run:"
    Write-Host ""
    Write-Host "    .\service\install-windows-service.ps1 -Only bridge -ApiUrl wss://${address}:5083 -ApiThumbprint $(if ($thumbprint) { $thumbprint } else { '<see the API log>' }) -Radio <the radio, e.g. COM11>"
    Write-Host ""
    if ($shownBridgePassword) {
        Write-Host "It asks for the bridge password. Type or paste it there; don't send it by mail or chat. It is shown only now:"
        Write-Host ""
        Write-Host "    Bridge password: $shownBridgePassword"
        Write-Host ""
    } else {
        Write-Host "The bridge password is unchanged (it isn't shown again). For a new one: -NewBridgePassword."
    }
    Write-Host "(On a Linux bridge computer: sudo /opt/meshcore-computer-client/configure-services.sh bridge-api-password --api-url wss://${address}:5083 --thumbprint <the thumbprint>)"
}
