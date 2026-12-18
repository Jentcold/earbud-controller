# Builds bin\EarbudInfo.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path "$fw\csc.exe")) { $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
if (-not (Test-Path "$fw\csc.exe")) { throw 'csc.exe not found. .NET Framework 4.x is required.' }

$refs = 'System.Runtime.WindowsRuntime', 'System.Runtime', 'System.Threading.Tasks', 'System.Core', 'System.Runtime.InteropServices.WindowsRuntime',
        'System.ObjectModel', 'System.Windows.Forms', 'System.Drawing' | ForEach-Object { "/r:$fw\$_.dll" }
$refs += Get-ChildItem (Join-Path $env:WINDIR 'System32\WinMetadata\*.winmd') | ForEach-Object { "/r:$($_.FullName)" }

$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $bin | Out-Null
& "$fw\csc.exe" /nologo /optimize /target:winexe "/out:$bin\EarbudInfo.exe" "/win32icon:$root\assets\EarbudInfo.ico" $refs "$root\src\EarbudInfo.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
Copy-Item "$root\src\App.config" "$bin\EarbudInfo.exe.config" -Force
Copy-Item "$root\assets\EarbudInfo.ico" $bin -Force
Write-Host "Built $bin\EarbudInfo.exe"
