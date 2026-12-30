# Stilldisk

Free, open-source, standalone Windows live disk-imaging backup tool.

Back up an entire Windows PC (OS, apps, settings, files) to an external drive while Windows keeps running. Restore onto a blank drive with a bootable recovery USB.

Status: **Alpha (tested end-to-end inside Windows 11 and Alpine Linux VMs).** Do not rely on it as your only backup yet.

## What makes Stilldisk different

Stilldisk brings four things together in one simple tool:

1. **Live Windows backups, no reboot required:** Images a running Windows system (OS, apps, settings, and files) using the built-in Volume Shadow Copy Service (`VSS`), with no third-party VSS bridge or Visual C++ runtime required.
2. **Standalone, single-PC setup:** Runs directly on your PC and writes straight to a local or external drive. No server, background service infrastructure, or cloud account required.
3. **Fully free and open source (`GPL-3.0-or-later`):** Licensed under the GNU General Public License v3.0 or later so it stays free and open for everyone, including commercial use. Uses an open, documented JSON + Zstd chunk format verified with SHA-256.
4. **Bootable open-source recovery media:** Restores an entire GPT disk onto a blank drive (same size or larger) from a minimal Alpine Linux recovery ISO, with post-restore read-back verification enabled by default.

## CLI usage

Run `stilldisk --help` to print all options.

```powershell
# List disks and partitions.
stilldisk list [--json]

# Check VSS availability.
stilldisk probe-vss [--json]

# Run a read-only VSS snapshot smoke test.
stilldisk smoke-vss --volume <C:> [--vss-timeout-seconds <n>] [--json]

# Create a backup. Existing backups are never overwritten unless --allow-overwrite is passed.
stilldisk backup --source <gpt-guid-or-serial> --dest <dir> [--dest-layout <direct|timestamped>] [--keep <n>] [--min-free-mib <n>] [--log-file <path>] [--parent <dir|auto>] [--chunk-size-mib <n>] [--vss-timeout-seconds <n>] [--copy] [--no-raw] [--allow-bitlocker-unlocked] [--allow-overwrite] [--partitions <0,1,2>] [--json]

# Verify backup manifest and chunk hashes.
stilldisk verify --backup <dir> [--json]

# Preview or remove unreferenced orphan chunks (dry run unless --apply is passed).
stilldisk gc --backup <dir> [--apply] [--json]

# Restore one partition to a confirmed non-OS disk.
stilldisk restore --backup <dir> --target <gpt-guid-or-serial> --partition <n> [--confirm-non-os] [--json]

# Install, inspect, or remove a scheduled backup task.
stilldisk schedule install --source <gpt-guid-or-serial> --dest <dir> [--dest-layout <direct|timestamped>] [--keep <n>] [--min-free-mib <n>] [--log-file <path>] --frequency <daily|weekly> --time <HH:mm> [--days <mon,wed,fri>] [--task-name <name>] [--exe <path>] [--chunk-size-mib <n>] [--parent <dir|auto>] [--copy] [--no-raw] [--logon-type <interactive|s4u>] [--allow-on-battery] [--no-start-when-available] [--json]
stilldisk schedule status [--task-name <name>] [--json]
stilldisk schedule remove [--task-name <name>] [--json]
```

Use a GPT disk GUID or serial number for `--source` and `--target`. Do not use `PhysicalDriveN` paths.
Options `--keep` and `--parent auto` require `--dest-layout timestamped`. `--allow-overwrite` cannot be combined with `--dest-layout timestamped`.

### Example: unattended daily rotation

```powershell
stilldisk schedule install `
  --source <gpt-disk-guid> `
  --dest D:\StilldiskBackups `
  --dest-layout timestamped `
  --parent auto `
  --keep 7 `
  --min-free-mib 1024 `
  --log-file D:\StilldiskBackups\history.jsonl `
  --frequency daily `
  --time 03:00 `
  --logon-type s4u `
  --allow-on-battery
```

Each run creates a new UTC folder, reuses verified chunks from the newest matching backup of the same disk and chunk size, records a JSON-lines entry in `history.jsonl`, and prunes older backups only after the new `manifest.json` commits.
Note: `--logon-type s4u` runs without an active desktop session or stored password, so it cannot authenticate to network shares or access EFS-encrypted files.

### Current limits

- **Alpha VM testing:** 4Kn (4,096-byte native sector) drives, failing SSD/HDD firmware, USB bridge caches, Intel RST/VMD, Storage Spaces, dynamic disks, ReFS, and TPM + Secure Boot BitLocker resealing are not yet tested on physical hardware.
- **BitLocker:** Locked volumes are always blocked. Unlocked BitLocker NTFS volumes are blocked by default; with `--allow-bitlocker-unlocked`, Stilldisk still refuses to splice raw ciphertext tail bytes onto a plaintext VSS stream if the snapshot ends short of partition size.
- **Locale:** `schedule status` and `schtasks.exe` error classification target English-locale Windows output.

### Exit codes

- `0`: Success.
- `1`: Runtime or verification failure.
- `2`: Invalid arguments.
- `130`: Cancelled.

## Recovery ISO

Raw partition restores on Windows are intentionally disabled. For bare-metal restores, boot the Linux recovery ISO and run `recovery/restore.py`. See [recovery/README.md](recovery/README.md) for usage and safety checks.

## Start here
- [v0 MVP Specification](docs/spec/v0-mvp.md)
- [Architecture Decision Records](docs/adr/)
- [Contributor Guide](CONTRIBUTING.md)

## Safety warning
Restoring a disk image overwrites target partitions. Early versions are tested **only inside VMs**.
Always verify backups first. Confirm the target disk serial number or GPT GUID before any restore.
If a backup process is force-killed (`taskkill /F` or power loss), no `manifest.json` is written, but Windows may keep an `Auto recovered` VSS shadow copy until you reboot or remove it with `vssadmin list shadows` and `vssadmin delete shadows /shadow={ID}`.

## License
GNU General Public License v3.0 or later (`GPL-3.0-or-later`). See [LICENSE](LICENSE).
