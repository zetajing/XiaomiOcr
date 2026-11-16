param(
    [ValidateSet('cpu', 'vulkan')][string]$Backend = 'vulkan',
    [string]$ModelsDirectory = (Join-Path $PSScriptRoot '..\models')
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$runtimeDirectory = Join-Path $projectRoot 'runtime'
$release = 'b12428'
$zipPath = Join-Path $projectRoot "llama-$release-$Backend.zip.download"
$runtimeUrl = "https://github.com/ggml-org/llama.cpp/releases/download/$release/llama-$release-bin-win-$Backend-x64.zip"
Write-Host "Downloading official llama.cpp $release ($Backend)..."
Invoke-WebRequest -Uri $runtimeUrl -OutFile $zipPath -UseBasicParsing -TimeoutSec 300
Expand-Archive -LiteralPath $zipPath -DestinationPath $runtimeDirectory -Force
Invoke-WebRequest -Uri "https://raw.githubusercontent.com/ggml-org/llama.cpp/$release/LICENSE" -OutFile (Join-Path $runtimeDirectory 'LICENSE-llama.cpp.txt') -UseBasicParsing -TimeoutSec 30
Remove-Item -LiteralPath $zipPath
if (-not (Test-Path -LiteralPath (Join-Path $runtimeDirectory 'llama-server.exe'))) { throw 'llama-server.exe missing from archive.' }
New-Item -ItemType Directory -Path $ModelsDirectory -Force | Out-Null
$projectorPath = Join-Path $ModelsDirectory 'Xiaomi-OCR-0.mmproj-bf16.gguf'
$expectedHash = '634d6bc95781ebf4a3f06570a59859fa5082d488db540fd474bc6b4061aec90e'
if (-not (Test-Path -LiteralPath $projectorPath)) {
    $partialPath = "$projectorPath.download"
    Write-Host 'Downloading vision projector (207 MB)...'
    Invoke-WebRequest -Uri 'https://huggingface.co/prithivMLmods/Xiaomi-OCR-0-GGUF/resolve/main/Xiaomi-OCR-0.mmproj-bf16.gguf?download=true' -OutFile $partialPath -UseBasicParsing -SslProtocol Tls12 -TimeoutSec 600
    if ((Get-FileHash -LiteralPath $partialPath -Algorithm SHA256).Hash -ne $expectedHash) { throw 'Projector checksum mismatch; partial download retained.' }
    Move-Item -LiteralPath $partialPath -Destination $projectorPath
}
if ((Get-FileHash -LiteralPath $projectorPath -Algorithm SHA256).Hash -ne $expectedHash) { throw 'Existing projector checksum mismatch; file was not changed.' }
Write-Host "Ready. Runtime: $runtimeDirectory"
Write-Host "Projector: $projectorPath"
Write-Host 'Select your Xiaomi-OCR-0.Q6_K.gguf in the application.'
