[CmdletBinding()]
param(
    [string] $SWInstall,
    [string] $ZipPath,
    [switch] $Check
)
$ErrorActionPreference = 'Stop'

if (-not $SWInstall) {
    $classes = [Microsoft.Win32.RegistryKey]::OpenBaseKey('ClassesRoot', 'Registry64')
    try {
        $classKey = $classes.OpenSubKey('SldWorks.Application\CLSID')
        if ($classKey) {
            try { $clsid = $classKey.GetValue('') } finally { $classKey.Dispose() }
            $serverKey = $classes.OpenSubKey("CLSID\$clsid\LocalServer32")
            if ($serverKey) {
                try { $registered = $serverKey.GetValue('') } finally { $serverKey.Dispose() }
            }
        }
    } finally {
        $classes.Dispose()
    }
    if ($registered -match '^\s*"?(?<path>.*?\.exe)(?="|\s|$)') {
        $SWInstall = Split-Path -Parent ([Environment]::ExpandEnvironmentVariables($Matches['path']))
    }
}
if (-not $SWInstall -or -not (Test-Path -LiteralPath (Join-Path $SWInstall 'SLDWORKS.exe') -PathType Leaf)) {
    throw 'Set -SWInstall to the folder containing the installed SLDWORKS.exe.'
}
$SWInstall = (Resolve-Path -LiteralPath $SWInstall).ProviderPath
$interopNames = 'sldworks', 'swconst', 'swpublished' | ForEach-Object { "SolidWorks.Interop.$_.dll" }
foreach ($name in $interopNames) {
    if (-not (Test-Path -LiteralPath (Join-Path $SWInstall $name) -PathType Leaf)) {
        throw "The installed SOLIDWORKS folder is missing $name. Set -SWInstall to a complete installation."
    }
}

$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) { throw 'Install Visual Studio Build Tools 2022 with MSBuild and Roslyn.' }
$msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\amd64\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'MSBuild x64 is missing.' }
& $msbuild "$PSScriptRoot\src\RunoutSw.csproj" /restore /t:Rebuild /nologo /verbosity:minimal /p:Configuration=Release "/p:SWInstall=$SWInstall"
if ($LASTEXITCODE -ne 0) { throw 'Runout SW build failed.' }
$compiler = Join-Path (Split-Path -Parent (Split-Path -Parent $msbuild)) 'Roslyn\csc.exe'
$project = [xml](Get-Content -LiteralPath "$PSScriptRoot\src\RunoutSw.csproj" -Raw)
$assembly = "$PSScriptRoot\src\bin\Release\$($project.Project.PropertyGroup.AssemblyName).dll"
if ($Check) {
    & "$PSScriptRoot\checks\check.ps1" -MSBuild $msbuild -RunoutAssembly $assembly
}

$staging = Join-Path ([IO.Path]::GetTempPath()) ('runout-build-' + [Guid]::NewGuid().ToString('N'))
$package = Join-Path $staging 'RunoutSW'
New-Item -ItemType Directory -Path $package -Force | Out-Null
try {
    & $compiler /nologo /optimize /deterministic /debug- /target:winexe /platform:x64 /codepage:65001 /langversion:7.3 "/pathmap:$PSScriptRoot=/_" "/link:$SWInstall\SolidWorks.Interop.sldworks.dll" "/out:$package\RunoutSW.Launcher.exe" "$PSScriptRoot\launcher\Program.cs" "$PSScriptRoot\launcher\InteropSetup.cs" "$PSScriptRoot\src\VersionInfo.cs"
    if ($LASTEXITCODE) { throw 'Launcher build failed.' }
    Copy-Item -LiteralPath $assembly -Destination (Join-Path $package 'RunoutSw.dll')
    $packageFiles = 'INSTALL.txt', 'LICENSE', 'THIRD_PARTY_NOTICES.md'
    $packageFiles | ForEach-Object {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $_) -Destination $package
    }
    if ($ZipPath) {
        Compress-Archive -LiteralPath $package -DestinationPath $ZipPath -Force
        Write-Output "Runout SW ZIP: $ZipPath"
    } else {
        $output = Join-Path $PSScriptRoot 'artifacts\RunoutSW'
        New-Item -ItemType Directory -Force -Path $output | Out-Null
        foreach ($name in $interopNames + @('RunoutSw.pdb', 'RunoutSW.Launcher.pdb')) {
            $obsolete = Join-Path $output $name
            if (Test-Path -LiteralPath $obsolete -PathType Leaf) { Remove-Item -LiteralPath $obsolete -Force }
        }
        Get-ChildItem -LiteralPath $package -File | Copy-Item -Destination $output -Force
        Write-Output "Runout SW launcher: $output\RunoutSW.Launcher.exe"
    }
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    $stagedPath = (Resolve-Path -LiteralPath $staging).ProviderPath
    if ([IO.Path]::GetDirectoryName($stagedPath) + '\' -eq $tempRoot) {
        Remove-Item -LiteralPath $stagedPath -Recurse -Force
    }
}
