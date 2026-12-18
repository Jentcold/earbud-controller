# Installs Earbud Info for the current user: Start menu entry (shows up in Windows search)
# and start with Windows in the tray. Run build.ps1 first, or put this script next to a downloaded EarbudInfo.exe.
$ErrorActionPreference = 'Stop'
$src = if (Test-Path (Join-Path $PSScriptRoot 'bin\EarbudInfo.exe')) { Join-Path $PSScriptRoot 'bin' } else { $PSScriptRoot }
if (-not (Test-Path (Join-Path $src 'EarbudInfo.exe'))) { throw 'EarbudInfo.exe not found. Run build.ps1 first.' }
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Earbud Info'
$exe = Join-Path $dest 'EarbudInfo.exe'

# Close a running copy so it can be replaced
Get-Process EarbudInfo -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
Start-Sleep -Milliseconds 800

New-Item -ItemType Directory -Force $dest | Out-Null
foreach ($f in 'EarbudInfo.exe', 'EarbudInfo.exe.config', 'EarbudInfo.ico') {
  $p = Join-Path $src $f; if (Test-Path $p) { Copy-Item $p $dest -Force }
}

# Start menu shortcut
$lnk = Join-Path ([Environment]::GetFolderPath('Programs')) 'Earbud Info.lnk'
$s = (New-Object -ComObject WScript.Shell).CreateShortcut($lnk)
$s.TargetPath = $exe; $s.WorkingDirectory = $dest; $s.IconLocation = "$exe,0"; $s.Description = 'Earbud battery, controls and quick panel'
$s.Save()

# Start with Windows, in the tray (can be turned off in the app's Settings)
Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'EarbudInfo' -Value "`"$exe`" --tray"

Start-Process $exe -ArgumentList '--tray' -WorkingDirectory $dest
Write-Host "Installed to $dest - it's running in the tray. Press Ctrl+9 for the quick panel."
