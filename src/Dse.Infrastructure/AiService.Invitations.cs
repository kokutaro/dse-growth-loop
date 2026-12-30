using System.Text.Json.Nodes;
using Dse.Domain;

namespace Dse.Infrastructure;

public sealed partial class AiService
{
    private sealed record InvitationDispatch(InvitationBatch Batch, Func<CancellationToken, Task> RequireCurrent);

    // This operation is independent of chat assistance and never has access to chat history.
    // The workspace has already checked the author, the room, the profile and every source.
    internal async Task<AiResult<InvitationDecision[]>> MatchInvitationAsync(ActorAccess actor, string jobId,
        string challengeEtag, InvitationBatch batch, Func<CancellationToken, Task> requireCurrent, CancellationToken ct)
    {
        if (config["Ai:Mode"] != "Live" || !actor.HasRole("member") ||
            actor.TenantId != (config["Auth:TenantId"] is { Length: > 0 } tenant ? tenant : config["Data:Mode"] == "Demo" ? "demo" : null) ||
            batch.Projects.Length == 0 || batch.Projects.Any(p => p.Unit.SyntheticTest || p.Unit.EntityType != "person" ||
                p.Unit.EntityId == actor.PersonId || p.Unit.TenantId != actor.TenantId || p.Facts.Length == 0))
            throw new DomainException(403, "FORBIDDEN");

        var started = clock.GetTimestamp();
        var context = new AiContext(actor, jobId, InvitationBatch.PromptVersion, Retriever.TaxonomyVersion, 1, [], []);
        var input = batch.Input();
        var snapshots = batch.Projects.SelectMany(p => p.Snapshots).Distinct().ToList();
        var evidence = batch.Projects.SelectMany(p => p.Facts).Select(f => f.EvidenceId).ToHashSet();
        // Bind cache entries to the ordered local mapping as well as the actual wire input.
        // Identifiers and timestamps in this fingerprint never enter the request body.
        var material = new JsonObject
        {
            ["operation"] = InvitationBatch.Operation, ["prompt"] = context.PromptVersion,
            ["challengeEtag"] = challengeEtag, ["input"] = input.DeepClone(), ["snapshots"] = AiCodecs.Node(snapshots),
            ["bindings"] = AiCodecs.Node(batch.Projects.Select(p => new
            {
                p.Unit.Id, p.ExperienceEtag, p.AuthorityToken, p.AccessEpoch, evidence = p.Facts.Select(f => f.EvidenceId)
            }))
        };
        var prepared = new PreparedAiInput(actor, [], snapshots, [], [], [], evidence, input, null, false, [],
            material, Hash(RecordJson.Canonical(material)), clock.GetElapsedTime(started).TotalMilliseconds);
        using var diagnostics = PipelineDiagnostics.BeginIfMissing(jobId, clock, logger);
        var runId = "ai-run-" + Guid.NewGuid().ToString("N");
        using var stage = PipelineDiagnostics.Measure("ai_operation", InvitationBatch.Operation, runId);
        var result = await ExecutePreparedAsync(context, InvitationBatch.Operation, [], [],
            (body, model, _, _) => batch.Parse(AiCodecs.OpenAiContent(body, model)), prepared, runId, ct, new(batch, requireCurrent));
        if (result.Status != AiStatus.Succeeded) stage.Failed();
        return result;
    }

    // Initiate dispatch under the tenant fence, but await the network response after release.
    // Recheck every retry. Final consumption (including cache hits) has its own fresh checks.
    private Task<Task<AiWireResponse>> StartInvitationRequestAsync(ActorAccess actor, InvitationDispatch invitation,
        Func<Task<AiWireResponse>> send, CancellationToken ct) =>
        fence.BeforeEffectsAsync(actor.TenantId, async token =>
        {
            await invitation.RequireCurrent(token);
            if (ct.IsCancellationRequested) return Task.FromCanceled<AiWireResponse>(ct);
            return send();
        }, CancellationToken.None);
}
