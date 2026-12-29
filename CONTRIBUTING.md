# CONTRIBUTING.md

Keep this file short. Read the linked docs instead of guessing.

## Project
Stilldisk is a standalone, single-PC Windows live disk-imaging backup tool (`GPL-3.0-or-later`).

## Required reading
- Spec: [docs/spec/v0-mvp.md](docs/spec/v0-mvp.md)
- ADRs:
  - [0001: .NET 10 stack](docs/adr/0001-dotnet-stack.md)
  - [0002: Open image format](docs/adr/0002-open-image-format.md)
  - [0003: VSS provider boundary](docs/adr/0003-vss-provider-boundary.md)
  - [0004: Linux recovery ISO](docs/adr/0004-linux-recovery-iso.md)
  - [0005: License and safety guards](docs/adr/0005-license-and-safety-guards.md)
  - [0006: VMware test harness](docs/adr/0006-vmware-test-harness.md)

## Working rules
- Write specs and ADRs before implementation.
- Keep PRs small (~300 lines per layer) and stacked:
  `main` -> `format` -> `disk` -> `vss` -> `engine` -> `cli` -> `recovery` -> `ui`.
- Use one git worktree and branch per independent task.
- Never commit disk images, VM files, ISOs, or secrets.
- Use Simplified Technical English in docs, comments, and PR summaries: short sentences, one idea each.

## Safety rules (non-negotiable)
- Never test destructive disk writes on the host PC. Use the VMware harness only.
- Restore code must refuse to write unless the caller supplies an explicit target disk GUID/serial and confirms it is not the live OS disk.

## Human review required before merge
- Any ADR or format schema change.
- Any VSS call, privilege escalation, or raw disk/partition read or write.
- Any recovery/restore script logic.
- Any encryption, hashing, or key handling change.
