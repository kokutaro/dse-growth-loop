using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;

public static class RecordEndpoints
{
    public static ActorAccess Actor(HttpContext context) => (ActorAccess)context.Items[typeof(ActorAccess)]!;
    public static void MapRecords(this RouteGroupBuilder api, bool demo = false)
    {
        api.MapGet("/people/{id}", (string id, HttpContext context, AccessFence fence, CancellationToken ct) =>
            new ReadOnlyFencedResult(fence, Actor(context).TenantId, async (repository, token) =>
            {
                var record = await Read(repository, Actor(context), "person", id, token, !demo);
                context.Response.Headers.ETag = record.ETag;
                return Results.Ok(record.Value);
            }, ct));
        api.MapPatch("/people/{id}", async (string id, ProfileUpdate input, HttpContext context, ProfileService profiles, JobNotifications notifications, CancellationToken ct) =>
        {
            var result = await profiles.UpdateAsync(Actor(context), id, context.Request.Headers["Idempotency-Key"].ToString(),
                context.Request.Headers.IfMatch.ToString(), input, ct);
            if (result.Body?["projectionJobId"]?.GetValue<string>() is { Length: > 0 } jobId)
                await notifications.TrySendAsync(Actor(context).TenantId, jobId, ct);
            context.Response.Headers.ETag = result.ETag;
            return Results.Json(result.Body, statusCode: result.Status);
        });
        api.MapGet("/people/{id}/experiences", (string id, int? pageSize, string? continuationToken, HttpContext context,
            AccessFence fence, PageTokens cursors, CancellationToken ct) =>
            new ReadOnlyFencedResult(fence, Actor(context).TenantId, async (repository, token) =>
            {
                var actor = Actor(context);
                var person = await Read(repository, actor, "person", id, token, !demo);
                var synthetic = SyntheticTestAccess.IsTest(person.Value);
                if (synthetic) await SyntheticTestAccess.RequireAsync(repository, actor, id, token);
                else AccessPolicy.RequireSelf(actor, person.Value);
                // Regular document revisions retain historical rows. Only the current
                // profile's experience IDs are editable or eligible for confirmation.
                var currentIds = synthetic ? null : person.Value.Strings("experienceIds").ToHashSet(StringComparer.Ordinal);
                var filter = $"experience:{id}:id:{pageSize ?? 20}";
                var page = await repository.QueryAsync(RecordPartition.Catalog(actor.TenantId), "experience", "personId", id,
                    pageSize ?? 20, cursors.Decode(actor, filter, continuationToken), token);
                var items = page.Items.Where(x => AccessPolicy.CanRead(actor, x.Value) &&
                    x.Value.Text("generationSupersededBy") == "" && (currentIds is null || currentIds.Contains(x.Value.Text("id"))));
                return Results.Ok(new { items = items.Select(x => x.Value),
                    continuationToken = cursors.Encode(actor, filter, page.ContinuationToken) });
            }, ct));
        api.MapGet("/documents/{id}", (string id, HttpContext context, AccessFence fence, CancellationToken ct) =>
            new ReadOnlyFencedResult(fence, Actor(context).TenantId, async (repository, token) =>
            {
                var record = await Read(repository, Actor(context), "document", id, token, !demo);
                context.Response.Headers.ETag = record.ETag;
                return Results.Ok(record.Value);
            }, ct));
        api.MapGet("/documents/{id}/evidence", (string id, int? pageSize, string? continuationToken, HttpContext context,
            IConfiguration config, AccessFence fence, PageTokens cursors, CancellationToken ct) =>
            new ReadOnlyFencedResult(fence, Actor(context).TenantId, async (repository, token) =>
            {
                var actor = Actor(context);
                var document = (await Read(repository, actor, "document", id, token, !demo)).Value;
                if (!AccessPolicy.CanUse(actor, document)) throw new DomainException(409, "SOURCE_REVOKED");
                var filter = $"evidence:{id}:{document.Number("activeVersion")}:id:{pageSize ?? 20}";
                var page = await repository.QueryAsync(RecordPartition.Catalog(actor.TenantId), "evidenceSpan", "documentId", id,
                    pageSize ?? 20, cursors.Decode(actor, filter, continuationToken), token);
                var guard = new SourceGuard(repository, config);
                List<JsonObject> items = [];
                foreach (var row in page.Items)
                {
                    var evidence = await guard.EvidenceAsync(actor, new(row.Value.Text("id"), row.Value.Text("documentVersionId"), row.Value.Number("sourceVersion")), token);
                    if (evidence is not null) items.Add(evidence.Value.Span);
                }
                return Results.Ok(new { items, continuationToken = cursors.Encode(actor, filter, page.ContinuationToken) });
            }, ct));
        api.MapGet("/documents/{id}/pipeline", (string id, HttpContext context, AccessFence fence, CancellationToken ct) =>
            new ReadOnlyFencedResult(fence, Actor(context).TenantId, async (repository, token) =>
            {
                var actor = Actor(context);
                var doc = await Read(repository, actor, "document", id, token, !demo);
                if (doc.Value.Text("ownerId") != actor.PrincipalId && !actor.HasRole("operator")) throw new DomainException(403, "FORBIDDEN");
                var partition = RecordPartition.Catalog(actor.TenantId);
                var jobId = doc.Value.Text("enrichmentJobId");
                var job = jobId.Length == 0 ? null : await repository.ReadAsync(partition, jobId, token);
                var runs = job is null ? null : await repository.QueryAsync(partition, "aiRun", "jobId", jobId, 100, null, token);
                return Results.Ok(new { runs = runs?.Items.Select(r => r.Value), moreRuns = runs?.ContinuationToken is not null,
                    extractionState = doc.Value.Text("extractionState"), aiState = doc.Value.Text("aiState"),
                    workbookCapture = await WorkbookProgressAsync(repository, partition, doc.Value, runs, token),
                    processingMode = doc.Value.Text("processingMode"), sourceVersion = doc.Value.Number("sourceVersion"),
                    generation = doc.Value.Text("generationParentId")=="" ? null : new JsonObject { ["id"]=doc.Value.Text("id"),["parentDocumentId"]=doc.Value.Text("generationParentId"),["state"]=doc.Value.Text("generationState"),["failure"]=doc.Value["generationFailure"]?.DeepClone(),["estimate"]=doc.Value["generationEstimate"]?.DeepClone() },
                    resultId = doc.Value.Text("profileResultId"), job = job?.Value });
            }, ct));
        api.MapGet("/jobs/{id}", (string id, string? sessionId, HttpContext context, AccessFence fence, CancellationToken ct) =>
            new ReadOnlyFencedResult(fence, Actor(context).TenantId, async (repository, token) =>
            {
                var actor = Actor(context);
                // Production employees use opaque workspace routes for shared activity.
                // Raw conversation jobs remain an operator-only diagnostic route.
                if (!demo && !actor.HasRole("operator") && sessionId is not null)
                    throw new DomainException(404, "NOT_FOUND");
                var partition = sessionId is null ? RecordPartition.Catalog(actor.TenantId) : RecordPartition.Conversation(actor.TenantId, sessionId);
                if (sessionId is not null) await context.RequestServices.GetRequiredService<ConversationService>().SessionAsync(actor, sessionId, token);
                var job = await repository.ReadAsync(partition, id, token);
                if (job is null || job.Value.Text("kind") != "job") throw new DomainException(404, "NOT_FOUND");
                if (SyntheticTestAccess.IsTest(job.Value)) actor = await new AuthorityProvider(repository).RequireAsync(actor, token);
                AccessPolicy.RequireRead(actor, job.Value);
                context.Response.Headers.ETag = job.ETag;
                // Operational metadata can identify its owner; production access is self/operator only.
                return Results.Ok(job.Value);
            }, ct));
    }
    private static async Task<JsonObject?> WorkbookProgressAsync(IPrimaryRepository repository, RecordPartition partition,
        JsonObject document, RecordPage? runs, CancellationToken ct)
    {
        if (document["workbookCapture"] is not JsonObject capture) return null;
        var complete = document.Text("aiState") == "complete";
        var processed = complete && document["workbookStructure"]?["sections"] is JsonArray sections
            ? sections.Sum(s => s!["evidenceIds"]!.AsArray().Count) : 0;
        var structured = processed;
        if (!complete && runs is not null)
        {
            // The diagnostic list exposes one page. Progress includes every page of
            // this job, counting a retried cell only once and excluding later stages.
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var page = runs;
            while (true)
            {
                foreach (var row in page.Items)
                    if (row.Value.Text("operation") == "structureWorkbook" && row.Value.Text("status") == "succeeded" &&
                        row.Value["trace"] is JsonObject trace)
                        ids.UnionWith(trace.Strings("evidenceIds"));
                if (page.ContinuationToken is not { } cursor) break;
                page = await repository.QueryAsync(partition, "aiRun", "jobId", document.Text("enrichmentJobId"), 100, cursor, ct);
            }
            structured = ids.Count;
        }
        return new JsonObject
        {
            ["version"] = capture["version"]?.DeepClone(), ["sheets"] = capture["sheets"]?.DeepClone(),
            ["cellCount"] = capture["cellCount"]?.DeepClone(), ["spanCount"] = capture["spanCount"]?.DeepClone(),
            ["maxEvidence"] = WorkbookRules.MaxEvidence, ["structuredEvidenceCount"] = structured,
            ["processedEvidenceCount"] = processed,
            ["batchCount"] = complete
                ? document["workbookStructureRunIds"]?.AsArray().Count ?? (document.Text("workbookStructureRunId") != "" ? 1 : 0) : 0,
            ["warnings"] = capture["warnings"]?.DeepClone()
        };
    }
    private static async Task<StoredRecord> Read(IPrimaryRepository repository, ActorAccess actor, string kind, string id, CancellationToken ct, bool selfOnly = false)
    {
        if (!RecordJson.IsId(id)) throw new ArgumentException("Invalid id");
        var value = await repository.ReadAsync(RecordPartition.Catalog(actor.TenantId), id, ct);
        if (value is null || value.Value.Text("kind") != kind) throw new DomainException(404, "NOT_FOUND");
        AccessPolicy.RequireRead(actor, value.Value);
        await SyntheticTestAccess.RequireLinkedAsync(repository,actor,value.Value,ct);
        if (selfOnly && !actor.HasRole("operator"))
        {
            if (kind == "person" && (value.Value.Text("ownerId") != actor.PrincipalId || value.Value.Text("id") != actor.PersonId)) throw new DomainException(404, "NOT_FOUND");
            else if (value.Value.Text("ownerId") != actor.PrincipalId) throw new DomainException(404, "NOT_FOUND");
        }
        return value;
    }
}
