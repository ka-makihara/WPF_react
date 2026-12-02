[CmdletBinding()]
param(
    [ValidateSet('Selection', 'Smoke', 'Tree', 'TreeFailure', 'MachineSupport', 'DataFailure', 'RefreshFailure', 'RefreshException', 'Folder', 'Modules', 'Versions', 'VersionFailure', 'VersionFallback', 'Units', 'Parents', 'Options', 'OptionsVirtual', 'Confirmation', 'BackupFailure', 'BackupFailureSecond', 'BackupFolderFailure', 'BackupCancel')]
    [string] $Scenario = 'Selection',

    [string] $AppExe,
    [string] $LaunchSettings,
    [string] $ResultsRoot,
    [ValidateSet('GUI-030', 'GUI-031', 'GUI-033')]
    [string] $InspectionId,
    [switch] $SkipInspectionWorkbook
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($InspectionId -and $Scenario -ne 'OptionsVirtual') {
    throw '-InspectionId is supported only with -Scenario OptionsVirtual.'
}

$buildFaultApp = $Scenario -in @('DataFailure', 'MachineSupport', 'OptionsVirtual', 'BackupFailure', 'BackupFailureSecond', 'BackupFolderFailure', 'BackupCancel', 'VersionFailure', 'VersionFallback', 'RefreshFailure', 'RefreshException') -and -not $PSBoundParameters.ContainsKey('AppExe')
if (-not $PSBoundParameters.ContainsKey('AppExe')) {
    $AppExe = Join-Path $PSScriptRoot '..\WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0\WpfApp1_cmd.exe'
}
if (-not $PSBoundParameters.ContainsKey('LaunchSettings')) {
    $LaunchSettings = Join-Path $PSScriptRoot '..\WpfApp1_cmd\Properties\launchSettings.json'
}
if (-not $PSBoundParameters.ContainsKey('ResultsRoot')) {
    $ResultsRoot = Join-Path $PSScriptRoot '..\Logs'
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
$workbookScript = Join-Path $PSScriptRoot '..\Update-InspectionWorkbook.ps1'
if (-not $SkipInspectionWorkbook) { & $workbookScript -Action Copy -RunDirectory $runDirectory }
$inspectionIds = switch ($Scenario) {
    'Selection' { @('GUI-013', 'GUI-014', 'GUI-015', 'GUI-016', 'GUI-017', 'GUI-018', 'GUI-019', 'GUI-020', 'GUI-021', 'GUI-022', 'GUI-025', 'GUI-026', 'GUI-027', 'GUI-028', 'GUI-029'); break }
    { $_ -in @('Tree', 'TreeFailure', 'RefreshFailure', 'RefreshException') } { @('GUI-001'); break }
    'MachineSupport' { @('GUI-001', 'GUI-032'); break }
    'Folder' { @('GUI-002'); break }
    'Confirmation' { @('GUI-003', 'GUI-004'); break }
    { $_ -in @('Versions', 'VersionFailure', 'VersionFallback') } { @('GUI-012'); break }
    'Modules' { @('GUI-013', 'GUI-014'); break }
    'Units' { @('GUI-015', 'GUI-016', 'GUI-017', 'GUI-018', 'GUI-019', 'GUI-020', 'GUI-021', 'GUI-022'); break }
    'Parents' { @('GUI-025', 'GUI-026', 'GUI-027', 'GUI-028', 'GUI-029'); break }
    { $_ -in @('BackupFailure', 'BackupFailureSecond', 'BackupFolderFailure', 'BackupCancel') } { @('GUI-006'); break }
    'OptionsVirtual' { if ($InspectionId) { @($InspectionId) } else { @('GUI-023', 'GUI-024', 'GUI-030', 'GUI-031', 'GUI-033') }; break }
    default { @() }
}
$inspectionPassed = $false

if ($buildFaultApp) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        throw 'Visual Studio with MSBuild and C++ build tools is required for fault-injection scenarios.'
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
    $dependencyDirectory = Join-Path $PSScriptRoot '..\WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0'
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
    foreach ($dependency in @('WpfLcuCtrlLib.dll', 'mcAccount.dll')) {
        $dependencyPath = Join-Path $dependencyDirectory $dependency
        if (-not (Test-Path -LiteralPath $dependencyPath -PathType Leaf)) {
            throw "Required prebuilt dependency is missing: $dependencyPath"
        }
        Copy-Item -LiteralPath $dependencyPath -Destination $outputDir
    }
    Write-Host "Building a fault-injection application in $outputDir (no dependency restore)..."
    & $msbuild $appProject /t:Build /p:Configuration=Debug /p:Platform=x64 /p:GuiTestFaultInjection=true /p:BuildProjectReferences=false `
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

$scenarios = if ($Scenario -eq 'Selection') { @('Modules', 'Units', 'Parents', 'Options') } elseif ($Scenario -eq 'DataFailure') { @('DataMissing', 'DataLocked') } else { @($Scenario) }
$verifyDevice = $Scenario -in @('Selection', 'Folder', 'Modules', 'Versions', 'VersionFailure', 'VersionFallback', 'Units', 'Options', 'OptionsVirtual', 'MachineSupport', 'Parents', 'Confirmation', 'BackupFailure', 'BackupFailureSecond', 'BackupFolderFailure', 'BackupCancel', 'RefreshFailure', 'RefreshException')
if ($verifyDevice) {
    $addresses = if ($Scenario -in @('Selection', 'Modules', 'Versions', 'Units', 'Options', 'OptionsVirtual')) {
        @('192.168.50.11', '192.168.50.12', '192.168.50.13', '192.168.50.14')
    } elseif ($Scenario -in @('BackupFailureSecond', 'BackupFolderFailure')) { @('192.168.50.11', '192.168.50.12', '192.168.50.13') } else { @('192.168.50.11') }
    $ftpRoot = 'C:\Users\ka.makihara\develop\peripheralTool\docker\LCU_1\ftp'
    $staging = 'C:\Users\ka.makihara\develop\peripheralTool\docker\LCU_1\ftp\192.168.50.10\MCFiles'
    foreach ($path in @($staging) + @($addresses | ForEach-Object { Join-Path $ftpRoot "$_\Fuji" })) {
        if (-not (Test-Path -LiteralPath $path -PathType Container)) { throw "Required directory is missing: $path" }
    }
    if (@(Get-ChildItem -LiteralPath $staging -Force).Count) { throw 'LCU staging is not empty.' }
    foreach ($address in $addresses) {
        if (@(Get-ChildItem -LiteralPath (Join-Path $ftpRoot "$address\Fuji") -Recurse -Force -Attributes ReparsePoint).Count) {
            throw "Target device $address contains a reparse point."
        }
    }
    $profile = (Get-Content -LiteralPath $LaunchSettings -Raw | ConvertFrom-Json).profiles.WpfApp1_cmd.commandLineArgs
    $options = @{}
    foreach ($line in ($profile -split "`n")) {
        $pair = $line.Trim() -split '=', 2
        if ($pair.Count -eq 2 -and $pair[0] -in @('--dbName', '--dbHost', '--dbUser', '--dbPass')) {
            $options[$pair[0]] = $pair[1]
        }
    }
    foreach ($name in @('--dbName', '--dbUser', '--dbPass')) {
        if (-not $options.ContainsKey($name) -or [string]::IsNullOrWhiteSpace($options[$name])) {
            throw "Launch settings must specify $name."
        }
    }
    if (-not $options.ContainsKey('--dbHost')) { $options['--dbHost'] = 'localhost:1521' }
    Add-Type -Path (Join-Path (Split-Path -Parent $AppExe) 'Oracle.ManagedDataAccess.dll')
    $builder = [Oracle.ManagedDataAccess.Client.OracleConnectionStringBuilder]::new()
    $builder.set_UserID($options['--dbUser'])
    $builder.set_Password($options['--dbPass'])
    $builder.set_DataSource("$($options['--dbHost'])/$($options['--dbName'])")
    $connection = [Oracle.ManagedDataAccess.Client.OracleConnection]::new($builder.ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = 'select * from LINE WHERE JOBID=0 AND ACTIVEFLG=1'
        $reader = $command.ExecuteReader()
        $ids = @()
        try { while ($reader.Read()) { if ($reader.GetString(2) -eq 'LINE-1') { $ids += $reader.GetInt32(18) } } }
        finally { $reader.Dispose(); $command.Dispose() }
        if ($ids.Count -ne 1) { throw 'LINE-1 is not unique in the database.' }
        $command = $connection.CreateCommand()
        $command.CommandText = 'select * from COMPUTER WHERE COMPUTERID=:computerId'
        [void] $command.Parameters.Add('computerId', $ids[0])
        $reader = $command.ExecuteReader()
        $hosts = @()
        try { while ($reader.Read()) { $hosts += $reader.GetString(1) } }
        finally { $reader.Dispose(); $command.Dispose() }
        if ($hosts.Count -ne 1 -or $hosts[0] -ne '192.168.50.10') { throw 'LINE-1 is not the approved LCU.' }
    } finally { $connection.Dispose() }
    [xml] $lineInfo = (Invoke-WebRequest -UseBasicParsing -Uri 'http://192.168.50.10/LCUWeb/api/lines' -TimeoutSec 15).Content
    $approvedModules = @{'1-L'='192.168.50.11'; '2-L'='192.168.50.12'; '3-L'='192.168.50.13'; '4-L'='192.168.50.14'}
    foreach ($module in $approvedModules.Keys) {
        if ($approvedModules[$module] -notin $addresses) { continue }
        $bases = @($lineInfo.lines.line.machines.machine | Where-Object { $_.machineName -eq 'Machine_1' } |
            ForEach-Object { $_.bases.base } |
            Where-Object { @($_.modules.module | Where-Object { $_.dispModule -eq $module }).Count -gt 0 })
        if ($bases.Count -ne 1 -or $bases[0].ipAddr -ne $approvedModules[$module]) {
            throw "Machine_1 / $module is not the approved device."
        }
    }
    function Get-DeviceManifest([string] $root) {
        @(Get-ChildItem -LiteralPath $root -File -Recurse -Force | ForEach-Object {
            [pscustomobject]@{
                Path = $_.FullName.Substring($root.Length + 1)
                Hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
            }
        })
    }
    $beforeByAddress = @{}
    $snapshotByAddress = @{}
    foreach ($address in $addresses) {
        $device = Join-Path $ftpRoot "$address\Fuji"
        $beforeByAddress[$address] = @(Get-DeviceManifest $device)
        $snapshot = Join-Path $runDirectory "original-$address-Fuji"
        Copy-Item -LiteralPath $device -Destination $snapshot -Recurse
        $snapshotByAddress[$address] = $snapshot
        if (@(Compare-Object $beforeByAddress[$address] (Get-DeviceManifest $snapshot) -Property Path, Hash).Count) {
            throw "Device snapshot differs for $address. Results: $runDirectory"
        }
    }
    $snapshot = $snapshotByAddress['192.168.50.11']
}
if ($Scenario -ne 'Smoke') {
    if ($Scenario -in @('TreeFailure', 'DataFailure')) {
        Write-Host 'The test uses an unavailable local DB port and does not connect to the configured DB or LCU.'
    } else {
        Write-Host 'The test connects to the configured DB and LCU. Selection and backup scenarios also lock and unlock devices and create and remove temporary LCU files.'
    }
    if ($Scenario -in @('BackupFailure', 'BackupFailureSecond', 'BackupFolderFailure', 'BackupCancel')) {
        Write-Host 'The test starts a backup and injects a fault. An update-transfer guard is enabled.'
    } elseif ($Scenario -in @('VersionFailure', 'VersionFallback')) {
        Write-Host 'The test injects a device INF download failure. An update-transfer guard is enabled.'
    } else {
        Write-Host 'No backup or update transfer is performed.'
    }
    Write-Host 'Do not use the mouse or keyboard during the test.'
}

try {
foreach ($test in $scenarios) {
    $arguments = @('run', '--project', $project, '--no-build', '--no-restore')
    if ($test -ne 'Smoke') {
        $logPath = Join-Path $runDirectory "$($test.ToLowerInvariant()).log"
        $actualScenario = if ($test -eq 'MachineSupport') { 'machinesupport' } else { $test.ToLowerInvariant() }
        $arguments += @('--', "--actual-$actualScenario", $AppExe, $LaunchSettings, $logPath)
        if ($test -eq 'OptionsVirtual' -and $InspectionId) { $arguments += $InspectionId }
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
        throw "$test failed (exit code $result). Results: $runDirectory"
    }
}
$inspectionPassed = $true
} finally {
    $cleanupPassed = $false
    try {
        if ($verifyDevice) {
            foreach ($address in $addresses) {
                $device = Join-Path $ftpRoot "$address\Fuji"
                if (@(Compare-Object $beforeByAddress[$address] (Get-DeviceManifest $device) -Property Path, Hash).Count) {
                    throw "Device $address files changed. They were not restored automatically. Original snapshot: $($snapshotByAddress[$address])"
                }
            }
            if ($Scenario -in @('BackupFailure', 'BackupFailureSecond', 'BackupFolderFailure', 'BackupCancel', 'VersionFailure', 'VersionFallback')) {
                $knownDirectories = @(
                'Fuji\System3\Program\Peripheral\Palette\CHPalette',
                'Fuji\System3\Program\Peripheral\Palette',
                'Fuji\System3\Program\Peripheral',
                'Fuji\System3\Program',
                'Fuji\System3',
                'Fuji'
            )
                if ($Scenario -eq 'BackupCancel') {
                    $roots = @(Get-ChildItem -LiteralPath $staging -Directory -Force |
                    Where-Object { $_.Name -match '^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$' })
                    if ($roots.Count -ne 1) { throw 'Expected one cancelled-backup staging directory; content retained.' }
                    $relativeFiles = @(
                    'Fuji\System3\Program\Peripheral\UpdateCommon.inf',
                    'Fuji\System3\Program\Peripheral\Palette\CHPalette\PALETTE.rom'
                )
                    $actualFiles = @(Get-ChildItem -LiteralPath $staging -File -Force -Recurse)
                    $expectedFiles = @($relativeFiles | ForEach-Object { Join-Path $roots[0].FullName $_ })
                    if (@(Compare-Object @($actualFiles.FullName) $expectedFiles).Count) {
                        throw 'Unexpected cancelled-backup files retained for investigation.'
                    }
                    foreach ($relative in $relativeFiles) {
                        $actualFile = Join-Path $roots[0].FullName $relative
                        $originalFile = Join-Path $snapshot $relative.Substring('Fuji\'.Length)
                        if ((Get-FileHash -LiteralPath $actualFile).Hash -ne (Get-FileHash -LiteralPath $originalFile).Hash) {
                            throw "Cancelled-backup content differs; retained: $actualFile"
                        }
                    }
                    $knownDirectories += $roots[0].Name
                    $knownDirectories += @($knownDirectories | Where-Object { $_ -like 'Fuji*' } |
                    ForEach-Object { Join-Path $roots[0].Name $_ })
                }
                $remaining = @(Get-ChildItem -LiteralPath $staging -Force -Recurse)
                if (@($remaining | Where-Object {
                $_.Attributes -band [IO.FileAttributes]::ReparsePoint -or
                ($_.PSIsContainer -and $_.FullName.Substring($staging.Length + 1) -notin $knownDirectories) -or
                (-not $_.PSIsContainer -and ($Scenario -ne 'BackupCancel' -or $_.FullName -notin $expectedFiles))
                }).Count) {
                    throw "Unexpected LCU staging content retained for investigation. Results: $runDirectory"
                }
                if ($Scenario -eq 'BackupCancel') {
                    Copy-Item -LiteralPath $staging -Destination (Join-Path $runDirectory 'retained-staging') -Recurse
                    foreach ($file in $expectedFiles) { Remove-Item -LiteralPath $file }
                }
                foreach ($relative in @($knownDirectories | Sort-Object Length -Descending)) {
                    $directory = Join-Path $staging $relative
                    if (Test-Path -LiteralPath $directory -PathType Container) {
                        if (@(Get-ChildItem -LiteralPath $directory -Force).Count) {
                            throw "Nonempty LCU directory retained for investigation: $directory"
                        }
                        Remove-Item -LiteralPath $directory
                    }
                }
            }
            if (@(Get-ChildItem -LiteralPath $staging -Force).Count) {
                throw "LCU staging is not empty; retained for investigation. Results: $runDirectory"
            }
            Write-Host 'PASS: target device files and LCU staging empty.'
        }
        $cleanupPassed = $true
    }
    finally {
        if (-not $SkipInspectionWorkbook -and $inspectionIds.Count -gt 0) {
            $evidencePath = Join-Path $runDirectory "$($Scenario.ToLowerInvariant())-console.log"
            if (-not (Test-Path -LiteralPath $evidencePath -PathType Leaf)) {
                $evidencePath = $null
            }
            & $workbookScript -Action Update -RunDirectory $runDirectory -Sheet 'GUI検査' `
                -InspectionIds $inspectionIds -Passed ($inspectionPassed -and $cleanupPassed) `
                -EvidencePath $evidencePath
        }
    }
}
Write-Host "PASS: $($scenarios -join ', '). Results: $runDirectory"
exit 0
