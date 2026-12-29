# Shared helpers for VMware Workstation Pro test harness scripts.

function Resolve-VmRunPath {
    [CmdletBinding()]
    param(
        [string]$VmRunPath
    )

    if (-not [string]::IsNullOrWhiteSpace($VmRunPath)) {
        if (Test-Path -LiteralPath $VmRunPath -PathType Leaf) {
            return (Resolve-Path -LiteralPath $VmRunPath).ProviderPath
        }
        throw "vmrun.exe was not found at '$VmRunPath'."
    }

    $fromPath = Get-Command -Name 'vmrun.exe' -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($fromPath -and $fromPath.Source) {
        return $fromPath.Source
    }

    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $candidates.Add((Join-Path -Path $env:ProgramFiles -ChildPath 'VMware\VMware Workstation\vmrun.exe'))
    }
    if (-not [string]::IsNullOrWhiteSpace(${env:ProgramFiles(x86)})) {
        $candidates.Add((Join-Path -Path ${env:ProgramFiles(x86)} -ChildPath 'VMware\VMware Workstation\vmrun.exe'))
    }

    foreach ($candidate in $candidates) {
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return $candidate
        }
    }

    throw 'vmrun.exe was not found in PATH or standard VMware Workstation folders.'
}

function Assert-VmxPath {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$VmxPath
    )

    if ([string]::IsNullOrWhiteSpace($VmxPath)) {
        throw 'VmxPath cannot be empty.'
    }

    if ([System.IO.Path]::GetExtension($VmxPath) -ine '.vmx') {
        throw "VmxPath must end with '.vmx': '$VmxPath'."
    }

    if (-not (Test-Path -LiteralPath $VmxPath -PathType Leaf)) {
        throw "VMX file was not found: '$VmxPath'."
    }

    return (Resolve-Path -LiteralPath $VmxPath).ProviderPath
}

function ConvertTo-NativeArgument {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyString()]
        [string]$Argument
    )

    if ($Argument.Length -eq 0) {
        return '""'
    }

    if ($Argument -notmatch '[\s"]') {
        return $Argument
    }

    $builder = New-Object System.Text.StringBuilder
    $null = $builder.Append('"')
    $backslashes = 0

    foreach ($ch in $Argument.ToCharArray()) {
        if ($ch -eq '\') {
            $backslashes++
            continue
        }

        if ($ch -eq '"') {
            if ($backslashes -gt 0) {
                $null = $builder.Append('\', $backslashes * 2)
                $backslashes = 0
            }
            $null = $builder.Append('\"')
            continue
        }

        if ($backslashes -gt 0) {
            $null = $builder.Append('\', $backslashes)
            $backslashes = 0
        }
        $null = $builder.Append($ch)
    }

    if ($backslashes -gt 0) {
        $null = $builder.Append('\', $backslashes * 2)
    }

    $null = $builder.Append('"')
    return $builder.ToString()
}

function Get-RedactedVmRunState {
    param(
        [string[]]$Arguments
    )

    $valueFlags = @('-T', '-h', '-P', '-u', '-p', '-gu', '-gp', '-vp')
    $secretFlags = @('-p', '-gp', '-vp')

    $display = New-Object System.Collections.Generic.List[string]
    $secrets = New-Object System.Collections.Generic.List[string]
    $scanningFlags = $true
    $i = 0

    while ($i -lt $Arguments.Count) {
        $arg = $Arguments[$i]
        if ($scanningFlags -and ($valueFlags -icontains $arg)) {
            $display.Add($arg)
            if (($i + 1) -lt $Arguments.Count) {
                $nextVal = $Arguments[$i + 1]
                if ($secretFlags -icontains $arg) {
                    $display.Add('***')
                    if (-not [string]::IsNullOrEmpty($nextVal)) {
                        $secrets.Add($nextVal)
                    }
                }
                else {
                    $display.Add($nextVal)
                }
                $i += 2
                continue
            }
            $i++
            continue
        }

        $scanningFlags = $false
        $display.Add($arg)
        $i++
    }

    return [pscustomobject]@{
        Display = ($display -join ' ')
        Secrets = $secrets.ToArray()
    }
}

function Format-VmRunArgumentsForError {
    param(
        [string[]]$Arguments
    )

    return (Get-RedactedVmRunState -Arguments $Arguments).Display
}

function Protect-VmRunText {
    param(
        [AllowEmptyString()]
        [string]$Text,
        [string[]]$Secrets
    )

    if ([string]::IsNullOrEmpty($Text) -or $null -eq $Secrets) {
        return $Text
    }

    $safe = $Text
    foreach ($secret in $Secrets) {
        if (-not [string]::IsNullOrEmpty($secret)) {
            $safe = $safe.Replace($secret, '***')
        }
    }
    return $safe
}

function ConvertFrom-SnapshotListOutput {
    [CmdletBinding()]
    param(
        [string[]]$Lines
    )

    return @(
        $Lines |
            Where-Object {
                -not [string]::IsNullOrWhiteSpace($_) -and
                $_ -notmatch '^Total snapshots:'
            } |
            ForEach-Object { $_.Trim() }
    )
}

function Invoke-VmRun {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [string]$VmRunPath,

        [switch]$AllowNonZeroExit
    )

    $exe = Resolve-VmRunPath -VmRunPath $VmRunPath
    $quotedArgs = @($Arguments | ForEach-Object { ConvertTo-NativeArgument -Argument $_ }) -join ' '

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.Arguments = $quotedArgs
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $psi
    try {
        if (-not $process.Start()) {
            throw "Failed to start '$exe'."
        }

        $stdOutTask = $process.StandardOutput.ReadToEndAsync()
        $stdErrTask = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $stdOut = $stdOutTask.GetAwaiter().GetResult()
        $stdErr = $stdErrTask.GetAwaiter().GetResult()
        $exitCode = $process.ExitCode
    }
    finally {
        $process.Dispose()
    }

    $parts = @(@($stdOut, $stdErr) | Where-Object { -not [string]::IsNullOrEmpty($_) })
    $lines = if ($parts.Count -gt 0) {
        [string[]]@(($parts -join [Environment]::NewLine) -split "\r?\n" | Where-Object { $_ -ne '' })
    }
    else {
        [string[]]@()
    }

    $result = [pscustomobject]@{
        ExitCode = $exitCode
        StdOut   = $stdOut
        StdErr   = $stdErr
        Lines    = [string[]]$lines
    }

    if ($exitCode -ne 0 -and -not $AllowNonZeroExit) {
        $redacted = Get-RedactedVmRunState -Arguments $Arguments
        $detail = Protect-VmRunText -Text (($lines -join [Environment]::NewLine).Trim()) -Secrets $redacted.Secrets
        if ([string]::IsNullOrWhiteSpace($detail)) {
            throw "vmrun.exe failed with exit code $exitCode. Arguments: $($redacted.Display)"
        }
        throw "vmrun.exe failed with exit code $exitCode. Arguments: $($redacted.Display)`n$detail"
    }

    return $result
}

function Get-VmInventory {
    [CmdletBinding()]
    param(
        [string]$VmxPath,
        [string]$VmRunPath
    )

    $listResult = Invoke-VmRun -VmRunPath $VmRunPath -Arguments @('list')
    $runningVms = @(
        $listResult.Lines |
            Where-Object {
                -not [string]::IsNullOrWhiteSpace($_) -and
                $_ -notmatch '^Total running VMs:'
            } |
            ForEach-Object { $_.Trim() }
    )

    $resolvedVmx = $null
    $snapshots = $null

    if (-not [string]::IsNullOrWhiteSpace($VmxPath)) {
        $resolvedVmx = Assert-VmxPath -VmxPath $VmxPath
        $snapshotResult = Invoke-VmRun -VmRunPath $VmRunPath -Arguments @('-T', 'ws', 'listSnapshots', $resolvedVmx)
        $snapshots = @(ConvertFrom-SnapshotListOutput -Lines $snapshotResult.Lines)
    }

    return [pscustomobject]@{
        RunningCount = $runningVms.Count
        RunningVms   = $runningVms
        VmxPath      = $resolvedVmx
        Snapshots    = $snapshots
    }
}
