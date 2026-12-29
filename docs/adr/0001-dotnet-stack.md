# 0001: Use C# and .NET 10 for the Windows engine and CLI

Status: Accepted
Context: We need one language for Windows disk discovery, VSS snapshots, hashing, CLI, and a future desktop UI. `.NET 10 SDK` is already installed on the development PC.
Decision: Use C# on `.NET 10` (`net10.0-windows` for Windows-specific projects, `net10.0` for pure format/core libraries).
Why: .NET provides strong typing, fast build times, mature Windows interop, and built-in testing. Splitting pure libraries (`net10.0`) lets fast unit tests run on both Windows and Linux CI runners.
Consequences: Windows-only code (`Stilldisk.Vss`, `Stilldisk.Disk`) must stay isolated behind interfaces so `Stilldisk.Format` and `Stilldisk.Engine` stay testable without Windows privileges.
