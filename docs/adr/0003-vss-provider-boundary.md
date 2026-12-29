# 0003: Hide Windows VSS behind an IVssProvider interface

Status: Accepted
Context: Live Windows backups require Volume Shadow Copy Service (VSS). `AlphaVSS` is Apache-2.0-licensed and uses a C++/CLI bridge that must be verified on `.NET 10`.
Decision: Define a minimal `IVssProvider` interface inside `Stilldisk.Vss`. Implement it first with `AlphaVSS`. Never call `AlphaVSS` directly from `Stilldisk.Engine` or `Stilldisk.Cli`.
Why: This keeps engine tests fast using a fake VSS provider and lets us swap to P/Invoke or a native C++ helper if `AlphaVSS` has `.NET 10` compatibility issues.
Consequences: Milestone 0 must run a real VSS snapshot smoke test inside a Windows 11 VM before building capture logic.
