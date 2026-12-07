using System;

namespace TGDrive.Core;

/// <summary>
/// Represents a single item in the outgoing operations queue.
/// Maps directly to the 'queue' table schema in SQLite.
/// </summary>
public sealed class QueueItem
{
    public int Id { get; set; }
    public string VersionId { get; set; } = "";
    public string Path { get; set; } = "";
    public string Type { get; set; } = "";
    public string Status { get; set; } = "pending";
    public long CreatedAt { get; set; }
    public string? Payload { get; set; }
    public int RetryCount { get; set; }
    public long? NextRetryAt { get; set; }
    public string? ErrorMessage { get; set; }
}
