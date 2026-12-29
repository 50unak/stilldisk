namespace Stilldisk.Vss;

/// <summary>
/// Runs a Milestone 0 VSS probe and copy-mode snapshot lifecycle check inside a Windows test VM.
/// </summary>
public static class VssSmokeProbe
{
    public static async Task<VssSmokeResult> RunAsync(
        IVssProvider provider,
        string volumePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);

        VssProbeResult probe = provider.Probe();
        if (!probe.IsAvailable)
        {
            return new VssSmokeResult(
                Probe: probe,
                Succeeded: false,
                SnapshotId: null,
                SnapshotDevicePath: null,
                Details: $"Probe failed: {probe.Details}");
        }

        await using IVssSnapshotHandle handle = await provider
            .CreateSnapshotAsync(volumePath, VssBackupMode.Copy, cancellationToken)
            .ConfigureAwait(false);

        bool valid = handle.SnapshotId != Guid.Empty &&
                     !string.IsNullOrWhiteSpace(handle.SnapshotDevicePath);

        string details = valid
            ? $"Created and verified snapshot {handle.SnapshotId} for '{handle.VolumePath}'."
            : $"Snapshot handle returned incomplete metadata for '{handle.VolumePath}'.";

        return new VssSmokeResult(
            Probe: probe,
            Succeeded: valid,
            SnapshotId: handle.SnapshotId,
            SnapshotDevicePath: handle.SnapshotDevicePath,
            Details: details);
    }
}
