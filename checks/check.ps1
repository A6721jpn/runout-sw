param([string]$MSBuild)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path (Split-Path -Parent (Split-Path -Parent $MSBuild)) 'Roslyn\csc.exe'
$output = Join-Path $PSScriptRoot '..\src\bin\Release'
& $compiler /nologo /optimize /platform:x64 /codepage:65001 "/r:$output\RunoutSw.dll" "/out:$output\RunoutSw.Checks.exe" "$PSScriptRoot\GeometryChecks.cs"
if ($LASTEXITCODE) { throw 'Could not compile checks.' }
& "$output\RunoutSw.Checks.exe"
if ($LASTEXITCODE) { throw 'Geometry check failed.' }
