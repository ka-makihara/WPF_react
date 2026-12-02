[CmdletBinding()]
param(
    [switch] $AllowLiveTransfer,
    [string] $LaunchSettings = (Join-Path $PSScriptRoot 'WpfApp1_cmd\Properties\launchSettings.json'),
    [string] $ResultsRoot = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PeripheralTool\LiveComparisonResults'),
    [switch] $SkipInspectionWorkbook
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $AllowLiveTransfer) { throw 'Reserve LCU_1 and devices 192.168.50.11 and 192.168.50.12 before using -AllowLiveTransfer.' }
$run = Join-Path $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsRoot) `
    ('{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run | Out-Null
Write-Host "Comparison results: $run"
$runner = Join-Path $PSScriptRoot 'Run-LiveFunctionalTests.ps1'
$results = @{}
foreach ($mode in @('Gui', 'Headless')) {
    $parent = Join-Path $run $mode
    & $runner -AllowLiveTransfer -Mode $mode -LaunchSettings $LaunchSettings -ResultsRoot $parent -SkipInspectionWorkbook:$SkipInspectionWorkbook
    $children = @(Get-ChildItem -LiteralPath $parent -Directory)
    if ($children.Count -ne 1) { throw "Expected one $mode results directory." }
    $results[$mode] = $children[0].FullName
}

function Get-Manifest([string] $root, [string] $exclude = '') {
    @(Get-ChildItem -LiteralPath $root -File -Recurse -Force | ForEach-Object {
        $relative = $_.FullName.Substring($root.Length + 1)
        if ($relative -ne $exclude) {
            [pscustomobject]@{ Path = $relative; Hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
        }
    })
}
function Assert-Manifests([string] $first, [string] $second, [string] $exclude = '') {
    if (@(Compare-Object (Get-Manifest $first $exclude) (Get-Manifest $second $exclude) -Property Path, Hash).Count) {
        throw "Files differ between $first and $second."
    }
}
function Assert-Inf([string] $first, [string] $second, [string] $headerPattern, [string] $replacement) {
    [Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance)
    $encoding = [Text.Encoding]::GetEncoding(932)
    $a = [IO.File]::ReadAllLines($first, $encoding)
    $b = [IO.File]::ReadAllLines($second, $encoding)
    if (@($a | Where-Object { $_ -match $headerPattern }).Count -ne 1 -or
        @($b | Where-Object { $_ -match $headerPattern }).Count -ne 1) {
        throw 'Expected timestamp line was not found exactly once in both INF files.'
    }
    $a = @($a | ForEach-Object { $_ -replace $headerPattern, $replacement })
    $b = @($b | ForEach-Object { $_ -replace $headerPattern, $replacement })
    if ($a.Count -ne $b.Count -or [string]::Join("`n", $a) -cne [string]::Join("`n", $b)) {
        throw "INF contents differ between $first and $second."
    }
}
$gui = $results.Gui
$headless = $results.Headless
$inf = 'System3\Program\Peripheral\UpdateCommon.inf'
Assert-Manifests (Join-Path $gui 'original-Fuji') (Join-Path $headless 'original-Fuji')
Assert-Manifests (Join-Path $gui 'update-data') (Join-Path $headless 'update-data')
Assert-Manifests (Join-Path $gui 'device-after') (Join-Path $headless 'device-after') $inf
Assert-Inf (Join-Path $gui "device-after\$inf") (Join-Path $headless "device-after\$inf") `
    '^;UpdateCommon\.inf\(\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}\)$' ';UpdateCommon.inf(timestamp)'
$backupRoots = @()
foreach ($directory in @($gui, $headless)) {
    $infs = @(Get-ChildItem -LiteralPath (Join-Path $directory 'backup') -Filter 'UpdateCommon.inf' -File -Recurse)
    if ($infs.Count -ne 1) { throw "Expected one backup INF in $directory." }
    $backupRoots += $infs[0].Directory.Parent.Parent.Parent.FullName
}
Assert-Manifests $backupRoots[0] $backupRoots[1] $inf
Assert-Inf (Join-Path $backupRoots[0] $inf) (Join-Path $backupRoots[1] $inf) `
    '^(#UpdateInfo=[^;]+;[^;]+;[^;]+;)\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}$' '${1}timestamp'
Write-Host "PASS: GUI and GUI-less fixtures, device files, backup files and INF contents match (timestamps excluded). Results: $run"
