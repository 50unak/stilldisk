# Stilldisk

Free, open-source, standalone Windows live disk-imaging backup tool.

Back up an entire Windows PC (OS, apps, settings, files) to an external drive while Windows keeps running. Restore onto a blank drive with a bootable recovery USB.

Status: **Alpha (`v0.1.0-alpha.1` — tested end-to-end inside Windows 11 and Alpine Linux VMs; not Beta yet).** Do not rely on it as your only backup until real-hardware testing is complete.

## What makes Stilldisk different

Stilldisk brings four things together in one simple tool:

1. **Live Windows backups, no reboot required:** Images a running Windows system (OS, apps, settings, and files) using the built-in Volume Shadow Copy Service (`VSS`), with no third-party VSS bridge or Visual C++ runtime required.
2. **Standalone, single-PC setup:** Runs directly on your PC and writes straight to a local or external drive. No server, background service infrastructure, or cloud account required.
3. **Fully free and open source (`GPL-3.0-or-later`):** Licensed under the GNU General Public License v3.0 or later so it stays free and open for everyone, including commercial use. Uses an open, documented JSON + Zstd chunk format verified with SHA-256.
4. **Bootable open-source recovery media:** Restores an entire GPT disk onto a blank drive (same size or larger) from a minimal Alpine Linux recovery ISO, with post-restore read-back verification enabled by default.

## Progress & status

Stilldisk stays in **Alpha** until it is validated on diverse physical hardware (not just virtual machines). Here is where the project stands at `v0.1.0-alpha.1`:

### Completed and verified (in VMs and CI)
- **Live backup engine & zero-dependency VSS:** Direct `vssapi.dll` COM interop (no Visual C++ runtime or third-party VSS wrapper), writer status checks after `PrepareForBackup`/`DoSnapshotSet`/`BackupComplete`, configurable VSS timeouts, atomic multi-volume snapshot sets, NTFS trailing backup boot sector capture, and self-contained `win-x64` / `win-arm64` publishes.
- **Safety guards & corruption checks:** Open JSON + Zstd + SHA-256 format, atomic temp-file writes with `flushToDisk: true`, fail-closed overwrite protection (`--allow-overwrite`), junction/symlink/Mount Manager volume-GUID self-backup refusal, duplicate-GUID ambiguity refusal, BitLocker detection/gating, poisoned parent chunk detection, and safe dry-run-by-default orphan chunk cleanup (`stilldisk gc`).
- **Unattended daily backups:** UTC timestamped backup folders (`--dest-layout timestamped`), automatic parent chaining (`--parent auto`), post-commit retention pruning (`--keep <n>`, clearing read-only attributes safely), destination free-space preflight (`--min-free-mib <n>`), JSON-lines run history (`--log-file <path>`), and Windows Task Scheduler integration (`--logon-type s4u`, `--allow-on-battery`, `StartWhenAvailable=true`).
- **Offline Alpine Linux recovery:** `recovery/restore.py` verifies backup integrity before writing, preserves exact GPT disk/partition GUIDs, type codes, names, and `gptAttributes`, reports exact byte/sector deficits for undersized targets, warns when Windows Basic Data partitions lack an EFI System Partition, and performs post-restore read-back verification by default.
- **Testing & release pipeline:** 542 `.NET` tests + 68 Python recovery tests passing in CI, plus live Windows 11 and Alpine 3.25.1 VM testing covering concurrent I/O writes, live SQLite WAL replay (`PRAGMA integrity_check` + contiguous row SHA-256 check), multi-volume atomic incremental chains with deleted parents, NTFS ADS/hardlinks/sparse/compressed/long/Unicode paths, `CTRL_C_EVENT` / `ERROR_DISK_FULL` rollback, `S4U` scheduled rotation, `stilldisk gc`, and booting a restored Windows 11 image on a larger 80 GiB virtual disk.
- **Automated releases:** `.github/workflows/release.yml` publishes `win-x64`, `win-arm64`, and recovery bundle archives with LF-terminated `.sha256` checksums on version tags.

### Ahead before Beta
- Real-hardware testing across physical NVMe/SATA/USB drives, 4Kn disks, Intel RST/VMD/RAID, Storage Spaces, dynamic disks, ReFS, hardware TPM + Secure Boot BitLocker resealing, and OEM UEFI firmware quirks.
- Desktop UI (`Stilldisk.Ui`) wrapping the CLI.
- Optional cross-process backup directory lockfile and OS-level failure notifications beyond `--log-file`.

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

Raw partition restores on Windows are intentionally disabled. For bare-metal restores, boot the Alpine Linux recovery ISO (`stilldisk-recovery.iso`, built by `recovery/build-iso.sh` and `.github/workflows/recovery-iso.yml`, included in releases after `v0.1.0-alpha.1`) and run `stilldisk-restore` (or `python3 /opt/stilldisk/restore.py`). See [recovery/README.md](recovery/README.md) for build instructions, usage, and safety checks.

## Start here
- [v0 MVP Specification](docs/spec/v0-mvp.md)
- [Architecture Decision Records](docs/adr/)
- [Edge-Case & Verification Log](docs/testing/edge-case-log.md)
- [Contributor Guide](CONTRIBUTING.md)

## Safety warning
Restoring a disk image overwrites target partitions. Early versions are tested **only inside VMs**.
Always verify backups first. Confirm the target disk serial number or GPT GUID before any restore.
If a backup process is force-killed (`taskkill /F` or power loss), no `manifest.json` is written, but Windows may keep an `Auto recovered` VSS shadow copy until you reboot or remove it with `vssadmin list shadows` and `vssadmin delete shadows /shadow={ID}`.

## License
GNU General Public License v3.0 or later (`GPL-3.0-or-later`). See [LICENSE](LICENSE).
