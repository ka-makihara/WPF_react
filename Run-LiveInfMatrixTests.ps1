[CmdletBinding()]
param(
    [switch] $AllowLiveTransfer,
    [ValidateRange(11, 15)]
    [int[]] $Device = (11..15),
    [string] $LaunchSettings = (Join-Path $PSScriptRoot 'WpfApp1_cmd\Properties\launchSettings.json'),
    [string] $ResultsRoot = (Join-Path $PSScriptRoot 'Logs'),
    [switch] $SkipInspectionWorkbook
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# 専有の明示と対象環境を確認してから、装置側への変更を許可する。
if (-not $AllowLiveTransfer) {
    throw 'Reserve LCU_1 and the selected devices exclusively before using -AllowLiveTransfer.'
}
if (@($Device | Select-Object -Unique).Count -ne $Device.Count) { throw 'Device IP suffixes must be unique.' }

$appDir = Join-Path $PSScriptRoot 'WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0'
$exe = Join-Path $appDir 'WpfApp1_cmd.exe'
$hostRoot = 'C:\Users\ka.makihara\develop\peripheralTool\docker\LCU_1\ftp'
$staging = Join-Path $hostRoot '192.168.50.10\MCFiles'
$peripheral = 'System3\Program\Peripheral'
$infRelative = "$peripheral\UpdateCommon.inf"
$targets = @{
    11 = @('Machine_1', '1-L'); 12 = @('Machine_1', '2-L')
    13 = @('Machine_1', '3-L'); 14 = @('Machine_1', '4-L')
    15 = @('Machine_2', '11-L')
}
foreach ($path in @($exe, (Join-Path $appDir 'mcAccount.dll'), $LaunchSettings, $staging)) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Required path is missing: $path" }
}
if (Get-Process -Name WpfApp1_cmd -ErrorAction SilentlyContinue) { throw 'Another WpfApp1_cmd process is running.' }
if (@(Get-ChildItem -LiteralPath $staging -Force).Count) { throw 'LCU staging is not empty.' }

# DB上のLINE-1が想定LCUに対応することを確認する。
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

# LCUの構成情報と対象IPを照合し、対象外への書き込みを防ぐ。
[xml] $lineInfo = (Invoke-WebRequest -UseBasicParsing -Uri 'http://192.168.50.10/LCUWeb/api/lines' -TimeoutSec 15).Content
foreach ($suffix in $Device) {
    $machine, $module = $targets[$suffix]
    $bases = @($lineInfo.lines.line.machines.machine | Where-Object { $_.machineName -eq $machine } |
        ForEach-Object { $_.bases.base } |
        Where-Object { @($_.modules.module | Where-Object { $_.dispModule -eq $module }).Count -gt 0 })
    if ($bases.Count -ne 1 -or $bases[0].ipAddr -ne "192.168.50.$suffix") {
        throw "Target mapping differs for $machine / $module."
    }
    $fuji = Join-Path $hostRoot "192.168.50.$suffix"
    if (-not (Test-Path -LiteralPath (Join-Path $fuji $infRelative) -PathType Leaf)) {
        throw "Device INF missing for 192.168.50.$suffix."
    }
    if (@(Get-ChildItem -LiteralPath $fuji -Recurse -Force -Attributes ReparsePoint).Count) {
        throw "Device 192.168.50.$suffix contains a reparse point."
    }
}

# パスとSHA-256を記録し、対象外の変更や復元後の差分を検出する。
function Get-Manifest([string] $Root) {
    @(Get-ChildItem -LiteralPath $Root -File -Recurse -Force | ForEach-Object {
        [pscustomobject]@{
            Path = $_.FullName.Substring($Root.Length + 1)
            Hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    })
}
function Assert-SameManifest($Expected, $Actual, [string] $Message) {
    if (@(Compare-Object $Expected $Actual -Property Path, Hash).Count) { throw $Message }
}
function Read-Sections([string] $Path) {
    $sections = @{}
    $section = $null
    foreach ($line in [IO.File]::ReadAllLines($Path, $encoding)) {
        if ($line -match '^\[(.+)\]$') {
            $section = $Matches[1]
            if ($sections.ContainsKey($section)) { throw "Duplicate INF section: $section" }
            $sections[$section] = @{}
        } elseif ($section -and $line -match '^([^#;=]+)=(.*)$') {
            if ($sections[$section].ContainsKey($Matches[1])) { throw "Duplicate INF key in $section." }
            $sections[$section][$Matches[1]] = $Matches[2]
        }
    }
    return $sections
}
function Write-Inf([string] $Path, [System.Collections.IDictionary] $Sections) {
    $lines = [Collections.Generic.List[string]]::new()
    foreach ($name in $Sections.Keys) {
        $lines.Add("[$name]")
        foreach ($key in $Sections[$name].Keys) { $lines.Add("$key=$($Sections[$name][$key])") }
        $lines.Add('')
    }
    [IO.File]::WriteAllLines($Path, $lines, $encoding)
}
function Assert-Sections($Expected, $Actual, [string] $Message) {
    if ($Expected.Count -ne $Actual.Count) { throw "$Message`: section count differs." }
    foreach ($section in $Expected.Keys) {
        if (-not $Actual.ContainsKey($section) -or $Expected[$section].Count -ne $Actual[$section].Count) {
            throw "$Message`: section differs: $section"
        }
        foreach ($key in $Expected[$section].Keys) {
            if (-not $Actual[$section].ContainsKey($key) -or $Expected[$section][$key] -cne $Actual[$section][$key]) {
                throw "$Message`: value differs: $section / $key"
            }
        }
    }
}
function Test-Sections($Expected, $Actual) {
    if ($Expected.Count -ne $Actual.Count) { return $false }
    foreach ($section in $Expected.Keys) {
        if (-not $Actual.ContainsKey($section) -or $Expected[$section].Count -ne $Actual[$section].Count) {
            return $false
        }
        foreach ($key in $Expected[$section].Keys) {
            if (-not $Actual[$section].ContainsKey($key) -or $Expected[$section][$key] -cne $Actual[$section][$key]) {
                return $false
            }
        }
    }
    return $true
}

[Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance)
$encoding = [Text.Encoding]::GetEncoding(932)
$resultsRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsRoot)
$run = Join-Path $resultsRoot ('{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run -Force | Out-Null
$workbookScript = Join-Path $PSScriptRoot 'Update-InspectionWorkbook.ps1'
# 全対象を単独実行した場合のみLIVE全件の結果を記録する。親ランナー経由では親が記録する。
$inspectionIds = if ((@(Compare-Object (11..15) $Device).Count) -eq 0) {
    @('LIVE-001', 'LIVE-002', 'LIVE-003', 'LIVE-004', 'LIVE-005', 'LIVE-006', 'LIVE-007', 'LIVE-008')
} else {
    @()
}
if (-not $SkipInspectionWorkbook) { & $workbookScript -Action Copy -RunDirectory $run }
$inspectionPassed = $false
Write-Host "Results and original files: $run"

try {
foreach ($suffix in $Device) {
    if (@(Get-ChildItem -LiteralPath $staging -Force).Count) { throw 'LCU staging is not empty before the next case.' }
    $machine, $module = $targets[$suffix]
    $fuji = Join-Path $hostRoot "192.168.50.$suffix"
    $case = Join-Path $run "$suffix"
    $snapshot = Join-Path $case 'original-Fuji'
    $source = Join-Path $case 'update-data'
    $sourcePeripheral = Join-Path $source "Fuji\$peripheral"
    $token = 'InfMatrix-' + [Guid]::NewGuid().ToString('N')
    $deviceDirectory = Join-Path $fuji "$peripheral\$token"
    $sourceDirectory = Join-Path $sourcePeripheral $token
    $infPrefix = "/Fuji/System3/Program/Peripheral/$token"
    $devicePrefix = "/System3/Program/Peripheral/$token"
    # 対象ごとに設定・バージョン・未インストール等の条件を変える。
    $ignoreUnit = ($suffix % 2 -eq 0)
    $sameVersion = ($suffix % 3 -ne 0)
    $blocked = ($suffix % 4 -ne 1)
    $newInstalled = ($suffix % 5 -eq 0)
    $units = [ordered]@{
        MatrixDifferent = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/diff.bin" }
        MatrixRename = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/old.bin"; FuserPath = "$devicePrefix/old-fuser.bin" }
        MatrixSame = [ordered]@{ Attribute = '0'; Version = $(if ($sameVersion) { '2' } else { '1' }); Path = "$devicePrefix/same.bin" }
        MatrixBlocked = [ordered]@{ Attribute = $(if ($blocked) { '2' } else { '0' }); Version = '1'; Path = "$devicePrefix/old-blocked.bin" }
        MatrixStandalone = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/old-standalone.bin" }
    }
    if ($newInstalled) { $units.MatrixNew = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/new.bin" } }
    $updates = [ordered]@{
        MatrixDifferent = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$infPrefix/diff.bin" }
        MatrixRename = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$infPrefix/renamed.bin"; FuserPath = "$infPrefix/renamed-fuser.bin" }
        MatrixSame = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$infPrefix/same.bin" }
        MatrixBlocked = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$infPrefix/blocked.bin" }
        MatrixNew = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$infPrefix/new.bin" }
        MatrixStandalone = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$infPrefix/standalone.bin" }
    }
    # 条件から転送対象、バックアップ対象、転送後INFの期待値を組み立てる。
    $selected = @('MatrixDifferent', 'MatrixRename')
    if (-not $sameVersion) { $selected += 'MatrixSame' }
    if (-not $blocked) { $selected += 'MatrixBlocked' }
    if ($newInstalled -or $ignoreUnit) { $selected += 'MatrixNew' }
    if ($ignoreUnit) { $selected += 'MatrixStandalone' }
    $backupNames = @('diff.bin')
    if (-not $sameVersion) { $backupNames += 'same.bin' }
    if ($newInstalled) { $backupNames += 'new.bin' }
    $expected = [ordered]@{}
    foreach ($name in $units.Keys) {
        $expected[$name] = [ordered]@{}
        foreach ($key in $units[$name].Keys) { $expected[$name][$key] = $units[$name][$key] }
    }
    foreach ($name in $selected) {
        if (-not $expected.Contains($name)) { $expected[$name] = [ordered]@{} }
        foreach ($key in $updates[$name].Keys) {
            $value = $updates[$name][$key]
            $expected[$name][$key] = if ($key -in @('Path', 'FuserPath')) { $value -replace '^/Fuji/', '/' } else { $value }
        }
    }
    $config = @{ units = @($updates.Keys | Where-Object { $_ -ne 'MatrixStandalone' } | ForEach-Object {
        @{ name = @{ '*' = "Virtual-$_" }; components = @($_); mode = 'File'; files = @() }
    }) }
    New-Item -ItemType Directory -Path $case, $sourceDirectory -Force | Out-Null
    # テスト用ファイルやINFを配置する前に、元の装置データを保存・照合する。
    Copy-Item -LiteralPath $fuji -Destination $snapshot -Recurse
    $original = Get-Manifest $fuji
    Assert-SameManifest $original (Get-Manifest $snapshot) 'Original snapshot differs from the device.'
    $configPath = Join-Path $case 'virtual-groups.json'
    $config | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $configPath -Encoding utf8
    Write-Inf (Join-Path $sourcePeripheral 'UpdateCommon.inf') $updates
    New-Item -ItemType Directory -Path (Join-Path $source $peripheral) -Force | Out-Null
    Write-Inf (Join-Path $source "$peripheral\UpdateCommon.inf") $updates
    $sourceNames = @('diff.bin', 'renamed.bin', 'renamed-fuser.bin', 'same.bin', 'blocked.bin', 'new.bin', 'standalone.bin')
    foreach ($name in $sourceNames) {
        [IO.File]::WriteAllText((Join-Path $sourceDirectory $name), $name, [Text.Encoding]::ASCII)
    }
    $deviceNames = @('diff.bin', 'old.bin', 'old-fuser.bin', 'same.bin', 'old-blocked.bin', 'old-standalone.bin')
    if ($newInstalled) { $deviceNames += 'new.bin' }
    $allNames = @($sourceNames + $deviceNames | Select-Object -Unique)
    $touched = $false
    try {
        if (Test-Path -LiteralPath $deviceDirectory) { throw 'Fixture directory unexpectedly exists.' }
        $touched = $true
        New-Item -ItemType Directory -Path $deviceDirectory | Out-Null
        foreach ($name in $deviceNames) {
            [IO.File]::WriteAllText((Join-Path $deviceDirectory $name), $name, [Text.Encoding]::ASCII)
        }
        Write-Inf (Join-Path $fuji $infRelative) $units
        $fixtureManifest = Get-Manifest $fuji
        $argsCommon = @('--nogui', '--line=LINE-1', "--machine=$machine", "--module=$module",
            '--ignore_version=false', "--ignore_unit=$($ignoreUnit.ToString().ToLowerInvariant())",
            '--ignore_machineType=true', "--config=$configPath", "--dataFolder=$source",
            "--dbHost=$($options['--dbHost'])", "--dbName=$($options['--dbName'])",
            "--dbUser=$($options['--dbUser'])", "--dbPass=$($options['--dbPass'])")
        # dry-runの選択結果と、装置データが変更されていないことを確認する。
        $previewLog = Join-Path $case 'preview.log'
        & $exe @argsCommon --dry-run "--log-file=$previewLog" 2>&1 |
            Tee-Object -FilePath (Join-Path $case 'preview-console.log') | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Preview failed for 192.168.50.$suffix`: $LASTEXITCODE" }
        $preview = Get-Content -LiteralPath $previewLog
        foreach ($name in $updates.Keys) {
            $found = @($preview | Where-Object { $_ -match "^\[(?:Virtual-$name|Unknown)\] $name " }).Count
            if ($found -ne [int]($name -in $selected)) { throw "Unexpected plan selection: $name" }
        }
        Assert-SameManifest $fixtureManifest (Get-Manifest $fuji) 'Device changed during preview.'
        if (@(Get-ChildItem -LiteralPath $staging -Force).Count) { throw 'LCU staging is not empty after preview.' }
        # 内容検査とバックアップを有効にして実転送し、完了と転送グループを確認する。
        $log = Join-Path $case 'transfer.log'
        & $exe @argsCommon --execute --inspection=true "--backup=$case\backup" "--log-file=$log" 2>&1 |
            Tee-Object -FilePath (Join-Path $case 'transfer-console.log') | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Transfer failed for 192.168.50.$suffix`: $LASTEXITCODE" }
        $transferLog = Get-Content -LiteralPath $log
        if ($transferLog -notcontains "[Transfer] LINE-1 / $machine / $module`: completed.") {
            throw 'The target transfer did not complete.'
        }
        $expectedGroups = @($selected | Where-Object { $_ -ne 'MatrixStandalone' } | ForEach-Object { "Virtual-$_" })
        if ('MatrixStandalone' -in $selected) { $expectedGroups += 'Unknown' }
        $actualGroups = @($transferLog | Where-Object { $_ -match '^\[Transfer\s+\d+/\d+\] .+ / ([^/]+)$' } |
            ForEach-Object { ($_ -split ' / ')[-1] })
        if (@(Compare-Object $expectedGroups $actualGroups).Count) { throw 'Transferred groups differ from the expected selection.' }
        if (@(Get-ChildItem -LiteralPath $staging -Force).Count) { throw 'LCU staging was not cleared.' }
        # 装置側のINF、ファイルの存在・内容、対象外の変更を確認する。
        Assert-Sections $expected (Read-Sections (Join-Path $fuji $infRelative)) 'Device INF'
        $transferredNames = @($selected | ForEach-Object {
            $fields = $updates[$_]
            [IO.Path]::GetFileName($fields.Path)
            if ($fields.Contains('FuserPath')) { [IO.Path]::GetFileName($fields.FuserPath) }
        })
        foreach ($name in $sourceNames) {
            $path = Join-Path $deviceDirectory $name
            $shouldExist = ($name -in $deviceNames) -or ($name -in $transferredNames)
            if ((Test-Path -LiteralPath $path -PathType Leaf) -ne $shouldExist) { throw "Unexpected device file: $name" }
            if ($shouldExist -and [IO.File]::ReadAllText($path, [Text.Encoding]::ASCII) -cne $name) {
                throw "Unexpected device file content: $name"
            }
        }
        foreach ($name in @('old.bin', 'old-fuser.bin', 'old-blocked.bin', 'old-standalone.bin')) {
            if ([IO.File]::ReadAllText((Join-Path $deviceDirectory $name), [Text.Encoding]::ASCII) -cne $name) {
                throw "Original renamed file changed: $name"
            }
        }
        $after = Get-Manifest $fuji
        $changed = @(Compare-Object $original $after -Property Path, Hash)
        $allowed = @($infRelative) + @($allNames | ForEach-Object { "$peripheral\$token\$_" })
        if (@($changed | Where-Object { $_.Path -notin $allowed }).Count) { throw 'An unrelated device file changed.' }
        # バックアップされたファイルの集合、内容、INFを期待値と照合する。
        $backupInf = @(Get-ChildItem -LiteralPath (Join-Path $case 'backup') -Filter 'UpdateCommon.inf' -File -Recurse)
        if ($backupInf.Count -ne 1) { throw 'Expected one backup INF.' }
        $backupFuji = $backupInf[0].Directory.Parent.Parent.Parent.FullName
        $backupFiles = @(Get-ChildItem -LiteralPath $backupFuji -File -Recurse |
            ForEach-Object { $_.FullName.Substring($backupFuji.Length + 1) })
        $expectedBackup = @($infRelative) + @($backupNames | ForEach-Object { "$peripheral\$token\$_" })
        if (@(Compare-Object $expectedBackup $backupFiles).Count) { throw 'Backup file set differs.' }
        foreach ($name in $backupNames) {
            if ([IO.File]::ReadAllText((Join-Path $backupFuji "$peripheral\$token\$name"), [Text.Encoding]::ASCII) -cne $name) {
                throw "Backup content differs: $name"
            }
            $backupSections = [ordered]@{}
            foreach ($name in $units.Keys) {
                if ([IO.Path]::GetFileName($units[$name].Path) -in $backupNames) {
                    $backupSections[$name] = $units[$name]
                }
            }
            Assert-Sections $backupSections (Read-Sections $backupInf[0].FullName) 'Backup INF'
        }
        Copy-Item -LiteralPath (Join-Path $fuji $infRelative) -Destination (Join-Path $case 'device-after.inf')
        Write-Host "PASS: 192.168.50.$suffix ($machine / $module), ignore_unit=$ignoreUnit."
    } finally {
        if ($touched) {
            # 失敗時もテスト後のデータを保存し、安全に復元できる状態か確認する。
            try {
                if (Test-Path -LiteralPath $deviceDirectory) {
                    Copy-Item -LiteralPath $deviceDirectory -Destination (Join-Path $case 'device-fixture-after') -Recurse
                }
            } finally {
                Assert-SameManifest $original (Get-Manifest $snapshot) "Original snapshot changed; device retained: $snapshot"
                $deviceInf = Join-Path $fuji $infRelative
                $originalInf = Join-Path $snapshot $infRelative
                if (-not (Test-Path -LiteralPath $deviceInf -PathType Leaf)) {
                    throw "Device INF is missing; device retained for investigation: $deviceInf"
                }
                if ((Get-FileHash -LiteralPath $deviceInf).Hash -ne (Get-FileHash -LiteralPath $originalInf).Hash) {
                    $infLines = [IO.File]::ReadAllLines($deviceInf, $encoding)
                    $unexpectedLines = @($infLines | Where-Object {
                        $_ -notmatch '^\s*$' -and $_ -notmatch '^\[[^\[\]\r\n]+\]$' -and
                        $_ -notmatch '^[^#;=\r\n]+=[^\r\n]*$' -and
                        $_ -notmatch '^;UpdateCommon\.inf\(\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}\)$'
                    })
                    if ($unexpectedLines.Count -or @($infLines | Where-Object { $_ -match '^;UpdateCommon\.inf\(' }).Count -gt 1) {
                        throw "Device INF has unexpected lines; device retained for investigation: $deviceInf"
                    }
                    $currentSections = Read-Sections $deviceInf
                    if (-not (Test-Sections $units $currentSections) -and -not (Test-Sections $expected $currentSections)) {
                        throw "Device INF has unexpected content; device retained for investigation: $deviceInf"
                    }
                }
                $changes = @(Compare-Object $original (Get-Manifest $fuji) -Property Path, Hash)
                $fixturePaths = @($allNames | ForEach-Object { "$peripheral\$token\$_" })
                if (@($changes | Where-Object { $_.Path -ne $infRelative -and $_.Path -notin $fixturePaths }).Count) {
                    throw "Unrelated device files changed; device retained for investigation: $fuji"
                }
                if (Test-Path -LiteralPath $deviceDirectory -PathType Leaf) {
                    throw "Fixture path is not a directory; device retained: $deviceDirectory"
                }
                if (Test-Path -LiteralPath $deviceDirectory -PathType Container) {
                    if ((Get-Item -LiteralPath $deviceDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                        throw "Fixture directory is a reparse point; device retained: $deviceDirectory"
                    }
                    foreach ($entry in @(Get-ChildItem -LiteralPath $deviceDirectory -Force)) {
                        if ($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                            $entry.Name -notin $allNames -or [IO.File]::ReadAllText($entry.FullName, [Text.Encoding]::ASCII) -cne $entry.Name) {
                            throw "Unexpected fixture content retained for investigation: $($entry.FullName)"
                        }
                    }
                }
                # 想定外の変更がない場合だけINFを復元し、テスト用ファイルを削除する。
                Copy-Item -LiteralPath (Join-Path $snapshot $infRelative) -Destination (Join-Path $fuji $infRelative) -Force
                foreach ($name in $allNames) {
                    $path = Join-Path $deviceDirectory $name
                    if (Test-Path -LiteralPath $path -PathType Leaf) { Remove-Item -LiteralPath $path }
                }
                if (Test-Path -LiteralPath $deviceDirectory) {
                    if (@(Get-ChildItem -LiteralPath $deviceDirectory -Force).Count) {
                        throw "Unexpected fixture files retained in $deviceDirectory. Original snapshot: $snapshot"
                    }
                    Remove-Item -LiteralPath $deviceDirectory
                }
                Assert-SameManifest $original (Get-Manifest $fuji) "Device restoration differs. Original snapshot: $snapshot"
                Write-Host "Restored and verified: 192.168.50.$suffix"
            }
        }
    }
}
$inspectionPassed = $true
}
finally {
    if (-not $SkipInspectionWorkbook -and $inspectionIds.Count -gt 0) {
        & $workbookScript -Action Update -RunDirectory $run -Sheet '機能検査' `
            -InspectionIds $inspectionIds -Passed $inspectionPassed
    }
}
Write-Host "PASS: all requested INF matrix cases. Results: $run"
