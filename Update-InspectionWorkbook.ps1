[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Copy', 'Update', 'Clear')]
    [string] $Action,

    [Parameter(Mandatory)]
    [string] $RunDirectory,

    [string] $Sheet,
    [string[]] $InspectionIds = @(),
    [bool] $Passed = $false,
    [string] $EvidencePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$sourcePath = Join-Path $PSScriptRoot '検査仕様書.xlsx'
$workbookPath = Join-Path $RunDirectory '検査仕様書.xlsx'

if ($Action -eq 'Copy') {
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
        throw "Inspection workbook not found: $sourcePath"
    }
    [IO.Directory]::CreateDirectory($RunDirectory) | Out-Null
    if (Test-Path -LiteralPath $workbookPath) {
        throw "Inspection workbook already exists: $workbookPath"
    }
    Copy-Item -LiteralPath $sourcePath -Destination $workbookPath
    Write-Host "Inspection workbook copied: $workbookPath"
    return
}

if ([string]::IsNullOrWhiteSpace($Sheet) -or $InspectionIds.Count -eq 0) {
    throw 'Update requires a sheet name and at least one inspection ID.'
}
if (-not (Test-Path -LiteralPath $workbookPath -PathType Leaf)) {
    throw "Run workbook not found: $workbookPath"
}

function Read-ZipXml([System.IO.Compression.ZipArchiveEntry] $Entry) {
    $stream = $Entry.Open()
    try {
        $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8)
        try { return [xml] $reader.ReadToEnd() }
        finally { $reader.Dispose() }
    }
    finally { $stream.Dispose() }
}

function Get-CellText([System.Xml.XmlElement] $Cell, [System.Collections.Generic.List[string]] $SharedStrings) {
    if ($Cell.GetAttribute('t') -eq 'inlineStr') {
        return (($Cell.SelectNodes(".//*[local-name()='t']") |
            ForEach-Object { $_.InnerText }) -join '')
    }
    $value = $Cell.SelectSingleNode("./*[local-name()='v']")
    if ($null -eq $value) { return '' }
    if ($Cell.GetAttribute('t') -eq 's') {
        return $SharedStrings[[int] $value.InnerText]
    }
    return $value.InnerText
}

function Get-ColumnIndex([string] $Reference) {
    $letters = [regex]::Match($Reference, '^[A-Z]+').Value
    $index = 0
    foreach ($letter in $letters.ToCharArray()) {
        $index = ($index * 26) + ([int] $letter - [int] [char] 'A' + 1)
    }
    return $index
}

function Set-CellText(
    [System.Xml.XmlDocument] $Document,
    [System.Xml.XmlElement] $Row,
    [string] $Reference,
    [string] $Value,
    [string] $Namespace
) {
    $cell = $Row.SelectSingleNode("./*[local-name()='c'][@r='$Reference']")
    if ($null -eq $cell) {
        $cell = $Document.CreateElement('c', $Namespace)
        $cell.SetAttribute('r', $Reference)
        $insertBefore = $null
        foreach ($existing in $Row.SelectNodes("./*[local-name()='c']")) {
            if ((Get-ColumnIndex $existing.GetAttribute('r')) -gt (Get-ColumnIndex $Reference)) {
                $insertBefore = $existing
                break
            }
        }
        if ($null -eq $insertBefore) {
            $Row.AppendChild($cell) | Out-Null
        }
        else {
            $Row.InsertBefore($cell, $insertBefore) | Out-Null
        }
    }

    while ($cell.HasChildNodes) {
        $cell.RemoveChild($cell.FirstChild) | Out-Null
    }
    $cell.SetAttribute('t', 'inlineStr')
    $inline = $Document.CreateElement('is', $Namespace)
    $text = $Document.CreateElement('t', $Namespace)
    $text.InnerText = $Value
    $inline.AppendChild($text) | Out-Null
    $cell.AppendChild($inline) | Out-Null
}

$archive = [System.IO.Compression.ZipFile]::Open(
    $workbookPath,
    [System.IO.Compression.ZipArchiveMode]::Update)
try {
    $workbookEntry = $archive.GetEntry('xl/workbook.xml')
    $relationshipsEntry = $archive.GetEntry('xl/_rels/workbook.xml.rels')
    if ($null -eq $workbookEntry -or $null -eq $relationshipsEntry) {
        throw 'Workbook metadata is incomplete.'
    }
    $workbook = Read-ZipXml $workbookEntry
    $relationships = Read-ZipXml $relationshipsEntry
    $sheetNode = $workbook.SelectSingleNode(
        "/*[local-name()='workbook']/*[local-name()='sheets']/*[local-name()='sheet'][@name='$Sheet']")
    if ($null -eq $sheetNode) {
        throw "Inspection sheet not found: $Sheet"
    }
    $relationshipId = $sheetNode.GetAttribute(
        'id',
        'http://schemas.openxmlformats.org/officeDocument/2006/relationships')
    $relationship = $relationships.SelectSingleNode(
        "/*[local-name()='Relationships']/*[local-name()='Relationship'][@Id='$relationshipId']")
    if ($null -eq $relationship) {
        throw "Worksheet relationship not found: $Sheet"
    }
    $worksheetTarget = $relationship.GetAttribute('Target').TrimStart('/')
    $worksheetEntryName = if ($worksheetTarget.StartsWith('xl/', [StringComparison]::OrdinalIgnoreCase)) {
        $worksheetTarget
    } else {
        "xl/$worksheetTarget"
    }
    $worksheetEntry = $archive.GetEntry($worksheetEntryName)
    if ($null -eq $worksheetEntry) {
        throw "Worksheet content not found: $worksheetEntryName"
    }
    $worksheet = Read-ZipXml $worksheetEntry
    $namespace = $worksheet.DocumentElement.NamespaceURI

    $sharedStrings = [System.Collections.Generic.List[string]]::new()
    $sharedStringsEntry = $archive.GetEntry('xl/sharedStrings.xml')
    if ($null -ne $sharedStringsEntry) {
        $sharedStringsDocument = Read-ZipXml $sharedStringsEntry
        foreach ($item in $sharedStringsDocument.SelectNodes("//*[local-name()='si']")) {
            $sharedStrings.Add((($item.SelectNodes(".//*[local-name()='t']") |
                ForEach-Object { $_.InnerText }) -join ''))
        }
    }

    $headerRow = $worksheet.SelectSingleNode(
        "/*[local-name()='worksheet']/*[local-name()='sheetData']/*[local-name()='row'][@r='1']")
    if ($null -eq $headerRow) {
        throw "Header row not found: $Sheet"
    }
    $columns = @{}
    foreach ($cell in $headerRow.SelectNodes("./*[local-name()='c']")) {
        $columns[(Get-CellText $cell $sharedStrings)] = $cell.GetAttribute('r') -replace '[0-9]+$', ''
    }
    if (-not $columns.ContainsKey('実施日') -or -not $columns.ContainsKey('合否')) {
        throw "Result columns not found: $Sheet"
    }

    $date = Get-Date -Format 'yyyy/MM/dd'
    $result = if ($Passed) { '合格' } else { '失敗' }
    if ($Action -eq 'Clear') {
        $date = ''
        $result = ''
    }
    $evidence = $null
    if (-not [string]::IsNullOrWhiteSpace($EvidencePath)) {
        $fullEvidencePath = [IO.Path]::GetFullPath($EvidencePath)
        $fullRunDirectory = [IO.Path]::GetFullPath($RunDirectory).TrimEnd('\') + '\'
        if ($fullEvidencePath.StartsWith($fullRunDirectory, [StringComparison]::OrdinalIgnoreCase)) {
            $evidence = $fullEvidencePath.Substring($fullRunDirectory.Length)
        }
        else {
            $evidence = [IO.Path]::GetFileName($fullEvidencePath)
        }
    }

    $rowsById = @{}
    foreach ($row in $worksheet.SelectNodes(
        "/*[local-name()='worksheet']/*[local-name()='sheetData']/*[local-name()='row']")) {
        $idCell = $row.SelectSingleNode("./*[local-name()='c'][starts-with(@r,'A')]")
        if ($null -ne $idCell) {
            $id = Get-CellText $idCell $sharedStrings
            if ($InspectionIds -contains $id) {
                $rowsById[$id] = $row
            }
        }
    }
    foreach ($id in $InspectionIds) {
        if (-not $rowsById.ContainsKey($id)) {
            throw "Inspection ID not found in $($Sheet): $id"
        }
        $row = $rowsById[$id]
        $rowNumber = $row.GetAttribute('r')
        Set-CellText $worksheet $row "$($columns['実施日'])$rowNumber" $date $namespace
        Set-CellText $worksheet $row "$($columns['合否'])$rowNumber" $result $namespace
        if ($Action -eq 'Clear' -and $columns.ContainsKey('状態')) {
            Set-CellText $worksheet $row "$($columns['状態'])$rowNumber" '' $namespace
        }
        $evidenceColumn = if ($columns.ContainsKey('証跡の保存先')) { $columns['証跡の保存先'] }
            elseif ($columns.ContainsKey('証跡')) { $columns['証跡'] } else { $null }
        if ($null -ne $evidenceColumn -and ($Action -eq 'Clear' -or $null -ne $evidence)) {
            $evidenceValue = if ($Action -eq 'Clear') { '' } else { $evidence }
            Set-CellText $worksheet $row "$evidenceColumn$rowNumber" $evidenceValue $namespace
        }
    }

    $worksheetEntry.Delete()
    $replacement = $archive.CreateEntry($worksheetEntryName, [System.IO.Compression.CompressionLevel]::Optimal)
    $output = $replacement.Open()
    try {
        $settings = [System.Xml.XmlWriterSettings]::new()
        $settings.Encoding = [Text.UTF8Encoding]::new($false)
        $settings.Indent = $false
        $writer = [System.Xml.XmlWriter]::Create($output, $settings)
        try { $worksheet.Save($writer) }
        finally { $writer.Dispose() }
    }
    finally { $output.Dispose() }
}
finally {
    $archive.Dispose()
}

Write-Host "Inspection results updated: $Sheet ($result)"
