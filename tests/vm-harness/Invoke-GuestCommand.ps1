# Copy files into a guest VM, run a program, and optionally copy a result file back.

[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [Parameter(Mandatory = $true)]
    [string]$VmxPath,

    [Parameter(Mandatory = $true)]
    [string]$HostSourcePath,

    [Parameter(Mandatory = $true)]
    [string]$GuestDestinationPath,

    [Parameter(Mandatory = $true)]
    [string]$GuestProgram,

    [string[]]$ProgramArguments = @(),

    [string]$GuestResultPath,

    [string]$HostResultPath,

    [System.Management.Automation.PSCredential]$GuestCredential,

    [string]$VmRunPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path -Path $PSScriptRoot -ChildPath 'Common.ps1')

function Test-GuestDirectory {
    param(
        [string[]]$AuthArgs,
        [string]$ResolvedVmx,
        [string]$GuestDirectory,
        [string]$VmRunPath
    )

    $argsList = @('-T', 'ws') + $AuthArgs + @('directoryExistsInGuest', $ResolvedVmx, $GuestDirectory)
    $result = Invoke-VmRun -VmRunPath $VmRunPath -AllowNonZeroExit -Arguments $argsList
    $text = ($result.Lines -join ' ').Trim()

    if ($text -match 'directory does not exist') {
        return $false
    }

    if ($result.ExitCode -eq 0 -and $text -match '\bexists\b') {
        return $true
    }

    $redacted = Get-RedactedVmRunState -Arguments $argsList
    $safeText = Protect-VmRunText -Text $text -Secrets $redacted.Secrets
    if ([string]::IsNullOrWhiteSpace($safeText)) {
        throw "vmrun.exe directoryExistsInGuest failed with exit code $($result.ExitCode). Arguments: $($redacted.Display)"
    }
    throw "vmrun.exe directoryExistsInGuest failed with exit code $($result.ExitCode). Arguments: $($redacted.Display)`n$safeText"
}

$hasGuestResult = -not [string]::IsNullOrWhiteSpace($GuestResultPath)
$hasHostResult = -not [string]::IsNullOrWhiteSpace($HostResultPath)
if ($hasGuestResult -ne $hasHostResult) {
    throw 'GuestResultPath and HostResultPath must be provided together.'
}

$resolvedHostResultPath = $null
if ($hasGuestResult) {
    $resolvedHostResultPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($HostResultPath)
}

$resolvedVmx = Assert-VmxPath -VmxPath $VmxPath

if (-not (Test-Path -LiteralPath $HostSourcePath)) {
    throw "HostSourcePath was not found: '$HostSourcePath'."
}
$resolvedSource = (Resolve-Path -LiteralPath $HostSourcePath).ProviderPath
$isDirectory = Test-Path -LiteralPath $resolvedSource -PathType Container

if ($null -ne $GuestCredential) {
    $guestUser = $GuestCredential.UserName
    $guestPass = $GuestCredential.GetNetworkCredential().Password
}
else {
    $guestUser = $env:STILLDISK_VM_USER
    $guestPass = $env:STILLDISK_VM_PASS
}

if ([string]::IsNullOrWhiteSpace($guestUser) -or [string]::IsNullOrEmpty($guestPass)) {
    throw 'Guest credentials are required. Pass -GuestCredential or set STILLDISK_VM_USER and STILLDISK_VM_PASS.'
}

$authArgs = @('-gu', $guestUser, '-gp', $guestPass)

try {
    if ($isDirectory) {
        $sep = if ($GuestDestinationPath.Contains('/')) { '/' } else { '\' }
        $guestRoot = $GuestDestinationPath.TrimEnd('/', '\')
        if ([string]::IsNullOrEmpty($guestRoot)) {
            $guestRoot = $sep
        }
        elseif ($guestRoot -match '^[A-Za-z]:$') {
            $guestRoot = "$guestRoot$sep"
        }
        $guestJoinBase = if ($guestRoot.EndsWith($sep)) { $guestRoot } else { "$guestRoot$sep" }
        $rootPrefix = $resolvedSource.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar

        if ($PSCmdlet.ShouldProcess($guestRoot, 'Ensure guest directory exists')) {
            if (-not (Test-GuestDirectory -AuthArgs $authArgs -ResolvedVmx $resolvedVmx -GuestDirectory $guestRoot -VmRunPath $VmRunPath)) {
                $null = Invoke-VmRun -VmRunPath $VmRunPath -Arguments (@('-T', 'ws') + $authArgs + @('createDirectoryInGuest', $resolvedVmx, $guestRoot))
            }
        }

        $subDirs = @(Get-ChildItem -LiteralPath $resolvedSource -Directory -Recurse -Force | Sort-Object { $_.FullName.Length })
        foreach ($dir in $subDirs) {
            $relativeDir = $dir.FullName.Substring($rootPrefix.Length).Replace('\', $sep).Replace('/', $sep)
            $guestDir = "$guestJoinBase$relativeDir"
            if ($PSCmdlet.ShouldProcess($guestDir, 'Ensure guest directory exists')) {
                if (-not (Test-GuestDirectory -AuthArgs $authArgs -ResolvedVmx $resolvedVmx -GuestDirectory $guestDir -VmRunPath $VmRunPath)) {
                    $null = Invoke-VmRun -VmRunPath $VmRunPath -Arguments (@('-T', 'ws') + $authArgs + @('createDirectoryInGuest', $resolvedVmx, $guestDir))
                }
            }
        }

        $files = @(Get-ChildItem -LiteralPath $resolvedSource -File -Recurse -Force)
        foreach ($file in $files) {
            $relativeFile = $file.FullName.Substring($rootPrefix.Length).Replace('\', $sep).Replace('/', $sep)
            $guestFile = "$guestJoinBase$relativeFile"
            if ($PSCmdlet.ShouldProcess("$($file.FullName) -> $guestFile", 'Copy file to guest')) {
                $null = Invoke-VmRun -VmRunPath $VmRunPath -Arguments (@('-T', 'ws') + $authArgs + @('copyFileFromHostToGuest', $resolvedVmx, $file.FullName, $guestFile))
            }
        }
    }
    else {
        if ($PSCmdlet.ShouldProcess("$resolvedSource -> $GuestDestinationPath", 'Copy file to guest')) {
            $null = Invoke-VmRun -VmRunPath $VmRunPath -Arguments (@('-T', 'ws') + $authArgs + @('copyFileFromHostToGuest', $resolvedVmx, $resolvedSource, $GuestDestinationPath))
        }
    }

    if ($PSCmdlet.ShouldProcess("$GuestProgram ($($ProgramArguments -join ' '))", 'Run program in guest')) {
        $runArgs = @('-T', 'ws') + $authArgs + @('runProgramInGuest', $resolvedVmx, $GuestProgram) + $ProgramArguments
        $null = Invoke-VmRun -VmRunPath $VmRunPath -Arguments $runArgs
    }

    if ($hasGuestResult) {
        $hostParent = Split-Path -Path $resolvedHostResultPath -Parent
        if (-not [string]::IsNullOrWhiteSpace($hostParent) -and -not (Test-Path -LiteralPath $hostParent -PathType Container)) {
            if ($PSCmdlet.ShouldProcess($hostParent, 'Create host result directory')) {
                $null = New-Item -ItemType Directory -Path $hostParent -Force
            }
        }

        if ($PSCmdlet.ShouldProcess("$GuestResultPath -> $resolvedHostResultPath", 'Copy result file from guest')) {
            $null = Invoke-VmRun -VmRunPath $VmRunPath -Arguments (@('-T', 'ws') + $authArgs + @('copyFileFromGuestToHost', $resolvedVmx, $GuestResultPath, $resolvedHostResultPath))
        }
    }
}
finally {
    $guestPass = $null
    $authArgs = $null
}
