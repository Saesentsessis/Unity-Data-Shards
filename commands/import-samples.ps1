<#
.SYNOPSIS
    Imports the package's samples into the dev project, so their code and tests compile there.

.DESCRIPTION
    Unity hides Samples~ folders, and the dev project embeds the package under Assets/root, so the Package
    Manager can't import its samples. This copies each named sample from
    Unity-Data-Shards/Assets/root/Samples~/<Name> to Unity-Data-Shards/Assets/Samples/<Name>, replacing an
    earlier copy. Assets/Samples is git-ignored: Samples~ stays the only source, so edit there and import
    again. A sample's tests (its Tests folder) then run with the rest of the suite.

    Only samples whose dependencies the dev project has are imported by default (Demo and Backups need none,
    Autosave needs Collections.Specialized, which the dev manifest lists); the serializer and compression
    samples need their libraries installed first.

.PARAMETER Name
    The samples to import (folder names under Samples~). Default: Demo, Backups, Autosave.

.PARAMETER Remove
    Deletes the imported copies instead.

.EXAMPLE
    ./commands/import-samples.ps1

.EXAMPLE
    ./commands/import-samples.ps1 -Remove
#>
param(
    [string[]] $Name = @('Demo', 'Backups', 'Autosave'),
    [switch] $Remove
)

$ErrorActionPreference = 'Stop'

$project = Join-Path $PSScriptRoot '..\Unity-Data-Shards'
$source = Join-Path $project 'Assets\root\Samples~'
$target = Join-Path $project 'Assets\Samples'

foreach ($sample in $Name) {
    $from = Join-Path $source $sample
    $to = Join-Path $target $sample

    if (-not (Test-Path $from)) {
        throw "No sample '$sample' in $source."
    }

    if (Test-Path $to) {
        Remove-Item -Recurse -Force $to
        if (Test-Path "$to.meta") { Remove-Item -Force "$to.meta" }
    }

    if ($Remove) {
        Write-Host "Removed $sample."
        continue
    }

    New-Item -ItemType Directory -Force $target | Out-Null
    Copy-Item -Recurse $from $to
    if (Test-Path "$from.meta") { Copy-Item "$from.meta" "$to.meta" }
    Write-Host "Imported $sample into Assets/Samples/$sample."
}

if ($Remove -and (Test-Path $target) -and -not (Get-ChildItem $target)) {
    Remove-Item -Force $target
    if (Test-Path "$target.meta") { Remove-Item -Force "$target.meta" }
}
