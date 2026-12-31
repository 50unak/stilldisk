# Stilldisk v0 MVP Specification

Status: Alpha (`main` past `v0.1.0-alpha.1` — VM-verified; real-hardware validation ahead before Beta)
Owner: `50unak`

## Problem
Windows users lack a simple, standalone, fully open-source (`GPL-3.0-or-later`) live disk-imaging backup tool that captures a running OS disk without rebooting, stores backups in an open verifiable format with no server or account, and restores onto a blank GPT drive from bootable open-source recovery media.

## Goal
Back up a running Windows 11 system disk to an external drive (or folder).
Verify the backup integrity offline.
Restore the full disk onto a blank drive (same size or larger) from a bootable Alpine Linux recovery ISO and boot Windows 11.

## Current scope (implemented in Alpha)
- Discover GPT disks, Mount Manager volume GUIDs, and BitLocker state on Windows (read-only).
- Create live atomic multi-volume snapshots via direct `vssapi.dll` COM interop (`NativeVssProvider`, zero external runtime dependency) with writer status checks and configurable timeouts.
- Capture partition contents (plus trailing 4,096-byte NTFS backup boot sector when VSS ends short) into content-addressed Zstd-compressed chunks with SHA-256 checksums.
- Write self-contained JSON manifests atomically (`flushToDisk: true`), with fail-closed overwrite protection (`--allow-overwrite`).
- Support incremental `--parent` chaining (`--parent <dir|auto>`), UTC timestamped rotation (`--dest-layout timestamped`), post-commit retention pruning (`--keep <n>`), free-space preflight (`--min-free-mib <n>`), JSONL run logs (`--log-file <path>`), and dry-run-by-default orphan chunk cleanup (`stilldisk gc`).
- Integrate unattended scheduling via Windows Task Scheduler (`--logon-type s4u`, `--allow-on-battery`, `StartWhenAvailable=true`).
- Verify backups offline (`stilldisk verify` and `recovery/restore.py verify`).
- Build a standalone BIOS+UEFI bootable Alpine Linux recovery ISO (`recovery/build-iso.sh` and `.github/workflows/recovery-iso.yml`) containing `stilldisk-restore` and verified offline packages.
- Restore full GPT disks (same size or larger) with exact GPT GUID/`gptAttributes` preservation and default post-restore read-back verification.

## Out of scope (v0)
- Desktop GUI (`Stilldisk.Ui`, planned for M4 after real-hardware validation).
- Cloud storage backends.
- Backup archive encryption (planned ADR before v1).
- Automatic NTFS shrinking to smaller replacement disks.
- WinPE builder (optional future ADR).
- Bare-metal restore tests on the maintainer's daily laptop.

## Milestones and proof gates
1. **M0 — VSS smoke check (`Done`):** Replaced `AlphaVSS` with direct zero-dependency `NativeVssProvider` against `vssapi.dll` on `.NET 10` (`win-x64` and `win-arm64` self-contained publishes).
2. **M1 — Data partition round-trip (`Done in VM`):** Backed up live data partitions, verified hashes, restored to blank virtual disks, confirmed 100% file SHA-256 match (including NTFS ADS, hardlinks, sparse, compressed, long, and Unicode paths, plus live SQLite WAL replay).
3. **M2 — Full OS boot in VM (`Done in VM`):** Backed up EFI + MSR + Windows + Recovery partitions with exact `gptAttributes`, restored from Alpine Linux onto a larger 80 GiB virtual disk, confirmed Windows 11 boots cleanly with `chkdsk` clean.
4. **M3 — Incrementals, scheduler, GC & recovery ISO (`Done in VM/CI`):** Changed-chunk backups with self-contained folders, `stilldisk verify`, `stilldisk gc`, Windows Task Scheduler (`s4u`), timestamped rotation/retention/run log, and reproducible CI-built `stilldisk-recovery.iso` verified booting offline in UEFI VM.
5. **Beta gate — Physical hardware validation (`Next`):** Tier 1 (spare SSD + USB enclosure, exFAT/NTFS, disconnects) and Tier 2 (dedicated UEFI + TPM 2.0 + NVMe PC, BitLocker resealing, Intel VMD/RST, 4Kn, real power pull).
6. **M4 — Desktop UI (`Planned`):** Thin WPF wrapper calling the CLI (`--json` output).

## Safety requirements
- All disk-identifying operations require an explicit GPT disk GUID or serial number (`PhysicalDriveN` rejected).
- Existing `manifest.json` files are never overwritten unless `--allow-overwrite` is explicitly passed.
- Backup verification and dry-run `gc` must never modify backups.
- Retention pruning (`--keep <n>`) is opt-in and runs only after a new `manifest.json` commits.
- Raw partition restores on Windows remain restricted to confirmed non-OS disks; bare-metal OS restores run offline from the Alpine recovery ISO.
