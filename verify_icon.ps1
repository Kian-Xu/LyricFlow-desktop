$exe = 'GreenRelease_x64\MusicPlayer.exe'
$ico = 'GreenRelease_x64\AppIcon.ico'
Write-Host 'EXE exists:' (Test-Path $exe)
Write-Host 'ICO exists:' (Test-Path $ico)
Write-Host '---'
Write-Host 'EXE info:'
Get-Item $exe | Format-List Name, Length, LastWriteTime
Write-Host 'ICO info:'
Get-Item $ico | Format-List Name, Length, LastWriteTime
