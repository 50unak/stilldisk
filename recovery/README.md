# Stilldisk Recovery Tool

Minimal Python recovery tool for verifying, planning, and restoring Stilldisk
backups from a Linux live ISO (see ADR 0002 and ADR 0004).

## Requirements

- Python 3.12 or later (standard library only, no pip packages)
- `zstd` CLI for decompressing `.zst` chunks
- On Linux block-device restore: `sgdisk` (package `sgdisk` on Alpine, `gdisk` on Debian/Ubuntu) and `lsblk`/`blkid` (`lsblk` and `blkid` on Alpine, `util-linux` on Debian/Ubuntu)
- Optional for reading NTFS backup drives on Linux: `ntfs-3g`

## Usage

### Verify a backup

Reads `manifest.json` and checks every chunk file without modifying anything.

```sh
python3 recovery/restore.py verify /path/to/backup
python3 recovery/restore.py verify /path/to/backup --json
```

### Preview the restore plan

Prints partition offsets, sector ranges, and the `sgdisk` commands. Does not
write to any disk.

```sh
python3 recovery/restore.py plan /path/to/backup --target-device /dev/sdb
python3 recovery/restore.py plan /path/to/backup --target-device /dev/sdb --json
```

### Restore a backup

Restoring erases the target disk. All safety flags are required:

```sh
python3 recovery/restore.py restore /path/to/backup \
  --target-device /dev/sdb \
  --confirm-disk-id <GPT-DISK-GUID-OR-SERIAL> \
  --i-understand-this-erases-target
```

Pass `--json` for machine-readable output (including `readbackVerified`).
Post-restore read-back verification runs by default for both block devices and
file targets; `--skip-readback-verify` opts out explicitly with a warning to
stderr.

After a block-device restore completes, run `partprobe /dev/sdb` (or reboot) so
Linux refreshes the partition table.

## Safety checks

Before any write or `sgdisk` command runs, `restore.py`:

1. Requires `--target-device`, `--confirm-disk-id`, and
   `--i-understand-this-erases-target`.
2. Refuses regular files unless `--allow-file-target` is passed (for testing).
3. Refuses non-disk targets, targets with mismatched logical sector size
   (`LOG-SEC`), or disks whose target or child partitions are mounted (checked
   via `lsblk` and `/proc/mounts`). Fails closed if `/proc/mounts` cannot be
   read on Linux.
4. Refuses placeholder serials, all-zero GUIDs, `PhysicalDriveN` paths, or
   targets with no verifiable GPT disk GUID or serial.
5. Refuses targets whose GPT disk GUID or serial does not match
   `--confirm-disk-id`, or device paths starting with `-`.
6. Refuses targets smaller than `manifest.disk.sizeBytes` and partition ranges
   overlapping reserved primary or backup GPT sectors.
7. Verifies every chunk hash, raw length, and compressed length before writing,
   re-checks `manifest.json` SHA-256 against mid-restore modification (TOCTOU)
   before running `sgdisk` and before writing, re-verifies each chunk during
   write, and zero-fills any remaining partition bytes after
   `contentLengthBytes`.
8. Flushes, `fsync`s, reopens the target read-only (`buffering=0`), and reads
   back every chunk (SHA-256) and zero-filled tail byte by default unless
   `--skip-readback-verify` is passed. On Linux this calls advisory
   `POSIX_FADV_DONTNEED` for best-effort OS page-cache eviction (emitting a
   warning if the call fails); it is not a guaranteed raw-media bypass of drive
   DRAM caches.
9. Preserves optional GPT partition attribute flags (`gptAttributes`, uint64 or
   `0x`-prefixed hex string; omitted/`null` defaults to `0`) by emitting
   `sgdisk --attributes=<index>:set:<bit> ... <target>` when non-zero (using
`:set:<bit>` for each set bit rather than hex masks, because `sgdisk 1.0.10`
on Alpine/musl rejects hex mask syntax).

## Testing

Run the unit test suite on Windows or Linux:

```sh
python -m unittest discover -s recovery/tests -v
```

## Live ISO build

`recovery/build-iso.sh` is a Linux-only skeleton script for building an Alpine
Linux live ISO with `python3`, `zstd`, `sgdisk`, `gptfdisk`, `lsblk`, `blkid`,
`ntfs-3g`, and `restore.py`. On Alpine Linux, `sgdisk`, `lsblk`, and `blkid`
are split into separate subpackages rather than bundled in `gptfdisk` or
`util-linux`. When installing local `.apk` files offline into an Alpine live
boot, pass `apk add --no-network --force-non-repository`. Do not commit
generated ISO files.
