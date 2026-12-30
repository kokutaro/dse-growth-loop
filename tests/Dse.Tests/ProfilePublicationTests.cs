using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public sealed class ProfilePublicationTests
{
    private static readonly RecordPartition Partition = RecordPartition.Catalog("demo");
    private static JsonObject Value(string kind, string id, int version = 1)
    {
        var value = RecordJson.New(kind, id, "demo", "owner", [], DateTimeOffset.UnixEpoch);
        value["sourceVersion"] = version;
        if (kind == "experience") value["personId"] = "person";
        return value;
    }

    private sealed class Batches : IRecordStore
    {
        private readonly MemoryRecordStore inner = new();
        public List<int> Sizes { get; } = [];
        public bool FailActivation { get; set; }
        public Task<StoredRecord?> ReadAsync(RecordPartition p, string id, CancellationToken ct) =>
            inner.ReadAsync(p, id, ct);
        public Task<RecordPage> QueryAsync(RecordPartition p, string kind, string? field, string? parent, int size, string? token, CancellationToken ct) =>
            inner.QueryAsync(p, kind, field, parent, size, token, ct);
        public Task CommitAsync(RecordPartition p, IReadOnlyList<RecordWrite> writes, CancellationToken ct)
        {
            BatchRules.Validate(p, writes);
            Sizes.Add(writes.Count);
            if (FailActivation && writes.Any(w => w.Value.Text("kind") == "profileCommit"))
                throw new StoreConflictException(true);
            return inner.CommitAsync(p, writes, ct);
        }
    }

    [Fact]
    public async Task Failed_final_transaction_keeps_old_children_visible_and_all_new_rows_hidden_until_retry()
    {
        var physical = new Batches();
        var store = new CosmosRecordStore(physical);
        await store.CommitAsync(Partition, [RecordWrite.Create(Value("person", "person")),
            RecordWrite.Create(Value("experience", "old"))], default);
        async Task<RecordWrite[]> Plan()
        {
            var person = await store.ReadAsync(Partition, "person", default);
            var old = await store.ReadAsync(Partition, "old", default);
            return [RecordWrite.Replace(Value("person", "person", 2), person!.ETag),
                RecordWrite.Replace(Value("experience", "old", 2), old!.ETag),
                .. Enumerable.Range(0, 201).Select(i => RecordWrite.Create(Value("experience", $"new-{i:D3}"))),
                RecordWrite.Create(Value("searchUnit", "projection")),
                RecordWrite.Create(Value("job", "job"))];
        }
        async Task<List<StoredRecord>> Experiences()
        {
            var rows = new List<StoredRecord>();
            string? token = null;
            do
            {
                var page = await store.QueryAsync(Partition, "experience", "personId", "person", 100, token, default);
                rows.AddRange(page.Items);
                token = page.ContinuationToken;
            } while (token is not null);
            return rows;
        }

        physical.FailActivation = true;
        var plan = await Plan();
        await Assert.ThrowsAsync<StoreConflictException>(() => store.CommitProfileAsync(Partition, plan, default));
        Assert.Equal([2, 100, 100, 3, 3], physical.Sizes);
        Assert.Equal(1, Assert.Single(await Experiences()).Value.Number("sourceVersion"));
        foreach (var id in new[] { "old", "person" })
            Assert.Equal(1, (await store.ReadAsync(Partition, id, default))!.Value.Number("sourceVersion"));
        foreach (var id in new[] { "new-000", "new-200", "projection", "job" })
            Assert.Null(await store.ReadAsync(Partition, id, default));
        var aborted = (await physical.ReadAsync(Partition, "projection", default))!.Value;
        Assert.False(await new CosmosRecordStore.Visibility(store, Partition).PublishedAsync(aborted, default));

        physical.FailActivation = false;
        await store.CommitProfileAsync(Partition, await Plan(), default);
        Assert.Equal(2, (await store.ReadAsync(Partition, "person", default))!.Value.Number("sourceVersion"));
        Assert.Equal(2, (await store.ReadAsync(Partition, "old", default))!.Value.Number("sourceVersion"));
        Assert.NotNull(await store.ReadAsync(Partition, "job", default));
        var saved = await Experiences();
        Assert.Equal(202, saved.Count);
        Assert.All(saved, r =>
        {
            Assert.Null(r.Value["profileCommitId"]);
            Assert.Null(r.Value["previousProfileValue"]);
        });
        var visibility = new CosmosRecordStore.Visibility(store, Partition);
        Assert.False(await visibility.PublishedAsync(aborted, default));
        Assert.True(await visibility.PublishedAsync((await physical.ReadAsync(Partition, "projection", default))!.Value, default));
        await Assert.ThrowsAsync<StoreConflictException>(() => store.CommitProfileAsync(Partition, plan, default));
    }

    [Fact]
    public async Task Bytes_can_require_paging_even_when_there_are_fewer_than_one_hundred_operations()
    {
        var physical = new Batches();
        var store = new CosmosRecordStore(physical);
        var writes = Enumerable.Range(1, 50).Select(i =>
        {
            var experience = Value("experience", $"exp-{i}");
            experience["description"] = new string('架', 8000);
            return RecordWrite.Create(experience);
        }).Append(RecordWrite.Create(Value("person", "person"))).ToArray();
        await Assert.ThrowsAsync<DomainException>(() => store.CommitAsync(Partition, writes, default));
        await store.CommitProfileAsync(Partition, writes, default);
        Assert.Equal(3, physical.Sizes.Count);
        Assert.Equal(50, (await store.QueryAsync(Partition, "experience", null, null, 100, null, default)).Items.Length);
        await Assert.ThrowsAsync<StoreConflictException>(() => store.CommitProfileAsync(Partition, writes, default));
    }
}
