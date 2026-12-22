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
    $documentedDefaults = @'
### `thresholds`
Default: `{ high: 80, low: 60, break: 0 }`
### `dashboard-url`
Default: `https://example.org`
### `mutate`
Default: `**/*`
### `config-file`
Default: `stryker-config.json`
### `build-property`
Default: `null`
### `concurrency`
Default: `your number of logical processors / 2`
### `since.enabled`
Default: `null`
### `solution`
Default: `null`
'@
    Set-Content -LiteralPath "$docs/configuration.md" -Value $documentedDefaults
    Set-Content -LiteralPath "$inputs/ThresholdHighInput.cs" -Value 'public override int? Default => 80;'
    Set-Content -LiteralPath "$inputs/ThresholdLowInput.cs" -Value 'public override int? Default => 60;'
    Set-Content -LiteralPath "$inputs/ThresholdBreakInput.cs" -Value 'public override int? Default => 0;'
    Set-Content -LiteralPath "$inputs/BuildPropertiesInput.cs" -Value 'public override IEnumerable<string> Default => [];'
    $concurrency = 'public override int? Default => Math.Max(Environment.ProcessorCount / 2, 1);'
    $since = 'public override bool? Default => false;'
    Set-Content -LiteralPath "$inputs/ConcurrencyInput.cs" -Value $concurrency
    Set-Content -LiteralPath "$inputs/SinceInput.cs" -Value $since
    Set-Content -LiteralPath "$inputs/SolutionInput.cs" -Value 'public override string Default => null;'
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
        '| mutate |',
        '| config-file |'
    )

    Set-Content -LiteralPath "$docs/configuration.md" -Value @'
### `concurrency`
Default: `your number of logical processors / 2.5`
### `since.enabled`
Default: `null`
### `thresholds`
Default: `{ high: 70, high: 80, low: 60, break: 0 }`
### `solution`
Default: `"null"`
'@
    Set-Content -LiteralPath "$inputs/ThresholdHighInput.cs" -Value 'public override int? Default => 80;'
    Set-Content -LiteralPath "$inputs/ThresholdLowInput.cs" -Value 'public override int? Default => 60;'
    Set-Content -LiteralPath "$inputs/SinceInput.cs" -Value $since.Replace('false;', 'false || true;')
    Assert-Check 'Reject partial and ambiguous documented defaults' 1 @(
        '**4** mismatch(es)',
        '| since.enabled | `null` | <missing or unsupported> |',
        '| thresholds |'
    )

    Set-Content -LiteralPath "$docs/configuration.md" -Value @'
### `concurrency`
Default: `your number of logical processors / 2`
'@
    Set-Content -LiteralPath "$inputs/ConcurrencyInput.cs" -Value $concurrency.Replace(', 1)', ', 3)')
    Assert-Check 'Reject a different concurrency formula' 1 '| concurrency | `your number of logical processors / 2` | <missing or unsupported> |'

    Set-Content -LiteralPath "$docs/configuration.md" -Value '# Configuration'
    Assert-Check 'Reject a document with no recognized defaults' 1 '**0** documented defaults against code; **1** mismatch(es)'
} finally {
    $env:GITHUB_STEP_SUMMARY = $previousSummary
    Remove-Item -LiteralPath $root -Recurse -Force
}
