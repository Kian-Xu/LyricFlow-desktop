Add-Type -AssemblyName System.Drawing
$img = [System.Drawing.Image]::FromFile('MusicPlayer\icon_source.png')
Write-Host ('Size: {0}x{1}' -f $img.Width, $img.Height)
$img.Dispose()
