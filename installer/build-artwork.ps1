# 用主程序原图生成透明圆角横幅，留白区交给 Inno 的深浅色背景绘制。
# 画布与 setup.iss 中 497 × 138%、360 × 126% 的客户区比例一致。
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$source = [Drawing.Image]::FromFile((Join-Path $PSScriptRoot '..\src\AdofaiModManager\Assets\aurora.jpg'))
$image = [Drawing.Bitmap]::new(1372, 908)
$g = [Drawing.Graphics]::FromImage($image)
$clip = [Drawing.Drawing2D.GraphicsPath]::new()
$shade = [Drawing.Drawing2D.LinearGradientBrush]::new(
    [Drawing.Point]::new(40, 0), [Drawing.Point]::new(830, 0),
    [Drawing.Color]::FromArgb(168, 8, 16, 38), [Drawing.Color]::FromArgb(0, 8, 16, 38))
try {
    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $clip.AddArc(40, 36, 64, 64, 180, 90)
    $clip.AddArc(1268, 36, 64, 64, 270, 90)
    $clip.AddArc(1268, 424, 64, 64, 0, 90)
    $clip.AddArc(40, 424, 64, 64, 90, 90)
    $clip.CloseFigure()
    $g.SetClip($clip)
    $g.DrawImage($source, [Drawing.Rectangle]::new(40, 36, 1292, 452), 0, 95, 1774, 621, [Drawing.GraphicsUnit]::Pixel)
    $g.FillRectangle($shade, 40, 36, 790, 452)
    $image.Save((Join-Path $PSScriptRoot '..\dist\aurora-wizard.png'), [Drawing.Imaging.ImageFormat]::Png)
}
finally {
    $shade.Dispose()
    $clip.Dispose()
    $g.Dispose()
    $image.Dispose()
    $source.Dispose()
}
