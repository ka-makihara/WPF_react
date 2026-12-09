[CmdletBinding()]
param(
    [switch] $AllowLiveTransfer,
    [ValidateSet('Headless', 'Gui', 'GuiMismatch')]
    [string] $Mode = 'Headless',
    [string] $LaunchSettings = (Join-Path $PSScriptRoot 'WpfApp1_cmd\Properties\launchSettings.json'),
    [string] $ResultsRoot = (Join-Path $PSScriptRoot 'Logs'),
    [switch] $SkipInspectionWorkbook
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $AllowLiveTransfer) {
    throw 'This test changes device files and clears LCU staging. Reserve LCU_1 and devices 192.168.50.11 and 192.168.50.12 exclusively before using -AllowLiveTransfer.'
}

$appDir = Join-Path $PSScriptRoot 'WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0'
$exe = Join-Path $appDir 'WpfApp1_cmd.exe'
$device = 'C:\Users\ka.makihara\develop\peripheralTool\docker\LCU_1\ftp\192.168.50.11'
$unselectedDevice = 'C:\Users\ka.makihara\develop\peripheralTool\docker\LCU_1\ftp\192.168.50.12'
$staging = 'C:\Users\ka.makihara\develop\peripheralTool\docker\LCU_1\ftp\192.168.50.10\MCFiles'
$peripheral = 'System3\Program\Peripheral'
$infRelative = "$peripheral\UpdateCommon.inf"
$files = @(
    "$peripheral\Palette\CHPalette\PALETTE.rom",
    "$peripheral\Palette\CHPalette_FPGA\ex_pallet.jam"
)
$mutable = @($infRelative) + $files
foreach ($path in @($exe, (Join-Path $appDir 'mcAccount.dll'), $LaunchSettings, $device, $unselectedDevice, $staging)) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Required path is missing: $path" }
}
if (Get-Process -Name WpfApp1_cmd -ErrorAction SilentlyContinue) {
    throw 'Another WpfApp1_cmd process is running.'
}
if (@(Get-ChildItem -LiteralPath $staging -Force).Count -ne 0) {
    throw 'LCU staging is not empty. No transfer will be started.'
}
if (@(Get-ChildItem -LiteralPath $device, $unselectedDevice -Recurse -Force -Attributes ReparsePoint).Count -ne 0) {
    throw 'The target device directory contains a reparse point.'
}

$profile = (Get-Content -LiteralPath $LaunchSettings -Raw | ConvertFrom-Json).profiles.WpfApp1_cmd.commandLineArgs
$options = @{}
foreach ($line in ($profile -split "`n")) {
    $pair = $line.Trim() -split '=', 2
    if ($pair.Count -eq 2 -and $pair[0] -in @('--dataFolder', '--dbName', '--dbHost', '--dbUser', '--dbPass')) {
        $options[$pair[0]] = $pair[1]
    }
}
foreach ($name in @('--dataFolder', '--dbName', '--dbUser', '--dbPass')) {
    if (-not $options.ContainsKey($name) -or [string]::IsNullOrWhiteSpace($options[$name])) {
        throw "Launch settings must specify $name."
    }
}
if (-not $options.ContainsKey('--dbHost')) { $options['--dbHost'] = 'localhost:1521' }
$sourceFuji = Join-Path $options['--dataFolder'] 'Fuji'
foreach ($path in $mutable) {
    if (-not (Test-Path -LiteralPath (Join-Path $device $path) -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $sourceFuji $path) -PathType Leaf)) {
        throw "The selected fixture file is missing: $path"
    }
}

# Verify the database target before sending any device command.
Add-Type -Path (Join-Path $appDir 'Oracle.ManagedDataAccess.dll')
$connectionString = [Oracle.ManagedDataAccess.Client.OracleConnectionStringBuilder]::new()
$connectionString.set_UserID($options['--dbUser'])
$connectionString.set_Password($options['--dbPass'])
$connectionString.set_DataSource("$($options['--dbHost'])/$($options['--dbName'])")
$connection = [Oracle.ManagedDataAccess.Client.OracleConnection]::new($connectionString.ConnectionString)
try {
    $connection.Open()
    $command = $connection.CreateCommand()
    $command.CommandText = 'select * from LINE WHERE JOBID=0 AND ACTIVEFLG=1'
    $reader = $command.ExecuteReader()
    $ids = @()
    try {
        while ($reader.Read()) {
            if ($reader.GetString(2) -eq 'LINE-1') { $ids += $reader.GetInt32(18) }
        }
    } finally { $reader.Dispose(); $command.Dispose() }
    if ($ids.Count -ne 1) { throw 'LINE-1 is not unique in the database.' }
    $command = $connection.CreateCommand()
    $command.CommandText = 'select * from COMPUTER WHERE COMPUTERID=:computerId'
    [void] $command.Parameters.Add('computerId', $ids[0])
    $reader = $command.ExecuteReader()
    $hosts = @()
    try { while ($reader.Read()) { $hosts += $reader.GetString(1) } }
    finally { $reader.Dispose(); $command.Dispose() }
    if ($hosts.Count -ne 1 -or $hosts[0] -ne '192.168.50.10') {
        throw 'LINE-1 does not resolve uniquely to the approved LCU 192.168.50.10.'
    }
} finally { $connection.Dispose() }
[xml] $lineInfo = (Invoke-WebRequest -UseBasicParsing -Uri 'http://192.168.50.10/LCUWeb/api/lines' -TimeoutSec 15).Content
$targetBases = @($lineInfo.lines.line.machines.machine | Where-Object { $_.machineName -eq 'Machine_1' } |
    ForEach-Object { $_.bases.base } |
    Where-Object { @($_.modules.module | Where-Object { $_.dispModule -eq '1-L' }).Count -gt 0 })
if ($targetBases.Count -ne 1 -or $targetBases[0].ipAddr -ne '192.168.50.11') {
    throw 'Machine_1 / 1-L does not resolve uniquely to the approved device 192.168.50.11.'
}
$otherBases = @($lineInfo.lines.line.machines.machine | Where-Object { $_.machineName -eq 'Machine_1' } |
    ForEach-Object { $_.bases.base } |
    Where-Object { @($_.modules.module | Where-Object { $_.dispModule -eq '2-L' }).Count -gt 0 })
if ($otherBases.Count -ne 1 -or $otherBases[0].ipAddr -ne '192.168.50.12') {
    throw 'Machine_1 / 2-L does not resolve uniquely to the approved device 192.168.50.12.'
}
if ($Mode -ne 'Headless') {
    & dotnet build (Join-Path $PSScriptRoot 'FlaUiSmoke\FlaUiSmoke.csproj') --no-restore
    if ($LASTEXITCODE -ne 0) { throw "GUI automation build failed: $LASTEXITCODE" }
}

$resultsRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsRoot)
$run = Join-Path $resultsRoot ('{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run -Force | Out-Null
$workbookScript = Join-Path $PSScriptRoot 'Update-InspectionWorkbook.ps1'
$functionInspectionIds = if ($Mode -in @('Gui', 'Headless')) { @('E2E-001') } else { @() }
$guiInspectionIds = if ($Mode -eq 'Gui') { @('GUI-010') } else { @() }
if (-not $SkipInspectionWorkbook) { & $workbookScript -Action Copy -RunDirectory $run }
$inspectionPassed = $false
Write-Host "Results and original files: $run"
if ($Mode -eq 'GuiMismatch') {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) { throw 'Visual Studio MSBuild is required.' }
    $vsPath = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
    if ($LASTEXITCODE -ne 0 -or -not $vsPath) { throw 'Visual Studio MSBuild was not found.' }
    $msbuild = Join-Path $vsPath 'MSBuild\Current\Bin\MSBuild.exe'
    $outDir = (Join-Path $run 'fault-app').TrimEnd('\') + '\'
    $solutionDir = $PSScriptRoot.TrimEnd('\') + '\'
    & $msbuild (Join-Path $PSScriptRoot 'WpfApp1_cmd\WpfApp1_cmd.csproj') /t:Build `
        /p:Configuration=Debug /p:Platform=x64 /p:GuiTestFaultInjection=true `
        "/p:SolutionDir=$solutionDir" "/p:OutDir=$outDir" /v:quiet /clp:ErrorsOnly
    if ($LASTEXITCODE -ne 0) { throw "Fault-injection build failed: $LASTEXITCODE" }
    $exe = Join-Path $outDir 'WpfApp1_cmd.exe'
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $outDir 'mcAccount.dll') -PathType Leaf)) {
        throw 'Fault-injection build is missing the executable or mcAccount.dll.'
    }
}
$fixture = Join-Path $run 'update-data'
$snapshot = Join-Path $run 'original-Fuji'
New-Item -ItemType Directory -Path $fixture | Out-Null
Copy-Item -LiteralPath $sourceFuji -Destination (Join-Path $fixture 'Fuji') -Recurse
Copy-Item -LiteralPath $device -Destination $snapshot -Recurse

function Get-Manifest([string] $Root) {
    @(Get-ChildItem -LiteralPath $Root -File -Recurse -Force | ForEach-Object {
        [pscustomobject]@{
            Path = $_.FullName.Substring($Root.Length + 1)
            Hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    })
}
function Assert-SameManifest($Expected, $Actual, [string] $Message) {
    if (@(Compare-Object $Expected $Actual -Property Path, Hash).Count -ne 0) { throw $Message }
}
function Get-InfSections([string] $Path) {
    $sections = @{}
    $section = $null
    foreach ($line in [IO.File]::ReadAllLines($Path, $encoding)) {
        if ($line -match '^\[(.+)\]$') {
            $section = $Matches[1]
            if ($sections.ContainsKey($section)) { throw "Duplicate INF section: $section" }
            $sections[$section] = @{}
        }
        elseif ($section -and $line -match '^([^#;=]+)=(.*)$') {
            $sections[$section][$Matches[1]] = $Matches[2]
        }
    }
    return $sections
}

$original = Get-Manifest $device
$unselectedOriginal = Get-Manifest $unselectedDevice
$unselectedOriginal | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'unselected-manifest.json') -Encoding utf8
Assert-SameManifest $original (Get-Manifest $snapshot) 'Original device snapshot does not match.'
$original | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'original-manifest.json') -Encoding utf8
[Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance)
$encoding = [Text.Encoding]::GetEncoding(932)
$fixtureInf = Join-Path (Join-Path $fixture 'Fuji') $infRelative
$lines = [IO.File]::ReadAllLines($fixtureInf, $encoding)
$versions = @{ 'Palette' = 'V9.990001'; 'Palette_FPGA' = 'V9.990002' }
$changed = @{}
$section = ''
for ($i = 0; $i -lt $lines.Length; $i++) {
    if ($lines[$i] -match '^\[(.+)\]$') { $section = $Matches[1] }
    elseif ($versions.ContainsKey($section) -and $lines[$i] -match '^Version=') {
        if ($changed.ContainsKey($section)) { throw "Duplicate version in $section" }
        $lines[$i] = 'Version=' + $versions[$section]
        $changed[$section] = $true
    }
}
if ($changed.Count -ne $versions.Count) { throw 'Required fixture sections were not found.' }
[IO.File]::WriteAllLines($fixtureInf, $lines, $encoding)
New-Item -ItemType Directory -Path (Join-Path $fixture $peripheral) -Force | Out-Null
Copy-Item -LiteralPath $fixtureInf -Destination (Join-Path $fixture $infRelative)
foreach ($path in $files) {
    $stream = [IO.File]::Open((Join-Path (Join-Path $fixture 'Fuji') $path), [IO.FileMode]::Append)
    try {
        $marker = [Text.Encoding]::ASCII.GetBytes("`nPeripheralTool test fixture`n")
        $stream.Write($marker, 0, $marker.Length)
    } finally { $stream.Dispose() }
}

$argsCommon = @('--nogui', '--step=unit', '--line=LINE-1', '--machine=Machine_1', '--module=1-L',
    '--ignore_version=true', '--ignore_machineType=true', "--dataFolder=$fixture",
    "--dbHost=$($options['--dbHost'])", "--dbName=$($options['--dbName'])",
    "--dbUser=$($options['--dbUser'])", "--dbPass=$($options['--dbPass'])")
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$previousLiveTest = $env:PERIPHERAL_LIVE_TEST
$isolatedTemp = Join-Path $run 'temp'
New-Item -ItemType Directory -Path $isolatedTemp | Out-Null
$env:TEMP = $isolatedTemp
$env:TMP = $isolatedTemp
$started = $false
try {
    $previewLog = Join-Path $run 'preview.log'
    (@('Y') + @('N') * 499) | & $exe @argsCommon --dry-run "--log-file=$previewLog" 2>&1 |
        Tee-Object -FilePath (Join-Path $run 'preview-console.log') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Transfer preview failed: $LASTEXITCODE" }
    $preview = Get-Content -LiteralPath $previewLog
    $headers = @($preview | Where-Object { $_ -match '^\-+ \[Step:unit\s+\d+/\d+\]' })
    if ($headers.Count -lt 1 -or $headers.Count -gt 499 -or
        $headers[0] -notmatch '\[Step:unit\s+1/\d+\] LINE-1 / Machine_1 / 1-L / FM-65$' -or
        @($preview | Where-Object { $_ -match 'Accepted:' }).Count -ne 1 -or
        $preview -notcontains '[Plan result] LINE-1 / Machine_1 / 1-L: 2 file(s) accepted') {
        throw 'Preview does not match the two-file FM-65 fixture.'
    }
    Assert-SameManifest $original (Get-Manifest $device) 'Device changed during preview.'
    if (@(Get-ChildItem -LiteralPath $staging -Force).Count -ne 0) { throw 'LCU staging is not empty after preview.' }

    $liveLog = Join-Path $run 'transfer.log'
    $started = $true
    if ($Mode -eq 'Headless') {
        (@('Y') + @('N') * ($headers.Count - 1) + @('Y')) | & $exe @argsCommon --execute --inspection=true `
            "--backup=$run\backup" "--log-file=$liveLog" 2>&1 |
            Tee-Object -FilePath (Join-Path $run 'transfer-console.log') | Out-Null
    } else {
        $env:PERIPHERAL_LIVE_TEST = '1'
        $guiHarness = Join-Path $PSScriptRoot 'FlaUiSmoke\bin\Debug\net9.0-windows8.0\FlaUiSmoke.dll'
        $scenario = if ($Mode -eq 'GuiMismatch') { '--actual-live-mismatch' } else { '--actual-live-transfer' }
        & dotnet $guiHarness $scenario $exe $LaunchSettings $liveLog $fixture (Join-Path $run 'backup') 2>&1 |
            Tee-Object -FilePath (Join-Path $run 'transfer-console.log') | Out-Null
    }
    if ($LASTEXITCODE -ne 0) { throw "Live transfer failed: $LASTEXITCODE" }
    $log = Get-Content -LiteralPath $liveLog
    if ($Mode -eq 'Headless') {
        if ($log -notcontains '[Plan result] LINE-1 / Machine_1 / 1-L: 2 file(s) accepted' -or
            $log -notcontains '[Transfer] LINE-1 / Machine_1 / 1-L: completed.' -or
            @($log | Where-Object { $_ -match 'Accepted:' }).Count -ne 1) {
            throw 'Live transfer did not complete the expected plan.'
        }
    }
    if ($Mode -ne 'GuiMismatch' -and @(Get-ChildItem -LiteralPath $staging -Force).Count -ne 0) {
        throw 'LCU staging was not cleared.'
    }
    foreach ($path in $files) {
        if ((Get-FileHash -LiteralPath (Join-Path $device $path)).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path (Join-Path $fixture 'Fuji') $path)).Hash) {
            throw "Device file differs from transfer source: $path"
        }
    }
    $actual = Get-Manifest $device
    $diff = @(Compare-Object $original $actual -Property Path, Hash)
    if (@($diff | Where-Object { $_.Path -notin $mutable }).Count -ne 0) {
        throw 'Unexpected device file changes were detected.'
    }
    $beforeSections = Get-InfSections (Join-Path $snapshot $infRelative)
    $afterSections = Get-InfSections (Join-Path $device $infRelative)
    $updateSections = Get-InfSections $fixtureInf
    if ($beforeSections.Count -ne $afterSections.Count) { throw 'Device INF section count changed.' }
    foreach ($name in $beforeSections.Keys) {
        if (-not $afterSections.ContainsKey($name)) {
            throw "Device INF section mismatch: $name"
        }
        $expectedSection = @{}
        foreach ($key in $beforeSections[$name].Keys) { $expectedSection[$key] = $beforeSections[$name][$key] }
        if ($versions.ContainsKey($name)) {
            $expectedSection['Version'] = $versions[$name]
            foreach ($key in @('Path', 'FuserPath')) {
                if ($updateSections[$name].ContainsKey($key)) {
                    $expectedSection[$key] = $updateSections[$name][$key] -replace '^/Fuji/System3/Program/Peripheral/', '/System3/Program/Peripheral/'
                }
            }
        }
        if ($expectedSection.Count -ne $afterSections[$name].Count) { throw "Device INF section mismatch: $name" }
        foreach ($key in $expectedSection.Keys) {
            $expected = $expectedSection[$key]
            if (-not $afterSections[$name].ContainsKey($key) -or $afterSections[$name][$key] -ne $expected) {
                throw "Device INF value mismatch: $name / $key"
            }
        }
    }
    $backupInf = @(Get-ChildItem -LiteralPath (Join-Path $run 'backup') -Filter 'UpdateCommon.inf' -File -Recurse)
    if ($backupInf.Count -ne 1) { throw 'Expected one backup INF.' }
    $backupFuji = $backupInf[0].Directory.Parent.Parent.Parent.FullName
    $backupFiles = @(Get-ChildItem -LiteralPath $backupFuji -File -Recurse |
        ForEach-Object { $_.FullName.Substring($backupFuji.Length + 1) })
    $expectedBackup = @($infRelative) + $files
    foreach ($name in $versions.Keys) {
        foreach ($key in @('Path', 'FuserPath')) {
            if ($beforeSections[$name].ContainsKey($key)) {
                $originalPath = $beforeSections[$name][$key].Replace('/', '\').TrimStart('\')
                if ($originalPath -like 'Fuji\System3\Program\Peripheral\*' -and
                    $originalPath.Substring('Fuji\'.Length) -in $files) {
                    $expectedBackup += $originalPath
                }
            }
        }
    }
    if (@(Compare-Object @($expectedBackup | Select-Object -Unique) $backupFiles).Count) {
        throw 'Backup contains an unexpected set of files.'
    }
    foreach ($path in $files) {
        if ((Get-FileHash -LiteralPath (Join-Path $backupFuji $path)).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $snapshot $path)).Hash) {
            throw "Backup file differs from original device: $path"
        }
    }
    foreach ($path in @($expectedBackup | Where-Object { $_ -like 'Fuji\System3\Program\Peripheral\*' })) {
        $machinePath = $path.Substring('Fuji\'.Length)
        if ((Get-FileHash -LiteralPath (Join-Path $backupFuji $path)).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $snapshot $machinePath)).Hash) {
            throw "Legacy backup file differs from original device: $path"
        }
    }
    $metadata = [IO.File]::ReadLines($backupInf[0].FullName, $encoding) | Select-Object -First 1
    if ($metadata -notlike '#UpdateInfo=LINE-1;Machine_1;1-L;*') { throw 'Backup identity is incorrect.' }
    $backupSections = Get-InfSections $backupInf[0].FullName
    if ($backupSections.Count -ne $versions.Count) { throw 'Backup INF section count is incorrect.' }
    foreach ($name in $versions.Keys) {
        if (-not $backupSections.ContainsKey($name) -or $backupSections[$name].Count -ne $beforeSections[$name].Count) {
            throw "Backup INF section mismatch: $name"
        }
        foreach ($key in $beforeSections[$name].Keys) {
            if (-not $backupSections[$name].ContainsKey($key) -or
                $backupSections[$name][$key] -ne $beforeSections[$name][$key]) {
                throw "Backup INF value mismatch: $name / $key"
            }
        }
    }
    Copy-Item -LiteralPath $device -Destination (Join-Path $run 'device-after') -Recurse
    Assert-SameManifest $unselectedOriginal (Get-Manifest $unselectedDevice) 'Unselected device files changed.'
    if ($Mode -eq 'GuiMismatch') {
        $stagedExpected = @('UpdateCommon.inf') + @($files | ForEach-Object { "Fuji\$_" })
        $stagedActual = @(Get-ChildItem -LiteralPath $staging -File -Recurse -Force |
            ForEach-Object { $_.FullName.Substring($staging.Length + 1) })
        if (@(Compare-Object $stagedExpected $stagedActual).Count -ne 0 -or
            @(Get-ChildItem -LiteralPath $staging -Recurse -Force -Attributes ReparsePoint).Count -ne 0) {
            throw 'Unexpected LCU staging content; retained for investigation.'
        }
        foreach ($path in $files) {
            if ((Get-FileHash -LiteralPath (Join-Path $staging "Fuji\$path")).Hash -ne
                (Get-FileHash -LiteralPath (Join-Path (Join-Path $fixture 'Fuji') $path)).Hash) {
                throw "Unexpected staged file content: $path"
            }
        }
        if ((Get-FileHash -LiteralPath (Join-Path $staging 'UpdateCommon.inf')).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $device $infRelative)).Hash) {
            throw 'Unexpected staged INF content.'
        }
        Copy-Item -LiteralPath $staging -Destination (Join-Path $run 'retained-staging') -Recurse
        foreach ($path in $stagedExpected) { Remove-Item -LiteralPath (Join-Path $staging $path) }
        foreach ($directory in @(Get-ChildItem -LiteralPath $staging -Directory -Recurse -Force |
            Sort-Object { $_.FullName.Length } -Descending)) {
            if (@(Get-ChildItem -LiteralPath $directory.FullName -Force).Count -eq 0) {
                Remove-Item -LiteralPath $directory.FullName
            }
        }
        if (@(Get-ChildItem -LiteralPath $staging -Force).Count -ne 0) {
            throw 'Unexpected staging content remains after targeted cleanup.'
        }
    }
    $inspectionPassed = $true
    Write-Host "PASS ($Mode): backup, two transferred files, all INF sections, and staging cleanup."
} finally {
    $cleanupPassed = $false
    try {
        $env:TEMP = $previousTemp
        $env:TMP = $previousTmp
        $env:PERIPHERAL_LIVE_TEST = $previousLiveTest
        if ($started) {
            foreach ($path in $mutable) {
                Copy-Item -LiteralPath (Join-Path $snapshot $path) -Destination (Join-Path $device $path) -Force
            }
            Assert-SameManifest $original (Get-Manifest $device) "Device restoration differs from snapshot. See $run."
            Write-Host 'Device files restored and verified.'
            Assert-SameManifest $unselectedOriginal (Get-Manifest $unselectedDevice) 'Unselected device files changed; they were not restored automatically.'
        }
        $cleanupPassed = $true
    }
    finally {
        if (-not $SkipInspectionWorkbook -and ($functionInspectionIds.Count -gt 0 -or $guiInspectionIds.Count -gt 0)) {
            $evidencePath = Join-Path $run 'transfer.log'
            if (-not (Test-Path -LiteralPath $evidencePath -PathType Leaf)) {
                $evidencePath = $null
            }
            if ($functionInspectionIds.Count -gt 0) {
                & $workbookScript -Action Update -RunDirectory $run -Sheet '機能検査' `
                    -InspectionIds $functionInspectionIds -Passed ($inspectionPassed -and $cleanupPassed) `
                    -EvidencePath $evidencePath
            }
            if ($guiInspectionIds.Count -gt 0) {
                & $workbookScript -Action Update -RunDirectory $run -Sheet 'GUI検査' `
                    -InspectionIds $guiInspectionIds -Passed ($inspectionPassed -and $cleanupPassed) `
                    -EvidencePath $evidencePath
            }
        }
    }
}
