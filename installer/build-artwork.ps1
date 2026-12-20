# 在打包时从启动页原图截取双星，避免维护两套图片。BMP 兼容不支持 PNG 的旧版 Inno Setup。
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$dist = Join-Path $PSScriptRoot '..\dist'
$image = [Drawing.Bitmap]::new((Join-Path $PSScriptRoot '..\src\AdofaiModManager\Assets\aurora.jpg'))

function Export-WizardImage([string]$name, [Drawing.Rectangle]$region) {
    $bitmap = $image.Clone($region, [Drawing.Imaging.PixelFormat]::Format24bppRgb)
    try {
        $bitmap.Save((Join-Path $dist $name), [Drawing.Imaging.ImageFormat]::Bmp)
    }
    finally {
        $bitmap.Dispose()
    }
}

try {
    # 横幅留出两颗星的拖尾，完成页沿用 Inno 的 164:314 比例。
    Export-WizardImage 'aurora-banner.bmp' ([Drawing.Rectangle]::new(0, 182, 1774, 470))
    Export-WizardImage 'aurora-finish.bmp' ([Drawing.Rectangle]::new(974, 0, 463, 887))
}
finally {
    $image.Dispose()
}
