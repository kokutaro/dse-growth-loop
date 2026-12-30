using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Dse.Tests;

public sealed class LocalCancelledMatchTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("dse-cancelled-match-");
    private const string RunId = "ai-run-0123456789abcdef0123456789abcdef";
    private const string GateId = "system-ai-gate";
    private static readonly string Id = "ai-exec-" + ConversationService.Hash(RunId);
    private static readonly RecordPartition Partition = RecordPartition.Catalog("demo");
    private string Records => Path.Combine(root.FullName, "records.json");
    private string Backup => Path.Combine(root.FullName, $"before-abandon-{RunId}.json");
    private LocalRecordStore Store => new(new LocalIngestionFiles(root.FullName));
    public void Dispose() => root.Delete(true);

    private async Task<IConfiguration> Setup(string change = "")
    {
        var gate = RecordJson.New("aiUsageGate", GateId, "demo", "system", ["system"], DateTimeOffset.UnixEpoch);
        gate["active"] = RecordJson.Array(change == "other" ? ["other"] : change == "multiple" ? [Id, "other"] : [Id]);
        gate["blocked"] = change == "blocked";
        var attempt = RecordJson.New(change == "reservation" ? "aiReservation" : "aiExecution", Id,
            "demo", "system", ["system"], DateTimeOffset.UnixEpoch);
        attempt["runId"] = RunId;
        attempt["accountingMode"] = "Disabled";
        attempt["state"] = change == "settled" ? "completed" : "pending";
        var run = RecordJson.New("aiRun", RunId, "demo", "dummy", ["demo"], DateTimeOffset.UnixEpoch);
        run["operation"] = change == "ingestion" ? "extractSkills" : "matchInvitation";
        run["container"] = "catalog";
        run["status"] = change == "running" ? "not_evaluated" : "failed";
        run["errorCode"] = change == "timeout" ? "AI_TIMEOUT" : "AI_CANCELLED";
        run["trace"] = new JsonObject
        {
            ["accountingMode"] = change == "ledger" ? "Ledger" : "Disabled",
            ["attemptCount"] = change == "notSent" ? 0 : 1, ["retryCount"] = 0,
            ["usageEstimated"] = change != "actual",
            ["providerRequestIds"] = change == "receipt" ? new JsonArray("req_demo") : new JsonArray()
        };
        if (change == "missingRetryCount") run["trace"]!.AsObject().Remove("retryCount");
        var fence = RecordJson.New("accessFence", "system-access-fence", "demo", "system", ["system"], DateTimeOffset.UnixEpoch);
        if (change == "owner") fence["holder"] = "active-owner";
        var writes = new List<RecordWrite> { RecordWrite.Create(gate), RecordWrite.Create(attempt), RecordWrite.Create(run) };
        if (change != "missingFence") writes.Add(RecordWrite.Create(fence));
        if (change is "aiReservation" or "aiExecution")
        {
            var other = RecordJson.New(change, "pending-other", "demo", "system", ["system"], DateTimeOffset.UnixEpoch);
            other["state"] = "pending";
            writes.Add(RecordWrite.Create(other));
        }
        await Store.CommitAsync(Partition, writes, default);
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "queue.json"), change == "queued" ? "[{}]" : "[]");
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DOTNET_ENVIRONMENT"] = "Development", ["Data:Mode"] = "Demo", ["Data:LocalPath"] = root.FullName,
            ["AiUsage:AccountingMode"] = "Disabled", ["AiUsage:LiveOptIn"] = "false", ["AiUsage:Stopped"] = "true",
            ["Ingestion:RunWorker"] = "false", ["Recovery:ProcessesStopped"] = "true",
            ["Recovery:ApiStopped"] = "true", ["Recovery:WorkerStopped"] = "true",
            ["Recovery:AcceptUnknownCharge"] = "true", ["Recovery:ApprovalReference"] = "dummy-approval",
            ["Recovery:RunId"] = RunId, ["Recovery:SnapshotSha256"] = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(Records)))
        }).Build();
    }

    [Fact]
    public async Task Offline_abandonment_keeps_the_failed_attempt_and_an_exact_backup_without_claiming_settlement()
    {
        var config = await Setup();
        var previous = await File.ReadAllBytesAsync(Records);
        var before = await Store.ReadAsync(Partition, RunId, default);
        await LocalRecordStore.AbandonCancelledMatchAsync(config, default);
        Assert.Equal(previous, await File.ReadAllBytesAsync(Backup));
        var updated = (await Store.ReadAsync(Partition, Id, default))!.Value;
        Assert.Equal("uncertain", updated.Text("state"));
        Assert.Equal("unknown", updated.Text("providerOutcome"));
        Assert.Equal("localMatchAbandoned", updated.Text("resolution"));
        Assert.Equal("dummy-approval", updated.Text("abandonmentReference"));
        Assert.Null(updated["stopEvidenceReference"]);
        Assert.Empty((await Store.ReadAsync(Partition, GateId, default))!.Value.Strings("active"));
        Assert.Equal(before!.ETag, (await Store.ReadAsync(Partition, RunId, default))!.ETag);
        var once = await File.ReadAllBytesAsync(Records);
        await Assert.ThrowsAsync<DomainException>(() => LocalRecordStore.AbandonCancelledMatchAsync(config, default));
        Assert.Equal(once, await File.ReadAllBytesAsync(Records));
    }

    [Theory]
    [InlineData("DOTNET_ENVIRONMENT", "Production")]
    [InlineData("Data:Mode", "Azure")]
    [InlineData("AiUsage:AccountingMode", "Ledger")]
    [InlineData("AiUsage:LiveOptIn", "true")]
    [InlineData("AiUsage:Stopped", "false")]
    [InlineData("Ingestion:RunWorker", "true")]
    [InlineData("Recovery:ProcessesStopped", "false")]
    [InlineData("Recovery:ApiStopped", "false")]
    [InlineData("Recovery:WorkerStopped", "false")]
    [InlineData("Recovery:ApprovalReference", "")]
    [InlineData("Recovery:AcceptUnknownCharge", "false")]
    [InlineData("Recovery:SnapshotSha256", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("Recovery:RunId", "ai-run-1123456789abcdef0123456789abcdef")]
    public async Task No_changes_without_explicit_local_scope_and_matching_snapshot(string setting, string value)
    {
        var config = await Setup();
        config[setting] = value;
        await AssertRefused(config);
    }

    [Theory]
    [InlineData("ingestion")]
    [InlineData("timeout")]
    [InlineData("running")]
    [InlineData("ledger")]
    [InlineData("other")]
    [InlineData("multiple")]
    [InlineData("owner")]
    [InlineData("missingFence")]
    [InlineData("missingRetryCount")]
    [InlineData("aiExecution")]
    [InlineData("aiReservation")]
    [InlineData("queued")]
    [InlineData("blocked")]
    [InlineData("settled")]
    [InlineData("actual")]
    [InlineData("receipt")]
    [InlineData("reservation")]
    [InlineData("notSent")]
    public async Task No_changes_to_other_or_in_flight_work(string change) => await AssertRefused(await Setup(change));

    private async Task AssertRefused(IConfiguration config)
    {
        var before = await File.ReadAllBytesAsync(Records);
        await Assert.ThrowsAsync<DomainException>(() => LocalRecordStore.AbandonCancelledMatchAsync(config, default));
        Assert.Equal(before, await File.ReadAllBytesAsync(Records));
        Assert.False(File.Exists(Backup));
    }
}
