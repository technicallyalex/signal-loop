[CmdletBinding()]
param([string]$WixDirectory)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$build = Join-Path $root 'build'
$desktop = Join-Path $root 'desktop'
$manifest = Get-Content -LiteralPath (Join-Path $root 'plugin/manifest.json') -Raw | ConvertFrom-Json
$version = ([Version]$manifest.Version).ToString(3)
if (!$WixDirectory) { $WixDirectory = Join-Path $build 'tools/wix314' }
$WixDirectory = (Resolve-Path -LiteralPath $WixDirectory).Path
$candle = Join-Path $WixDirectory 'candle.exe'
$light = Join-Path $WixDirectory 'light.exe'
if (!(Test-Path -LiteralPath $candle) -or !(Test-Path -LiteralPath $light)) {
    throw 'Provide the WiX 3.14.1 binaries folder using -WixDirectory.'
}

& (Join-Path $root 'build.ps1')
$stage = Join-Path $build 'Signal Loop Desktop'
$null = New-Item -ItemType Directory -Path $stage -Force
$exe = Join-Path $stage 'SignalLoop.exe'
$package = Join-Path $build ($manifest.UUID + '.streamDeckPlugin')
Copy-Item -LiteralPath $package -Destination $stage -Force

$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$logo = Join-Path $build ($manifest.UUID + '.sdPlugin/images/plugin.png')
$themeLogos = foreach ($mode in @('dark','light')) {
    $file = Join-Path $root "assets/phosphor-crt-$mode.png"
    $asset = Join-Path $build "desktop-logo-$mode.png"
    $sourceImage = [Drawing.Image]::FromFile($file)
    $bitmap = [Drawing.Bitmap]::new(256,256)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $graphics.DrawImage($sourceImage,[Drawing.Rectangle]::new(0,0,256,256))
        $bitmap.Save($asset,[Drawing.Imaging.ImageFormat]::Png)
    } finally { $graphics.Dispose(); $bitmap.Dispose(); $sourceImage.Dispose() }
    "/resource:$asset,SignalLoop.Logo.$mode.png"
}
$xaml = Join-Path $desktop 'Window.xaml'
$assembly = Join-Path $build 'SignalLoopVersion.cs'
@"
using System.Reflection;
[assembly: AssemblyTitle("Signal Loop")]
[assembly: AssemblyProduct("Signal Loop")]
[assembly: AssemblyVersion("$($manifest.Version)")]
[assembly: AssemblyFileVersion("$($manifest.Version)")]
"@ | Set-Content -LiteralPath $assembly -Encoding utf8

$icon = Join-Path $build 'SignalLoop.ico'
$art = [IO.File]::ReadAllBytes($logo)
$writer = [IO.BinaryWriter]::new([IO.File]::Create($icon))
try {
    foreach ($value in @(0,1,1)) { $writer.Write([uint16]$value) }
    foreach ($value in @(0,0,0,0)) { $writer.Write([byte]$value) }
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]$art.Length)
    $writer.Write([uint32]22)
    $writer.Write($art)
} finally { $writer.Dispose() }

$refs = @('WindowsBase.dll','PresentationCore.dll','PresentationFramework.dll') |
    ForEach-Object { '/reference:' + (Join-Path $framework ('WPF/' + $_)) }
$source = @('src/AcousticMeasurement.cs','src/AudioLatency.cs','src/DesktopControl.cs','desktop/SignalLoopDesktop.cs','desktop/DesktopSettings.cs','desktop/PhosphorPlot.cs','desktop/ReleaseUpdates.cs','desktop/GitHubUpdates.cs','desktop/ControlFrame.cs') |
    ForEach-Object { Join-Path $root $_ }
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /warnaserror+ /reference:System.Xaml.dll /reference:System.Security.dll /reference:System.Web.Extensions.dll /reference:System.Windows.Forms.dll $refs "/win32icon:$icon" "/resource:$xaml,SignalLoop.Window.xaml" $themeLogos "/out:$exe" $assembly $source
if ($LASTEXITCODE -ne 0) { throw 'Desktop compilation failed.' }

$object = Join-Path $build 'SignalLoopSetup.wixobj'
$uiObject = Join-Path $build 'SignalLoopSetupUI.wixobj'
$setup = Join-Path $build "SignalLoop-$version-Setup.msi"
$setupLogo = Join-Path $build 'SignalLoopSetupLogo.bmp'
$sourceImage = [Drawing.Image]::FromFile((Join-Path $build 'desktop-logo-dark.png'))
$bitmap = [Drawing.Bitmap]::new(98,98,[Drawing.Imaging.PixelFormat]::Format24bppRgb)
$graphics = [Drawing.Graphics]::FromImage($bitmap)
try {
    $graphics.Clear([Drawing.Color]::FromArgb(25,29,27))
    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.DrawImage($sourceImage,[Drawing.Rectangle]::new(0,0,98,98))
    $bitmap.Save($setupLogo,[Drawing.Imaging.ImageFormat]::Bmp)
} finally { $graphics.Dispose(); $bitmap.Dispose(); $sourceImage.Dispose() }
& $candle -nologo -arch x64 "-dVersion=$version" "-dPayload=$stage" "-dAppIcon=$icon" -out $object (Join-Path $desktop 'setup.wxs')
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
& $candle -nologo -arch x64 "-I$desktop" "-dSetupLogo=$setupLogo" -out $uiObject (Join-Path $desktop 'setup-ui.wxs')
if ($LASTEXITCODE -ne 0) { throw 'Installer interface compilation failed.' }
& $light -nologo -ext WixUtilExtension -out $setup $object $uiObject
if ($LASTEXITCODE -ne 0) { throw 'MSI packaging failed.' }
$hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($setup + '.sha256', $hash + '  ' + [IO.Path]::GetFileName($setup) + "`r`n",
    [Text.UTF8Encoding]::new($false))
Get-Item -LiteralPath $setup
