# Stilldisk v0 MVP Specification

Status: Draft
Owner: `50unak`

## Problem
Windows users lack a maintained, standalone, truly open-source live disk-imaging backup tool.
Existing free tools either require a reboot (`Clonezilla`, `Rescuezilla`), require a server (`UrBackup`), use non-commercial licenses (`own-backup`), or are closed-source (`Hasleo Backup Suite Free`).

## Goal
Back up a running Windows 11 system disk to an external drive (or folder).
Verify the backup integrity.
Restore the full disk onto a blank drive inside a VMware VM and boot Windows 11.

## In scope (v0)
- Discover disks and GPT partitions on Windows 11 (read-only).
- Create a live volume snapshot via `IVssProvider`.
- Capture partition contents into chunked, compressed images with SHA-256 checksums.
- Write a self-contained JSON manifest describing the disk, partitions, and chunks.
- Verify any backup offline by recomputing chunk hashes (`stilldisk verify`).
- Restore a backup onto a blank target disk from a minimal Linux recovery ISO.
- Run all destructive tests inside a VMware Workstation Pro VM.

## Out of scope (v0)
- Desktop GUI (comes after CLI and recovery are proven).
- Incremental or differential backups (scheduled for M3).
- Cloud storage backends.
- Encryption (planned ADR before M3).
- WinPE builder (optional future ADR).
- Bare-metal restore tests on the developer's main laptop.

## Milestones and proof gates
1. **M0 — VSS smoke check:** Create and dispose a VSS snapshot of `C:\` inside a Windows 11 VM. Prove `AlphaVSS` loads on `.NET 10` (or record fallback ADR).
2. **M1 — Data partition round-trip:** Back up a non-OS data partition, verify hashes, restore to a blank virtual disk, confirm 100% file SHA-256 match.
3. **M2 — Full OS boot in VM:** Back up EFI + MSR + Windows + Recovery partitions, wipe VM disk, boot Linux recovery ISO, restore, confirm Windows 11 boots.
4. **M3 — Incrementals and scheduler:** Changed-chunk backups + `stilldisk verify` + Windows Task Scheduler integration.
5. **M4 — Desktop UI:** Thin GUI calling the CLI.

## Safety requirements
- All writes to physical disks require an explicit target disk identifier (GUID/serial) and a non-OS check.
- Backup verification must never modify the backup.
- No automatic deletion of old backups in v0.
