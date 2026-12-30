using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Dse.Tests;

public sealed class LocalRecordStoreCacheTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("dse-local-record-cache-");
    private static readonly RecordPartition Catalog = RecordPartition.Catalog("demo");
    private static readonly DateTimeOffset Created = DateTimeOffset.UnixEpoch;
    private string PathToRecords => Path.Combine(root.FullName, "records.json");
    private LocalRecordStore Open() => new(new LocalIngestionFiles(root.FullName));
    private static JsonObject Document(string id = "doc-1", string title = "架空資料A")
    {
        var value = RecordJson.New("document", id, "demo", "dummy", ["demo"], Created);
        value["title"] = title;
        return value;
    }

    [Fact]
    public async Task Three_passes_over_353_documents_and_paged_queries_load_the_snapshot_once()
    {
        var writer = Open();
        foreach (var batch in Enumerable.Range(1,353).Chunk(100))
            await writer.CommitAsync(Catalog, batch.Select(i => RecordWrite.Create(Document($"doc-{i}"))).ToArray(), default);
        var reader = Open();
        var timer = Stopwatch.StartNew();
        for (var pass = 0; pass < 3; pass++)
        {
            for (var i = 1; i <= 353; i++)
                Assert.NotNull(await reader.ReadAsync(Catalog, $"doc-{i}", default));
            string? cursor = null;
            var count = 0;
            do
            {
                var page = await reader.QueryAsync(Catalog, "document", null, null, 100, cursor, default);
                count += page.Items.Length;
                cursor = page.ContinuationToken;
            } while (cursor is not null);
            Assert.Equal(353, count);
        }
        output.WriteLine($"1059 reads + 12 page queries, {new FileInfo(PathToRecords).Length} bytes, {timer.ElapsedMilliseconds} ms");
        Assert.Equal(0, writer.SnapshotLoadCount);
        Assert.Equal(1, reader.SnapshotLoadCount);
    }

    [Fact]
    public async Task Other_writers_are_visible_and_stale_transactions_do_not_pollute_the_cache()
    {
        var first = Open();
        var second = Open();
        await first.CommitAsync(Catalog, [RecordWrite.Create(Document())], default);
        var original = (await first.ReadAsync(Catalog, "doc-1", default))!;
        await second.CommitAsync(Catalog, [RecordWrite.Replace(Document(title: "架空資料B"), original.ETag)], default);
        var stale = await Assert.ThrowsAsync<StoreConflictException>(() => first.CommitAsync(Catalog,
            [RecordWrite.Create(Document("doc-2")), RecordWrite.Replace(Document(title: "架空資料C"), original.ETag)], default));
        Assert.True(stale.Stale);
        Assert.Null(await first.ReadAsync(Catalog, "doc-2", default));
        var current = (await first.ReadAsync(Catalog, "doc-1", default))!;
        Assert.NotEqual(original.ETag, current.ETag);
        Assert.Equal("架空資料B", current.Value.Text("title"));
        await first.CommitAsync(Catalog, [RecordWrite.Create(Document("doc-2"))], default);
        Assert.Equal(2, (await second.QueryAsync(Catalog, "document", null, null, 100, null, default)).Items.Length);
    }

    [Fact]
    public async Task Same_length_time_and_version_replacement_and_deleted_file_do_not_serve_old_records()
    {
        var reader = Open();
        var alternate = new LocalRecordStore(new LocalIngestionFiles(Path.Combine(root.FullName, "alternate")));
        await reader.CommitAsync(Catalog, [RecordWrite.Create(Document())], default);
        await alternate.CommitAsync(Catalog, [RecordWrite.Create(Document(title: "架空資料B"))], default);
        var otherPath = Path.Combine(root.FullName, "alternate", "records.json");
        var timestamp = File.GetLastWriteTimeUtc(PathToRecords);
        Assert.Equal(new FileInfo(PathToRecords).Length, new FileInfo(otherPath).Length);
        File.SetLastWriteTimeUtc(otherPath, timestamp);
        File.Move(otherPath, PathToRecords, true);
        Assert.Equal("架空資料B", (await reader.ReadAsync(Catalog, "doc-1", default))!.Value.Text("title"));
        File.Delete(PathToRecords);
        Assert.Null(await reader.ReadAsync(Catalog, "doc-1", default));
        await reader.CommitAsync(Catalog, [RecordWrite.Create(Document("doc-2"))], default);
        Assert.Null(await Open().ReadAsync(Catalog, "doc-1", default));
    }

    [Fact]
    public async Task Legacy_format_migrates_on_next_write_and_invalid_json_does_not_return_stale_data()
    {
        var reader = Open();
        await reader.CommitAsync(Catalog, [RecordWrite.Create(Document())], default);
        var legacy = JsonNode.Parse(await File.ReadAllBytesAsync(PathToRecords))!.AsObject();
        legacy.Remove("SnapshotId");
        legacy["Records"]![0]!["Record"]!["Value"]!["title"] = "旧形式";
        await LocalIngestionFiles.WriteAsync(PathToRecords, JsonSerializer.SerializeToUtf8Bytes(legacy), default);
        Assert.Equal("旧形式", (await reader.ReadAsync(Catalog, "doc-1", default))!.Value.Text("title"));
        await reader.CommitAsync(Catalog, [RecordWrite.Create(Document("doc-2"))], default);
        var migrated = JsonSerializer.Deserialize<LocalRecordSnapshot>(await File.ReadAllBytesAsync(PathToRecords))!;
        Assert.NotEqual(Guid.Empty, migrated.SnapshotId);
        Assert.Equal(2, migrated.Records.Length);
        await LocalIngestionFiles.WriteAsync(PathToRecords, "{"u8.ToArray(), default);
        await Assert.ThrowsAsync<JsonException>(() => reader.ReadAsync(Catalog, "doc-1", default));
    }

    [Fact]
    public async Task Input_and_returned_data_are_detached_and_hot_values_have_disk_json_types()
    {
        var store = Open();
        var input = Document();
        input["numeric"] = 123;
        await store.CommitAsync(Catalog, [RecordWrite.Create(input)], default);
        input["title"] = "changed input";
        var row = (await store.ReadAsync(Catalog, "doc-1", default))!;
        row.Value["scopeIds"]![0] = "changed read";
        var page = await store.QueryAsync(Catalog, "document", null, null, 100, null, default);
        page.Items[0].Value["title"] = "changed page";
        var hot = (await store.ReadAsync(Catalog, "doc-1", default))!;
        Assert.Equal("架空資料A", hot.Value.Text("title"));
        Assert.Equal("demo", hot.Value["scopeIds"]![0]!.GetValue<string>());
        Assert.Equal(123L, hot.Value["numeric"]!.GetValue<long>());
        var cold = (await Open().ReadAsync(Catalog, "doc-1", default))!;
        Assert.True(JsonNode.DeepEquals(cold.Value, hot.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_write_always_reloads_the_actual_file_even_if_atomic_replace_completed(bool replaced)
    {
        await Open().CommitAsync(Catalog, [RecordWrite.Create(Document())], default);
        var store = new LocalRecordStore(new LocalIngestionFiles(root.FullName), async (path, bytes, ct) =>
        {
            if (replaced) await LocalIngestionFiles.WriteAsync(path, bytes, ct);
            throw new IOException("Simulated interruption");
        });
        var original = (await store.ReadAsync(Catalog, "doc-1", default))!;
        await Assert.ThrowsAsync<IOException>(() => store.CommitAsync(Catalog,
            [RecordWrite.Replace(Document(title: "架空資料B"), original.ETag)], default));
        var current = (await store.ReadAsync(Catalog, "doc-1", default))!;
        Assert.Equal(replaced ? "架空資料B" : "架空資料A", current.Value.Text("title"));
        Assert.Equal(replaced, current.ETag != original.ETag);
        Assert.Equal(2, store.SnapshotLoadCount);
    }

    public void Dispose() => root.Delete(recursive: true);
}
