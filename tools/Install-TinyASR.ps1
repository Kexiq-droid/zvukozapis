# Requires the project's Python environment with numpy and onnxruntime.
[CmdletBinding()]
param([string] $Python)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Python) { $Python = Join-Path $root '.runtime\Scripts\python.exe' }
if (-not (Test-Path -LiteralPath $Python -PathType Leaf)) {
    throw "Create the project Python environment first: $Python"
}

$folder = Join-Path $root 'asr\model'
New-Item -ItemType Directory -Force -Path $folder | Out-Null
$revision = '7c3b0d51c51582493be42b03088b0afd0c304f3f'
$source = "https://huggingface.co/istupakov/tinyasr-onnx/resolve/$revision/en-ru-uk"
$files = [ordered]@{
    'config.json'       = @(438,      'B0867DAA581FF96AC12A2130D8E2FDEAFC68BE89049DDC286ECB5450F0289FAE')
    'tokens.json'       = @(38868,    '008F37348AE8075DF2BA0AD6A0772D5A924DFE54DA2C23948D9E34CC4032093D')
    'decoder.int4.onnx' = @(4278911,  'DACA3C56F4C2D6807368D39B694FE90F44B900836D1A097E91CEB5DB7C8F0506')
    'encoder.int4.onnx' = @(42429261, 'F5E1832AAF1B1F02A4FF613545888A101451BBA83308C1190B2796AFD4D75B7E')
    'joiner.int4.onnx'  = @(1622473,  '8553E6E724AE635BB8EF9360FBEA320C79B69F75FBADB8F9830CF3EDB9155CA8')
}

function Test-ModelAsset([string] $FilePath, [long] $Size, [string] $Digest) {
    return (Test-Path -LiteralPath $FilePath -PathType Leaf) -and
        ((Get-Item -LiteralPath $FilePath).Length -eq $Size) -and
        ((Get-FileHash -LiteralPath $FilePath -Algorithm SHA256).Hash -eq $Digest)
}

function Install-ModelAsset([string] $name, [long] $size, [string] $digest, [string] $url) {
    $target = Join-Path $folder $name
    if (-not (Test-ModelAsset $target $size $digest)) {
        $tempPath = Join-Path $folder ([Guid]::NewGuid().ToString('N') + '.part')
        try {
            Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $tempPath -TimeoutSec 300
            if (-not (Test-ModelAsset $tempPath $size $digest)) { throw "Invalid checksum: $name" }
            Move-Item -LiteralPath $tempPath -Destination $target -Force
        } finally {
            if (Test-Path -LiteralPath $tempPath) { Remove-Item -LiteralPath $tempPath }
        }
    }
    Write-Output "Verified $name"
}

foreach ($name in $files.Keys) {
    Install-ModelAsset $name $files[$name][0] $files[$name][1] "$source/$name"
}

$segmentation = 'https://huggingface.co/onnx-community/pyannote-segmentation-3.0/resolve/733a93b6473d019a773298e08cefa686894b1854/onnx/model.onnx'
$embedding = 'https://huggingface.co/Wespeaker/wespeaker-voxceleb-resnet34-LM/resolve/f0c48c298fd835726c27956a5d617bad7115627e/voxceleb_resnet34_LM.onnx'
Install-ModelAsset 'segmentation.onnx' 5986908 '057ee564753071c0b09b5b611648b50ac188d50846bff5f01e9f7bbf1591ea25' $segmentation
Install-ModelAsset 'wespeaker.onnx' 26530309 '7bb2f06e9df17cdf1ef14ee8a15ab08ed28e8d0ef5054ee135741560df2ec068' $embedding

# TinyASR is present upstream but absent from onnx-asr 0.13 on PyPI.
# Pin the complete source snapshot and its digest, including its build hooks.
$version = '0.14.0.dev0+ga4e7ed8'
$commit = 'a4e7ed887a450f79f114956b58f6e77aa42eb470'
$hash = 'd31f20ec4fa901c2055bb501fc317cb825401d3fbecbdc7ea9ccd52d077854f4'
$installed = & $Python -c "from importlib.metadata import distributions; print(next((d.version for d in distributions() if d.name == 'onnx-asr'), ''))"
if ($installed -ne $version) {
    $previous = $env:SETUPTOOLS_SCM_PRETEND_VERSION
    try {
        $env:SETUPTOOLS_SCM_PRETEND_VERSION = $version
        & $Python -m pip install --no-deps --disable-pip-version-check --no-input "https://codeload.github.com/istupakov/onnx-asr/zip/$commit#sha256=$hash"
        if ($LASTEXITCODE -ne 0) { throw 'Failed to build onnx-asr' }
    } finally { $env:SETUPTOOLS_SCM_PRETEND_VERSION = $previous }
}
& $Python -c "import numpy, onnxruntime, onnx_asr.models.tinyasr"
if ($LASTEXITCODE -ne 0) { throw 'Missing runtime dependencies' }
Write-Output 'TinyASR dependencies ready'
