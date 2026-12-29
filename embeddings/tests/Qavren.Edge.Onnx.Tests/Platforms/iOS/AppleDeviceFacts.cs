using System.Runtime.InteropServices;
using Xunit;

namespace Qavren.Edge.Onnx.Tests;

/// <summary>
/// Spec 16.4's Apple-only assertion: the model root lands in the real Application Support directory
/// and the backup-exclusion flag READS BACK set. Setting <c>NSURLIsExcludedFromBackupKey</c> and
/// never re-reading it is how a directory ends up in iCloud with a passing test.
/// </summary>
/// <remarks>
/// Compiled only for <c>net10.0-ios</c> and <c>net10.0-maccatalyst</c> (the <c>Platforms\**</c>
/// compile-item guard in this project's csproj). No CoreML compile-cache TIMING assertion lives
/// here, deliberately: these lanes create sessions from the 533-byte fixture, which has neither a
/// meaningful compile cost nor the strong <c>ModelCacheDirectory</c> key, so a measurement would be
/// noise dressed as evidence (spec 16.4).
/// </remarks>
public sealed class AppleDeviceFacts
{
    [DeviceFact]
    public void TheModelRootIsInsideApplicationSupportAndReadsBackExcludedFromBackup()
    {
        var paths = new AppleEdgeModelPaths();

        var models = paths.Models;

        Assert.Contains("/Library/Application Support/qavren-edge", models, StringComparison.Ordinal);
        Assert.True(Directory.Exists(models), "The model root was not created.");

        // The read-back. NSUrl.TryGetResource is the only thing that proves the attribute survived
        // directory creation - which is why AppleEdgeModelPaths sets it AFTER creating, not before.
        AssertReadsBackExcluded(models, "The model root");

        // Same for the sibling ORT cache: it is ours to purge, and it must never be backed up either.
        AssertReadsBackExcluded(paths.OrtCache, "The ORT cache");
    }

    private static void AssertReadsBackExcluded(string directory, string what)
    {
        using var url = NSUrl.FromFilename(directory);
        Assert.True(
            url.TryGetResource(NSUrl.IsExcludedFromBackupKey, out var value, out var error),
            $"{what}'s backup flag could not be read: {error?.LocalizedDescription ?? "no error given"}");

        if (Assert.IsType<NSNumber>(value).BoolValue)
        {
            return;
        }

        // A sandboxed macOS process gets this answer from com.apple.backupd.sandbox.xpc, not from
        // the file system. Where that helper is unreachable - GitHub's macos-15-intel runners log
        // "XPC error for connection com.apple.backupd.sandbox.xpc: Connection invalid" - the getter
        // says false for a directory that IS excluded: run 52619198173 read back 0 sandboxed and 1
        // unsandboxed, native and Mac Catalyst alike, while `tmutil isexcluded` said [Excluded] for
        // all four. The exclusion itself is this extended attribute, so on Mac Catalyst a false
        // answer is settled on disk. iOS has no such helper and gets no such second chance.
        Assert.True(
            OperatingSystem.IsMacCatalyst() && HasBackupExclusionAttribute(directory),
            $"{what} reads back as included in backup.");
    }

    private static bool HasBackupExclusionAttribute(string directory) =>
        GetExtendedAttribute(
            directory,
            "com.apple.metadata:com_apple_backup_excludeItem",
            nint.Zero,
            nuint.Zero,
            position: 0,
            options: 0) > 0;

    // ssize_t getxattr(const char*, const char*, void*, size_t, u_int32_t, int). A null buffer asks
    // for the value's size; -1 means the attribute is not there.
    [DllImport("/usr/lib/libSystem.dylib", EntryPoint = "getxattr")]
    private static extern nint GetExtendedAttribute(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        nint value,
        nuint size,
        uint position,
        int options);
}
