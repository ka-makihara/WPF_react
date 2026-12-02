[CmdletBinding()]
param(
    [string] $ResultsRoot = (Join-Path $PSScriptRoot 'Logs')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot 'WpfApp1_cmd.Tests\WpfApp1_cmd.Tests.csproj'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
    throw 'Visual Studio MSBuild and C++ build tools are required.'
}
$vsPath = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
if ($LASTEXITCODE -ne 0 -or -not $vsPath) {
    throw 'Visual Studio MSBuild was not found.'
}
$msbuild = Join-Path $vsPath 'MSBuild\Current\Bin\MSBuild.exe'
if (-not (Test-Path -LiteralPath $msbuild -PathType Leaf)) {
    throw "MSBuild was not found: $msbuild"
}
if (-not (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue)) {
    throw '.NET 9 SDK was not found on PATH.'
}

$resultsRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsRoot)
$runDirectory = Join-Path $resultsRoot ('{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runDirectory -Force | Out-Null
$workbookScript = Join-Path $PSScriptRoot 'Update-InspectionWorkbook.ps1'
$inspectionIds = @(
    'E2E-001', 'E2E-002',
    'DATA-001', 'DATA-002', 'DATA-003',
    'PLAN-001', 'PLAN-002', 'PLAN-003', 'PLAN-004',
    'BAK-001', 'BAK-002', 'BAK-003', 'BAK-004', 'BAK-005', 'BAK-006', 'BAK-007',
    'XFER-001', 'XFER-002', 'XFER-003', 'XFER-004', 'XFER-005',
    'INF-001', 'INF-002', 'INF-003', 'INF-004',
    'VERIFY-001', 'VERIFY-002',
    'SEL-001', 'SEL-002', 'SEL-003', 'SEL-004'
)
& $workbookScript -Action Copy -RunDirectory $runDirectory
$inspectionPassed = $false
$solutionDir = $PSScriptRoot.TrimEnd('\') + '\'
Write-Host "Results: $runDirectory"
try {
    & $msbuild $project /t:Build /p:Configuration=Debug /p:Platform=x64 "/p:SolutionDir=$solutionDir" /v:quiet /clp:ErrorsOnly
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed (exit code $LASTEXITCODE)."
    }
    & dotnet test $project --no-build --no-restore -p:Platform=x64 --filter 'Category!=GuiAutomation' `
        --results-directory $runDirectory --logger 'trx;LogFileName=functional.trx'
    if ($LASTEXITCODE -ne 0) {
        throw "Functional tests failed (exit code $LASTEXITCODE). Results: $runDirectory"
    }
    $inspectionPassed = $true
    Write-Host "PASS: non-GUI test suite. Results: $runDirectory"
}
finally {
    $evidencePath = Join-Path $runDirectory 'functional.trx'
    if (-not (Test-Path -LiteralPath $evidencePath -PathType Leaf)) {
        $evidencePath = $null
    }
    & $workbookScript -Action Update -RunDirectory $runDirectory -Sheet '機能検査' `
        -InspectionIds $inspectionIds -Passed $inspectionPassed -EvidencePath $evidencePath
}
