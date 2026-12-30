# Recreate the optional, isolated Russian speech recognition runtime.
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $runtime = Join-Path $PSScriptRoot '.runtime\Scripts\python.exe'
    if (-not (Test-Path -LiteralPath $runtime -PathType Leaf)) {
        & py -3.11 -m venv .runtime
        if ($LASTEXITCODE -ne 0) { throw 'Python 3.11 x64 is required.' }
    }
    & $runtime -m pip install --no-input --disable-pip-version-check --only-binary=:all: numpy==2.4.5 onnxruntime==1.32.0
    if ($LASTEXITCODE -ne 0) { throw 'Failed to install local ONNX Runtime.' }
    & .\tools\Install-TinyASR.ps1 -Python $runtime
    & $runtime -m pip check
    if ($LASTEXITCODE -ne 0) { throw 'Incompatible speech dependencies.' }
} finally {
    Pop-Location
}
