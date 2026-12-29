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
do not appear on the desktop you work on. 0 leaves them where Windows puts them. Without this parameter the
number is taken from the environment variable PWD_TEST_DESKTOP (set it for the machine or the user).
Done by Assets/Editor/TestDesktop.cs of the test project, which acts only when PWD_TEST_RUN is 1.

.PARAMETER Quick
Leaves out the tests of the category Slow; tests marked [Explicit] do not run either. A full run is still needed
at the end of a task: some tests break only together with the slow ones.

.NOTES
When the run ends with a code other than 0 after Unity has started (failed tests, a hang, no or unreadable
results, an error of Unity itself), the log and the results of the run are copied to
artifacts/failed/<yyyyMMdd-HHmmss>-<Platform>/. The 10 newest copies are kept.
#>
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('EditMode', 'PlayMode')]
    [string]$Platform,
    [string]$Filter,
    [switch]$Windowed,
    [ValidateRange(0, 64)]
    [int]$Desktop = 0,
    [switch]$Quick,
    [int]$TimeoutMinutes = 30
)

# Keep this file ASCII-only: Windows PowerShell reads files without a BOM in the ANSI code page.
$ErrorActionPreference = 'Stop'

# Set when Unity has been started: only then there is something to keep of a failed run.
$script:started = $false

# The next run deletes the log, so a copy of a failed one is kept. It stays under artifacts/ (not in git):
# the log may contain the access token of Unity Hub.
function Save-FailedRun {
    try {
        $files = @($log, $results | Where-Object { Test-Path -LiteralPath $_ })
        if ($files.Count -eq 0) {
            Write-Host 'This run has left no log to keep.'
            return
        }
        $failedRoot = Join-Path $artifacts 'failed'
        $folder = Join-Path $failedRoot "$(Get-Date -Format 'yyyyMMdd-HHmmss')-$Platform"
        New-Item -ItemType Directory -Force $folder | Out-Null
        foreach ($file in $files) { Copy-Item -LiteralPath $file -Destination $folder -Force }
        Write-Host "The log of this failed run is kept in: $folder"
    }
    catch {
        # The exit code of the run matters more than the copy.
        Write-Host "WARNING: the log of this run was not copied: $($_.Exception.Message)" -ForegroundColor Yellow
        return
    }
    $old = @(Get-ChildItem -LiteralPath $failedRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d{8}-\d{6}-' } |
        Sort-Object Name -Descending |
        Select-Object -Skip 10)
    foreach ($stale in $old) {
        try { Remove-Item -LiteralPath $stale.FullName -Recurse -Force }
        catch { Write-Host "WARNING: the old copy $($stale.FullName) was not removed: $($_.Exception.Message)" -ForegroundColor Yellow }
    }
}

function Stop-WithError([string]$Message) {
    Write-Host "ERROR: $Message" -ForegroundColor Red
    if ($script:started) { Save-FailedRun }
    exit 2
}

# Any other error is a failure of this script, not of the tests: exit code 2, after the copy of the log.
trap {
    Write-Host "ERROR: $_" -ForegroundColor Red
    if ($script:started) { Save-FailedRun }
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
if ($Quick) {
    # An exclusion (!) never selects a test marked [Explicit]: unlike a filter that only names categories or
    # assemblies, this one runs none of them (AndFilterExtended.IsExplicitMatch of the test framework).
    Write-Host 'Quick run: without the category Slow and the [Explicit] tests.'
    $arguments += @('-testCategory', '!Slow')
}
$commandLine = ($arguments | ForEach-Object { if ($_ -match '[\s;&|]') { '"' + $_ + '"' } else { $_ } }) -join ' '

Write-Host "Unity $version, $Platform tests"
if ($PSBoundParameters.ContainsKey('Desktop')) {
    $testDesktop = if ($Desktop -gt 0) { [string]$Desktop } else { $null }
    $source = '-Desktop'
}
else {
    $testDesktop = $env:PWD_TEST_DESKTOP
    $source = 'PWD_TEST_DESKTOP'
    # TestDesktop.cs ignores anything but a number from 1.
    $number = 0
    if ($testDesktop -and -not ([int]::TryParse($testDesktop, [ref]$number) -and $number -ge 1 -and $number -le 64)) {
        Write-Host "WARNING: PWD_TEST_DESKTOP is '$testDesktop', not a desktop number from 1 to 64; it is ignored." -ForegroundColor Yellow
        $testDesktop = $null
    }
}
if ($testDesktop) { Write-Host "Windows of the editor go to virtual desktop $testDesktop ($source)." }
else { Write-Host 'Windows of the editor stay where Windows puts them.' }
# Not Start-Process -Wait: it also waits for child processes, such as the licensing client.
# The editor inherits the environment of this process.
$previousDesktop = $env:PWD_TEST_DESKTOP
$previousRun = $env:PWD_TEST_RUN
$env:PWD_TEST_DESKTOP = $testDesktop
$env:PWD_TEST_RUN = '1'
try {
    $process = Start-Process -FilePath $unity -ArgumentList $commandLine -PassThru
}
finally {
    $env:PWD_TEST_DESKTOP = $previousDesktop
    $env:PWD_TEST_RUN = $previousRun
}
$script:started = $true
$null = $process.Handle # without this ExitCode stays empty
if (-not $process.WaitForExit($TimeoutMinutes * 60000)) {
    $process.Kill()
    $null = $process.WaitForExit(10000) # the log is copied next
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
try { $xml.Load($results) }
catch { Stop-WithError "The results of Unity cannot be read: $results. Log: $log" }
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
if ($total -eq 0) { Stop-WithError 'No tests were found. Check -Filter and -Platform (and -Quick, which leaves out the category Slow).' }
if ($skipped -gt 0) { Write-Host "WARNING: $skipped tests were skipped and have checked nothing. Their reasons are above." -ForegroundColor Yellow }
if ($failed -gt 0 -or $inconclusive -gt 0) {
    Save-FailedRun
    exit 1
}
if ($process.ExitCode -ne 0) { Stop-WithError "All tests passed, but Unity exited with code $($process.ExitCode). Log: $log" }
exit 0
