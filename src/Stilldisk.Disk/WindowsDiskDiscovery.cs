using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Stilldisk.Disk;

/// <summary>
/// Discovers physical disks and GPT partitions on Windows using read-only Win32 calls.
/// Never opens any disk or volume handle with write access.
/// </summary>
public sealed class WindowsDiskDiscovery : IDiskDiscovery
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;
    private const uint OpenExisting = 3;

    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const uint IoctlDiskGetDriveLayoutEx = 0x00070050;
    private const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;

    private const uint FileBegin = 0;

    private const int ErrorInvalidFunction = 1;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorNotReady = 21;
    private const int ErrorNotSupported = 50;
    private const int ErrorDevNotExist = 55;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorMoreData = 234;
    private const int ErrorNoMediaInDrive = 1112;
    private const int ErrorDeviceNotConnected = 1167;
    private const int DefaultSectorSizeBytes = 512;
    private const int MaxBitLockerProbeSectorSizeBytes = 64 * 1024;
    private const int MaxStoragePropertyBufferSize = 64 * 1024;
    private const int MaxDriveLetterReadAttempts = 3;

    private const uint StorageDevicePropertyId = 0;
    private const uint StorageAccessAlignmentPropertyId = 6;
    private const uint PropertyStandardQuery = 0;

    private static readonly IntPtr InvalidHandleValue = new(-1);

    private sealed record VolumeMetadata(
        string FileSystem,
        IReadOnlyList<string> DriveLetters,
        IReadOnlyList<string> VolumeGuidPaths);

    public IReadOnlyList<DiskDescriptor> ListDisks()
    {
        HashSet<int> osDiskNumbers = GetOsDiskNumbers();
        Dictionary<(int DiskNumber, long StartOffset, long Length), VolumeMetadata> volumeMap = BuildVolumeMap();
        SortedSet<int> diskNumbers = [.. EnumeratePhysicalDriveNumbers()];

        foreach (int osDiskNumber in osDiskNumbers)
        {
            diskNumbers.Add(osDiskNumber);
        }

        List<DiskDescriptor> disks = [];
        foreach (int diskNumber in diskNumbers)
        {
            DiskDescriptor? disk = ReadDiskDescriptor(diskNumber, osDiskNumbers.Contains(diskNumber), volumeMap);
            if (disk is not null)
            {
                disks.Add(disk);
            }
        }

        return disks;
    }

    private static HashSet<int> GetOsDiskNumbers()
    {
        string systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string? rootPath = Path.GetPathRoot(systemRoot);
        string? volumeDevicePath = WindowsDiskParsers.ToVolumeDevicePath(rootPath)
            ?? throw new InvalidOperationException(
                $"Cannot resolve the Windows OS volume device path from '{systemRoot}'.");

        using SafeFileHandle handle = OpenReadOnly(volumeDevicePath, requestReadAccess: false);
        if (handle.IsInvalid)
        {
            int openError = Marshal.GetLastWin32Error();
            if (openError == ErrorAccessDenied)
            {
                throw new UnauthorizedAccessException(
                    $"Read-only access to OS volume '{volumeDevicePath}' was denied.");
            }

            throw new Win32Exception(openError, $"Failed to open OS volume '{volumeDevicePath}'.");
        }

        byte[]? extentsBuffer = QueryBuffer(handle, IoctlVolumeGetVolumeDiskExtents, null, initialSize: 256);
        if (extentsBuffer is null)
        {
            throw new InvalidOperationException(
                $"Failed to query disk extents for OS volume '{volumeDevicePath}'.");
        }

        IReadOnlyList<WindowsDiskParsers.VolumeDiskExtent> extents =
            WindowsDiskParsers.ParseVolumeDiskExtents(extentsBuffer);
        if (extents.Count == 0)
        {
            throw new InvalidOperationException(
                $"OS volume '{volumeDevicePath}' returned zero disk extents.");
        }

        HashSet<int> result = [];
        foreach (WindowsDiskParsers.VolumeDiskExtent extent in extents)
        {
            result.Add(extent.DiskNumber);
        }

        return result;
    }

    internal static bool IsSkippableVolumeError(int win32Error) => win32Error is
        ErrorInvalidFunction or
        ErrorFileNotFound or
        ErrorPathNotFound or
        ErrorNotReady or
        ErrorNotSupported or
        ErrorDevNotExist or
        ErrorNoMediaInDrive or
        ErrorDeviceNotConnected;

    internal static bool IsValidProbeSectorSize(int sectorSizeBytes) =>
        sectorSizeBytes >= DefaultSectorSizeBytes &&
        sectorSizeBytes <= MaxBitLockerProbeSectorSizeBytes &&
        BitOperations.IsPow2(sectorSizeBytes);

    private static Dictionary<(int DiskNumber, long StartOffset, long Length), VolumeMetadata> BuildVolumeMap()
    {
        Dictionary<(int DiskNumber, long StartOffset, long Length), (string FileSystem, SortedSet<string> Letters, SortedSet<string> VolumeGuidPaths)> map = [];
        char[] volumeNameBuffer = new char[1024];

        IntPtr findHandle = NativeMethods.FindFirstVolumeW(volumeNameBuffer, (uint)volumeNameBuffer.Length);
        if (findHandle == InvalidHandleValue)
        {
            int findError = Marshal.GetLastWin32Error();
            throw new Win32Exception(findError, "Failed to enumerate volumes via FindFirstVolumeW.");
        }

        int enumerationEndError = 0;
        try
        {
            do
            {
                int nullIndex = Array.IndexOf(volumeNameBuffer, '\0');
                if (nullIndex < 0)
                {
                    throw new InvalidDataException("Volume name returned by Windows lacked a terminating NUL character.");
                }

                string volumePath = new string(volumeNameBuffer, 0, nullIndex);

                string devicePath = volumePath.TrimEnd('\\');
                using SafeFileHandle handle = OpenReadOnly(devicePath, requestReadAccess: false);
                if (handle.IsInvalid)
                {
                    int openError = Marshal.GetLastWin32Error();
                    if (openError == ErrorAccessDenied)
                    {
                        throw new UnauthorizedAccessException(
                            $"Read-only access to volume '{devicePath}' was denied.");
                    }

                    if (IsSkippableVolumeError(openError))
                    {
                        continue;
                    }

                    throw new Win32Exception(openError, $"Failed to open volume '{devicePath}'.");
                }

                var (extentsBuffer, extentsError) = QueryBufferWithError(
                    handle,
                    IoctlVolumeGetVolumeDiskExtents,
                    null,
                    initialSize: 256);
                if (extentsBuffer is null)
                {
                    if (extentsError == ErrorAccessDenied)
                    {
                        throw new UnauthorizedAccessException(
                            $"Read-only disk extent query for volume '{devicePath}' was denied.");
                    }

                    if (IsSkippableVolumeError(extentsError))
                    {
                        continue;
                    }

                    throw new Win32Exception(
                        extentsError,
                        $"Failed to query disk extents for volume '{devicePath}'.");
                }

                IReadOnlyList<WindowsDiskParsers.VolumeDiskExtent> extents =
                    WindowsDiskParsers.ParseVolumeDiskExtents(extentsBuffer);
                if (extents.Count == 0)
                {
                    continue;
                }

                string fileSystem = ReadFileSystemName(volumePath);
                IReadOnlyList<string> driveLetters = ReadDriveLetters(volumePath);

                foreach (WindowsDiskParsers.VolumeDiskExtent extent in extents)
                {
                    var key = (extent.DiskNumber, extent.StartingOffset, extent.ExtentLength);
                    if (!map.TryGetValue(key, out var existing))
                    {
                        existing = (
                            fileSystem,
                            new SortedSet<string>(StringComparer.OrdinalIgnoreCase),
                            new SortedSet<string>(StringComparer.OrdinalIgnoreCase));
                    }
                    else if (string.IsNullOrEmpty(existing.FileSystem) && !string.IsNullOrEmpty(fileSystem))
                    {
                        existing = (fileSystem, existing.Letters, existing.VolumeGuidPaths);
                    }

                    foreach (string letter in driveLetters)
                    {
                        existing.Letters.Add(letter);
                    }

                    if (!string.IsNullOrWhiteSpace(volumePath))
                    {
                        existing.VolumeGuidPaths.Add(volumePath);
                    }

                    map[key] = existing;
                }
            }
            while (NativeMethods.FindNextVolumeW(findHandle, volumeNameBuffer, (uint)volumeNameBuffer.Length));

            enumerationEndError = Marshal.GetLastWin32Error();
        }
        finally
        {
            NativeMethods.FindVolumeClose(findHandle);
        }

        if (enumerationEndError != ErrorNoMoreFiles)
        {
            throw new Win32Exception(enumerationEndError, "Volume enumeration failed in FindNextVolumeW.");
        }

        return map.ToDictionary(
            static pair => pair.Key,
            static pair => new VolumeMetadata(
                pair.Value.FileSystem,
                [.. pair.Value.Letters],
                [.. pair.Value.VolumeGuidPaths]));
    }

    private static IReadOnlyList<int> EnumeratePhysicalDriveNumbers()
    {
        int capacity = 16 * 1024;
        while (capacity <= 4 * 1024 * 1024)
        {
            char[] buffer = new char[capacity];
            uint charsRead = NativeMethods.QueryDosDeviceW(null, buffer, (uint)buffer.Length);
            if (charsRead > 0)
            {
                return WindowsDiskParsers.ParsePhysicalDriveNumbers(buffer.AsSpan(0, (int)charsRead));
            }

            int error = Marshal.GetLastWin32Error();
            if (error != ErrorInsufficientBuffer)
            {
                throw new Win32Exception(error, "Failed to enumerate physical drives.");
            }

            capacity *= 2;
        }

        throw new InvalidOperationException("Physical drive list exceeded maximum buffer size.");
    }

    private static DiskDescriptor? ReadDiskDescriptor(
        int diskNumber,
        bool isOsDisk,
        Dictionary<(int DiskNumber, long StartOffset, long Length), VolumeMetadata> volumeMap)
    {
        string devicePath = $@"\\.\PhysicalDrive{diskNumber}";
        using SafeFileHandle metadataHandle = OpenReadOnly(devicePath, requestReadAccess: false);
        if (metadataHandle.IsInvalid)
        {
            int metaError = Marshal.GetLastWin32Error();
            if (metaError is ErrorFileNotFound or ErrorPathNotFound)
            {
                return null;
            }

            if (metaError == ErrorAccessDenied)
            {
                throw new UnauthorizedAccessException(
                    $"Read-only access to '{devicePath}' was denied. Run with administrator privileges to read disk metadata.");
            }

            throw new Win32Exception(metaError, $"Failed to open '{devicePath}' for read-only metadata queries.");
        }

        WindowsDiskParsers.StorageDeviceDetails deviceDetails = QueryStorageDeviceDetails(metadataHandle);
        int sectorSizeBytes = QueryLogicalSectorSize(metadataHandle);
        long sizeBytes = 0;
        PartitionStyle partitionStyle = PartitionStyle.Unknown;
        string gptDiskId = string.Empty;
        List<PartitionDescriptor> partitions = [];

        using SafeFileHandle readHandle = OpenReadOnly(devicePath, requestReadAccess: true);
        if (readHandle.IsInvalid)
        {
            int openError = Marshal.GetLastWin32Error();
            if (openError is ErrorFileNotFound or ErrorPathNotFound)
            {
                return null;
            }

            if (openError == ErrorAccessDenied)
            {
                throw new UnauthorizedAccessException(
                    $"Read-only access to '{devicePath}' was denied. Run with administrator privileges to read disk layout.");
            }

            throw new Win32Exception(openError, $"Failed to open '{devicePath}' for read-only layout queries.");
        }

        byte[]? lengthBuffer = QueryBuffer(readHandle, IoctlDiskGetLengthInfo, null, initialSize: 16);
        if (lengthBuffer is { Length: >= 8 })
        {
            sizeBytes = BinaryPrimitives.ReadInt64LittleEndian(lengthBuffer);
        }

        if (sizeBytes <= 0 || sectorSizeBytes <= 0)
        {
            byte[]? geometryBuffer = QueryBuffer(readHandle, IoctlDiskGetDriveGeometryEx, null, initialSize: 256);
            if (geometryBuffer is not null)
            {
                var (geometrySize, geometrySectorSize) = WindowsDiskParsers.ParseDiskGeometryEx(geometryBuffer);
                if (sizeBytes <= 0)
                {
                    sizeBytes = geometrySize;
                }

                if (sectorSizeBytes <= 0)
                {
                    sectorSizeBytes = geometrySectorSize;
                }
            }
        }

        byte[]? layoutBuffer = QueryBuffer(readHandle, IoctlDiskGetDriveLayoutEx, null, initialSize: 1024);
        if (layoutBuffer is not null)
        {
            WindowsDiskParsers.DriveLayoutDetails layout = WindowsDiskParsers.ParseDriveLayoutEx(layoutBuffer);
            partitionStyle = layout.PartitionStyle;
            gptDiskId = layout.GptDiskId;

            int effectiveSectorSize = sectorSizeBytes > 0 ? sectorSizeBytes : DefaultSectorSizeBytes;
            foreach (WindowsDiskParsers.RawPartitionEntry raw in layout.Partitions)
            {
                volumeMap.TryGetValue((diskNumber, raw.StartOffsetBytes, raw.SizeBytes), out VolumeMetadata? volume);
                string fileSystem = volume?.FileSystem ?? string.Empty;
                BitLockerStatus bitLockerStatus = raw.PartitionStyle == PartitionStyle.Gpt
                    ? TryDetectBitLocker(readHandle, raw.StartOffsetBytes, raw.SizeBytes, effectiveSectorSize, fileSystem)
                    : BitLockerStatus.Unknown;

                partitions.Add(new PartitionDescriptor
                {
                    Index = raw.Index,
                    GptPartitionId = raw.GptPartitionId,
                    GptTypeId = raw.GptTypeId,
                    Name = raw.Name,
                    StartOffsetBytes = raw.StartOffsetBytes,
                    SizeBytes = raw.SizeBytes,
                    FileSystem = fileSystem,
                    DriveLetters = volume?.DriveLetters ?? [],
                    GptAttributes = raw.GptAttributes,
                    BitLockerStatus = bitLockerStatus,
                    VolumeGuidPaths = volume?.VolumeGuidPaths ?? [],
                });
            }
        }

        return new DiskDescriptor
        {
            Number = diskNumber,
            DevicePath = devicePath,
            Model = deviceDetails.Model,
            SerialNumber = deviceDetails.SerialNumber,
            GptDiskId = gptDiskId,
            SizeBytes = sizeBytes,
            SectorSizeBytes = sectorSizeBytes > 0 ? sectorSizeBytes : DefaultSectorSizeBytes,
            PartitionStyle = partitionStyle,
            IsOsDisk = isOsDisk,
            IsRemovable = deviceDetails.IsRemovable,
            Partitions = partitions,
        };
    }

    private static WindowsDiskParsers.StorageDeviceDetails QueryStorageDeviceDetails(SafeFileHandle handle)
    {
        byte[]? response = QueryStorageProperty(handle, StorageDevicePropertyId, initialSize: 512);
        return response is null
            ? new WindowsDiskParsers.StorageDeviceDetails(string.Empty, string.Empty, false)
            : WindowsDiskParsers.ParseStorageDeviceDescriptor(response);
    }

    private static int QueryLogicalSectorSize(SafeFileHandle handle)
    {
        byte[]? response = QueryStorageProperty(handle, StorageAccessAlignmentPropertyId, initialSize: 64);
        return response is null ? 0 : WindowsDiskParsers.ParseLogicalSectorSize(response);
    }

    private static byte[]? QueryStorageProperty(SafeFileHandle handle, uint propertyId, int initialSize)
    {
        byte[] query = CreateStoragePropertyQuery(propertyId);
        byte[]? response = QueryBuffer(handle, IoctlStorageQueryProperty, query, initialSize);
        if (response is not { Length: >= 8 })
        {
            return response;
        }

        uint requiredSize = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(4, 4));
        if (requiredSize <= response.Length)
        {
            return response;
        }

        int retrySize = (int)Math.Min(requiredSize, (uint)MaxStoragePropertyBufferSize);
        return retrySize > response.Length
            ? QueryBuffer(handle, IoctlStorageQueryProperty, query, retrySize) ?? response
            : response;
    }

    private static byte[] CreateStoragePropertyQuery(uint propertyId)
    {
        byte[] query = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(query.AsSpan(0, 4), propertyId);
        BinaryPrimitives.WriteUInt32LittleEndian(query.AsSpan(4, 4), PropertyStandardQuery);
        return query;
    }

    private static string ReadFileSystemName(string volumePath)
    {
        char[] fileSystem = new char[64];
        bool ok = NativeMethods.GetVolumeInformationW(
            volumePath,
            null,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero,
            fileSystem,
            (uint)fileSystem.Length);

        if (!ok)
        {
            return string.Empty;
        }

        int nullIndex = Array.IndexOf(fileSystem, '\0');
        return nullIndex >= 0
            ? new string(fileSystem, 0, nullIndex)
            : new string(fileSystem);
    }

    private static IReadOnlyList<string> ReadDriveLetters(string volumePath)
    {
        uint bufferSize = 0;
        for (int attempt = 0; attempt < MaxDriveLetterReadAttempts; attempt++)
        {
            if (bufferSize == 0)
            {
                NativeMethods.GetVolumePathNamesForVolumeNameW(volumePath, null, 0, out bufferSize);
                if (bufferSize == 0)
                {
                    return [];
                }
            }

            char[] buffer = new char[bufferSize];
            if (NativeMethods.GetVolumePathNamesForVolumeNameW(volumePath, buffer, (uint)buffer.Length, out uint actualLength))
            {
                int charCount = actualLength > 0 && actualLength <= buffer.Length ? (int)actualLength : buffer.Length;
                return WindowsDiskParsers.ParseDriveLetters(buffer.AsSpan(0, charCount));
            }

            if (Marshal.GetLastWin32Error() != ErrorMoreData)
            {
                return [];
            }

            bufferSize = actualLength > buffer.Length ? actualLength : (uint)(buffer.Length * 2);
        }

        return [];
    }

    private static SafeFileHandle OpenReadOnly(string devicePath, bool requestReadAccess)
    {
        uint desiredAccess = requestReadAccess ? GenericRead : 0;
        return NativeMethods.CreateFileW(
            devicePath,
            desiredAccess,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
    }

    private static BitLockerStatus TryDetectBitLocker(
        SafeFileHandle diskReadHandle,
        long partitionStartOffset,
        long partitionSizeBytes,
        int sectorSizeBytes,
        string volumeFileSystem)
    {
        if (partitionStartOffset < 0 ||
            !IsValidProbeSectorSize(sectorSizeBytes) ||
            partitionSizeBytes < sectorSizeBytes ||
            partitionStartOffset % sectorSizeBytes != 0)
        {
            return BitLockerStatus.Unknown;
        }

        if (!NativeMethods.SetFilePointerEx(diskReadHandle, partitionStartOffset, out _, FileBegin))
        {
            return BitLockerStatus.Unknown;
        }

        byte[] sectorBuffer = new byte[sectorSizeBytes];
        bool readOk = NativeMethods.ReadFile(
            diskReadHandle,
            sectorBuffer,
            (uint)sectorBuffer.Length,
            out uint bytesRead,
            IntPtr.Zero);
        if (!readOk || bytesRead < (uint)sectorSizeBytes)
        {
            return BitLockerStatus.Unknown;
        }

        bool hasSignature = WindowsDiskParsers.HasBitLockerBootSectorSignature(
            sectorBuffer.AsSpan(0, (int)bytesRead));
        return WindowsDiskParsers.ClassifyBitLockerStatus(
            readSucceeded: true,
            hasSignature,
            volumeFileSystem);
    }

    private static byte[]? QueryBuffer(
        SafeFileHandle handle,
        uint ioControlCode,
        byte[]? inputBuffer,
        int initialSize) =>
        QueryBufferWithError(handle, ioControlCode, inputBuffer, initialSize).Buffer;

    private static (byte[]? Buffer, int LastError) QueryBufferWithError(
        SafeFileHandle handle,
        uint ioControlCode,
        byte[]? inputBuffer,
        int initialSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialSize);

        int size = initialSize;
        int lastError = ErrorInsufficientBuffer;
        while (size <= 4 * 1024 * 1024)
        {
            byte[] outputBuffer = new byte[size];
            bool ok = NativeMethods.DeviceIoControl(
                handle,
                ioControlCode,
                inputBuffer,
                inputBuffer is null ? 0 : (uint)inputBuffer.Length,
                outputBuffer,
                (uint)outputBuffer.Length,
                out uint bytesReturned,
                IntPtr.Zero);

            if (ok)
            {
                return (
                    bytesReturned == outputBuffer.Length
                        ? outputBuffer
                        : outputBuffer.AsSpan(0, (int)bytesReturned).ToArray(),
                    0);
            }

            int error = Marshal.GetLastWin32Error();
            if (error == ErrorMoreData || error == ErrorInsufficientBuffer)
            {
                lastError = error;
                size *= 2;
                continue;
            }

            return (null, error);
        }

        return (null, lastError);
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            byte[]? lpInBuffer,
            uint nInBufferSize,
            byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern uint QueryDosDeviceW(
            string? lpDeviceName,
            [Out] char[] lpTargetPath,
            uint ucchMax);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern IntPtr FindFirstVolumeW(
            [Out] char[] lpszVolumeName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool FindNextVolumeW(
            IntPtr hFindVolume,
            [Out] char[] lpszVolumeName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool FindVolumeClose(IntPtr hFindVolume);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetVolumeInformationW(
            string lpRootPathName,
            [Out] char[]? lpVolumeNameBuffer,
            uint nVolumeNameSize,
            IntPtr lpVolumeSerialNumber,
            IntPtr lpMaximumComponentLength,
            IntPtr lpFileSystemFlags,
            [Out] char[] lpFileSystemNameBuffer,
            uint nFileSystemNameSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetVolumePathNamesForVolumeNameW(
            string lpszVolumeName,
            [Out] char[]? lpszVolumePathNames,
            uint cchBufferLength,
            out uint lpcchReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetFilePointerEx(
            SafeFileHandle hFile,
            long liDistanceToMove,
            out long lpNewFilePointer,
            uint dwMoveMethod);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ReadFile(
            SafeFileHandle hFile,
            [Out] byte[] lpBuffer,
            uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead,
            IntPtr lpOverlapped);
    }
}
