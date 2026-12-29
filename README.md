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

# Create a backup. Add --parent to reuse verified chunks from an earlier backup.
stilldisk backup --source <gpt-guid-or-serial> --dest <dir> [--parent <dir>] [--chunk-size-mib <n>] [--vss-timeout-seconds <n>] [--copy] [--no-raw] [--allow-bitlocker-unlocked] [--partitions <0,1,2>] [--json]

# Verify backup manifest and chunk hashes.
stilldisk verify --backup <dir> [--json]

# Restore one partition to a confirmed non-OS disk.
stilldisk restore --backup <dir> --target <gpt-guid-or-serial> --partition <n> [--confirm-non-os] [--json]

# Install, inspect, or remove a scheduled backup task.
stilldisk schedule install --source <gpt-guid-or-serial> --dest <dir> --frequency <daily|weekly> --time <HH:mm> [--days <mon,wed,fri>] [--task-name <name>] [--exe <path>] [--chunk-size-mib <n>] [--parent <dir>] [--copy] [--no-raw] [--json]
stilldisk schedule status [--task-name <name>] [--json]
stilldisk schedule remove [--task-name <name>] [--json]
```

Use a GPT disk GUID or serial number for `--source` and `--target`. Do not use `PhysicalDriveN` paths.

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
