param(
    [ValidateSet('auto', 'cpu', 'vulkan', 'cuda')][string]$Backend = 'vulkan',
    [string]$ModelsDirectory = (Join-Path $PSScriptRoot '..\models')
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$runtimeDirectory = Join-Path $projectRoot 'runtime'
$release = 'b12428'
$packages = @($Backend)
if ($Backend -eq 'auto') {
    $packages = @('vulkan', 'cpu')
    $nvidia = Get-CimInstance Win32_VideoController | Where-Object { $_.PNPDeviceID -match 'VEN_10DE' }
    if ($nvidia) { $packages += 'cuda' }
}
foreach ($package in $packages) {
    # 保留旧版 Vulkan 路径，各后端的同名 DLL 必须隔离。
    $target = $runtimeDirectory
    if ($package -ne 'vulkan') { $target = Join-Path $runtimeDirectory $package }
    $archives = @("llama-$release-bin-win-$package-x64.zip")
    if ($package -eq 'cuda') {
        $archives = @("llama-$release-bin-win-cuda-13.5-x64.zip", "cudart-llama-bin-win-cuda-13.5-x64.zip")
    }
    foreach ($archive in $archives) {
        $zipPath = Join-Path $projectRoot "$archive.download.zip"
        Write-Host "Downloading official llama.cpp $release ($archive)..."
        $url = "https://github.com/ggml-org/llama.cpp/releases/download/$release/$archive"
        Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing -TimeoutSec 600
        Expand-Archive -LiteralPath $zipPath -DestinationPath $target -Force
        Remove-Item -LiteralPath $zipPath
    }
    $license = "https://raw.githubusercontent.com/ggml-org/llama.cpp/$release/LICENSE"
    Invoke-WebRequest -Uri $license -OutFile (Join-Path $target 'LICENSE-llama.cpp.txt') -UseBasicParsing -TimeoutSec 30
    if (-not (Test-Path -LiteralPath (Join-Path $target 'llama-server.exe'))) { throw "Missing server in $target" }
}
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
