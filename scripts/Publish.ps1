$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$releaseRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot 'bin\Release\net8.0-windows\win-x64'))
$destination = [IO.Path]::GetFullPath((Join-Path $releaseRoot 'publish'))
if (-not $destination.StartsWith($releaseRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Publish destination is outside the Release output directory: $destination"
}
# 发布前清空固定目标目录，避免旧的运行时工具或预览文件残留。
if (Test-Path -LiteralPath $destination) {
    Remove-Item -LiteralPath $destination -Recurse -Force
}
dotnet publish (Join-Path $projectRoot 'XiaomiOcr.csproj') -c Release -r win-x64 --self-contained false -o $destination
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
Write-Host "Application: $destination\XiaomiOcr.exe"
