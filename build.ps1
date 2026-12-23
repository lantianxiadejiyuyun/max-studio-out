param(
    [string]$Destination = "dist",
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$localSdk = Join-Path $PSScriptRoot '.tools\dotnet\dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localSdk) { $localSdk } else { (Get-Command dotnet -ErrorAction Stop).Source }
$output = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot $Destination))
$project = Join-Path $PSScriptRoot 'src\AudioDsp.Desktop\AudioDsp.Desktop.csproj'
$intermediate = Join-Path $PSScriptRoot 'artifacts'
$notices = Join-Path $output 'Notices'
New-Item -ItemType Directory -Path $output,$intermediate,$notices -Force | Out-Null

function New-AudioDspIcon {
    param([string]$Path)
    Add-Type -AssemblyName PresentationCore,PresentationFramework,WindowsBase
    $sizes = @(16,24,32,48,64,128,256)
    $images = [Collections.Generic.List[byte[]]]::new()
    foreach ($size in $sizes) {
        $surface = [Windows.Media.DrawingVisual]::new()
        $drawing = $surface.RenderOpen()
        $drawing.PushTransform([Windows.Media.ScaleTransform]::new($size / 36.0, $size / 36.0))
        $mint = [Windows.Media.SolidColorBrush]::new([Windows.Media.Color]::FromRgb(85,224,190))
        $ink = [Windows.Media.SolidColorBrush]::new([Windows.Media.Color]::FromRgb(23,30,38))
        $drawing.DrawRoundedRectangle($ink, $null, [Windows.Rect]::new(1,1,34,34), 5, 5)
        $heights = @(7,15,23,12,6)
        for ($index = 0; $index -lt $heights.Count; $index++) {
            $height = $heights[$index]
            $drawing.DrawRoundedRectangle($mint, $null, [Windows.Rect]::new((6 + 5.25 * $index), (18 - $height/2.0), 3, $height), 1.5, 1.5)
        }
        $drawing.Pop()
        $drawing.Close()
        $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($size, $size, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
        $bitmap.Render($surface)
        $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
        $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
        $memory = [IO.MemoryStream]::new()
        $encoder.Save($memory)
        $images.Add($memory.ToArray())
        $memory.Dispose()
    }
    $file = [IO.BinaryWriter]::new([IO.File]::Create($Path))
    try {
        $file.Write([uint16]0)
        $file.Write([uint16]1)
        $file.Write([uint16]$sizes.Count)
        $offset = 6 + 16 * $sizes.Count
        for ($index = 0; $index -lt $sizes.Count; $index++) {
            $file.Write([byte]($sizes[$index] % 256))
            $file.Write([byte]($sizes[$index] % 256))
            $file.Write([uint16]0)
            $file.Write([uint16]1)
            $file.Write([uint16]32)
            $file.Write([int]$images[$index].Length)
            $file.Write([int]$offset)
            $offset += $images[$index].Length
        }
        foreach ($image in $images) { $file.Write($image) }
    } finally { $file.Dispose() }
}

$icon = Join-Path $intermediate 'AudioDSP.ico'
New-AudioDspIcon -Path $icon
$properties = @('-r', 'win-x64', '-p:SelfContained=true', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true', '-p:DebugType=embedded', "-p:AudioDspIcon=$icon")
$source = @()
if ($Offline) { $source = @('--source', (Join-Path $PSScriptRoot '.tools'), '-p:NuGetAudit=false') }
& $dotnet restore $project @properties @source
if ($LASTEXITCODE -ne 0) { throw 'Restore failed.' }
& $dotnet publish $project -c Release --no-restore @properties -o $output
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

$assets = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'src\AudioDsp.Desktop\obj\project.assets.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$packages = @($assets.packageFolders.PSObject.Properties.Name)[0]
foreach ($framework in @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App', 'Microsoft.AspNetCore.App')) {
    $runtime = @($assets.project.frameworks.PSObject.Properties.Value.downloadDependencies | Where-Object { $_.name -eq "$framework.Runtime.win-x64" })[0]
    $version = $runtime.version.TrimStart('[').Split(',')[0].Trim()
    $folder = Join-Path $packages "$framework.Runtime.win-x64\$version"
    Get-ChildItem -LiteralPath $folder -File | Where-Object { $_.Name -match '^(LICENSE|THIRD-PARTY-NOTICES)' } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $notices "$framework-$($_.Name)") -Force
    }
}
$qrLicense = Join-Path $packages 'qrcoder\1.9.0\LICENSE.txt'
Copy-Item -LiteralPath $qrLicense -Destination (Join-Path $notices 'QRCoder.txt') -Force
$naudioLicense = Join-Path $notices 'NAudio.txt'
if (-not (Test-Path -LiteralPath $naudioLicense)) {
    $license = Join-Path $PSScriptRoot 'vendor\NAudio-2.2.1-license.txt'
    if (-not (Test-Path -LiteralPath $license)) { throw 'Missing NAudio license.' }
    Copy-Item -LiteralPath $license -Destination $naudioLicense
}
$manual = Join-Path $PSScriptRoot 'README.md'
if (Test-Path -LiteralPath $manual) { Copy-Item -LiteralPath $manual -Destination $output -Force }
$projectLicense = Join-Path $PSScriptRoot 'LICENSE'
if (-not (Test-Path -LiteralPath $projectLicense)) { throw 'Missing LICENSE.' }
Copy-Item -LiteralPath $projectLicense -Destination $output -Force
$archive = Join-Path $intermediate 'AudioDSP-win-x64.zip'
$releaseFiles = @('AudioDSP.exe', 'README.md', 'LICENSE', 'Notices') | ForEach-Object { Join-Path $output $_ }
Compress-Archive -LiteralPath $releaseFiles -DestinationPath $archive -Force
Get-FileHash -LiteralPath (Join-Path $output 'AudioDSP.exe'),$archive -Algorithm SHA256 | Format-List
