using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;

namespace Dse.Infrastructure;

// Internal, catalog-only receipts. Never add response bodies to public AiRun records.
// Pending receipts do not expire into a new spending allowance.
internal sealed class AiResultReceipts(IPrimaryRepository repository, TimeProvider clock, AiLedger? ledger = null)
{
    internal const string Kind="aiResultReceipt";
    internal const string Version="pipeline-result-v1";
    internal static readonly TimeSpan ReuseWindow=TimeSpan.FromHours(24);
    private const int MaximumResultBytes=128*1024;
    internal sealed record Handle(StoredRecord Row,JsonNode? Result,string? OriginRunId);
    private sealed record JobLineage(StoredRecord Root,string[] Ids,JsonObject Current,JsonObject Aggregate);
    private static DomainException Review()=>new(422,"AI_RESULT_REVIEW_REQUIRED");
    private static string Hash(string value)=>ConversationService.Hash(value);

    // A claimed delivery has one writer. Only cache the completed legacy audit
    // scan for that lease. Every stage still checks authority, job, source,
    // receipt and fingerprint, including after a worker restart or takeover.
    private static readonly AsyncLocal<Delivery?> ActiveDelivery = new();
    private sealed class Delivery(IPrimaryRepository repository, QueueNotice notice, string owner) : IDisposable
    {
        private readonly Delivery? previous = ActiveDelivery.Value;
        public string[]? AuditedLineage { get; set; }
        public string[]? WorkbookLineage { get; set; }
        public bool Matches(IPrimaryRepository current, AiContext context) => ReferenceEquals(repository, current) &&
            notice.TenantId == context.Actor.TenantId && notice.JobId == context.JobId;
        public void RequireLease(JsonObject job, DateTimeOffset now)
        {
            if (job.Text("leaseOwner") != owner || job["leaseUntil"]?.Deserialize<DateTimeOffset>() is not { } until || until <= now)
                throw new DomainException(409, "LEASE_LOST");
        }
        public void Dispose() => ActiveDelivery.Value = previous;
    }
    internal static IDisposable BeginDelivery(IPrimaryRepository repository, QueueNotice notice, string owner)
        => ActiveDelivery.Value = new Delivery(repository, notice, owner);

    private async IAsyncEnumerable<RecordPage> Pages(RecordPartition partition, string kind, string jobId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? cursor = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await repository.QueryAsync(partition, kind, "jobId", jobId, 100, cursor, ct);
            cursor = page.ContinuationToken;
            if (cursor is not null && !seen.Add(cursor)) throw Review();
            yield return page;
        } while (cursor is not null);
    }

    private async Task<JobLineage> RootJobAsync(AiContext context,ActorAccess actor,CancellationToken ct)
    {
        var p=RecordPartition.Catalog(context.Actor.TenantId);
        var job=await repository.ReadAsync(p,context.JobId,ct)??throw Review();
        if(context.SessionId is not null||context.ChatMembershipVersion is not null||
            job.Value.Text("kind")!="job"||job.Value.Text("jobType") is not ("enrichment" or "projection")||
            job.Value.Text("status")!="processing"||job.Value.Text("ownerId")!=context.Actor.PrincipalId)throw Review();
        AccessPolicy.RequireRead(actor,job.Value);
        var aggregate=await repository.ReadAsync(p,job.Value.Text("aggregateId"),ct);
        if(aggregate is null||aggregate.Value.Number("sourceVersion")!=job.Value.Number("aggregateVersion"))throw Review();
        // A profile correction deliberately clears activeVersion until its new projection
        // commits. Building that owned head is not permission to publish/use it in search.
        var usable=job.Value.Text("jobType")=="projection"
            ? aggregate.Value.Text("kind")=="person"&&aggregate.Value.Text("id")==actor.PersonId&&AccessPolicy.CanRead(actor,aggregate.Value)&&
                aggregate.Value.Text("publicationState")!="withdrawn"&&aggregate.Value.Number("accessVersion")>=1
            : aggregate.Value.Text("kind")=="document"&&AccessPolicy.CanUse(actor,aggregate.Value);
        if(!usable)throw Review();
        var first=job.Value;HashSet<string> seen=[context.JobId];
        while(job.Value.Text("supersedesJobId") is {Length:>0} prior)
        {
            if(seen.Count>=20||!seen.Add(prior))throw Review();
            job=await repository.ReadAsync(p,prior,ct)??throw Review();
            if(job.Value.Text("kind")!="job"||job.Value.Text("aggregateId")!=first.Text("aggregateId")||
                job.Value.Number("aggregateVersion")!=first.Number("aggregateVersion")||job.Value.Text("jobType")!=first.Text("jobType")||
                job.Value.Text("ownerId")!=first.Text("ownerId"))throw Review();
            AccessPolicy.RequireRead(actor,job.Value);
        }
        return new(job,seen.ToArray(),first,aggregate.Value);
    }

    // A manual retry may replace a rejected response only after proving that
    // the immediately preceding request finished and its charge was settled.
    // A timeout, ambiguous write, automatic redelivery, or missing audit stays blocked.
    private async Task<bool> RejectedWorkbookResponseAsync(AiContext context, JobLineage lineage, JsonObject receipt, string newRunId, CancellationToken ct)
    {
        var doc = lineage.Aggregate;
        var priorId = lineage.Current.Text("supersedesJobId");
        if (ledger is null || priorId == "" || lineage.Current.Text("jobType") != "enrichment" || context.Evidence.Length == 0 ||
            context.PromptVersion != WorkbookRules.BatchVersion && context.WorkbookSectionKind is not ("context" or "project") ||
            doc.Text("enrichmentJobId") != context.JobId || doc.Text("generationParentId") != "" || SyntheticTestAccess.IsTest(doc) ||
            doc["workbookCapture"] is not JsonObject capture || capture.Number("spanCount") <= WorkbookRules.MaxEvidence ||
            receipt.Text("state") != "pending" || receipt.Text("stage") != context.PipelineStage ||
            receipt.Text("jobId") != lineage.Root.Value.Text("id") || receipt.Text("runId") == "" ||
            receipt["expiresAt"]?.Deserialize<DateTimeOffset>() is not { } expiry || expiry <= clock.GetUtcNow()) return false;

        var partition = RecordPartition.Catalog(context.Actor.TenantId);
        var prior = (await repository.ReadAsync(partition, priorId, ct))?.Value;
        var runId = receipt.Text("runId");
        var run = (await repository.ReadAsync(partition, runId, ct))?.Value;
        var current = (await repository.ReadAsync(partition, newRunId, ct))?.Value;
        if (prior?.Text("status") != "needs_review" || prior.Text("lastErrorCode") != "AI_SCHEMAMISMATCH" ||
            run?.Text("kind") != "aiRun" || run.Text("jobId") != priorId || run.Text("ownerId") != context.Actor.PrincipalId ||
            run.Text("status") != "failed" || run.Text("errorCode") != "AI_SCHEMAMISMATCH" ||
            run.Text("operation") is not ("structureWorkbook" or "decide" or "extractSkills") ||
            current?.Text("jobId") != context.JobId || current.Text("operation") != run.Text("operation") ||
            run["trace"] is not JsonObject trace || trace.Text("durableResultVersion") != Version ||
            current["trace"] is not JsonObject input || input.Text("inputHash") == "" || input.Text("inputHash") != trace.Text("inputHash") ||
            trace.Number("retryCount") != 0 || trace["inputTokens"]?.Deserialize<long>() is not > 0 ||
            trace.Text("promptVersion") != context.PromptVersion || trace.Number("attemptCount") != 1 ||
            trace["usageEstimated"]?.GetValue<bool>() != false || trace["outputTokens"]?.Deserialize<long>() is not > 0 ||
            trace.Strings("providerRequestIds") is not [{ Length: > 0 }] ||
            !trace.Strings("evidenceIds").SequenceEqual(context.Evidence.Select(e => e.Id).Order(StringComparer.Ordinal)) ||
            await repository.ReadAsync(partition, receipt.Text("id") + "-body", ct) is not null) return false;

        return await ledger.HasSettledAttemptAsync(context.Actor.TenantId, runId, trace, ct);
    }

    private async Task RequireCompatibleWorkbookAsync(RecordPartition partition, JobLineage lineage, CancellationToken ct)
    {
        // Batch boundaries and stage IDs change across prompt versions. A missing
        // v3 receipt does not prove that the same cells were never sent under v2.
        var prefix = $"structure-workbook:{WorkbookRules.BatchVersion}:";
        bool Incompatible(StoredRecord receipt)
        {
            var stage = receipt.Value.Text("stage");
            return (stage == "structure-workbook" || stage.StartsWith("structure-workbook:", StringComparison.Ordinal)) &&
                !stage.StartsWith(prefix, StringComparison.Ordinal) && receipt.Value.Text("state") != "not_dispatched";
        }
        foreach (var jobId in lineage.Ids)
            await foreach (var page in Pages(partition, Kind, jobId, ct))
                if (page.Items.Any(Incompatible)) throw Review();
    }

    internal async Task<Handle> BeginAsync(AiContext context,ActorAccess actor,string fingerprint,string runId,CancellationToken ct)
    {
        if(context.PipelineStage is not {Length:>0 and <=128})throw Review();
        var lineage=await RootJobAsync(context,actor,ct);var root=lineage.Root;var p=RecordPartition.Catalog(actor.TenantId);
        var delivery = ActiveDelivery.Value;
        if (delivery?.Matches(repository, context) != true) delivery = null;
        delivery?.RequireLease(lineage.Current, clock.GetUtcNow());
        if (context.PromptVersion == WorkbookRules.BatchVersion && delivery?.WorkbookLineage?.SequenceEqual(lineage.Ids) != true)
        {
            await RequireCompatibleWorkbookAsync(p, lineage, ct);
            if (delivery is not null) delivery.WorkbookLineage = lineage.Ids;
        }
        var id="ai-result-"+Hash(root.Value.Text("id")+":"+context.PipelineStage);
        var saved=await repository.ReadAsync(p,id,ct);
        if(saved is not null)
        {
            if(saved.Value.Text("kind")!=Kind||saved.Value.Text("ownerId")!=actor.PrincipalId||
                saved.Value.Text("fingerprint")!=fingerprint)throw Review();
            if(saved.Value.Text("state")=="succeeded")
            {
                if(saved.Value["expiresAt"]!.Deserialize<DateTimeOffset>()<=clock.GetUtcNow())
                {await RedactAsync(saved,"expired",ct);throw Review();}
                var body=await repository.ReadAsync(p,id+"-body",ct)??throw Review();
                if(body.Value.Text("kind")!="aiResultPayload"||body.Value.Text("ownerId")!=actor.PrincipalId||body.Value.Text("fingerprint")!=fingerprint)throw Review();
                var result=body.Value["aiResult"]??throw Review();
                if(Hash(RecordJson.Canonical(result))!=saved.Value.Text("resultHash"))throw Review();
                return new(saved,result.DeepClone(),saved.Value.Text("runId"));
            }
            if(saved.Value.Text("state")!="not_dispatched" &&
                !await RejectedWorkbookResponseAsync(context,lineage,saved.Value,runId,ct))throw Review();
        }
        else if (delivery?.AuditedLineage?.SequenceEqual(lineage.Ids) != true)
        {
            // Legacy attempts have no response receipt. Never silently replay a stage whose
            // older audit already records a send but cannot recover its validated response.
            foreach(var jobId in lineage.Ids)
                await foreach (var old in Pages(p, "aiRun", jobId, ct))
                    if(old.Items.Any(r=>r.Value["trace"] is JsonObject trace&&trace.Number("attemptCount")>0&&trace.Text("durableResultVersion")!=Version))throw Review();
            if (delivery is not null) delivery.AuditedLineage = lineage.Ids;
        }
        var value=RecordJson.New(Kind,id,actor.TenantId,actor.PrincipalId,["system"],clock.GetUtcNow());
        value["jobId"]=root.Value.Text("id");value["stage"]=context.PipelineStage;value["fingerprint"]=fingerprint;
        value["runId"]=runId;value["state"]="pending";value["expiresAt"]=clock.GetUtcNow()+ReuseWindow;
        try {await repository.CommitAsync(p,[new(value,saved?.ETag)],ct);}
        catch(Exception error){if(error is not (StoreConflictException or DomainException{Status:<500}))AccessFence.MarkUncertainResult();throw;}
        var committed=await repository.ReadAsync(p,id,ct)??throw Review();
        return new(committed,null,null);
    }

    internal async Task CompleteAsync<T>(Handle handle,T result,string originRunId,CancellationToken ct)
    {
        var node=JsonSerializer.SerializeToNode(result,AiCodecs.Json)??throw Review();
        if(Encoding.UTF8.GetByteCount(node.ToJsonString())>MaximumResultBytes)throw Review();
        var value=handle.Row.Value.Copy();value["state"]="succeeded";value["runId"]=originRunId;
        value["resultHash"]=Hash(RecordJson.Canonical(node));value["updatedAt"]=clock.GetUtcNow();
        var body=RecordJson.New("aiResultPayload",value.Text("id")+"-body",value.Text("tenantId"),value.Text("ownerId"),["system"],clock.GetUtcNow());
        body["aiResult"]=node;body["fingerprint"]=value["fingerprint"]!.DeepClone();body["expiresAt"]=value["expiresAt"]!.DeepClone();
        body["ttl"]=Math.Max(1,(int)(value["expiresAt"]!.Deserialize<DateTimeOffset>()-clock.GetUtcNow()).TotalSeconds);
        try {await repository.CommitAsync(RecordPartition.Catalog(value.Text("tenantId")),[RecordWrite.Replace(value,handle.Row.ETag),RecordWrite.Create(body)],ct);}
        catch(Exception error){if(error is not (StoreConflictException or DomainException{Status:<500}))AccessFence.MarkUncertainResult();throw;}
    }
    internal Task NotDispatchedAsync(Handle handle,CancellationToken ct)=>RedactAsync(handle.Row,"not_dispatched",ct);
    private async Task PrepareRedactionAsync(StoredRecord row,string state,List<RecordWrite> writes,CancellationToken ct)
    {
        var value=row.Value.Copy();value.Remove("result");value.Remove("resultHash");value["state"]=state;value["updatedAt"]=clock.GetUtcNow();
        var p=RecordPartition.Catalog(value.Text("tenantId"));var body=await repository.ReadAsync(p,value.Text("id")+"-body",ct);
        writes.Add(RecordWrite.Replace(value,row.ETag));
        if(body is not null){body.Value.Remove("aiResult");body.Value["ttl"]=1;writes.Add(RecordWrite.Replace(body.Value,body.ETag));}
    }
    private async Task RedactAsync(StoredRecord row,string state,CancellationToken ct)
    {
        var p=RecordPartition.Catalog(row.Value.Text("tenantId"));
        List<RecordWrite> writes=[];
        await PrepareRedactionAsync(row,state,writes,ct);
        try {await repository.CommitAsync(p,writes,ct);}
        catch(Exception error){if(error is not (StoreConflictException or DomainException{Status:<500}))AccessFence.MarkUncertainResult();throw;}
    }

    internal async Task ForgetCompletedAsync(string tenant,string jobId,CancellationToken ct,Action? progress=null)
    {
        var p=RecordPartition.Catalog(tenant);var job=await repository.ReadAsync(p,jobId,ct);
        if(job?.Value.Text("status")!="ready"||job.Value.Text("jobType") is not ("enrichment" or "projection"))return;
        var chain=job.Value;HashSet<string> seen=[];
        while(true)
        {
            var id=chain.Text("id");if(seen.Count>=20||!seen.Add(id))throw Review();
            await foreach (var page in Pages(p, Kind, id, ct))
            {
                // Each receipt and its body must change together. The terminal job
                // is already durable, so cleanup cannot authorize another send.
                foreach (var batch in page.Items.Where(r => r.Value.Text("state") == "succeeded").Chunk(50))
                {
                    List<RecordWrite> writes = [];
                    foreach (var receipt in batch)
                        await PrepareRedactionAsync(receipt, "completed", writes, ct);
                    await repository.CommitAsync(p, writes, ct);
                    progress?.Invoke();
                }
            }
            if(chain.Text("supersedesJobId") is not {Length:>0} parent)break;
            var prior=await repository.ReadAsync(p,parent,ct)??throw Review();
            if(prior.Value.Text("kind")!="job"||prior.Value.Text("ownerId")!=job.Value.Text("ownerId")||
                prior.Value.Text("aggregateId")!=job.Value.Text("aggregateId")||prior.Value.Number("aggregateVersion")!=job.Value.Number("aggregateVersion")||prior.Value.Text("jobType")!=job.Value.Text("jobType"))throw Review();
            chain=prior.Value;
        }
    }
}
