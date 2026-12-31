#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
# Build a bootable Alpine Linux live recovery ISO (BIOS + UEFI) with Stilldisk's
# restore tool and all required packages pre-bundled for offline use.
#
# Usage (Linux host with python3, curl, tar, and xorriso installed):
#   ./recovery/build-iso.sh [output-iso-path]
#
# Optional environment overrides:
#   BASE_ISO           Path to an existing alpine-standard ISO to reuse.
#   WORK_DIR           Scratch directory (preserved when supplied).
#   ALPINE_BRANCH      Alpine mirror branch (default: v3.25).
#   ALPINE_VERSION     Alpine release version (default: 3.25.1).
#   ALPINE_ARCH        Target architecture (default: x86_64).
#   ALPINE_ISO_SHA256  Expected SHA-256 of the base Alpine ISO.
#
# Note: Do not commit generated ISO files to the repository.

set -euo pipefail

usage() {
    cat <<'EOF'
Usage: ./recovery/build-iso.sh [output-iso-path]

Builds a standalone BIOS+UEFI bootable Alpine Linux live recovery ISO containing
/opt/stilldisk/restore.py, a stilldisk-restore CLI wrapper, and all required
offline .apk packages (python3, zstd, sgdisk, gptfdisk, lsblk, blkid, ntfs-3g,
exfatprogs, dosfstools).
EOF
}

if [[ "${1:-}" == "-h" || "${1:-}" == "--help" ]]; then
    usage
    exit 0
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUTPUT_ISO="${1:-${SCRIPT_DIR}/stilldisk-recovery.iso}"
mkdir -p "$(dirname "${OUTPUT_ISO}")"
OUTPUT_DIR="$(cd "$(dirname "${OUTPUT_ISO}")" && pwd)"
OUTPUT_ISO="${OUTPUT_DIR}/$(basename "${OUTPUT_ISO}")"

WORK_DIR="${WORK_DIR:-}"
CREATED_WORK_DIR=0
BASE_ISO="${BASE_ISO:-}"
ALPINE_BRANCH="${ALPINE_BRANCH:-v3.25}"
ALPINE_VERSION="${ALPINE_VERSION:-3.25.1}"
ALPINE_ARCH="${ALPINE_ARCH:-x86_64}"
DEFAULT_VERSION="3.25.1"
DEFAULT_ARCH="x86_64"
DEFAULT_ISO_SHA256="13057c3b790989a1a37a7543818545152a78d6eb7e90c8cbe7b48e98fc19fbc9"
ALPINE_ISO_SHA256="${ALPINE_ISO_SHA256:-}"
ALPINE_MIRROR="${ALPINE_MIRROR:-https://dl-cdn.alpinelinux.org/alpine}"
VOLID="STILLDISK_REC"
PACKAGES="python3 zstd sgdisk gptfdisk lsblk blkid ntfs-3g exfatprogs dosfstools"

cleanup() {
    if [[ "${CREATED_WORK_DIR}" -eq 1 && -n "${WORK_DIR}" ]]; then
        rm -rf "${WORK_DIR}"
    fi
}
trap cleanup EXIT

if [[ "$(uname -s)" != "Linux" ]]; then
    echo "ERROR: build-iso.sh is a Linux-only build script." >&2
    exit 1
fi

require_cmd() {
    local cmd="$1"
    if ! command -v "${cmd}" >/dev/null 2>&1; then
        echo "ERROR: Required build tool not found: ${cmd}" >&2
        exit 1
    fi
}

require_cmd xorriso
require_cmd tar
require_cmd python3
require_cmd curl
require_cmd sha256sum

if [[ -z "${WORK_DIR}" ]]; then
    WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/stilldisk-iso.XXXXXX")"
    CREATED_WORK_DIR=1
fi
mkdir -p "${WORK_DIR}"

if [[ -z "${ALPINE_ISO_SHA256}" && "${ALPINE_VERSION}" == "${DEFAULT_VERSION}" && "${ALPINE_ARCH}" == "${DEFAULT_ARCH}" ]]; then
    ALPINE_ISO_SHA256="${DEFAULT_ISO_SHA256}"
fi

ISO_NAME="alpine-standard-${ALPINE_VERSION}-${ALPINE_ARCH}.iso"
ISO_URL="${ALPINE_MIRROR}/${ALPINE_BRANCH}/releases/${ALPINE_ARCH}/${ISO_NAME}"

if [[ -z "${BASE_ISO}" ]]; then
    BASE_ISO="${WORK_DIR}/${ISO_NAME}"
    echo "Downloading ${ISO_URL}..."
    curl -fSL --retry 3 --retry-delay 2 -o "${BASE_ISO}" "${ISO_URL}"
fi

if [[ ! -f "${BASE_ISO}" ]]; then
    echo "ERROR: Base Alpine ISO not found: ${BASE_ISO}" >&2
    exit 1
fi

if [[ -z "${ALPINE_ISO_SHA256}" ]]; then
    echo "Fetching expected SHA-256 for ${ISO_NAME}..."
    ALPINE_ISO_SHA256="$(curl -fSL --retry 3 --retry-delay 2 "${ISO_URL}.sha256" | awk 'NR==1 {print tolower($1)}')"
fi

ACTUAL_SHA256="$(sha256sum "${BASE_ISO}" | awk '{print tolower($1)}')"
EXPECTED_SHA256="$(echo "${ALPINE_ISO_SHA256}" | tr '[:upper:]' '[:lower:]')"
if [[ "${ACTUAL_SHA256}" != "${EXPECTED_SHA256}" ]]; then
    echo "ERROR: Base ISO SHA-256 mismatch!" >&2
    echo "  Expected: ${EXPECTED_SHA256}" >&2
    echo "  Actual:   ${ACTUAL_SHA256}" >&2
    exit 1
fi
echo "Verified base ISO SHA-256: ${ACTUAL_SHA256}"

APKS_DIR="${WORK_DIR}/stilldisk-apks"
rm -rf "${APKS_DIR}"
mkdir -p "${APKS_DIR}"

echo "Resolving and downloading offline Alpine packages: ${PACKAGES}"
python3 - "${ALPINE_MIRROR}/${ALPINE_BRANCH}" "${ALPINE_ARCH}" "${APKS_DIR}" ${PACKAGES} <<'PYEOF'
import base64
import hashlib
import io
import os
import sys
import tarfile
import urllib.request
import zlib

base_url = sys.argv[1].rstrip("/")
arch = sys.argv[2]
out_dir = sys.argv[3]
targets = sys.argv[4:]
repos = ["main", "community"]

def fetch_bytes(url: str) -> bytes:
    req = urllib.request.Request(url, headers={"User-Agent": "stilldisk-build-iso/1.0"})
    with urllib.request.urlopen(req, timeout=60) as resp:
        return resp.read()

def parse_index(repo: str):
    url = f"{base_url}/{repo}/{arch}/APKINDEX.tar.gz"
    print(f"  Fetching {url}")
    raw_gz = fetch_bytes(url)
    pkgs = []
    with tarfile.open(fileobj=io.BytesIO(raw_gz), mode="r:gz") as tf:
        member = tf.extractfile("APKINDEX")
        if member is None:
            raise RuntimeError(f"APKINDEX missing from {url}")
        raw = member.read().decode("utf-8", errors="replace")
    for block in raw.strip().split("\n\n"):
        entry = {"_repo": repo}
        for line in block.splitlines():
            if len(line) >= 2 and line[1] == ":":
                entry[line[0]] = line[2:]
        if "P" in entry and "V" in entry:
            pkgs.append(entry)
    return pkgs

def strip_ver(token: str) -> str:
    for sep in (">=", "<=", "=", "~", ">", "<"):
        if sep in token:
            token = token.split(sep, 1)[0]
    return token.strip()

def pick_provider(name: str, by_name: dict, by_provide: dict):
    if name in by_name:
        return by_name[name]
    cands = by_provide.get(name, [])
    if not cands:
        return None
    def rank(p):
        prio = 0
        try:
            prio = int(p.get("k", "0"))
        except ValueError:
            prio = 0
        return (0 if p.get("_repo") == "main" else 1, -prio, p["P"])
    return sorted(cands, key=rank)[0]

def verify_apk(data: bytes, pkg: dict, fname: str) -> None:
    expected_size = int(pkg["S"]) if "S" in pkg else None
    if expected_size is not None and len(data) != expected_size:
        raise RuntimeError(f"{fname}: size mismatch (expected {expected_size}, got {len(data)})")
    expected_checksum = pkg.get("C", "")
    if expected_checksum.startswith("Q1"):
        pos = 0
        streams = []
        while pos < len(data):
            dec = zlib.decompressobj(16 + zlib.MAX_WBITS)
            dec.decompress(data[pos:])
            end = len(data) - len(dec.unused_data)
            streams.append(data[pos:end])
            pos = end
        # APK v2 layout: [signature][control][data] (or [control][data] when unsigned)
        ctrl = streams[1] if len(streams) >= 3 else (streams[0] if streams else b"")
        actual_checksum = "Q1" + base64.b64encode(hashlib.sha1(ctrl).digest()).decode("ascii")
        if actual_checksum != expected_checksum:
            raise RuntimeError(
                f"{fname}: APK control checksum mismatch (expected {expected_checksum}, got {actual_checksum})"
            )

by_name = {}
by_provide = {}
for repo in repos:
    for pkg in parse_index(repo):
        by_name[pkg["P"]] = pkg
        by_provide.setdefault(pkg["P"], []).append(pkg)
        for prov in pkg.get("p", "").split():
            pname = strip_ver(prov)
            if pname:
                by_provide.setdefault(pname, []).append(pkg)

needed = {}
queue = list(targets)
missing_targets = []
while queue:
    tok = queue.pop(0)
    if not tok or tok.startswith("!"):
        continue
    name = strip_ver(tok)
    if not name:
        continue
    pkg = pick_provider(name, by_name, by_provide)
    if pkg is None:
        if tok in targets:
            missing_targets.append(tok)
        else:
            print(f"  WARN: unresolved transitive dependency: {tok}", file=sys.stderr)
        continue
    pname = pkg["P"]
    if pname in needed:
        continue
    needed[pname] = pkg
    for dep in pkg.get("D", "").split():
        if dep and not dep.startswith("!"):
            dname = strip_ver(dep)
            if dname and dname not in needed:
                queue.append(dname)

if missing_targets:
    raise RuntimeError(f"Requested packages not found in APKINDEX: {', '.join(missing_targets)}")

total_bytes = 0
for pname, pkg in sorted(needed.items()):
    fname = f"{pkg['P']}-{pkg['V']}.apk"
    url = f"{base_url}/{pkg['_repo']}/{arch}/{fname}"
    data = fetch_bytes(url)
    verify_apk(data, pkg, fname)
    with open(os.path.join(out_dir, fname), "wb") as f:
        f.write(data)
    total_bytes += len(data)

print(f"  Downloaded and verified {len(needed)} APKs ({total_bytes / (1024 * 1024):.2f} MiB)")
PYEOF

STILLDISK_DIR="${WORK_DIR}/stilldisk"
rm -rf "${STILLDISK_DIR}"
mkdir -p "${STILLDISK_DIR}"
install -m 0755 "${SCRIPT_DIR}/restore.py" "${STILLDISK_DIR}/restore.py"
install -m 0644 "${SCRIPT_DIR}/README.md" "${STILLDISK_DIR}/README.md"
printf '%s\n' "${PACKAGES}" > "${STILLDISK_DIR}/packages.txt"

echo "Building Alpine apkovl overlay..."
python3 - "${SCRIPT_DIR}" "${WORK_DIR}/localhost.apkovl.tar.gz" "${PACKAGES}" "${VOLID}" <<'PYEOF'
import io
import os
import sys
import tarfile

script_dir = sys.argv[1]
out_tar = sys.argv[2]
packages = sys.argv[3]
volid = sys.argv[4]

START_SCRIPT = f"""#!/bin/sh
set -eu
LOG=/tmp/stilldisk-init.log

log() {{
    MSG="[STILLDISK] $(date -u +%Y-%m-%dT%H:%M:%SZ) $*"
    echo "$MSG" >> "$LOG"
    echo "$MSG" > /dev/console 2>/dev/null || true
    if [ -w /dev/ttyS0 ]; then
        echo "$MSG" > /dev/ttyS0 2>/dev/null || true
    fi
}}

log "Initializing Stilldisk recovery environment..."

if [ ! -d /lib/modules ]; then
    mkdir -p /.modloop
    for ML in /media/*/boot/modloop-lts; do
        if [ -f "$ML" ]; then
            mount -t squashfs -o loop,ro "$ML" /.modloop >> "$LOG" 2>&1 || true
            ln -sfn /.modloop/modules /lib/modules
            break
        fi
    done
fi

for MOD in ahci nvme vmd usb_storage uas sd_mod fuse exfat vfat; do
    modprobe "$MOD" >> "$LOG" 2>&1 || true
done

APK_DIR=""
for D in /media/*/stilldisk-apks; do
    if [ -d "$D" ]; then
        APK_DIR="$D"
        break
    fi
done

if [ -z "$APK_DIR" ]; then
    mkdir -p /run/stilldisk-media
    for DEV in /dev/disk/by-label/{volid} /dev/sr0 /dev/sr1 /dev/sr2; do
        if [ -b "$DEV" ]; then
            if mount -t iso9660 -o ro "$DEV" /run/stilldisk-media 2>/dev/null; then
                if [ -d /run/stilldisk-media/stilldisk-apks ]; then
                    APK_DIR=/run/stilldisk-media/stilldisk-apks
                    break
                fi
                umount /run/stilldisk-media 2>/dev/null || true
            fi
        fi
    done
fi

if [ -z "$APK_DIR" ]; then
    log "ERROR: Could not locate bundled stilldisk-apks directory on recovery media."
    exit 1
fi

log "Installing offline packages from $APK_DIR..."
apk add --no-network --force-non-repository --no-progress "$APK_DIR"/*.apk >> "$LOG" 2>&1

touch /run/stilldisk-ready
log "READY: python3 $(python3 --version 2>&1), zstd, sgdisk, lsblk, blkid, ntfs-3g installed."
log "Usage: stilldisk-restore --help"
if command -v lsblk >/dev/null 2>&1; then
    lsblk -o NAME,SIZE,TYPE,FSTYPE,LABEL,MODEL >> "$LOG" 2>&1 || true
    lsblk -o NAME,SIZE,TYPE,FSTYPE,LABEL,MODEL > /dev/console 2>/dev/null || true
    if [ -w /dev/ttyS0 ]; then
        lsblk -o NAME,SIZE,TYPE,FSTYPE,LABEL,MODEL > /dev/ttyS0 2>/dev/null || true
    fi
fi
"""

WRAPPER_SCRIPT = """#!/bin/sh
exec python3 /opt/stilldisk/restore.py "$@"
"""

MOTD = """
====================================================================
 Stilldisk Recovery Environment (Alpine Linux live, offline-ready)
====================================================================
  Verify:  stilldisk-restore verify /mnt/backup/<dir>
  Plan:    stilldisk-restore plan /mnt/backup/<dir> --target-device /dev/sdX
  Restore: stilldisk-restore restore /mnt/backup/<dir> \\
             --target-device /dev/sdX \\
             --confirm-disk-id <GPT-DISK-GUID-OR-SERIAL> \\
             --i-understand-this-erases-target

Always double-check `lsblk` output before restoring. Restoring erases the target disk.
Init log: /tmp/stilldisk-init.log
"""

def add_bytes(tf: tarfile.TarFile, name: str, data: bytes, mode: int = 0o644) -> None:
    ti = tarfile.TarInfo(name=name)
    ti.size = len(data)
    ti.mode = mode
    ti.mtime = 1700000000
    tf.addfile(ti, io.BytesIO(data))

def add_dir(tf: tarfile.TarFile, name: str, mode: int = 0o755) -> None:
    ti = tarfile.TarInfo(name=name)
    ti.type = tarfile.DIRTYPE
    ti.mode = mode
    ti.mtime = 1700000000
    tf.addfile(ti)

def add_symlink(tf: tarfile.TarFile, name: str, target: str) -> None:
    ti = tarfile.TarInfo(name=name)
    ti.type = tarfile.SYMTYPE
    ti.linkname = target
    ti.mode = 0o777
    ti.mtime = 1700000000
    tf.addfile(ti)

with open(os.path.join(script_dir, "restore.py"), "rb") as f:
    restore_bytes = f.read().replace(b"\r\n", b"\n")
with open(os.path.join(script_dir, "README.md"), "rb") as f:
    readme_bytes = f.read().replace(b"\r\n", b"\n")

with tarfile.open(out_tar, "w:gz") as tf:
    for d in [
        "etc",
        "etc/local.d",
        "etc/runlevels",
        "etc/runlevels/default",
        "opt",
        "opt/stilldisk",
        "usr",
        "usr/local",
        "usr/local/bin",
    ]:
        add_dir(tf, d)
    add_bytes(tf, "etc/local.d/stilldisk.start", START_SCRIPT.replace("\r\n", "\n").encode("utf-8"), mode=0o755)
    add_symlink(tf, "etc/runlevels/default/local", "/etc/init.d/local")
    add_bytes(tf, "etc/hostname", b"stilldisk-recovery\n", mode=0o644)
    add_bytes(tf, "etc/motd", MOTD.replace("\r\n", "\n").encode("utf-8"), mode=0o644)
    add_bytes(tf, "opt/stilldisk/restore.py", restore_bytes, mode=0o755)
    add_bytes(tf, "opt/stilldisk/README.md", readme_bytes, mode=0o644)
    add_bytes(tf, "opt/stilldisk/packages.txt", (packages + "\n").encode("utf-8"), mode=0o644)
    add_bytes(tf, "usr/local/bin/stilldisk-restore", WRAPPER_SCRIPT.encode("utf-8"), mode=0o755)

print(f"  Wrote {out_tar} ({os.path.getsize(out_tar)} bytes)")
PYEOF

rm -f "${OUTPUT_ISO}"
echo "Assembling hybrid BIOS+UEFI ISO with xorriso..."
xorriso \
    -indev "${BASE_ISO}" \
    -outdev "${OUTPUT_ISO}" \
    -boot_image any replay \
    -volid "${VOLID}" \
    -map "${APKS_DIR}" /stilldisk-apks \
    -map "${WORK_DIR}/localhost.apkovl.tar.gz" /localhost.apkovl.tar.gz \
    -map "${STILLDISK_DIR}" /stilldisk

echo "Verifying generated ISO layout..."
xorriso -indev "${OUTPUT_ISO}" -ls / >/dev/null
xorriso -indev "${OUTPUT_ISO}" -find /localhost.apkovl.tar.gz -maxdepth 1 | grep -q '/localhost.apkovl.tar.gz'
xorriso -indev "${OUTPUT_ISO}" -find /stilldisk-apks -maxdepth 1 | grep -q '/stilldisk-apks'
xorriso -indev "${OUTPUT_ISO}" -find /stilldisk/restore.py -maxdepth 2 | grep -q '/stilldisk/restore.py'

echo "Built Stilldisk recovery ISO: ${OUTPUT_ISO}"
sha256sum "${OUTPUT_ISO}"
