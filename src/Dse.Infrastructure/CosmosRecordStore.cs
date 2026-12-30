using System.Text.Json.Nodes;
using Dse.Domain;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Dse.Infrastructure;

// All profile publications run under the tenant's AccessFence. For a large plan,
// stage its children in physical batches. Only the last transaction publishes
// the marker, source head, document, job and any idempotency receipt.
// A missing marker must never expose a partly updated profile, even after a crash.
public sealed class CosmosRecordStore : IRecordStore
{
    private const string Publication = "profileCommitId";
    private const string Previous = "previousProfileValue";
    private readonly IRecordStore physical;

    public CosmosRecordStore(CosmosClient client, IConfiguration configuration, ILogger<CosmosRecordStore> logger)
        : this(new CosmosBatchStore(client, configuration, logger)) { }

    internal CosmosRecordStore(IRecordStore physical) => this.physical = physical;

    private static bool Child(RecordWrite write) => write.Value.Text("kind") is
        "experience" or "classificationResult" or "documentFragment" or "searchUnit" or "audit";

    // Marker lookups are shared only within one page. A later request must
    // see publications that became durable since this read.
    internal sealed class Visibility(IRecordStore store, RecordPartition partition)
    {
        private readonly Dictionary<string, bool> published = new(StringComparer.Ordinal);

        internal async Task<bool> PublishedAsync(JsonObject value, CancellationToken ct)
        {
            if (value[Publication] is null) return true;
            var id = value.Text(Publication);
            if (!published.TryGetValue(id, out var active))
            {
                var marker = await store.ReadAsync(partition, id, ct);
                published[id] = active = marker?.Value.Text("kind") == "profileCommit";
            }
            return active;
        }

        internal async Task<StoredRecord?> ResolveAsync(StoredRecord? row, CancellationToken ct)
        {
            if (row?.Value[Publication] is null) return row;
            if (!await PublishedAsync(row.Value, ct))
                return row.Value[Previous] is JsonObject previous
                    ? new(RecordJson.FromStorage(previous, row.ETag), row.ETag) : null;
            var value = row.Value.Copy();
            value.Remove(Publication);
            value.Remove(Previous);
            return new(value, row.ETag);
        }
    }

    public async Task<StoredRecord?> ReadAsync(RecordPartition partition, string id, CancellationToken ct)
    {
        var row = await physical.ReadAsync(partition, id, ct);
        if (row?.Value[Publication] is null) return row;
        return await new Visibility(physical, partition).ResolveAsync(row, ct);
    }

    public async Task<RecordPage> QueryAsync(RecordPartition partition, string kind, string? field, string? parent,
        int size, string? token, CancellationToken ct)
    {
        var page = await physical.QueryAsync(partition, kind, field, parent, size, token, ct);
        if (!page.Items.Any(r => r.Value[Publication] is not null)) return page;
        var visibility = new Visibility(physical, partition);
        var rows = new List<StoredRecord>();
        foreach (var row in page.Items)
            if (await visibility.ResolveAsync(row, ct) is { } visible) rows.Add(visible);
        return new(rows.ToArray(), page.ContinuationToken);
    }

    public Task CommitAsync(RecordPartition partition, IReadOnlyList<RecordWrite> writes, CancellationToken ct) =>
        physical.CommitAsync(partition, writes, ct);

    public async Task CommitProfileAsync(RecordPartition partition, IReadOnlyList<RecordWrite> writes, CancellationToken ct)
    {
        FencedReadPhase.RequireWritable();
        BatchRules.ValidateProfile(partition, writes);
        if (writes.Count <= BatchRules.MaxOperations && writes.Sum(w => (long)BatchRules.EstimatedBytes(w)) < BatchRules.MaxBytes)
        {
            await CommitPageAsync(partition, writes, ct);
            return;
        }

        var id = "profile-commit-" + Guid.NewGuid().ToString("N");
        var marker = RecordJson.New("profileCommit", id, partition.TenantId, "system", [], DateTimeOffset.UtcNow);
        RecordWrite[] heads = [.. writes.Where(w => !Child(w)), RecordWrite.Create(marker)];
        BatchRules.Validate(partition, heads);

        var visibility = new Visibility(physical, partition);
        var page = new List<RecordWrite>();
        var bytes = 0;
        foreach (var write in writes.Where(Child))
        {
            ct.ThrowIfCancellationRequested();
            var value = write.Value.Copy();
            value[Publication] = id;
            if (write.IfMatch is not null)
            {
                var row = await visibility.ResolveAsync(await physical.ReadAsync(partition, value.Text("id"), ct), ct);
                // Search projections have immutable versioned IDs. Replacements
                // must keep the same parent so paginated queries also see the old value.
                if (row is null || row.ETag != write.IfMatch || value.Text("kind") == "searchUnit" ||
                    new[] { "kind", "personId", "documentId", "documentVersionId", "entityId" }
                        .Any(key => row.Value.Text(key) != value.Text(key)))
                    throw new StoreConflictException(true);
                value[Previous] = RecordJson.ToStorage(row.Value);
            }
            var staged = write with { Value = value };
            var size = BatchRules.EstimatedBytes(staged);
            if (size >= BatchRules.MaxBytes) throw new DomainException(413, "PAYLOAD_TOO_LARGE");
            if (page.Count == BatchRules.MaxOperations || bytes + size >= BatchRules.MaxBytes)
            {
                await CommitPageAsync(partition, page, ct);
                page = [];
                bytes = 0;
            }
            page.Add(staged);
            bytes += size;
        }
        if (page.Count > 0) await CommitPageAsync(partition, page, ct);
        await physical.CommitAsync(partition, heads, ct);
    }

    private async Task CommitPageAsync(RecordPartition partition, IReadOnlyList<RecordWrite> page, CancellationToken ct)
    {
        try { await physical.CommitAsync(partition, page, ct); }
        catch (StoreConflictException conflict) when (!conflict.Stale)
        {
            // A failed publication may have created invisible children with
            // deterministic IDs. Reclaim only those, using their current ETags.
            var retry = page.ToArray();
            var visibility = new Visibility(physical, partition);
            var reclaimed = false;
            for (var i = 0; i < retry.Length; i++)
            {
                var write = retry[i];
                if (write.IfMatch is not null || !Child(write)) continue;
                var current = await physical.ReadAsync(partition, write.Value.Text("id"), ct);
                if (current is null) continue;
                if (current.Value.Text("kind") != write.Value.Text("kind") ||
                    await visibility.ResolveAsync(current, ct) is not null) throw;
                retry[i] = write with { IfMatch = current.ETag };
                reclaimed = true;
            }
            if (!reclaimed) throw;
            await physical.CommitAsync(partition, retry, ct);
        }
    }
}
