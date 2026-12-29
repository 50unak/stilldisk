# 0005: License under GPL-3.0-or-later with explicit restore safety guards

Status: Accepted
Context: Popular free backup tools have previously closed or discontinued their free editions. Also, a bug in restore code can destroy a user's entire disk.
Decision: License the repository under `GPL-3.0-or-later`. Enforce safety locks in code: any write to a disk requires an explicit target disk serial or GUID and must reject the live OS disk.
Why: GPL-3.0-or-later keeps derivatives free and open. Hard safety locks reduce the blast radius of operator mistakes.
Consequences: Contributors must keep code compatible with `GPL-3.0-or-later`. Automated tests must assert that missing or OS-matching targets are rejected before any write runs.
