# Removes Earbud Info: stops it, removes startup entry, Start menu shortcut and the installed files (including its settings).
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Earbud Info'
$exe = Join-Path $dest 'EarbudInfo.exe'
Get-Process EarbudInfo -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Stop-Process -Force
Start-Sleep -Milliseconds 800
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'EarbudInfo' -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'Earbud Info.lnk') -ErrorAction SilentlyContinue
Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'Earbud Info removed.'
