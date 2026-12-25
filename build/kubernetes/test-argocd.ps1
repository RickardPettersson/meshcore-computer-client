<#
.SYNOPSIS
    The Argo CD path of docs/KUBERNETES.md (K-09), in a throwaway kind cluster: Argo CD installed, the Secrets made with
    the guide's commands, then deploy/argocd/application-mysql.yaml and application.yaml applied as the guide says,
    pointing at the commit under test. Checks that both Applications become Synced and Healthy, the pods are ready, and
    the website answers through the ingress.

.DESCRIPTION
    Needs a kind cluster from build/kubernetes/kind.yaml (kubectl pointing at it) and openssl. The images are the ones
    the manifests at that commit name, pulled from ghcr.io (public), so nothing is built here. For CI.
#>
param(
    [Parameter(Mandatory)] [string] $Revision,
    [string] $HostName = "meshcore.test"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
Set-Location $root
$work = Join-Path $root "artifacts/argocd-test"

function Invoke-Native([string] $what, [scriptblock] $block) {
    Write-Host "==> $what"
    & $block
    if ($LASTEXITCODE) { throw "$what failed (exit $LASTEXITCODE)" }
}

function Wait-Until([string] $what, [int] $seconds, [scriptblock] $condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds($seconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        try { if (& $condition) { Write-Host "    ok: $what"; return } } catch { }
        $global:LASTEXITCODE = 0
        Start-Sleep -Seconds 5
    }
    throw "Argo CD test failed: $what (waited $seconds s)"
}

function Get-AppState([string] $name) {
    $sync = kubectl -n argocd get application $name -o jsonpath='{.status.sync.status}' 2>$null
    $health = kubectl -n argocd get application $name -o jsonpath='{.status.health.status}' 2>$null
    $global:LASTEXITCODE = 0
    "$sync/$health"
}

# Downloaded with retries first: a dropped connection to GitHub failed this test now and then (kubectl apply -f <url>
# doesn't retry).
function Get-Manifest([string] $url) {
    $file = Join-Path $work ([IO.Path]::GetFileName($url))
    curl -sSfL --retry 5 --retry-delay 5 --retry-all-errors -o $file $url
    if ($LASTEXITCODE) { throw "Downloading $url failed (exit $LASTEXITCODE)" }
    $file
}

function New-Secret([int] $bytes = 24) { "S" + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes($bytes)).ToLowerInvariant() }

Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path $work | Out-Null
try {
    Invoke-Native "ingress-nginx for kind" {
        kubectl apply -f (Get-Manifest https://raw.githubusercontent.com/kubernetes/ingress-nginx/main/deploy/static/provider/kind/deploy.yaml) | Out-Null
    }
    Invoke-Native "Argo CD" {
        kubectl create namespace argocd | Out-Null
        kubectl apply -n argocd --server-side -f (Get-Manifest https://raw.githubusercontent.com/argoproj/argo-cd/stable/manifests/install.yaml) | Out-Null
    }
    Invoke-Native "Wait for ingress-nginx and Argo CD" {
        kubectl wait -n ingress-nginx --for=condition=ready pod --selector=app.kubernetes.io/component=controller --timeout=300s
        kubectl wait -n argocd --for=condition=available deployment --all --timeout=300s
        kubectl -n argocd rollout status statefulset/argocd-application-controller --timeout=300s
    }

    # The guide's step: the namespace and the Secrets, before Argo CD.
    Invoke-Native "The namespace and Secrets (the guide's commands)" {
        kubectl create namespace meshcore | Out-Null
        kubectl -n meshcore create secret generic meshcore-database `
            --from-literal=password=$(New-Secret) --from-literal=root-password=$(New-Secret) | Out-Null
        kubectl -n meshcore create secret generic meshcore-passwords `
            --from-literal=website-password=$(New-Secret) --from-literal=bridge-password=$(New-Secret) `
            --from-literal=setup-code=$(New-Secret 8) | Out-Null
        openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 2 -subj "/CN=$HostName" `
            -addext "subjectAltName=DNS:$HostName" -keyout "$work/tls.key" -out "$work/tls.crt" 2>&1 | Out-Null
        kubectl -n meshcore create secret tls meshcore-tls --cert "$work/tls.crt" --key "$work/tls.key" | Out-Null
    }

    # The guide's copies of the Applications: the revision under test, and the host name.
    foreach ($file in "application-mysql.yaml", "application.yaml") {
        (Get-Content "deploy/argocd/$file" -Raw) `
            -replace 'targetRevision: .*', "targetRevision: $Revision" `
            -replace 'meshcore\.example\.com', $HostName | Set-Content "$work/$file"
    }
    Invoke-Native "Apply the MySQL Application" { kubectl apply -n argocd -f "$work/application-mysql.yaml" }
    Wait-Until "the MySQL Application is Synced and Healthy" 420 { (Get-AppState meshcore-mysql) -eq "Synced/Healthy" }
    Invoke-Native "Apply the app's Application" { kubectl apply -n argocd -f "$work/application.yaml" }
    Wait-Until "the app's Application is Synced and Healthy" 600 { (Get-AppState meshcore) -eq "Synced/Healthy" }
    Invoke-Native "The pods are ready" {
        kubectl -n meshcore rollout status statefulset/meshcore-api --timeout=120s
        kubectl -n meshcore rollout status deployment/meshcore-web --timeout=120s
    }
    if ($env:GITHUB_ACTIONS) { sudo sh -c "echo '127.0.0.1 $HostName' >> /etc/hosts" }
    Wait-Until "the website answers through the ingress, and its setup page asks for the code" 120 {
        (curl -sk --max-time 10 "https://$HostName/Account/Setup") -match "Setup code"
    }
    kubectl -n argocd get applications | Out-Host
    Write-Host "Argo CD test passed"
} catch {
    kubectl -n argocd get applications -o wide 2>&1 | Out-Host
    $notes = @()
    foreach ($name in "meshcore-mysql", "meshcore") {
        $status = (kubectl -n argocd get application $name -o jsonpath='{.status.sync.status} {.status.health.status} {.status.conditions[*].message} {.status.operationState.message}' 2>&1) -join " "
        $resources = (kubectl -n argocd get application $name -o jsonpath='{range .status.resources[*]}{.kind}/{.name}: {.status} {.health.status} {.health.message}; {end}' 2>&1) -join " "
        Write-Host "---- $name`n$status`n$resources"
        $notes += "application ${name}: $status | $resources"
    }
    kubectl -n meshcore get pods -o wide 2>&1 | Out-Host
    kubectl -n meshcore get events --sort-by=.lastTimestamp 2>&1 | Select-Object -Last 25 | Out-Host
    if ($env:GITHUB_ACTIONS) {
        foreach ($note in $notes) {
            Write-Host "::error title=argocd::$($note.Substring(0, [Math]::Min(1500, $note.Length)).Replace('%', '%25').Replace("`n", '%0A'))"
        }
    }
    $global:LASTEXITCODE = 0
    throw
}
