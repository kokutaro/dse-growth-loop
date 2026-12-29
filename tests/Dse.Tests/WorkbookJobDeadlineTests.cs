using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dse.Tests;

public sealed class WorkbookJobDeadlineTests
{
    private sealed class SlowWorkbook(ManualPipelineClock clock, int delaySeconds, bool oneSectionPerCell) : IWorkbookStructurer, IDecisionProvider
    {
        public bool Reject { get; set; }
        public List<string> Seen { get; } = [];
        public async Task<AiResult<WorkbookStructure>> StructureWorkbookAsync(AiContext context, CancellationToken ct)
        {
            if (Reject) throw new DomainException(422, "WORKBOOK_AI_EVIDENCE_LIMIT");
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), clock, ct);
            Seen.AddRange(context.Evidence.Select(e => e.Id));
            if (oneSectionPerCell)
                return new(AiStatus.Succeeded, new(context.Evidence.Select(e => new WorkbookSection("project", [e.Id])).ToArray()), "mock", null);
            return await new PipelineAi().StructureWorkbookAsync(context, ct);
        }
        public async Task<AiResult<Decisions>> DecideAsync(AiContext context, string text, ChoiceQuestion[] choices, NoulQuestion[] nouls, CancellationToken ct)
        {
            if (oneSectionPerCell) await Task.Delay(TimeSpan.FromSeconds(3), clock, ct);
            return await new PipelineAi().DecideAsync(context, text, choices, nouls, ct);
        }
    }

    [Theory]
    [InlineData(100, 5, 6, false, false, 0)]    // single-window deadline
    [InlineData(353, 5, 41, false, false, 0)]   // queue renewals alone do not extend a stalled stage
    [InlineData(353, 120, 31, true, false, 0)]  // explicit retry of an earlier limit rejection
    [InlineData(2101, 5, 7, true, false, 0)]    // more than 20 batches and multiple idle windows
    [InlineData(21, 5, 1, true, true, 0)]       // small sheet with many individual projects
    [InlineData(80, 5, 2, true, false, 600)]    // split by text size below the cell threshold
    public async Task Only_progress_on_large_workbooks_gets_extra_time(int count, int window, int delay, bool retry, bool oneSectionPerCell, int extraChars)
    {
        var store = new MemoryRecordStore();
        await DemoRecords.SeedAsync(store, "demo", default);
        var repo = new PrimaryRepository(store);
        var partition = RecordPartition.Catalog("demo");
        async Task<StoredRecord> Read(string id) => (await repo.ReadAsync(partition, id, default))!;
        var clock = new ManualPipelineClock();
        var blobs = new WorkflowIngestionTests.Blobs();
        var queue = new FaultQueue(new WorkflowIngestionTests.Queue());
        var notifications = new JobNotifications(repo, queue, clock);
        var fence = new AccessFence(repo);
        var options = new IngestionOptions { ProcessingSeconds = window, Attempts = 1 };
        var extractor = new OfficeExtractor(options);
        var upload = new DocumentUploads(repo, fence, new(repo, clock), blobs, extractor, options, notifications, clock);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Data:Mode"] = "Demo", ["Ai:Mode"] = "Mock", ["AiUsage:MaxInputTokens"] = "16000",
              ["AiUsage:MaxOutputTokens"] = "4096" }).Build();
        var ai = new PipelineAi();
        var workbook = new SlowWorkbook(clock, delay, oneSectionPerCell) { Reject = retry };
        var pipeline = new ProfilePipeline(repo, store, fence, ai, workbook, new(config), config, clock, workbookStructurer: workbook);
        var processor = new IngestionProcessor(repo, blobs, queue, extractor, options, fence, clock,
            NullLogger<IngestionProcessor>.Instance, pipeline, notifications);
        var rows = string.Concat(Enumerable.Range(1, count).Select(i =>
            $"<row r=\"{i}\"><c r=\"A{i}\" t=\"inlineStr\"><is><t>架空業務{i}{new string('文', extraChars)}</t></is></c></row>"));
        var bytes = OfficeFixtures.Package(true,
            $"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>{rows}</sheetData></worksheet>");
        var accepted = await upload.UploadAsync(IdentityResolver.Demo, "架空経歴", "profile", "dummy.xlsx",
            OfficeExtractor.ExcelMime, bytes, "deadline-upload-01", default);
        Assert.True(await processor.RunOnceAsync(default));
        var docId = accepted.Body!["documentId"]!.GetValue<string>();
        var document = (await Read(docId)).Value;
        Assert.Equal(count, document["workbookCapture"]!["spanCount"]!.GetValue<int>());
        var jobId = document.Text("enrichmentJobId");
        if (retry)
        {
            Assert.True(await processor.RunOnceAsync(default));
            var rejected = await Read(jobId);
            Assert.Equal("needs_review", rejected.Value.Text("status"));
            Assert.Equal("WORKBOOK_AI_EVIDENCE_LIMIT", rejected.Value.Text("lastErrorCode"));
            workbook.Reject = false;
            var retryService = new IngestionRetry(repo, fence, new(repo, clock), notifications, clock);
            Task<MutationResponse> Retry() => retryService.RetryAsync(IdentityResolver.Demo, rejected.Value.Text("id"), rejected.ETag,
                "deadline-retry-01", "架空経歴の全件再処理", default);
            var queued = await Retry();
            var nextId = queued.Body!["jobId"]!.GetValue<string>();
            Assert.Equal(nextId, (await Retry()).Body!["jobId"]!.GetValue<string>());
            Assert.Equal(jobId, (await Read(nextId)).Value.Text("supersedesJobId"));
            Assert.Equal(nextId, (await Read(docId)).Value.Text("enrichmentJobId"));
            Assert.Equal("queued", (await Read(docId)).Value.Text("aiState"));
            jobId = nextId;
        }
        var start = clock.GetTimestamp();
        var extensions = new List<TimeSpan>();
        await clock.Drive(processor.RunOnceAsync(default, extensions.Add), 400);
        var job = (await Read(jobId)).Value;
        Assert.Null(job["leaseUntil"]);
        if (retry)
        {
            Assert.True(job.Text("status") == "ready", job.Text("lastErrorCode"));
            Assert.True(clock.GetElapsedTime(start) > TimeSpan.FromSeconds(window == 120 ? window : 8 * window));
            Assert.True(extensions.Count > 1);
            Assert.All(extensions, extension => Assert.Equal(TimeSpan.FromSeconds(8 * window), extension));
            Assert.True(queue.Renewed.Task.IsCompletedSuccessfully);
            Assert.Equal("complete", (await Read(docId)).Value.Text("aiState"));
            await processor.RunOnceAsync(default); // duplicate notification must not re-run a completed job
            Assert.Equal(count, workbook.Seen.Count);
            Assert.Equal(count, workbook.Seen.Distinct().Count());
            if (oneSectionPerCell)
            {
                var person = (await Read(IdentityResolver.Demo.PersonId)).Value;
                Assert.Equal(count, person.Strings("experienceIds").Length);
                var projection = Jobs.Create(person, "projection", clock.GetUtcNow());
                // Change the text to force fresh classifications on the projection path.
                foreach (var id in person.Strings("experienceIds"))
                {
                    var experience = await Read(id);
                    experience.Value["description"] = experience.Value.Text("description") + "（架空の訂正）";
                    await repo.CommitAsync(partition, [RecordWrite.Replace(experience.Value, experience.ETag)], default);
                }
                await repo.CommitAsync(partition, [RecordWrite.Create(projection)], default);
                await notifications.TrySendAsync("demo", projection.Text("id"), default);
                extensions.Clear();
                start = clock.GetTimestamp();
                await clock.Drive(processor.RunOnceAsync(default, extensions.Add));
                Assert.Equal("ready", (await Read(projection.Text("id"))).Value.Text("status"));
                Assert.True(clock.GetElapsedTime(start) > TimeSpan.FromSeconds(8 * window));
                Assert.True(extensions.Count > count);
            }
        }
        else
        {
            Assert.Equal("failed", job.Text("status"));
            Assert.Equal("PROCESSING_TIMEOUT", job.Text("lastErrorCode"));
            Assert.Equal(count > 100 ? 1 : 0, extensions.Count);
            Assert.True(clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(count > 100 ? window * 8 : window));
            Assert.Empty((await Read(IdentityResolver.Demo.PersonId)).Value.Strings("experienceIds"));
        }
    }
}
