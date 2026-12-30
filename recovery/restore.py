#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Minimal recovery verifier, planner, and restorer for Stilldisk backups.

Uses only the Python 3.12+ standard library. Decompresses Zstandard chunks
through the `zstd` CLI unless the caller injects a custom decompressor.
"""

from __future__ import annotations

import argparse
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import threading
from typing import Any, Callable, Sequence
import uuid

SUPPORTED_SCHEMA_VERSION = 1
MANIFEST_FILENAME = "manifest.json"
CHUNKS_DIRNAME = "chunks"

_LOWER_HEX = frozenset("0123456789abcdef")
_HASH_RE = re.compile(r"\A[0-9a-f]{64}\Z")
_GUID_RE = re.compile(
    r"\A[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-"
    r"[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\Z"
)
_ZERO_GUID = uuid.UUID(int=0)

_PLACEHOLDER_SERIALS = frozenset(
    {
        "N/A",
        "NA",
        "NONE",
        "UNKNOWN",
        "DEFAULT STRING",
        "NOT SPECIFIED",
        "TO BE FILLED BY O.E.M.",
        "INVALID",
    }
)

_EFI_TYPE_GUID = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"
_WINDOWS_BASIC_DATA_GUID = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"

# Well-known GPT partition type GUIDs mapped to sgdisk 4-hex codes.
_GPT_TYPE_CODES: dict[str, str] = {
    _EFI_TYPE_GUID: "ef00",  # EFI System Partition
    "e3c9e316-0b5c-4db8-817d-f92df00215ae": "0c01",  # Microsoft Reserved (MSR)
    _WINDOWS_BASIC_DATA_GUID: "0700",  # Microsoft Basic Data (Windows)
    "de94bba4-06d1-4d40-a16a-bfd50179d6ac": "2700",  # Windows Recovery Environment
    "0fc63daf-8483-4772-8e79-3d69d8477de4": "8300",  # Linux filesystem
}

_DECOMPRESS_READ_SIZE = 65536
_STDERR_LIMIT_BYTES = 4096
_MAX_MANIFEST_BYTES = 64 * 1024 * 1024
_GPT_MAX_PARTITIONS = 128
_GPT_ENTRY_SIZE_BYTES = 128
_GPT_NAME_MAX_UTF16_BYTES = 72
_GPT_ATTRIBUTES_MAX = 0xFFFFFFFFFFFFFFFF
_GPT_ATTRIBUTES_HEX_RE = re.compile(r"\A0[xX][0-9a-fA-F]{1,16}\Z")
_ZERO_FILL_BLOCK_SIZE = 1024 * 1024
_PHYSICAL_DRIVE_RE = re.compile(r"\A(?:\\\\\.\\)?PhysicalDrive\d+\Z", re.IGNORECASE)

Decompressor = Callable[[bytes, int], bytes]


class RestoreError(Exception):
    """Raised when validation, verification, safety checks, or restore fails."""


@dataclass(frozen=True)
class DiskInfo:
    size_bytes: int
    sector_size_bytes: int
    gpt_disk_id: str
    model: str


@dataclass(frozen=True)
class ChunkRef:
    hash: str
    raw_length: int
    compressed_length: int


@dataclass(frozen=True)
class PartitionInfo:
    index: int
    gpt_partition_id: str
    gpt_type_id: str
    name: str
    start_offset_bytes: int
    size_bytes: int
    file_system: str
    chunks: tuple[ChunkRef, ...]
    content_length_bytes: int
    gpt_attributes: int = 0


@dataclass(frozen=True)
class BackupManifest:
    schema_version: int
    backup_id: str
    created_utc: str
    disk: DiskInfo
    partitions: tuple[PartitionInfo, ...]
    chunk_size_bytes: int


@dataclass(frozen=True)
class VerificationResult:
    is_valid: bool
    errors: tuple[str, ...]
    verified_chunks: int
    total_raw_bytes: int


@dataclass(frozen=True)
class TargetInfo:
    path: str
    is_block_device: bool
    size_bytes: int
    gpt_disk_id: str
    serial: str
    mountpoints: tuple[str, ...]
    logical_sector_size_bytes: int | None = None


@dataclass(frozen=True)
class RestorePlan:
    backup_id: str
    target_device: str
    disk_size_bytes: int
    sector_size_bytes: int
    gpt_disk_id: str
    sgdisk_commands: tuple[tuple[str, ...], ...]
    partitions: tuple[dict[str, Any], ...]


@dataclass(frozen=True)
class RestoreResult:
    target_device: str
    verified_chunks: int
    restored_partitions: int
    restored_bytes: int
    sgdisk_commands: tuple[tuple[str, ...], ...]
    sgdisk_executed: bool
    readback_verified: bool = False


def _is_strict_int(value: Any) -> bool:
    return isinstance(value, int) and not isinstance(value, bool)


def _parse_gpt_attributes(value: Any) -> int | None:
    """Parse optional GPT partition attributes into uint64, or None if invalid."""
    if value is None:
        return 0
    if _is_strict_int(value):
        if 0 <= value <= _GPT_ATTRIBUTES_MAX:
            return value
        return None
    if isinstance(value, str) and _GPT_ATTRIBUTES_HEX_RE.match(value) is not None:
        return int(value, 16)
    return None


def is_valid_hash(value: Any) -> bool:
    """Return True only for exactly 64 lowercase ASCII hex characters."""
    if not isinstance(value, str) or len(value) != 64:
        return False
    return _HASH_RE.match(value) is not None and all(ch in _LOWER_HEX for ch in value)


def _parse_guid(value: Any) -> uuid.UUID | None:
    if not isinstance(value, str):
        return None
    text = value.strip()
    if _GUID_RE.match(text) is None:
        return None
    try:
        return uuid.UUID(text)
    except ValueError:
        return None


def _is_usable_gpt_disk_id(value: str | None) -> bool:
    parsed = _parse_guid(value)
    return parsed is not None and parsed != _ZERO_GUID


def max_compressed_length(raw_length: int) -> int:
    """Return upper bound matching ZSTD_compressBound(raw_length)."""
    if raw_length <= 0:
        raise RestoreError("rawLength must be greater than zero.")
    margin = 0 if raw_length >= 128 * 1024 else (128 * 1024 - raw_length) >> 11
    return raw_length + (raw_length >> 8) + margin


def _is_usable_serial(value: str | None) -> bool:
    if not value or not value.strip():
        return False
    trimmed = value.strip()
    if trimmed.upper() in _PLACEHOLDER_SERIALS:
        return False
    return any(ch not in ("0", "-", " ", ":") for ch in trimmed)


def _is_valid_utc_iso8601(value: Any) -> bool:
    if not isinstance(value, str) or not value.strip():
        return False
    text = value.strip()
    if text != value:
        return False
    try:
        parsed = datetime.fromisoformat(text)
    except ValueError:
        return False
    if parsed.tzinfo is None or parsed.utcoffset() != timedelta(0):
        return False
    # Reject .NET DateTimeOffset.MinValue (default unset value).
    dotnet_default = datetime(1, 1, 1, 0, 0, 0, tzinfo=timezone.utc)
    if parsed == dotnet_default:
        return False
    return True


def validate_chunk_hash(chunk_hash: Any) -> str:
    if not is_valid_hash(chunk_hash):
        raise RestoreError(
            f"Invalid chunk hash {chunk_hash!r}. Expected 64 lowercase hex characters."
        )
    return chunk_hash


def get_chunk_path(backup_dir: Path, chunk_hash: str) -> Path:
    """Resolve a chunk path and reject any path or symlink escaping backup_dir."""
    valid_hash = validate_chunk_hash(chunk_hash)
    backup_root = backup_dir.resolve()
    chunks_root_raw = backup_dir / CHUNKS_DIRNAME
    chunks_root = chunks_root_raw.resolve(strict=False)
    if not chunks_root.is_relative_to(backup_root):
        raise RestoreError(f"Chunks directory escapes backup directory: {chunks_root_raw}")

    chunk_subdir_raw = chunks_root_raw / valid_hash[:2]
    chunk_subdir = chunk_subdir_raw.resolve(strict=False)
    if not chunk_subdir.is_relative_to(chunks_root) or not chunk_subdir.is_relative_to(backup_root):
        raise RestoreError(f"Chunk subdirectory escapes backup directory: {chunk_subdir_raw}")

    chunk_path = chunk_subdir_raw / f"{valid_hash}.zst"
    resolved = chunk_path.resolve(strict=False)
    if not resolved.is_relative_to(chunks_root) or not resolved.is_relative_to(backup_root):
        raise RestoreError(f"Chunk path escapes backup directory: {chunk_path}")
    return chunk_path


def validate_manifest_data(data: Any) -> list[str]:
    """Validate a decoded manifest.json object against Stilldisk.Format v1 rules."""
    errors: list[str] = []

    if not isinstance(data, dict):
        return ["Manifest root must be a JSON object."]

    schema_version = data.get("schemaVersion")
    if not _is_strict_int(schema_version):
        errors.append("schemaVersion must be an integer.")
    elif schema_version != SUPPORTED_SCHEMA_VERSION:
        errors.append(
            f"Unsupported schemaVersion {schema_version}. "
            f"Expected {SUPPORTED_SCHEMA_VERSION}."
        )

    backup_id = data.get("backupId")
    if not isinstance(backup_id, str) or not backup_id.strip():
        errors.append("backupId must not be empty.")

    created_utc = data.get("createdUtc")
    if not _is_valid_utc_iso8601(created_utc):
        errors.append("createdUtc must be a non-empty UTC ISO-8601 timestamp.")

    chunk_size = data.get("chunkSizeBytes")
    valid_chunk_size = _is_strict_int(chunk_size) and chunk_size > 0
    if not valid_chunk_size:
        errors.append("chunkSizeBytes must be an integer greater than zero.")

    disk = data.get("disk")
    if not isinstance(disk, dict):
        errors.append("disk must be a JSON object.")
        return errors

    disk_size = disk.get("sizeBytes")
    valid_disk_size = _is_strict_int(disk_size) and disk_size >= 0
    if not valid_disk_size:
        errors.append("disk.sizeBytes must be a non-negative integer.")

    sector_size = disk.get("sectorSizeBytes")
    if not _is_strict_int(sector_size) or sector_size <= 0:
        errors.append("disk.sectorSizeBytes must be an integer greater than zero.")

    if not isinstance(disk.get("gptDiskId"), str):
        errors.append("disk.gptDiskId must be a string.")

    if not isinstance(disk.get("model"), str):
        errors.append("disk.model must be a string.")

    partitions = data.get("partitions")
    if not isinstance(partitions, list):
        errors.append("partitions must be a JSON array.")
        return errors

    seen_indices: set[int] = set()
    seen_partition_ids: set[str] = set()
    extents: list[tuple[int, int, int]] = []

    for pos, part in enumerate(partitions):
        _validate_partition_data(
            part=part,
            position=pos,
            disk_size=disk_size if valid_disk_size else None,
            chunk_size=chunk_size if valid_chunk_size else None,
            seen_indices=seen_indices,
            seen_partition_ids=seen_partition_ids,
            extents=extents,
            errors=errors,
        )

    extents.sort(key=lambda item: item[0])
    for i in range(1, len(extents)):
        prev_start, prev_end, prev_idx = extents[i - 1]
        curr_start, curr_end, curr_idx = extents[i]
        if curr_start < prev_end:
            errors.append(
                f"Partition {curr_idx} overlaps partition {prev_idx} "
                f"([{curr_start}, {curr_end}) vs [{prev_start}, {prev_end}))."
            )

    return errors


def _validate_partition_data(
    *,
    part: Any,
    position: int,
    disk_size: int | None,
    chunk_size: int | None,
    seen_indices: set[int],
    seen_partition_ids: set[str],
    extents: list[tuple[int, int, int]],
    errors: list[str],
) -> None:
    if not isinstance(part, dict):
        errors.append(f"Partition entry {position} must be a JSON object.")
        return

    index = part.get("index")
    label = f"Partition {index}" if _is_strict_int(index) else f"Partition entry {position}"

    valid_index = _is_strict_int(index) and index >= 0
    if not valid_index:
        errors.append(f"{label}: index must be a non-negative integer.")
    elif index in seen_indices:
        errors.append(f"{label}: duplicate partition index.")
    else:
        seen_indices.add(index)

    gpt_partition_id = part.get("gptPartitionId")
    if not isinstance(gpt_partition_id, str):
        errors.append(f"{label}: gptPartitionId must be a string.")
    elif gpt_partition_id.strip():
        normalized_id = gpt_partition_id.strip().lower()
        if normalized_id in seen_partition_ids:
            errors.append(
                f"{label}: duplicate gptPartitionId '{gpt_partition_id}'."
            )
        else:
            seen_partition_ids.add(normalized_id)

    for string_field in ("gptTypeId", "name", "fileSystem"):
        if not isinstance(part.get(string_field), str):
            errors.append(f"{label}: {string_field} must be a string.")

    if "gptAttributes" in part and _parse_gpt_attributes(part.get("gptAttributes")) is None:
        errors.append(
            f"{label}: gptAttributes must be null, an unsigned 64-bit integer, "
            "or a hex string matching 0x[0-9a-fA-F]{1,16}."
        )

    start_offset = part.get("startOffsetBytes")
    size_bytes = part.get("sizeBytes")
    valid_start = _is_strict_int(start_offset) and start_offset >= 0
    valid_size = _is_strict_int(size_bytes) and size_bytes >= 0
    if not valid_start:
        errors.append(f"{label}: startOffsetBytes must be a non-negative integer.")
    if not valid_size:
        errors.append(f"{label}: sizeBytes must be a non-negative integer.")

    if valid_start and valid_size and disk_size is not None:
        if start_offset > disk_size or size_bytes > disk_size - start_offset:
            errors.append(f"{label}: bounds exceed disk.sizeBytes ({disk_size}).")

    if valid_start and valid_size and size_bytes > 0 and valid_index:
        extents.append((start_offset, start_offset + size_bytes, index))

    content_length = part.get("contentLengthBytes", 0)
    valid_content_length = _is_strict_int(content_length) and content_length >= 0
    if not valid_content_length:
        errors.append(f"{label}: contentLengthBytes must be a non-negative integer.")
    elif valid_size and content_length > size_bytes:
        errors.append(f"{label}: contentLengthBytes exceeds partition sizeBytes.")

    chunks = part.get("chunks")
    if not isinstance(chunks, list):
        errors.append(f"{label}: chunks must be a JSON array.")
        return

    total_raw_length = 0
    all_raw_valid = chunk_size is not None

    for chunk_idx, chunk in enumerate(chunks):
        if not isinstance(chunk, dict):
            errors.append(f"{label} chunk {chunk_idx}: entry must be a JSON object.")
            all_raw_valid = False
            continue

        chunk_hash = chunk.get("hash")
        if not is_valid_hash(chunk_hash):
            errors.append(f"{label} chunk {chunk_idx}: invalid hash {chunk_hash!r}.")

        raw_length = chunk.get("rawLength")
        if not _is_strict_int(raw_length) or raw_length <= 0:
            errors.append(
                f"{label} chunk {chunk_idx}: rawLength must be greater than zero."
            )
            all_raw_valid = False
        elif chunk_size is not None and raw_length > chunk_size:
            errors.append(
                f"{label} chunk {chunk_idx}: rawLength ({raw_length}) exceeds "
                f"chunkSizeBytes ({chunk_size})."
            )
            all_raw_valid = False
        elif chunk_size is not None:
            total_raw_length += raw_length

        compressed_length = chunk.get("compressedLength")
        if not _is_strict_int(compressed_length) or compressed_length <= 0:
            errors.append(
                f"{label} chunk {chunk_idx}: compressedLength must be greater than zero."
            )
        elif _is_strict_int(raw_length) and raw_length > 0:
            max_compressed = max_compressed_length(raw_length)
            if compressed_length > max_compressed:
                errors.append(
                    f"{label} chunk {chunk_idx}: compressedLength ({compressed_length}) "
                    f"exceeds maximum Zstandard bound ({max_compressed}) for "
                    f"rawLength {raw_length}."
                )

    if all_raw_valid and valid_content_length and total_raw_length != content_length:
        errors.append(
            f"{label}: sum of chunk rawLength ({total_raw_length}) does not match "
            f"contentLengthBytes ({content_length})."
        )


def _manifest_from_dict(data: dict[str, Any]) -> BackupManifest:
    disk_data = data["disk"]
    disk = DiskInfo(
        size_bytes=disk_data["sizeBytes"],
        sector_size_bytes=disk_data["sectorSizeBytes"],
        gpt_disk_id=disk_data["gptDiskId"],
        model=disk_data["model"],
    )
    partitions: list[PartitionInfo] = []
    for part in data["partitions"]:
        chunks = tuple(
            ChunkRef(
                hash=chunk["hash"],
                raw_length=chunk["rawLength"],
                compressed_length=chunk["compressedLength"],
            )
            for chunk in part["chunks"]
        )
        gpt_attributes = _parse_gpt_attributes(part.get("gptAttributes"))
        if gpt_attributes is None:
            raise RestoreError(
                f"Partition {part['index']}: invalid gptAttributes "
                f"{part.get('gptAttributes')!r}."
            )
        partitions.append(
            PartitionInfo(
                index=part["index"],
                gpt_partition_id=part["gptPartitionId"],
                gpt_type_id=part["gptTypeId"],
                name=part["name"],
                start_offset_bytes=part["startOffsetBytes"],
                size_bytes=part["sizeBytes"],
                file_system=part["fileSystem"],
                chunks=chunks,
                content_length_bytes=part.get("contentLengthBytes", 0),
                gpt_attributes=gpt_attributes,
            )
        )
    return BackupManifest(
        schema_version=data["schemaVersion"],
        backup_id=data["backupId"],
        created_utc=data["createdUtc"],
        disk=disk,
        partitions=tuple(partitions),
        chunk_size_bytes=data["chunkSizeBytes"],
    )


def _read_bounded_regular_file(path: Path, max_bytes: int, label: str) -> bytes:
    if os.path.islink(path):
        raise RestoreError(f"{label} path must not be a symlink: {path}")
    if path.is_dir():
        raise RestoreError(f"{label} path is a directory, not a regular file: {path}")
    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0)
    try:
        fd = os.open(path, flags)
    except OSError as exc:
        raise RestoreError(f"Failed to open {label} '{path}': {exc}") from exc
    try:
        st = os.fstat(fd)
        if not stat.S_ISREG(st.st_mode):
            raise RestoreError(f"{label} path is not a regular file: {path}")
        if st.st_size > max_bytes:
            raise RestoreError(
                f"{label} file exceeds maximum allowed size ({max_bytes} bytes): {path}"
            )
        with os.fdopen(fd, "rb", closefd=False) as handle:
            raw_bytes = handle.read(max_bytes + 1)
        if len(raw_bytes) > max_bytes:
            raise RestoreError(
                f"{label} file grew beyond maximum allowed size ({max_bytes} bytes): {path}"
            )
        return raw_bytes
    finally:
        os.close(fd)


def _read_manifest_bytes(backup_dir: Path) -> bytes:
    backup_root = backup_dir.resolve()
    manifest_path = backup_dir / MANIFEST_FILENAME
    resolved = manifest_path.resolve(strict=False)
    if not resolved.is_relative_to(backup_root):
        raise RestoreError(f"Manifest path escapes backup directory: {manifest_path}")
    if not manifest_path.exists() and not os.path.islink(manifest_path):
        raise RestoreError(f"Manifest file not found: {manifest_path}")

    return _read_bounded_regular_file(
        manifest_path, _MAX_MANIFEST_BYTES, "Manifest"
    )


def _load_manifest_with_hash(backup_dir: Path) -> tuple[BackupManifest, str]:
    """Read, hash, validate, and parse manifest.json from backup_dir."""
    raw_bytes = _read_manifest_bytes(backup_dir)
    manifest_sha256 = hashlib.sha256(raw_bytes).hexdigest()
    try:
        raw_text = raw_bytes.decode("utf-8")
        data = json.loads(raw_text)
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise RestoreError(f"Failed to read manifest: {exc}") from exc

    errors = validate_manifest_data(data)
    if errors:
        raise RestoreError("Invalid manifest: " + " ".join(errors))

    return _manifest_from_dict(data), manifest_sha256


def _verify_manifest_unchanged(backup_dir: Path, expected_sha256: str) -> None:
    raw_bytes = _read_manifest_bytes(backup_dir)
    actual_sha256 = hashlib.sha256(raw_bytes).hexdigest()
    if actual_sha256 != expected_sha256:
        raise RestoreError(
            "manifest.json changed during restore "
            f"(expected SHA-256 {expected_sha256}, actual {actual_sha256})."
        )


def load_manifest(backup_dir: Path) -> BackupManifest:
    """Read, validate, and parse manifest.json from backup_dir."""
    manifest, _ = _load_manifest_with_hash(backup_dir)
    return manifest


def make_zstd_decompressor(zstd_bin: str = "zstd") -> Decompressor:
    """Create a bounded decompressor that calls the `zstd` CLI subprocess."""

    def decompress(compressed: bytes, expected_raw_length: int) -> bytes:
        if expected_raw_length <= 0:
            raise RestoreError("Expected raw length must be greater than zero.")

        try:
            proc = subprocess.Popen(
                [zstd_bin, "-d", "-q", "--stdout"],
                stdin=subprocess.PIPE,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
            )
        except FileNotFoundError as exc:
            raise RestoreError(
                f"Zstandard executable '{zstd_bin}' was not found. "
                "Install zstd or pass --zstd-bin."
            ) from exc
        except OSError as exc:
            raise RestoreError(f"Failed to start '{zstd_bin}': {exc}") from exc

        assert proc.stdin is not None
        assert proc.stdout is not None
        assert proc.stderr is not None

        write_error: list[OSError] = []

        def _feed_stdin() -> None:
            try:
                proc.stdin.write(compressed)
            except BrokenPipeError:
                pass
            except OSError as exc:
                write_error.append(exc)
            finally:
                try:
                    proc.stdin.close()
                except OSError:
                    pass

        stderr_chunks: list[bytes] = []

        def _drain_stderr() -> None:
            remaining = _STDERR_LIMIT_BYTES
            try:
                while remaining > 0:
                    data = proc.stderr.read(min(remaining, 1024))
                    if not data:
                        break
                    stderr_chunks.append(data)
                    remaining -= len(data)
            finally:
                try:
                    proc.stderr.close()
                except OSError:
                    pass

        writer = threading.Thread(target=_feed_stdin, daemon=True)
        err_reader = threading.Thread(target=_drain_stderr, daemon=True)
        writer.start()
        err_reader.start()

        output = bytearray()
        overflow = False
        completed_eof = False
        try:
            max_read = expected_raw_length + 1
            while True:
                remaining = max_read - len(output)
                if remaining <= 0:
                    overflow = True
                    break
                block = proc.stdout.read(min(remaining, _DECOMPRESS_READ_SIZE))
                if not block:
                    completed_eof = True
                    break
                output.extend(block)
                if len(output) > expected_raw_length:
                    overflow = True
                    break
        finally:
            if not completed_eof or overflow:
                proc.kill()
            try:
                proc.stdout.close()
            except OSError:
                pass
            return_code = proc.wait()
            writer.join(timeout=5)
            err_reader.join(timeout=5)

        if overflow:
            raise RestoreError(
                f"Decompressed output exceeded expected length {expected_raw_length}."
            )
        if write_error:
            raise RestoreError(f"Failed to send chunk to '{zstd_bin}': {write_error[0]}")
        if return_code != 0:
            err_text = b"".join(stderr_chunks).decode("utf-8", errors="replace").strip()
            detail = f": {err_text}" if err_text else ""
            raise RestoreError(
                f"zstd decompression failed (exit code {return_code}){detail}"
            )
        if len(output) != expected_raw_length:
            raise RestoreError(
                f"Decompressed length mismatch (expected {expected_raw_length}, "
                f"actual {len(output)})."
            )
        return bytes(output)

    return decompress


def _read_exact_chunk_file(chunk_path: Path, expected_length: int) -> bytes:
    if os.path.islink(chunk_path):
        raise RestoreError("chunk path must not be a symlink.")
    if not chunk_path.exists():
        raise RestoreError("chunk file is missing.")
    if chunk_path.is_dir():
        raise RestoreError("chunk path is a directory, not a file.")

    flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0)

    fd = os.open(chunk_path, flags)
    try:
        st = os.fstat(fd)
        if not stat.S_ISREG(st.st_mode):
            raise RestoreError("chunk path is not a regular file.")
        if st.st_size != expected_length:
            raise RestoreError(
                f"compressed size mismatch (expected {expected_length}, "
                f"actual {st.st_size})."
            )
        with os.fdopen(fd, "rb", closefd=False) as handle:
            data = handle.read(expected_length)
            if len(data) != expected_length:
                raise RestoreError(
                    f"compressed read truncated (expected {expected_length}, "
                    f"actual {len(data)})."
                )
            trailing = handle.read(1)
            if trailing:
                raise RestoreError(
                    f"chunk file grew beyond expected length {expected_length}."
                )
            return data
    finally:
        os.close(fd)


def _read_and_verify_chunk(
    backup_dir: Path,
    chunk: ChunkRef,
    decompressor: Decompressor,
) -> bytes:
    chunk_path = get_chunk_path(backup_dir, chunk.hash)
    compressed = _read_exact_chunk_file(chunk_path, chunk.compressed_length)
    raw = decompressor(compressed, chunk.raw_length)
    if len(raw) != chunk.raw_length:
        raise RestoreError(
            f"decompressed length mismatch (expected {chunk.raw_length}, "
            f"actual {len(raw)})."
        )
    actual_hash = hashlib.sha256(raw).hexdigest()
    if actual_hash != chunk.hash:
        raise RestoreError(
            f"SHA-256 mismatch (expected {chunk.hash}, actual {actual_hash})."
        )
    return raw


def verify_backup(
    backup_dir: Path,
    decompressor: Decompressor | None = None,
    manifest: BackupManifest | None = None,
) -> VerificationResult:
    """Verify manifest integrity and every chunk file without modifying anything."""
    active_decompressor = decompressor or make_zstd_decompressor()
    errors: list[str] = []

    if manifest is None:
        try:
            manifest = load_manifest(backup_dir)
        except RestoreError as exc:
            return VerificationResult(
                is_valid=False,
                errors=(str(exc),),
                verified_chunks=0,
                total_raw_bytes=0,
            )

    verified_cache: dict[str, tuple[int, int]] = {}
    verified_chunks = 0
    total_raw_bytes = 0

    for partition in manifest.partitions:
        for chunk in partition.chunks:
            cached = verified_cache.get(chunk.hash)
            if cached is not None:
                cached_raw, cached_compressed = cached
                if (
                    cached_raw != chunk.raw_length
                    or cached_compressed != chunk.compressed_length
                ):
                    errors.append(
                        f"Partition {partition.index} chunk '{chunk.hash}': "
                        "metadata mismatch against verified chunk "
                        f"(expected raw={cached_raw}/compressed={cached_compressed}, "
                        f"actual raw={chunk.raw_length}/compressed={chunk.compressed_length})."
                    )
                    continue
                verified_chunks += 1
                total_raw_bytes += chunk.raw_length
                continue

            try:
                _read_and_verify_chunk(backup_dir, chunk, active_decompressor)
            except (RestoreError, OSError) as exc:
                errors.append(f"Partition {partition.index} chunk '{chunk.hash}': {exc}")
                continue

            verified_cache[chunk.hash] = (chunk.raw_length, chunk.compressed_length)
            verified_chunks += 1
            total_raw_bytes += chunk.raw_length

    return VerificationResult(
        is_valid=len(errors) == 0,
        errors=tuple(errors),
        verified_chunks=verified_chunks,
        total_raw_bytes=total_raw_bytes,
    )


def resolve_sgdisk_type_code(gpt_type_id: str) -> str:
    """Map a GPT partition type GUID to an sgdisk hex code or canonical GUID."""
    parsed = _parse_guid(gpt_type_id)
    if parsed is None or parsed == _ZERO_GUID:
        raise RestoreError(f"Invalid GPT partition type GUID: {gpt_type_id!r}")
    canonical = str(parsed)
    return _GPT_TYPE_CODES.get(canonical, canonical)


def _validate_partition_name(index: int, name: str) -> None:
    if any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in name):
        raise RestoreError(
            f"Partition {index} name contains control characters or NUL."
        )
    if len(name.encode("utf-16-le")) > _GPT_NAME_MAX_UTF16_BYTES:
        raise RestoreError(
            f"Partition {index} name exceeds {_GPT_NAME_MAX_UTF16_BYTES} UTF-16LE bytes."
        )


def _gpt_usable_lba_range(disk_size_bytes: int, sector_size: int) -> tuple[int, int]:
    if sector_size <= 0:
        raise RestoreError("disk.sectorSizeBytes must be greater than zero.")
    entries_sectors = (
        _GPT_MAX_PARTITIONS * _GPT_ENTRY_SIZE_BYTES + sector_size - 1
    ) // sector_size
    first_usable_lba = 1 + 1 + entries_sectors
    total_sectors = disk_size_bytes // sector_size
    backup_reserved_sectors = 1 + entries_sectors
    last_usable_lba = total_sectors - backup_reserved_sectors - 1
    if last_usable_lba < first_usable_lba:
        raise RestoreError(
            f"disk.sizeBytes ({disk_size_bytes}) is too small to hold GPT headers "
            f"and entries for sector size {sector_size}."
        )
    return first_usable_lba, last_usable_lba


def build_sgdisk_commands(
    manifest: BackupManifest,
    target_device: str,
) -> list[list[str]]:
    """Build exact sgdisk commands to recreate the GPT layout without running them."""
    if not target_device or not target_device.strip():
        raise RestoreError("Target device path is required to build sgdisk commands.")
    if target_device.startswith("-") or target_device.strip().startswith("-"):
        raise RestoreError(
            f"Target device path must not start with '-': {target_device!r}"
        )

    sector_size = manifest.disk.sector_size_bytes
    first_usable_lba, last_usable_lba = _gpt_usable_lba_range(
        manifest.disk.size_bytes, sector_size
    )

    commands: list[list[str]] = [["sgdisk", "--zap-all", target_device]]

    if manifest.disk.gpt_disk_id.strip():
        disk_guid = _parse_guid(manifest.disk.gpt_disk_id)
        if disk_guid is None or disk_guid == _ZERO_GUID:
            raise RestoreError(
                f"Invalid disk.gptDiskId GUID: {manifest.disk.gpt_disk_id!r}"
            )
        commands.append(["sgdisk", f"--disk-guid={disk_guid}", target_device])

    sector_extents: list[tuple[int, int, int]] = []
    for part in sorted(manifest.partitions, key=lambda item: item.index):
        if not (1 <= part.index <= _GPT_MAX_PARTITIONS):
            raise RestoreError(
                f"Partition index {part.index} must be between 1 and "
                f"{_GPT_MAX_PARTITIONS} for GPT recreation."
            )
        if part.size_bytes <= 0:
            raise RestoreError(
                f"Partition {part.index} sizeBytes must be greater than zero."
            )
        if part.start_offset_bytes % sector_size != 0:
            raise RestoreError(
                f"Partition {part.index} startOffsetBytes ({part.start_offset_bytes}) "
                f"is not aligned to sector size {sector_size}."
            )
        if part.size_bytes % sector_size != 0:
            raise RestoreError(
                f"Partition {part.index} sizeBytes ({part.size_bytes}) "
                f"is not aligned to sector size {sector_size}."
            )

        start_sector = part.start_offset_bytes // sector_size
        end_sector = ((part.start_offset_bytes + part.size_bytes) // sector_size) - 1
        if start_sector < first_usable_lba or end_sector > last_usable_lba or end_sector < start_sector:
            raise RestoreError(
                f"Partition {part.index} sector range [{start_sector}, {end_sector}] "
                f"is outside usable GPT range [{first_usable_lba}, {last_usable_lba}]."
            )
        sector_extents.append((start_sector, end_sector, part.index))

        _validate_partition_name(part.index, part.name)

        type_code = resolve_sgdisk_type_code(part.gpt_type_id)
        cmd = [
            "sgdisk",
            "--set-alignment=1",
            f"--new={part.index}:{start_sector}:{end_sector}",
            f"--typecode={part.index}:{type_code}",
        ]

        if part.gpt_partition_id.strip():
            part_guid = _parse_guid(part.gpt_partition_id)
            if part_guid is None or part_guid == _ZERO_GUID:
                raise RestoreError(
                    f"Partition {part.index} has invalid gptPartitionId: "
                    f"{part.gpt_partition_id!r}"
                )
            cmd.append(f"--partition-guid={part.index}:{part_guid}")

        if part.name:
            cmd.append(f"--change-name={part.index}:{part.name}")

        if not _is_strict_int(part.gpt_attributes) or not (
            0 <= part.gpt_attributes <= _GPT_ATTRIBUTES_MAX
        ):
            raise RestoreError(
                f"Partition {part.index} has invalid gpt_attributes: "
                f"{part.gpt_attributes!r}"
            )

        cmd.append(target_device)
        commands.append(cmd)

        if part.gpt_attributes != 0:
            # Use :set:<bit> instead of :=:<hex> because sgdisk 1.0.10 on Alpine/musl
            # rejects hex masks with "Could not convert hex attribute mask" (exit 4).
            attr_cmd = ["sgdisk"]
            for bit in range(64):
                if (part.gpt_attributes >> bit) & 1:
                    attr_cmd.append(f"--attributes={part.index}:set:{bit}")
            attr_cmd.append(target_device)
            commands.append(attr_cmd)

    sector_extents.sort(key=lambda item: item[0])
    for i in range(1, len(sector_extents)):
        prev_start, prev_end, prev_idx = sector_extents[i - 1]
        curr_start, curr_end, curr_idx = sector_extents[i]
        if curr_start <= prev_end:
            raise RestoreError(
                f"Partition {curr_idx} overlaps partition {prev_idx} "
                f"([{curr_start}, {curr_end}] vs [{prev_start}, {prev_end}])."
            )

    return commands


def build_restore_plan(
    manifest: BackupManifest,
    target_device: str,
) -> RestorePlan:
    """Create a read-only restore plan describing GPT setup and chunk writes."""
    commands = build_sgdisk_commands(manifest, target_device)
    sector_size = manifest.disk.sector_size_bytes
    partitions = tuple(
        {
            "index": part.index,
            "name": part.name,
            "gptPartitionId": part.gpt_partition_id,
            "gptTypeId": part.gpt_type_id,
            "gptAttributes": f"0x{part.gpt_attributes:016x}",
            "sgdiskTypeCode": resolve_sgdisk_type_code(part.gpt_type_id),
            "fileSystem": part.file_system,
            "startOffsetBytes": part.start_offset_bytes,
            "sizeBytes": part.size_bytes,
            "startSector": part.start_offset_bytes // sector_size,
            "endSector": ((part.start_offset_bytes + part.size_bytes) // sector_size) - 1,
            "contentLengthBytes": part.content_length_bytes,
            "chunkCount": len(part.chunks),
        }
        for part in sorted(manifest.partitions, key=lambda item: item.index)
    )
    return RestorePlan(
        backup_id=manifest.backup_id,
        target_device=target_device,
        disk_size_bytes=manifest.disk.size_bytes,
        sector_size_bytes=sector_size,
        gpt_disk_id=manifest.disk.gpt_disk_id,
        sgdisk_commands=tuple(tuple(cmd) for cmd in commands),
        partitions=partitions,
    )


def parse_lsblk_json(raw_json: str, target_device: str) -> TargetInfo:
    """Parse `lsblk -J -b` JSON output into a TargetInfo."""
    try:
        payload = json.loads(raw_json)
    except json.JSONDecodeError as exc:
        raise RestoreError(f"Failed to parse lsblk JSON output: {exc}") from exc

    if not isinstance(payload, dict):
        raise RestoreError("lsblk JSON output must be a JSON object.")

    devices = payload.get("blockdevices")
    if not isinstance(devices, list) or len(devices) != 1:
        raise RestoreError(
            f"Expected exactly one lsblk entry for '{target_device}'."
        )

    dev = devices[0]
    if not isinstance(dev, dict):
        raise RestoreError("Unexpected lsblk device entry format.")

    dev_type = dev.get("type")
    if not isinstance(dev_type, str) or dev_type.strip().lower() != "disk":
        raise RestoreError(
            f"Refusing target '{target_device}': lsblk type is {dev_type!r}, expected 'disk'."
        )

    size = dev.get("size")
    if not _is_strict_int(size) or size < 0:
        raise RestoreError(f"Unable to determine size for '{target_device}'.")

    log_sec = dev.get("log-sec")
    if not _is_strict_int(log_sec) or log_sec <= 0:
        raise RestoreError(
            f"Unable to determine logical sector size (LOG-SEC) for '{target_device}'."
        )

    ptuuid = dev.get("ptuuid")
    serial = dev.get("serial")
    mountpoints: list[str] = []
    _collect_mountpoints(dev, mountpoints)

    return TargetInfo(
        path=target_device,
        is_block_device=True,
        size_bytes=size,
        gpt_disk_id=ptuuid.strip() if isinstance(ptuuid, str) else "",
        serial=serial.strip() if isinstance(serial, str) else "",
        mountpoints=tuple(mountpoints),
        logical_sector_size_bytes=log_sec,
    )


def _collect_mountpoints(node: dict[str, Any], out: list[str]) -> None:
    mps = node.get("mountpoints")
    if isinstance(mps, list):
        for entry in mps:
            if isinstance(entry, str) and entry.strip():
                out.append(entry.strip())
    mp = node.get("mountpoint")
    if isinstance(mp, str) and mp.strip() and mp.strip() not in out:
        out.append(mp.strip())

    children = node.get("children")
    if isinstance(children, list):
        for child in children:
            if isinstance(child, dict):
                _collect_mountpoints(child, out)


def parse_proc_mounts_for_target(proc_mounts_text: str, target_device: str) -> list[str]:
    """Return mountpoints whose source device matches target_device or a child partition."""
    real_target = os.path.realpath(target_device)
    target_name = os.path.basename(real_target)
    matches: list[str] = []

    for line in proc_mounts_text.splitlines():
        parts = line.split()
        if len(parts) < 2:
            continue
        source, mountpoint = parts[0], parts[1]
        if not source.startswith("/"):
            continue
        real_source = os.path.realpath(source)
        source_name = os.path.basename(real_source)
        if real_source == real_target or _is_partition_of_device(source_name, target_name):
            matches.append(mountpoint)

    return matches


def _is_partition_of_device(source_name: str, target_name: str) -> bool:
    if not target_name or source_name == target_name:
        return False
    if not source_name.startswith(target_name):
        return False
    suffix = source_name[len(target_name) :]
    # Matches sda1 / vda2 and nvme0n1p1 / mmcblk0p1 / loop0p1.
    return bool(re.match(r"\Ap?\d+\Z", suffix))


def inspect_target(
    target_device: str,
    manifest: BackupManifest,
    allow_file_target: bool,
) -> TargetInfo:
    """Inspect a block device on Linux or a regular file when explicitly allowed."""
    try:
        st = os.stat(target_device)
    except OSError as exc:
        raise RestoreError(f"Target '{target_device}' cannot be accessed: {exc}") from exc

    if stat.S_ISREG(st.st_mode):
        if not allow_file_target:
            raise RestoreError(
                f"Target '{target_device}' is a regular file. "
                "Pass --allow-file-target to restore to a synthetic file."
            )
        return TargetInfo(
            path=target_device,
            is_block_device=False,
            size_bytes=st.st_size,
            gpt_disk_id=manifest.disk.gpt_disk_id,
            serial="",
            mountpoints=(),
        )

    if not stat.S_ISBLK(st.st_mode):
        raise RestoreError(
            f"Target '{target_device}' is neither a block device nor an allowed file."
        )

    if sys.platform != "linux":
        raise RestoreError("Block device inspection is only supported on Linux.")

    info = _query_lsblk(target_device)
    mountpoints = list(info.mountpoints)
    proc_mounts_path = Path("/proc/mounts")
    try:
        proc_mounts = proc_mounts_path.read_text(encoding="utf-8", errors="replace")
    except OSError as exc:
        raise RestoreError(f"Failed to read /proc/mounts: {exc}") from exc
    for mp in parse_proc_mounts_for_target(proc_mounts, target_device):
        if mp not in mountpoints:
            mountpoints.append(mp)

    return TargetInfo(
        path=info.path,
        is_block_device=True,
        size_bytes=info.size_bytes,
        gpt_disk_id=info.gpt_disk_id,
        serial=info.serial,
        mountpoints=tuple(mountpoints),
        logical_sector_size_bytes=info.logical_sector_size_bytes,
    )


def _query_lsblk(target_device: str) -> TargetInfo:
    column_sets = (
        "NAME,PATH,TYPE,SIZE,LOG-SEC,PTUUID,SERIAL,MOUNTPOINTS",
        "NAME,PATH,TYPE,SIZE,LOG-SEC,PTUUID,SERIAL,MOUNTPOINT",
    )
    last_error = ""
    for columns in column_sets:
        try:
            proc = subprocess.run(
                ["lsblk", "-J", "-b", "-o", columns, target_device],
                capture_output=True,
                text=True,
                check=False,
            )
        except FileNotFoundError as exc:
            raise RestoreError("lsblk executable was not found. Install util-linux.") from exc
        if proc.returncode == 0:
            return parse_lsblk_json(proc.stdout, target_device)
        last_error = proc.stderr.strip() or f"exit code {proc.returncode}"
    raise RestoreError(f"Failed to inspect target '{target_device}' with lsblk: {last_error}")


def _matches_identifier(candidate: str, expected: str) -> bool:
    if candidate.strip().lower() == expected.strip().lower():
        return True
    cand_guid = _parse_guid(candidate)
    exp_guid = _parse_guid(expected)
    return cand_guid is not None and exp_guid is not None and cand_guid == exp_guid


def validate_restore_safety(
    *,
    target_device: str | None,
    confirm_disk_id: str | None,
    understood_erase: bool,
    allow_file_target: bool,
    required_size_bytes: int,
    required_sector_size_bytes: int,
    target_info: TargetInfo,
) -> None:
    """Enforce all hard safety gates before any write or sgdisk call runs."""
    if not target_device or not target_device.strip():
        raise RestoreError("Explicit --target-device is required.")
    if target_device.startswith("-") or target_device.strip().startswith("-"):
        raise RestoreError(
            f"Target device path must not start with '-': {target_device!r}"
        )

    if not understood_erase:
        raise RestoreError(
            "Refusing to write without --i-understand-this-erases-target."
        )

    if not confirm_disk_id or not confirm_disk_id.strip():
        raise RestoreError(
            "Explicit --confirm-disk-id matching the target GPT disk ID or serial "
            "is required."
        )

    confirmed = confirm_disk_id.strip()
    if _PHYSICAL_DRIVE_RE.match(confirmed):
        raise RestoreError(
            f"Target identifier {confirm_disk_id!r} is a disk number path. "
            "Supply a GPT disk GUID or serial number."
        )
    if confirmed.upper() in _PLACEHOLDER_SERIALS:
        raise RestoreError(
            f"Refusing placeholder disk identifier {confirm_disk_id!r}."
        )
    parsed_confirmed = _parse_guid(confirmed)
    if parsed_confirmed is not None and parsed_confirmed == _ZERO_GUID:
        raise RestoreError("Refusing all-zero GPT disk GUID.")

    if not target_info.is_block_device and not allow_file_target:
        raise RestoreError(
            f"Target '{target_info.path}' is a regular file. "
            "Pass --allow-file-target to restore to a synthetic file."
        )

    if target_info.is_block_device:
        target_sector = target_info.logical_sector_size_bytes
        if not _is_strict_int(target_sector) or target_sector <= 0:
            raise RestoreError(
                f"Refusing to write to '{target_info.path}': logical sector size "
                "(LOG-SEC) is missing or invalid."
            )
        if target_sector != required_sector_size_bytes:
            raise RestoreError(
                f"Logical sector size mismatch for '{target_info.path}': "
                f"target is {target_sector} bytes, manifest expects "
                f"{required_sector_size_bytes} bytes."
            )

    if target_info.mountpoints:
        joined = ", ".join(target_info.mountpoints)
        raise RestoreError(
            f"Refusing to write to '{target_info.path}': mounted at {joined}."
        )

    has_guid = _is_usable_gpt_disk_id(target_info.gpt_disk_id)
    has_serial = _is_usable_serial(target_info.serial)
    if not has_guid and not has_serial:
        raise RestoreError(
            f"Refusing to write to '{target_info.path}': target GPT disk ID and "
            "serial are missing or unverifiable."
        )

    matched = (has_guid and _matches_identifier(target_info.gpt_disk_id, confirmed)) or (
        has_serial and _matches_identifier(target_info.serial, confirmed)
    )
    if not matched:
        raise RestoreError(
            f"Target disk ID mismatch for '{target_info.path}'. "
            "Confirmed ID does not match target GPT disk ID or serial."
        )

    if target_info.size_bytes < required_size_bytes:
        deficit_bytes = required_size_bytes - target_info.size_bytes
        if _is_strict_int(required_sector_size_bytes) and required_sector_size_bytes > 0:
            deficit_sectors = (
                deficit_bytes + required_sector_size_bytes - 1
            ) // required_sector_size_bytes
            sector_word = "sector" if deficit_sectors == 1 else "sectors"
            deficit_detail = (
                f"short by {deficit_bytes} bytes "
                f"({deficit_sectors} {sector_word} of {required_sector_size_bytes} bytes)"
            )
        else:
            deficit_detail = f"short by {deficit_bytes} bytes"
        hint = (
            " Drives with the same nominal label often vary slightly in sector count."
            if deficit_bytes <= 64 * 1024 * 1024
            else ""
        )
        raise RestoreError(
            f"Target '{target_info.path}' ({target_info.size_bytes} bytes) is smaller "
            f"than required disk size ({required_size_bytes} bytes); {deficit_detail}.{hint} "
            f"Use a target disk whose total capacity is at least {required_size_bytes} bytes."
        )


def _write_all(dest: Any, data: bytes) -> None:
    view = memoryview(data)
    total = 0
    while total < len(view):
        written = dest.write(view[total:])
        if written is None or written <= 0:
            raise RestoreError(
                f"Short write to target device (wrote {total} of {len(view)} bytes)."
            )
        total += written


def _zero_fill_tail(dest: Any, remaining: int) -> None:
    if remaining <= 0:
        return
    zeros = bytes(_ZERO_FILL_BLOCK_SIZE)
    while remaining > 0:
        block = zeros if remaining >= _ZERO_FILL_BLOCK_SIZE else zeros[:remaining]
        _write_all(dest, block)
        remaining -= len(block)


def _read_chunk_sha256(dest: Any, expected_length: int, label: str) -> str:
    hasher = hashlib.sha256()
    remaining = expected_length
    while remaining > 0:
        to_read = min(remaining, _ZERO_FILL_BLOCK_SIZE)
        try:
            block = dest.read(to_read)
        except OSError as exc:
            raise RestoreError(f"{label}: I/O error during read-back: {exc}") from exc
        if block is None:
            raise RestoreError(f"{label}: non-blocking read returned no data.")
        if not block:
            raise RestoreError(
                f"{label}: premature EOF during read-back "
                f"(expected {expected_length} bytes, read {expected_length - remaining})."
            )
        if len(block) > to_read:
            raise RestoreError(
                f"{label}: read returned {len(block)} bytes when at most "
                f"{to_read} bytes were requested during read-back."
            )
        hasher.update(block)
        remaining -= len(block)
    return hasher.hexdigest()


def _verify_zero_tail(dest: Any, remaining: int, label: str, start_offset: int) -> None:
    if remaining <= 0:
        return
    zeros = bytes(_ZERO_FILL_BLOCK_SIZE)
    offset = start_offset
    while remaining > 0:
        to_read = min(remaining, _ZERO_FILL_BLOCK_SIZE)
        try:
            block = dest.read(to_read)
        except OSError as exc:
            raise RestoreError(f"{label}: I/O error reading zero-filled tail: {exc}") from exc
        if block is None:
            raise RestoreError(f"{label}: non-blocking read returned no data in tail.")
        if not block:
            raise RestoreError(
                f"{label}: premature EOF in zero-filled tail at offset {offset} "
                f"({remaining} bytes remaining)."
            )
        if len(block) > to_read:
            raise RestoreError(
                f"{label}: read returned {len(block)} bytes when at most "
                f"{to_read} bytes were requested in zero-filled tail."
            )
        expected_zeros = zeros if len(block) == _ZERO_FILL_BLOCK_SIZE else zeros[: len(block)]
        if block != expected_zeros:
            first_bad = next(i for i, b in enumerate(block) if b != 0)
            raise RestoreError(
                f"{label}: non-zero byte 0x{block[first_bad]:02x} detected in "
                f"zero-filled tail at offset {offset + first_bad}."
            )
        offset += len(block)
        remaining -= len(block)


def verify_restored_target(dest: Any, manifest: BackupManifest) -> int:
    """Read back every restored chunk and zero-filled tail from dest and verify."""
    total_content_bytes = 0
    for part in sorted(manifest.partitions, key=lambda item: item.index):
        part_label = f"Partition {part.index}"
        if part.content_length_bytes > part.size_bytes:
            raise RestoreError(
                f"{part_label}: contentLengthBytes ({part.content_length_bytes}) "
                f"exceeds sizeBytes ({part.size_bytes})."
            )
        try:
            pos = dest.seek(part.start_offset_bytes)
        except OSError as exc:
            raise RestoreError(
                f"{part_label}: failed to seek to offset {part.start_offset_bytes}: {exc}"
            ) from exc
        if pos is not None and pos != part.start_offset_bytes:
            raise RestoreError(
                f"{part_label}: seek landed at offset {pos}, "
                f"expected {part.start_offset_bytes}."
            )

        verified_for_part = 0
        for chunk in part.chunks:
            chunk_label = f"{part_label} chunk '{chunk.hash}'"
            actual_hash = _read_chunk_sha256(dest, chunk.raw_length, chunk_label)
            if actual_hash != chunk.hash:
                raise RestoreError(
                    f"Read-back verification failed for {chunk_label}: "
                    f"SHA-256 mismatch (expected {chunk.hash}, actual {actual_hash})."
                )
            verified_for_part += chunk.raw_length

        if verified_for_part != part.content_length_bytes:
            raise RestoreError(
                f"{part_label}: read-back length mismatch "
                f"(expected {part.content_length_bytes}, actual {verified_for_part})."
            )

        _verify_zero_tail(
            dest,
            part.size_bytes - verified_for_part,
            part_label,
            part.start_offset_bytes + verified_for_part,
        )
        total_content_bytes += verified_for_part

    return total_content_bytes


def restore_backup(
    *,
    backup_dir: Path,
    target_device: str | None,
    confirm_disk_id: str | None,
    understood_erase: bool,
    allow_file_target: bool = False,
    verify_after_write: bool = True,
    decompressor: Decompressor | None = None,
    target_inspector: Callable[[str, BackupManifest, bool], TargetInfo] | None = None,
    command_runner: Callable[[Sequence[str]], None] | None = None,
    on_warning: Callable[[str], None] | None = None,
) -> RestoreResult:
    """Validate safety gates, verify every chunk, apply GPT plan, and write data."""
    if not target_device or not target_device.strip():
        raise RestoreError("Explicit --target-device is required.")
    if not understood_erase:
        raise RestoreError(
            "Refusing to write without --i-understand-this-erases-target."
        )
    if not confirm_disk_id or not confirm_disk_id.strip():
        raise RestoreError(
            "Explicit --confirm-disk-id matching the target GPT disk ID or serial "
            "is required."
        )

    active_decompressor = decompressor or make_zstd_decompressor()
    manifest, manifest_sha256 = _load_manifest_with_hash(backup_dir)

    inspector = target_inspector or inspect_target
    target_info = inspector(target_device, manifest, allow_file_target)
    validate_restore_safety(
        target_device=target_device,
        confirm_disk_id=confirm_disk_id,
        understood_erase=understood_erase,
        allow_file_target=allow_file_target,
        required_size_bytes=manifest.disk.size_bytes,
        required_sector_size_bytes=manifest.disk.sector_size_bytes,
        target_info=target_info,
    )

    if not verify_after_write and on_warning is not None:
        on_warning(
            "Post-restore read-back verification skipped (--skip-readback-verify). "
            "Silent write corruption will not be detected."
        )

    if on_warning is not None and _is_missing_efi_for_windows_partitions(manifest):
        on_warning(
            "Backup contains Windows Basic Data partition(s) without an EFI System Partition. "
            "If this is an OS boot disk, it will not boot under UEFI without an EFI partition "
            "(ignore if restoring a data-only disk)."
        )

    verification = verify_backup(
        backup_dir,
        decompressor=active_decompressor,
        manifest=manifest,
    )
    if not verification.is_valid:
        raise RestoreError(
            "Backup verification failed before restore: "
            + " ".join(verification.errors)
        )

    _verify_manifest_unchanged(backup_dir, manifest_sha256)

    sgdisk_commands = tuple(
        tuple(cmd) for cmd in build_sgdisk_commands(manifest, target_device)
    )
    sgdisk_executed = False
    if target_info.is_block_device:
        runner = command_runner or _run_command
        for cmd in sgdisk_commands:
            runner(cmd)
        sgdisk_executed = True
        _verify_manifest_unchanged(backup_dir, manifest_sha256)

    restored_bytes = 0
    restored_partitions = 0
    try:
        with open(target_device, "r+b", buffering=0) as dest:
            for part in sorted(manifest.partitions, key=lambda item: item.index):
                pos = dest.seek(part.start_offset_bytes)
                if pos != part.start_offset_bytes:
                    raise RestoreError(
                        f"Partition {part.index}: seek landed at offset {pos}, "
                        f"expected {part.start_offset_bytes}."
                    )
                written_for_part = 0
                for chunk in part.chunks:
                    raw = _read_and_verify_chunk(backup_dir, chunk, active_decompressor)
                    _write_all(dest, raw)
                    written_for_part += len(raw)

                if written_for_part != part.content_length_bytes:
                    raise RestoreError(
                        f"Partition {part.index} restored length mismatch "
                        f"(expected {part.content_length_bytes}, actual {written_for_part})."
                    )
                _zero_fill_tail(dest, part.size_bytes - written_for_part)
                restored_bytes += written_for_part
                restored_partitions += 1

            dest.flush()
            os.fsync(dest.fileno())
    except OSError as exc:
        raise RestoreError(
            f"I/O error writing to target '{target_device}': {exc}"
        ) from exc

    readback_verified = False
    if verify_after_write:
        try:
            with open(target_device, "rb", buffering=0) as reader:
                if (
                    sys.platform == "linux"
                    and hasattr(os, "posix_fadvise")
                    and hasattr(os, "POSIX_FADV_DONTNEED")
                ):
                    try:
                        os.posix_fadvise(reader.fileno(), 0, 0, os.POSIX_FADV_DONTNEED)
                    except OSError as exc:
                        if on_warning is not None:
                            on_warning(
                                f"posix_fadvise(POSIX_FADV_DONTNEED) failed for "
                                f"'{target_device}': {exc}. Read-back may be served "
                                "from the OS page cache."
                            )
                verify_restored_target(reader, manifest)
        except OSError as exc:
            raise RestoreError(
                f"I/O error opening target '{target_device}' for read-back verification: {exc}"
            ) from exc
        readback_verified = True

    return RestoreResult(
        target_device=target_device,
        verified_chunks=verification.verified_chunks,
        restored_partitions=restored_partitions,
        restored_bytes=restored_bytes,
        sgdisk_commands=sgdisk_commands,
        sgdisk_executed=sgdisk_executed,
        readback_verified=readback_verified,
    )


def _is_missing_efi_for_windows_partitions(manifest: BackupManifest) -> bool:
    type_ids = {part.gpt_type_id.strip().lower() for part in manifest.partitions}
    return _WINDOWS_BASIC_DATA_GUID in type_ids and _EFI_TYPE_GUID not in type_ids


def _run_command(cmd: Sequence[str]) -> None:
    try:
        proc = subprocess.run(cmd, capture_output=True, text=True, check=False)
    except FileNotFoundError as exc:
        raise RestoreError(f"Required command '{cmd[0]}' was not found.") from exc
    except OSError as exc:
        raise RestoreError(f"Failed to execute command '{cmd[0]}': {exc}") from exc
    if proc.returncode != 0:
        detail = proc.stderr.strip() or proc.stdout.strip()
        suffix = f": {detail}" if detail else ""
        raise RestoreError(
            f"Command failed ({' '.join(cmd)}) with exit code {proc.returncode}{suffix}"
        )


def _format_plan_text(plan: RestorePlan) -> str:
    lines = [
        f"Backup ID: {plan.backup_id}",
        f"Target device: {plan.target_device}",
        f"Disk size: {plan.disk_size_bytes} bytes (sector {plan.sector_size_bytes} bytes)",
        f"GPT disk ID: {plan.gpt_disk_id or '(unset)'}",
        "",
        "Partitions:",
    ]
    for part in plan.partitions:
        attrs_suffix = (
            f" attrs={part['gptAttributes']}"
            if part["gptAttributes"] != "0x0000000000000000"
            else ""
        )
        lines.append(
            f"  #{part['index']} '{part['name']}' type={part['sgdiskTypeCode']} "
            f"fs={part['fileSystem']} "
            f"sectors={part['startSector']}..{part['endSector']} "
            f"offset={part['startOffsetBytes']} size={part['sizeBytes']} "
            f"content={part['contentLengthBytes']} chunks={part['chunkCount']}"
            f"{attrs_suffix}"
        )
    lines.append("")
    lines.append("sgdisk commands (dry run):")
    for cmd in plan.sgdisk_commands:
        lines.append("  " + " ".join(cmd))
    return "\n".join(lines)


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="restore.py",
        description="Verify, plan, and restore Stilldisk backups.",
    )
    sub = parser.add_subparsers(dest="command", required=True)

    verify_cmd = sub.add_parser("verify", help="Verify manifest and all chunk files.")
    verify_cmd.add_argument("backup_dir", type=Path, help="Backup directory path.")
    verify_cmd.add_argument(
        "--json", action="store_true", help="Output result as JSON."
    )
    verify_cmd.add_argument(
        "--zstd-bin", default="zstd", help="Path to zstd executable (default: zstd)."
    )

    plan_cmd = sub.add_parser(
        "plan", help="Print GPT layout and restore actions without writing."
    )
    plan_cmd.add_argument("backup_dir", type=Path, help="Backup directory path.")
    plan_cmd.add_argument(
        "--target-device",
        default="/dev/TARGET",
        help="Target device path to show in commands (default: /dev/TARGET).",
    )
    plan_cmd.add_argument("--json", action="store_true", help="Output plan as JSON.")

    restore_cmd = sub.add_parser(
        "restore",
        help="Verify backup and restore partitions to an explicit target.",
    )
    restore_cmd.add_argument("backup_dir", type=Path, help="Backup directory path.")
    restore_cmd.add_argument(
        "--target-device",
        required=True,
        help="Explicit target block device path (for example /dev/sdb).",
    )
    restore_cmd.add_argument(
        "--confirm-disk-id",
        required=True,
        help="Target GPT disk GUID or serial number confirmation.",
    )
    restore_cmd.add_argument(
        "--i-understand-this-erases-target",
        action="store_true",
        help="Acknowledge that restore overwrites all data on the target.",
    )
    restore_cmd.add_argument(
        "--allow-file-target",
        action="store_true",
        help="Allow restoring into a regular file for synthetic testing.",
    )
    restore_cmd.add_argument(
        "--skip-readback-verify",
        action="store_true",
        help="Skip post-restore read-back verification (unsafe; emits a warning).",
    )
    restore_cmd.add_argument(
        "--json", action="store_true", help="Output result as JSON."
    )
    restore_cmd.add_argument(
        "--zstd-bin", default="zstd", help="Path to zstd executable (default: zstd)."
    )

    return parser


def main(argv: Sequence[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)

    try:
        if args.command == "verify":
            result = verify_backup(
                args.backup_dir,
                decompressor=make_zstd_decompressor(args.zstd_bin),
            )
            if args.json:
                print(
                    json.dumps(
                        {
                            "isValid": result.is_valid,
                            "errors": list(result.errors),
                            "verifiedChunks": result.verified_chunks,
                            "totalRawBytes": result.total_raw_bytes,
                        },
                        indent=2,
                    )
                )
            elif result.is_valid:
                print(
                    f"OK: verified {result.verified_chunks} chunks "
                    f"({result.total_raw_bytes} bytes)."
                )
            else:
                for error in result.errors:
                    print(f"ERROR: {error}", file=sys.stderr)
            return 0 if result.is_valid else 1

        if args.command == "plan":
            manifest = load_manifest(args.backup_dir)
            plan = build_restore_plan(manifest, args.target_device)
            if args.json:
                print(
                    json.dumps(
                        {
                            "backupId": plan.backup_id,
                            "targetDevice": plan.target_device,
                            "diskSizeBytes": plan.disk_size_bytes,
                            "sectorSizeBytes": plan.sector_size_bytes,
                            "gptDiskId": plan.gpt_disk_id,
                            "partitions": list(plan.partitions),
                            "sgdiskCommands": [list(c) for c in plan.sgdisk_commands],
                        },
                        indent=2,
                    )
                )
            else:
                print(_format_plan_text(plan))
            return 0

        if args.command == "restore":
            verify_after_write = not args.skip_readback_verify
            result = restore_backup(
                backup_dir=args.backup_dir,
                target_device=args.target_device,
                confirm_disk_id=args.confirm_disk_id,
                understood_erase=args.i_understand_this_erases_target,
                allow_file_target=args.allow_file_target,
                verify_after_write=verify_after_write,
                decompressor=make_zstd_decompressor(args.zstd_bin),
                on_warning=lambda msg: print(f"WARNING: {msg}", file=sys.stderr),
            )
            if args.json:
                print(
                    json.dumps(
                        {
                            "targetDevice": result.target_device,
                            "verifiedChunks": result.verified_chunks,
                            "restoredPartitions": result.restored_partitions,
                            "restoredBytes": result.restored_bytes,
                            "sgdiskCommands": [list(c) for c in result.sgdisk_commands],
                            "sgdiskExecuted": result.sgdisk_executed,
                            "readbackVerified": result.readback_verified,
                        },
                        indent=2,
                    )
                )
            else:
                mode = "block device" if result.sgdisk_executed else "file target (sgdisk skipped)"
                rb_status = (
                    "read-back verified"
                    if result.readback_verified
                    else "read-back SKIPPED"
                )
                print(
                    f"OK: restored {result.restored_partitions} partitions "
                    f"({result.restored_bytes} bytes, {result.verified_chunks} chunks) "
                    f"to {result.target_device} [{mode}, {rb_status}]."
                )
            return 0
    except RestoreError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    parser.print_help(sys.stderr)
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
