using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public sealed class WorkbookBatchRetryTests
{
    [Theory]
    [InlineData("completed", true)]
    [InlineData("settled", true)]
    [InlineData("pending", false)]
    [InlineData("estimated", false)]
    [InlineData("different-request", false)]
    [InlineData("no-request-id", false)]
    [InlineData("different-source", false)]
    [InlineData("not-a-workbook", false)]
    [InlineData("timeout", false)]
    [InlineData("active", false)]
    public async Task Manual_retry_only_replaces_the_matching_rejected_and_settled_attempt_once(string scenario, bool allowed)
    {
        var store = new MemoryRecordStore();
        var clock = TimeProvider.System;
        var actor = IdentityResolver.Demo;
        var now = clock.GetUtcNow();
        var p = RecordPartition.Catalog(actor.TenantId);
        var receipts = new AiResultReceipts(new PrimaryRepository(store), clock, new AiLedger(store, clock));
        JsonObject Row(string kind, string id, bool system = false) =>
            RecordJson.New(kind, id, actor.TenantId, system ? "system" : actor.PrincipalId, actor.ScopeIds, now);
        var doc = Row("document", "doc-test");
        doc["activeVersion"] = 1;
        doc["accessVersion"] = 1;
        doc["status"] = "ready";
        if (scenario != "not-a-workbook") doc["workbookCapture"] = new JsonObject { ["spanCount"] = 353 };
        var previous = Jobs.Create(doc, "enrichment", now);
        previous["status"] = "processing";
        doc["enrichmentJobId"] = previous.Text("id");
        await store.CommitAsync(p, [RecordWrite.Create(doc), RecordWrite.Create(previous)], default);
        var first = new AiContext(actor, previous.Text("id"), WorkbookRules.CellSkillPrompt, "taxonomy", 1,
            [new("span", "doc-test-v1", 1)], []) { PipelineStage = "skills:fragment", WorkbookSectionKind = "context" };
        await receipts.BeginAsync(first, actor, "same", "old-run", default);
        var retry = Jobs.Create(doc, "enrichment", now);
        retry["status"] = "processing";
        retry["supersedesJobId"] = previous.Text("id");
        doc["enrichmentJobId"] = retry.Text("id");
        previous["status"] = "needs_review";
        previous["lastErrorCode"] = "AI_SCHEMAMISMATCH";
        var old = Row("aiRun", "old-run");
        old["operation"] = "extractSkills";
        old["status"] = "failed";
        old["errorCode"] = scenario == "timeout" ? "AI_TIMEOUT" : "AI_SCHEMAMISMATCH";
        old["jobId"] = first.JobId;
        old["trace"] = new JsonObject {
            ["promptVersion"] = first.PromptVersion, ["durableResultVersion"] = AiResultReceipts.Version,
            ["accountingMode"] = scenario == "settled" ? "Ledger" : "Disabled",
            ["attemptCount"] = 1, ["inputHash"] = "input", ["usageEstimated"] = scenario == "estimated",
            ["inputTokens"] = 20L, ["outputTokens"] = 10L, ["evidenceIds"] = new JsonArray("span"),
            ["providerRequestIds"] = scenario == "no-request-id" ? new JsonArray() : new JsonArray("request") };
        var current = Row("aiRun", "new-run");
        current["operation"] = "extractSkills";
        current["jobId"] = retry.Text("id");
        current["trace"] = new JsonObject { ["inputHash"] = "input" };
        var execution = scenario == "settled" ? Row("aiReservation", "reservation", true)
            : Row("aiExecution", "ai-exec-" + ConversationService.Hash("old-run"), true);
        execution["runId"] = "old-run";
        execution["state"] = scenario is "settled" or "pending" ? scenario : "completed";
        execution["accountingMode"] = old["trace"]!["accountingMode"]!.DeepClone();
        execution["actualInput"] = 20L;
        execution["actualOutput"] = 10L;
        var gate = Row("aiUsageGate", "system-ai-gate", true);
        gate["active"] = scenario == "active" ? new JsonArray(execution.Text("id")) : new JsonArray();
        await store.CommitAsync(p, [
            RecordWrite.Replace(doc, (await store.ReadAsync(p, doc.Text("id"), default))!.ETag),
            RecordWrite.Replace(previous, (await store.ReadAsync(p, first.JobId, default))!.ETag),
            RecordWrite.Create(retry), RecordWrite.Create(old), RecordWrite.Create(current),
            RecordWrite.Create(execution), RecordWrite.Create(gate)], default);
        var next = first with { JobId = retry.Text("id") };
        if (scenario == "different-source") next = next with { Evidence = [new("other", "doc-test-v1", 1)] };
        Task<AiResultReceipts.Handle> Begin() => receipts.BeginAsync(next, actor,
            scenario == "different-request" ? "changed" : "same", "new-run", default);
        if (allowed) Assert.Equal("new-run", (await Begin()).Row.Value.Text("runId"));
        Assert.Equal("AI_RESULT_REVIEW_REQUIRED", (await Assert.ThrowsAsync<DomainException>(Begin)).Code);
    }
}
