# 0006: Use VMware Workstation Pro for isolated backup and restore tests

Status: Accepted
Context: The host PC runs Windows 11 Home (no Hyper-V) and already has VMware Workstation Pro 26.0 installed with `vmrun.exe`.
Decision: Run all live VSS capture, disk wipe, recovery ISO boot, and OS boot verification inside isolated VMware VMs with virtual target disks.
Why: Testing inside VMs prevents accidental host data loss and allows automated snapshot/reset cycles via `vmrun.exe`.
Consequences: VM tests do not catch every real-hardware issue (Secure Boot, NVMe RAID/VMD, USB controller quirks). Real-hardware testing on a dedicated spare machine is required before any non-alpha release.
