namespace Stilldisk.Disk.Tests;

public sealed class WindowsDiskDiscoveryTests
{
    [Theory]
    [InlineData(1)]    // ERROR_INVALID_FUNCTION
    [InlineData(2)]    // ERROR_FILE_NOT_FOUND
    [InlineData(3)]    // ERROR_PATH_NOT_FOUND
    [InlineData(21)]   // ERROR_NOT_READY
    [InlineData(50)]   // ERROR_NOT_SUPPORTED
    [InlineData(55)]   // ERROR_DEV_NOT_EXIST
    [InlineData(1112)] // ERROR_NO_MEDIA_IN_DRIVE
    [InlineData(1167)] // ERROR_DEVICE_NOT_CONNECTED
    public void IsSkippableVolumeErrorReturnsTrueForExpectedNonFixedErrors(int win32Error)
    {
        Assert.True(WindowsDiskDiscovery.IsSkippableVolumeError(win32Error));
    }

    [Theory]
    [InlineData(5)]    // ERROR_ACCESS_DENIED
    [InlineData(23)]   // ERROR_CRC
    [InlineData(31)]   // ERROR_GEN_FAILURE
    [InlineData(1005)] // ERROR_UNRECOGNIZED_VOLUME
    [InlineData(1117)] // ERROR_IO_DEVICE
    public void IsSkippableVolumeErrorReturnsFalseForFatalOrPermissionErrors(int win32Error)
    {
        Assert.False(WindowsDiskDiscovery.IsSkippableVolumeError(win32Error));
    }

    [Theory]
    [InlineData(512, true)]
    [InlineData(1024, true)]
    [InlineData(4096, true)]
    [InlineData(65536, true)]
    [InlineData(0, false)]
    [InlineData(-512, false)]
    [InlineData(256, false)]
    [InlineData(513, false)]
    [InlineData(1000, false)]
    [InlineData(131072, false)]
    public void IsValidProbeSectorSizeAcceptsOnlySupportedPowersOfTwo(int sectorSizeBytes, bool expected)
    {
        Assert.Equal(expected, WindowsDiskDiscovery.IsValidProbeSectorSize(sectorSizeBytes));
    }
}
