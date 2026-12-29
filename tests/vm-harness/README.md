# VMware Workstation Pro Test Harness

This folder contains PowerShell scripts to run Stilldisk tests inside isolated VMware Workstation Pro VMs.
The scripts work in Windows PowerShell 5.1 and PowerShell 7+.

See [ADR 0006](../../docs/adr/0006-vmware-test-harness.md) for the decision record.

## Safety rules

- Never run destructive disk tests on the host PC.
- Always point `-VmxPath` at a dedicated test VM with virtual target disks.
- Never commit VM files (`.vmx`, `.vmdk`, `.vmem`, `.vmsd`, `.nvram`), disk images, or credentials.
- Pass guest credentials with `-GuestCredential` or environment variables. Never hardcode passwords.
- Note that `vmrun.exe -gp` exposes the password on the host process command line while `vmrun.exe` runs. Error output redacts the value.
- When copying a directory, ancestor directories above `-GuestDestinationPath` must already exist in the guest OS.
- Use `-WhatIf` first before creating, reverting, or deleting snapshots.

## Files

- `Common.ps1` — Shared helpers: `Resolve-VmRunPath`, `Assert-VmxPath`, `Invoke-VmRun`, and `Get-VmInventory`.
- `Snapshot.ps1` — List, create, revert, or delete a VM snapshot.
- `Invoke-GuestCommand.ps1` — Copy a file or folder to a guest VM, run a program, and optionally copy a result file back.

## Clean test snapshot setup

1. Create an isolated Windows test VM in VMware Workstation Pro.
2. Attach separate virtual disks for backup and restore targets.
3. Install VMware Tools inside the guest OS.
4. Create a clean baseline snapshot before running tests:

```powershell
.\tests\vm-harness\Snapshot.ps1 -Action Create -VmxPath 'C:\VMs\stilldisk-test\stilldisk-test.vmx' -SnapshotName 'clean-base' -WhatIf
.\tests\vm-harness\Snapshot.ps1 -Action Create -VmxPath 'C:\VMs\stilldisk-test\stilldisk-test.vmx' -SnapshotName 'clean-base'
```

## Usage examples

### Check running VMs and snapshots

```powershell
. .\tests\vm-harness\Common.ps1
Get-VmInventory
Get-VmInventory -VmxPath 'C:\VMs\stilldisk-test\stilldisk-test.vmx'
```

### Manage snapshots safely with `-WhatIf`

```powershell
.\tests\vm-harness\Snapshot.ps1 -Action List -VmxPath 'C:\VMs\stilldisk-test\stilldisk-test.vmx'
.\tests\vm-harness\Snapshot.ps1 -Action Revert -VmxPath 'C:\VMs\stilldisk-test\stilldisk-test.vmx' -SnapshotName 'clean-base' -WhatIf
.\tests\vm-harness\Snapshot.ps1 -Action Delete -VmxPath 'C:\VMs\stilldisk-test\stilldisk-test.vmx' -SnapshotName 'old-test' -WhatIf
```

### Copy, run, and collect a result from a guest VM

Set guest credentials for the current session:

```powershell
$env:STILLDISK_VM_USER = 'testuser'
$env:STILLDISK_VM_PASS = 'your-password'
```

Or pass `-GuestCredential (Get-Credential)`.

Run a guest command:

```powershell
.\tests\vm-harness\Invoke-GuestCommand.ps1 `
    -VmxPath 'C:\VMs\stilldisk-test\stilldisk-test.vmx' `
    -HostSourcePath '.\artifacts\test-runner' `
    -GuestDestinationPath 'C:\TestRunner' `
    -GuestProgram 'C:\TestRunner\run.exe' `
    -ProgramArguments @('--mode', 'smoke') `
    -GuestResultPath 'C:\TestRunner\result.json' `
    -HostResultPath '.\TestResults\result.json' `
    -WhatIf
```

Remove `-WhatIf` when you are ready to run the command against the test VM.
