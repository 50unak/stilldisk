using System.ComponentModel;
using System.Diagnostics;

namespace Stilldisk.Engine.Tests;

public sealed class VolumePathResolverTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly List<string> _junctionsToRemove = [];

    public VolumePathResolverTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"stilldisk-vol-resolver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        foreach (string junction in _junctionsToRemove)
        {
            if (Directory.Exists(junction))
            {
                try
                {
                    Directory.Delete(junction, recursive: false);
                }
                catch (IOException)
                {
                }
            }
        }

        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ResolveFinalPathAndVolumeGuidFollowRealWindowsJunctionWithNonexistentSubdir()
    {
        string tempA = Path.Combine(_tempRoot, "tempA");
        string tempB = Path.Combine(_tempRoot, "tempB");
        Directory.CreateDirectory(tempA);
        Directory.CreateDirectory(tempB);

        string junctionPath = Path.Combine(tempA, "junc");
        CreateJunction(junctionPath, tempB);

        string nonExistentThroughJunction = Path.Combine(junctionPath, "nonexistent-subdir");
        string expectedFinalPath = Path.Combine(tempB, "nonexistent-subdir");

        WindowsVolumePathResolver resolver = new();
        string actualFinalPath = WindowsVolumePathResolver.ResolveFinalPath(nonExistentThroughJunction);
        Assert.Equal(expectedFinalPath, actualFinalPath, ignoreCase: true);

        string volumeGuidThroughJunction = resolver.ResolveVolumeGuidPath(nonExistentThroughJunction);
        string volumeGuidOfTarget = resolver.ResolveVolumeGuidPath(tempB);
        string volumeGuidOfRoot = resolver.ResolveVolumeGuidPath(Path.GetPathRoot(tempB)!);

        Assert.StartsWith(@"\\?\Volume{", volumeGuidThroughJunction, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(@"}\", volumeGuidThroughJunction, StringComparison.Ordinal);
        Assert.Equal(volumeGuidOfRoot, volumeGuidThroughJunction, ignoreCase: true);
        Assert.Equal(volumeGuidOfTarget, volumeGuidThroughJunction, ignoreCase: true);
    }

    [Fact]
    public void ResolveVolumeGuidFailsClosedOnDanglingJunction()
    {
        string tempA = Path.Combine(_tempRoot, "danglingHost");
        string tempTarget = Path.Combine(_tempRoot, "deletedTarget");
        Directory.CreateDirectory(tempA);
        Directory.CreateDirectory(tempTarget);

        string junctionPath = Path.Combine(tempA, "broken-junc");
        CreateJunction(junctionPath, tempTarget);
        Directory.Delete(tempTarget, recursive: false);

        string pathThroughBrokenJunction = Path.Combine(junctionPath, "new-backup-dir");
        WindowsVolumePathResolver resolver = new();

        Assert.Throws<Win32Exception>(() => resolver.ResolveVolumeGuidPath(pathThroughBrokenJunction));
    }

    private void CreateJunction(string linkPath, string targetPath)
    {
        ProcessStartInfo psi = new()
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start cmd.exe to create test junction.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"mklink /J failed (exit {process.ExitCode}): {stdout} {stderr}".Trim());
        }

        _junctionsToRemove.Add(linkPath);
    }
}
