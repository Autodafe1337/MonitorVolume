[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$metadata = Join-Path $env:WINDIR 'System32\WinMetadata\Windows.UI.winmd'
$runtimeRoot = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime.WindowsRuntime'
$runtime = Get-ChildItem -LiteralPath $runtimeRoot -Filter 'System.Runtime.WindowsRuntime.dll' -File -Recurse |
    Select-Object -First 1
if (!(Test-Path -LiteralPath $compiler -PathType Leaf) -or
    !(Test-Path -LiteralPath $metadata -PathType Leaf) -or !$runtime) {
    throw 'The 64-bit .NET Framework compiler or Windows runtime metadata is missing.'
}

$build = Join-Path $PSScriptRoot 'build'
New-Item -ItemType Directory -Path $build -Force | Out-Null
$output = Join-Path $build 'MonitorVolume.exe'
$manifest = Join-Path $PSScriptRoot 'MonitorVolume.manifest'
$source = Join-Path $PSScriptRoot 'MonitorVolume.cs'
$compilerArgs = @(
    '/nologo', '/target:winexe', '/optimize+', '/warn:4', '/warnaserror+'
    '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:Microsoft.CSharp.dll'
    "/r:$($runtime.FullName)", "/r:$metadata", "/win32manifest:$manifest", "/out:$output", $source
)
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE."
}
Write-Output $output
