#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
# Linux-only skeleton script to build a minimal Alpine Linux live recovery ISO.
#
# Bundles:
#   - python3 (runs /opt/stilldisk/restore.py)
#   - zstd (chunk decompression)
#   - sgdisk (GPT partition recreation; separate package from gptfdisk on Alpine)
#   - lsblk, blkid (target verification and disk discovery)
#   - ntfs-3g (read-only mounting of NTFS backup drives)
#
# Usage (on a Linux build host with Alpine tooling and xorriso installed):
#   ./recovery/build-iso.sh [output-iso-path]
#
# Note: Do not commit generated ISO files to the repository.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OUTPUT_ISO="${1:-${SCRIPT_DIR}/stilldisk-recovery.iso}"
WORK_DIR="${WORK_DIR:-}"
CREATED_WORK_DIR=0
ALPINE_VERSION="${ALPINE_VERSION:-3.25}"
ALPINE_ARCH="${ALPINE_ARCH:-x86_64}"
PACKAGES="python3 zstd sgdisk gptfdisk lsblk blkid ntfs-3g"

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

if [[ -z "${WORK_DIR}" ]]; then
    WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/stilldisk-iso.XXXXXX")"
    CREATED_WORK_DIR=1
fi

echo "Staging Stilldisk recovery overlay in ${WORK_DIR}..."
OVERLAY_DIR="${WORK_DIR}/overlay"
mkdir -p "${OVERLAY_DIR}/opt/stilldisk" "${OVERLAY_DIR}/etc"
install -m 0755 "${SCRIPT_DIR}/restore.py" "${OVERLAY_DIR}/opt/stilldisk/restore.py"

cat > "${OVERLAY_DIR}/etc/motd" <<'EOF'
Stilldisk Recovery Environment
Run: python3 /opt/stilldisk/restore.py --help
Verify a backup before restoring. Always double-check lsblk output.
EOF

cat > "${OVERLAY_DIR}/opt/stilldisk/packages.txt" <<EOF
${PACKAGES}
EOF

# Pack the Alpine apkovl overlay archive.
tar -C "${OVERLAY_DIR}" -czf "${WORK_DIR}/stilldisk.apkovl.tar.gz" .

# Next steps for a full bootable ISO build using Alpine's mkimage.sh:
#   1. Clone alpine-aports (branch ${ALPINE_VERSION}-stable) or install alpine-sdk.
#   2. Copy ${WORK_DIR}/stilldisk.apkovl.tar.gz into the mkimage profile.
#   3. Include packages: ${PACKAGES}
#   4. Run mkimage.sh --arch ${ALPINE_ARCH} --profile stilldisk --outdir "$(dirname "${OUTPUT_ISO}")"
#   5. Or assemble an existing Alpine netboot/standard ISO with xorriso:
#        xorriso -indev alpine-standard.iso -outdev "${OUTPUT_ISO}" \
#          -boot_image any replay -map "${WORK_DIR}/stilldisk.apkovl.tar.gz" /stilldisk.apkovl.tar.gz

echo "Skeleton check complete."
echo "Target ISO path: ${OUTPUT_ISO}"
echo "Alpine target: ${ALPINE_VERSION} (${ALPINE_ARCH})"
echo "Bundled packages: ${PACKAGES}"
echo "Complete the Alpine mkimage / xorriso step above on your Linux build host."
