$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assetDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\Assets'))
New-Item -ItemType Directory -Path $assetDirectory -Force | Out-Null

# Render the editable SVG design as native vector primitives at every icon size.
function New-IconBitmap([int]$Size) {
    $bitmap = New-Object System.Drawing.Bitmap($Size, $Size)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $graphics.Clear([System.Drawing.Color]::Transparent)
    $graphics.ScaleTransform(($Size / 512.0), ($Size / 512.0))
    $teal = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#007F7B'))
    $paper = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#F7FCFB'))
    $fold = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#AFDDD5'))
    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $tile.AddArc(24,24,224,224,180,90); $tile.AddArc(264,24,224,224,270,90)
    $tile.AddArc(264,264,224,224,0,90); $tile.AddArc(24,264,224,224,90,90); $tile.CloseFigure()
    $graphics.FillPath($teal,$tile)
    $document = New-Object System.Drawing.Drawing2D.GraphicsPath
    $document.AddLine(174,100,296,100); $document.AddLine(296,100,354,158)
    $document.AddLine(354,158,354,388); $document.AddBezier(354,388,354,404,346,412,330,412)
    $document.AddLine(330,412,182,412); $document.AddBezier(182,412,166,412,158,404,158,388)
    $document.AddLine(158,388,158,124); $document.AddBezier(158,124,158,108,162,100,174,100)
    $document.CloseFigure(); $graphics.FillPath($paper,$document)
    $foldPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $foldPath.AddLine(296,100,296,140); $foldPath.AddBezier(296,140,296,152,302,158,314,158)
    $foldPath.AddLine(314,158,354,158); $foldPath.CloseFigure(); $graphics.FillPath($fold,$foldPath)
    $textPen = New-Object System.Drawing.Pen($teal,16)
    $mintPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#8EE3CF'),16)
    $scanPen = New-Object System.Drawing.Pen([System.Drawing.ColorTranslator]::FromHtml('#F8C573'),16)
    foreach ($pen in @($textPen,$mintPen,$scanPen)) { $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round' }
    $graphics.DrawLine($textPen,192,190,278,190); $graphics.DrawLine($textPen,192,224,256,224)
    $graphics.DrawLine($textPen,192,300,308,300); $graphics.DrawLine($textPen,192,334,280,334)
    foreach ($corner in @(@(128,160,104,160,104,200),@(384,160,408,160,408,200),@(104,312,104,352,128,352),@(408,312,408,352,384,352))) {
        $graphics.DrawLines($mintPen,[System.Drawing.PointF[]]@(
            (New-Object System.Drawing.PointF($corner[0],$corner[1])),
            (New-Object System.Drawing.PointF($corner[2],$corner[3])),
            (New-Object System.Drawing.PointF($corner[4],$corner[5]))))
    }
    $graphics.DrawLine($scanPen,112,264,400,264)
    foreach ($resource in @($graphics,$teal,$paper,$fold,$tile,$document,$foldPath,$textPen,$mintPen,$scanPen)) { $resource.Dispose() }
    return $bitmap
}

$preview = New-IconBitmap 512
$preview.Save((Join-Path $assetDirectory 'app-icon.png'),[System.Drawing.Imaging.ImageFormat]::Png)
$preview.Dispose()
$sizes = @(16,20,24,32,40,48,64,128,256)
$images = @()
foreach ($size in $sizes) {
    $bitmap = New-IconBitmap $size
    $memory = New-Object IO.MemoryStream
    $bitmap.Save($memory,[System.Drawing.Imaging.ImageFormat]::Png)
    $images += ,$memory.ToArray()
    $memory.Dispose(); $bitmap.Dispose()
}
$file = [IO.File]::Create((Join-Path $assetDirectory 'app-icon.ico'))
$writer = New-Object IO.BinaryWriter($file)
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $dimension = if ($sizes[$i] -eq 256) { 0 } else { $sizes[$i] }
        $writer.Write([byte]$dimension); $writer.Write([byte]$dimension)
        $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
        $offset += $images[$i].Length
    }
    foreach ($bytes in $images) { $writer.Write([byte[]]$bytes) }
} finally { $writer.Dispose(); $file.Dispose() }
Write-Host "Generated PNG, SVG source and multi-resolution ICO in $assetDirectory"
