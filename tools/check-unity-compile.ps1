<#
.SYNOPSIS
Compiles the assemblies of the package with the compiler of Unity, without starting the editor.

.DESCRIPTION
Takes the compiler arguments that Unity wrote on its last compilation of unity/TestProject
(Library/Bee/artifacts/*/<assembly>.rsp), puts the present list of source files into them and runs the compiler.
The results go to artifacts/compile-check; the Library folder of the project is not changed.
Exit codes: 0 - no errors, 1 - compilation errors, 2 - the check could not run.

What it does not see: a new assembly definition, a new package, changed references or defines of an assembly
(they come from the last compilation by Unity), and anything a test would find. A run of the tests is still needed.

.PARAMETER Assembly
Names of the assemblies to compile, with the assemblies that use them. Without it all assemblies are compiled.
#>
param(
    [string[]]$Assembly
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'unity/TestProject'
$artifacts = Join-Path $project 'Library/Bee/artifacts'

function Fail([string]$message) {
    Write-Host $message
    exit 2
}

if (-not (Test-Path $artifacts)) {
    Fail "No $artifacts : Unity has to compile the project once."
}

$dag = Get-ChildItem $artifacts -Directory |
    Where-Object { Test-Path (Join-Path $_.FullName 'Playwarden.Editor.rsp') } |
    Sort-Object { (Get-Item (Join-Path $_.FullName 'Playwarden.Editor.rsp')).LastWriteTime } -Descending |
    Select-Object -First 1
if ($null -eq $dag) {
    Fail 'No compiler arguments of the package in Library/Bee/artifacts: Unity has to compile the project once.'
}
$dagPrefix = 'Library/Bee/artifacts/' + $dag.Name + '/'

# Assembly definitions and the folders they own. A folder whose name ends with ~ is hidden from Unity.
$definitions = @{}
foreach ($folder in @((Join-Path $root 'unity/com.nonichcreate.playwarden'), (Join-Path $project 'Assets'))) {
    foreach ($file in Get-ChildItem $folder -Recurse -Filter '*.asmdef') {
        if ($file.FullName -match '~[\\/]') { continue }
        $name = (Get-Content $file.FullName -Raw | ConvertFrom-Json).name
        $definitions[$name] = $file.Directory.FullName
    }
}
$folders = @($definitions.Values)

function Sources([string]$folder) {
    $nested = @($folders | Where-Object { $_ -ne $folder -and $_.StartsWith($folder + [IO.Path]::DirectorySeparatorChar) })
    Get-ChildItem $folder -Recurse -Filter '*.cs' | Where-Object {
        $path = $_.FullName
        if ($path -match '~[\\/]' -or $path -match '[\\/]\.') { return $false }
        foreach ($other in $nested) {
            if ($path.StartsWith($other + [IO.Path]::DirectorySeparatorChar)) { return $false }
        }
        return $true
    } | Sort-Object FullName | ForEach-Object { $_.FullName.Replace('\', '/') }
}

$known = @{}
$missing = @()
foreach ($name in $definitions.Keys) {
    $rsp = Join-Path $dag.FullName ($name + '.rsp')
    if (Test-Path $rsp) {
        $known[$name] = @(Get-Content $rsp -Encoding UTF8)
    }
    else {
        $missing += $name
    }
}

# What each assembly uses, among the assemblies of the package.
$uses = @{}
foreach ($name in $known.Keys) {
    $uses[$name] = @()
    foreach ($line in $known[$name]) {
        if ($line.StartsWith('-r:"' + $dagPrefix) -and $line.EndsWith('.ref.dll"')) {
            $used = $line.Substring(4 + $dagPrefix.Length, $line.Length - 4 - $dagPrefix.Length - 9)
            if ($known.ContainsKey($used)) { $uses[$name] += $used }
        }
    }
}

$order = New-Object System.Collections.Generic.List[string]
function Visit([string]$name) {
    if ($order.Contains($name)) { return }
    foreach ($used in $uses[$name]) { Visit $used }
    $order.Add($name)
}
foreach ($name in ($known.Keys | Sort-Object)) { Visit $name }

if ($Assembly) {
    foreach ($name in $Assembly) {
        if (-not $known.ContainsKey($name)) { Fail "Unity has not compiled the assembly $name yet, or there is no such assembly." }
    }
    # The chosen assemblies and everything that uses them, directly or not.
    $chosen = New-Object System.Collections.Generic.HashSet[string]
    foreach ($name in $Assembly) { [void]$chosen.Add($name) }
    foreach ($name in $order) {
        foreach ($used in $uses[$name]) {
            if ($chosen.Contains($used)) { [void]$chosen.Add($name) }
        }
    }
}

$editorData = $null
foreach ($line in $known['Playwarden.Editor']) {
    if ($line -match '"([^"]*/Editor/Data)/') { $editorData = $Matches[1]; break }
}
if ($null -eq $editorData) { Fail 'The compiler arguments do not name the folder of the editor.' }
$dotnet = Join-Path $editorData 'NetCoreRuntime/dotnet.exe'
$compiler = Join-Path $editorData 'DotNetSdkRoslyn/csc.dll'
if (-not (Test-Path $dotnet) -or -not (Test-Path $compiler)) { Fail "No compiler in $editorData." }

$out = Join-Path $root 'artifacts/compile-check'
New-Item -ItemType Directory -Force $out | Out-Null
$outPrefix = $out.Replace('\', '/') + '/'

$compiled = New-Object System.Collections.Generic.HashSet[string]
$failed = @()
$skipped = @()
Push-Location $project
try {
    foreach ($name in $order) {
        if ($Assembly -and -not $chosen.Contains($name)) { continue }
        $broken = @($uses[$name] | Where-Object { $failed -contains $_ -or $skipped -contains $_ })
        if ($broken.Count -gt 0) {
            Write-Host ("SKIPPED {0}: it uses {1}" -f $name, ($broken -join ', '))
            $skipped += $name
            continue
        }

        $lines = New-Object System.Collections.Generic.List[string]
        $sourcesDone = $false
        foreach ($line in $known[$name]) {
            if ($line.StartsWith('-out:')) { $lines.Add('-out:"' + $outPrefix + $name + '.dll"'); continue }
            if ($line.StartsWith('-refout:')) { $lines.Add('-refout:"' + $outPrefix + $name + '.ref.dll"'); continue }
            if ($line.StartsWith('"') -and $line.EndsWith('.cs"')) {
                if (-not $sourcesDone) {
                    foreach ($source in (Sources $definitions[$name])) { $lines.Add('"' + $source + '"') }
                    $sourcesDone = $true
                }
                continue
            }
            if ($line.StartsWith('-r:"' + $dagPrefix) -and $line.EndsWith('.ref.dll"')) {
                $used = $line.Substring(4 + $dagPrefix.Length, $line.Length - 4 - $dagPrefix.Length - 9)
                if ($compiled.Contains($used)) { $lines.Add('-r:"' + $outPrefix + $used + '.ref.dll"'); continue }
            }
            $lines.Add($line)
        }
        if (-not $sourcesDone) {
            foreach ($source in (Sources $definitions[$name])) { $lines.Add('"' + $source + '"') }
        }

        $arguments = Join-Path $out ($name + '.rsp')
        [IO.File]::WriteAllLines($arguments, $lines, (New-Object System.Text.UTF8Encoding($false)))
        $output = & $dotnet $compiler '-nologo' ('@' + $arguments) 2>&1 | ForEach-Object { "$_" }
        $errors = @($output | Where-Object { $_ -match '(^|: )error ' } | Select-Object -Unique)
        if ($LASTEXITCODE -ne 0 -or $errors.Count -gt 0) {
            Write-Host ("FAILED  {0}: {1} error(s)" -f $name, $errors.Count)
            $errors | ForEach-Object { Write-Host ('  ' + $_) }
            if ($errors.Count -eq 0) { $output | Select-Object -Last 5 | ForEach-Object { Write-Host ('  ' + $_) } }
            $failed += $name
        }
        else {
            Write-Host ("OK      {0}" -f $name)
            [void]$compiled.Add($name)
        }
    }
}
finally {
    Pop-Location
}

foreach ($name in $missing) {
    Write-Host ("NOT CHECKED {0}: Unity has not compiled this assembly yet" -f $name)
}
if ($failed.Count -gt 0) { exit 1 }
Write-Host ("Compiled {0} assemblies without errors." -f $compiled.Count)
exit 0
