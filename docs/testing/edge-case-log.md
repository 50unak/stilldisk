# Stilldisk Edge-Case & Verification Log (`v0.1.0-alpha.1`)

> **Rule:** Assume every case is **broken** until a test explicitly designed to break it proves otherwise.
>
> **Last updated:** 2026-12-30 (`main` @ `a8e2f1d`, release [`v0.1.0-alpha.1`](https://github.com/50unak/stilldisk/releases/tag/v0.1.0-alpha.1))

## Status Legend
- `PASS (Unit)` — Covered by automated `.NET` (`542/542`) or Python (`68/68`, 2 Windows symlink-privilege skips) tests in CI.
- `PASS (VM)` — Verified live inside a Windows 11 Build 26300 VMware VM and/or offline Alpine Linux 3.25.1 VM.
- `GUARDED` — Intentionally refused loudly (non-zero exit, zero silent corruption, no `manifest.json` written).
- `UNTESTED` — Not yet exercised in CI or VMs; needs a targeted test or physical hardware.
- `OUT OF SCOPE (v0)` — Explicitly unsupported in v0; should fail loudly rather than corrupt data.

---

## 1. Disk Layout, Partition Tables & Hardware Topologies

| ID | Edge Case | Status | Evidence / Behavior | Next Check / Hardware |
|---|---|---|---|---|
| D1 | Standard Win11 GPT (EFI, MSR, C:, Recovery) | `PASS (VM)` | Backed up with exact `gptAttributes` (`#1`/`#2` `0x8000000000000000`, `#4` `0x8000000000000001`), restored to 80 GiB disk, booted Win11, `chkdsk C:` clean (165,632 file records). | Real hardware UEFI boot |
| D2 | MBR disk (legacy BIOS) | `GUARDED` | Unit + live Wave-2 `W2.1`: rejected before snapshot (`exit=1`, valid JSON). | Decide MBR support in future version |
| D3 | RAW / uninitialized / unknown partition style | `GUARDED` | `PASS (Unit)` (`BackupEngineTests`). | Test blank USB stick |
| D4 | Multiple disks with identical GPT Disk GUID (e.g., cloned/restored disk still attached) | `GUARDED` | Live Wave-3 check: rejected loudly (`matched 2 disks`). | Keep regression test |
| D5 | Volatile `PhysicalDriveN` identifier passed to backup/schedule/restore | `GUARDED` | `PASS (Unit)` + `restore.py` safety gate. | — |
| D6 | Placeholder serial (`N/A`, `0000`, `To Be Filled By O.E.M.`) | `GUARDED` | `PASS (Unit)` in `.NET` and Python. | Test cheap USB enclosure serials |
| D7 | Swapped drive/SATA slot order between backup and restore | `PASS (VM)` | Live Wave-2 Alpine: backup moved to `/dev/sda2`, target `/dev/sdb`, restored cleanly. | Test NVMe + USB mixed order |
| D8 | Restore to **larger** disk (e.g., 64 GiB → 80 GiB) | `PASS (VM)` | Restored `64,421,363,712` bytes to 80 GiB disk and booted Win11 (`DISK0_SIZE=85899345920`). | Real 512 GiB → 1 TB SSD |
| D9 | Restore to **slightly smaller** disk (e.g., two "1 TB" drives differing by sectors) | `GUARDED` | PR #17 reports exact byte + sector deficit and required capacity; never silently truncates. | Real shrinking design (future) |
| D10 | 4Kn native-sector disks (`4096` logical / `4096` physical) | `UNTESTED` | VMware exposed `512/512` on all virtual disks (`0..7`). Unit tests cover `4096` alignment math. | Hyper-V 4Kn VHDX or physical 4Kn drive |
| D11 | 512e disks (`512` logical / `4096` physical) | `UNTESTED` | Not distinctly checked on real hardware. | Spare NVMe/SATA SSD |
| D12 | Unaligned partition offset/size vs sector size | `GUARDED` | `PASS (Unit)` (`OpenSnapshotRead` rejects before `CreateFileW`, PR #14). | — |
| D13 | Unlettered OS partition not in allow-list (EFI/MSR/Recovery) | `GUARDED` | `PASS (Unit)` (PR #7) refuses silent raw fallback. | Test OEM vendor recovery/driver partitions |
| D14 | Intel RST / VMD / RAID controllers | `UNTESTED` | VMware uses standard AHCI/SATA. Real laptops frequently ship VMD/RST enabled. | Spare Intel PC (check Alpine `nvme`/`vmd` visibility) |
| D15 | Dynamic disks / LDM / Storage Spaces / ReFS | `OUT OF SCOPE (v0)` | Not supported or tested. | Verify fail-loud refusal on Windows |
| D16 | Multi-OS dual-boot (Windows + Linux ext4/btrfs/LUKS on same GPT disk) | `UNTESTED` | Unlettered Linux partitions on an OS disk are currently refused raw by the OS allow-list. | Test spare dual-boot drive |
| D17 | USB-to-SATA / USB-to-NVMe bridge DRAM caches, UAS resets, disconnects | `UNTESTED` | `POSIX_FADV_DONTNEED` only evicts OS page cache, not enclosure DRAM cache. | Cheap JMicron/Realtek/ASMedia enclosure + power-pull test |
| D18 | Real bad sectors / failing SSD controller / silent firmware bit-rot | `UNTESTED` | Simulated via `ERROR_CRC` / `ERROR_IO_DEVICE` unit fault injection; real drives can hang for 30–120s per sector. | Failing spare HDD (verify timeouts & loud failure) |
| D19 | OEM UEFI NVRAM boot entries missing after drive swap | `UNTESTED` | VMware booted restored GPT EFI cleanly without custom NVRAM entries. | Refurbished Dell/HP/Lenovo test PC |
| D20 | Multiple unformatted/OEM partitions (Dell/HP `SYSTEM`, `DELLUTILITY`, `BIOS_RVY`) | `UNTESTED` | Only standard EFI/MSR/Recovery GUIDs are allow-listed on OS disks. | Spare OEM PC |

---

## 2. Encryption & BitLocker

| ID | Edge Case | Status | Evidence / Behavior | Next Check / Hardware |
|---|---|---|---|---|
| E1 | BitLocker **locked** volume | `GUARDED` | Live Wave-2 `W2.8b`: detected `encryptedLocked`, blocked even with `--allow-bitlocker-unlocked` (`exit=1`). | — |
| E2 | BitLocker **unlocked** volume without opt-in flag | `GUARDED` | Live Wave-2 `W2.8a`: detected `encryptedUnlocked`, blocked by default. | — |
| E3 | BitLocker **unlocked** NTFS with `--allow-bitlocker-unlocked` (short VSS snapshot) | `GUARDED` | Live Wave-2 verification: snapshot ended `251,588,608 / 251,592,704`; refused splicing raw ciphertext tail onto plaintext VSS stream (`exit=1`). | Evaluate full-volume/raw ciphertext backup mode (future) |
| E4 | BitLocker **unlocked** volume where VSS returns full partition length | `UNTESTED` | Unit-tested in `CliAppTests`, not observed on live NTFS BitLocker (VSS omits 4,096B tail). | Test FAT32/exFAT if ever BitLocker-To-Go |
| E5 | Hardware TPM + Secure Boot BitLocker resealing after restore | `UNTESTED` | VMware had Secure Boot disabled and no TPM resealing test. | Refurbished Win11 TPM 2.0 PC (verify recovery-key prompt & boot) |
| E6 | Device Encryption (Win11 Home auto-encryption) | `UNTESTED` | Uses BitLocker `-FVE-FS-` signature; should trigger `E1–E3`. | Test **read-only** `stilldisk list --json` on a Win11 Home PC |
| E7 | Third-party full-disk encryption (VeraCrypt, etc.) | `UNTESTED` | Unknown to `-FVE-FS-` probe; raw/VSS semantics differ. | Document or test on spare USB |
| E8 | EFS-encrypted files under `--logon-type s4u` | `OUT OF SCOPE (v0)` | Documented in README/CLI help: S4U cannot access EFS keys. | — |

---

## 3. VSS & Live Concurrency

| ID | Edge Case | Status | Evidence / Behavior | Next Check / Hardware |
|---|---|---|---|---|
| V1 | Zero external dependency (`vssapi.dll` COM directly, no AlphaVSS / VC++) | `PASS (VM)` | Verified on clean Win11 x64 (`badDeps=0`), non-elevated read-only `probe-vss` on physical Win11 x64 laptop (`.NET 10.0.11`), and `win-arm64` self-contained publish (`release.yml`). | Run on real ARM64 Windows hardware |
| V2 | Writer status verification after `PrepareForBackup`, `DoSnapshotSet`, `BackupComplete` | `PASS (VM)` | PR #4 live Win11 verified (`10/10` stable writers). | Heavy app writers (Hyper-V, SQL Server) |
| V3 | `VSS_E_OBJECT_NOT_FOUND` (`0x80042308`) on `DeleteSnapshots` after `AbortBackup` | `PASS (VM)` | Fixed in PR #2; live Wave-1..6 ended with `0` leaked shadows. | — |
| V4 | Backup during heavy concurrent file I/O (10,006 writes) | `PASS (VM)` | Live P0 retest after PR #8: `30.4s`, exact lengths, `DISK_7_BAD_BLOCK_DELTA=0`. | Sustained multi-GB churn on real NVMe |
| V5 | Live **SQLite WAL** database with active writer & uncheckpointed `-wal` | `PASS (VM)` | Live Wave-3: `app.db-wal` (`255,472` bytes) replayed in Alpine SQLite → `PRAGMA integrity_check = ok`, `seq=1..554` contiguous, all SHA-256 matched. | Larger DB (>1 GiB) & multi-writer stress |
| V6 | Atomic multi-volume VSS snapshot set (`H:` + `I:` same point in time) | `PASS (VM)` | Live Wave-2: paired marker matched across both volumes after restoring `w2-inc2` with both parents deleted. | 3+ lettered volumes on same disk |
| V7 | Live `CTRL_C_EVENT` cancellation mid-backup | `PASS (VM)` | Live Wave-2: `exit=130`, `hasManifest=False`, `tmps=0`, `shadows=0`. | Repeat during large 100+ GiB OS capture |
| V8 | Force-kill (`taskkill /F` / power loss) mid-backup | `PASS (VM)` | Live P0: `hasManifest=False`; Windows may keep an `Auto recovered` shadow copy until deleted/rebooted (documented in README). | Real power-cut test on spare PC |
| V9 | Transient non-stable VSS writers right after abort/cancel | `PASS (VM)` | Observed `nonStable=6` for ~1–3s after abort/disk-full/Ctrl-C; recovered to `10/10 Stable`. | Test retry/wait behavior on slow writers |
| V10 | Heavy VSS writer timeout (`--vss-timeout-seconds`) | `PASS (Unit)` | Configurable `1..86400s`, invalid returns exit `2`; live `180s` smoke test passed. | Real timeout fault on stressed writer |
| V11 | `SingleSnapshotSetAdapter` concurrent `CompleteBackupAsync` + `Dispose` | `GUARDED (Contract)` | Contract forbids concurrent calls; `Dispose` fault observation fixed (PR #14). | Optional async lock if ever shared |
| V12 | `System Restore` / Windows shadow storage (`vssadmin list shadowstorage`) full | `UNTESTED` | Low shadow-copy diff area causes `DoSnapshotSet` failure; should fail loudly. | Fill diff area on VM test disk |
| V13 | Non-ASCII / long volume path or Windows `System32` DLL hijacking | `PASS (Unit)` | `[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]` on P/Invokes. | — |
| V14 | Windows Antivirus / Defender real-time scanning locking `.tmp` or `manifest.json` | `PASS (Unit)` | Both `BackupRunLog` and `BackupStore.MoveFileWithRetryAsync` retry transient `0x80070020`/`0x80070021` (non-transient errors fail immediately). | Test under active Defender scan |

---

## 4. Filesystem, Chunk Format, Overwrite, Retention & GC

| ID | Edge Case | Status | Evidence / Behavior | Next Check / Hardware |
|---|---|---|---|---|
| F1 | NTFS 4,096-byte tail (backup boot sector after VSS EOF) | `PASS (VM)` | Live P0 (OS + data) & Wave-2 (`P2` + `P3`): exact backup boot sector SHA-256 matched. | Verify on 4Kn volume |
| F2 | Raw partition over-read past end of physical disk | `PASS (VM)` | Fixed PR #8 (`BoundedReadStream` inside `SectorAlignedReadStream`, `bufferSize=1`); `DISK_7_BAD_BLOCK_DELTA=0`. | — |
| F3 | NTFS Alternate Data Streams (ADS), hard links, sparse files, compressed files, `0`-byte files, `>265`-char paths, Unicode names | `PASS (VM)` | Live Wave-2 offline Alpine: all matched Windows SHA-256 oracles and shared hardlink inode (`43 == 43`). | Reparse points / OneDrive Files On-Demand placeholders |
| F4 | Incremental `--parent` chain with parents deleted (self-contained backups) | `PASS (VM)` | 10-step unit torture test + live Wave-2 3-gen chain (`full → inc1 → inc2`, both parents deleted) restored and verified. | Deep 30+ day chain |
| F5 | Poisoned/bit-rot chunk in referenced parent backup | `GUARDED` | Live Wave-4 verification: `verify` exit `1`; `backup --parent` exit `1`, `hasManifest=False`, `shadows=0`. | Unattended `--parent auto` stalls until corrupt dir removed (by design: never hides bit-rot) |
| F6 | Destination on source disk via junction / symlink / `SUBST` / dangling junction | `GUARDED` | Unit + live Wave-2 (`mklink /J` and dangling junction): exit `1`, valid JSON. | Test `SUBST` live |
| F7 | Unlettered Mount Manager volume GUID differing from `GptPartitionId` | `GUARDED` | PR #16 aggregates `VolumeGuidPaths`; live Wave-4 `W4.1` discovered `totalGuids=10`, `unletteredGuids=2`. | Mount unlettered source volume into `B:\mnt` and test live |
| F8 | Same `--parent` and `--dest` via `\\?\` prefix | `GUARDED` | Live Wave-2 `W2.6`: exit `1`, valid JSON. | Test junction aliasing `--parent` to `--dest` |
| F9 | Accidental overwrite of existing `manifest.json` | `GUARDED` | PR #16 enforces `File.Move(..., overwrite: false)` (no TOCTOU); live Wave-4 `W4.2` kept manifest SHA-256 identical. | — |
| F10 | Directory named `manifest.json` | `GUARDED` | Live Wave-4 `W4.3`: refused even with `--allow-overwrite` (`shadows=0`). | — |
| F11 | `ERROR_DISK_FULL` mid-backup | `PASS (VM)` | Live Wave-2 `W2.4` on 100 MiB `L:`: exit `1`, `tmps=0`, `shadows=0`, no `manifest.json`. | Power loss mid-write |
| F12 | Free-space preflight (`--min-free-mib`) before snapshot | `PASS (VM)` | PR #18 uses `GetDiskFreeSpaceExW` (handles `\\?\`, junctions, mount points, UNC); live Wave-5 `W5.2`: exit `1`, no dir created, `shadows=0`. | Test junction pointing to smaller drive |
| F13 | Timestamped rotation (`--dest-layout timestamped --parent auto --keep N`) | `PASS (VM)` | Live Wave-5 `W5.1` + `W5.3`: `reused=117`, pruned oldest only after commit, unrelated `keep-me` folder untouched. | Test read-only file inside old backup live |
| F14 | Backward clock jump (NTP/DST) on timestamped retention | `PASS (Unit)` | Timestamped backups record optional monotonic `sequence` in `manifest.json`; auto-parent selection and pruning sort by `sequence` before `createdUtc`. Verified with backward clock-jump unit test. | Keep regression test |
| F15 | Empty reserved timestamped dir left on pre-manifest failure | `PASS (Unit)` | Fixed in PR #19 (`TryDeleteEmptyDirectory` in `finally`). | Incomplete non-empty crashed dirs remain for manual inspection |
| F16 | Read-only file/subdir inside old backup during retention pruning | `PASS (Unit)` | Fixed in PR #19 (`ClearReadOnlyAttributes` skips reparse points, per-entry `try/catch` including lazy `EnumerateFiles`). | — |
| F17 | `stilldisk gc` (dry-run default, `--apply`, ABA fix, `FileShare.Read`) | `PASS (VM)` | Live Wave-6 `W6.1`: `orphans=14 deleted=14 reclaimed=418648 emptyDirs=13 after=0 verify=True`. | Symlink/reparse-point GC unit test on Linux/elevated Windows |
| F18 | Concurrent `backup --allow-overwrite` + `stilldisk gc` + retention prune on same folder | `PASS (Unit)` | Exclusive OS-held `.stilldisk.lock` (`FileShare.None`, auto-released by OS on crash/power loss) guards `BackupAsync`, `CollectGarbageAsync`, and old-backup pruning. | Test real cross-process race on Linux/Windows |
| F19 | Backup path with spaces / Unicode / long path | `PASS (VM)` | Live P0 backed up full OS to `B:\p0 full os` cleanly. | Test Unicode backup destination folder (`B:\バックアップ`) |
| F20 | `manifest.json` power-loss durability | `PASS (Unit)` | `stream.Flush(flushToDisk: true)` before atomic `File.Move`. | Real power-cut test (directory metadata fsync on Linux/FAT/exFAT) |
| F21 | Destination on FAT32 / exFAT (no sparse/NTFS perms, 4 GiB limit on FAT32) | `UNTESTED` | Chunk size defaults to 4 MiB so FAT32 4 GiB file limit won't trigger, but `manifest.json` / rename semantics untested on FAT32/exFAT. | Test cheap exFAT/FAT32 USB drive |
| F22 | Network share (SMB/NAS) destination | `UNTESTED` | `S4U` explicitly unsupported for SMB auth; interactive/manual SMB untested for rename atomicity & dropouts. | Test SMB share disconnect mid-backup |

---

## 5. Task Scheduler & Run Logging

| ID | Edge Case | Status | Evidence / Behavior | Next Check / Hardware |
|---|---|---|---|---|
| S1 | Default `InteractiveToken` omits `<LogonType>` when `<UserId>` is null | `PASS (VM)` | Live Wave-3 `W3.1`: registered cleanly via `schtasks.exe /Create /XML`. | Verify interactive desktop trigger |
| S2 | `InteractiveToken` triggered without active interactive session | `GUARDED (Limitation)` | Live Wave-2 `W2.7`: returned `0x00041303` (`SCHED_S_TASK_HAS_NOT_RUN`). Fixed by `--logon-type s4u`. | — |
| S3 | `S4U` unattended execution + battery + catch-up (`StartWhenAvailable`) | `PASS (VM)` | Live Wave-3 `W3.2` + Wave-5 `W5.3`: `schtasks /Run` → `LastTaskResult=0x00000000`, `pruned=1`, `reused=117`. | Test real laptop sleep/wake catch-up & battery start |
| S4 | Non-English Windows locale (`schtasks.exe` output parsing) | `PASS (Unit)` | Classifiers match English messages, HRESULT hex codes (`0x80070002`, `0x80070003`, `0x80070005`), and dynamic OS-localized `Win32Exception` messages. | Verify live on a German/Japanese/Hindi Windows VM |
| S5 | `--log-file` upfront validation, JSONL append, sharing-violation retries, warning surfacing | `PASS (VM)` | Live Wave-5 (`logLines=5`, recorded `exitCode=1` on preflight failure); PR #19 unit tests cover invalid paths & dir-as-log warnings. | Test multi-task concurrent log append live |
| S6 | Active failure alerting (Windows Event Log / toast / email) | `UNTESTED` | Not implemented yet — only `--log-file` records failures passively. | Decide for M4/Beta |

---

## 6. Offline Recovery (`recovery/restore.py` & Alpine ISO)

| ID | Edge Case | Status | Evidence / Behavior | Next Check / Hardware |
|---|---|---|---|---|
| R1 | Wrong `--confirm-disk-id` / mounted target / leading `-` / missing erase flag | `GUARDED` | Unit + live Wave-2 Alpine negative checks passed. | — |
| R2 | Alpine `sgdisk 1.0.10-r1` hex mask rejection (`exit 4`) | `PASS (VM)` | Fixed PR #9 (`--attributes=<part>:set:<bit>`); `sgdisk -i` verified exact attrs on all 4 partitions. | — |
| R3 | Alpine offline package dependencies (`sgdisk`, `lsblk`, `blkid`, `ntfs-3g`, `zstd`, `python3`, `exfatprogs`, `dosfstools`) | `PASS (VM)` | CI `build-recovery-iso` bundled and verified `34` APKs (`15.10 MiB`); booted offline with zero `--allow-untrusted` and printed `READY`. | Test mounting an exFAT backup USB on real hardware |
| R4 | Post-restore read-back verification (default ON) catches 1-bit flip & nonzero tail byte | `PASS (Unit)` | `68/68` Python tests (2 symlink-privilege skips on Windows); live P0/W2/W3 all `readbackVerified: true`. | Run `unittest` on Linux in CI (already green) |
| R5 | Manifest `A -> B -> A` TOCTOU during restore | `PASS (Unit)` | Fixed PR #6 (`verify_backup` receives parsed `manifest` object + SHA-256 re-check). | — |
| R6 | Symlink escape in `chunks/` on Linux | `PASS (Unit)` | Skipped on unprivileged Windows; runs in Ubuntu CI (`recovery-python`). | — |
| R7 | Missing EFI System Partition warning on Windows Basic Data backup | `PASS (Unit)` | PR #17 emits non-blocking warning (shared GUID constants). | — |
| R8 | Real hardware NIC / Wi-Fi / NVMe / USB 3.x / Thunderbolt / Intel VMD kernel modules in Alpine LTS | `UNTESTED` | VMware used virtual SATA + `e1000e`/`vmxnet3`. | Boot Alpine USB on spare laptop/desktop |
| R9 | Target disk disconnects or drops writes mid-restore | `PASS (Unit)` | Simulated `ENOSPC`/short-write/bad-`seek` fail loudly. | Physical USB pull test on spare disk |
| R10 | `recovery/build-iso.sh` end-to-end build & standalone offline boot | `PASS (VM)` | CI built `stilldisk-recovery.iso` (`393.3 MiB`, `El Torito , MBR isohybrid cyl-align-on GPT`); SHA-256 verified locally; booted standalone UEFI offline in `Stilldisk-Recovery-Test` with `stilldisk.start` printing `READY: python3 Python 3.14.11, zstd, sgdisk, lsblk, blkid, ntfs-3g installed.`, `Usage: stilldisk-restore --help`, and `lsblk`. Cosmetic: serial login prompt shows `(none) login:` instead of `stilldisk-recovery`. | Run an end-to-end restore via `stilldisk-restore` inside the single ISO, and test flashing to a physical USB stick |

---

## 7. Real-World Hardware Test Matrix (Zero Risk to a Daily PC)

If you are helping test on physical hardware, check off tiers in order and **never** run a restore against a disk holding data you care about:

- [ ] **Tier 0 (daily PC, read-only):** `stilldisk.exe list --json` and `stilldisk.exe probe-vss --json` (zero writes, never restore to a daily PC).
- [ ] **Tier 0 (daily PC, backup-only):** Back up to an external SSD and run `stilldisk verify` + `stilldisk gc` (dry-run only). Keep existing backups untouched.
- [ ] **Tier 1 (spare USB-to-NVMe/SATA enclosure + spare SSD/HDD):**
  - [ ] Backup to **exFAT** and **NTFS** external drives.
  - [ ] Test **bad/slow sector** or **USB disconnect** mid-backup (verify loud failure, zero `manifest.json`, zero leaked shadows).
  - [ ] Test **restore** onto the spare drive only and confirm `readbackVerified: true`.
- [ ] **Tier 2 (dedicated test PC, e.g., refurbished OptiPlex / ThinkPad with TPM 2.0 + NVMe):**
  - [ ] Boot Alpine Linux USB directly on real UEFI firmware (check NVMe, USB, Intel VMD/RST, keyboard, display).
  - [ ] Back up Windows 11 with **real BitLocker + TPM + Secure Boot**.
  - [ ] Wipe spare SSD, restore from USB, verify first boot, BitLocker recovery-key prompt, `chkdsk /scan`, and `sfc /verifyonly`.
  - [ ] Test **sleep/wake catch-up**, **battery start**, **real power pull** mid-backup, and **non-English Windows locale**.
- [ ] **Tier 3 (ARM64 Windows machine):** Run `stilldisk-win-arm64.zip` live (`probe-vss`, `smoke-vss`, `backup`, `verify`).

When opening an issue with test results, please reference the case ID (e.g., `D14`, `E5`, `S4`) and attach redacted `--json` output (avoid serial numbers, usernames, or private paths if you prefer).
