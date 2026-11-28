# Builds dist\Xilonen.exe - one portable exe for the .NET Framework 4.8 that ships with Windows 10/11.
# The compiler is Roslyn from any installed .NET SDK (6 or newer); the exe itself needs no SDK or runtime install.
#
#   powershell -ExecutionPolicy Bypass -File build.ps1                         # -> dist\Xilonen.exe
#   powershell -ExecutionPolicy Bypass -File build.ps1 -Source cat.png         # also regenerate assets\xilonen.png/.ico
#   dist\Xilonen.exe --selftest [--online]                                     # -> dist\Xilonen-selftest.log
param([string]$Source)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

$sdkDirs = @("$env:ProgramFiles\dotnet\sdk", "${env:ProgramFiles(x86)}\dotnet\sdk") | Where-Object { Test-Path $_ }
$csc = Get-ChildItem $sdkDirs -Directory -ErrorAction SilentlyContinue |
       Sort-Object { try { [version]($_.Name -replace '-.*$', '') } catch { [version]'0.0' } } -Descending |
       ForEach-Object { Join-Path $_.FullName 'Roslyn\bincore\csc.dll' } | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw 'No .NET SDK found (its C# compiler is used). Install any .NET SDK 6+ from https://dot.net' }
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { $dotnet = "$env:ProgramFiles\dotnet\dotnet.exe" }

$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path "$fw\mscorlib.dll")) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$refs = 'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.Xml', 'System.IO.Compression', 'System.IO.Compression.FileSystem' |
        ForEach-Object { "/r:$fw\$_.dll" }
$common = @('/nologo', '/noconfig', '/nostdlib+', '/langversion:latest', '/optimize+', '/unsafe', '/debug-', '/warn:3', '/deterministic', '/nowarn:1701,1702,8632')

$obj = Join-Path $root 'build'
$dist = Join-Path $root 'dist'
$assets = Join-Path $root 'assets'
New-Item -ItemType Directory -Force $obj, $dist, $assets | Out-Null

# ---- optional: logo from a source image (background removal + 4 colours)
if ($Source) {
    $tool = Join-Path $obj 'LogoTool.exe'
    & $dotnet $csc @common @refs '/target:exe' '/platform:anycpu' "/out:$tool" (Join-Path $root 'tools\LogoTool.cs')
    if ($LASTEXITCODE -ne 0) { throw 'LogoTool compile failed' }
    & $tool make (Resolve-Path $Source) $assets
    if ($LASTEXITCODE -ne 0) { throw 'LogoTool failed' }
}
$png = Join-Path $assets 'xilonen.png'
$ico = Join-Path $assets 'xilonen.ico'
if (-not (Test-Path $png) -or -not (Test-Path $ico)) { throw 'assets\xilonen.png / .ico missing (run with -Source <image>)' }

# ---- the app
$sources = Get-ChildItem (Join-Path $root 'src') -Recurse -Filter *.cs | ForEach-Object { $_.FullName }
$exe = Join-Path $dist 'Xilonen.exe'
& $dotnet $csc @common @refs '/target:winexe' '/platform:anycpu' "/win32icon:$ico" "/resource:$png,xilonen.png" "/out:$exe" @sources
if ($LASTEXITCODE -ne 0) { throw 'compile failed' }
Get-Item $exe | Select-Object FullName, Length, LastWriteTime
