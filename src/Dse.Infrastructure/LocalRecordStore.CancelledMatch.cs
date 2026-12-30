using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Microsoft.Extensions.Configuration;

namespace Dse.Infrastructure;

public sealed partial class LocalRecordStore
{
    // A local operator can abandon a lost interactive search and request a NEW search separately.
    // This cannot establish provider quiescence, settle a charge, reuse a result or retry an AI run.
    // The normal recovery command (including the provider evidence check) is deliberately separate.
    public static async Task AbandonCancelledMatchAsync(IConfiguration config, CancellationToken ct)
    {
        var directory = config["Data:LocalPath"] ?? "";
        var runId = config["Recovery:RunId"] ?? "";
        var approval = config["Recovery:ApprovalReference"] ?? "";
        var expected = config["Recovery:SnapshotSha256"] ?? "";
        if (config["DOTNET_ENVIRONMENT"] != "Development" || config["Data:Mode"] != "Demo" ||
            config["AiUsage:AccountingMode"] != "Disabled" || config["AiUsage:Stopped"] != "true" ||
            config["AiUsage:LiveOptIn"] != "false" || config["Ingestion:RunWorker"] != "false" ||
            config["Recovery:ProcessesStopped"] != "true" || config["Recovery:ApiStopped"] != "true" ||
            config["Recovery:WorkerStopped"] != "true" || config["Recovery:AcceptUnknownCharge"] != "true" ||
            !RecordJson.IsId(approval) || expected.Length != 64 ||
            !runId.StartsWith("ai-run-", StringComparison.Ordinal) || !Guid.TryParseExact(runId[7..], "N", out _) ||
            !Path.IsPathFullyQualified(directory) || !Directory.Exists(directory) ||
            new DirectoryInfo(directory).LinkTarget is not null)
            throw new DomainException(409, "LOCAL_MATCH_CONFIRMATION_REQUIRED");

        var files = new LocalIngestionFiles(directory);
        var local = new LocalRecordStore(files);
        var partition = RecordPartition.Catalog("demo");
        var id = "ai-exec-" + ConversationService.Hash(runId);
        var queue = Path.Combine(files.Root, "queue.json");
        var backup = Path.Combine(files.Root, $"before-abandon-{runId}.json");
        if (new FileInfo(local.path).LinkTarget is not null || new FileInfo(queue).LinkTarget is not null ||
            new FileInfo(Path.Combine(files.Root, "store.lock")).LinkTarget is not null)
            throw new DomainException(409, "LOCAL_MATCH_PATH_INVALID");

        // Verify the selected generation and create the backup under the same exclusive file lock as the write.
        await local.Run(async store =>
        {
            var raw = await File.ReadAllBytesAsync(local.path, ct);
            if (Convert.ToHexStringLower(SHA256.HashData(raw)) != expected ||
                JsonSerializer.Deserialize<LocalQueueItem[]>(await File.ReadAllBytesAsync(queue, ct)) is not { Length: 0 })
                throw new DomainException(409, "LOCAL_MATCH_STORE_CHANGED");

            var gate = await store.ReadAsync(partition, "system-ai-gate", ct);
            var row = await store.ReadAsync(partition, id, ct);
            var run = await store.ReadAsync(partition, runId, ct);
            var fence = await store.ReadAsync(partition, "system-access-fence", ct);
            // An inconsistent gate must not hide a second pending execution or accounting reservation.
            var hasOtherPending = store.Snapshot().Records
                .Where(entry => entry.Partition == partition)
                .Select(entry => entry.Record.Value)
                .Any(value => value.Text("kind") is "aiExecution" or "aiReservation" &&
                    value.Text("state") == "pending" && value.Text("id") != id);
            if (hasOtherPending || fence?.Value.Text("kind") != "accessFence" ||
                fence.Value.Text("ownerId") != "system" || fence.Value["holder"] is not null ||
                gate?.Value.Text("kind") != "aiUsageGate" || gate.Value.Text("ownerId") != "system" ||
                gate.Value["blocked"]?.GetValue<bool>() == true || !gate.Value.Strings("active").SequenceEqual([id]) ||
                row?.Value.Text("kind") != "aiExecution" || row.Value.Text("ownerId") != "system" ||
                row.Value.Text("runId") != runId || row.Value.Text("accountingMode") != "Disabled" ||
                row.Value.Text("state") != "pending" || run?.Value.Text("kind") != "aiRun" ||
                run.Value.Text("operation") != "matchInvitation" || run.Value.Text("status") != "failed" ||
                run.Value.Text("errorCode") != "AI_CANCELLED" || run.Value["trace"] is not JsonObject trace ||
                trace.Text("accountingMode") != "Disabled" || trace.Number("attemptCount") != 1 ||
                trace["retryCount"]?.GetValue<int>() != 0 || trace["usageEstimated"]?.GetValue<bool>() != true ||
                trace["providerRequestIds"] is not JsonArray { Count: 0 })
                throw new DomainException(409, "LOCAL_MATCH_NOT_ABANDONABLE");

            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var file = new FileStream(backup, options))
            {
                await file.WriteAsync(raw, ct);
                file.Flush(flushToDisk: true);
            }

            row.Value["state"] = "uncertain";
            row.Value["resolution"] = "localMatchAbandoned";
            row.Value["providerOutcome"] = "unknown";
            row.Value["abandonedAt"] = DateTimeOffset.UtcNow;
            row.Value["abandonmentReference"] = approval;
            row.Value["snapshotSha256"] = expected;
            gate.Value["active"] = new JsonArray();
            await store.CommitAsync(partition, [RecordWrite.Replace(row.Value, row.ETag),
                RecordWrite.Replace(gate.Value, gate.ETag)], ct);
            return true;
        }, true, ct);
    }
}
