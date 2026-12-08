using System;
using TGDrive.Core;
using Xunit;

namespace TGDrive.Tests;

public sealed class ConflictPathHelperTests
{
    [Fact]
    public void File_With_Extension_Gets_Conflict_Suffix()
    {
        var ts = new DateTimeOffset(2026, 12, 8, 12, 34, 56, TimeSpan.Zero);
        string result = ConflictPathHelper.GenerateConflictCopyPath("docs/a.txt", "dev1", ts);
        Assert.Equal("docs/a_\u043A\u043E\u043D\u0444\u043B\u0438\u043A\u0442_20261208_123456_dev1.txt", result);
    }

    [Fact]
    public void File_Without_Extension_Gets_Conflict_Suffix()
    {
        var ts = new DateTimeOffset(2026, 12, 8, 12, 34, 56, TimeSpan.Zero);
        string result = ConflictPathHelper.GenerateConflictCopyPath("docs/README", "dev1", ts);
        Assert.Equal("docs/README_\u043A\u043E\u043D\u0444\u043B\u0438\u043A\u0442_20261208_123456_dev1", result);
    }

    [Fact]
    public void File_In_Root_Gets_Conflict_Suffix()
    {
        var ts = new DateTimeOffset(2026, 12, 8, 12, 34, 56, TimeSpan.Zero);
        string result = ConflictPathHelper.GenerateConflictCopyPath("a.txt", "dev1", ts);
        Assert.Equal("a_\u043A\u043E\u043D\u0444\u043B\u0438\u043A\u0442_20261208_123456_dev1.txt", result);
    }

    [Fact]
    public void DeviceId_With_Special_Chars_Is_Sanitized()
    {
        var ts = new DateTimeOffset(2026, 12, 8, 12, 34, 56, TimeSpan.Zero);
        string result = ConflictPathHelper.GenerateConflictCopyPath("docs/a.txt", "dev/1\\test", ts);
        Assert.Equal("docs/a_\u043A\u043E\u043D\u0444\u043B\u0438\u043A\u0442_20261208_123456_dev_1_test.txt", result);
    }

    [Fact]
    public void Empty_DeviceId_Becomes_Unknown()
    {
        var ts = new DateTimeOffset(2026, 12, 8, 12, 34, 56, TimeSpan.Zero);
        string result = ConflictPathHelper.GenerateConflictCopyPath("docs/a.txt", "", ts);
        Assert.Equal("docs/a_\u043A\u043E\u043D\u0444\u043B\u0438\u043A\u0442_20261208_123456_unknown.txt", result);
    }

    [Fact]
    public void Timestamp_Is_Converted_To_Utc()
    {
        var ts = new DateTimeOffset(2026, 12, 8, 15, 34, 56, TimeSpan.FromHours(3));
        string result = ConflictPathHelper.GenerateConflictCopyPath("docs/a.txt", "dev1", ts);
        Assert.Equal("docs/a_\u043A\u043E\u043D\u0444\u043B\u0438\u043A\u0442_20261208_123456_dev1.txt", result);
    }

    [Fact]
    public void Empty_Path_Throws()
    {
        var ts = new DateTimeOffset(2026, 12, 8, 12, 34, 56, TimeSpan.Zero);
        Assert.Throws<ArgumentException>(() => ConflictPathHelper.GenerateConflictCopyPath("", "dev1", ts));
    }
}
