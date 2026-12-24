<#
.SYNOPSIS
Runs the Unity tests of the package in unity/TestProject.

.DESCRIPTION
Exit codes: 0 - no test failed, 1 - some tests failed or were inconclusive, 2 - the tests did not run.
Skipped tests do not change the exit code; they are listed with their reasons.
The editor is taken from UNITY_EDITOR_PATH or, if it is not set, from Unity Hub by the project version.

.PARAMETER Filter
Test name or regular expression, as in Unity's -testFilter.

.PARAMETER Windowed
Starts the editor with a window, for tests that take screenshots.

.PARAMETER Desktop
Number of the Windows virtual desktop (1-based) for the windows of the editor, so that windows the tests open
do not appear on the desktop you work on. 0 (default) leaves them where Windows puts them.
Done by Assets/Editor/TestDesktop.cs of the test project through UAB_TEST_DESKTOP.
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('EditMode', 'PlayMode')]
    [string]$Platform,
    [string]$Filter,
    [switch]$Windowed,
    [ValidateRange(0, 64)]
    [int]$Desktop = 0,
    [int]$TimeoutMinutes = 30
)

# Keep this file ASCII-only: Windows PowerShell reads files without a BOM in the ANSI code page.
$ErrorActionPreference = 'Stop'

function Stop-WithError([string]$Message) {
    Write-Host "ERROR: $Message" -ForegroundColor Red
    exit 2
}

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'unity\TestProject'
$artifacts = Join-Path $root 'artifacts'
$results = Join-Path $artifacts "unity-$Platform.xml"
$log = Join-Path $artifacts "unity-$Platform.log"

$versionFile = Join-Path $project 'ProjectSettings\ProjectVersion.txt'
$version = [regex]::Match((Get-Content -Raw $versionFile), 'm_EditorVersion:\s*(\S+)').Groups[1].Value
$unity = $env:UNITY_EDITOR_PATH
if (-not $unity) {
    $unity = Join-Path $env:ProgramFiles "Unity\Hub\Editor\$version\Editor\Unity.exe"
}
if (-not (Test-Path -LiteralPath $unity)) {
    Stop-WithError "Unity $version not found at '$unity'. Install it in Unity Hub or set UNITY_EDITOR_PATH."
}

New-Item -ItemType Directory -Force $artifacts | Out-Null
foreach ($old in $results, $log) {
    if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old }
}

# No -quit: with -runTests the editor exits by itself, and -quit would stop it before the tests.
$arguments = @('-projectPath', $project, '-runTests', '-testPlatform', $Platform, '-testResults', $results, '-logFile', $log)
if (-not $Windowed) { $arguments = @('-batchmode') + $arguments }
if ($Filter) { $arguments += @('-testFilter', $Filter) }
$commandLine = ($arguments | ForEach-Object { if ($_ -match '[\s;&|]') { '"' + $_ + '"' } else { $_ } }) -join ' '

Write-Host "Unity $version, $Platform tests"
# Not Start-Process -Wait: it also waits for child processes, such as the licensing client.
# The editor inherits the environment of this process.
$previousDesktop = $env:UAB_TEST_DESKTOP
$env:UAB_TEST_DESKTOP = if ($Desktop -gt 0) { [string]$Desktop } else { $null }
try {
    $process = Start-Process -FilePath $unity -ArgumentList $commandLine -PassThru
}
finally {
    $env:UAB_TEST_DESKTOP = $previousDesktop
}
$null = $process.Handle # without this ExitCode stays empty
if (-not $process.WaitForExit($TimeoutMinutes * 60000)) {
    $process.Kill()
    Stop-WithError "Unity did not finish in $TimeoutMinutes minutes. Log: $log"
}

if (-not (Test-Path -LiteralPath $results)) {
    # Only known lines are shown: the log may contain the access token of Unity Hub.
    $lines = @()
    if (Test-Path -LiteralPath $log) { $lines = @(Get-Content -LiteralPath $log -Encoding UTF8) }

    $compileErrors = @($lines | Where-Object { $_ -match 'error CS\d+' } | Select-Object -Unique)
    if ($compileErrors.Count -gt 0) {
        $compileErrors | ForEach-Object { Write-Host $_ }
        Stop-WithError 'The project does not compile.'
    }
    if ($lines -match 'No valid Unity Editor license found') {
        Stop-WithError 'No active Unity license. Sign in to Unity Hub, then check Settings > Licenses.'
    }
    if ($lines -match 'another Unity instance is running with this project open') {
        Stop-WithError "The project is open in another Unity editor. Close it and run again: $project"
    }
    Stop-WithError "Unity exited with code $($process.ExitCode) and wrote no results. Log: $log"
}

$xml = New-Object System.Xml.XmlDocument
$xml.Load($results)
$run = $xml.DocumentElement
foreach ($case in $xml.SelectNodes("//test-case[@result='Failed']")) {
    Write-Host "FAILED $($case.GetAttribute('fullname'))" -ForegroundColor Red
    foreach ($part in 'failure/message', 'failure/stack-trace') {
        $node = $case.SelectSingleNode($part)
        if ($node) { Write-Host $node.InnerText.Trim() }
    }
}

# Such tests have checked nothing, so they must not go unnoticed.
$inconclusiveCases = @($xml.SelectNodes("//test-case[@result='Inconclusive']"))
$skippedCases = @($xml.SelectNodes("//test-case[@result='Skipped']"))
foreach ($case in $inconclusiveCases + $skippedCases) {
    $isSkipped = $case.GetAttribute('result') -eq 'Skipped'
    $reason = $case.SelectSingleNode('reason/message')
    $text = if ($reason) { $reason.InnerText.Trim() } else { 'no reason given' }
    Write-Host "$($case.GetAttribute('result').ToUpperInvariant()) $($case.GetAttribute('fullname')): $text" -ForegroundColor $(if ($isSkipped) { 'Yellow' } else { 'Red' })
}

$total = [int]$run.GetAttribute('total')
$failed = [int]$run.GetAttribute('failed')
$inconclusive = $inconclusiveCases.Count
$skipped = $skippedCases.Count
Write-Host "Total: $total, passed: $($run.GetAttribute('passed')), failed: $failed, inconclusive: $inconclusive, skipped: $skipped"
if ($total -eq 0) { Stop-WithError 'No tests were found. Check -Filter and -Platform.' }
if ($skipped -gt 0) { Write-Host "WARNING: $skipped tests were skipped and have checked nothing. Their reasons are above." -ForegroundColor Yellow }
if ($failed -gt 0 -or $inconclusive -gt 0) { exit 1 }
if ($process.ExitCode -ne 0) { Stop-WithError "All tests passed, but Unity exited with code $($process.ExitCode). Log: $log" }
exit 0
