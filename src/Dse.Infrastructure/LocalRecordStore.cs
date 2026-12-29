using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dse.Domain;

namespace Dse.Infrastructure;

public sealed partial class LocalRecordStore(LocalIngestionFiles files) : IRecordStore
{
    private readonly string path = Path.Combine(files.Root, "records.json");
    private readonly Func<string, byte[], CancellationToken, Task> writeSnapshot = LocalIngestionFiles.WriteAsync;
    private CachedSnapshot? cached;
    internal int SnapshotLoadCount { get; private set; }
    internal LocalRecordStore(LocalIngestionFiles files, Func<string, byte[], CancellationToken, Task> writeSnapshot)
        : this(files) => this.writeSnapshot = writeSnapshot;

    // All access, including the on-disk generation check, stays under store.lock.
    // Every atomic replacement gets a unique ID, even for equal versions, sizes and timestamps.
    private sealed record CachedSnapshot(MemoryRecordStore Store, byte[] Header, long Length, DateTime Modified, DateTime Created)
    {
        public bool Matches(FileInfo file)
        {
            if (Length != file.Length || Modified != file.LastWriteTimeUtc || Created != file.CreationTimeUtc) return false;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            Span<byte> header = stackalloc byte[Header.Length];
            stream.ReadExactly(header);
            return header.SequenceEqual(Header);
        }
    }

    private void Remember(MemoryRecordStore memory, FileInfo file, Guid id, byte[] bytes)
    {
        // Legacy files remain readable. Only cache the compact format that carries our generation.
        if (id == Guid.Empty) return;
        var header = Encoding.UTF8.GetBytes($"{{\"SnapshotId\":\"{id:D}\"");
        if (bytes.AsSpan().StartsWith(header))
            cached = new(memory, header, bytes.LongLength, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }

    private async Task<MemoryRecordStore> LoadAsync(CancellationToken ct)
    {
        var file = new FileInfo(path);
        if (file.Exists && cached?.Matches(file) == true) return cached.Store;
        cached = null;
        var memory = new MemoryRecordStore();
        if (!file.Exists) return memory;
        var bytes = await File.ReadAllBytesAsync(path, ct);
        var snapshot = JsonSerializer.Deserialize<LocalRecordSnapshot>(bytes) ?? throw new JsonException("Missing local snapshot");
        memory.Restore(snapshot);
        SnapshotLoadCount++;
        Remember(memory, file, snapshot.SnapshotId, bytes);
        return memory;
    }

    private Task<T> Run<T>(Func<MemoryRecordStore, Task<T>> operation, bool save, CancellationToken ct) => files.LockedAsync(async () =>
    {
        var memory = await LoadAsync(ct);
        // The store mutates in place. No failed batch, serialization or file write may leak into a later read.
        if (save) cached = null;
        var result = await operation(memory);
        if (save)
        {
            var snapshot = memory.Snapshot() with { SnapshotId = Guid.NewGuid() };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
            await writeSnapshot(path, bytes, ct);
            Remember(memory, new FileInfo(path), snapshot.SnapshotId, bytes);
        }
        return result;
    }, ct);
    public Task<StoredRecord?> ReadAsync(RecordPartition partition, string id, CancellationToken ct) => Run(store => store.ReadAsync(partition, id, ct), false, ct);
    public Task CommitAsync(RecordPartition partition,IReadOnlyList<RecordWrite> writes,CancellationToken ct) =>
        Commit(partition, writes, ct, profile: false);
    public Task CommitProfileAsync(RecordPartition partition, IReadOnlyList<RecordWrite> writes, CancellationToken ct) =>
        Commit(partition, writes, ct, profile: true);
    private Task Commit(RecordPartition partition, IReadOnlyList<RecordWrite> writes, CancellationToken ct, bool profile)
    {
        FencedReadPhase.RequireWritable();
        return Run(async store =>
        {
            // Normalize only changed records so JSON number and date conversions match a cold read.
            var persisted = JsonSerializer.Deserialize<RecordWrite[]>(JsonSerializer.SerializeToUtf8Bytes(writes))!;
            if (profile) await store.CommitProfileAsync(partition, persisted, ct);
            else await store.CommitAsync(partition, persisted, ct);
            return true;
        }, true, ct);
    }
    public Task<RecordPage> QueryAsync(RecordPartition partition, string kind, string? parentField, string? parentId, int size, string? token, CancellationToken ct) => Run(store => store.QueryAsync(partition, kind, parentField, parentId, size, token, ct), false, ct);
}
public sealed record LocalRecordSnapshot(long Version, LocalStoredRecord[] Records)
{
    [JsonPropertyOrder(-1)]
    public Guid SnapshotId { get; init; }
}
public sealed record LocalStoredRecord(RecordPartition Partition, StoredRecord Record);
