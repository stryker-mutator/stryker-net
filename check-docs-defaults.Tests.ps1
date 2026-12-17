#Requires -PSEdition Core
#Requires -Version 7

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert-Check([string]$name, [int]$exitCode, [string[]]$expectedSummary) {
    Set-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ''
    $output = pwsh -NoProfile -File "$PSScriptRoot/check-docs-defaults.ps1" -RepoRoot $root -CI 2>&1
    $actualExitCode = $LASTEXITCODE
    $summary = Get-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Raw
    if ($actualExitCode -ne $exitCode) {
        throw "${name}: expected exit $exitCode, got $actualExitCode.`n$($output -join "`n")"
    }
    foreach ($text in $expectedSummary) {
        if (-not $summary.Contains($text)) {
            throw "${name}: missing '$text' in summary.`n$summary`n$($output -join "`n")"
        }
    }
    Write-Host "[ OK ] $name"
}

$root = (New-Item -ItemType Directory -Path (Join-Path ([System.IO.Path]::GetTempPath()) "docs-defaults-$([guid]::NewGuid())")).FullName
$previousSummary = $env:GITHUB_STEP_SUMMARY
try {
    $env:GITHUB_STEP_SUMMARY = Join-Path $root 'summary.md'
    $inputs = New-Item -ItemType Directory -Path (Join-Path $root 'src/Stryker.Configuration/Options/Inputs') -Force
    $cli = New-Item -ItemType Directory -Path (Join-Path $root 'src/Stryker.CLI/Stryker.CLI') -Force
    $docs = New-Item -ItemType Directory -Path (Join-Path $root 'docs')
    Set-Content -LiteralPath "$docs/configuration.md" -Value @'
### `thresholds`
Default: `{ high: 80, low: 60, break: 0 }`
### `dashboard-url`
Default: `https://example.org`
### `mutate`
Default: `**/*`
### `config-file`
Default: `stryker-config.json`
'@
    Set-Content -LiteralPath "$inputs/ThresholdHighInput.cs" -Value 'public override int? Default => 80;'
    Set-Content -LiteralPath "$inputs/ThresholdLowInput.cs" -Value 'public override int? Default => 60;'
    Set-Content -LiteralPath "$inputs/ThresholdBreakInput.cs" -Value 'public override int? Default => 0;'
    $url = @'
public static readonly string DefaultUrl = "https://example.org"; // overridable URL
public override string Default => DefaultUrl;
'@
    $mutate = @'
private readonly string _defaultInput = "**/*";
public override IEnumerable<string> Default => new List<string> { _defaultInput };
'@
    $fallback = 'private readonly string[] _defaultConfigFileNames = ["stryker-config.json", "stryker-config.yml"];'
    Set-Content -LiteralPath "$inputs/DashboardUrlInput.cs" -Value $url
    Set-Content -LiteralPath "$inputs/MutateInput.cs" -Value $mutate
    Set-Content -LiteralPath "$cli/ConfigBuilder.cs" -Value $fallback
    Assert-Check 'Supported defaults' 0 '**0** mismatch(es)'

    Set-Content -LiteralPath "$inputs/DashboardUrlInput.cs" -Value $url.Replace('"https://example.org";', '"https://example.org" + "/v2";')
    Set-Content -LiteralPath "$inputs/MutateInput.cs" -Value $mutate.Replace('"**/*";', '"**/*" + ".cs";')
    Set-Content -LiteralPath "$cli/ConfigBuilder.cs" -Value $fallback.Replace('"stryker-config.json"', '"stryker-config.json" + ".bak"')
    Set-Content -LiteralPath "$inputs/ThresholdHighInput.cs" -Value 'public override int? Default => Environment.ProcessorCount;'
    Remove-Item -LiteralPath "$inputs/ThresholdLowInput.cs"
    Assert-Check 'Unsupported expressions and missing threshold' 1 @(
        '**4** mismatch(es)',
        'high=<unresolvable>, low=<missing>, break=0',
        '| dashboard-url |',
        '| mutate |'
    )
} finally {
    $env:GITHUB_STEP_SUMMARY = $previousSummary
    Remove-Item -LiteralPath $root -Recurse -Force
}
