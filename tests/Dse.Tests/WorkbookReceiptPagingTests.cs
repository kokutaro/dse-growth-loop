using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public sealed class WorkbookReceiptPagingTests
{
    private sealed class CountedRepository : IPrimaryRepository
    {
        private readonly IPrimaryRepository inner = new PrimaryRepository(new MemoryRecordStore());
        public int AuditPages { get; private set; }
        public int CleanupBatches { get; private set; }
        public Task<StoredRecord?> ReadAsync(RecordPartition p, string id, CancellationToken ct) => inner.ReadAsync(p, id, ct);
        public Task<RecordPage> QueryAsync(RecordPartition p, string kind, string? field, string? parent, int size, string? token, CancellationToken ct)
        {
            if (kind == "aiRun") AuditPages++;
            return inner.QueryAsync(p, kind, field, parent, size, token, ct);
        }
        public Task CommitAsync(RecordPartition p, IReadOnlyList<RecordWrite> writes, CancellationToken ct)
        {
            if (writes.Any(w => w.Value.Text("kind") == AiResultReceipts.Kind && w.Value.Text("state") == "completed"))
                CleanupBatches++;
            return inner.CommitAsync(p, writes, ct);
        }
    }

    [Theory]
    [InlineData("pending", false)]
    [InlineData("succeeded", false)]
    [InlineData("expired", false)]
    [InlineData("not_dispatched", true)]
    public async Task New_batch_version_holds_old_sends_in_this_lineage_but_allows_a_new_document_version(string state, bool canProceed)
    {
        var repository = new CountedRepository();
        var actor = IdentityResolver.Demo;
        var partition = RecordPartition.Catalog(actor.TenantId);
        var clock = new ManualPipelineClock();
        var now = clock.GetUtcNow();
        var receipts = new AiResultReceipts(repository, clock);
        var doc = RecordJson.New("document", "doc-workbook", actor.TenantId, actor.PrincipalId, actor.ScopeIds, now);
        doc["activeVersion"] = 1;
        doc["accessVersion"] = 1;
        doc["workbookCapture"] = new JsonObject { ["spanCount"] = 353 };
        var old = Jobs.Create(doc, "enrichment", now, "job-old");
        old["status"] = "needs_review";
        var retry = Jobs.Create(doc, "enrichment", now, "job-retry");
        retry["status"] = "processing";
        retry["supersedesJobId"] = old.Text("id");
        await repository.CommitAsync(partition, [RecordWrite.Create(doc), RecordWrite.Create(old), RecordWrite.Create(retry)], default);
        // Put the incompatible stage after a page of other receipts.
        var rows = Enumerable.Range(0, 101).Select(index =>
        {
            var row = RecordJson.New(AiResultReceipts.Kind, $"receipt-{index:D3}", actor.TenantId, actor.PrincipalId, actor.ScopeIds, now);
            row["jobId"] = old.Text("id");
            row["stage"] = index == 100 ? "structure-workbook:workbook-batch-v2:0" : $"skills:exp-{index}";
            row["state"] = state;
            return RecordWrite.Create(row);
        });
        foreach (var batch in rows.Chunk(100)) await repository.CommitAsync(partition, batch, default);
        Task<AiResultReceipts.Handle> Begin(JsonObject job) =>
            receipts.BeginAsync(new(actor, job.Text("id"), WorkbookRules.BatchVersion, "taxonomy-v1", job.Number("aggregateVersion"), [], [])
                { PipelineStage = $"structure-workbook:{WorkbookRules.BatchVersion}:0" }, actor, "binding", "new-run", default);
        if (canProceed) Assert.Null((await Begin(retry)).Result);
        else Assert.Equal("AI_RESULT_REVIEW_REQUIRED", (await Assert.ThrowsAsync<DomainException>(() => Begin(retry))).Code);

        doc["sourceVersion"] = 2;
        doc["activeVersion"] = 2;
        var next = Jobs.Create(doc, "enrichment", now, "job-new-version");
        next["status"] = "processing";
        var previous = (await repository.ReadAsync(partition, doc.Text("id"), default))!;
        await repository.CommitAsync(partition, [RecordWrite.Replace(doc, previous.ETag), RecordWrite.Create(next)], default);
        Assert.Null((await Begin(next)).Result);
    }

    [Fact]
    public async Task Long_workbook_reuses_all_successes_and_only_erases_their_bodies_across_receipt_pages()
    {
        var actor = IdentityResolver.Demo;
        var partition = RecordPartition.Catalog(actor.TenantId);
        var clock = new ManualPipelineClock();
        var now = clock.GetUtcNow();
        var repository = new CountedRepository();
        var doc = RecordJson.New("document", "doc-workbook", actor.TenantId, actor.PrincipalId, actor.ScopeIds, now);
        doc["activeVersion"] = 1;
        doc["accessVersion"] = 1;
        doc["workbookCapture"] = new JsonObject { ["spanCount"] = 5000 };
        JsonObject Job(string id)
        {
            var job = Jobs.Create(doc, "enrichment", now, id);
            job["status"] = "processing";
            job["leaseOwner"] = "owner";
            job["leaseUntil"] = now.AddMinutes(1);
            return job;
        }
        var job = Job("job-first");
        await repository.CommitAsync(partition, [RecordWrite.Create(doc), RecordWrite.Create(job)], default);
        Task<AiResultReceipts.Handle> Begin(string jobId, int index)
        {
            var context = new AiContext(actor, jobId, WorkbookRules.BatchVersion, "taxonomy-v1", 1, [], [])
                { PipelineStage = $"structure-workbook:{WorkbookRules.BatchVersion}:{index}" };
            return new AiResultReceipts(repository, clock).BeginAsync(context, actor, $"binding-{index}", $"{jobId}-run-{index}", default);
        }
        async Task Replace(JsonObject value)
        {
            var previous = (await repository.ReadAsync(partition, value.Text("id"), default))!;
            await repository.CommitAsync(partition, [RecordWrite.Replace(value, previous.ETag)], default);
        }

        // Existing modern audit history is allowed past page 20. It should be
        // read only once during this lease, even though each stage creates a service.
        var runs = Enumerable.Range(0, 2001).Select(i =>
        {
            var row = RecordJson.New("aiRun", $"history-{i:D4}", actor.TenantId, actor.PrincipalId, actor.ScopeIds, now);
            row["jobId"] = job.Text("id");
            row["trace"] = new JsonObject { ["attemptCount"] = 1, ["durableResultVersion"] = AiResultReceipts.Version };
            return RecordWrite.Create(row);
        });
        foreach (var page in runs.Chunk(100)) await repository.CommitAsync(partition, page, default);

        const int successful = 213;
        var receipts = new AiResultReceipts(repository, clock);
        var receiptIds = new List<string>();
        using (AiResultReceipts.BeginDelivery(repository, new(actor.TenantId, job.Text("id"), 1), "owner"))
        {
            for (var i = 0; i < successful; i++)
            {
                var pending = await Begin(job.Text("id"), i);
                Assert.Null(pending.Result);
                await receipts.CompleteAsync(pending, new { index = i }, pending.Row.Value.Text("runId"), default);
                receiptIds.Add(pending.Row.Value.Text("id"));
            }
            Assert.Equal(21, repository.AuditPages);
            job["leaseOwner"] = "other";
            await Replace(job);
            var lost = await Assert.ThrowsAsync<DomainException>(() => Begin(job.Text("id"), successful));
            Assert.Equal("LEASE_LOST", lost.Code);
        }

        job["status"] = "failed";
        await Replace(job);
        var retry = Job("job-retry");
        retry["supersedesJobId"] = job.Text("id");
        await repository.CommitAsync(partition, [RecordWrite.Create(retry)], default);
        string unknownId;
        using (AiResultReceipts.BeginDelivery(repository, new(actor.TenantId, retry.Text("id"), 1), "owner"))
        {
            for (var i = 0; i < successful; i++)
            {
                var replay = await Begin(retry.Text("id"), i);
                Assert.Equal(i, replay.Result!["index"]!.GetValue<int>());
                Assert.Equal($"job-first-run-{i}", replay.OriginRunId);
            }
            // A previously unseen stage rechecks every ancestor for legacy sends.
            unknownId = (await Begin(retry.Text("id"), successful)).Row.Value.Text("id");
            Assert.Equal(43, repository.AuditPages);
            var blocked = await Assert.ThrowsAsync<DomainException>(() => Begin(retry.Text("id"), successful));
            Assert.Equal("AI_RESULT_REVIEW_REQUIRED", blocked.Code);
        }
        await receipts.ForgetCompletedAsync(actor.TenantId, retry.Text("id"), default);
        Assert.Equal(0, repository.CleanupBatches);
        retry["status"] = "ready";
        await Replace(retry);
        await receipts.ForgetCompletedAsync(actor.TenantId, retry.Text("id"), default);
        foreach (var id in receiptIds)
        {
            Assert.Equal("completed", (await repository.ReadAsync(partition, id, default))!.Value.Text("state"));
            Assert.Null((await repository.ReadAsync(partition, id + "-body", default))!.Value["aiResult"]);
        }
        Assert.Equal("pending", (await repository.ReadAsync(partition, unknownId, default))!.Value.Text("state"));
        await receipts.ForgetCompletedAsync(actor.TenantId, retry.Text("id"), default);
        Assert.Equal(5, repository.CleanupBatches);
    }
}
