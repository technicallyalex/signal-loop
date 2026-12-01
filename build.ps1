[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.IO.Compression.FileSystem

$source = Join-Path $PSScriptRoot 'plugin'
$manifest = Get-Content -LiteralPath (Join-Path $source 'manifest.json') -Raw | ConvertFrom-Json
$output = Join-Path $PSScriptRoot 'build'
$bundle = Join-Path $output ($manifest.UUID + '.sdPlugin')
$images = Join-Path $bundle 'images'
if (Test-Path -LiteralPath $bundle) {
    $resolved = Get-Item -LiteralPath $bundle -Force
    if ($resolved.FullName -ne [IO.Path]::GetFullPath($bundle) -or
        ($resolved.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        ((Get-Item -LiteralPath $output -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The generated plug-in folder must be inside the build folder.'
    }
    Remove-Item -LiteralPath $resolved.FullName -Recurse -Force
}
$null = New-Item -ItemType Directory -Path $images -Force
foreach ($file in 'manifest.json', 'inspector.html', 'inspector.css', 'inspector.js') {
    Copy-Item -LiteralPath (Join-Path $source $file) -Destination $bundle
}

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) {
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
$entryPoint = Join-Path $bundle $manifest.CodePath
$sources = @('Program.cs', 'AudioLatency.cs', 'DesktopControl.cs') |
    ForEach-Object { Join-Path $PSScriptRoot ('src/' + $_) }
& $compiler /nologo /target:exe /optimize+ /warnaserror+ /reference:System.Web.Extensions.dll /reference:System.Drawing.dll "/out:$entryPoint" $sources
if ($LASTEXITCODE -ne 0) { throw 'Plugin compilation failed.' }

function Set-LightPhosphor([Drawing.Bitmap]$Bitmap) {
    # Recolor the green glass only. Both themes share the photographed cabinet and rocker.
    $size = $Bitmap.Width
    $mask = [double[]]::new($size * $size)
    for ($y = [int]($size * .13); $y -lt $size * .85; $y++) {
        for ($x = [int]($size * .085); $x -lt $size * .92; $x++) {
            $pixel = $Bitmap.GetPixel($x, $y)
            $green = $pixel.G - [Math]::Max($pixel.R, $pixel.B)
            $mask[$y * $size + $x] = [Math]::Max(0.0, [Math]::Min(1.0, ($green - 1) / 6.0))
        }
    }
    for ($y = [int]($size * .13); $y -lt $size * .85; $y++) {
        for ($x = [int]($size * .085); $x -lt $size * .92; $x++) {
            $i = $y * $size + $x
            $mix = (4 * $mask[$i] + $mask[$i - 1] + $mask[$i + 1] + $mask[$i - $size] + $mask[$i + $size]) / 8
            if ($mix -eq 0) { continue }
            $pixel = $Bitmap.GetPixel($x, $y)
            $highlight = [Math]::Min(1.0, $pixel.G / 85.0)
            $red = [int]($pixel.R + (203 + 40 * $highlight - $pixel.R) * $mix)
            $lime = [int]($pixel.G + (220 + 29 * $highlight - $pixel.G) * $mix)
            $blue = [int]($pixel.B + (181 + 50 * $highlight - $pixel.B) * $mix)
            $Bitmap.SetPixel($x, $y, [Drawing.Color]::FromArgb($pixel.A, $red, $lime, $blue))
        }
    }
}

function Set-DarkPhosphor([Drawing.Bitmap]$Bitmap) {
    # Light the glass as a surface and let its green spill fall off across the cabinet.
    $size = $Bitmap.Width
    for ($y = 0; $y -lt $size; $y++) {
        $v = ($y + .5) / $size
        for ($x = 0; $x -lt $size; $x++) {
            $pixel = $Bitmap.GetPixel($x, $y)
            if ($pixel.A -eq 0) { continue }
            $u = ($x + .5) / $size
            if ($u -gt .82 -and $v -gt .86 -and $pixel.R -gt 75 -and $pixel.R -gt 1.4 * $pixel.G -and $pixel.G -gt $pixel.B) {
                continue
            }
            $dx = [Math]::Abs($u - .5) - .286
            $dy = [Math]::Abs($v - .49) - .252
            $outsideX = [Math]::Max(0.0, $dx)
            $outsideY = [Math]::Max(0.0, $dy)
            $distance = [Math]::Sqrt($outsideX * $outsideX + $outsideY * $outsideY) +
                [Math]::Min(0.0, [Math]::Max($dx, $dy)) - .092
            $glass = [Math]::Max(0.0, [Math]::Min(1.0, (.006 - $distance) / .027))
            $edge = .48 + .52 * (1 - [Math]::Exp(24 * [Math]::Min(0.0, $distance)))
            $hotspot = [Math]::Exp(-17 * [Math]::Pow($u - .67, 2) - 27 * [Math]::Pow($v - .32, 2))
            $field = $glass * $edge * (.982 + .018 * [Math]::Cos(164 * $v))
            $reflectance = (.25 * $pixel.R + .62 * $pixel.G + .13 * $pixel.B) / 255
            $spill = [Math]::Exp(-17 * [Math]::Max(0.0, $distance)) * (.22 + .78 * $reflectance)
            $amber = $reflectance * [Math]::Pow($u, 4) * (1 - $glass)
            $room = (1 - $glass) * (.18 + .12 * [Math]::Exp(-8 * ([Math]::Pow($u - .32, 2) + [Math]::Pow($v - .10, 2))))
            $ivory = $room * $reflectance
            $cabinet = .045 + .095 * $spill + .17 * $glass + $room
            $red = [int]($pixel.R * $cabinet + 15 * $spill + 28 * $amber + 22 * $ivory + $field * (8 + 52 * $hotspot))
            $green = [int]($pixel.G * $cabinet + 60 * $spill + 8 * $amber + 10 * $ivory + $field * (67 + 72 * $hotspot))
            $blue = [int]($pixel.B * $cabinet + 24 * $spill + 2 * $amber + $field * (44 + 18 * $hotspot))
            $Bitmap.SetPixel($x, $y, [Drawing.Color]::FromArgb($pixel.A, $red, $green, $blue))
        }
    }
}

function Write-Icon([string]$Name, [int]$Size, [string]$Style, [Drawing.Image]$Monitor, [switch]$Light) {
    $bitmap = [Drawing.Bitmap]::new($Size, $Size)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $pen = $null
    try {
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.ScaleTransform($Size / 72.0, $Size / 72.0)
        $color = [Drawing.Color]::White

        $layout = $graphics.Save()
        if ($null -ne $Monitor) {
            # Use the approved logo's cabinet and switch at every key state.
            $side = [int]([Math]::Min($Monitor.Width, $Monitor.Height) * 0.925)
            $crop = [Drawing.Rectangle]::new(
                [int](($Monitor.Width - $side) / 2), [int](($Monitor.Height - $side) / 2), $side, $side
            )
            $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $graphics.DrawImage($Monitor, [Drawing.Rectangle]::new(0, 0, 72, 72), $crop, [Drawing.GraphicsUnit]::Pixel)
            $graphics.Flush([Drawing.Drawing2D.FlushIntention]::Sync)
            if ($Light) { Set-LightPhosphor $bitmap }
            else { Set-DarkPhosphor $bitmap }
            $color = if ($Light) { [Drawing.Color]::FromArgb(31, 55, 37) }
                elseif ($Style -eq 'key-check') { [Drawing.Color]::FromArgb(241, 227, 160) }
                else { [Drawing.Color]::FromArgb(229, 255, 182) }
            $graphics.TranslateTransform(23, 5)
            $graphics.ScaleTransform(0.36, 0.36)
        }

        $pen = [Drawing.Pen]::new($color, 4)
        $pen.StartCap = $pen.EndCap = [Drawing.Drawing2D.LineCap]::Round
        $points = [Drawing.PointF[]]::new(81)
        for ($i = 0; $i -lt $points.Length; $i++) {
            $angle = $i * [Math]::PI / 40
            $points[$i] = [Drawing.PointF]::new(
                (36 + 24 * [Math]::Sin($angle)), (36 + 11 * [Math]::Sin(2 * $angle))
            )
        }
        if ($Monitor -and !$Light) {
            foreach ($width in @(19, 12, 7)) {
                $bloom = [Drawing.Pen]::new([Drawing.Color]::FromArgb(24, $color.R, $color.G, $color.B), $width)
                try { $graphics.DrawLines($bloom, $points) }
                finally { $bloom.Dispose() }
            }
        }
        $graphics.DrawLines($pen, $points)
        $graphics.Restore($layout)
        if ($Style -eq 'ready') {
            $font = [Drawing.Font]::new('Segoe UI', 12, [Drawing.FontStyle]::Bold, [Drawing.GraphicsUnit]::Pixel)
            $ink = [Drawing.SolidBrush]::new($color)
            $center = [Drawing.StringFormat]::new()
            try {
                $center.Alignment = $center.LineAlignment = [Drawing.StringAlignment]::Center
                $graphics.TextRenderingHint = [Drawing.Text.TextRenderingHint]::AntiAliasGridFit
                $graphics.DrawString("Press`nto start", $font, $ink, [Drawing.RectangleF]::new(7,23,58,32), $center)
            } finally { $center.Dispose(); $ink.Dispose(); $font.Dispose() }
        }
        $bitmap.Save((Join-Path $images "$Name.png"), [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        if ($null -ne $pen) { $pen.Dispose() }
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

Write-Icon action 20 list
Write-Icon action@2x 40 list
Write-Icon category 28 list
Write-Icon category@2x 56 list
$logoSource = Join-Path $PSScriptRoot 'assets/phosphor-infinity.png'
$glassSource = Join-Path $PSScriptRoot 'assets/phosphor-key-glass.png'
$logo = [Drawing.Image]::FromFile($logoSource)
$glass = $null
try {
    $glass = [Drawing.Image]::FromFile($glassSource)
    Write-Icon key 72 ready $glass
    Write-Icon key@2x 144 ready $glass
    Write-Icon key-live@2x 144 key-live $glass
    Write-Icon key-check@2x 144 key-check $glass
    Write-Icon light-key@2x 144 ready $glass -Light
    Write-Icon light-key-live@2x 144 key-live $glass -Light
    Write-Icon light-key-check@2x 144 key-check $glass -Light
    foreach ($size in @(256, 512)) {
        $name = if ($size -eq 256) { 'plugin.png' } else { 'plugin@2x.png' }
        $tile = [Drawing.Bitmap]::new($size, $size)
        $gfx = [Drawing.Graphics]::FromImage($tile)
        try {
            $gfx.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $gfx.DrawImage($logo, [Drawing.Rectangle]::new(0, 0, $size, $size))
            $tile.Save((Join-Path $images $name), [Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $gfx.Dispose()
            $tile.Dispose()
        }
    }
} finally {
    if ($null -ne $glass) { $glass.Dispose() }
    $logo.Dispose()
}

# Include the .sdPlugin directory at the root, as in Stream Deck's bundled installers.
$installer = Join-Path $output ($manifest.UUID + '.streamDeckPlugin')
$temporary = $installer + '.tmp'
try {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    [IO.Compression.ZipFile]::CreateFromDirectory(
        $bundle, $temporary, [IO.Compression.CompressionLevel]::Optimal, $true
    )
    Move-Item -LiteralPath $temporary -Destination $installer -Force
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
Get-Item -LiteralPath $installer
