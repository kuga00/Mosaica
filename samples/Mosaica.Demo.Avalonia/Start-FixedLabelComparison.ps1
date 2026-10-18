param(
    [ValidateRange(0, 64)][int]$LabelCount = 9,
    [switch]$DifferentText,
    [switch]$ManualReplacement,
    [switch]$GenerateText,
    [string]$StylePath = "$env:USERPROFILE\Downloads\japan-20260806.json",
    [string]$PmTilesPath = "$env:USERPROFILE\Downloads\japan-20260806.pmtiles",
    [string]$AttributionPath = "$env:USERPROFILE\Downloads\japan-20260806.attribution.json"
)
$ErrorActionPreference = 'Stop'
if ($ManualReplacement -and !$DifferentText) { throw 'ManualReplacementはDifferentTextと一緒に指定してください。' }
if ($GenerateText -and !$ManualReplacement) { throw 'GenerateTextはDifferentTextとManualReplacementと一緒に指定してください。' }
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$imagePath = Join-Path $repository 'artifacts\real-label-comparison\ward-retained.png'
if ($GenerateText) {
    $starts = '千代田区'.ToCharArray() | ForEach-Object { [int][Math]::Floor([int]$_ / 256) * 256 } | Sort-Object -Unique
    foreach ($start in $starts) {
        $fontPath = Join-Path (Split-Path $imagePath) "noto-sans-regular-$start-$($start + 255).pbf"
        if (!(Test-Path -LiteralPath $fontPath -PathType Leaf)) { throw "必要なフォントデータがありません: $fontPath" }
    }
}
if ($DifferentText) {
    if ($LabelCount -ne 9) { throw 'DifferentTextはLabelCount 9のみ使用できます。' }
    foreach ($index in 0..8) {
        $variant = Join-Path (Split-Path $imagePath) "text-$index.png"
        if (!(Test-Path -LiteralPath $variant -PathType Leaf)) { throw "必要な文字画像がありません: $variant" }
    }
}
$application = Join-Path $PSScriptRoot 'bin\Release\net10.0\Mosaica.Demo.Avalonia.dll'
$sdkHost = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
foreach ($requiredFile in @($imagePath, $application, $sdkHost, $StylePath, $PmTilesPath, $AttributionPath)) {
    if (!(Test-Path -LiteralPath $requiredFile -PathType Leaf)) { throw "必要なファイルがありません: $requiredFile" }
}
# Does not build. Only starts the verified Release build.
$savedImage = $env:MOSAICA_FIXED_LABEL_IMAGE
$savedMapImage = $env:MOSAICA_FIXED_LABEL_ON_MAP
$savedCount = $env:MOSAICA_FIXED_LABEL_COUNT
$savedDifferentText = $env:MOSAICA_FIXED_LABEL_DIFFERENT_TEXT
$savedManualReplacement = $env:MOSAICA_FIXED_LABEL_MANUAL_REPLACEMENT
$savedFontDirectory = $env:MOSAICA_FIXED_LABEL_FONT_DIRECTORY
try {
    Remove-Item Env:MOSAICA_FIXED_LABEL_IMAGE -ErrorAction SilentlyContinue
    $env:MOSAICA_FIXED_LABEL_ON_MAP = $imagePath
    $env:MOSAICA_FIXED_LABEL_COUNT = [string]$LabelCount
    $env:MOSAICA_FIXED_LABEL_DIFFERENT_TEXT = if ($DifferentText) { '1' } else { '0' }
    $env:MOSAICA_FIXED_LABEL_MANUAL_REPLACEMENT = if ($ManualReplacement) { '1' } else { '0' }
    $env:MOSAICA_FIXED_LABEL_FONT_DIRECTORY = if ($GenerateText) { Split-Path $imagePath } else { $null }
    & $sdkHost $application --style $StylePath --pmtiles $PmTilesPath `
        --attribution-manifest $AttributionPath --source-id openmaptiles `
        --longitude 139.75 --latitude 35.68 --zoom 12
    if ($LASTEXITCODE -ne 0) { throw "確認アプリの終了コード: $LASTEXITCODE" }
} finally {
    $env:MOSAICA_FIXED_LABEL_IMAGE = $savedImage
    $env:MOSAICA_FIXED_LABEL_ON_MAP = $savedMapImage
    $env:MOSAICA_FIXED_LABEL_COUNT = $savedCount
    $env:MOSAICA_FIXED_LABEL_DIFFERENT_TEXT = $savedDifferentText
    $env:MOSAICA_FIXED_LABEL_MANUAL_REPLACEMENT = $savedManualReplacement
    $env:MOSAICA_FIXED_LABEL_FONT_DIRECTORY = $savedFontDirectory
}
