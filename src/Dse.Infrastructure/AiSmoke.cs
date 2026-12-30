using Dse.Domain;
using Microsoft.Extensions.Configuration;

namespace Dse.Infrastructure;

public static class AiSmoke
{
    public static void Validate(IConfiguration config)
    {
        var limits = AiLimits.Read(config);
        var suite = config["AiSmoke:Suite"] ?? "basic";
        if (config["Data:Mode"] != "Azure" || config["Ai:Mode"] != "Live" || limits.Stopped || !limits.LiveOptIn ||
            (limits.AccountingEnabled && (!decimal.TryParse(config["APPROVED_MONTHLY_BUDGET_JPY"], out var approved) || approved <= 0)) ||
            config["AiSmoke:Approved"] != "true" || config["AiSmoke:DummyOnly"] != "true" ||
            string.IsNullOrWhiteSpace(config["AiSmoke:OperatorPersonId"]) || string.IsNullOrWhiteSpace(config["AiSmoke:ApprovalReference"]) ||
            suite is not ("basic" or "connections") || config["AiSmoke:Count"] != (suite == "connections" ? "3" : "2") ||
            limits.Attempts != 1 || limits.InputTokens > 8000 || limits.OutputTokens > 1000 ||
            config["AiSmoke:MaxInputTokens"] != limits.InputTokens.ToString() || config["AiSmoke:MaxOutputTokens"] != limits.OutputTokens.ToString())
            throw new InvalidOperationException("AI smoke requires Azure, explicit approval/operator/dummy-only/suite/count/token limits and MaxAttempts=1");
        _ = AiModel.Read(config, limits.OutputTokens);
        if (!OpenAiCredentials.IsConfigured(config["OPENAI_API_KEY"])) throw new InvalidOperationException("OpenAI key required");
    }

    public static async Task<bool> RunAsync(IConfiguration config, IdentityResolver identities, IPrimaryRepository repository,
        IDecisionProvider decisions, ITextStructurer structurer, IReranker reranker, IProjectionRepository projections, CancellationToken ct)
    {
        Validate(config);
        var tenant = config["Auth:TenantId"]!;
        _ = identities.Configuration;
        var actor = await new AuthorityProvider(repository,config).PersonAsync(tenant, config["AiSmoke:OperatorPersonId"]!,ct) ?? throw new DomainException(403, "FORBIDDEN");
        var connections = config["AiSmoke:Suite"] == "connections";
        SearchUnit? candidate = null;
        if (connections)
        {
            // Only the installed fixture is eligible; never seed or overwrite it from this command.
            var units = await projections.FindAsync(new([], [], ["引き継ぎ"]), actor.Search, ct);
            candidate = units.SingleOrDefault(x => x.Id == "demo-person-01-projection-1")
                ?? throw new DomainException(409, "SMOKE_FIXTURE_REQUIRED");
            var validated = await new SourceGuard(repository, config).RequireAsync(actor, candidate, ct);
            var fixture = DemoData.Create(tenant).Single(x => x.EntityId == "demo-person-01");
            if (validated.Unit.EntityId != fixture.EntityId || validated.Unit.SourceRefs.Length != fixture.SourceRefs.Length ||
                !validated.Unit.SourceRefs.SequenceEqual(fixture.SourceRefs)) throw new DomainException(409, "SMOKE_FIXTURE_REQUIRED");
            candidate = validated.Unit;
        }
        var id = "ai-smoke-" + Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var job = RecordJson.New("job", id, tenant, actor.PrincipalId, actor.ScopeIds, now);
        job["container"] = "catalog"; job["sessionId"] = null; job["jobType"] = "projection";
        job["aggregateId"] = actor.PersonId; job["aggregateVersion"] = 1; job["payloadVersion"] = "1.0";
        job["dedupKey"] = id; job["status"] = "processing"; job["attempt"] = 1; job["availableAt"] = now;
        job["leaseUntil"] = null; job["notificationState"] = "sent"; job["lastErrorCode"] = null; job["supersedesJobId"] = null; job["resultId"] = null;
        var audit = RecordJson.New("audit", id + "-approval", tenant, actor.PrincipalId, ["system"], now);
        audit["approvalReference"] = config["AiSmoke:ApprovalReference"]; audit["operatorPersonId"] = actor.PersonId;
        audit["count"] = connections ? 3 : 2; audit["suite"] = connections ? "connections" : "basic";
        audit["maxInputTokens"] = AiLimits.Read(config).InputTokens; audit["maxOutputTokens"] = AiLimits.Read(config).OutputTokens;
        await repository.CommitAsync(RecordPartition.Catalog(tenant), [RecordWrite.Create(job), RecordWrite.Create(audit)], ct);
        var context = new AiContext(actor, id, "smoke-v1", "taxonomy-v1", 1, [], []);
        var classification = await decisions.DecideAsync(context, "A fictional customer requests a dummy invoice.",
            [new("department", "Select the department.", new Dictionary<string, string> { ["billing"] = "Invoice", ["technical"] = "Technical support" })],
            connections ? [new("invoice_request", "Does this fictional customer request an invoice?", true)] : [], ct);
        var structure = await structurer.StructureAsync(context, "Fictional project: a dummy inventory report. Extract one fact; no evidence IDs are supplied.", ct);
        AiResult<Ranking>? ranking = connections
            ? await reranker.RerankAsync(context with { Candidates = [candidate!] }, "営業案件の引き継ぎを整理した架空の経験者", ct)
            : null;
        var ok = classification.Status == AiStatus.Succeeded && structure.Status == AiStatus.Succeeded;
        if (connections) ok &= ranking!.Status == AiStatus.Succeeded;
        var stored = (await repository.ReadAsync(RecordPartition.Catalog(tenant), id, ct))!;
        job["status"] = ok ? "ready" : "failed"; job["resultId"] = ranking?.RunId ?? structure.RunId; job["lastErrorCode"] = ok ? null : "AI_FAILED";
        await repository.CommitAsync(RecordPartition.Catalog(tenant), [RecordWrite.Replace(job, stored.ETag)], ct);
        Console.WriteLine($"OpenAI classification {classification.Status} {classification.Failure} run={classification.RunId}; OpenAI structure {structure.Status} {structure.Failure} run={structure.RunId}");
        if (ranking is not null) Console.WriteLine($"OpenAI rerank {ranking.Status} {ranking.Failure} run={ranking.RunId}");
        foreach (var runId in new[] { classification.RunId, structure.RunId, ranking?.RunId }.Where(x => x is not null))
        {
            var row = await repository.ReadAsync(RecordPartition.Catalog(tenant), runId!, ct);
            if (row?.Value.Text("kind") != "aiRun") continue;
            Console.WriteLine(Measurement(row.Value).ToJsonString());
        }
        return ok;
    }

    public static System.Text.Json.Nodes.JsonObject Measurement(System.Text.Json.Nodes.JsonObject run)
    {
        // Provider usage and ledger estimates are distinct. Never export prompts, identities or credentials.
        var result = new System.Text.Json.Nodes.JsonObject();
        foreach (var key in new[] { "id", "operation", "status", "errorCode" }) result[key] = run[key]?.DeepClone();
        var trace = run["trace"] as System.Text.Json.Nodes.JsonObject;
        foreach (var key in new[] { "modelId", "modelVersion", "region", "sku",
                     "inputTokens", "outputTokens", "usageEstimated", "attemptCount", "retryCount", "durationMs",
                     "estimatedCostJpy", "pricingVersion", "fxVersion" })
            result[key] = trace?[key]?.DeepClone();
        return result;
    }
}
