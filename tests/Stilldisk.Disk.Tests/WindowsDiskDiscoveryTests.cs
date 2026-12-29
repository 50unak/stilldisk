namespace Stilldisk.Disk.Tests;

public sealed class WindowsDiskDiscoveryTests
{
    [Theory]
    [InlineData(1)]    // ERROR_INVALID_FUNCTION
    [InlineData(2)]    // ERROR_FILE_NOT_FOUND
    [InlineData(3)]    // ERROR_PATH_NOT_FOUND
    [InlineData(21)]   // ERROR_NOT_READY
    [InlineData(50)]   // ERROR_NOT_SUPPORTED
    [InlineData(1005)] // ERROR_UNRECOGNIZED_VOLUME
    [InlineData(1112)] // ERROR_NO_MEDIA_IN_DRIVE
    public void IsSkippableVolumeErrorReturnsTrueForExpectedNonFixedErrors(int win32Error)
    {
        Assert.True(WindowsDiskDiscovery.IsSkippableVolumeError(win32Error));
    }

    [Theory]
    [InlineData(5)]    // ERROR_ACCESS_DENIED
    [InlineData(23)]   // ERROR_CRC
    [InlineData(31)]   // ERROR_GEN_FAILURE
    [InlineData(1117)] // ERROR_IO_DEVICE
    public void IsSkippableVolumeErrorReturnsFalseForFatalOrPermissionErrors(int win32Error)
    {
        Assert.False(WindowsDiskDiscovery.IsSkippableVolumeError(win32Error));
    }
}
