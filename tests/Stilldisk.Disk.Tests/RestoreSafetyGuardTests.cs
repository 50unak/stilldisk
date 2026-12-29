namespace Stilldisk.Disk.Tests;

public sealed class RestoreSafetyGuardTests
{
    private const string OsGptId = "11111111-2222-3333-4444-555555555555";
    private const string DataGptId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string OsSerial = "OS-DISK-001";
    private const string DataSerial = "DATA-DISK-002";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void RejectsMissingOrWhitespaceTargetIdentifier(string? identifier)
    {
        DiskDescriptor[] disks = [CreateDataDisk()];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            identifier,
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.NotNull(result.RejectionReason);
    }

    [Fact]
    public void RejectsWhenNonOsConfirmationIsFalse()
    {
        DiskDescriptor[] disks = [CreateDataDisk()];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            DataGptId,
            confirmNonOsDisk: false);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("confirmation", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsOsDiskByGptIdEvenWhenConfirmed()
    {
        DiskDescriptor[] disks = [CreateOsDisk(), CreateDataDisk()];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            OsGptId.ToUpperInvariant(),
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("OS disk", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsOsDiskBySerialEvenWhenConfirmed()
    {
        DiskDescriptor[] disks = [CreateOsDisk(), CreateDataDisk()];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            OsSerial.ToLowerInvariant(),
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("OS disk", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsDiskNumberAsTargetIdentifier()
    {
        DiskDescriptor[] disks = [CreateDataDisk(number: 1)];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            "1",
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
    }

    [Fact]
    public void RejectsAmbiguousDuplicateSerialNumber()
    {
        DiskDescriptor[] disks =
        [
            CreateDataDisk(number: 1, gptDiskId: "aaaaaaaa-0000-0000-0000-000000000001", serial: "DUP-SERIAL"),
            CreateDataDisk(number: 2, gptDiskId: "aaaaaaaa-0000-0000-0000-000000000002", serial: "dup-serial"),
        ];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            "DUP-SERIAL",
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("ambiguous", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsDiskMissingBothGptIdAndSerialNumber()
    {
        DiskDescriptor[] disks =
        [
            CreateDataDisk(gptDiskId: Guid.Empty.ToString("D"), serial: "   "),
        ];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            Guid.Empty.ToString("D"),
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("missing", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsTargetDiskSmallerThanRequiredMinimumSize()
    {
        DiskDescriptor[] disks = [CreateDataDisk(sizeBytes: 1000)];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            DataGptId,
            confirmNonOsDisk: true,
            requiredMinSizeBytes: 1001);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("smaller", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AllowsNonOsDiskMatchedByGptIdCaseInsensitively()
    {
        DiskDescriptor expected = CreateDataDisk(sizeBytes: 500_000_000_000);
        DiskDescriptor[] disks = [CreateOsDisk(), expected];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            $"  {DataGptId.ToUpperInvariant()}  ",
            confirmNonOsDisk: true,
            requiredMinSizeBytes: 500_000_000_000);

        Assert.True(result.Allowed);
        Assert.Equal(expected, result.TargetDisk);
        Assert.Null(result.RejectionReason);
    }

    [Fact]
    public void AllowsNonOsDiskMatchedBySerialNumberCaseInsensitively()
    {
        DiskDescriptor expected = CreateDataDisk();
        RestoreSafetyRequest request = new()
        {
            TargetIdentifier = DataSerial.ToLowerInvariant(),
            ConfirmNonOsDisk = true,
        };

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            [CreateOsDisk(), expected],
            request);

        Assert.True(result.Allowed);
        Assert.Equal(expected, result.TargetDisk);
        Assert.Null(result.RejectionReason);
    }

    [Fact]
    public void ThrowsForNegativeRequiredMinimumSize()
    {
        DiskDescriptor[] disks = [CreateDataDisk()];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RestoreSafetyGuard.ValidateRestoreTarget(disks, DataGptId, confirmNonOsDisk: true, requiredMinSizeBytes: -1));
    }

    [Theory]
    [InlineData("PhysicalDrive0")]
    [InlineData("physicaldrive1")]
    [InlineData(@"\\.\PhysicalDrive2")]
    public void RejectsPhysicalDriveNamesEvenIfMatchingSerial(string identifier)
    {
        DiskDescriptor[] disks = [CreateDataDisk(number: 1, serial: identifier)];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            identifier,
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("disk number", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("00000000")]
    [InlineData("0000-0000")]
    [InlineData("N/A")]
    [InlineData("NONE")]
    [InlineData("UNKNOWN")]
    [InlineData("Default string")]
    public void RejectsPlaceholderSerialNumbersAsUnusable(string placeholder)
    {
        DiskDescriptor[] disks =
        [
            CreateDataDisk(gptDiskId: Guid.Empty.ToString("D"), serial: placeholder),
        ];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            placeholder,
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("missing", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("B")]
    [InlineData("N")]
    public void AllowsNonOsDiskMatchedByNormalizedGuidFormat(string format)
    {
        DiskDescriptor expected = CreateDataDisk();
        string formatted = Guid.Parse(DataGptId).ToString(format).ToUpperInvariant();

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            [CreateOsDisk(), expected],
            formatted,
            confirmNonOsDisk: true);

        Assert.True(result.Allowed);
        Assert.Equal(expected, result.TargetDisk);
        Assert.Null(result.RejectionReason);
    }

    [Fact]
    public void RejectsAmbiguousMatchWhenSerialCollidesWithAnotherDiskGptId()
    {
        string sharedGuid = "cccccccc-dddd-eeee-ffff-000000000001";
        DiskDescriptor[] disks =
        [
            CreateDataDisk(number: 1, gptDiskId: sharedGuid, serial: "UNIQUE-SERIAL-1"),
            CreateDataDisk(number: 2, gptDiskId: "dddddddd-0000-0000-0000-000000000002", serial: $"{{{sharedGuid.ToUpperInvariant()}}}"),
        ];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            Guid.Parse(sharedGuid).ToString("N"),
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
        Assert.Contains("ambiguous", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsWhenNoDiskMatchesIdentifier()
    {
        DiskDescriptor[] disks = [CreateOsDisk(), CreateDataDisk()];

        RestoreTargetValidation result = RestoreSafetyGuard.ValidateRestoreTarget(
            disks,
            "ffffffff-ffff-ffff-ffff-ffffffffffff",
            confirmNonOsDisk: true);

        Assert.False(result.Allowed);
        Assert.Null(result.TargetDisk);
    }

    private static DiskDescriptor CreateOsDisk() => new()
    {
        Number = 0,
        DevicePath = @"\\.\PhysicalDrive0",
        Model = "NVMe System SSD",
        SerialNumber = OsSerial,
        GptDiskId = OsGptId,
        SizeBytes = 1_000_000_000_000,
        SectorSizeBytes = 512,
        PartitionStyle = PartitionStyle.Gpt,
        IsOsDisk = true,
        IsRemovable = false,
    };

    private static DiskDescriptor CreateDataDisk(
        int number = 1,
        string gptDiskId = DataGptId,
        string serial = DataSerial,
        long sizeBytes = 500_000_000_000) => new()
        {
            Number = number,
            DevicePath = $@"\\.\PhysicalDrive{number}",
            Model = "USB Backup SSD",
            SerialNumber = serial,
            GptDiskId = gptDiskId,
            SizeBytes = sizeBytes,
            SectorSizeBytes = 512,
            PartitionStyle = PartitionStyle.Gpt,
            IsOsDisk = false,
            IsRemovable = true,
        };
}
