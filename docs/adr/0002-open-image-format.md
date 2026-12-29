# 0002: Use an open JSON manifest and chunked compressed images

Status: Accepted
Context: Backups must be auditable, verifiable, and readable from both Windows and a Linux recovery ISO without proprietary tools.
Decision: Store each backup as a directory containing `manifest.json` (format version, disk size, GPT GUID, partition table, chunk list with SHA-256 hashes) and content-addressed Zstandard-compressed chunk files.
Why: JSON is easy to inspect and version. Fixed-size chunks make SHA-256 verification and future incremental backups simple. Zstandard gives fast compression with open licensing.
Consequences: v0 uses slightly more disk space than custom binary formats. Any schema change requires a version bump and an updated ADR.
