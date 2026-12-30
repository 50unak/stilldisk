# SPDX-License-Identifier: GPL-3.0-or-later
"""Unit and end-to-end synthetic tests for recovery/restore.py."""

from __future__ import annotations

from contextlib import redirect_stderr, redirect_stdout
import errno
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

# Allow running via `python -m unittest discover -s recovery/tests -v`.
RECOVERY_DIR = Path(__file__).resolve().parent.parent
if str(RECOVERY_DIR) not in sys.path:
    sys.path.insert(0, str(RECOVERY_DIR))

import restore  # noqa: E402

DISK_GUID = "11111111-2222-3333-4444-555555555555"
EFI_TYPE = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"
MSR_TYPE = "e3c9e316-0b5c-4db8-817d-f92df00215ae"
WIN_TYPE = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"
REC_TYPE = "de94bba4-06d1-4d40-a16a-bfd50179d6ac"
CUSTOM_TYPE = "99999999-8888-7777-6666-555555555555"

PART_GUID_1 = "aaaaaaaa-1111-2222-3333-444444444441"
PART_GUID_2 = "aaaaaaaa-1111-2222-3333-444444444442"
PART_GUID_3 = "aaaaaaaa-1111-2222-3333-444444444443"
PART_GUID_4 = "aaaaaaaa-1111-2222-3333-444444444444"

ZSTD_BIN = shutil.which("zstd")


def _sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _fake_compress(raw: bytes) -> bytes:
    """Simple reversible framing for fast decompressor-injected unit tests."""
    return b"FAKE" + raw


def _fake_decompress(compressed: bytes, expected_raw_length: int) -> bytes:
    if not compressed.startswith(b"FAKE"):
        raise restore.RestoreError("invalid fake frame header")
    raw = compressed[4:]
    if len(raw) > expected_raw_length:
        raise restore.RestoreError(
            f"Decompressed output exceeded expected length {expected_raw_length}."
        )
    return raw


def _zstd_compress(data: bytes) -> bytes:
    assert ZSTD_BIN is not None
    proc = subprocess.run(
        [ZSTD_BIN, "-q", "--stdout"],
        input=data,
        capture_output=True,
        check=True,
    )
    return proc.stdout


def _write_chunk(backup_dir: Path, raw: bytes, compress_fn) -> dict[str, object]:
    digest = _sha256(raw)
    compressed = compress_fn(raw)
    chunk_path = backup_dir / "chunks" / digest[:2] / f"{digest}.zst"
    chunk_path.parent.mkdir(parents=True, exist_ok=True)
    chunk_path.write_bytes(compressed)
    return {
        "hash": digest,
        "rawLength": len(raw),
        "compressedLength": len(compressed),
    }


def _make_manifest(
    *,
    partitions: list[dict[str, object]] | None = None,
    disk_size: int = 1024 * 1024,
    sector_size: int = 512,
    chunk_size: int = 4096,
    schema_version: object = 1,
    created_utc: object = "2026-12-29T12:00:00Z",
    gpt_disk_id: str = DISK_GUID,
) -> dict[str, object]:
    if partitions is None:
        raw = b"A" * 512
        partitions = [
            {
                "index": 1,
                "gptPartitionId": PART_GUID_1,
                "gptTypeId": WIN_TYPE,
                "name": "Windows",
                "startOffsetBytes": 4096,
                "sizeBytes": 4096,
                "fileSystem": "NTFS",
                "chunks": [
                    {
                        "hash": _sha256(raw),
                        "rawLength": len(raw),
                        "compressedLength": len(raw) + 4,
                    }
                ],
                "contentLengthBytes": len(raw),
            }
        ]
    return {
        "schemaVersion": schema_version,
        "backupId": "backup-20261229-001",
        "createdUtc": created_utc,
        "disk": {
            "sizeBytes": disk_size,
            "sectorSizeBytes": sector_size,
            "gptDiskId": gpt_disk_id,
            "model": "Synthetic Test Disk",
        },
        "partitions": partitions,
        "chunkSizeBytes": chunk_size,
    }


class ManifestValidationTests(unittest.TestCase):
    def test_valid_dotnet_style_manifest_passes(self) -> None:
        # Matches System.Text.Json camelCase output from Stilldisk.Format.
        raw_json = json.dumps(
            _make_manifest(created_utc="2026-12-29T14:30:00.1234567+00:00")
        )
        errors = restore.validate_manifest_data(json.loads(raw_json))
        self.assertEqual(errors, [])

    def test_unsupported_schema_version_rejected(self) -> None:
        for bad_version in (0, 2, "1", True):
            with self.subTest(schema_version=bad_version):
                errors = restore.validate_manifest_data(
                    _make_manifest(schema_version=bad_version)
                )
                self.assertTrue(any("schemaVersion" in e for e in errors), errors)

    def test_trailing_newline_in_hash_rejected(self) -> None:
        manifest = _make_manifest()
        part = manifest["partitions"][0]  # type: ignore[index]
        good_hash = part["chunks"][0]["hash"]  # type: ignore[index]
        part["chunks"][0]["hash"] = good_hash + "\n"  # type: ignore[index]
        self.assertFalse(restore.is_valid_hash(good_hash + "\n"))
        errors = restore.validate_manifest_data(manifest)
        self.assertTrue(any("invalid hash" in e for e in errors), errors)

    def test_path_traversal_and_invalid_hashes_rejected(self) -> None:
        for bad in (
            "../../etc/passwd",
            "..\\" + "a" * 61,
            "A" * 64,
            "a" * 63,
            "g" * 64,
        ):
            with self.subTest(hash=bad):
                self.assertFalse(restore.is_valid_hash(bad))
                with self.assertRaises(restore.RestoreError):
                    restore.get_chunk_path(Path("/tmp/backup"), bad)

    def test_non_utc_and_default_created_utc_rejected(self) -> None:
        for bad in (
            "",
            "   ",
            "2026-12-29T12:00:00",
            "2026-12-29T12:00:00+02:00",
            "2026-12-29T12:00:00-05:00",
            "0001-01-01T00:00:00+00:00",
            "2026-12-29T12:00:00Z ",
            "not-a-date",
        ):
            with self.subTest(created_utc=bad):
                errors = restore.validate_manifest_data(_make_manifest(created_utc=bad))
                self.assertTrue(any("createdUtc" in e for e in errors), errors)

    def test_zero_and_oversized_raw_length_rejected(self) -> None:
        for bad_raw in (0, -1, 4097, True):
            with self.subTest(raw_length=bad_raw):
                manifest = _make_manifest(chunk_size=4096)
                manifest["partitions"][0]["chunks"][0]["rawLength"] = bad_raw  # type: ignore[index]
                errors = restore.validate_manifest_data(manifest)
                self.assertTrue(any("rawLength" in e for e in errors), errors)

    def test_zero_compressed_length_rejected(self) -> None:
        manifest = _make_manifest()
        manifest["partitions"][0]["chunks"][0]["compressedLength"] = 0  # type: ignore[index]
        errors = restore.validate_manifest_data(manifest)
        self.assertTrue(any("compressedLength" in e for e in errors), errors)

    def test_compressed_length_exceeding_zstd_bound_rejected(self) -> None:
        manifest = _make_manifest(chunk_size=4096)
        raw_len = 512
        bound = restore.max_compressed_length(raw_len)
        manifest["partitions"][0]["chunks"][0]["compressedLength"] = bound + 1  # type: ignore[index]
        errors = restore.validate_manifest_data(manifest)
        self.assertTrue(any("Zstandard bound" in e for e in errors), errors)

    def test_oversized_and_directory_manifest_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            backup_dir = Path(tmp) / "backup"
            backup_dir.mkdir()
            manifest_path = backup_dir / "manifest.json"
            manifest_path.mkdir()
            with self.assertRaisesRegex(restore.RestoreError, "not a regular file"):
                restore.load_manifest(backup_dir)

            manifest_path.rmdir()
            with open(manifest_path, "wb") as handle:
                handle.truncate(restore._MAX_MANIFEST_BYTES + 1)
            with self.assertRaisesRegex(restore.RestoreError, "maximum allowed size"):
                restore.load_manifest(backup_dir)

    def test_symlink_manifest_rejected(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            outside = root / "outside-manifest.json"
            outside.write_text(json.dumps(_make_manifest()), encoding="utf-8")
            link_path = backup_dir / "manifest.json"
            try:
                os.symlink(outside, link_path)
            except (OSError, NotImplementedError) as exc:
                self.skipTest(f"Symlinks not permitted on this host: {exc}")
            with self.assertRaisesRegex(restore.RestoreError, "escapes|symlink"):
                restore.load_manifest(backup_dir)

    def test_duplicate_partition_index_rejected(self) -> None:
        manifest = _make_manifest()
        part1 = manifest["partitions"][0]  # type: ignore[index]
        part2 = json.loads(json.dumps(part1))
        part2["gptPartitionId"] = PART_GUID_2
        part2["startOffsetBytes"] = 16384
        manifest["partitions"].append(part2)  # type: ignore[attr-defined]
        errors = restore.validate_manifest_data(manifest)
        self.assertTrue(any("duplicate partition index" in e for e in errors), errors)

    def test_duplicate_gpt_partition_id_rejected(self) -> None:
        manifest = _make_manifest()
        part1 = manifest["partitions"][0]  # type: ignore[index]
        part2 = json.loads(json.dumps(part1))
        part2["index"] = 2
        part2["gptPartitionId"] = PART_GUID_1.upper()
        part2["startOffsetBytes"] = 16384
        manifest["partitions"].append(part2)  # type: ignore[attr-defined]
        errors = restore.validate_manifest_data(manifest)
        self.assertTrue(any("duplicate gptPartitionId" in e for e in errors), errors)

    def test_overlapping_extents_rejected(self) -> None:
        manifest = _make_manifest()
        part1 = manifest["partitions"][0]  # type: ignore[index]
        part2 = json.loads(json.dumps(part1))
        part2["index"] = 2
        part2["gptPartitionId"] = PART_GUID_2
        part2["startOffsetBytes"] = 4096 + 512
        manifest["partitions"].append(part2)  # type: ignore[attr-defined]
        errors = restore.validate_manifest_data(manifest)
        self.assertTrue(any("overlaps" in e for e in errors), errors)

    def test_bounds_exceeding_disk_size_rejected(self) -> None:
        manifest = _make_manifest(disk_size=4096)
        errors = restore.validate_manifest_data(manifest)
        self.assertTrue(any("exceed disk.sizeBytes" in e for e in errors), errors)

    def test_content_length_mismatch_rejected(self) -> None:
        manifest = _make_manifest()
        manifest["partitions"][0]["contentLengthBytes"] = 999  # type: ignore[index]
        errors = restore.validate_manifest_data(manifest)
        self.assertTrue(
            any("does not match contentLengthBytes" in e for e in errors), errors
        )

    def test_gpt_attributes_optional_and_normalized(self) -> None:
        # Omitted -> 0
        m_omitted = restore._manifest_from_dict(_make_manifest())
        self.assertEqual(m_omitted.partitions[0].gpt_attributes, 0)

        # Explicit null -> 0
        raw_null = _make_manifest()
        raw_null["partitions"][0]["gptAttributes"] = None  # type: ignore[index]
        self.assertEqual(restore.validate_manifest_data(raw_null), [])
        self.assertEqual(restore._manifest_from_dict(raw_null).partitions[0].gpt_attributes, 0)

        # Valid uint64 and hex strings
        for value, expected in (
            (0, 0),
            (1, 1),
            (0x8000000000000001, 0x8000000000000001),
            (0xFFFFFFFFFFFFFFFF, 0xFFFFFFFFFFFFFFFF),
            ("0x8000000000000001", 0x8000000000000001),
            ("0x1", 1),
            ("0XAbCd", 0xABCD),
        ):
            with self.subTest(gpt_attributes=value):
                raw = _make_manifest()
                raw["partitions"][0]["gptAttributes"] = value  # type: ignore[index]
                self.assertEqual(restore.validate_manifest_data(raw), [])
                parsed = restore._manifest_from_dict(raw)
                self.assertEqual(parsed.partitions[0].gpt_attributes, expected)

    def test_gpt_attributes_invalid_values_rejected(self) -> None:
        for bad in (
            -1,
            True,
            False,
            0x10000000000000000,
            "8000",
            "0xZZZ",
            "0x",
            "0x10000000000000000",
            "0x00000000000000001",
            "0x1\n",
            " 0x1",
            "0x1 ",
            1.5,
            [],
            {},
        ):
            with self.subTest(gpt_attributes=bad):
                raw = _make_manifest()
                raw["partitions"][0]["gptAttributes"] = bad  # type: ignore[index]
                errors = restore.validate_manifest_data(raw)
                self.assertTrue(any("gptAttributes" in e for e in errors), errors)


class SgdiskCommandBuilderTests(unittest.TestCase):
    def test_builds_exact_commands_for_efi_msr_windows_recovery(self) -> None:
        manifest_dict = _make_manifest(
            disk_size=200 * 1024 * 1024,
            sector_size=512,
            partitions=[
                {
                    "index": 1,
                    "gptPartitionId": PART_GUID_1,
                    "gptTypeId": EFI_TYPE,
                    "name": "EFI system partition",
                    "startOffsetBytes": 1024 * 1024,
                    "sizeBytes": 10 * 1024 * 1024,
                    "fileSystem": "FAT32",
                    "chunks": [],
                    "contentLengthBytes": 0,
                },
                {
                    "index": 2,
                    "gptPartitionId": PART_GUID_2,
                    "gptTypeId": MSR_TYPE,
                    "name": "Microsoft reserved partition",
                    "startOffsetBytes": 11 * 1024 * 1024,
                    "sizeBytes": 16 * 1024 * 1024,
                    "fileSystem": "RAW",
                    "chunks": [],
                    "contentLengthBytes": 0,
                },
                {
                    "index": 3,
                    "gptPartitionId": PART_GUID_3,
                    "gptTypeId": WIN_TYPE,
                    "name": "Basic data partition",
                    "startOffsetBytes": 27 * 1024 * 1024,
                    "sizeBytes": 64 * 1024 * 1024,
                    "fileSystem": "NTFS",
                    "chunks": [],
                    "contentLengthBytes": 0,
                },
                {
                    "index": 4,
                    "gptPartitionId": PART_GUID_4,
                    "gptTypeId": REC_TYPE,
                    "name": "Recovery",
                    "startOffsetBytes": 91 * 1024 * 1024,
                    "sizeBytes": 32 * 1024 * 1024,
                    "fileSystem": "NTFS",
                    "chunks": [],
                    "contentLengthBytes": 0,
                },
            ],
        )
        manifest = restore._manifest_from_dict(manifest_dict)
        cmds = restore.build_sgdisk_commands(manifest, "/dev/sdb")

        self.assertEqual(cmds[0], ["sgdisk", "--zap-all", "/dev/sdb"])
        self.assertEqual(cmds[1], ["sgdisk", f"--disk-guid={DISK_GUID}", "/dev/sdb"])
        self.assertEqual(
            cmds[2],
            [
                "sgdisk",
                "--set-alignment=1",
                "--new=1:2048:22527",
                "--typecode=1:ef00",
                f"--partition-guid=1:{PART_GUID_1}",
                "--change-name=1:EFI system partition",
                "/dev/sdb",
            ],
        )
        self.assertEqual(
            cmds[3],
            [
                "sgdisk",
                "--set-alignment=1",
                "--new=2:22528:55295",
                "--typecode=2:0c01",
                f"--partition-guid=2:{PART_GUID_2}",
                "--change-name=2:Microsoft reserved partition",
                "/dev/sdb",
            ],
        )
        self.assertEqual(
            cmds[4],
            [
                "sgdisk",
                "--set-alignment=1",
                "--new=3:55296:186367",
                "--typecode=3:0700",
                f"--partition-guid=3:{PART_GUID_3}",
                "--change-name=3:Basic data partition",
                "/dev/sdb",
            ],
        )
        self.assertEqual(
            cmds[5],
            [
                "sgdisk",
                "--set-alignment=1",
                "--new=4:186368:251903",
                "--typecode=4:2700",
                f"--partition-guid=4:{PART_GUID_4}",
                "--change-name=4:Recovery",
                "/dev/sdb",
            ],
        )

    def test_unknown_gpt_type_keeps_canonical_guid(self) -> None:
        self.assertEqual(
            restore.resolve_sgdisk_type_code(CUSTOM_TYPE.upper()),
            CUSTOM_TYPE,
        )

    def test_sgdisk_emits_attributes_set_bit_commands(self) -> None:
        manifest_dict = _make_manifest(
            disk_size=200 * 1024 * 1024,
            sector_size=512,
            partitions=[
                {
                    "index": 1,
                    "gptPartitionId": PART_GUID_1,
                    "gptTypeId": EFI_TYPE,
                    "name": "EFI",
                    "startOffsetBytes": 1024 * 1024,
                    "sizeBytes": 10 * 1024 * 1024,
                    "fileSystem": "FAT32",
                    "chunks": [],
                    "contentLengthBytes": 0,
                },
                {
                    "index": 4,
                    "gptPartitionId": PART_GUID_4,
                    "gptTypeId": REC_TYPE,
                    "gptAttributes": "0x8000000000000001",
                    "name": "Recovery",
                    "startOffsetBytes": 11 * 1024 * 1024,
                    "sizeBytes": 32 * 1024 * 1024,
                    "fileSystem": "NTFS",
                    "chunks": [],
                    "contentLengthBytes": 0,
                },
            ],
        )
        manifest = restore._manifest_from_dict(manifest_dict)
        cmds = restore.build_sgdisk_commands(manifest, "/dev/sdb")
        self.assertEqual(
            cmds[-2],
            [
                "sgdisk",
                "--set-alignment=1",
                "--new=4:22528:88063",
                "--typecode=4:2700",
                f"--partition-guid=4:{PART_GUID_4}",
                "--change-name=4:Recovery",
                "/dev/sdb",
            ],
        )
        self.assertEqual(
            cmds[-1],
            ["sgdisk", "--attributes=4:set:0", "--attributes=4:set:63", "/dev/sdb"],
        )

        plan = restore.build_restore_plan(manifest, "/dev/sdb")
        self.assertEqual(plan.partitions[0]["gptAttributes"], "0x0000000000000000")
        self.assertEqual(plan.partitions[1]["gptAttributes"], "0x8000000000000001")

        # Zero hex string also emits no --attributes command.
        manifest_zero_dict = _make_manifest(
            disk_size=200 * 1024 * 1024,
            sector_size=512,
            partitions=[
                {
                    "index": 1,
                    "gptPartitionId": PART_GUID_1,
                    "gptTypeId": EFI_TYPE,
                    "gptAttributes": "0x0000000000000000",
                    "name": "EFI",
                    "startOffsetBytes": 1024 * 1024,
                    "sizeBytes": 10 * 1024 * 1024,
                    "fileSystem": "FAT32",
                    "chunks": [],
                    "contentLengthBytes": 0,
                }
            ],
        )
        cmds_zero = restore.build_sgdisk_commands(
            restore._manifest_from_dict(manifest_zero_dict), "/dev/sdb"
        )
        self.assertFalse(any("--attributes=" in arg for cmd in cmds_zero for arg in cmd))

        # _format_plan_text shows non-zero attrs and omits zero.
        plan_text = restore._format_plan_text(plan)
        self.assertIn("attrs=0x8000000000000001", plan_text)
        self.assertNotIn("attrs=0x0000000000000000", plan_text)

    def test_unaligned_partition_rejected(self) -> None:
        manifest_dict = _make_manifest(disk_size=65536)
        manifest_dict["partitions"][0]["startOffsetBytes"] = 20481  # type: ignore[index]
        manifest = restore._manifest_from_dict(manifest_dict)
        with self.assertRaisesRegex(restore.RestoreError, "not aligned"):
            restore.build_sgdisk_commands(manifest, "/dev/sdb")

    def test_zero_and_over_128_partition_index_rejected(self) -> None:
        for bad_index in (0, 129):
            with self.subTest(index=bad_index):
                manifest_dict = _make_manifest(disk_size=65536)
                manifest_dict["partitions"][0]["startOffsetBytes"] = 20480  # type: ignore[index]
                manifest_dict["partitions"][0]["index"] = bad_index  # type: ignore[index]
                manifest = restore._manifest_from_dict(manifest_dict)
                with self.assertRaisesRegex(restore.RestoreError, "between 1 and 128"):
                    restore.build_sgdisk_commands(manifest, "/dev/sdb")

    def test_leading_dash_target_device_rejected(self) -> None:
        manifest_dict = _make_manifest(disk_size=65536)
        manifest_dict["partitions"][0]["startOffsetBytes"] = 20480  # type: ignore[index]
        manifest = restore._manifest_from_dict(manifest_dict)
        with self.assertRaisesRegex(restore.RestoreError, "must not start with '-'"):
            restore.build_sgdisk_commands(manifest, "--zap-all")

    def test_invalid_partition_names_rejected(self) -> None:
        for bad_name, pattern in (
            ("Bad\x00Name", "control characters"),
            ("Bad\nName", "control characters"),
            ("A" * 37, "UTF-16LE bytes"),
            ("😀" * 19, "UTF-16LE bytes"),
        ):
            with self.subTest(name=bad_name):
                manifest_dict = _make_manifest(disk_size=65536)
                manifest_dict["partitions"][0]["startOffsetBytes"] = 20480  # type: ignore[index]
                manifest_dict["partitions"][0]["name"] = bad_name  # type: ignore[index]
                manifest = restore._manifest_from_dict(manifest_dict)
                with self.assertRaisesRegex(restore.RestoreError, pattern):
                    restore.build_sgdisk_commands(manifest, "/dev/sdb")

    def test_reserved_gpt_primary_and_backup_lba_overlap_rejected(self) -> None:
        # 512B sectors on 65536B disk -> 128 sectors; usable LBAs are [34, 94].
        for start_bytes, size_bytes in (
            (33 * 512, 4096),  # touches primary GPT entries
            (92 * 512, 4 * 512),  # touches backup GPT entries (LBA 95)
        ):
            with self.subTest(start=start_bytes, size=size_bytes):
                manifest_dict = _make_manifest(disk_size=65536, sector_size=512)
                part = manifest_dict["partitions"][0]  # type: ignore[index]
                part["startOffsetBytes"] = start_bytes
                part["sizeBytes"] = size_bytes
                manifest = restore._manifest_from_dict(manifest_dict)
                with self.assertRaisesRegex(restore.RestoreError, "outside usable GPT"):
                    restore.build_sgdisk_commands(manifest, "/dev/sdb")


class SafetyGateTests(unittest.TestCase):
    def _base_target(self, **overrides: object) -> restore.TargetInfo:
        defaults: dict[str, object] = {
            "path": "/dev/sdb",
            "is_block_device": True,
            "size_bytes": 1024 * 1024,
            "gpt_disk_id": DISK_GUID,
            "serial": "SERIAL-1234",
            "mountpoints": (),
            "logical_sector_size_bytes": 512,
        }
        defaults.update(overrides)
        return restore.TargetInfo(**defaults)  # type: ignore[arg-type]

    def test_requires_confirm_disk_id(self) -> None:
        with self.assertRaisesRegex(restore.RestoreError, "confirm-disk-id"):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id="",
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(),
            )

    def test_requires_erase_acknowledgement(self) -> None:
        with self.assertRaisesRegex(
            restore.RestoreError, "i-understand-this-erases-target"
        ):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id=DISK_GUID,
                understood_erase=False,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(),
            )

    def test_rejects_mismatched_disk_id(self) -> None:
        with self.assertRaisesRegex(restore.RestoreError, "mismatch"):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id="99999999-9999-9999-9999-999999999999",
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(),
            )

    def test_rejects_physical_drive_and_leading_dash(self) -> None:
        for bad_id in ("PhysicalDrive0", r"\\.\PhysicalDrive2"):
            with self.subTest(confirm_disk_id=bad_id):
                with self.assertRaisesRegex(restore.RestoreError, "disk number path"):
                    restore.validate_restore_safety(
                        target_device="/dev/sdb",
                        confirm_disk_id=bad_id,
                        understood_erase=True,
                        allow_file_target=False,
                        required_size_bytes=4096,
                        required_sector_size_bytes=512,
                        target_info=self._base_target(),
                    )
        with self.assertRaisesRegex(restore.RestoreError, "must not start with '-'"):
            restore.validate_restore_safety(
                target_device="-f",
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(),
            )

    def test_rejects_logical_sector_size_mismatch_and_missing(self) -> None:
        with self.assertRaisesRegex(restore.RestoreError, "Logical sector size mismatch"):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(logical_sector_size_bytes=4096),
            )
        with self.assertRaisesRegex(restore.RestoreError, "LOG-SEC"):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(logical_sector_size_bytes=None),
            )

    def test_rejects_placeholder_and_missing_target_ids(self) -> None:
        with self.assertRaisesRegex(restore.RestoreError, "placeholder"):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id="UNKNOWN",
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(serial="UNKNOWN"),
            )
        with self.assertRaisesRegex(restore.RestoreError, "missing or unverifiable"):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id="REAL-SERIAL-1",
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(gpt_disk_id="not-a-guid", serial="N/A"),
            )

    def test_rejects_mounted_target(self) -> None:
        with self.assertRaisesRegex(restore.RestoreError, "mounted"):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=4096,
                required_sector_size_bytes=512,
                target_info=self._base_target(mountpoints=("/mnt/data",)),
            )

    def test_rejects_undersized_target(self) -> None:
        with self.assertRaisesRegex(restore.RestoreError, "smaller"):
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=2 * 1024 * 1024,
                required_sector_size_bytes=512,
                target_info=self._base_target(size_bytes=1024 * 1024),
            )

    def test_file_target_requires_allow_flag(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            target = Path(tmp) / "disk.img"
            target.write_bytes(b"\x00" * 65536)
            manifest = restore._manifest_from_dict(_make_manifest(disk_size=65536))
            with self.assertRaisesRegex(restore.RestoreError, "allow-file-target"):
                restore.inspect_target(str(target), manifest, allow_file_target=False)

    def test_parses_lsblk_child_mountpoints(self) -> None:
        sample = json.dumps(
            {
                "blockdevices": [
                    {
                        "name": "sdb",
                        "path": "/dev/sdb",
                        "type": "disk",
                        "size": 1000000,
                        "log-sec": 512,
                        "ptuuid": DISK_GUID,
                        "serial": "VB1234",
                        "mountpoints": [None],
                        "children": [
                            {
                                "name": "sdb1",
                                "mountpoints": ["/"],
                            }
                        ],
                    }
                ]
            }
        )
        info = restore.parse_lsblk_json(sample, "/dev/sdb")
        self.assertEqual(info.mountpoints, ("/",))
        self.assertEqual(info.gpt_disk_id, DISK_GUID)
        self.assertEqual(info.serial, "VB1234")
        self.assertEqual(info.size_bytes, 1000000)
        self.assertEqual(info.logical_sector_size_bytes, 512)

    def test_rejects_non_disk_lsblk_type_and_non_dict_json(self) -> None:
        for bad_json, pattern in (
            ("[]", "JSON object"),
            ('"hello"', "JSON object"),
            (
                json.dumps(
                    {
                        "blockdevices": [
                            {
                                "name": "sdb1",
                                "type": "part",
                                "size": 1000000,
                                "log-sec": 512,
                            }
                        ]
                    }
                ),
                "expected 'disk'",
            ),
            (
                json.dumps(
                    {
                        "blockdevices": [
                            {
                                "name": "sdb",
                                "type": "disk",
                                "size": 1000000,
                            }
                        ]
                    }
                ),
                "LOG-SEC",
            ),
        ):
            with self.subTest(payload=bad_json):
                with self.assertRaisesRegex(restore.RestoreError, pattern):
                    restore.parse_lsblk_json(bad_json, "/dev/sdb")

    def test_inspect_target_fails_closed_when_proc_mounts_missing_on_linux(self) -> None:
        manifest = restore._manifest_from_dict(_make_manifest(disk_size=65536))
        fake_stat = mock.MagicMock(st_mode=0o060660)  # S_IFBLK
        fake_info = self._base_target()
        with (
            mock.patch.object(restore.os, "stat", return_value=fake_stat),
            mock.patch.object(restore.sys, "platform", "linux"),
            mock.patch.object(restore, "_query_lsblk", return_value=fake_info),
            mock.patch.object(
                restore.Path,
                "read_text",
                side_effect=FileNotFoundError("no /proc/mounts"),
            ),
        ):
            with self.assertRaisesRegex(restore.RestoreError, "/proc/mounts"):
                restore.inspect_target("/dev/sdb", manifest, allow_file_target=False)

    def test_write_all_handles_short_writes_and_rejects_zero_write(self) -> None:
        class ShortWriter:
            def __init__(self) -> None:
                self.buf = bytearray()

            def write(self, data) -> int:
                chunk = bytes(data[:3])
                self.buf.extend(chunk)
                return len(chunk)

        writer = ShortWriter()
        restore._write_all(writer, b"0123456789")
        self.assertEqual(bytes(writer.buf), b"0123456789")

        class ZeroWriter:
            def write(self, _data) -> int:
                return 0

        with self.assertRaisesRegex(restore.RestoreError, "Short write"):
            restore._write_all(ZeroWriter(), b"abc")

    def test_parses_proc_mounts_for_partitions(self) -> None:
        mounts = (
            "/dev/sda1 /boot/efi vfat rw 0 0\n"
            "/dev/nvme0n1p2 / ext4 rw 0 0\n"
            "/dev/sdb1 /mnt/other ext4 rw 0 0\n"
            "/dev/sdb10 /mnt/ten ext4 rw 0 0\n"
            "/dev/sdbc1 /mnt/unrelated ext4 rw 0 0\n"
        )
        self.assertEqual(
            restore.parse_proc_mounts_for_target(mounts, "/dev/sdb"),
            ["/mnt/other", "/mnt/ten"],
        )
        self.assertEqual(
            restore.parse_proc_mounts_for_target(mounts, "/dev/nvme0n1"),
            ["/"],
        )


class VerifyAndRestoreEndToEndTests(unittest.TestCase):
    def _create_backup(
        self,
        backup_dir: Path,
        part1_data: bytes,
        part2_data: bytes,
        compress_fn,
        chunk_size: int = 1024,
    ) -> dict[str, object]:
        def split_and_write(data: bytes) -> list[dict[str, object]]:
            refs: list[dict[str, object]] = []
            for offset in range(0, len(data), chunk_size):
                refs.append(_write_chunk(backup_dir, data[offset : offset + chunk_size], compress_fn))
            return refs

        manifest = _make_manifest(
            disk_size=65536,
            sector_size=512,
            chunk_size=chunk_size,
            partitions=[
                {
                    "index": 1,
                    "gptPartitionId": PART_GUID_1,
                    "gptTypeId": EFI_TYPE,
                    "name": "EFI",
                    "startOffsetBytes": 20480,
                    "sizeBytes": 8192,
                    "fileSystem": "FAT32",
                    "chunks": split_and_write(part1_data),
                    "contentLengthBytes": len(part1_data),
                },
                {
                    "index": 2,
                    "gptPartitionId": PART_GUID_2,
                    "gptTypeId": WIN_TYPE,
                    "name": "Windows",
                    "startOffsetBytes": 32768,
                    "sizeBytes": 8192,
                    "fileSystem": "NTFS",
                    "chunks": split_and_write(part2_data),
                    "contentLengthBytes": len(part2_data),
                },
            ],
        )
        (backup_dir / "manifest.json").write_text(
            json.dumps(manifest, indent=2), encoding="utf-8"
        )
        return manifest

    def test_verify_uses_cache_and_restores_exact_bytes(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            sentinel = bytes([0xCC]) * 65536
            target_file.write_bytes(sentinel)

            repeated = b"R" * 1024
            part1 = repeated + repeated + (b"E" * 300)
            part2 = repeated + (b"W" * 1024) + (b"Z" * 150)
            self._create_backup(backup_dir, part1, part2, _fake_compress)

            calls: list[int] = []

            def counting_decompress(compressed: bytes, expected_len: int) -> bytes:
                calls.append(expected_len)
                return _fake_decompress(compressed, expected_len)

            verify_result = restore.verify_backup(
                backup_dir, decompressor=counting_decompress
            )
            self.assertTrue(verify_result.is_valid, verify_result.errors)
            self.assertEqual(verify_result.verified_chunks, 6)
            # 6 total chunk refs, but `repeated` appears 3 times -> 4 unique chunks.
            self.assertEqual(len(calls), 4)
            self.assertEqual(verify_result.total_raw_bytes, len(part1) + len(part2))

            result = restore.restore_backup(
                backup_dir=backup_dir,
                target_device=str(target_file),
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=True,
                decompressor=_fake_decompress,
            )
            self.assertFalse(result.sgdisk_executed)
            self.assertTrue(result.readback_verified)
            self.assertEqual(result.restored_partitions, 2)
            self.assertEqual(result.restored_bytes, len(part1) + len(part2))

            restored = target_file.read_bytes()
            self.assertEqual(restored[:20480], sentinel[:20480])
            self.assertEqual(restored[20480 : 20480 + len(part1)], part1)
            self.assertEqual(
                restored[20480 + len(part1) : 20480 + 8192],
                b"\x00" * (8192 - len(part1)),
            )
            self.assertEqual(restored[28672:32768], sentinel[28672:32768])
            self.assertEqual(restored[32768 : 32768 + len(part2)], part2)
            self.assertEqual(
                restored[32768 + len(part2) : 32768 + 8192],
                b"\x00" * (8192 - len(part2)),
            )
            self.assertEqual(restored[40960:], sentinel[40960:])

    def test_verify_detects_corruption_and_missing_chunk(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            part1 = b"A" * 1024
            part2 = b"B" * 1024
            manifest = self._create_backup(backup_dir, part1, part2, _fake_compress)

            p1_hash = manifest["partitions"][0]["chunks"][0]["hash"]  # type: ignore[index]
            p2_hash = manifest["partitions"][1]["chunks"][0]["hash"]  # type: ignore[index]
            p1_path = backup_dir / "chunks" / p1_hash[:2] / f"{p1_hash}.zst"
            p2_path = backup_dir / "chunks" / p2_hash[:2] / f"{p2_hash}.zst"

            # Corrupt 1 byte without changing compressed length.
            corrupted = bytearray(p1_path.read_bytes())
            corrupted[-1] ^= 0xFF
            p1_path.write_bytes(bytes(corrupted))
            p2_path.unlink()

            result = restore.verify_backup(backup_dir, decompressor=_fake_decompress)
            self.assertFalse(result.is_valid)
            combined = " ".join(result.errors)
            self.assertIn("SHA-256 mismatch", combined)
            self.assertIn("missing", combined)

    def test_failed_verify_blocks_restore_before_any_write(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            sentinel = b"\xEE" * 65536
            target_file.write_bytes(sentinel)

            manifest = self._create_backup(
                backup_dir, b"A" * 512, b"B" * 512, _fake_compress
            )
            p1_hash = manifest["partitions"][0]["chunks"][0]["hash"]  # type: ignore[index]
            (backup_dir / "chunks" / p1_hash[:2] / f"{p1_hash}.zst").unlink()

            ran_commands: list[list[str]] = []

            def inspector(
                path: str, _m: restore.BackupManifest, _allow: bool
            ) -> restore.TargetInfo:
                return restore.TargetInfo(
                    path=path,
                    is_block_device=True,
                    size_bytes=65536,
                    gpt_disk_id=DISK_GUID,
                    serial="SER-1",
                    mountpoints=(),
                    logical_sector_size_bytes=512,
                )

            with self.assertRaisesRegex(restore.RestoreError, "verification failed"):
                restore.restore_backup(
                    backup_dir=backup_dir,
                    target_device=str(target_file),
                    confirm_disk_id=DISK_GUID,
                    understood_erase=True,
                    allow_file_target=False,
                    decompressor=_fake_decompress,
                    target_inspector=inspector,
                    command_runner=lambda cmd: ran_commands.append(list(cmd)),
                )
            self.assertEqual(ran_commands, [])
            self.assertEqual(target_file.read_bytes(), sentinel)

    def test_block_device_restore_runs_sgdisk_after_safety_and_verify(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "fake-block.img"
            target_file.write_bytes(b"\x00" * 65536)

            part1 = b"1" * 512
            part2 = b"2" * 512
            self._create_backup(backup_dir, part1, part2, _fake_compress)

            ran_commands: list[list[str]] = []

            def inspector(
                path: str, _m: restore.BackupManifest, _allow: bool
            ) -> restore.TargetInfo:
                return restore.TargetInfo(
                    path=path,
                    is_block_device=True,
                    size_bytes=65536,
                    gpt_disk_id=DISK_GUID,
                    serial="SER-999",
                    mountpoints=(),
                    logical_sector_size_bytes=512,
                )

            result = restore.restore_backup(
                backup_dir=backup_dir,
                target_device=str(target_file),
                confirm_disk_id="SER-999",
                understood_erase=True,
                allow_file_target=False,
                decompressor=_fake_decompress,
                target_inspector=inspector,
                command_runner=lambda cmd: ran_commands.append(list(cmd)),
            )
            self.assertTrue(result.sgdisk_executed)
            self.assertTrue(result.readback_verified)
            self.assertEqual(ran_commands[0], ["sgdisk", "--zap-all", str(target_file)])
            self.assertEqual(
                ran_commands[1],
                ["sgdisk", f"--disk-guid={DISK_GUID}", str(target_file)],
            )
            self.assertEqual(len(ran_commands), 4)
            data = target_file.read_bytes()
            self.assertEqual(data[20480 : 20480 + len(part1)], part1)
            self.assertEqual(data[32768 : 32768 + len(part2)], part2)

    def test_smaller_target_reports_exact_byte_and_sector_deficit(self) -> None:
        target = restore.TargetInfo(
            path="/dev/sdb",
            is_block_device=True,
            size_bytes=100_000,
            gpt_disk_id=DISK_GUID,
            serial="SER-SMALL",
            mountpoints=(),
            logical_sector_size_bytes=512,
        )
        with self.assertRaises(restore.RestoreError) as ctx:
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id="SER-SMALL",
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=101_000,
                required_sector_size_bytes=512,
                target_info=target,
            )
        msg = str(ctx.exception)
        self.assertIn("short by 1000 bytes", msg)
        self.assertIn("2 sectors of 512 bytes", msg)
        self.assertIn("at least 101000 bytes", msg)

        with self.assertRaises(restore.RestoreError) as exact_ctx:
            restore.validate_restore_safety(
                target_device="/dev/sdb",
                confirm_disk_id="SER-SMALL",
                understood_erase=True,
                allow_file_target=False,
                required_size_bytes=100_512,
                required_sector_size_bytes=512,
                target_info=target,
            )
        self.assertIn("1 sector of 512 bytes", str(exact_ctx.exception))

        file_target = restore.TargetInfo(
            path="target.img",
            is_block_device=False,
            size_bytes=100_000,
            gpt_disk_id=DISK_GUID,
            serial="",
            mountpoints=(),
        )
        with self.assertRaises(restore.RestoreError) as bool_ctx:
            restore.validate_restore_safety(
                target_device="target.img",
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=True,
                required_size_bytes=100_512,
                required_sector_size_bytes=True,  # type: ignore[arg-type]
                target_info=file_target,
            )
        self.assertIn("short by 512 bytes", str(bool_ctx.exception))
        self.assertNotIn("sector", str(bool_ctx.exception).split("Drives")[0])

    def test_restore_warns_when_windows_partition_lacks_efi_and_stays_quiet_with_efi(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_no_efi = root / "backup-no-efi"
            backup_no_efi.mkdir()
            manifest_no_efi = self._create_backup(
                backup_no_efi, b"A" * 512, b"B" * 512, _fake_compress
            )
            manifest_no_efi["partitions"][0]["gptTypeId"] = WIN_TYPE  # type: ignore[index]
            (backup_no_efi / "manifest.json").write_text(
                json.dumps(manifest_no_efi), encoding="utf-8"
            )
            target_no_efi = root / "target-no-efi.img"
            target_no_efi.write_bytes(b"\x00" * 65536)

            warnings_no_efi: list[str] = []
            restore.restore_backup(
                backup_dir=backup_no_efi,
                target_device=str(target_no_efi),
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=True,
                decompressor=_fake_decompress,
                on_warning=warnings_no_efi.append,
            )
            self.assertTrue(
                any("without an EFI System Partition" in w for w in warnings_no_efi)
            )

            backup_with_efi = root / "backup-with-efi"
            backup_with_efi.mkdir()
            manifest = self._create_backup(
                backup_with_efi, b"A" * 512, b"B" * 512, _fake_compress
            )
            manifest["partitions"][0]["gptTypeId"] = EFI_TYPE.upper()  # type: ignore[index]
            (backup_with_efi / "manifest.json").write_text(
                json.dumps(manifest), encoding="utf-8"
            )
            target_with_efi = root / "target-with-efi.img"
            target_with_efi.write_bytes(b"\x00" * 65536)

            warnings_with_efi: list[str] = []
            restore.restore_backup(
                backup_dir=backup_with_efi,
                target_device=str(target_with_efi),
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=True,
                decompressor=_fake_decompress,
                on_warning=warnings_with_efi.append,
            )
            self.assertFalse(
                any("without an EFI System Partition" in w for w in warnings_with_efi)
            )

    def test_verify_detects_compressed_size_mismatch_and_directory(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            manifest = self._create_backup(
                backup_dir, b"A" * 512, b"B" * 512, _fake_compress
            )
            p1_hash = manifest["partitions"][0]["chunks"][0]["hash"]  # type: ignore[index]
            p2_hash = manifest["partitions"][1]["chunks"][0]["hash"]  # type: ignore[index]
            p1_path = backup_dir / "chunks" / p1_hash[:2] / f"{p1_hash}.zst"
            p2_path = backup_dir / "chunks" / p2_hash[:2] / f"{p2_hash}.zst"

            p1_path.write_bytes(p1_path.read_bytes() + b"extra")
            p2_path.unlink()
            p2_path.mkdir()

            result = restore.verify_backup(backup_dir, decompressor=_fake_decompress)
            self.assertFalse(result.is_valid)
            combined = " ".join(result.errors)
            self.assertIn("compressed size mismatch", combined)
            self.assertIn("directory", combined)

    def test_verify_rejects_duplicate_hash_metadata_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            backup_dir = Path(tmp) / "backup"
            backup_dir.mkdir()
            raw = b"X" * 512
            ref = _write_chunk(backup_dir, raw, _fake_compress)
            bad_ref = {
                "hash": ref["hash"],
                "rawLength": 512,
                "compressedLength": int(ref["compressedLength"]) + 1,  # type: ignore[arg-type]
            }
            manifest = _make_manifest(
                disk_size=32768,
                chunk_size=1024,
                partitions=[
                    {
                        "index": 1,
                        "gptPartitionId": PART_GUID_1,
                        "gptTypeId": WIN_TYPE,
                        "name": "P1",
                        "startOffsetBytes": 4096,
                        "sizeBytes": 4096,
                        "fileSystem": "NTFS",
                        "chunks": [ref, bad_ref],
                        "contentLengthBytes": 1024,
                    }
                ],
            )
            (backup_dir / "manifest.json").write_text(
                json.dumps(manifest), encoding="utf-8"
            )
            result = restore.verify_backup(backup_dir, decompressor=_fake_decompress)
            self.assertFalse(result.is_valid)
            self.assertIn("metadata mismatch", " ".join(result.errors))

    def test_verify_rejects_symlink_escaping_backup_dir(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            outside_file = root / "outside.zst"
            outside_dir = root / "outside-dir"
            outside_dir.mkdir()
            raw = b"S" * 512
            outside_file.write_bytes(_fake_compress(raw))
            digest = _sha256(raw)
            chunk_dir = backup_dir / "chunks" / digest[:2]
            chunk_dir.mkdir(parents=True)
            link_path = chunk_dir / f"{digest}.zst"
            try:
                os.symlink(outside_file, link_path)
            except (OSError, NotImplementedError) as exc:
                self.skipTest(f"Symlinks not permitted on this host: {exc}")

            with self.assertRaisesRegex(restore.RestoreError, "escapes backup"):
                restore.get_chunk_path(backup_dir, digest)

            link_path.unlink()
            chunk_dir.rmdir()
            os.symlink(outside_dir, chunk_dir, target_is_directory=True)
            with self.assertRaisesRegex(restore.RestoreError, "escapes backup"):
                restore.get_chunk_path(backup_dir, digest)

            chunk_dir.unlink()
            (backup_dir / "chunks").rmdir()
            os.symlink(outside_dir, backup_dir / "chunks", target_is_directory=True)
            with self.assertRaisesRegex(restore.RestoreError, "escapes backup"):
                restore.get_chunk_path(backup_dir, digest)

    def test_decompressor_kills_process_on_read_error(self) -> None:
        fake_proc = mock.MagicMock()
        fake_proc.stdin = io.BytesIO()
        fake_proc.stderr = io.BytesIO()
        fake_proc.stdout = mock.MagicMock()
        fake_proc.stdout.read.side_effect = OSError("boom")
        fake_proc.wait.return_value = -9

        with mock.patch.object(restore.subprocess, "Popen", return_value=fake_proc):
            decompressor = restore.make_zstd_decompressor("zstd")
            with self.assertRaises(OSError):
                decompressor(b"abc", 64)
        fake_proc.kill.assert_called_once()

    def test_missing_zstd_binary_reports_clear_error(self) -> None:
        decompressor = restore.make_zstd_decompressor("definitely-missing-zstd-binary")
        with self.assertRaisesRegex(restore.RestoreError, "was not found"):
            decompressor(b"abc", 10)

    def test_bounded_zstd_decompressor_rejects_oversized_output(self) -> None:
        if ZSTD_BIN is None:
            self.skipTest("zstd CLI not installed on this host")
        compressed = _zstd_compress(b"Z" * 1024)
        decompressor = restore.make_zstd_decompressor(ZSTD_BIN)
        with self.assertRaisesRegex(restore.RestoreError, "exceeded expected length"):
            decompressor(compressed, 512)

    def test_real_zstd_cli_round_trip_and_plan_cli(self) -> None:
        if ZSTD_BIN is None:
            self.skipTest("zstd CLI not installed on this host")
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target-zstd.img"
            target_file.write_bytes(b"\x00" * 65536)

            part1 = bytes(range(256)) * 5
            part2 = b"Stilldisk-recovery-check!" * 30
            self._create_backup(backup_dir, part1, part2, _zstd_compress)

            stdout = io.StringIO()
            stderr = io.StringIO()
            with redirect_stdout(stdout), redirect_stderr(stderr):
                rc = restore.main(["verify", str(backup_dir), "--zstd-bin", ZSTD_BIN])
            self.assertEqual(rc, 0, stderr.getvalue())

            stdout = io.StringIO()
            with redirect_stdout(stdout):
                rc = restore.main(
                    ["plan", str(backup_dir), "--target-device", "/dev/sdb", "--json"]
                )
            self.assertEqual(rc, 0)
            plan = json.loads(stdout.getvalue())
            self.assertEqual(len(plan["partitions"]), 2)
            self.assertEqual(plan["sgdiskCommands"][0], ["sgdisk", "--zap-all", "/dev/sdb"])

            stdout = io.StringIO()
            stderr = io.StringIO()
            with redirect_stdout(stdout), redirect_stderr(stderr):
                rc = restore.main(
                    [
                        "restore",
                        str(backup_dir),
                        "--target-device",
                        str(target_file),
                        "--confirm-disk-id",
                        DISK_GUID,
                        "--i-understand-this-erases-target",
                        "--allow-file-target",
                        "--zstd-bin",
                        ZSTD_BIN,
                    ]
                )
            self.assertEqual(rc, 0, stderr.getvalue())
            data = target_file.read_bytes()
            self.assertEqual(data[20480 : 20480 + len(part1)], part1)
            self.assertEqual(data[32768 : 32768 + len(part2)], part2)

    def test_real_zstd_cli_rejects_corrupt_frame(self) -> None:
        if ZSTD_BIN is None:
            self.skipTest("zstd CLI not installed on this host")
        decompressor = restore.make_zstd_decompressor(ZSTD_BIN)
        with self.assertRaisesRegex(restore.RestoreError, "decompression failed"):
            decompressor(b"not-a-valid-zstd-frame", 128)

    def test_readback_catches_one_bit_silent_flip_in_chunk(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)

            self._create_backup(backup_dir, b"A" * 1024, b"B" * 512, _fake_compress)
            real_open = open
            flipped = False

            class FlippingWriter:
                def __init__(self, inner) -> None:
                    self._inner = inner

                def __enter__(self):
                    return self

                def __exit__(self, *args):
                    return self._inner.__exit__(*args)

                def seek(self, offset: int) -> int:
                    return self._inner.seek(offset)

                def write(self, data) -> int:
                    nonlocal flipped
                    raw = bytes(data)
                    if not flipped and raw:
                        mutated = bytearray(raw)
                        mutated[17] ^= 0x01
                        raw = bytes(mutated)
                        flipped = True
                    return self._inner.write(raw)

                def flush(self) -> None:
                    self._inner.flush()

                def fileno(self) -> int:
                    return self._inner.fileno()

            def patched_open(path, mode="r", *args, **kwargs):
                handle = real_open(path, mode, *args, **kwargs)
                if Path(path) == target_file and mode == "r+b":
                    return FlippingWriter(handle)
                return handle

            with mock.patch("builtins.open", side_effect=patched_open):
                with self.assertRaisesRegex(
                    restore.RestoreError, "Read-back verification failed.*SHA-256 mismatch"
                ):
                    restore.restore_backup(
                        backup_dir=backup_dir,
                        target_device=str(target_file),
                        confirm_disk_id=DISK_GUID,
                        understood_erase=True,
                        allow_file_target=True,
                        decompressor=_fake_decompress,
                    )
            self.assertTrue(flipped)

    def test_readback_catches_nonzero_byte_in_zero_filled_tail(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)

            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)
            manifest = restore.load_manifest(backup_dir)

            # First restore cleanly.
            restore.restore_backup(
                backup_dir=backup_dir,
                target_device=str(target_file),
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=True,
                decompressor=_fake_decompress,
            )

            # Flip 1 byte in partition 1's zero-filled tail.
            data = bytearray(target_file.read_bytes())
            tail_offset = 20480 + 512 + 123
            data[tail_offset] = 0x01
            target_file.write_bytes(bytes(data))

            with open(target_file, "rb", buffering=0) as reader:
                with self.assertRaisesRegex(
                    restore.RestoreError,
                    f"non-zero byte 0x01 detected in zero-filled tail at offset {tail_offset}",
                ):
                    restore.verify_restored_target(reader, manifest)

    def test_readback_catches_premature_eof_and_handles_short_reads(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)

            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)
            manifest = restore.load_manifest(backup_dir)

            restore.restore_backup(
                backup_dir=backup_dir,
                target_device=str(target_file),
                confirm_disk_id=DISK_GUID,
                understood_erase=True,
                allow_file_target=True,
                decompressor=_fake_decompress,
            )

            # Short reads (13 bytes at a time) should still succeed.
            class ShortReader:
                def __init__(self, payload: bytes) -> None:
                    self._payload = payload
                    self._pos = 0

                def seek(self, offset: int) -> int:
                    self._pos = offset
                    return self._pos

                def read(self, n: int) -> bytes:
                    take = min(n, 13)
                    out = self._payload[self._pos : self._pos + take]
                    self._pos += len(out)
                    return out

            full_bytes = target_file.read_bytes()
            verified = restore.verify_restored_target(ShortReader(full_bytes), manifest)
            self.assertEqual(verified, 1024)

            # Truncated mid-chunk -> premature EOF.
            with self.assertRaisesRegex(restore.RestoreError, "premature EOF"):
                restore.verify_restored_target(ShortReader(full_bytes[: 20480 + 100]), manifest)

            # Truncated in zero-filled tail -> premature EOF.
            with self.assertRaisesRegex(restore.RestoreError, "premature EOF in zero-filled tail"):
                restore.verify_restored_target(ShortReader(full_bytes[: 20480 + 1000]), manifest)

    def test_skip_readback_verify_warns_and_sets_false(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)

            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)

            stdout = io.StringIO()
            stderr = io.StringIO()
            with (
                mock.patch.object(
                    restore, "make_zstd_decompressor", return_value=_fake_decompress
                ),
                mock.patch.object(
                    restore,
                    "verify_restored_target",
                    side_effect=AssertionError("read-back should have been skipped"),
                ),
                redirect_stdout(stdout),
                redirect_stderr(stderr),
            ):
                rc = restore.main(
                    [
                        "restore",
                        str(backup_dir),
                        "--target-device",
                        str(target_file),
                        "--confirm-disk-id",
                        DISK_GUID,
                        "--i-understand-this-erases-target",
                        "--allow-file-target",
                        "--skip-readback-verify",
                        "--json",
                    ]
                )

            self.assertEqual(rc, 0)
            payload = json.loads(stdout.getvalue())
            self.assertFalse(payload["readbackVerified"])
            self.assertIn("WARNING", stderr.getvalue())
            self.assertIn("--skip-readback-verify", stderr.getvalue())

    def test_mid_restore_chunk_corruption_fails_loudly(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)

            manifest = self._create_backup(
                backup_dir, b"A" * 512, b"B" * 512, _fake_compress
            )
            p1_hash = manifest["partitions"][0]["chunks"][0]["hash"]  # type: ignore[index]
            p1_path = backup_dir / "chunks" / p1_hash[:2] / f"{p1_hash}.zst"

            real_verify = restore.verify_backup

            def corrupt_after_verify(bdir: Path, decompressor=None, manifest=None):
                res = real_verify(bdir, decompressor=decompressor, manifest=manifest)
                corrupted = bytearray(p1_path.read_bytes())
                corrupted[-1] ^= 0x01
                p1_path.write_bytes(bytes(corrupted))
                return res

            with mock.patch.object(restore, "verify_backup", side_effect=corrupt_after_verify):
                with self.assertRaisesRegex(restore.RestoreError, "SHA-256 mismatch"):
                    restore.restore_backup(
                        backup_dir=backup_dir,
                        target_device=str(target_file),
                        confirm_disk_id=DISK_GUID,
                        understood_erase=True,
                        allow_file_target=True,
                        decompressor=_fake_decompress,
                    )

    def test_enospc_mid_write_fails_loudly(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)

            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)
            real_open = open
            calls = 0

            class FailingWriter:
                def __init__(self, inner) -> None:
                    self._inner = inner

                def __enter__(self):
                    return self

                def __exit__(self, *args):
                    return self._inner.__exit__(*args)

                def seek(self, offset: int) -> int:
                    return self._inner.seek(offset)

                def write(self, data) -> int:
                    nonlocal calls
                    calls += 1
                    if calls == 2:
                        raise OSError(errno.ENOSPC, "No space left on device")
                    return self._inner.write(data)

                def flush(self) -> None:
                    self._inner.flush()

                def fileno(self) -> int:
                    return self._inner.fileno()

            def patched_open(path, mode="r", *args, **kwargs):
                handle = real_open(path, mode, *args, **kwargs)
                if Path(path) == target_file and mode == "r+b":
                    return FailingWriter(handle)
                return handle

            with mock.patch("builtins.open", side_effect=patched_open):
                with self.assertRaisesRegex(restore.RestoreError, "No space left on device"):
                    restore.restore_backup(
                        backup_dir=backup_dir,
                        target_device=str(target_file),
                        confirm_disk_id=DISK_GUID,
                        understood_erase=True,
                        allow_file_target=True,
                        decompressor=_fake_decompress,
                    )

    def test_manifest_swap_toctou_fails_loudly(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            sentinel = b"\xDD" * 65536
            target_file.write_bytes(sentinel)

            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)
            manifest_path = backup_dir / "manifest.json"
            real_verify = restore.verify_backup

            def swap_manifest_after_verify(bdir: Path, decompressor=None, manifest=None):
                res = real_verify(bdir, decompressor=decompressor, manifest=manifest)
                manifest_data = json.loads(manifest_path.read_text(encoding="utf-8"))
                manifest_data["backupId"] = "swapped-backup-id"
                manifest_path.write_text(json.dumps(manifest_data), encoding="utf-8")
                return res

            ran_commands: list[list[str]] = []

            def inspector(
                path: str, _m: restore.BackupManifest, _allow: bool
            ) -> restore.TargetInfo:
                return restore.TargetInfo(
                    path=path,
                    is_block_device=True,
                    size_bytes=65536,
                    gpt_disk_id=DISK_GUID,
                    serial="SER-TOCTOU",
                    mountpoints=(),
                    logical_sector_size_bytes=512,
                )

            with mock.patch.object(
                restore, "verify_backup", side_effect=swap_manifest_after_verify
            ):
                with self.assertRaisesRegex(
                    restore.RestoreError, "manifest.json changed during restore"
                ):
                    restore.restore_backup(
                        backup_dir=backup_dir,
                        target_device=str(target_file),
                        confirm_disk_id="SER-TOCTOU",
                        understood_erase=True,
                        allow_file_target=False,
                        decompressor=_fake_decompress,
                        target_inspector=inspector,
                        command_runner=lambda cmd: ran_commands.append(list(cmd)),
                    )
            self.assertEqual(ran_commands, [])
            self.assertEqual(target_file.read_bytes(), sentinel)

    def test_run_command_raises_on_nonzero_and_oserror(self) -> None:
        fake_fail = mock.MagicMock(returncode=2, stdout="", stderr="sgdisk error")
        with mock.patch.object(restore.subprocess, "run", return_value=fake_fail):
            with self.assertRaisesRegex(restore.RestoreError, "exit code 2: sgdisk error"):
                restore._run_command(["sgdisk", "--zap-all", "/dev/sdb"])

        with mock.patch.object(
            restore.subprocess, "run", side_effect=PermissionError("denied")
        ):
            with self.assertRaisesRegex(restore.RestoreError, "Failed to execute command"):
                restore._run_command(["sgdisk", "--zap-all", "/dev/sdb"])

    def test_block_device_restore_runs_sgdisk_attributes_after_new(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "fake-block-attrs.img"
            target_file.write_bytes(b"\x00" * 65536)

            chunk_ref = _write_chunk(backup_dir, b"R" * 512, _fake_compress)
            manifest = _make_manifest(
                disk_size=65536,
                sector_size=512,
                chunk_size=1024,
                partitions=[
                    {
                        "index": 4,
                        "gptPartitionId": PART_GUID_4,
                        "gptTypeId": REC_TYPE,
                        "gptAttributes": "0x8000000000000001",
                        "name": "Recovery",
                        "startOffsetBytes": 20480,
                        "sizeBytes": 4096,
                        "fileSystem": "NTFS",
                        "chunks": [chunk_ref],
                        "contentLengthBytes": 512,
                    }
                ],
            )
            (backup_dir / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")

            ran_commands: list[list[str]] = []

            def inspector(
                path: str, _m: restore.BackupManifest, _allow: bool
            ) -> restore.TargetInfo:
                return restore.TargetInfo(
                    path=path,
                    is_block_device=True,
                    size_bytes=65536,
                    gpt_disk_id=DISK_GUID,
                    serial="SER-ATTRS",
                    mountpoints=(),
                    logical_sector_size_bytes=512,
                )

            result = restore.restore_backup(
                backup_dir=backup_dir,
                target_device=str(target_file),
                confirm_disk_id="SER-ATTRS",
                understood_erase=True,
                allow_file_target=False,
                decompressor=_fake_decompress,
                target_inspector=inspector,
                command_runner=lambda cmd: ran_commands.append(list(cmd)),
            )
            self.assertTrue(result.sgdisk_executed)
            self.assertTrue(result.readback_verified)
            self.assertEqual(len(ran_commands), 4)
            self.assertTrue(any(arg.startswith("--new=4:") for arg in ran_commands[2]))
            self.assertEqual(
                ran_commands[3],
                [
                    "sgdisk",
                    "--attributes=4:set:0",
                    "--attributes=4:set:63",
                    str(target_file),
                ],
            )

    def test_verify_restored_target_edge_cases(self) -> None:
        raw = b"Z" * 512
        digest = _sha256(raw)

        # Case 1: content_length_bytes == size_bytes (zero tail)
        m_exact = restore._manifest_from_dict(
            _make_manifest(
                disk_size=65536,
                chunk_size=1024,
                partitions=[
                    {
                        "index": 1,
                        "gptPartitionId": PART_GUID_1,
                        "gptTypeId": WIN_TYPE,
                        "name": "Exact",
                        "startOffsetBytes": 4096,
                        "sizeBytes": 512,
                        "fileSystem": "NTFS",
                        "chunks": [{"hash": digest, "rawLength": 512, "compressedLength": 516}],
                        "contentLengthBytes": 512,
                    }
                ],
            )
        )
        buf = bytearray(8192)
        buf[4096 : 4096 + 512] = raw
        self.assertEqual(restore.verify_restored_target(io.BytesIO(buf), m_exact), 512)

        # Case 2: size_bytes == 0 / empty chunks
        m_empty = restore._manifest_from_dict(
            _make_manifest(
                disk_size=65536,
                chunk_size=1024,
                partitions=[
                    {
                        "index": 1,
                        "gptPartitionId": PART_GUID_1,
                        "gptTypeId": WIN_TYPE,
                        "name": "Empty",
                        "startOffsetBytes": 4096,
                        "sizeBytes": 0,
                        "fileSystem": "RAW",
                        "chunks": [],
                        "contentLengthBytes": 0,
                    }
                ],
            )
        )
        self.assertEqual(restore.verify_restored_target(io.BytesIO(b"\x00" * 8192), m_empty), 0)

        # Case 3: multi-block tail corruption in block 2+ (patch block size to 16)
        m_tail = restore._manifest_from_dict(
            _make_manifest(
                disk_size=65536,
                chunk_size=1024,
                partitions=[
                    {
                        "index": 1,
                        "gptPartitionId": PART_GUID_1,
                        "gptTypeId": WIN_TYPE,
                        "name": "Tail",
                        "startOffsetBytes": 0,
                        "sizeBytes": 64,
                        "fileSystem": "RAW",
                        "chunks": [],
                        "contentLengthBytes": 0,
                    }
                ],
            )
        )
        tail_buf = bytearray(64)
        tail_buf[35] = 0x42  # 3rd block when _ZERO_FILL_BLOCK_SIZE == 16
        with mock.patch.object(restore, "_ZERO_FILL_BLOCK_SIZE", 16):
            with self.assertRaisesRegex(
                restore.RestoreError,
                "non-zero byte 0x42 detected in zero-filled tail at offset 35",
            ):
                restore.verify_restored_target(io.BytesIO(tail_buf), m_tail)

        # Case 4: seek() returning wrong offset
        class BadSeekReader:
            def seek(self, _offset: int) -> int:
                return 0

            def read(self, _n: int) -> bytes:
                return b""

        with self.assertRaisesRegex(restore.RestoreError, "seek landed at offset 0"):
            restore.verify_restored_target(BadSeekReader(), m_exact)

        # Case 5: read() returning None in chunk and in tail
        class NoneReader:
            def seek(self, offset: int) -> int:
                return offset

            def read(self, _n: int):
                return None

        with self.assertRaisesRegex(restore.RestoreError, "non-blocking read returned no data"):
            restore.verify_restored_target(NoneReader(), m_exact)
        with self.assertRaisesRegex(restore.RestoreError, "non-blocking read returned no data in tail"):
            restore.verify_restored_target(NoneReader(), m_tail)

        # Case 6: oversized read (> requested) in chunk and in tail
        class OversizedReader:
            def seek(self, offset: int) -> int:
                return offset

            def read(self, n: int) -> bytes:
                return b"\x00" * (n + 5)

        with self.assertRaisesRegex(restore.RestoreError, "when at most"):
            restore.verify_restored_target(OversizedReader(), m_exact)
        with self.assertRaisesRegex(restore.RestoreError, "when at most"):
            restore.verify_restored_target(OversizedReader(), m_tail)

    def test_write_loop_rejects_bad_seek_offset(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)
            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)

            real_open = open

            class BadSeekWriter:
                def __init__(self, inner) -> None:
                    self._inner = inner

                def __enter__(self):
                    return self

                def __exit__(self, *args):
                    return self._inner.__exit__(*args)

                def seek(self, _offset: int) -> int:
                    return 99

                def write(self, data) -> int:
                    return self._inner.write(data)

                def flush(self) -> None:
                    self._inner.flush()

                def fileno(self) -> int:
                    return self._inner.fileno()

            def patched_open(path, mode="r", *args, **kwargs):
                handle = real_open(path, mode, *args, **kwargs)
                if Path(path) == target_file and mode == "r+b":
                    return BadSeekWriter(handle)
                return handle

            with mock.patch("builtins.open", side_effect=patched_open):
                with self.assertRaisesRegex(
                    restore.RestoreError, "seek landed at offset 99, expected 20480"
                ):
                    restore.restore_backup(
                        backup_dir=backup_dir,
                        target_device=str(target_file),
                        confirm_disk_id=DISK_GUID,
                        understood_erase=True,
                        allow_file_target=True,
                        decompressor=_fake_decompress,
                    )

    def test_verify_backup_uses_passed_manifest_over_disk(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            backup_dir = Path(tmp) / "backup"
            backup_dir.mkdir()
            chunk_ref = _write_chunk(backup_dir, b"P" * 512, _fake_compress)
            manifest_dict = _make_manifest(
                disk_size=65536,
                chunk_size=1024,
                partitions=[
                    {
                        "index": 1,
                        "gptPartitionId": PART_GUID_1,
                        "gptTypeId": WIN_TYPE,
                        "name": "P1",
                        "startOffsetBytes": 4096,
                        "sizeBytes": 4096,
                        "fileSystem": "NTFS",
                        "chunks": [chunk_ref],
                        "contentLengthBytes": 512,
                    }
                ],
            )
            passed_manifest = restore._manifest_from_dict(manifest_dict)
            # Corrupt manifest on disk; verify_backup must verify passed_manifest directly.
            (backup_dir / "manifest.json").write_text("{not valid json", encoding="utf-8")

            res = restore.verify_backup(
                backup_dir,
                decompressor=_fake_decompress,
                manifest=passed_manifest,
            )
            self.assertTrue(res.is_valid, res.errors)
            self.assertEqual(res.verified_chunks, 1)

    def test_restore_json_readback_verified_true(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)
            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)

            stdout = io.StringIO()
            stderr = io.StringIO()
            with (
                mock.patch.object(
                    restore, "make_zstd_decompressor", return_value=_fake_decompress
                ),
                redirect_stdout(stdout),
                redirect_stderr(stderr),
            ):
                rc = restore.main(
                    [
                        "restore",
                        str(backup_dir),
                        "--target-device",
                        str(target_file),
                        "--confirm-disk-id",
                        DISK_GUID,
                        "--i-understand-this-erases-target",
                        "--allow-file-target",
                        "--json",
                    ]
                )
            self.assertEqual(rc, 0, stderr.getvalue())
            payload = json.loads(stdout.getvalue())
            self.assertTrue(payload["readbackVerified"])
            self.assertEqual(stderr.getvalue(), "")

    def test_skip_readback_warning_not_emitted_when_safety_gate_fails(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)
            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)

            stderr = io.StringIO()
            with redirect_stderr(stderr):
                rc = restore.main(
                    [
                        "restore",
                        str(backup_dir),
                        "--target-device",
                        str(target_file),
                        "--confirm-disk-id",
                        "wrong-disk-id",
                        "--i-understand-this-erases-target",
                        "--allow-file-target",
                        "--skip-readback-verify",
                    ]
                )
            self.assertEqual(rc, 1)
            self.assertNotIn("WARNING:", stderr.getvalue())

    def test_posix_fadvise_oserror_emits_warning(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            backup_dir = root / "backup"
            backup_dir.mkdir()
            target_file = root / "target.img"
            target_file.write_bytes(b"\x00" * 65536)
            self._create_backup(backup_dir, b"A" * 512, b"B" * 512, _fake_compress)

            warnings: list[str] = []
            with (
                mock.patch.object(restore.sys, "platform", "linux"),
                mock.patch.object(
                    restore.os,
                    "POSIX_FADV_DONTNEED",
                    4,
                    create=True,
                ),
                mock.patch.object(
                    restore.os,
                    "posix_fadvise",
                    side_effect=OSError("unsupported"),
                    create=True,
                ),
            ):
                result = restore.restore_backup(
                    backup_dir=backup_dir,
                    target_device=str(target_file),
                    confirm_disk_id=DISK_GUID,
                    understood_erase=True,
                    allow_file_target=True,
                    decompressor=_fake_decompress,
                    on_warning=warnings.append,
                )
            self.assertTrue(result.readback_verified)
            self.assertEqual(len(warnings), 1)
            self.assertIn("posix_fadvise", warnings[0])
            self.assertIn("unsupported", warnings[0])


if __name__ == "__main__":
    unittest.main()
