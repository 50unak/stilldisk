# 0004: Use a minimal Linux live ISO for bare-metal restore

Status: Accepted
Context: Restoring a wiped Windows OS disk requires a bootable recovery environment. Microsoft WinPE binaries cannot be redistributed inside an open-source repository.
Decision: Build the v0 recovery environment as a minimal, scripted Linux live ISO that reads `manifest.json`, verifies chunk SHA-256 hashes, recreates GPT partitions, and writes restored partition data.
Why: Linux live ISO components are openly redistributable under FOSS licenses and work cleanly in VMware VMs.
Consequences: Secure Boot handling and Windows-only drivers need explicit testing before real-hardware support. An optional local WinPE builder (using Microsoft's free Windows ADK on the user's PC) may be added in a later ADR.
