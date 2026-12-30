param(
    [Parameter(Mandatory)][string]$BaselinePrefix,
    [Parameter(Mandatory)][string]$CandidatePrefix,
    [ValidateRange(1, 100)][int]$Runs = 3
)

$ErrorActionPreference = 'Stop'
$referenceImage = (Get-FileHash -LiteralPath "$($BaselinePrefix)1.png").Hash
$referenceText = (Get-FileHash -LiteralPath "$($BaselinePrefix)1.md").Hash
$referenceTokens = $null

foreach ($prefix in @($BaselinePrefix, $CandidatePrefix)) {
    $rates = foreach ($i in 1..$Runs) {
        $path = "$prefix$i"
        if ((Get-FileHash -LiteralPath "$path.png").Hash -ne $referenceImage) {
            throw "Input mismatch: $path.png"
        }
        if ((Get-FileHash -LiteralPath "$path.md").Hash -ne $referenceText) {
            throw "OCR text mismatch: $path.md"
        }

        # 仅取逐词生成耗时，排除 prompt eval time 和模型加载时间。
        $lines = Get-Content -LiteralPath "$path.log"
        $timings = @($lines | Where-Object { $_ -match '\|\s+eval time\s*=' })
        if ($timings.Count -ne 1 -or !($lines -match 'truncated = 0\b')) {
            throw "Expected one complete inference: $path.log"
        }
        if ($timings[0] -notmatch '=\s*[\d.]+ ms /\s*(\d+) tokens .*?([\d.]+) tokens per second') {
            throw "Unrecognized timing: $path.log"
        }
        if ($null -eq $referenceTokens) { $referenceTokens = $Matches[1] }
        if ($Matches[1] -ne $referenceTokens) { throw "Token count mismatch: $path.log" }
        [double]::Parse($Matches[2], [Globalization.CultureInfo]::InvariantCulture)
    }

    $sorted = @($rates | Sort-Object)
    $middle = [int][Math]::Floor($Runs / 2)
    $median = ($sorted[$middle] + $sorted[$Runs - 1 - $middle]) / 2
    [pscustomobject]@{
        Prefix = $prefix
        Tokens = $referenceTokens
        TokensPerSecond = $rates -join ', '
        Median = $median
    }
}
