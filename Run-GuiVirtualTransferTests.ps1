[CmdletBinding()]
param(
    [switch] $AllowLiveTransfer,
    [ValidateSet('Success', 'InfMismatch', 'Cancel', 'Progress', 'PathChange', 'FileMismatch', 'PathMismatch')]
    [string] $Scenario = 'Success',
    [string] $LaunchSettings = (Join-Path $PSScriptRoot 'WpfApp1_cmd\Properties\launchSettings.json'),
    [string] $ResultsRoot = (Join-Path $PSScriptRoot 'Logs'),
    [switch] $SkipInspectionWorkbook
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $AllowLiveTransfer) {
    throw 'Reserve the Windows desktop, LCU_1, and devices 192.168.50.11 and 192.168.50.12 before using -AllowLiveTransfer.'
}
$appDir = Join-Path $PSScriptRoot 'WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0'
$hostRoot = 'C:\Users\ka.makihara\develop\peripheralTool\docker\LCU_1\ftp'
$device = Join-Path $hostRoot '192.168.50.11'
$otherDevice = Join-Path $hostRoot '192.168.50.12'
$staging = Join-Path $hostRoot '192.168.50.10\MCFiles'
$peripheral = 'System3\Program\Peripheral'
$infRelative = "$peripheral\UpdateCommon.inf"
foreach ($path in @($LaunchSettings, (Join-Path $appDir 'mcAccount.dll'), $device, $otherDevice, $staging, (Join-Path $device $infRelative))) {
    if (-not (Test-Path -LiteralPath $path)) { throw "Required path is missing: $path" }
}
if (Get-Process -Name WpfApp1_cmd -ErrorAction SilentlyContinue) { throw 'Another WpfApp1_cmd process is running.' }
if (@(Get-ChildItem -LiteralPath $staging -Force).Count) { throw 'LCU staging is not empty.' }
foreach ($path in @($device, $otherDevice, $staging)) {
    if (@(Get-ChildItem -LiteralPath $path -Recurse -Force -Attributes ReparsePoint).Count) {
        throw "Reparse points are not allowed: $path"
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
foreach ($key in @('--dbName', '--dbUser', '--dbPass')) {
    if (-not $options.ContainsKey($key) -or [string]::IsNullOrWhiteSpace($options[$key])) {
        throw "Launch settings must specify $key."
    }
}
if (-not $options.ContainsKey('--dbHost')) { $options['--dbHost'] = 'localhost:1521' }
Add-Type -Path (Join-Path $appDir 'Oracle.ManagedDataAccess.dll')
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
foreach ($entry in @(@('1-L', '192.168.50.11'), @('2-L', '192.168.50.12'))) {
    $bases = @($lineInfo.lines.line.machines.machine | Where-Object { $_.machineName -eq 'Machine_1' } |
        ForEach-Object { $_.bases.base } |
        Where-Object { @($_.modules.module | Where-Object { $_.dispModule -eq $entry[0] }).Count -gt 0 })
    if ($bases.Count -ne 1 -or $bases[0].ipAddr -ne $entry[1]) { throw "Unexpected target mapping for $($entry[0])." }
}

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
function Write-Sections([string] $Path, [System.Collections.IDictionary] $Sections) {
    $lines = [Collections.Generic.List[string]]::new()
    foreach ($name in $Sections.Keys) {
        $lines.Add("[$name]")
        foreach ($key in $Sections[$name].Keys) { $lines.Add("$key=$($Sections[$name][$key])") }
        $lines.Add('')
    }
    [IO.File]::WriteAllLines($Path, $lines, $encoding)
}
function Assert-Sections($Expected, $Actual, [string] $Message, [switch] $AllowPartialVersions) {
    if ($Expected.Count -ne $Actual.Count) { throw "$Message`: section count differs." }
    foreach ($name in $Expected.Keys) {
        if (-not $Actual.ContainsKey($name) -or $Expected[$name].Count -ne $Actual[$name].Count) {
            throw "$Message`: section differs: $name"
        }
        foreach ($key in $Expected[$name].Keys) {
            if (-not $Actual[$name].ContainsKey($key)) { throw "$Message`: key missing: $name / $key" }
            if ($AllowPartialVersions -and $key -eq 'Version' -and $name -in @('MatrixA', 'MatrixB', 'MatrixC')) {
                if ($Actual[$name][$key] -notin @('1', '2')) { throw "$Message`: unexpected version: $name" }
            } elseif ($Expected[$name][$key] -cne $Actual[$name][$key]) {
                throw "$Message`: value differs: $name / $key"
            }
        }
    }
}

[Text.Encoding]::RegisterProvider([Text.CodePagesEncodingProvider]::Instance)
$encoding = [Text.Encoding]::GetEncoding(932)
$resolvedResultsRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsRoot)
[IO.Directory]::CreateDirectory($resolvedResultsRoot) | Out-Null
$run = Join-Path $resolvedResultsRoot ('{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run -ErrorAction Stop | Out-Null
$workbookScript = Join-Path $PSScriptRoot 'Update-InspectionWorkbook.ps1'
$inspectionIds = switch ($Scenario) {
    'Success' { @('GUI-005'); break }
    'InfMismatch' { @('GUI-009'); break }
    'Cancel' { @('GUI-011'); break }
    'Progress' { @('GUI-007'); break }
    'PathChange' { @('GUI-008'); break }
    'FileMismatch' { @('GUI-009'); break }
    'PathMismatch' { @('GUI-008'); break }
}
if (-not $SkipInspectionWorkbook) { & $workbookScript -Action Copy -RunDirectory $run }
$inspectionPassed = $false
Write-Host "Results and original files: $run"
& dotnet build (Join-Path $PSScriptRoot 'FlaUiSmoke\FlaUiSmoke.csproj') --no-restore
if ($LASTEXITCODE -ne 0) { throw 'GUI harness build failed.' }
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vsPath = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -property installationPath
if ($LASTEXITCODE -ne 0 -or -not $vsPath) { throw 'Visual Studio MSBuild was not found.' }
$msbuild = Join-Path $vsPath 'MSBuild\Current\Bin\MSBuild.exe'
$out = (Join-Path $run 'fault-app').TrimEnd('\') + '\'
$solutionDir = $PSScriptRoot.TrimEnd('\') + '\'
& $msbuild (Join-Path $PSScriptRoot 'WpfApp1_cmd\WpfApp1_cmd.csproj') /t:Build `
    /p:Configuration=Debug /p:Platform=x64 /p:GuiTestFaultInjection=true `
    "/p:SolutionDir=$solutionDir" "/p:OutDir=$out" /v:quiet /clp:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw 'Fault-injection application build failed.' }
$exe = Join-Path $out 'WpfApp1_cmd.exe'
foreach ($path in @($exe, (Join-Path $out 'mcAccount.dll'))) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Fault build is missing: $path" }
}

$snapshot = Join-Path $run 'original-Fuji'
$original = Get-Manifest $device
$otherOriginal = Get-Manifest $otherDevice
Copy-Item -LiteralPath $device -Destination $snapshot -Recurse
Assert-SameManifest $original (Get-Manifest $snapshot) 'Original snapshot does not match the device.'
$token = 'GuiVirtual-' + [Guid]::NewGuid().ToString('N')
$deviceDirectory = Join-Path $device "$peripheral\$token"
$source = Join-Path $run 'update-data'
$sourcePeripheral = Join-Path $source "Fuji\$peripheral"
$sourceDirectory = Join-Path $sourcePeripheral $token
$prefix = "/Fuji/System3/Program/Peripheral/$token"
$devicePrefix = "/System3/Program/Peripheral/$token"
$progressScenario = $Scenario -eq 'Progress'
$pathChangeScenario = $Scenario -eq 'PathChange'
$pathMismatchScenario = $Scenario -eq 'PathMismatch'
$names = if ($progressScenario) { @('a.bin', 'b.bin', 'c.bin', 'untouched.bin') } else { @('a.bin', 'a-fuser.bin', 'b.bin', 'untouched.bin') }
$initialDeviceNames = if ($pathChangeScenario) { @('a-old.bin', 'a-fuser-old.bin', 'b-old.bin', 'untouched.bin') } else { @($names) }
$fixtureNames = if ($pathChangeScenario) { @($names) + @('a-old.bin', 'a-fuser-old.bin', 'b-old.bin') } else { @($names) }
$backupNames = if ($pathChangeScenario) { @() } elseif ($progressScenario) { @('a.bin', 'b.bin', 'c.bin') } elseif ($pathMismatchScenario) { @('a.bin', 'a-fuser.bin') } else { @('a.bin', 'a-fuser.bin', 'b.bin') }
$installed = [ordered]@{
    MatrixA = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/$(if ($pathChangeScenario) { 'a-old.bin' } else { 'a.bin' })"; FuserPath = "$devicePrefix/$(if ($pathChangeScenario) { 'a-fuser-old.bin' } else { 'a-fuser.bin' })" }
    MatrixB = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/$(if ($pathChangeScenario) { 'b-old.bin' } else { 'b.bin' })" }
    MatrixUntouched = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/untouched.bin" }
}
$updates = [ordered]@{
    MatrixA = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$prefix/a.bin"; FuserPath = "$prefix/a-fuser.bin" }
    MatrixB = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$prefix/b.bin" }
    MatrixUntouched = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$prefix/untouched.bin" }
}
if ($progressScenario) {
    $installed.Remove('MatrixA')
    $updates.Remove('MatrixA')
    $installed = [ordered]@{
        MatrixUntouched = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/untouched.bin" }
        MatrixA = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/a.bin" }
        MatrixB = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/b.bin" }
        MatrixC = [ordered]@{ Attribute = '0'; Version = '1'; Path = "$devicePrefix/c.bin" }
    }
    $updates = [ordered]@{
        MatrixUntouched = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$prefix/untouched.bin" }
        MatrixA = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$prefix/a.bin" }
        MatrixB = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$prefix/b.bin" }
        MatrixC = [ordered]@{ Attribute = '0'; Version = '2'; Path = "$prefix/c.bin" }
    }
}
$expectedAfter = [ordered]@{ MatrixUntouched = $installed.MatrixUntouched }
foreach ($name in @('MatrixA', 'MatrixB') + $(if ($progressScenario) { @('MatrixC') })) {
    $expectedAfter[$name] = [ordered]@{}
    foreach ($key in $updates[$name].Keys) {
        $value = $updates[$name][$key]
        $expectedAfter[$name][$key] = if ($key -in @('Path', 'FuserPath')) { $value -replace '^/Fuji/', '/' } else { $value }
    }
}
if ($pathMismatchScenario) { $expectedAfter.MatrixB = $installed.MatrixB }
$configUnits = @(
    @{ name = @{ '*' = 'Virtual-A' }; components = @('MatrixA'); mode = 'File'; files = @() },
    @{ name = @{ '*' = 'Virtual-B' }; components = @('MatrixB'); mode = 'File'; files = @() }
)
if ($pathMismatchScenario) {
    $configUnits[0] = @{ name = @{ '*' = 'MatrixUntouched' }; components = @('MatrixA'); mode = 'Folder'; files = @() }
}
if ($progressScenario) {
    $configUnits = @(@{ name = @{ '*' = 'Virtual-Unselected' }; components = @('MatrixUntouched'); mode = 'File'; files = @() }) + $configUnits
    $configUnits += @{ name = @{ '*' = 'Virtual-C' }; components = @('MatrixC'); mode = 'File'; files = @() }
} else {
    $configUnits += @{ name = @{ '*' = 'Virtual-Unselected' }; components = @('MatrixUntouched'); mode = 'File'; files = @() }
}
$config = @{ units = $configUnits }
New-Item -ItemType Directory -Path $sourceDirectory -Force | Out-Null
$config | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $source 'groups.json') -Encoding utf8
Write-Sections (Join-Path $sourcePeripheral 'UpdateCommon.inf') $updates
New-Item -ItemType Directory -Path (Join-Path $source $peripheral) -Force | Out-Null
Write-Sections (Join-Path $source "$peripheral\UpdateCommon.inf") $updates
Write-Sections (Join-Path $run 'initial-virtual.inf') $installed
foreach ($name in $names) { [IO.File]::WriteAllText((Join-Path $sourceDirectory $name), $name, [Text.Encoding]::ASCII) }

$changed = $false
$directoryCreated = $false
$previousLive = $env:PERIPHERAL_LIVE_TEST
$inspectionPassed = $false
try {
    Assert-SameManifest $original (Get-Manifest $device) 'Device changed after snapshot; no test started.'
    Assert-SameManifest $otherOriginal (Get-Manifest $otherDevice) 'Unselected device changed after snapshot.'
    if (@(Get-ChildItem -LiteralPath $staging -Force).Count -or (Test-Path -LiteralPath $deviceDirectory)) {
        throw 'Staging or virtual device directory unexpectedly exists.'
    }
    New-Item -ItemType Directory -Path $deviceDirectory -ErrorAction Stop | Out-Null
    $directoryCreated = $true
    foreach ($name in $initialDeviceNames) { [IO.File]::WriteAllText((Join-Path $deviceDirectory $name), $name, [Text.Encoding]::ASCII) }
    $changed = $true
    Copy-Item -LiteralPath (Join-Path $run 'initial-virtual.inf') -Destination (Join-Path $device $infRelative) -Force
    $env:PERIPHERAL_LIVE_TEST = '1'
    $harness = Join-Path $PSScriptRoot 'FlaUiSmoke\bin\Debug\net9.0-windows8.0\FlaUiSmoke.dll'
    $guiScenario = switch ($Scenario) {
        'InfMismatch' { '--actual-live-virtual-inf-mismatch'; break }
        'Cancel' { '--actual-live-virtual-cancel'; break }
        'Progress' { '--actual-live-virtual-progress'; break }
        'PathChange' { '--actual-live-virtual-path-change'; break }
        'PathMismatch' { '--actual-live-virtual-path-mismatch'; break }
        'FileMismatch' { '--actual-live-virtual-file-mismatch'; break }
        default { '--actual-live-virtual' }
    }
    $log = Join-Path $run 'transfer.log'
    & dotnet $harness $guiScenario $exe $LaunchSettings $log $source (Join-Path $run 'backup') 2>&1 |
        Tee-Object -FilePath (Join-Path $run 'transfer-console.log')
    if ($LASTEXITCODE -ne 0) { throw "GUI virtual transfer failed: $LASTEXITCODE" }
    Assert-Sections $(if ($Scenario -in @('Cancel', 'FileMismatch')) { $installed } else { $expectedAfter }) (Read-Sections (Join-Path $device $infRelative)) 'Device INF'
    foreach ($name in $names) {
        if ([IO.File]::ReadAllText((Join-Path $deviceDirectory $name), [Text.Encoding]::ASCII) -cne $name) {
            throw "Unexpected virtual device file content: $name"
        }
    }
    if ($pathChangeScenario) {
        foreach ($name in @('a-old.bin', 'a-fuser-old.bin', 'b-old.bin')) {
            if ([IO.File]::ReadAllText((Join-Path $deviceDirectory $name), [Text.Encoding]::ASCII) -cne $name) {
                throw "Unexpected legacy-path file content: $name"
            }
        }
    }
    $backupInf = @(Get-ChildItem -LiteralPath (Join-Path $run 'backup') -Filter 'UpdateCommon.inf' -File -Recurse)
    if ($backupInf.Count -ne 1) { throw 'Expected one backup INF.' }
    $backupFuji = $backupInf[0].Directory.Parent.Parent.Parent.FullName
    $backupPaths = @(Get-ChildItem -LiteralPath $backupFuji -File -Recurse |
        ForEach-Object { $_.FullName.Substring($backupFuji.Length + 1) })
    $expectedBackup = @($infRelative) + @($backupNames | ForEach-Object { "$peripheral\$token\$_" })
    if (@(Compare-Object $expectedBackup $backupPaths).Count) { throw 'Backup file set differs.' }
    foreach ($name in $backupNames) {
        if ([IO.File]::ReadAllText((Join-Path $backupFuji "$peripheral\$token\$name"), [Text.Encoding]::ASCII) -cne $name) {
            throw "Backup content differs: $name"
        }
    }
    if ($pathChangeScenario) {
        Assert-Sections ([ordered]@{}) (Read-Sections $backupInf[0].FullName) 'Backup INF'
    } else {
        $backupSections = [ordered]@{ MatrixA = $installed.MatrixA }
        if (-not $pathMismatchScenario) { $backupSections.MatrixB = $installed.MatrixB }
        if ($progressScenario) { $backupSections.MatrixC = $installed.MatrixC }
        Assert-Sections $backupSections (Read-Sections $backupInf[0].FullName) 'Backup INF'
    }
    Assert-SameManifest $otherOriginal (Get-Manifest $otherDevice) 'Unselected device changed.'
    if ($Scenario -eq 'Success' -and @(Get-ChildItem -LiteralPath $staging -Force).Count) {
        throw 'LCU staging was not cleared.'
    }
    if ($Scenario -in @('InfMismatch', 'Cancel', 'FileMismatch')) {
        $stagedExpected = @('a.bin', 'a-fuser.bin', 'b.bin' | ForEach-Object { "Fuji\$peripheral\$token\$_" })
        if ($Scenario -eq 'InfMismatch') {
            $stagedExpected += 'UpdateCommon.inf'
        } elseif ($Scenario -eq 'Cancel') {
            $roots = @(Get-ChildItem -LiteralPath $staging -Directory -Force |
                Where-Object { $_.Name -match '^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$' })
            if ($roots.Count -ne 1) { throw 'Expected one cancelled-inspection staging directory; content retained.' }
            $stagedExpected += @('a.bin', 'a-fuser.bin' | ForEach-Object { "$($roots[0].Name)\MCFiles\Fuji\$peripheral\$token\$_" })
        }
        $stagedActual = @(Get-ChildItem -LiteralPath $staging -File -Recurse -Force |
            ForEach-Object { $_.FullName.Substring($staging.Length + 1) })
        if (@(Compare-Object $stagedExpected $stagedActual).Count -or
            @(Get-ChildItem -LiteralPath $staging -Recurse -Force -Attributes ReparsePoint).Count) {
            throw 'Unexpected staging content; retained for investigation.'
        }
        $allowedDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($path in $stagedExpected) {
            $parent = Split-Path -Parent $path
            while ($parent) {
                [void] $allowedDirectories.Add($parent)
                $parent = Split-Path -Parent $parent
            }
        }
        foreach ($directory in @(Get-ChildItem -LiteralPath $staging -Directory -Recurse -Force)) {
            $relative = $directory.FullName.Substring($staging.Length + 1)
            if (-not $allowedDirectories.Contains($relative)) {
                throw "Unexpected staging directory retained: $relative"
            }
        }
        foreach ($name in @('a.bin', 'a-fuser.bin', 'b.bin')) {
            if ([IO.File]::ReadAllText((Join-Path $staging "Fuji\$peripheral\$token\$name"), [Text.Encoding]::ASCII) -cne $name) {
                throw "Unexpected staged file content: $name"
            }
        }
        if ($Scenario -eq 'InfMismatch' -and (Get-FileHash -LiteralPath (Join-Path $staging 'UpdateCommon.inf')).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $device $infRelative)).Hash) { throw 'Unexpected staged INF.' }
        if ($Scenario -eq 'Cancel') {
            foreach ($name in @('a.bin', 'a-fuser.bin')) {
                if ([IO.File]::ReadAllText((Join-Path $roots[0].FullName "MCFiles\Fuji\$peripheral\$token\$name"), [Text.Encoding]::ASCII) -cne $name) {
                    throw "Unexpected cancelled-inspection file content: $name"
                }
            }
        }
        Copy-Item -LiteralPath $staging -Destination (Join-Path $run 'retained-staging') -Recurse
        foreach ($path in $stagedExpected) { Remove-Item -LiteralPath (Join-Path $staging $path) }
        foreach ($directory in @(Get-ChildItem -LiteralPath $staging -Directory -Recurse -Force | Sort-Object { $_.FullName.Length } -Descending)) {
            if (@(Get-ChildItem -LiteralPath $directory.FullName -Force).Count -eq 0) { Remove-Item -LiteralPath $directory.FullName }
        }
        if (@(Get-ChildItem -LiteralPath $staging -Force).Count) { throw 'Unexpected staging content remains.' }
    }
    $inspectionPassed = $true
    Write-Host "PASS ($Scenario): backup including FuserPath, virtual transfer, device INF, and unselected device."
} catch {
    Write-Error $_ -ErrorAction Continue
    throw
} finally {
    $cleanupPassed = $false
    try {
        $env:PERIPHERAL_LIVE_TEST = $previousLive
        $cleanupErrors = [Collections.Generic.List[string]]::new()
        $safeRestore = $true
        try {
        Assert-SameManifest $original (Get-Manifest $snapshot) "Original snapshot changed: $snapshot"
        Assert-SameManifest $otherOriginal (Get-Manifest $otherDevice) 'Unselected device changed.'
        $allowedPaths = @($infRelative) + @($fixtureNames | ForEach-Object { "$peripheral\$token\$_" })
        $differences = @(Compare-Object $original (Get-Manifest $device) -Property Path, Hash)
        if (@($differences | Where-Object { $_.Path -notin $allowedPaths }).Count) {
            throw 'An unrelated device file changed.'
        }
        if ($changed) {
            $currentInf = Join-Path $device $infRelative
            if (-not (Test-Path -LiteralPath $currentInf -PathType Leaf)) { throw 'Device INF is missing.' }
            Copy-Item -LiteralPath $currentInf -Destination (Join-Path $run 'device-after.inf')
            if ((Get-FileHash -LiteralPath $currentInf).Hash -ne (Get-FileHash -LiteralPath (Join-Path $snapshot $infRelative)).Hash) {
                $infLines = [IO.File]::ReadAllLines($currentInf, $encoding)
                $unexpectedLines = @($infLines | Where-Object {
                    $_ -notmatch '^\s*$' -and $_ -notmatch '^\[[^\[\]\r\n]+\]$' -and
                    $_ -notmatch '^[^#;=\r\n]+=[^\r\n]*$' -and
                    $_ -notmatch '^;UpdateCommon\.inf\(\d{4}/\d{2}/\d{2} \d{2}:\d{2}:\d{2}\)$'
                })
                if ($unexpectedLines.Count -or @($infLines | Where-Object { $_ -match '^;UpdateCommon\.inf\(' }).Count -gt 1) {
                    throw 'Device INF contains unexpected lines.'
                }
                $currentSections = Read-Sections $currentInf
                if ($pathChangeScenario) {
                    try {
                        Assert-Sections $installed $currentSections 'Device INF before restoration'
                    } catch {
                        Assert-Sections $expectedAfter $currentSections 'Device INF before restoration'
                    }
                } else {
                    Assert-Sections $installed $currentSections 'Device INF before restoration' -AllowPartialVersions
                }
            }
        }
        if ($directoryCreated) {
            if (-not (Test-Path -LiteralPath $deviceDirectory -PathType Container) -or
                ((Get-Item -LiteralPath $deviceDirectory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Fixture directory is missing or is a reparse point.'
            }
            foreach ($entry in @(Get-ChildItem -LiteralPath $deviceDirectory -Force)) {
                if ($entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                    $entry.Name -notin $fixtureNames -or [IO.File]::ReadAllText($entry.FullName, [Text.Encoding]::ASCII) -cne $entry.Name) {
                    throw "Unexpected fixture content: $($entry.FullName)"
                }
            }
        }
        } catch {
            $safeRestore = $false
            $cleanupErrors.Add("Device retained for investigation; original snapshot: $snapshot. $($_.Exception.Message)")
        }
        if ($safeRestore -and $changed) {
        $currentInf = Join-Path $device $infRelative
        try {
            if ((Get-FileHash -LiteralPath $currentInf).Hash -ne (Get-FileHash -LiteralPath (Join-Path $snapshot $infRelative)).Hash) {
                Copy-Item -LiteralPath (Join-Path $snapshot $infRelative) -Destination $currentInf -Force
            }
        } catch { $cleanupErrors.Add("Device INF retained; original snapshot: $snapshot. $($_.Exception.Message)") }
        }
        if ($safeRestore -and $directoryCreated -and $cleanupErrors.Count -eq 0) {
        try {
            if (@(Get-ChildItem -LiteralPath $deviceDirectory -Recurse -Force -Attributes ReparsePoint).Count) {
                throw "Reparse point retained in $deviceDirectory."
            }
            foreach ($name in $fixtureNames) {
                $path = Join-Path $deviceDirectory $name
                if (Test-Path -LiteralPath $path -PathType Leaf) {
                    if ([IO.File]::ReadAllText($path, [Text.Encoding]::ASCII) -cne $name) {
                        throw "Unexpected virtual device file retained: $path"
                    }
                    Remove-Item -LiteralPath $path
                }
            }
            if (@(Get-ChildItem -LiteralPath $deviceDirectory -Force).Count) {
                throw "Unexpected virtual files retained: $deviceDirectory"
            }
            Remove-Item -LiteralPath $deviceDirectory
        } catch { $cleanupErrors.Add($_.Exception.Message) }
        }
        try { Assert-SameManifest $original (Get-Manifest $device) "Device restoration differs. Original snapshot: $snapshot" }
        catch { $cleanupErrors.Add($_.Exception.Message) }
        try { Assert-SameManifest $otherOriginal (Get-Manifest $otherDevice) 'Unselected device changed; it was not restored automatically.' }
        catch { $cleanupErrors.Add($_.Exception.Message) }
        if (@(Get-ChildItem -LiteralPath $staging -Force).Count) {
            $cleanupErrors.Add("LCU staging is not empty; retained for investigation: $staging")
        }
        if ($cleanupErrors.Count) { throw ($cleanupErrors -join [Environment]::NewLine) }
        Write-Host 'Device restored and verified; unselected device unchanged.'
        $cleanupPassed = $true
    }
    finally {
        if (-not $SkipInspectionWorkbook -and $inspectionIds.Count -gt 0) {
            $evidencePath = Join-Path $run 'transfer.log'
            if (-not (Test-Path -LiteralPath $evidencePath -PathType Leaf)) {
                $evidencePath = $null
            }
            & $workbookScript -Action Update -RunDirectory $run -Sheet 'GUI検査' `
                -InspectionIds $inspectionIds -Passed ($inspectionPassed -and $cleanupPassed) `
                -EvidencePath $evidencePath
        }
    }
}
