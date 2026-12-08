using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TGDrive.Core;
using TGDrive.Storage;
using Xunit;

namespace TGDrive.Tests;

// Step 1G: persistence of service-record JSON (messages.service_json).
public sealed class ServiceJsonPersistenceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly Db _db;
    private readonly Store _store;

    public ServiceJsonPersistenceTests()
    {
        _dbPath = NewDbPath();
        _db = new Db(_dbPath);
        _store = new Store(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        Cleanup(_dbPath);
    }

    // === helpers ===

    private static string NewDbPath()
    {
        return Path.Combine(Path.GetTempPath(), "tgdrive_svcjson_" + Guid.NewGuid().ToString("N") + ".db");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void Cleanup(string path)
    {
        TryDelete(path);
        TryDelete(path + "-wal");
        TryDelete(path + "-shm");
    }

    private static JsonElement Json(string text)
    {
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static ChannelRecord Service(long id, string type, string path, string json)
    {
        return new ChannelRecord
        {
            MessageId = id,
            RecordType = type,
            Path = path,
            FileMeta = null,
            TdFileId = null,
            RawJson = Json(json)
        };
    }

    private static ChannelRecord FileRecord(long id, string path, string fileId, string versionId, string parentVersionId, int tdFileId, JsonElement rawJson = default)
    {
        return new ChannelRecord
        {
            MessageId = id,
            RecordType = "f",
            Path = path,
            FileMeta = new FileMetadata(
                FileId: fileId,
                VersionId: versionId,
                ParentVersionId: parentVersionId,
                Sha256Hex: new string('a', 64),
                Size: 123,
                MtimeUnix: 1700000000,
                DeviceId: "dev1"),
            TdFileId = tdFileId,
            RawJson = rawJson
        };
    }

    private void SetServiceJson(long messageId, string value)
    {
        _db.Execute(
            "UPDATE messages SET service_json = @v WHERE message_id = @id;",
            new Dictionary<string, object> { ["@v"] = value, ["@id"] = messageId });
    }

    // === round-trip of service records ===

    [Fact]
    public async Task Folder_Service_Json_RoundTrips()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(100, "d", "docs", "{\"p\":\"docs\",\"d\":\"dev1\"}")));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal(100L, one.MessageId);
        Assert.Equal("d", one.RecordType);
        Assert.Equal("docs", one.Path);
        Assert.Equal(JsonValueKind.Object, one.RawJson.ValueKind);
        Assert.Equal("docs", one.RawJson.GetProperty("p").GetString());
        Assert.Equal("dev1", one.RawJson.GetProperty("d").GetString());
        Assert.Null(one.FileMeta);
    }

    [Fact]
    public async Task Tombstone_Service_Json_RoundTrips()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(200, "x", "docs/a.txt", "{\"f\":\"fid0000000000000000001\",\"d\":\"dev2\",\"m\":1700000123}")));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal("x", one.RecordType);
        Assert.Equal("fid0000000000000000001", one.RawJson.GetProperty("f").GetString());
        Assert.Equal("dev2", one.RawJson.GetProperty("d").GetString());
        Assert.Equal(1700000123L, one.RawJson.GetProperty("m").GetInt64());
    }

    [Fact]
    public async Task Rebind_Service_Json_RoundTrips()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(300, "r", "renamed/a.txt", "{\"f\":\"fid0000000000000000002\",\"p\":\"renamed/a.txt\",\"d\":\"dev1\"}")));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal("r", one.RecordType);
        Assert.Equal("renamed/a.txt", one.RawJson.GetProperty("p").GetString());
        Assert.Equal("fid0000000000000000002", one.RawJson.GetProperty("f").GetString());
    }

    [Fact]
    public async Task Binding_Marker_Service_Json_RoundTrips()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(400, "s", "", "{\"p\":\"\",\"d\":\"dev1\",\"chat\":-1001234567890}")));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal("s", one.RecordType);
        Assert.Equal(-1001234567890L, one.RawJson.GetProperty("chat").GetInt64());
    }

    [Fact]
    public async Task Unknown_Type_Service_Json_RoundTrips()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(500, "q", "future", "{\"p\":\"future\",\"n\":1}")));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal("q", one.RecordType);
        Assert.Equal(JsonValueKind.Object, one.RawJson.ValueKind);
        Assert.Equal(1, one.RawJson.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task File_Record_Does_Not_Persist_RawJson()
    {
        var record = FileRecord(600, "docs/a.txt", "fid0000000000000000003", "vid0000000000000000003", "", 77, Json("{\"content\":{\"file_name\":\"a.txt\"}}"));
        Assert.True(await _store.SaveRemoteMessageAsync(record));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal(JsonValueKind.Undefined, one.RawJson.ValueKind);
        Assert.NotNull(one.FileMeta);
        Assert.Equal("fid0000000000000000003", one.FileMeta!.FileId);
        Assert.Equal("vid0000000000000000003", one.FileMeta.VersionId);
        Assert.Equal((int?)77, one.TdFileId);
    }

    [Fact]
    public async Task Service_Without_RawJson_Reads_Undefined()
    {
        var record = new ChannelRecord
        {
            MessageId = 700,
            RecordType = "d",
            Path = "docs",
            FileMeta = null,
            TdFileId = null,
            RawJson = default
        };
        Assert.True(await _store.SaveRemoteMessageAsync(record));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal(JsonValueKind.Undefined, one.RawJson.ValueKind);
        Assert.Equal("docs", one.Path);
    }

    // === tolerance to null / empty / broken json ===

    [Fact]
    public async Task Null_ServiceJson_Reads_Undefined()
    {
        _db.Execute("INSERT INTO messages (message_id, version_id, file_id, path, path_lower, type, applied) VALUES (800, '', '', 'legacy.txt', 'legacy.txt', 'd', 0);");

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal(800L, one.MessageId);
        Assert.Equal(JsonValueKind.Undefined, one.RawJson.ValueKind);
    }

    [Fact]
    public async Task Empty_ServiceJson_Reads_Undefined()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(900, "d", "docs", "{\"p\":\"docs\"}")));
        SetServiceJson(900, "");

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal(JsonValueKind.Undefined, one.RawJson.ValueKind);
        Assert.Equal("docs", one.Path);
    }

    [Fact]
    public async Task Broken_ServiceJson_Reads_Undefined()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(1000, "x", "docs/a.txt", "{\"f\":\"fid0000000000000000004\"}")));
        SetServiceJson(1000, "{\"f\":");

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal(JsonValueKind.Undefined, one.RawJson.ValueKind);
        Assert.Equal("x", one.RecordType);
        Assert.Equal("docs/a.txt", one.Path);
    }

    [Fact]
    public async Task Broken_Json_Does_Not_Break_Other_Records()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(1100, "d", "a", "{\"p\":\"a\"}")));
        Assert.True(await _store.SaveRemoteMessageAsync(Service(1101, "d", "b", "{\"p\":\"b\"}")));
        SetServiceJson(1100, "not json at all");

        var all = await _store.GetAllRemoteMessagesAsync();
        Assert.Equal(2, all.Count);
        Assert.Equal(JsonValueKind.Undefined, all[0].RawJson.ValueKind);
        Assert.Equal(JsonValueKind.Object, all[1].RawJson.ValueKind);
        Assert.Equal("b", all[1].RawJson.GetProperty("p").GetString());
    }

    // === durability and migration ===

    [Fact]
    public async Task Reopened_Database_Keeps_ServiceJson()
    {
        string path = NewDbPath();
        try
        {
            using (var db1 = new Db(path))
            {
                var store1 = new Store(db1);
                Assert.True(await store1.SaveRemoteMessageAsync(Service(20, "r", "moved/a.txt", "{\"f\":\"fid0000000000000000009\",\"p\":\"moved/a.txt\"}")));
            }

            using (var db2 = new Db(path))
            {
                var store2 = new Store(db2);
                var one = Assert.Single(await store2.GetAllRemoteMessagesAsync());
                Assert.Equal("moved/a.txt", one.RawJson.GetProperty("p").GetString());
                Assert.Equal("fid0000000000000000009", one.RawJson.GetProperty("f").GetString());
            }
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Legacy_Database_Gains_ServiceJson_Column()
    {
        string path = NewDbPath();
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path};Mode=ReadWriteCreate;Pooling=False;"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    CREATE TABLE messages (
                        message_id INTEGER PRIMARY KEY,
                        version_id TEXT NOT NULL,
                        file_id TEXT NOT NULL,
                        path TEXT NOT NULL,
                        path_lower TEXT NOT NULL,
                        type TEXT NOT NULL,
                        parent_version_id TEXT,
                        sha256 TEXT,
                        size INTEGER,
                        mtime INTEGER,
                        device_id TEXT,
                        td_file_id INTEGER,
                        applied INTEGER DEFAULT 0
                    );
                    INSERT INTO messages (message_id, version_id, file_id, path, path_lower, type, applied)
                    VALUES (1, '', '', 'old.txt', 'old.txt', 'd', 0);";
                cmd.ExecuteNonQuery();
            }

            using var db = new Db(path);
            var store = new Store(db);

            var old = Assert.Single(await store.GetAllRemoteMessagesAsync());
            Assert.Equal(1L, old.MessageId);
            Assert.Equal(JsonValueKind.Undefined, old.RawJson.ValueKind);

            Assert.True(await store.SaveRemoteMessageAsync(Service(2, "x", "old.txt", "{\"f\":\"\",\"d\":\"dev9\",\"m\":1700000999}")));

            var after = await store.GetAllRemoteMessagesAsync();
            Assert.Equal(2, after.Count);
            Assert.Equal("dev9", after[1].RawJson.GetProperty("d").GetString());
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public async Task Duplicate_Message_Id_Keeps_Original_Json()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(1400, "d", "docs", "{\"p\":\"docs\",\"d\":\"dev1\"}")));
        Assert.False(await _store.SaveRemoteMessageAsync(Service(1400, "d", "docs", "{\"p\":\"other\",\"d\":\"dev2\"}")));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal("docs", one.RawJson.GetProperty("p").GetString());
        Assert.Equal("dev1", one.RawJson.GetProperty("d").GetString());
    }

    // === fidelity ===

    [Fact]
    public async Task Unicode_Json_RoundTrips()
    {
        string unicodePath = "\u0434\u043E\u043A\u0443\u043C\u0435\u043D\u0442\u044B/\u043E\u0442\u0447\u0451\u0442.txt";
        string json = "{\"p\":\"" + unicodePath + "\",\"d\":\"dev1\"}";
        Assert.True(await _store.SaveRemoteMessageAsync(Service(1500, "d", unicodePath, json)));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal(unicodePath, one.Path);
        Assert.Equal(unicodePath, one.RawJson.GetProperty("p").GetString());
    }

    [Fact]
    public async Task Nested_Json_Is_Stored_Verbatim()
    {
        const string json = "{\"p\":\"docs\",\"meta\":{\"tags\":[\"a\",\"b\"],\"n\":42},\"flag\":true}";
        Assert.True(await _store.SaveRemoteMessageAsync(Service(1600, "d", "docs", json)));

        var one = Assert.Single(await _store.GetAllRemoteMessagesAsync());
        Assert.Equal(json, one.RawJson.GetRawText());
        Assert.Equal(JsonValueKind.Array, one.RawJson.GetProperty("meta").GetProperty("tags").ValueKind);
        Assert.Equal(42, one.RawJson.GetProperty("meta").GetProperty("n").GetInt32());
        Assert.True(one.RawJson.GetProperty("flag").GetBoolean());
    }

    [Fact]
    public async Task Records_Are_Returned_Asc_With_Their_Json()
    {
        Assert.True(await _store.SaveRemoteMessageAsync(Service(3000, "d", "z", "{\"p\":\"z\"}")));
        Assert.True(await _store.SaveRemoteMessageAsync(FileRecord(1000, "a.txt", "fid0000000000000000010", "vid0000000000000000010", "", 5)));
        Assert.True(await _store.SaveRemoteMessageAsync(Service(2000, "x", "a.txt", "{\"f\":\"fid0000000000000000010\",\"d\":\"dev1\",\"m\":1700001000}")));

        var all = await _store.GetAllRemoteMessagesAsync();
        Assert.Equal(3, all.Count);
        Assert.Equal(1000L, all[0].MessageId);
        Assert.Equal(2000L, all[1].MessageId);
        Assert.Equal(3000L, all[2].MessageId);
        Assert.Equal(JsonValueKind.Undefined, all[0].RawJson.ValueKind);
        Assert.Equal("fid0000000000000000010", all[1].RawJson.GetProperty("f").GetString());
        Assert.Equal("z", all[2].RawJson.GetProperty("p").GetString());
    }
}
