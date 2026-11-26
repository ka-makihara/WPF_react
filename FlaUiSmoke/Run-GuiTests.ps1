[CmdletBinding()]
param(
    [ValidateSet('Selection', 'Smoke', 'Tree', 'Modules', 'Units', 'Parents', 'Options', 'Confirmation', 'BackupFailure')]
    [string] $Scenario = 'Selection',

    [string] $AppExe,
    [string] $LaunchSettings,
    [string] $ResultsRoot
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$buildFaultApp = $Scenario -eq 'BackupFailure' -and -not $PSBoundParameters.ContainsKey('AppExe')
if (-not $PSBoundParameters.ContainsKey('AppExe')) {
    $AppExe = Join-Path $PSScriptRoot '..\WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0\WpfApp1_cmd.exe'
}
if (-not $PSBoundParameters.ContainsKey('LaunchSettings')) {
    $LaunchSettings = Join-Path $PSScriptRoot '..\WpfApp1_cmd\Properties\launchSettings.json'
}
if (-not $PSBoundParameters.ContainsKey('ResultsRoot')) {
    $ResultsRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PeripheralTool\GuiTestResults'
}

$project = Join-Path $PSScriptRoot 'FlaUiSmoke.csproj'
if (-not (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue)) {
    throw '.NET 9 SDK (dotnet) was not found on PATH.'
}

if ($Scenario -ne 'Smoke') {
    $AppExe = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($AppExe)
    $LaunchSettings = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($LaunchSettings)
    if (-not $buildFaultApp -and -not (Test-Path -LiteralPath $AppExe -PathType Leaf)) {
        throw "Application executable not found: $AppExe. Build the x64 application first."
    }
    if (-not (Test-Path -LiteralPath $LaunchSettings -PathType Leaf)) {
        throw "Launch settings not found: $LaunchSettings"
    }
    if ($Scenario -ne 'Tree' -and -not $buildFaultApp) {
        $dll = Join-Path (Split-Path -Parent $AppExe) 'mcAccount.dll'
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
            throw "mcAccount.dll not found next to the application: $dll. Build the x64 application first."
        }
    }
}

Write-Host 'Building FlaUiSmoke (no dependency restore)...'
& dotnet build $project --no-restore
if ($LASTEXITCODE -ne 0) {
    throw "FlaUiSmoke build failed (exit code $LASTEXITCODE). Restore dependencies if they are missing."
}

$ResultsRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsRoot)
[IO.Directory]::CreateDirectory($ResultsRoot) | Out-Null
$runName = '{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [Guid]::NewGuid().ToString('N')
$runDirectory = Join-Path $ResultsRoot $runName
New-Item -ItemType Directory -Path $runDirectory -ErrorAction Stop | Out-Null
Write-Host "Results directory: $runDirectory"

if ($buildFaultApp) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        throw 'Visual Studio with MSBuild and C++ build tools is required for BackupFailure.'
    }
    $vsPath = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
    if ($LASTEXITCODE -ne 0 -or -not $vsPath) {
        throw 'Visual Studio MSBuild was not found.'
    }
    $msbuild = Join-Path $vsPath 'MSBuild\Current\Bin\MSBuild.exe'
    if (-not (Test-Path -LiteralPath $msbuild -PathType Leaf)) {
        throw "Visual Studio MSBuild not found: $msbuild"
    }
    $appProject = Join-Path $PSScriptRoot '..\WpfApp1_cmd\WpfApp1_cmd.csproj'
    $solutionDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path.TrimEnd('\') + '\'
    $outputDir = (Join-Path $runDirectory 'fault-app').TrimEnd('\') + '\'
    $buildLog = Join-Path $runDirectory 'fault-app-build.log'
    Write-Host "Building a fault-injection application in $outputDir (no dependency restore)..."
    & $msbuild $appProject /t:Build /p:Configuration=Debug /p:Platform=x64 /p:GuiTestFaultInjection=true `
        "/p:SolutionDir=$solutionDir" "/p:OutDir=$outputDir" /fl "/flp:logfile=$buildLog;verbosity=normal" /clp:ErrorsOnly /nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Fault-injection application build failed (exit code $LASTEXITCODE)."
    }
    $AppExe = Join-Path $outputDir 'WpfApp1_cmd.exe'
    if (-not (Test-Path -LiteralPath $AppExe -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $outputDir 'mcAccount.dll') -PathType Leaf)) {
        throw "Fault-injection build did not produce the application and mcAccount.dll in $outputDir."
    }
}

$scenarios = if ($Scenario -eq 'Selection') { @('Modules', 'Units', 'Parents', 'Options') } else { @($Scenario) }
if ($Scenario -ne 'Smoke') {
    Write-Host 'The test connects to the configured DB and LCU. Modules/Units/Parents/Options/Confirmation/BackupFailure also lock and unlock devices and create and remove temporary LCU files.'
    if ($Scenario -eq 'BackupFailure') {
        Write-Host 'The test starts a backup and injects a download failure. An update-transfer guard is enabled.'
    } else {
        Write-Host 'No backup or update transfer is performed.'
    }
    Write-Host 'Do not use the mouse or keyboard during the test.'
}

foreach ($test in $scenarios) {
    $arguments = @('run', '--project', $project, '--no-build', '--no-restore')
    if ($test -ne 'Smoke') {
        $logPath = Join-Path $runDirectory "$($test.ToLowerInvariant()).log"
        $arguments += @('--', "--actual-$($test.ToLowerInvariant())", $AppExe, $LaunchSettings, $logPath)
    }
    Write-Host "Running $test..."
    $consoleLog = Join-Path $runDirectory "$($test.ToLowerInvariant())-console.log"
    $previousErrorAction = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & dotnet @arguments 2>&1 | ForEach-Object { "$_" } | Tee-Object -FilePath $consoleLog -ErrorAction Stop
        $result = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
    }
    if ($result -ne 0) {
        Write-Error "$test did not pass (exit code $result). Results: $runDirectory" -ErrorAction Continue
        exit $result
    }
}
Write-Host "PASS: $($scenarios -join ', '). Results: $runDirectory"
exit 0
