using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TGDrive.Core;

/// <summary>
/// User's decision for a sync conflict or review item (REQUIREMENTS #14).
/// </summary>
public enum ConflictChoice
{
    KeepLocal,
    KeepRemote,
    KeepBoth,
    Defer
}

/// <summary>
/// Full context of a conflict passed to the UI/resolver layer.
/// Wraps a SyncOperation where Kind is Conflict or Review.
/// </summary>
public sealed record ConflictContext(SyncOperation Operation);

/// <summary>
/// The result of a conflict resolution dialog.
/// If Choice is KeepBoth, the caller must use ConflictCopyPath (if provided)
/// to preserve the conflicting version before applying the winner.
/// </summary>
public sealed record ConflictResolution(ConflictChoice Choice)
{
    public string? ConflictCopyPath { get; init; }
}

/// <summary>
/// Abstraction for the UI dialog that asks the user how to resolve a conflict.
/// Implemented in the App layer (WPF); Core only depends on this interface.
/// If the user is unavailable or the dialog cannot be shown, the implementation
/// must return Defer (REQUIREMENTS #14: never overwrite silently).
/// </summary>
public interface IConflictResolver
{
    Task<ConflictResolution> ResolveAsync(ConflictContext context, CancellationToken ct);
}

/// <summary>
/// Pure helper for generating conflict copy paths.
/// Format: имя_файла_конфликт_ГГГГММДД_ЧЧММСС_устройство.ext
/// </summary>
public static class ConflictPathHelper
{
    public static string GenerateConflictCopyPath(string originalPath, string deviceId, DateTimeOffset timestamp)
    {
        if (string.IsNullOrEmpty(originalPath))
            throw new ArgumentException("Path cannot be null or empty.", nameof(originalPath));
        
        int lastSlash = originalPath.LastIndexOf('/');
        string dir = lastSlash >= 0 ? originalPath.Substring(0, lastSlash) : "";
        string fileNameWithExt = lastSlash >= 0 ? originalPath.Substring(lastSlash + 1) : originalPath;
        
        int lastDot = fileNameWithExt.LastIndexOf('.');
        string fileName = lastDot >= 0 ? fileNameWithExt.Substring(0, lastDot) : fileNameWithExt;
        string ext = lastDot >= 0 ? fileNameWithExt.Substring(lastDot) : "";
        
        string safeDeviceId = string.IsNullOrWhiteSpace(deviceId) ? "unknown" : deviceId;
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            safeDeviceId = safeDeviceId.Replace(c, '_');
        }
        safeDeviceId = safeDeviceId.Replace('/', '_').Replace('\\', '_');

        string ts = timestamp.ToUniversalTime().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        
        string conflictName = fileName + "_\u043A\u043E\u043D\u0444\u043B\u0438\u043A\u0442_" + ts + "_" + safeDeviceId + ext;
        
        return string.IsNullOrEmpty(dir) ? conflictName : dir + "/" + conflictName;
    }
}
