# Manage VMware Workstation Pro snapshots for an isolated test VM.

[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('List', 'Create', 'Revert', 'Delete')]
    [string]$Action,

    [Parameter(Mandatory = $true)]
    [string]$VmxPath,

    [string]$SnapshotName,

    [string]$VmRunPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path -Path $PSScriptRoot -ChildPath 'Common.ps1')

$resolvedVmx = Assert-VmxPath -VmxPath $VmxPath

if ($Action -eq 'List') {
    $result = Invoke-VmRun -VmRunPath $VmRunPath -Arguments @('-T', 'ws', 'listSnapshots', $resolvedVmx)
    ConvertFrom-SnapshotListOutput -Lines $result.Lines
    return
}

if ([string]::IsNullOrWhiteSpace($SnapshotName)) {
    throw "SnapshotName is required for action '$Action'."
}

$vmRunCommand = switch ($Action) {
    'Create' { 'snapshot' }
    'Revert' { 'revertToSnapshot' }
    'Delete' { 'deleteSnapshot' }
}

$target = "$resolvedVmx (snapshot '$SnapshotName')"
if ($PSCmdlet.ShouldProcess($target, "$Action snapshot")) {
    $null = Invoke-VmRun -VmRunPath $VmRunPath -Arguments @('-T', 'ws', $vmRunCommand, $resolvedVmx, $SnapshotName)
}
