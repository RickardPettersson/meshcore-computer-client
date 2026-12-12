<#
.SYNOPSIS
    Install test for the two services (S-20), on THIS computer: install, check, update, check again, uninstall.
    Needs admin (Windows) or sudo (Linux). Meant for the CI and release runners; called by package.ps1 -TestInstall.

    - Windows: service\install-windows-service.ps1 from the staged package.
    - Linux: the .deb (install, reinstall as an update, remove, purge), then service/install-linux-service.sh from the
      staged .tar.gz contents (install, update, uninstall).
    - macOS: service/install-macos-service.sh (LaunchAgents) in a copy of the staged package.

    Each time it checks: both services run (as their own accounts on Windows and Linux) and start at boot; the API has
    the (simulated) radio; the website answers on 5080 (a redirect to HTTPS) and 5443, its pages come through the API
    (so the website password works) and its static files load; the website password is stored encrypted on both
    sides. An update keeps the password, the settings and the data (the Admin made before it is still there).
#>
param(
    [Parameter(Mandatory)] [string] $Runtime,
    [Parameter(Mandatory)] [string] $Stage,
    [string] $Deb
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
$onWindows = $env:OS -eq "Windows_NT"
$curl = if ($onWindows) { "curl.exe" } else { "curl" }
$nowhere = if ($onWindows) { "NUL" } else { "/dev/null" }

function Invoke-Step([string] $title, [scriptblock] $block) {
    Write-Host "==> Install test: $title"
    & $block
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "Install test: $title failed (exit $LASTEXITCODE)" }
}

function Wait-Until([string] $what, [int] $seconds, [scriptblock] $condition) {
    for ($i = 0; $i -lt $seconds; $i++) {
        try { if (& $condition) { return } } catch { }
        Start-Sleep -Seconds 1
    }
    throw "Install test failed: $what (waited $seconds s)"
}

# The platform as a user meets it: the API's radio, the website on both ports, a page through the API, a static file.
function Test-Running([string] $page, [scriptblock] $showLogs) {
    try {
        Wait-Until "the API reports a connected (simulated) radio" 90 {
            "$((Invoke-RestMethod 'http://127.0.0.1:5081/healthz' -TimeoutSec 5).state)" -eq "Connected"
        }
        Wait-Until "the website shows '$page' over HTTPS" 90 {
            $html = & $curl -s -k -L -m 10 "https://127.0.0.1:5443/"
            "$html" -match [regex]::Escape($page)
        }
        $redirect = & $curl -s -o $nowhere -m 10 -w "%{http_code} %{redirect_url}" "http://127.0.0.1:5080/"
        if ("$redirect" -notmatch '^30[1278] https://') { throw "Install test failed: port 5080 answered '$redirect', not a redirect to HTTPS" }
        $css = & $curl -s -k -o $nowhere -m 10 -w "%{http_code}" "https://127.0.0.1:5443/css/site.css"
        if ("$css" -ne "200") { throw "Install test failed: the website's static files don't load (/css/site.css: $css)" }
    } catch {
        & $showLogs
        throw
    }
    Write-Host "    Running: radio connected, 5080 redirects to HTTPS, '$page' on 5443 through the API, static files load"
}

function New-Admin {
    # (A password may not contain the username.)
    $body = @{ username = "installer"; password = "Pw-" + [guid]::NewGuid().ToString("n") } | ConvertTo-Json
    Invoke-RestMethod "http://127.0.0.1:5081/api/v1/auth/setup" -Method Post -ContentType "application/json" -Body $body -TimeoutSec 10 | Out-Null
    Write-Host "    Made the Admin through the API (an update must keep it)"
}

function Assert-Encrypted([string] $what, [string] $text) {
    if ($text -notmatch '"Password":\s*"enc:v1:') { throw "Install test failed: no encrypted website password in $what" }
}

# ---- Windows ----------------------------------------------------------------------------------------------------------
function Test-Windows {
    $installer = Join-Path $Stage "service/install-windows-service.ps1"
    $folder = Join-Path $env:ProgramFiles "MeshCore Computer Client"
    $apiSettings = Join-Path $folder "api\appsettings.json"
    $webSettings = Join-Path $folder "web\appsettings.json"
    $logs = {
        Get-Service meshcore-api, meshcore-web -ErrorAction SilentlyContinue | Format-Table -AutoSize | Out-Host
        foreach ($log in Get-ChildItem "$folder\*\data\logs\*.log" -ErrorAction SilentlyContinue) {
            Write-Host "--- $($log.FullName)"; Get-Content $log.FullName -Tail 30 | Out-Host
        }
    }
    function Assert-Services {
        foreach ($name in "meshcore-api", "meshcore-web") {
            $s = Get-CimInstance Win32_Service -Filter "Name='$name'"
            if (-not $s) { throw "Install test failed: no $name service" }
            if ($s.State -ne "Running") { throw "Install test failed: $name is $($s.State)" }
            if ($s.StartMode -ne "Auto") { throw "Install test failed: $name starts '$($s.StartMode)', not with Windows" }
            if ($s.StartName -ne "NT SERVICE\$name") { throw "Install test failed: $name runs as $($s.StartName)" }
        }
        if ("meshcore-api" -notin @((Get-Service meshcore-web).ServicesDependedOn | ForEach-Object Name)) {
            throw "Install test failed: meshcore-web doesn't start after meshcore-api"
        }
        Write-Host "    Both services run as their own accounts and start with Windows; the website after the API"
    }

    Invoke-Step "install-windows-service.ps1 -Radio simulator" { & $installer -Radio simulator }
    Assert-Services
    Test-Running "Welcome to MeshCore" $logs
    Assert-Encrypted $apiSettings (Get-Content $apiSettings -Raw)
    Assert-Encrypted $webSettings (Get-Content $webSettings -Raw)
    if (-not (Get-NetFirewallRule -Group "MeshCore website" -ErrorAction SilentlyContinue)) { throw "Install test failed: no firewall rule for the website" }
    $before = @((Get-Content $apiSettings -Raw), (Get-Content $webSettings -Raw))
    New-Admin

    Invoke-Step "install-windows-service.ps1 again (an update)" { & $installer }
    Assert-Services
    Test-Running "Sign in" $logs
    if ((Get-Content $apiSettings -Raw) -ne $before[0] -or (Get-Content $webSettings -Raw) -ne $before[1]) {
        throw "Install test failed: the update changed the settings (the website password should stay)"
    }
    Write-Host "    The update kept the settings, the website password and the data"

    Invoke-Step "install-windows-service.ps1 -Uninstall" { & $installer -Uninstall }
    if (Get-Service meshcore-api, meshcore-web -ErrorAction SilentlyContinue) { throw "Install test failed: a service is left after -Uninstall" }
    if (Get-NetFirewallRule -Group "MeshCore website" -ErrorAction SilentlyContinue) { throw "Install test failed: the firewall rule is left" }
    if (-not (Test-Path "$folder\api\data\meshcore.db")) { throw "Install test failed: -Uninstall deleted the data" }
    Write-Host "    Uninstall removed both services and the firewall rule, and kept the data"
    Remove-Item $folder -Recurse -Force
}

# Two computers (S-22), both halves on this one: -Only api shows the website password and the API's thumbprint once;
# -Only web takes them, and the website then reaches the API over HTTPS with that certificate pinned.
function Test-WindowsTwoParts {
    $installer = Join-Path $Stage "service/install-windows-service.ps1"
    $folder = Join-Path $env:ProgramFiles "MeshCore Computer Client"
    $logs = {
        Get-Service meshcore-api, meshcore-web -ErrorAction SilentlyContinue | Format-Table -AutoSize | Out-Host
        foreach ($log in Get-ChildItem "$folder\*\data\logs\*.log" -ErrorAction SilentlyContinue) {
            Write-Host "--- $($log.FullName)"; Get-Content $log.FullName -Tail 30 | Out-Host
        }
    }
    Write-Host "==> Install test: install-windows-service.ps1 -Only api -WebsiteAddress 127.0.0.1"
    $shown = & $installer -Only api -Radio simulator -WebsiteAddress 127.0.0.1 6>&1 | Out-String
    $password = [regex]::Match($shown, '(?m)^\s{4}([A-Za-z0-9_-]{43})\s*$').Groups[1].Value
    $thumbprint = [regex]::Match($shown, '-ApiThumbprint ([0-9A-F]{64})').Groups[1].Value
    if (-not $password -or -not $thumbprint) { & $logs; throw "Install test failed: -Only api didn't show the website password and the thumbprint" }
    if (Get-Service meshcore-web -ErrorAction SilentlyContinue) { throw "Install test failed: -Only api installed the website too" }
    $rule = Get-NetFirewallRule -Group "MeshCore API" -ErrorAction SilentlyContinue | Get-NetFirewallAddressFilter
    if ("$($rule.RemoteAddress)" -ne "127.0.0.1") { throw "Install test failed: port 5082 isn't open for the website's address alone ($($rule.RemoteAddress))" }
    if ((Get-Content "$folder\api\appsettings.json" -Raw) -notmatch '"Internal":\s*\{\s*"Url":\s*"https://0\.0\.0\.0:5082"') {
        throw "Install test failed: the API's website endpoint isn't HTTPS on the network"
    }
    Write-Host "    -Only api: the API alone, HTTPS on 5082 (open for the website's address only); the password and thumbprint shown once"

    Invoke-Step "install-windows-service.ps1 -Only web -ApiUrl https://127.0.0.1:5082 -ApiThumbprint ..." {
        & $installer -Only web -ApiUrl "https://127.0.0.1:5082" -ApiThumbprint $thumbprint -WebsitePassword (ConvertTo-SecureString $password -AsPlainText -Force)
    }
    Assert-Encrypted "web\appsettings.json" (Get-Content "$folder\web\appsettings.json" -Raw)
    if ((Get-Service meshcore-api).Status -ne "Running") { throw "Install test failed: -Only web stopped the API" }
    Test-Running "Welcome to MeshCore" $logs
    Write-Host "    -Only web: the website reaches the API over HTTPS with its certificate pinned"

    Invoke-Step "install-windows-service.ps1 -Uninstall" { & $installer -Uninstall }
    if (Get-NetFirewallRule -Group "MeshCore API" -ErrorAction SilentlyContinue) { throw "Install test failed: the 5082 firewall rule is left" }
    Remove-Item $folder -Recurse -Force
}

# ---- Linux ------------------------------------------------------------------------------------------------------------
function Get-RootText([string] $path) { (sudo cat $path) -join "`n" }

function Set-LinuxSimulator {
    # The simulator instead of the radio in the default settings, through a drop-in (as a user would with systemctl edit).
    sudo mkdir -p /etc/systemd/system/meshcore-api.service.d
    "[Service]`nEnvironment=MeshCore__Connection=simulator`nEnvironment=BatteryLog__Enabled=false`n" |
        sudo tee /etc/systemd/system/meshcore-api.service.d/test.conf | Out-Null
    sudo systemctl daemon-reload
    sudo systemctl restart meshcore-api.service
}

function Assert-LinuxServices {
    foreach ($name in "meshcore-api", "meshcore-web") {
        if ((systemctl is-active "$name.service") -ne "active") { throw "Install test failed: $name isn't running" }
        if ((systemctl is-enabled "$name.service") -ne "enabled") { throw "Install test failed: $name doesn't start at boot" }
        $user = systemctl show -p User --value "$name.service"
        if ($user -ne $name) { throw "Install test failed: $name runs as '$user'" }
    }
    foreach ($part in "api", "web") {
        $local = "/etc/meshcore-computer-client/$part/appsettings.Local.json"
        Assert-Encrypted $local (Get-RootText $local)
        $mode = sudo stat -c "%U %a" $local
        if ($mode -ne "meshcore-$part 600") { throw "Install test failed: $local is '$mode', not meshcore-$part 600" }
    }
    Write-Host "    Both services run as their own users and start at boot; the website password is encrypted on both sides"
}

$linuxLogs = {
    sudo systemctl status meshcore-api.service meshcore-web.service --no-pager | Out-Host
    sudo journalctl -u meshcore-api.service -u meshcore-web.service --no-pager -n 80 | Out-Host
}

function Test-Deb {
    $package = "meshcore-computer-client"
    $path = (Resolve-Path $Deb).Path # apt installs a local file only when given a path
    Invoke-Step "apt install $(Split-Path $path -Leaf)" { sudo apt-get install -y --no-install-recommends $path }
    Set-LinuxSimulator
    Assert-LinuxServices
    Test-Running "Welcome to MeshCore" $linuxLogs
    $before = (sudo sha256sum /etc/$package/api/appsettings.Local.json /etc/$package/web/appsettings.Local.json) -join "`n"
    New-Admin

    Invoke-Step "apt install --reinstall (an update)" { sudo apt-get install -y --reinstall --no-install-recommends $path }
    Assert-LinuxServices
    Test-Running "Sign in" $linuxLogs
    if (((sudo sha256sum /etc/$package/api/appsettings.Local.json /etc/$package/web/appsettings.Local.json) -join "`n") -ne $before) {
        throw "Install test failed: the update made a new website password"
    }
    if (-not (Get-Command meshcore-cli -ErrorAction SilentlyContinue)) { throw "Install test failed: meshcore-cli isn't on the PATH" }
    Write-Host "    The update kept the website password and the data; meshcore-cli is on the PATH"

    # Two computers (S-22), one side at a time: the API's new password shown once, given to the website on its stdin.
    $shown = (sudo /opt/$package/configure-services.sh website-password) -join "`n"
    $password = [regex]::Match($shown, '(?m)^\s{4}([A-Za-z0-9_-]{43})\s*$').Groups[1].Value
    if (-not $password) { throw "Install test failed: configure-services.sh website-password didn't show a password" }
    Invoke-Step "configure-services.sh api-password --stdin" { $password | sudo /opt/$package/configure-services.sh api-password --stdin }
    Assert-LinuxServices
    Test-Running "Sign in" $linuxLogs
    Write-Host "    website-password and api-password (two computers) set a new password, one side each"

    sudo rm -rf /etc/systemd/system/meshcore-api.service.d
    Invoke-Step "apt remove (keeps settings and data)" { sudo apt-get remove -y $package }
    foreach ($name in "meshcore-api", "meshcore-web") {
        if ((systemctl is-active "$name.service") -eq "active") { throw "Install test failed: $name still runs after apt remove" }
    }
    sudo test -f /var/lib/$package/api/meshcore.db
    if ($LASTEXITCODE -ne 0) { throw "Install test failed: apt remove deleted the data" }
    Invoke-Step "apt purge (deletes data, settings and the accounts)" { sudo apt-get purge -y $package }
    foreach ($left in "/var/lib/$package", "/etc/$package") { if (Test-Path $left) { throw "Install test failed: $left is left after apt purge" } }
    foreach ($user in "meshcore-api", "meshcore-web") {
        getent passwd $user | Out-Null
        if ($LASTEXITCODE -eq 0) { throw "Install test failed: the $user account is left after apt purge" }
    }
    $global:LASTEXITCODE = 0
    Write-Host "    Remove stopped both and kept the data; purge removed data, settings and accounts"
}

function Test-LinuxTarball {
    $installer = Join-Path $Stage "service/install-linux-service.sh"
    chmod +x $installer (Join-Path $Stage "service/configure-services.sh") (Join-Path $Stage "api/MeshCore.Api") (Join-Path $Stage "web/MeshCore.Web") (Join-Path $Stage "meshcore-cli")
    Invoke-Step "install-linux-service.sh (the .tar.gz)" { sudo $installer }
    Set-LinuxSimulator
    Assert-LinuxServices
    Test-Running "Welcome to MeshCore" $linuxLogs
    New-Admin
    Invoke-Step "install-linux-service.sh again (an update)" { sudo $installer }
    Assert-LinuxServices
    Test-Running "Sign in" $linuxLogs
    sudo rm -rf /etc/systemd/system/meshcore-api.service.d
    Invoke-Step "install-linux-service.sh --uninstall" { sudo $installer --uninstall }
    foreach ($name in "meshcore-api", "meshcore-web") {
        if ((systemctl is-active "$name.service") -eq "active") { throw "Install test failed: $name still runs after --uninstall" }
    }
    Write-Host "    The .tar.gz installer installs, updates and uninstalls the same two services"
    sudo rm -rf /opt/meshcore-computer-client /etc/meshcore-computer-client /var/lib/meshcore-computer-client
}

# ---- macOS ------------------------------------------------------------------------------------------------------------
function Test-Mac {
    $folder = Join-Path ([IO.Path]::GetTempPath()) "meshcore-install-test-$([guid]::NewGuid().ToString('n'))"
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    Copy-Item "$Stage/*" $folder -Recurse
    chmod +x (Join-Path $folder "service/install-macos-service.sh")
    $installer = Join-Path $folder "service/install-macos-service.sh"
    $uid = id -u
    $logs = {
        foreach ($label in "meshcore-api", "meshcore-web") { launchctl print "gui/$uid/$label" 2>&1 | Select-Object -First 25 | Out-Host }
        foreach ($log in Get-ChildItem "$folder/*/data/logs/*.log", "$folder/*/data/launchd-errors.log" -ErrorAction SilentlyContinue) {
            Write-Host "--- $($log.FullName)"; Get-Content $log.FullName -Tail 30 | Out-Host
        }
    }
    function Assert-Agents {
        foreach ($label in "meshcore-api", "meshcore-web") {
            launchctl print "gui/$uid/$label" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Install test failed: the $label LaunchAgent isn't loaded" }
            if (-not (Select-String -Path "$HOME/Library/LaunchAgents/$label.plist" -Pattern "<key>RunAtLoad</key><true/>" -Quiet)) {
                throw "Install test failed: $label doesn't start at login"
            }
        }
        Assert-Encrypted "api/appsettings.json" (Get-Content "$folder/api/appsettings.json" -Raw)
        Assert-Encrypted "web/appsettings.json" (Get-Content "$folder/web/appsettings.json" -Raw)
        Write-Host "    Both LaunchAgents are loaded and start at login; the website password is encrypted on both sides"
    }
    try {
        Invoke-Step "install-macos-service.sh --radio simulator" { bash $installer --radio simulator }
        Assert-Agents
        Test-Running "Welcome to MeshCore" $logs
        $before = @((Get-Content "$folder/api/appsettings.json" -Raw), (Get-Content "$folder/web/appsettings.json" -Raw))
        New-Admin
        Invoke-Step "install-macos-service.sh again (an update)" { bash $installer }
        Assert-Agents
        Test-Running "Sign in" $logs
        if ((Get-Content "$folder/api/appsettings.json" -Raw) -ne $before[0] -or (Get-Content "$folder/web/appsettings.json" -Raw) -ne $before[1]) {
            throw "Install test failed: the update changed the settings (the website password should stay)"
        }
        Write-Host "    The update kept the settings, the website password and the data"
        Invoke-Step "install-macos-service.sh --uninstall" { bash $installer --uninstall }
        foreach ($label in "meshcore-api", "meshcore-web") {
            launchctl print "gui/$uid/$label" 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) { throw "Install test failed: $label is still loaded after --uninstall" }
            if (Test-Path "$HOME/Library/LaunchAgents/$label.plist") { throw "Install test failed: $label.plist is left" }
        }
        $global:LASTEXITCODE = 0
        Write-Host "    Uninstall removed both LaunchAgents"
    } finally {
        bash $installer --uninstall 2>$null | Out-Null
        Remove-Item $folder -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# ---- Upgrade from 1.4.0 (S-21) ----------------------------------------------------------------------------------------
# The real 1.4.0 release, installed the 1.x way with the simulator; an Admin, a message and the CA phones trust; then the
# 2.0 installer. After it: the 1.x service is gone, the Admin signs in to 2.0 with the same password, the message is there,
# the radio setting came over (2.0 connects to the simulator), and the website serves the same CA.
$v1 = "1.4.0"
$script:v1User = $null
$script:v1Text = $null
$script:v1Ca = $null

function Get-V1Release([string] $asset) {
    $path = Join-Path ([IO.Path]::GetTempPath()) $asset
    if (-not (Test-Path $path)) {
        Invoke-Step "download $asset" { & $curl -sSfL -o $path "https://github.com/RickardPettersson/meshcore-computer-client/releases/download/v$v1/$asset" }
    }
    return $path
}

function Set-V1Simulator([string] $settings) {
    $text = [IO.File]::ReadAllText($settings) -replace '"Connection":\s*"[^"]*"', '"Connection": "simulator"'
    [IO.File]::WriteAllText($settings, $text, (New-Object System.Text.UTF8Encoding $false))
}

function Get-CaBytes {
    $file = Join-Path ([IO.Path]::GetTempPath()) "meshcore-ca-$([guid]::NewGuid().ToString('n')).crt"
    $code = & $curl -s -m 10 -o $file -w "%{http_code}" "http://127.0.0.1:5080/Account/CertificateFile"
    try { if ("$code" -eq "200") { return [Convert]::ToBase64String([IO.File]::ReadAllBytes($file)) } else { return $null } }
    finally { Remove-Item $file -ErrorAction SilentlyContinue }
}

function New-V1Data {
    Wait-Until "1.4.0 runs with a connected (simulated) radio" 120 {
        "$((Invoke-RestMethod 'http://127.0.0.1:5081/healthz' -TimeoutSec 5).state)" -eq "Connected"
    }
    $script:v1User = @{ username = "upgrader"; password = "Pw-" + [guid]::NewGuid().ToString("n") }
    $json = $script:v1User | ConvertTo-Json
    Invoke-RestMethod "http://127.0.0.1:5081/api/v1/auth/setup" -Method Post -ContentType "application/json" -Body $json -TimeoutSec 10 | Out-Null
    $token = (Invoke-RestMethod "http://127.0.0.1:5081/api/v1/auth/token" -Method Post -ContentType "application/json" -Body $json -TimeoutSec 10).accessToken
    $script:v1Text = "from 1.4.0 " + [guid]::NewGuid().ToString("n").Substring(0, 8)
    Invoke-RestMethod "http://127.0.0.1:5081/api/v1/messages/channel" -Method Post -ContentType "application/json" -TimeoutSec 10 `
        -Headers @{ Authorization = "Bearer $token" } -Body (@{ channel = 0; text = $script:v1Text } | ConvertTo-Json) | Out-Null
    Wait-Until "1.4.0 serves its certificate authority" 60 { $script:v1Ca = Get-CaBytes; [bool] $script:v1Ca }
    Write-Host "    1.4.0 runs: made an Admin and a channel message, and noted the CA phones trust"
}

function Assert-Upgraded([scriptblock] $showLogs) {
    try {
        Wait-Until "2.0's API reports the simulated radio (the 1.x radio setting came over)" 120 {
            "$((Invoke-RestMethod 'http://127.0.0.1:5081/healthz' -TimeoutSec 5).state)" -eq "Connected"
        }
        $json = $script:v1User | ConvertTo-Json
        $token = (Invoke-RestMethod "http://127.0.0.1:5081/api/v1/auth/token" -Method Post -ContentType "application/json" -Body $json -TimeoutSec 10).accessToken
        $messages = Invoke-RestMethod "http://127.0.0.1:5081/api/v1/messages?channel=0&take=200" -Headers @{ Authorization = "Bearer $token" } -TimeoutSec 10
        if (-not (@($messages) | Where-Object { $_.text -eq $script:v1Text })) { throw "Install test failed: the 1.x message isn't in 2.0" }
        Wait-Until "2.0's website serves the same certificate authority as 1.4.0" 90 { (Get-CaBytes) -eq $script:v1Ca }
    } catch {
        & $showLogs
        throw
    }
    Write-Host "    Upgraded: the 1.x Admin signs in with the same password, the 1.x message is there, the radio setting came over,"
    Write-Host "    and the website serves the same certificate authority, so phones keep trusting it"
}

function Test-WindowsUpgrade {
    $installer = Join-Path $Stage "service/install-windows-service.ps1"
    $folder = Join-Path $env:ProgramFiles "MeshCore Computer Client"
    $old = Join-Path $env:SystemDrive "MeshCore1x"
    Expand-Archive (Get-V1Release "MeshCoreComputerClient-$v1-win-x64.zip") $old -Force
    $oldApp = Split-Path (Get-ChildItem $old -Recurse -Filter MeshCore.Host.exe | Select-Object -First 1).FullName -Parent
    Set-V1Simulator (Join-Path $oldApp "appsettings.json")
    Invoke-Step "1.4.0 install-windows-service.ps1" { & (Join-Path $oldApp "service\install-windows-service.ps1") -AppFolder $oldApp }
    if ((Get-Service MeshCoreComputerClient).Status -ne "Running") { Start-Service MeshCoreComputerClient }
    New-V1Data

    $logs = {
        Get-Service MeshCoreComputerClient, meshcore-api, meshcore-web -ErrorAction SilentlyContinue | Format-Table -AutoSize | Out-Host
        foreach ($log in Get-ChildItem "$folder\*\data\logs\*.log" -ErrorAction SilentlyContinue) {
            Write-Host "--- $($log.FullName)"; Get-Content $log.FullName -Tail 30 | Out-Host
        }
    }
    Invoke-Step "2.0 install-windows-service.ps1 over the 1.4.0 service" { & $installer }
    if (Get-Service MeshCoreComputerClient -ErrorAction SilentlyContinue) { throw "Install test failed: the 1.x service is still there" }
    Assert-Upgraded $logs

    Invoke-Step "install-windows-service.ps1 -Uninstall" { & $installer -Uninstall }
    Remove-Item $folder, $old -Recurse -Force
}

function Test-DebUpgrade {
    $package = "meshcore-computer-client"
    $arch = dpkg --print-architecture
    $old = Get-V1Release "${package}_${v1}_$arch.deb"
    Invoke-Step "apt install the 1.4.0 .deb" { sudo apt-get install -y --no-install-recommends $old }
    sudo sed -i -E 's/"Connection":[[:space:]]*"[^"]*"/"Connection": "simulator"/' /etc/$package/appsettings.json
    sudo systemctl restart "$package.service"
    New-V1Data

    $path = (Resolve-Path $Deb).Path
    Invoke-Step "apt install the 2.0 .deb (an upgrade from 1.4.0)" { sudo apt-get install -y --no-install-recommends $path }
    if ((systemctl is-active "$package.service") -eq "active") { throw "Install test failed: the 1.x service still runs" }
    Assert-LinuxServices
    Assert-Upgraded $linuxLogs
    sudo test -f /var/lib/$package/1.x/meshcore.db
    if ($LASTEXITCODE -ne 0) { throw "Install test failed: the 1.x data wasn't kept in /var/lib/$package/1.x" }
    Write-Host "    The 1.x data is kept in /var/lib/$package/1.x"
    Invoke-Step "apt purge" { sudo apt-get purge -y $package }
}

function Test-MacUpgrade {
    $old = Join-Path ([IO.Path]::GetTempPath()) "meshcore-1x-$([guid]::NewGuid().ToString('n'))"
    $folder = Join-Path ([IO.Path]::GetTempPath()) "meshcore-upgrade-test-$([guid]::NewGuid().ToString('n'))"
    New-Item -ItemType Directory -Force -Path $old, $folder | Out-Null
    tar -xzf (Get-V1Release "MeshCoreComputerClient-$v1-$Runtime.tar.gz") -C $old --strip-components 1
    Set-V1Simulator (Join-Path $old "appsettings.json")
    Copy-Item "$Stage/*" $folder -Recurse
    $installer = Join-Path $folder "service/install-macos-service.sh"
    $uid = id -u
    $logs = {
        foreach ($label in "meshcore-computer-client", "meshcore-api", "meshcore-web") { launchctl print "gui/$uid/$label" 2>&1 | Select-Object -First 15 | Out-Host }
        foreach ($log in Get-ChildItem "$folder/*/data/logs/*.log", "$folder/*/data/launchd-errors.log" -ErrorAction SilentlyContinue) {
            Write-Host "--- $($log.FullName)"; Get-Content $log.FullName -Tail 30 | Out-Host
        }
    }
    try {
        Invoke-Step "1.4.0 install-macos-service.sh" { bash (Join-Path $old "service/install-macos-service.sh") }
        New-V1Data
        Invoke-Step "2.0 install-macos-service.sh over the 1.4.0 LaunchAgent" { bash $installer }
        launchctl print "gui/$uid/meshcore-computer-client" 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) { throw "Install test failed: the 1.x LaunchAgent is still loaded" }
        $global:LASTEXITCODE = 0
        Assert-Upgraded $logs
    } finally {
        bash $installer --uninstall 2>$null | Out-Null
        launchctl bootout "gui/$uid/meshcore-computer-client" 2>$null
        Remove-Item "$HOME/Library/LaunchAgents/meshcore-computer-client.plist" -ErrorAction SilentlyContinue
        Remove-Item $old, $folder -Recurse -Force -ErrorAction SilentlyContinue
        $global:LASTEXITCODE = 0
    }
}

if ($Runtime.StartsWith("win-")) { Test-WindowsUpgrade; Test-Windows; Test-WindowsTwoParts }
elseif ($Runtime.StartsWith("osx-")) { Test-MacUpgrade; Test-Mac }
else {
    if (-not $Deb) { throw "-TestInstall on Linux needs the .deb (built where dpkg-deb exists)" }
    Test-DebUpgrade
    Test-Deb
    Test-LinuxTarball
}
Write-Host "==> Install test passed"
