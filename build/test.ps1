<#
.SYNOPSIS
    Runs all tests in Release. On GitHub Actions, each failing test also becomes an error annotation
    (test name + message), which anyone can read on the run page or through the public API, without signing in.

.PARAMETER Path
    What to test: the whole solution (default), or one test project.

.EXAMPLE
    ./build/test.ps1

.EXAMPLE
    ./build/test.ps1 tests/MeshCore.Security.Tests
#>
param([string] $Path = "MeshCore.slnx")
$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
Set-Location (Split-Path $PSScriptRoot -Parent)
# Whatever stops this script also becomes an annotation, so a failure is never silent on GitHub.
trap {
    if ($env:GITHUB_ACTIONS -eq "true") {
        $text = "$($_.Exception.Message) [$($_.InvocationInfo.PositionMessage)]" -replace '%', '%25' -replace "`r", '' -replace "`n", '%0A'
        Write-Host "::error title=build/test.ps1 stopped::$text"
    }
    break
}

$results = "artifacts/test-results"
Remove-Item $results -Recurse -Force -ErrorAction SilentlyContinue

dotnet --version
# A line on stderr (a test's process writing there, say) must not stop the script: only the exit code counts.
$ErrorActionPreference = "Continue"
$output = dotnet test $Path -c Release --nologo -v q --logger "trx" --results-directory $results 2>&1 | ForEach-Object { "$_" }
$exit = $LASTEXITCODE
$ErrorActionPreference = "Stop"
$output | Write-Host

if ($exit -ne 0 -and $env:GITHUB_ACTIONS -eq "true") {
    # Build errors and test host crashes produce no .trx results: annotate those lines too (first 20, de-duplicated).
    $output | Where-Object { $_ -match ': error [A-Z]+\d+|error MSB|Test host process crashed|The active test run was aborted' } |
        Select-Object -Unique -First 20 | ForEach-Object {
            $text = $_.Trim() -replace '%', '%25' -replace "`r", '' -replace "`n", '%0A'
            Write-Host "::error title=Build or test run error::$text"
        }
    foreach ($trx in Get-ChildItem $results -Filter *.trx -Recurse -ErrorAction SilentlyContinue) {
        [xml] $doc = Get-Content -LiteralPath $trx.FullName -Raw
        foreach ($r in @($doc.TestRun.Results.UnitTestResult) | Where-Object { $_ -and $_.outcome -eq "Failed" }) {
            # Not every failed result has an ErrorInfo (or a Message in it): read them without assuming they exist.
            $info = $r.SelectSingleNode("*[local-name()='Output']/*[local-name()='ErrorInfo']")
            $part = { param($name) if ($info) { $node = $info.SelectSingleNode("*[local-name()='$name']"); if ($node) { $node.InnerText } } }
            $message = "$(& $part 'Message')".Trim()
            $stack = "$(& $part 'StackTrace')".Trim() -split "`n" | Select-Object -First 3
            # Annotation text: newlines must be encoded as %0A.
            $text = (@($message) + $stack) -join "`n" -replace '%', '%25' -replace "`r", '' -replace "`n", '%0A'
            Write-Host "::error title=Test failed: $($r.testName)::$text"
        }
    }
    # Always, so a failure without a failed test (a hang, a crash, a test run that stopped) still says where: each
    # project's result line, and the last lines of the output.
    $summary = @($output | Where-Object { $_ -match '^\s*(Passed|Failed)!|^\s*Failed\s+\S|aborted|crashed|exited with error' } | Select-Object -First 15) +
        @('--- last lines ---') + @($output | Select-Object -Last 15)
    $text = ($summary -join "`n") -replace '%', '%25' -replace "`r", '' -replace "`n", '%0A'
    Write-Host "::error title=Test run summary (exit $exit)::$text"
}
if ($exit -ne 0) { throw "Tests failed (exit $exit)" }
