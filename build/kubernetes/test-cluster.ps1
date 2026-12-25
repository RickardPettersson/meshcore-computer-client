<#
.SYNOPSIS
    The Kubernetes test (docs/KUBERNETES-PLAN.md, K-08): the manifests in deploy/kubernetes, with the optional MySQL, in a
    throwaway kind cluster, set up with the commands deploy/argocd/README.md gives, and checked the way a person would.

.DESCRIPTION
    Needs: a kind cluster made from build/kubernetes/kind.yaml (kubectl pointing at it), docker, openssl, and the images
    and Linux package from build/docker/build-images.ps1 -Version <same>. For CI (it edits /etc/hosts with sudo).
    1. ingress-nginx for kind, the two images loaded into the cluster.
    2. The Secrets with deploy/argocd/README.md's commands; a test certificate authority signs meshcore.test.
    3. The app and MySQL applied; MySQL, the API and the website become ready; the API reports MySQL ready.
    4. The website through the ingress: its setup page refuses a wrong setup code and makes the Admin with the right one;
       signing in works.
    5. A radio bridge outside the cluster (the package's, with the simulator) links through the ingress, trusting the
       test authority (Bridge:Api:CertificateAuthority) and checking the name; the website's Device page shows it and
       MySQL.
    6. A channel message is sent; the API pod is deleted; the new one has the user, the message, the old token still
       works (the sign-in keys are in the database), the bridge links again and the website's session still works.
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [string] $HostName = "meshcore.test"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Set-Location $root

$work = Join-Path $root "artifacts/k8s-test"
$stage = Join-Path $root "artifacts/stage/MeshCoreComputerClient-$Version-linux-x64"
$site = "https://$HostName"
$ns = @("-n", "meshcore")
$processes = @{}

function Invoke-Native([string] $what, [scriptblock] $block) {
    Write-Host "==> $what"
    & $block
    if ($LASTEXITCODE) { throw "$what failed (exit $LASTEXITCODE)" }
}

function Wait-Until([string] $what, [int] $seconds, [scriptblock] $condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    $last = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        try { if (& $condition) { Write-Host "    ok: $what"; return } } catch { $last = $_.Exception.Message }
        Start-Sleep -Seconds 3
    }
    throw "Cluster test failed: $what (waited $seconds s)$(if ($last) { ": $last" })"
}

function Assert-That([bool] $ok, [string] $what) {
    if (-not $ok) { throw "Cluster test failed: $what" }
    Write-Host "    ok: $what"
}

# Downloaded with retries first: a dropped connection to GitHub fails kubectl apply -f <url> (it doesn't retry).
function Get-Manifest([string] $url) {
    $file = Join-Path $work ([IO.Path]::GetFileName($url))
    curl -sSfL --retry 5 --retry-delay 5 --retry-all-errors -o $file $url
    if ($LASTEXITCODE) { throw "Downloading $url failed (exit $LASTEXITCODE)" }
    $file
}

function New-Secret([int] $bytes = 24) { "S" + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes($bytes)).ToLowerInvariant() }

function Start-PortForward {
    if ($processes.ContainsKey("forward")) { Stop-Process -Id $processes.forward.Id -Force -ErrorAction SilentlyContinue }
    # The API's scripts endpoint (127.0.0.1:5081 in the pod): bearer tokens, no website password.
    $processes.forward = Start-Process kubectl -ArgumentList @("-n", "meshcore", "port-forward", "pod/meshcore-api-0", "25081:5081") `
        -PassThru -RedirectStandardOutput "$work/port-forward.log" -RedirectStandardError "$work/port-forward.err"
    Wait-Until "the API's scripts endpoint answers through kubectl port-forward" 60 {
        (Invoke-RestMethod "http://127.0.0.1:25081/healthz" -TimeoutSec 5) -ne $null
    }
}

function Get-FormToken([string] $html) {
    if ($html -notmatch 'name="__RequestVerificationToken"[^>]*value="([^"]+)"') { throw "Cluster test failed: no antiforgery token on the page" }
    $Matches[1]
}

# The website as a browser, with curl and a cookie file per browser (PowerShell's web cmdlets refused form posts on a
# session, CI #154 and #155). Redirects aren't followed, so their target can be checked. The certificate isn't checked
# here: the bridge checks it.
function Invoke-Site([string] $path, [string] $browser, [hashtable] $form = $null) {
    $jar = "$work/$browser.cookies"
    $body = "$work/$browser.body"
    $arguments = @("-sk", "-o", $body, "-c", $jar, "-b", $jar, "--max-time", "20", "-w", "%{http_code} %{redirect_url}")
    if ($form) { foreach ($field in $form.Keys) { $arguments += @("--data-urlencode", "$field=$($form[$field])") } }
    $result = (& curl @arguments "$site$path") -split " ", 2
    if ($LASTEXITCODE) { throw "curl $path failed (exit $LASTEXITCODE)" }
    [pscustomobject]@{ StatusCode = [int]$result[0]; Location = "$($result[1])"; Content = (Get-Content $body -Raw) }
}

function Send-Form([string] $path, [hashtable] $fields, [string] $browser) {
    $page = Invoke-Site $path $browser
    $fields.__RequestVerificationToken = Get-FormToken $page.Content
    Invoke-Site $path $browser $fields
}

function Show-Diagnostics {
    Write-Host "---- pods"
    kubectl @ns get pods -o wide 2>&1 | Out-Host
    kubectl @ns get events --sort-by=.lastTimestamp 2>&1 | Select-Object -Last 30 | Out-Host
    $notes = @()
    foreach ($pod in @(kubectl @ns get pods -o name 2>$null)) {
        Write-Host "---- $pod"
        kubectl @ns describe $pod 2>&1 | Select-Object -Last 25 | Out-Host
        $log = @(kubectl @ns logs $pod --tail 40 2>&1)
        $log | Out-Host
        $notes += "$pod`n" + (($log | Select-Object -Last 12 | ForEach-Object { "$_".Substring(0, [Math]::Min(260, "$_".Length)) }) -join "`n")
    }
    foreach ($file in "bridge.log", "bridge.err") {
        if (Test-Path "$work/$file") {
            Write-Host "---- $file"
            $tail = Get-Content "$work/$file" -Tail 30
            $tail | Out-Host
            $notes += "$file`n" + (($tail | Select-Object -Last 10) -join "`n")
        }
    }
    if ($env:GITHUB_ACTIONS) {
        foreach ($note in $notes) {
            $title = ($note -split "`n")[0]
            Write-Host "::error title=cluster: $title::$($note.Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A'))"
        }
    }
    $global:LASTEXITCODE = 0
}

Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    # ---- 1. The cluster's ingress and the images ----------------------------------------------------------------
    Invoke-Native "ingress-nginx for kind" {
        kubectl apply -f (Get-Manifest https://raw.githubusercontent.com/kubernetes/ingress-nginx/main/deploy/static/provider/kind/deploy.yaml) | Out-Null
    }
    Invoke-Native "Wait for ingress-nginx" {
        kubectl wait -n ingress-nginx --for=condition=ready pod --selector=app.kubernetes.io/component=controller --timeout=240s
    }
    foreach ($part in "api", "web") {
        $image = "ghcr.io/rickardpettersson/meshcore-computer-client-${part}:$Version"
        Invoke-Native "Load $image into the cluster" {
            docker tag "meshcore-computer-client-${part}:$Version" $image
            kind load docker-image $image --name meshcore
        }
    }

    # ---- 2. The Secrets, as deploy/argocd/README.md says --------------------------------------------------------
    $databasePassword = New-Secret; $rootPassword = New-Secret
    $websitePassword = New-Secret 24; $bridgePassword = New-Secret 24; $setupCode = New-Secret 8
    Invoke-Native "The namespace and Secrets (deploy/argocd/README.md)" {
        kubectl create namespace meshcore | Out-Null
        kubectl -n meshcore create secret generic meshcore-database `
            --from-literal=password=$databasePassword --from-literal=root-password=$rootPassword | Out-Null
        kubectl -n meshcore create secret generic meshcore-passwords `
            --from-literal=website-password=$websitePassword --from-literal=bridge-password=$bridgePassword `
            --from-literal=setup-code=$setupCode | Out-Null
    }
    Invoke-Native "A test certificate authority and the ingress's certificate for $HostName" {
        openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 -subj "/CN=MeshCore CI authority" `
            -addext "basicConstraints=critical,CA:TRUE" -addext "keyUsage=critical,keyCertSign,cRLSign" `
            -keyout "$work/ca.key" -out "$work/ca.pem" 2>&1 | Out-Null
        openssl req -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -subj "/CN=$HostName" `
            -keyout "$work/tls.key" -out "$work/tls.csr" 2>&1 | Out-Null
        Set-Content "$work/tls.ext" "subjectAltName=DNS:$HostName`nextendedKeyUsage=serverAuth`nbasicConstraints=CA:FALSE"
        openssl x509 -req -in "$work/tls.csr" -CA "$work/ca.pem" -CAkey "$work/ca.key" -CAcreateserial -days 2 `
            -extfile "$work/tls.ext" -out "$work/tls.crt" 2>&1 | Out-Null
        kubectl -n meshcore create secret tls meshcore-tls --cert "$work/tls.crt" --key "$work/tls.key" | Out-Null
    }

    # ---- 3. The app and MySQL -----------------------------------------------------------------------------------
    Copy-Item deploy "$work/deploy" -Recurse
    @"
resources:
  - deploy/kubernetes
  - deploy/kubernetes/mysql
images:
  - name: ghcr.io/rickardpettersson/meshcore-computer-client-api
    newTag: $Version
  - name: ghcr.io/rickardpettersson/meshcore-computer-client-web
    newTag: $Version
patches:
  - target: { kind: Ingress, name: meshcore }
    patch: |-
      - op: replace
        path: /spec/rules/0/host
        value: $HostName
      - op: replace
        path: /spec/tls/0/hosts/0
        value: $HostName
"@ | Set-Content "$work/kustomization.yaml"
    Invoke-Native "Apply the app and MySQL" { kubectl apply -k $work }
    Invoke-Native "Wait for MySQL" { kubectl @ns rollout status statefulset/meshcore-mysql --timeout=300s }
    Invoke-Native "Wait for the API" { kubectl @ns rollout status statefulset/meshcore-api --timeout=300s }
    Invoke-Native "Wait for the website" { kubectl @ns rollout status deployment/meshcore-web --timeout=300s }
    Start-PortForward
    Wait-Until "the API reports MySQL ready" 180 { (Invoke-RestMethod "http://127.0.0.1:25081/healthz" -TimeoutSec 5).database -eq "Ready" }

    # ---- 4. The first Admin, through the ingress ----------------------------------------------------------------
    if ($env:GITHUB_ACTIONS) { sudo sh -c "echo '127.0.0.1 $HostName' >> /etc/hosts" }
    Wait-Until "the website answers through the ingress" 120 {
        (Invoke-WebRequest "$site/healthz" -SkipCertificateCheck -TimeoutSec 5).StatusCode -eq 200
    }
    $browser = "setup"
    $setupPage = Invoke-Site "/Account/Setup" $browser
    Assert-That ($setupPage.Content -match "Setup code") "the setup page asks for the setup code"
    $admin = @{ Username = "admin"; Password = "Pw-" + (New-Secret 12); }
    $wrong = Send-Form "/Account/Setup" ($admin + @{ ConfirmPassword = $admin.Password; SetupCode = "not-the-code" }) $browser
    $status = Invoke-RestMethod "http://127.0.0.1:25081/api/v1/auth/setup-required" -TimeoutSec 5
    Assert-That ($wrong.StatusCode -eq 200 -and $status.setupRequired) "a wrong setup code is refused (no account made)"
    $right = Send-Form "/Account/Setup" ($admin + @{ ConfirmPassword = $admin.Password; SetupCode = $setupCode }) $browser
    Assert-That ($right.StatusCode -eq 302) "the setup code from the Secret makes the Admin (and signs in)"
    $signIn = "signin"
    $login = Send-Form "/Account/Login" @{ Username = $admin.Username; Password = $admin.Password } $signIn
    Assert-That ($login.StatusCode -eq 302 -and $login.Location -notmatch "Login") "signing in on the website works"
    $token = (Invoke-RestMethod "http://127.0.0.1:25081/api/v1/auth/token" -Method Post -ContentType "application/json" `
        -Body (@{ username = $admin.Username; password = $admin.Password } | ConvertTo-Json) -TimeoutSec 10).accessToken
    $auth = @{ Authorization = "Bearer $token" }

    # ---- 5. A radio bridge outside the cluster, through the ingress ---------------------------------------------
    $bridge = Join-Path $stage "bridge/MeshCore.Bridge"
    if (-not (Test-Path $bridge)) { throw "No packaged bridge at $bridge (run build/docker/build-images.ps1 first)" }
    chmod +x $bridge
    # The guide's setup of the bridge: the password saved (encrypted) with the cluster's address, and checked with the API
    # through the ingress. The test authority stands in for a public one (Bridge:Api:CertificateAuthority).
    $env:Bridge__Api__CertificateAuthority = "$work/ca.pem"
    $check = ($bridgePassword | & $bridge api-password --stdin --api-url "wss://$HostName/bridge/v1/link" --check 2>&1) -join "`n"
    Write-Host $check
    Assert-That ($LASTEXITCODE -eq 0 -and $check -match "accepted") "MeshCore.Bridge api-password --api-url ... --check is accepted through the ingress"
    $env:Bridge__Radio__Connection = "simulator"
    $env:Bridge__ApiUrl = "wss://$HostName/bridge/v1/link"
    $env:Bridge__Api__Password = $bridgePassword
    $env:Bridge__Api__CertificateAuthority = "$work/ca.pem"
    $env:Bridge__Name = "CI cluster bridge"
    $processes.bridge = Start-Process $bridge -WorkingDirectory (Split-Path $bridge) -PassThru `
        -RedirectStandardOutput "$work/bridge.log" -RedirectStandardError "$work/bridge.err"
    foreach ($name in "Bridge__Radio__Connection", "Bridge__ApiUrl", "Bridge__Api__Password", "Bridge__Api__CertificateAuthority", "Bridge__Name") {
        Remove-Item "env:$name"
    }
    Wait-Until "the bridge links through the ingress and the API has the simulated radio" 120 {
        $d = Invoke-RestMethod "http://127.0.0.1:25081/api/v1/device" -Headers $auth -TimeoutSec 5
        $d.bridge.linked -and $d.bridge.name -eq "CI cluster bridge" -and $d.state -eq "Connected" -and $d.database.name -eq "MySQL"
    }
    $device = (Invoke-Site "/Device" $signIn).Content
    Assert-That ($device -match 'data-bridge="linked"' -and $device -match "CI cluster bridge" -and $device -match 'data-database="MySQL"') `
        "the website's Device page shows the bridge, its simulated radio and MySQL"

    # ---- 6. The API pod goes away and comes back -----------------------------------------------------------------
    $text = "Cluster test " + (New-Secret 4)
    function Test-Message {
        $all = @(Invoke-RestMethod "http://127.0.0.1:25081/api/v1/messages?take=200" -Headers $auth -TimeoutSec 10)
        $found = @($all | Where-Object { $_.text -eq $text })
        if (-not $found) { Write-Host "    ($($all.Count) messages, not that one yet)" }
        $found.Count -gt 0
    }
    Invoke-RestMethod "http://127.0.0.1:25081/api/v1/messages/channel" -Method Post -Headers $auth -ContentType "application/json" `
        -Body (@{ channel = 0; text = $text } | ConvertTo-Json) -TimeoutSec 10 | Out-Null
    Wait-Until "the message is stored" 30 { Test-Message }
    $oldUid = kubectl @ns get pod meshcore-api-0 -o jsonpath="{.metadata.uid}"
    Invoke-Native "Delete the API pod" { kubectl @ns delete pod meshcore-api-0 --wait=true }
    Wait-Until "a new API pod is ready" 240 {
        $uid = kubectl @ns get pod meshcore-api-0 -o jsonpath="{.metadata.uid}" 2>$null
        $ready = kubectl @ns get pod meshcore-api-0 -o jsonpath="{.status.conditions[?(@.type=='Ready')].status}" 2>$null
        $global:LASTEXITCODE = 0
        $uid -and $uid -ne $oldUid -and $ready -eq "True"
    }
    Start-PortForward
    Wait-Until "the new API has MySQL ready" 120 { (Invoke-RestMethod "http://127.0.0.1:25081/healthz" -TimeoutSec 5).database -eq "Ready" }
    $me = Invoke-RestMethod "http://127.0.0.1:25081/api/v1/auth/me" -Headers $auth -TimeoutSec 10
    Assert-That ($me.username -eq $admin.Username) "the token from before still works (the sign-in keys are in the database)"
    Assert-That (Test-Message) "the message from before is still there"
    Wait-Until "the bridge links again" 180 {
        (Invoke-RestMethod "http://127.0.0.1:25081/api/v1/device" -Headers $auth -TimeoutSec 5).bridge.linked
    }
    $device = (Invoke-Site "/Device" $signIn).Content
    Assert-That ($device -match 'data-bridge="linked"') "the website session from before still works, and shows the bridge again"

    # ---- 7. The guide's other commands (docs/KUBERNETES.md), as it gives them -------------------------------------
    $mysqlRoot = { param($sql) ((kubectl -n meshcore exec meshcore-mysql-0 -- sh -c "mysql -h 127.0.0.1 -uroot -p`"`$MYSQL_ROOT_PASSWORD`" -N -e `"$sql`"" 2>$null) | Out-String).Trim() }
    $read = kubectl -n meshcore get secret meshcore-passwords -o jsonpath='{.data.setup-code}'
    Assert-That ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($read)) -eq $setupCode) "a Secret reads back with kubectl get secret -o jsonpath"

    $selfCheck = (kubectl -n meshcore exec meshcore-api-0 -- /app/MeshCore.Api --self-check 2>&1) -join "`n"
    Write-Host $selfCheck
    Assert-That ($LASTEXITCODE -eq 0) "the self-check runs in the API's pod (kubectl exec)"
    $logs = @(kubectl -n meshcore logs statefulset/meshcore-api --tail 20)
    Assert-That ($logs.Count -gt 0) "kubectl logs shows the API's log"

    kubectl -n meshcore exec meshcore-mysql-0 -- sh -c 'mysqldump --single-transaction -h 127.0.0.1 -uroot -p"$MYSQL_ROOT_PASSWORD" meshcore' 2> "$work/mysqldump.err" > "$work/meshcore-backup.sql"
    $dumpCode = $LASTEXITCODE
    $tables = @(Select-String -Path "$work/meshcore-backup.sql" -Pattern "^CREATE TABLE" | ForEach-Object { $_.Line })
    Write-Host "    mysqldump exit $dumpCode, $((Get-Item "$work/meshcore-backup.sql").Length) bytes, $($tables.Count) tables: $($tables -join ' ')"
    Get-Content "$work/mysqldump.err" | Out-Host
    if ($dumpCode -ne 0 -or $tables.Count -eq 0) { throw "Cluster test failed: mysqldump (exit $dumpCode): $((Get-Content "$work/mysqldump.err" -Raw)) $((Get-Content "$work/meshcore-backup.sql" -TotalCount 5) -join ' / ')" }
    Assert-That (@($tables | Where-Object { $_ -match 'Users' }).Count -eq 1) "a backup with mysqldump through kubectl exec"
    & $mysqlRoot "CREATE DATABASE meshcore_restore; GRANT ALL ON meshcore_restore.* TO 'meshcore'@'%';" | Out-Null
    Get-Content "$work/meshcore-backup.sql" -Raw | kubectl -n meshcore exec -i meshcore-mysql-0 -- sh -c 'mysql -h 127.0.0.1 -umeshcore -p"$MYSQL_PASSWORD" meshcore_restore' 2>$null
    Assert-That ($LASTEXITCODE -eq 0 -and (& $mysqlRoot "SELECT COUNT(*) FROM meshcore_restore.Users;") -eq "1") "the backup restores with mysql through kubectl exec -i (into a scratch database)"

    # A password changed the way the guide says: the Secret replaced, both programs restarted.
    $websitePassword = New-Secret 24
    kubectl -n meshcore create secret generic meshcore-passwords `
        --from-literal=website-password=$websitePassword --from-literal=bridge-password=$bridgePassword `
        --from-literal=setup-code=$setupCode --dry-run=client -o yaml | kubectl apply -f - | Out-Null
    Invoke-Native "Restart both programs" {
        kubectl -n meshcore rollout restart statefulset/meshcore-api deployment/meshcore-web
        kubectl -n meshcore rollout status statefulset/meshcore-api --timeout=240s
        kubectl -n meshcore rollout status deployment/meshcore-web --timeout=240s
    }
    Start-PortForward
    $fresh = "afterchange"
    Wait-Until "after a new website password, the website signs in and reaches the API" 120 {
        $login = Send-Form "/Account/Login" @{ Username = $admin.Username; Password = $admin.Password } $fresh
        $login.StatusCode -eq 302 -and (Invoke-Site "/Device" $fresh).Content -match 'data-database="MySQL"'
    }

    # The setup code removed once there's an Admin, as the guide says.
    Invoke-Native "Remove the setup code" {
        kubectl -n meshcore patch secret meshcore-passwords --type json -p '[{"op":"remove","path":"/data/setup-code"}]'
    }
    $keys = kubectl -n meshcore get secret meshcore-passwords -o jsonpath='{.data}'
    Assert-That ($keys -notmatch "setup-code" -and $keys -match "website-password") "the setup code is gone from the Secret, the passwords stay"

    # Moving an install into the cluster: a 2.4 install with SQLite (the package's API, the simulator), stopped, then
    # migrate-database through a port-forward to MySQL. Into a scratch database here; the guide's is meshcore, before
    # the app first starts.
    $old = "$work/old-install"
    New-Item -ItemType Directory -Force -Path $old | Out-Null
    $api = Join-Path $stage "api/MeshCore.Api"
    chmod +x $api
    $oldEnv = @{ MeshCore__Connection = "simulator"; MeshCore__DataDirectory = $old; MeshCore__ConsoleChat = "false"
        Kestrel__Endpoints__Local__Url = "http://127.0.0.1:25091"; Kestrel__Endpoints__Internal__Url = "http://127.0.0.1:25092" }
    foreach ($k in $oldEnv.Keys) { Set-Item "env:$k" $oldEnv[$k] }
    $processes.old = Start-Process $api -WorkingDirectory (Split-Path $api) -PassThru `
        -RedirectStandardOutput "$work/old-api.log" -RedirectStandardError "$work/old-api.err"
    Wait-Until "the old install (SQLite) is up" 60 { (Invoke-RestMethod "http://127.0.0.1:25091/healthz" -TimeoutSec 5).database -eq "Ready" }
    $oldAdmin = @{ username = "old-admin"; password = "Pw-" + (New-Secret 12) }
    Invoke-RestMethod "http://127.0.0.1:25091/api/v1/auth/setup" -Method Post -ContentType "application/json" -Body ($oldAdmin | ConvertTo-Json) -TimeoutSec 10 | Out-Null
    /bin/kill -TERM $processes.old.Id
    $processes.old.WaitForExit(30000) | Out-Null
    $processes.Remove("old")
    & $mysqlRoot "CREATE DATABASE meshcore_moved; GRANT ALL ON meshcore_moved.* TO 'meshcore'@'%';" | Out-Null
    $processes.mysql = Start-Process kubectl -ArgumentList @("-n", "meshcore", "port-forward", "svc/meshcore-mysql", "23306:3306") -PassThru `
        -RedirectStandardOutput "$work/mysql-forward.log" -RedirectStandardError "$work/mysql-forward.err"
    Start-Sleep -Seconds 3
    $migrate = ($databasePassword | & $api migrate-database --to MySql --connection "Server=127.0.0.1;Port=23306;Database=meshcore_moved;User=meshcore" --password-stdin 2>&1) -join "`n"
    $code = $LASTEXITCODE
    foreach ($k in $oldEnv.Keys) { Remove-Item "env:$k" }
    Write-Host $migrate
    Assert-That ($code -eq 0 -and (& $mysqlRoot "SELECT COUNT(*) FROM meshcore_moved.Users;") -eq "1") "migrate-database moves an install's data and users into the cluster's MySQL through kubectl port-forward"

    Write-Host "Cluster test passed"
} catch {
    Show-Diagnostics
    throw
} finally {
    foreach ($process in $processes.Values) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
}
