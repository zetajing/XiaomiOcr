$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destination = Join-Path $projectRoot 'bin\Release\net8.0-windows\win-x64\publish'
dotnet publish (Join-Path $projectRoot 'XiaomiOcr.csproj') -c Release -r win-x64 --self-contained false -o $destination
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
Write-Host "Application: $destination\XiaomiOcr.exe"
