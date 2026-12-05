<#
.SYNOPSIS
    Makes fixture assemblies and classes read as new the next time the tool opens in the
    sandbox XrmToolBox, without registering anything.

.DESCRIPTION
    The tool remembers, per environment, which assemblies and classes it has shown. This
    edits that memory in tests\.xtb\Settings so the ones named here count as never shown:

      - an assembly leaves SeenAssemblies, and its tick if it had one, so it comes back new
        and untouched;
      - a class leaves SeenTypes. It only reads as new if its assembly's classes were read
        before (FetchedAssemblies); the script says so when they were not.

    Close the tool's tab first - it writes its memory when it closes, over this - then open
    it again and press Load Assemblies. XrmToolBox itself can stay open.

      .\forget.ps1 -Assembly Fabrikam.Dynamics.Subscriptions.Plugins
      .\forget.ps1 -Class Fabrikam.Dynamics.Sales.Plugins.Accounts.Creation.AccountCreateDefaultsPlugin
      .\forget.ps1 -Restore      # put back the file as it was before the last run

    Names come from registrations.psd1. Any other assembly can be given by its id:

      .\forget.ps1 -Assembly 5e95aeb9-7a45-41ec-918f-f642ee5e0dfa
#>

param(
    [string[]]$Assembly = @(),
    [string[]]$Class = @(),
    [switch]$Restore,
    [string]$Settings = (Join-Path $PSScriptRoot ".xtb\Settings")
)

$ErrorActionPreference = "Stop"

$files = @(Get-ChildItem $Settings -Filter "PluginStepCodegen_memory-*.xml" -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending)
if ($files.Count -eq 0) {
    throw "No memory in $Settings yet. Run .\xtb.ps1, open the tool, Load Assemblies once, close the tab."
}
$file = $files[0].FullName
if ($files.Count -gt 1) {
    Write-Host "Several environments remembered; editing the most recent: $($files[0].Name)"
}
$backup = "$file.bak"

if ($Restore) {
    if (-not (Test-Path $backup)) { throw "No backup next to $file." }
    Copy-Item $backup $file -Force
    Write-Host "Restored $($files[0].Name)."
    return
}

if ($Assembly.Count -eq 0 -and $Class.Count -eq 0) {
    throw "Name an -Assembly or a -Class to forget."
}

$prefix = '9a5b3c10-0000-4a00-9000-00000000'
$fixture = Import-PowerShellDataFile (Join-Path $PSScriptRoot "registrations.psd1")

function Find-Assembly([string]$Name) {
    $found = $fixture.Assemblies | Where-Object { $_.Name -eq $Name }
    if (-not $found) {
        throw "No fixture assembly named $Name. Known: $(($fixture.Assemblies | ForEach-Object Name) -join ', ')"
    }
    $found
}

$xml = New-Object System.Xml.XmlDocument
$xml.PreserveWhitespace = $true
$xml.Load($file)

function Remove-Id([string]$List, [string]$Id) {
    $nodes = @($xml.SelectNodes("/SessionMemory/$List/guid") | Where-Object { $_.InnerText -eq $Id })
    foreach ($node in $nodes) {
        # Take the indentation before it along, or the file grows a blank line per removal.
        $before = $node.PreviousSibling
        if ($before -and $before.NodeType -eq [System.Xml.XmlNodeType]::Whitespace) {
            [void]$node.ParentNode.RemoveChild($before)
        }
        [void]$node.ParentNode.RemoveChild($node)
    }
    $nodes.Count -gt 0
}

function Test-Id([string]$List, [string]$Id) {
    @($xml.SelectNodes("/SessionMemory/$List/guid") | Where-Object { $_.InnerText -eq $Id }).Count -gt 0
}

$changed = $false
foreach ($name in $Assembly) {
    # Any assembly by its id - a Microsoft one, say, to have new rows mid-list - or a fixture one by name.
    $parsed = [Guid]::Empty
    $id = if ([Guid]::TryParse($name, [ref]$parsed)) { $parsed.ToString() } else { "$prefix$((Find-Assembly $name).Block)000" }
    $seen = Remove-Id "SeenAssemblies" $id
    $ticked = Remove-Id "CheckedAssemblies" $id
    [void](Remove-Id "UnreadAssemblies" $id)
    if ($seen) {
        Write-Host ("forgot  {0}{1}" -f $name, $(if ($ticked) { " (and untick it)" } else { "" }))
        $changed = $true
    } else {
        Write-Host "already new  $name"
    }
}

foreach ($name in $Class) {
    $a = $fixture.Assemblies | Where-Object { $_.Types | Where-Object { $_.Name -eq $name } } | Select-Object -First 1
    if (-not $a) { throw "No fixture class named $name." }
    $t = $a.Types | Where-Object { $_.Name -eq $name } | Select-Object -First 1
    $id = "$prefix$($a.Block)1$($t.Id)"
    if (Remove-Id "SeenTypes" $id) {
        Write-Host "forgot  $name"
        $changed = $true
    } else {
        Write-Host "already new  $name"
    }
    if (-not (Test-Id "FetchedAssemblies" "$prefix$($a.Block)000")) {
        Write-Host "  note: $($a.Name) was never read, so none of its classes can read as new"
    }
}

if ($changed) {
    Copy-Item $file $backup -Force
    # As the tool writes it: UTF-8 without a byte order mark.
    $writer = New-Object System.IO.StreamWriter($file, $false, (New-Object System.Text.UTF8Encoding($false)))
    try { $xml.Save($writer) } finally { $writer.Dispose() }
    Write-Host "Saved. Close the tool's tab if it is open, reopen it, press Load Assemblies."
}
