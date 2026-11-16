$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destination = Join-Path $projectRoot 'dist'
dotnet publish (Join-Path $projectRoot 'XiaomiOcr.csproj') -c Release -r win-x64 --self-contained false -o $destination
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
$runtime = Join-Path $projectRoot 'runtime'
if (Test-Path -LiteralPath $runtime) {
    foreach ($sourceFile in (Get-ChildItem -LiteralPath $runtime -Recurse -File)) {
        $relativePath = $sourceFile.FullName.Substring($runtime.Length).TrimStart('\')
        $targetFile = Join-Path (Join-Path $destination 'runtime') $relativePath
        if ((Test-Path -LiteralPath $targetFile) -and (Get-FileHash -LiteralPath $sourceFile.FullName).Hash -eq (Get-FileHash -LiteralPath $targetFile).Hash) { continue }
        New-Item -ItemType Directory -Path ([IO.Path]::GetDirectoryName($targetFile)) -Force | Out-Null
        Copy-Item -LiteralPath $sourceFile.FullName -Destination $targetFile -Force
    }
}
Write-Host "Application: $destination\XiaomiOcr.exe"
