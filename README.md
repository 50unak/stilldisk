# Stilldisk

Free, open-source, standalone Windows live disk-imaging backup tool.

Back up an entire Windows PC (OS, apps, settings, files) to an external drive while Windows keeps running. Restore onto a blank drive with a bootable recovery USB.

Status: **Pre-alpha (architecture and specification).** Do not use on real data yet.

## Goals
- Live Windows backups via Volume Shadow Copy Service (VSS). No reboot needed.
- Simple single-PC setup. No server required.
- Open, documented backup format with SHA-256 verification.
- Bootable open-source recovery media for bare-metal restores.
- GPL-3.0-or-later license so the tool stays free and open.

## Start here
- [v0 MVP Specification](docs/spec/v0-mvp.md)
- [Architecture Decision Records](docs/adr/)
- [Contributor Guide](CONTRIBUTING.md)

## Safety warning
Restoring a disk image overwrites target partitions. Early versions are tested **only inside VMs**.
Always verify backups and confirm the target disk serial/GUID before any restore.

## License
GNU General Public License v3.0 or later (`GPL-3.0-or-later`). See [LICENSE](LICENSE).
