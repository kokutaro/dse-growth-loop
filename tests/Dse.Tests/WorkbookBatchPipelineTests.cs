using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dse.Tests;

public sealed class WorkbookBatchPipelineTests
{
    private static readonly RecordPartition Catalog = RecordPartition.Catalog("demo");
    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        ["Data:Mode"] = "Demo", ["Ai:Mode"] = "Mock", ["AiUsage:Stopped"] = "false",
        ["AiUsage:MaxInputTokens"] = "16000", ["AiUsage:MaxOutputTokens"] = "4096"
    }).Build();

    // Identical text at distinct addresses must survive pagination and batch boundaries.
    private static byte[] Package(int rows, bool verticalMerge = false, string? last = null)
    {
        var body = string.Concat(Enumerable.Range(1, rows).Select(i =>
        {
            var anchor = verticalMerge && i == 99 ? """<c r="A99" t="inlineStr"><is><t>共通</t></is></c>""" : "";
            var text = i == rows && last is not null ? last : "照合";
            return $"""<row r="{i}">{anchor}<c r="B{i}" t="inlineStr"><is><t>{text}</t></is></c></row>""";
        }));
        var merge = verticalMerge ? """<mergeCells><mergeCell ref="A99:A102"/></mergeCells>""" : "";
        return OfficeFixtures.Package(true, $"""
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>{body}</sheetData>{merge}
            </worksheet>
            """);
    }

    private static async Task<JsonObject> Capture(IngestionHarness h, byte[] bytes)
    {
        var upload = await h.Upload(bytes: bytes, excel: true);
        Assert.True(await h.Processor.RunOnceAsync(default));
        return (await h.Repo.ReadAsync(Catalog, upload.Body!.AsObject().Text("documentId"), default))!.Value;
    }

    private static ProfilePipeline Pipeline(IngestionHarness h, PipelineAi ai) =>
        new(h.Repo, h.Store, new(h.Repo), ai, ai, new(Config), Config, h.Clock);

    [Theory]
    [InlineData(100, false, 100)]
    [InlineData(101, false, 100)]
    [InlineData(104, true, 98)]
    public async Task Limit_keeps_single_request_contract_and_moves_a_vertical_merge_to_the_next_batch(
        int rows, bool merge, int expectedFirst)
    {
        using var h = new IngestionHarness();
        var doc = await Capture(h, Package(rows, merge));
        var batches = new List<AiContext>();
        var ai = new PipelineAi { WorkbookFactory = c =>
        {
            batches.Add(c);
            return new([new("project", c.Evidence.Select(e => e.Id).ToArray())]);
        }};
        var pipeline = Pipeline(h, ai);
        var plan = await pipeline.BuildAsync(Jobs.Create(doc, "enrichment", h.Clock.GetUtcNow()), default);
        var saved = Assert.Single(plan.Writes, w => w.Value.Text("kind") == "document").Value;
        Assert.Equal(expectedFirst, batches[0].Evidence.Length);
        if (rows == 100)
        {
            Assert.Equal(WorkbookRules.Version, Assert.Single(batches).PromptVersion);
            Assert.Equal("structure-workbook", batches[0].PipelineStage);
            Assert.NotNull(saved["workbookStructureRunId"]);
            Assert.Null(saved["workbookStructureRunIds"]);
            return;
        }
        Assert.Equal(2, batches.Count);
        Assert.All(batches, c => Assert.Equal(WorkbookRules.BatchVersion, c.PromptVersion));
        var ids = batches.SelectMany(c => c.Evidence).Select(e => e.Id).ToArray();
        Assert.Equal(rows + (merge ? 1 : 0), ids.Length);
        Assert.Equal(ids.Length, ids.Distinct().Count());
        if (merge)
        {
            var cells = new List<string>();
            foreach (var source in batches[1].Evidence)
            {
                var cell = (await h.Repo.ReadAsync(Catalog, source.Id, default))!.Value["sourceCell"]!.AsObject();
                cells.Add(cell.Text("address"));
                if (cell.Text("address") == "A99") Assert.Equal("A99:A102", cell.Text("mergeRange"));
            }
            Assert.Equal(["A99", "B99", "B100", "B101", "B102"], cells.Take(5));
        }
    }

    [Theory]
    [InlineData(21)]
    [InlineData(140)]
    public async Task Every_project_reaches_the_profile_and_the_index_in_one_publication(int rows)
    {
        using var h = new IngestionHarness();
        var doc = await Capture(h, Package(rows));
        var ai = new PipelineAi { WorkbookFactory = c =>
            new(c.Evidence.Select(e => new WorkbookSection("project", [e.Id])).ToArray()) };
        var store = new OperationMeasuredRecordStore(h.Store);
        var pipeline = new ProfilePipeline(h.Repo, store, new(h.Repo), ai, ai, new(Config), Config, h.Clock);
        var plan = await pipeline.BuildAsync(Jobs.Create(doc, "enrichment", h.Clock.GetUtcNow()), default);
        Assert.Equal(rows, ai.Calls);
        var projections = plan.Writes.Where(w => w.Value.Text("kind") == "searchUnit").ToArray();
        Assert.Equal(rows, projections.Length);
        var last = projections[^1];
        // A late conflict must leave both the first page and the profile unchanged.
        var conflict = plan.Writes.Select(w => w == last ? w with { IfMatch = "\"stale\"" } : w).ToArray();
        await Assert.ThrowsAsync<StoreConflictException>(() => store.CommitProfileAsync(Catalog, conflict, default));
        Assert.Null(await store.ReadAsync(Catalog, projections[0].Value.Text("id"), default));
        Assert.Null((await store.ReadAsync(Catalog, doc.Text("id"), default))!.Value["workbookStructure"]);
        if (rows == 140)
            await Assert.ThrowsAsync<ArgumentException>(() => store.CommitAsync(Catalog, plan.Writes, default));
        await pipeline.CommitAsync(plan, [], default);
        var person = (await h.Repo.ReadAsync(Catalog, IdentityResolver.Demo.PersonId, default))!.Value;
        Assert.Equal(rows, person.Strings("experienceIds").Distinct().Count());
        Assert.Equal(projections.Select(w => w.Value.Text("id")).Order(), person.Strings("projectionIds").Order());
        Assert.NotNull(await store.ReadAsync(Catalog, last.Value.Text("id"), default));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("previous-batch")]
    public async Task Invalid_second_batch_never_reaches_classification_or_partial_publication(string fault)
    {
        using var h = new IngestionHarness();
        var doc = await Capture(h, Package(120));
        var person = (await h.Repo.ReadAsync(Catalog, IdentityResolver.Demo.PersonId, default))!;
        var batches = new List<AiContext>();
        var ai = new PipelineAi { WorkbookFactory = c =>
        {
            batches.Add(c);
            var ids = c.Evidence.Select(e => e.Id).ToArray();
            if (batches.Count == 2)
            {
                if (fault == "missing") ids = ids[..^1];
                if (fault == "duplicate") ids[1] = ids[0];
                if (fault == "previous-batch") ids[0] = batches[0].Evidence[0].Id;
            }
            return new([new("project", ids)]);
        }};
        var job = Jobs.Create(doc, "enrichment", h.Clock.GetUtcNow());
        var error = await Assert.ThrowsAsync<DomainException>(() => Pipeline(h, ai).BuildAsync(job, default));
        Assert.Equal("WORKBOOK_STRUCTURE_COVERAGE", error.Code);
        Assert.Equal(2, batches.Count);
        Assert.Equal(0, ai.Calls);
        Assert.Equal(person.ETag, (await h.Repo.ReadAsync(Catalog, IdentityResolver.Demo.PersonId, default))!.ETag);
        Assert.Null((await h.Repo.ReadAsync(Catalog, doc.Text("id"), default))!.Value["workbookStructure"]);
        Assert.Empty((await h.Store.QueryAsync(Catalog, "experience", "personId", IdentityResolver.Demo.PersonId, 100, null, default)).Items);
    }

    [Fact]
    public async Task An_oversized_final_cell_rejects_the_whole_plan_before_sending_the_first_batch()
    {
        using var h = new IngestionHarness();
        var doc = await Capture(h, Package(101, last: new string('文', 6000)));
        var ai = new PipelineAi { WorkbookFactory = _ => throw new InvalidOperationException("No batch should start") };
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            Pipeline(h, ai).BuildAsync(Jobs.Create(doc, "enrichment", h.Clock.GetUtcNow()), default));
        Assert.Equal("AI_INPUTLIMIT", error.Code);
        Assert.Equal(0, ai.Calls);
    }

    [Fact]
    public async Task Retry_of_353_cells_after_classification_stop_reuses_each_batch_once_and_ignores_duplicate_delivery()
    {
        using var h = new IngestionHarness();
        AiService MockService(IRecordStore store)
        {
            var repo = new PrimaryRepository(store);
            return new(Config, repo, new(repo), new(repo), new(store, h.Clock), MockAiTransport.Instance, h.Clock);
        }
        IngestionProcessor Worker(IRecordStore store, AiService service, IDecisionProvider decisions)
        {
            var repo = new PrimaryRepository(store);
            var fence = new AccessFence(repo);
            var pipeline = new ProfilePipeline(repo, store, fence, service, decisions, new(Config), Config, h.Clock, service, service);
            return new(repo, h.Blobs, h.Queue, new OfficeExtractor(new()), new(), fence, h.Clock,
                NullLogger<IngestionProcessor>.Instance, pipeline, new JobNotifications(repo, h.Queue, h.Clock));
        }
        async Task<StoredRecord> Read(string id) => (await h.Repo.ReadAsync(Catalog, id, default))!;
        async Task<JsonObject[]> Runs(string jobId) => (await h.Repo.QueryAsync(Catalog, "aiRun", "jobId", jobId, 100, null, default))
            .Items.Select(r => r.Value).ToArray();
        var upload = await h.Upload(bytes: Package(353), excel: true);
        var docId = upload.Body!.AsObject().Text("documentId");
        using (var service = MockService(h.Store))
        {
            var worker = Worker(h.Store, service, new PipelineAi { Stopped = true });
            Assert.True(await worker.RunOnceAsync(default));
            Assert.True(await worker.RunOnceAsync(default));
        }
        var doc = (await Read(docId)).Value;
        var firstId = doc.Text("enrichmentJobId");
        var firstJob = await Read(firstId);
        Assert.Equal("budget_stopped", firstJob.Value.Text("status"));
        Assert.Equal(353, doc["workbookCapture"]!["spanCount"]!.GetValue<int>());
        Assert.Null(doc["workbookStructure"]);
        Assert.Empty((await Read(IdentityResolver.Demo.PersonId)).Value.Strings("experienceIds"));
        var original = await Runs(firstId);
        Assert.True(original.Length >= 4);
        Assert.All(original, r =>
        {
            Assert.Equal("structureWorkbook", r.Text("operation"));
            Assert.Equal(1, r["trace"]!.AsObject().Number("attemptCount"));
        });
        var expectedIds = original.SelectMany(r => r["trace"]!.AsObject().Strings("evidenceIds")).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(353, expectedIds.Length);
        Assert.Equal(353, expectedIds.Distinct().Count());
        h.Clock.Advance(360);
        var reopened = new LocalRecordStore(new LocalIngestionFiles(h.Path));
        using var restarted = MockService(reopened);
        var resumed = Worker(reopened, restarted, restarted);
        var retry = await h.Retry.RetryAsync(IdentityResolver.Demo, firstId, firstJob.ETag, "retry-workbook-353", "架空の再開確認", default);
        var retryId = retry.Body!.AsObject().Text("jobId");
        Assert.True(await resumed.RunOnceAsync(default));
        var ready = (await Read(retryId)).Value;
        Assert.True(ready.Text("status") == "ready", ready.Text("lastErrorCode"));
        var runs = await Runs(retryId);
        var restored = runs.Where(r => r.Text("operation") == "structureWorkbook").ToArray();
        Assert.Equal(original.Select(r => r.Text("id")).Order(), restored.Select(r => r["trace"]!.AsObject().Text("cachedFromRunId")).Order());
        Assert.All(restored, r =>
        {
            Assert.Equal("durable", r["trace"]!.AsObject().Text("cacheKind"));
            Assert.Equal("succeeded", r.Text("status"));
            Assert.Equal(0, r["trace"]!.AsObject().Number("attemptCount"));
        });
        foreach (var operation in new[] { "structureWorkbook", "decide", "extractSkills" })
            Assert.Equal(expectedIds, runs.Where(r => r.Text("operation") == operation)
                .SelectMany(r => r["trace"]!.AsObject().Strings("evidenceIds")).Order(StringComparer.Ordinal));
        var published = (await Read(docId)).Value;
        Assert.Equal("complete", published.Text("aiState"));
        Assert.Equal(restored.Select(r => r.Text("id")).Order(), published.Strings("workbookStructureRunIds").Order());
        var person = await Read(IdentityResolver.Demo.PersonId);
        Assert.Equal(original.Length, person.Value.Strings("experienceIds").Distinct().Count());
        await h.Queue.SendAsync(new("demo", retryId, 1), default);
        Assert.True(await resumed.RunOnceAsync(default));
        Assert.Equal(person.ETag, (await Read(IdentityResolver.Demo.PersonId)).ETag);
        Assert.Equal(runs.Length, (await Runs(retryId)).Length);
    }
}
