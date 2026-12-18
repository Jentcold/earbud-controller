param([string]$out)
Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$font = 'Segoe Fluent Icons'; try { $ff = New-Object Drawing.FontFamily $font; $ff.Dispose() } catch { $font = 'Segoe MDL2 Assets' }
$pngs = foreach ($s in $sizes) {
  $bmp = New-Object Drawing.Bitmap $s, $s
  $g = [Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'
  $r = $s * 0.28; $d = $r * 2; $p = New-Object Drawing.Drawing2D.GraphicsPath
  $p.AddArc(0, 0, $d, $d, 180, 90); $p.AddArc($s - $d - 0.01, 0, $d, $d, 270, 90)
  $p.AddArc($s - $d - 0.01, $s - $d - 0.01, $d, $d, 0, 90); $p.AddArc(0, $s - $d - 0.01, $d, $d, 90, 90); $p.CloseFigure()
  $g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(30, 215, 96))), $p)
  $f = New-Object Drawing.Font $font, ($s * 0.56), ([Drawing.GraphicsUnit]::Pixel)
  $sf = New-Object Drawing.StringFormat; $sf.Alignment = 'Center'; $sf.LineAlignment = 'Center'
  $g.DrawString([string][char]0xE7F6, $f, [Drawing.Brushes]::Black, (New-Object Drawing.RectangleF 0, ($s * 0.04), $s, $s), $sf)
  $g.Dispose(); $ms = New-Object IO.MemoryStream; $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
  ,$ms.ToArray()
}
$o = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $o
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$off = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $s = $sizes[$i]; $b = if ($s -ge 256) { 0 } else { $s }
  $w.Write([byte]$b); $w.Write([byte]$b); $w.Write([byte]0); $w.Write([byte]0)
  $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$pngs[$i].Length); $w.Write([uint32]$off); $off += $pngs[$i].Length
}
foreach ($pb in $pngs) { $w.Write($pb) }
[IO.File]::WriteAllBytes($out, $o.ToArray())
