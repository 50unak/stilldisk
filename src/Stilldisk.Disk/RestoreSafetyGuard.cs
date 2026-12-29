using System.Text.RegularExpressions;

namespace Stilldisk.Disk;

/// <summary>
/// Enforces explicit target identification and OS-disk protection before any restore write.
/// </summary>
public static partial class RestoreSafetyGuard
{
    private static readonly HashSet<string> PlaceholderSerials = new(StringComparer.OrdinalIgnoreCase)
    {
        "N/A",
        "NA",
        "NONE",
        "UNKNOWN",
        "DEFAULT STRING",
        "NOT SPECIFIED",
        "TO BE FILLED BY O.E.M.",
        "INVALID",
    };

    public static RestoreTargetValidation ValidateRestoreTarget(
        IReadOnlyList<DiskDescriptor> disks,
        RestoreSafetyRequest request,
        long? requiredMinSizeBytes = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ValidateRestoreTarget(
            disks,
            request.TargetIdentifier,
            request.ConfirmNonOsDisk,
            requiredMinSizeBytes);
    }

    public static RestoreTargetValidation ValidateRestoreTarget(
        IReadOnlyList<DiskDescriptor> disks,
        string? targetIdentifier,
        bool confirmNonOsDisk,
        long? requiredMinSizeBytes = null)
    {
        ArgumentNullException.ThrowIfNull(disks);
        if (requiredMinSizeBytes is < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requiredMinSizeBytes),
                requiredMinSizeBytes,
                "Minimum required disk size cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(targetIdentifier))
        {
            return RestoreTargetValidation.Reject(
                "Target disk identifier is required. Supply a GPT disk GUID or serial number.");
        }

        if (!confirmNonOsDisk)
        {
            return RestoreTargetValidation.Reject(
                "Restore requires explicit confirmation that the target is not the live OS disk.");
        }

        string identifier = targetIdentifier.Trim();
        if (PhysicalDriveNameRegex().IsMatch(identifier))
        {
            return RestoreTargetValidation.Reject(
                $"Target identifier '{identifier}' is a disk number path. Supply a GPT disk GUID or serial number.");
        }

        List<DiskDescriptor> matches = [];
        bool matchedDiskMissingIds = false;

        foreach (DiskDescriptor disk in disks)
        {
            if (disk is null)
            {
                continue;
            }

            if (!HasUsableGptDiskId(disk.GptDiskId) && !HasUsableSerialNumber(disk.SerialNumber))
            {
                if (MatchesRawIdentifier(disk.GptDiskId, identifier) ||
                    MatchesRawIdentifier(disk.SerialNumber, identifier))
                {
                    matchedDiskMissingIds = true;
                }

                continue;
            }

            if (MatchesUsableIdentifier(disk, identifier))
            {
                matches.Add(disk);
            }
        }

        if (matches.Count == 0)
        {
            if (matchedDiskMissingIds)
            {
                return RestoreTargetValidation.Reject(
                    "Target disk is missing both a valid GPT disk GUID and a serial number.");
            }

            return RestoreTargetValidation.Reject(
                $"No disk matched target identifier '{identifier}'. Disk numbers are not accepted.");
        }

        if (matches.Count > 1)
        {
            return RestoreTargetValidation.Reject(
                $"Target identifier '{identifier}' is ambiguous. It matched {matches.Count} disks.");
        }

        DiskDescriptor target = matches[0];
        if (!HasUsableGptDiskId(target.GptDiskId) && !HasUsableSerialNumber(target.SerialNumber))
        {
            return RestoreTargetValidation.Reject(
                $"Disk {target.Number} is missing both a valid GPT disk GUID and a serial number.");
        }

        if (target.IsOsDisk)
        {
            return RestoreTargetValidation.Reject(
                $"Refusing to restore to disk {target.Number} ({target.Model}): it is the live OS disk.");
        }

        if (requiredMinSizeBytes.HasValue && target.SizeBytes < requiredMinSizeBytes.Value)
        {
            return RestoreTargetValidation.Reject(
                $"Disk {target.Number} ({target.SizeBytes} bytes) is smaller than the required {requiredMinSizeBytes.Value} bytes.");
        }

        return RestoreTargetValidation.Allow(target);
    }

    private static bool MatchesUsableIdentifier(DiskDescriptor disk, string identifier)
    {
        if (HasUsableGptDiskId(disk.GptDiskId) && MatchesIdentifierValue(disk.GptDiskId, identifier))
        {
            return true;
        }

        if (HasUsableSerialNumber(disk.SerialNumber) && MatchesIdentifierValue(disk.SerialNumber, identifier))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesRawIdentifier(string? candidate, string identifier)
    {
        return !string.IsNullOrWhiteSpace(candidate) && MatchesIdentifierValue(candidate, identifier);
    }

    private static bool MatchesIdentifierValue(string candidate, string identifier)
    {
        string trimmed = candidate.Trim();
        return string.Equals(trimmed, identifier, StringComparison.OrdinalIgnoreCase) ||
               TryMatchGuid(trimmed, identifier);
    }

    private static bool TryMatchGuid(string? candidate, string identifier)
    {
        return Guid.TryParse(candidate, out Guid candidateGuid) &&
               Guid.TryParse(identifier, out Guid identifierGuid) &&
               candidateGuid == identifierGuid;
    }

    private static bool HasUsableGptDiskId(string? gptDiskId)
    {
        if (string.IsNullOrWhiteSpace(gptDiskId))
        {
            return false;
        }

        return !(Guid.TryParse(gptDiskId.Trim(), out Guid parsed) && parsed == Guid.Empty);
    }

    private static bool HasUsableSerialNumber(string? serialNumber)
    {
        if (string.IsNullOrWhiteSpace(serialNumber))
        {
            return false;
        }

        string trimmed = serialNumber.Trim();
        if (PlaceholderSerials.Contains(trimmed))
        {
            return false;
        }

        bool hasNonZeroCharacter = false;
        foreach (char ch in trimmed)
        {
            if (ch is not ('0' or '-' or ' ' or ':'))
            {
                hasNonZeroCharacter = true;
                break;
            }
        }

        return hasNonZeroCharacter;
    }

    [GeneratedRegex(@"^(?:\\\\\.\\)?PhysicalDrive\d+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PhysicalDriveNameRegex();
}
