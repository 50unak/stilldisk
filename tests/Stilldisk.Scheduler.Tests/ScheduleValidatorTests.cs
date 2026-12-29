using Stilldisk.Scheduler;

namespace Stilldisk.Scheduler.Tests;

public sealed class ScheduleValidatorTests
{
    private static BackupScheduleConfig ValidWeeklyConfig() => new()
    {
        TaskName = BackupScheduleConfig.DefaultTaskName,
        ExecutablePath = @"C:\Program Files\Stilldisk\stilldisk.exe",
        SourceDiskIdentifier = "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
        DestinationDirectory = @"D:\Backups\Weekly\",
        Frequency = ScheduleFrequency.Weekly,
        TimeOfDay = new TimeOnly(2, 30),
        DaysOfWeek = [DayOfWeek.Sunday],
    };

    [Fact]
    public void ValidateAcceptsValidWeeklyConfigWithAllOptions()
    {
        BackupScheduleConfig config = ValidWeeklyConfig() with
        {
            DaysOfWeek = [DayOfWeek.Monday, DayOfWeek.Friday],
            CopyMode = true,
            IncludeRawPartitions = false,
            ChunkSizeMiB = 1,
            ParentBackupDirectory = @"D:\Backups\Base",
        };

        ScheduleValidator.Validate(config);
    }

    [Fact]
    public void ValidateAcceptsValidDailyConfigWithoutDaysOfWeek()
    {
        BackupScheduleConfig config = ValidWeeklyConfig() with
        {
            Frequency = ScheduleFrequency.Daily,
            DaysOfWeek = [],
            ChunkSizeMiB = ScheduleValidator.MaxChunkSizeMiB,
            SourceDiskIdentifier = "S4EVNX0M123456",
        };

        ScheduleValidator.Validate(config);
    }

    [Fact]
    public void ValidateRejectsNullConfig()
    {
        Assert.Throws<ArgumentNullException>(() => ScheduleValidator.Validate(null!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"Stilldisk\..\Backup")]
    [InlineData(@"..\Backup")]
    [InlineData(@"\Stilldisk\WeeklyBackup")]
    [InlineData(@"Stilldisk\WeeklyBackup\")]
    [InlineData(@"Stilldisk\\WeeklyBackup")]
    [InlineData("Stilldisk WeeklyBackup")]
    [InlineData("Stilldisk\"Backup")]
    [InlineData("Stilldisk\nBackup")]
    [InlineData("Stilldisk\\Backup\n")]
    [InlineData("Stilldisk\\Backup\r\n")]
    [InlineData("Stilldisk\rBackup")]
    [InlineData("Stilldisk/Backup")]
    [InlineData("Stilldisk:Backup")]
    [InlineData("Stilldisk.Backup")]
    [InlineData("Stilldisk&Backup")]
    public void ValidateTaskNameRejectsInvalidNames(string? taskName)
    {
        Assert.Throws<ArgumentException>(() => ScheduleValidator.ValidateTaskName(taskName));
    }

    [Fact]
    public void ValidateTaskNameAcceptsMaxLengthAndRejectsOverMaxLength()
    {
        string exact = new('a', ScheduleValidator.MaxTaskNameLength);
        string tooLong = new('a', ScheduleValidator.MaxTaskNameLength + 1);

        ScheduleValidator.ValidateTaskName(exact);
        Assert.Throws<ArgumentException>(() => ScheduleValidator.ValidateTaskName(tooLong));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("stilldisk.exe")]
    [InlineData(@".\stilldisk.exe")]
    [InlineData(@"\Tools\stilldisk.exe")]
    [InlineData(@"C:\Tools\stilldisk.cmd")]
    [InlineData(@"C:\Tools\stilldisk")]
    [InlineData(@"C:\Tools\stilldisk.exe ")]
    [InlineData(@" C:\Tools\stilldisk.exe")]
    [InlineData("C:\\Tools\\stilldisk\".exe")]
    [InlineData("C:\\Tools\\stilldisk\n.exe")]
    public void ValidateExecutablePathRejectsInvalidPaths(string? executablePath)
    {
        Assert.Throws<ArgumentException>(() => ScheduleValidator.ValidateExecutablePath(executablePath));
    }

    [Theory]
    [InlineData(@"C:\Program Files\Stilldisk\stilldisk.exe")]
    [InlineData(@"C:\Tools\STILLDISK.EXE")]
    [InlineData(@"\\server\share\tools\stilldisk.exe")]
    public void ValidateExecutablePathAcceptsAbsoluteExePaths(string executablePath)
    {
        ScheduleValidator.ValidateExecutablePath(executablePath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("PhysicalDrive0")]
    [InlineData("physicaldrive12")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(" PhysicalDrive3 ")]
    [InlineData(" valid-serial")]
    [InlineData("valid-serial ")]
    [InlineData("-bad-id")]
    [InlineData("GUID\nINJECTION")]
    [InlineData("GUID\"INJECTION")]
    public void ValidateSourceDiskIdentifierRejectsInvalidIdentifiers(string? identifier)
    {
        Assert.Throws<ArgumentException>(() => ScheduleValidator.ValidateSourceDiskIdentifier(identifier));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("backups")]
    [InlineData(@".\backups")]
    [InlineData(@"\backups")]
    [InlineData(@" D:\Backups")]
    [InlineData(@"D:\Backups ")]
    [InlineData(@"-D:\Backups")]
    [InlineData("D:\\Backups\nEvil")]
    [InlineData("D:\\Backups\rEvil")]
    [InlineData("D:\\Backups\"")]
    [InlineData("D:\\Backups\0Evil")]
    public void ValidateRejectsInvalidDestinationDirectory(string? directory)
    {
        BackupScheduleConfig badDest = ValidWeeklyConfig() with { DestinationDirectory = directory! };
        Assert.Throws<ArgumentException>(() => ScheduleValidator.Validate(badDest));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("backups")]
    [InlineData(@".\backups")]
    [InlineData(@" D:\Backups\Base")]
    [InlineData(@"D:\Backups\Base ")]
    [InlineData(@"-D:\Backups\Base")]
    [InlineData("D:\\Backups\\Base\nEvil")]
    [InlineData("D:\\Backups\\Base\"")]
    public void ValidateRejectsInvalidParentBackupDirectory(string directory)
    {
        BackupScheduleConfig config = ValidWeeklyConfig() with
        {
            ParentBackupDirectory = directory,
        };

        Assert.Throws<ArgumentException>(() => ScheduleValidator.Validate(config));
    }

    [Theory]
    [InlineData(@"D:\Backups\Weekly", @"D:\Backups\Weekly\")]
    [InlineData(@"D:\Backups\Weekly\", @"D:\Backups\Weekly\")]
    [InlineData(@"d:\backups\weekly", @"D:\Backups\Weekly\")]
    [InlineData(@"D:/Backups/Weekly/", @"D:\Backups\Weekly\")]
    [InlineData(@"\\?\D:\Backups\Weekly", @"D:\Backups\Weekly\")]
    [InlineData(@"\\.\D:\Backups\Weekly", @"D:\Backups\Weekly\")]
    [InlineData(@"\\?\UNC\server\share\Weekly", @"\\server\share\Weekly\")]
    [InlineData(@"\\?\D:", @"D:\")]
    public void ValidateRejectsParentBackupDirectoryEqualToDestination(string parentDir, string destinationDir)
    {
        BackupScheduleConfig config = ValidWeeklyConfig() with
        {
            DestinationDirectory = destinationDir,
            ParentBackupDirectory = parentDir,
        };

        ArgumentException ex = Assert.Throws<ArgumentException>(() => ScheduleValidator.Validate(config));
        Assert.Contains("same", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateRejectsEmptyDaysOfWeekForWeekly()
    {
        BackupScheduleConfig config = ValidWeeklyConfig() with { DaysOfWeek = [] };
        Assert.Throws<ArgumentException>(() => ScheduleValidator.Validate(config));
    }

    [Fact]
    public void ValidateRejectsDuplicateDaysOfWeekForWeekly()
    {
        BackupScheduleConfig config = ValidWeeklyConfig() with
        {
            DaysOfWeek = [DayOfWeek.Sunday, DayOfWeek.Wednesday, DayOfWeek.Sunday],
        };

        Assert.Throws<ArgumentException>(() => ScheduleValidator.Validate(config));
    }

    [Fact]
    public void ValidateRejectsUndefinedEnumValues()
    {
        BackupScheduleConfig badFrequency = ValidWeeklyConfig() with { Frequency = (ScheduleFrequency)99 };
        Assert.Throws<ArgumentException>(() => ScheduleValidator.Validate(badFrequency));

        BackupScheduleConfig badDay = ValidWeeklyConfig() with { DaysOfWeek = [(DayOfWeek)42] };
        Assert.Throws<ArgumentException>(() => ScheduleValidator.Validate(badDay));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2048)]
    public void ValidateRejectsOutOfRangeChunkSizeMiB(int chunkSizeMiB)
    {
        BackupScheduleConfig config = ValidWeeklyConfig() with { ChunkSizeMiB = chunkSizeMiB };
        Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleValidator.Validate(config));
    }
}
