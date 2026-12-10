param([switch]$InProcessBuild)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$taskRoot = Split-Path -Parent $PSScriptRoot
Push-Location $taskRoot
$taskTranscript = $false
$taskBuildArgs = @('-m:1', '-p:UseSharedCompilation=false')
$taskBuildMode = 'standard TaskHost'
if ($InProcessBuild) {
    $taskBuildArgs += "-p:CustomBeforeMicrosoftCommonTargets=$taskRoot/scripts/verify-inprocess.targets"
    $taskBuildMode = 'in-process original Microsoft tasks (local IPC compatibility)'
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:TESTINGPLATFORM_TELEMETRY_OPTOUT = '1'
try {
    New-Item -ItemType Directory -Force -Path artifacts | Out-Null
    Start-Transcript -Path artifacts/verify.log -Force | Out-Null
    $taskTranscript = $true
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'BLOCKED: install the official .NET 10 SDK and run this script again.'
    }
    $taskSdk = & dotnet --version
    if ($LASTEXITCODE -ne 0 -or $taskSdk -notlike '10.*') {
        throw "BLOCKED: .NET 10 SDK required. Selected SDK: $taskSdk"
    }
    Write-Host "Verification build mode: $taskBuildMode"
    foreach ($taskGenerated in @('artifacts/test-results', 'artifacts/publish')) {
        if (Test-Path $taskGenerated) { Remove-Item -LiteralPath $taskGenerated -Recurse -Force }
    }
    function Invoke-CheckedDotnet {
        param([string[]]$Arguments)
        & dotnet @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet failed with exit code $LASTEXITCODE. See artifacts/verify.log."
        }
    }
    Invoke-CheckedDotnet -Arguments @('--info')
    Invoke-CheckedDotnet -Arguments @('restore', 'Lavka.slnx', '--locked-mode', '-m:1')
    Invoke-CheckedDotnet -Arguments (@('build', 'Lavka.slnx', '--configuration', 'Release', '--no-restore') + $taskBuildArgs)
    Invoke-CheckedDotnet -Arguments @('run', '--project', 'tests/Lavka.Tests', '--configuration', 'Release', '--no-build', '--',
        '--output', 'Detailed', '--no-ansi', '--progress', 'off', '--show-live-output', 'on',
        '--report-xunit-xml', '--report-xunit-xml-filename', 'lavka-tests.xml', '--results-directory', 'artifacts/test-results')
    Invoke-CheckedDotnet -Arguments (@('publish', 'src/Lavka.Server', '--configuration', 'Release', '--no-restore', '--output', 'artifacts/publish') + $taskBuildArgs)
    Write-Host "PASS: restore, build, executable tests and publish completed. Mode: $taskBuildMode."
    Write-Host 'Browser acceptance is a separate step; see docs/verification/MANUAL_ACCEPTANCE.md.'
}
catch {
    Write-Host $_.Exception.Message
    exit 2
}
finally {
    if ($taskTranscript) { Stop-Transcript | Out-Null }
    Pop-Location
}
