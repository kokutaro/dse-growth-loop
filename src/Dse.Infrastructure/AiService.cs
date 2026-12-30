using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Dse.Infrastructure;

public sealed partial class AiService(IConfiguration config, IPrimaryRepository repository, SourceGuard guard,
    AccessFence fence, AiLedger ledger, IAiTransport transport, TimeProvider clock, ILogger<AiService>? logger = null) : IWorkbookStructurer, ITextStructurer, IConcreteSkillExtractor, IDecisionProvider, IReranker, ISummarizer, IKnowledgeDrafter, IDisposable
{
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 128 });
    private sealed record Cached(byte[] Value, string RunId);
    public void Dispose() => cache.Dispose();

    internal const string WorkbookInstruction = "Group every supplied source cell into project or non-project context, preserving all source IDs.";
    public Task<AiResult<WorkbookStructure>> StructureWorkbookAsync(AiContext context, CancellationToken ct) =>
        RunAsync(context, "structureWorkbook", WorkbookInstruction, [], [],
            (body, model, evidence, _) => context.PromptVersion == WorkbookRules.BatchVersion
                ? AiCodecs.WorkbookBatch(AiCodecs.OpenAiContent(body, model), evidence)
                : AiCodecs.Workbook(AiCodecs.OpenAiContent(body, model), evidence), ct);
    public Task<AiResult<KnowledgeSummary>> DraftAsync(AiContext context, CancellationToken ct) =>
        RunAsync(context, "knowledgeDraft", "", [], [], (body, model, evidence, _) => AiCodecs.Knowledge(AiCodecs.OpenAiContent(body, model), evidence), ct);
    public Task<AiResult<StructuredText>> StructureAsync(AiContext context, string text, CancellationToken ct) =>
        RunAsync(context, "structure", text, [], [], (body, model, evidence, _) => context.PromptVersion == ProfilePipeline.WordEvidencePromptVersion
            ? AiCodecs.WordEvidence(AiCodecs.OpenAiContent(body, model), evidence, text)
            : AiCodecs.Structure(AiCodecs.OpenAiContent(body, model), evidence), ct);
    public Task<AiResult<SpecificSkills>> ExtractSkillsAsync(AiContext context, string text, CancellationToken ct) =>
        RunAsync(context, "extractSkills", text, [], [], (body, model, evidence, _) => AiCodecs.Skills(AiCodecs.OpenAiContent(body, model), evidence, context.PromptVersion == WorkbookRules.CellSkillPrompt,
            context.PromptVersion is SpecificSkillRules.ContextPrompt or WorkbookRules.CellSkillPrompt), ct);
    public Task<AiResult<GroundedText>> SummarizeAsync(AiContext context, string text, CancellationToken ct) =>
        RunAsync(context, "summarize", text, [], [], (body, model, evidence, _) => AiCodecs.Summary(AiCodecs.OpenAiContent(body, model), evidence), ct);
    public Task<AiResult<Ranking>> RerankAsync(AiContext context, string query, CancellationToken ct) =>
        RunAsync(context, "rerank", query, [], [], (body, model, _, candidates) => AiCodecs.Rank(AiCodecs.OpenAiContent(body, model), candidates), ct);
    public Task<AiResult<Decisions>> DecideAsync(AiContext context, string text, ChoiceQuestion[] choices, NoulQuestion[] nouls, CancellationToken ct)
    {
        var ids = choices.Select(x => x.Id).Concat(nouls.Select(x => x.Id)).ToArray();
        if (ids.Length is < 1 or > 100 || ids.Any(x => !RecordJson.IsId(x)) || ids.Distinct().Count() != ids.Length ||
            choices.Any(x => string.IsNullOrWhiteSpace(x.Instructions) || x.Options.Count is < 2 or > 255 || x.Options.Any(p => !RecordJson.IsId(p.Key) || string.IsNullOrWhiteSpace(p.Value))) ||
            nouls.Any(x => string.IsNullOrWhiteSpace(x.Instructions))) throw new ArgumentException("Invalid AI questions");
        return RunAsync(context, "decide", text, choices, nouls, (body, model, _, _) => AiCodecs.Decisions(body, model, choices, nouls,
            SkillChoiceMatching.IsVersion(context.PromptVersion), workbookDomain: context.PromptVersion == WorkbookRules.DomainPrompt &&
                context.WorkbookSectionKind is not null), ct);
    }

    private Task<AiResult<T>> RunAsync<T>(AiContext context, string operation, string text, ChoiceQuestion[] choices, NoulQuestion[] nouls,
        Func<JsonObject, AiModel, HashSet<string>, JsonArray, T> parse, CancellationToken ct)
    {
        if (!RecordJson.IsId(context.JobId) || !RecordJson.IsId(context.Actor.TenantId) || !context.Actor.HasRole("member") ||
            context.Actor.TenantId != (!string.IsNullOrWhiteSpace(config["Auth:TenantId"]) ? config["Auth:TenantId"] : config["Data:Mode"] == "Demo" ? "demo" : null) ||
            context.DataVersion < 1 || context.TaxonomyVersion != "taxonomy-v1" || string.IsNullOrWhiteSpace(context.PromptVersion) || context.PromptVersion.Length > 80 ||
            context.WorkbookSectionKind is not (null or "project" or "context") || context.Evidence.Length > 100 || context.Candidates.Length > 100 || text.Length > 64000 ||
            context.ConversationEvidenceIds is { Length: > 100 } || context.SessionId is not null && !RecordJson.IsId(context.SessionId)) throw new ArgumentException("Invalid AI context");
        // Protect both a fresh send and a cache hit against concurrent revocation.
        return RunMeasuredAsync(context,operation,text,choices,nouls,parse,ct);
    }

    private sealed record PreparedAiInput(ActorAccess Actor,HashSet<string> TestDocuments,List<SourceSnapshot> Snapshots,
        Dictionary<string,HashSet<string>> CandidateEvidence,JsonArray Candidates,JsonArray Evidence,HashSet<string> EvidenceIds,
        JsonObject Input,Dictionary<string,string>? WorkbookWireMap,bool SearchRerank,List<EvidenceCut> Cuts,JsonObject HashMaterial,string InputHash,double PreparationMs);
    private async Task<AiResult<T>> RunMeasuredAsync<T>(AiContext context,string operation,string text,ChoiceQuestion[] choices,NoulQuestion[] nouls,
        Func<JsonObject,AiModel,HashSet<string>,JsonArray,T> parse,CancellationToken ct)
    {
        using var diagnostics=PipelineDiagnostics.BeginIfMissing(context.JobId,clock,logger);
        var runId="ai-run-"+Guid.NewGuid().ToString("N");
        using var stage=PipelineDiagnostics.Measure("ai_operation",operation,runId);
        try { var result=await fence.PrepareThenRunAsync(context.Actor.TenantId,
            (reads,token)=>PrepareAsync(context,operation,text,choices,nouls,reads,token),
            (prepared,token)=>ExecutePreparedAsync(context,operation,choices,nouls,parse,prepared,runId,token),ct);
            if(result.Status is AiStatus.Failed or AiStatus.BudgetStopped)stage.Failed();return result; }
        catch(Exception error) { stage.Failed(error);throw; }
    }
    private async Task<PreparedAiInput> PrepareAsync(AiContext context,string operation,string text,ChoiceQuestion[] choices,NoulQuestion[] nouls,
        IPrimaryRepository preparationRepository,CancellationToken ct)
    {
        var preparationStarted=clock.GetTimestamp();
        var preparationAuthority=new AuthorityProvider(preparationRepository,config);
        var preparationGuard=guard.WithReadRepository(preparationRepository);
        var actor = await preparationAuthority.RequireAsync(context.Actor, ct);
        HashSet<string> testDocuments = [];
        if (context.PromptVersion == SkillSemanticMatching.Version || SkillChoiceMatching.IsVersion(context.PromptVersion))
            await new SkillDictionaryService(preparationRepository,fence,new(preparationRepository,clock),clock).RequireSemanticInputUnderFenceAsync(context,text,choices,nouls,ct);
        var searchRerank = operation == "rerank" && context.PromptVersion is "search-rerank-v1" or "search-rerank-v2" or "search-rerank-v3";
        ChatAccess? chat = null;
        ActorAccess[] sharedActors = [];
        if (context.ChatMembershipVersion is not null)
        {
            chat = new(preparationRepository, preparationGuard, new IdentityResolver(config), config);
            (_, sharedActors) = await chat.RequireAsync(context, ct);
            if (text != await chat.ContextTextAsync(context, ct)) throw new DomainException(409, "SOURCE_REVOKED");
        }
        var conversationEvidence = new JsonArray();
        if (context.SessionId is not null)
        {
            var session = (await preparationRepository.ReadAsync(RecordPartition.Conversation(actor.TenantId, context.SessionId), context.SessionId, ct))?.Value
                ?? throw new DomainException(404, "NOT_FOUND");
            AccessPolicy.RequireRead(actor, session);
            await preparationAuthority.RequireSessionAsync(actor, session, ct);
            if (operation == "knowledgeDraft")
            {
                if (context.PromptVersion != KnowledgeService.DraftPrompt || session.Text("ownerId") != actor.PrincipalId || session.Number("sourceVersion") != context.DataVersion || context.ConversationEvidenceIds is not { Length: > 0 }) throw new DomainException(409, "SOURCE_REVOKED");
                foreach (var id in context.ConversationEvidenceIds.Distinct())
                {
                    var record = (await preparationRepository.ReadAsync(RecordPartition.Conversation(actor.TenantId, context.SessionId), id, ct))?.Value;
                    if (record is null || record.Text("sessionId") != context.SessionId || record.Text("kind") is not ("message" or "outcome") || record.Text("kind") == "message" && record.Text("authorType") != "human") throw new DomainException(409, "SOURCE_REVOKED");
                    conversationEvidence.Add(new JsonObject { ["id"] = id, ["kind"] = record.Text("kind"), ["text"] = record.Text("kind") == "message" ? record.Text("body") : record.Text("resolution") + ": " + record.Text("result") });
                }
            }
            else if (context.PromptVersion == "knowledge-classify-v1")
            {
                var approved = await KnowledgeService.PublishedAsync(preparationRepository, actor.TenantId, context.SessionId, context.KnowledgeVersion ?? 0, ct) ?? throw new DomainException(409, "SOURCE_REVOKED");
                var summary = new KnowledgeSummary(approved["sections"]!.Deserialize<SummarySection[]>(AiCodecs.Json)!);
                if (text != summary.Text) throw new DomainException(409, "SOURCE_REVOKED");
            }
            else if (session.Text("status") != "open" || session.Text("aiAssistance") != "enabled") throw new DomainException(409, "SOURCE_REVOKED");
        }
        List<SourceSnapshot> snapshots = [];
        var candidateEvidence = new Dictionary<string, HashSet<string>>();
        var candidates = new JsonArray();
        List<EvidenceCut> cuts = [];
        foreach (var unit in context.Candidates)
        {
            var validated = await preparationGuard.RequireAsync(actor, unit, ct);
            if(validated.Unit.SyntheticTest)throw new DomainException(409,"TEST_AI_OPERATION_NOT_ALLOWED");
            foreach (var participant in sharedActors) await preparationGuard.RequireAsync(participant, unit, ct);
            if (chat is not null && unit.EntityType != "knowledge") throw new DomainException(409, "SOURCE_REVOKED");
            snapshots.AddRange(validated.Snapshots);
            var bounded = EvidenceBudget.Trim(validated.Unit.SourceRefs, context.EvidenceBytesPerCandidate, unit.Id, cuts);
            if (searchRerank)
                foreach (var source in validated.Unit.SourceRefs)
                {
                    SearchInput.RequireSafe(source.Text);
                    SearchInput.RequireSafe(source.DocumentTitle);
                    SearchInput.RequireSafe(source.Location);
                }
            if (!candidateEvidence.TryAdd(unit.Id, bounded.Select(x => x.Id).ToHashSet())) throw new ArgumentException("Duplicate candidate");
            // Use authoritative evidence text, never the projection's cached summary.
            var fragment = (await preparationRepository.ReadAsync(RecordPartition.Catalog(actor.TenantId), unit.UnitId, ct))?.Value;
            var role = fragment?.Text("role");
            if (searchRerank && role is not null) SearchInput.RequireSafe(role);
            candidates.Add(new JsonObject { ["id"] = unit.Id, ["entityType"] = unit.EntityType, ["evidence"] = searchRerank ? AiCodecs.Node(bounded.Select(e => new { e.Id, e.Text })) : AiCodecs.Node(bounded),
                ["role"] = string.IsNullOrWhiteSpace(role) ? null : role, ["period"] = fragment?["period"]?.DeepClone() });
        }
        var evidence = conversationEvidence;
        foreach (var reference in context.Evidence.Distinct())
        {
            var source = await preparationGuard.EvidenceAsync(actor, reference, ct) ?? throw new DomainException(409, "SOURCE_REVOKED");
            if(SyntheticTestAccess.IsTest(source.Document))testDocuments.Add(source.Document.Text("id"));
            foreach (var participant in sharedActors)
                if (await preparationGuard.EvidenceAsync(participant, reference, ct) is null) throw new DomainException(409, "SOURCE_REVOKED");
            var doc = source.Document;
            if(doc.Text("generationParentId")!=""&&doc.Text("generationState")!="published")
                await GenerationAccess.RequireProcessingAsync(preparationRepository,actor,doc,ct);
            snapshots.Add(new(doc.Text("id"), doc.Number("sourceVersion"), doc.Number("activeVersion"), doc.Number("accessVersion")));
            evidence.Add(new JsonObject { ["id"] = reference.Id, ["documentVersionId"] = reference.DocumentVersionId,
                ["sourceVersion"] = reference.SourceVersion, ["text"] = source.Span.Text("text") });
        }
        var evidenceIds = context.Evidence.Select(x => x.Id).Concat(conversationEvidence.Select(x => x!["id"]!.GetValue<string>())).Concat(candidateEvidence.Values.SelectMany(x => x)).ToHashSet();
        if (evidenceIds.Count > 100 || snapshots.Distinct().Count() > 100) throw new ArgumentException("Too many AI sources");
        var input = new JsonObject { ["text"] = text, ["evidence"] = evidence, ["candidates"] = candidates };
        if (operation == "structure" && context.PromptVersion == ProfilePipeline.WordEvidencePromptVersion)
        {
            // Compare the whole caller span with the currently authorized and versioned evidence.
            // Send it only once, as an immutable choice rather than a text to regenerate.
            if (context.Evidence.Length != 1 || evidence.Count != 1 || candidates.Count != 0 ||
                string.IsNullOrWhiteSpace(text) || !string.Equals(evidence[0]!.AsObject().Text("text"), text, StringComparison.Ordinal))
                throw new DomainException(409, "SOURCE_REVOKED");
            input.Remove("text");
            input["evidence"] = new JsonArray(new JsonObject { ["id"] = AiCodecs.WordParagraphChoice, ["text"] = text });
            input["structurePolicy"] = ProfilePipeline.WordEvidencePromptVersion;
        }
        if (operation == "extractSkills" && context.PromptVersion is SpecificSkillRules.ContextPrompt or WorkbookRules.CellSkillPrompt)
            input["skillContextPolicy"] = SpecificSkillRules.ContextPolicy;
        var workbookRequest = context.PromptVersion is WorkbookRules.Version or WorkbookRules.BatchVersion or WorkbookRules.CellSkillPrompt ||
            operation == "decide" && context.WorkbookSectionKind is not null;
        if (workbookRequest)
        {
            input["workbookPolicy"] = operation == "decide" && context.PromptVersion != WorkbookRules.DomainPrompt
                ? "workbook-domain-v1" : context.PromptVersion;
            input["sectionKind"] = context.WorkbookSectionKind;
            if (operation is "structureWorkbook" or "extractSkills" && testDocuments.Count > 0)
                input["syntheticWorkbook"] = true;
            foreach (var entry in evidence)
            {
                var span = (await preparationRepository.ReadAsync(RecordPartition.Catalog(actor.TenantId), entry!["id"]!.GetValue<string>(), ct))!.Value;
                entry["location"] = span["location"]?.DeepClone();
                entry["sourceCell"] = span["sourceCell"]?.DeepClone();
            }
        }
        Dictionary<string,string>? workbookWireMap = null;
        if (workbookRequest)
            (input, workbookWireMap) = WorkbookWire.Prepare(input);
        if (context.PromptVersion == SkillSemanticMatching.Version || SkillChoiceMatching.IsVersion(context.PromptVersion)) input = SkillSemanticBudget.Prepare(input, context.Evidence);
        if(SkillChoiceMatching.IsVersion(context.PromptVersion))input=SkillChoiceWire.Prepare(input,choices.Single());
        if (searchRerank) input["groundingPolicy"] = "Select only relevant candidates and their supporting evidence IDs in order of relevance.";
        var hashMaterial = new JsonObject { ["input"] = input.DeepClone(), ["choices"] = AiCodecs.Node(choices), ["nouls"] = AiCodecs.Node(nouls),
            ["snapshots"] = AiCodecs.Node(snapshots.Distinct().ToArray()), ["operation"] = operation, ["prompt"] = context.PromptVersion,
            ["taxonomy"] = context.TaxonomyVersion, ["dataVersion"] = context.DataVersion, ["membershipVersion"] = context.ChatMembershipVersion, ["lastSequence"] = context.ChatLastSequence };
        if (operation == "structure" && context.PromptVersion == ProfilePipeline.WordEvidencePromptVersion)
            hashMaterial["wordEvidenceRef"] = AiCodecs.Node(context.Evidence.Single());
        // Two batches can have the same wire IDs, positions and text. Never
        // reuse an answer restored to another batch's storage IDs.
        if (workbookWireMap is not null) hashMaterial["workbookEvidenceRefs"] = AiCodecs.Node(context.Evidence);
        if(choices.Length>0)hashMaterial["choiceProbabilityVersion"]=ChoiceProbabilityRules.Version;
        if(context.PipelineStage is not null)
            hashMaterial["dictionaryVersion"]=(await preparationRepository.ReadAsync(RecordPartition.Catalog(actor.TenantId),SkillDictionaryService.HeadId,ct))?.Value.Number("version")??0;
        var inputHash = Hash(RecordJson.Canonical(hashMaterial));
        return new(actor,testDocuments,snapshots,candidateEvidence,candidates,evidence,evidenceIds,input,workbookWireMap,searchRerank,cuts,hashMaterial,inputHash,clock.GetElapsedTime(preparationStarted).TotalMilliseconds);
    }
    private async Task<AiResult<T>> ExecutePreparedAsync<T>(AiContext context,string operation,ChoiceQuestion[] choices,NoulQuestion[] nouls,
        Func<JsonObject,AiModel,HashSet<string>,JsonArray,T> parse,PreparedAiInput prepared,string runId,CancellationToken ct,
        InvitationDispatch? invitation = null)
    {
        using var executionStage=PipelineDiagnostics.Measure("ai_execution",operation,runId);
        var actor=prepared.Actor;var testDocuments=prepared.TestDocuments;var snapshots=prepared.Snapshots;
        var candidateEvidence=prepared.CandidateEvidence;var candidates=prepared.Candidates;var evidence=prepared.Evidence;
        var evidenceIds=prepared.EvidenceIds;var input=prepared.Input;var workbookWireMap=prepared.WorkbookWireMap;
        var searchRerank=prepared.SearchRerank;var cuts=prepared.Cuts;var hashMaterial=prepared.HashMaterial;var inputHash=prepared.InputHash;
        var limits = AiLimits.Read(config);
        var partition = context.SessionId is null ? RecordPartition.Catalog(actor.TenantId) : RecordPartition.Conversation(actor.TenantId, context.SessionId);
        var run = RecordJson.New("aiRun", runId, actor.TenantId, actor.PrincipalId, actor.ScopeIds, clock.GetUtcNow());
        run["container"] = partition.Container; run["sessionId"] = context.SessionId; run["jobId"] = context.JobId;
        run["operation"] = operation;
        run["status"] = "not_evaluated"; run["errorCode"] = null;
        run["inputSnapshots"] = AiCodecs.Node(snapshots.Distinct().ToArray());
        var trace = new JsonObject
        {
            ["modelId"] = null, ["promptVersion"] = context.PromptVersion, ["taxonomyVersion"] = context.TaxonomyVersion,
            ["dataVersion"] = context.DataVersion, ["inputHash"] = inputHash, ["evidenceIds"] = RecordJson.Array(evidenceIds.Order(StringComparer.Ordinal)),
            ["inputTokens"] = 0L, ["outputTokens"] = 0L, ["requestUnits"] = 0, ["retryCount"] = 0,
            ["estimatedCostJpy"] = limits.AccountingEnabled ? JsonValue.Create(0m) : null, ["pricingVersion"] = string.IsNullOrWhiteSpace(limits.PriceVersion) ? "unapproved" : limits.PriceVersion,
            ["fxVersion"] = limits.FxVersion, ["accountingMode"] = limits.AccountingEnabled ? "Ledger" : "Disabled", ["durationMs"] = 0L, ["attemptCount"] = 0, ["usageEstimated"] = false,
            ["providerRequestIds"] = new JsonArray()
        };
        run["trace"] = trace;
        if (invitation is not null)
        {
            trace["projectCount"] = invitation.Batch.Projects.Length;
            trace["rankingVersion"] = InvitationRanking.Version;
        }
        trace["evidenceCuts"] = AiCodecs.Node(cuts);
        trace["evidenceBytesPerCandidate"] = context.EvidenceBytesPerCandidate;
        await repository.CommitAsync(partition, [RecordWrite.Create(run)], ct);
        async Task Save(CancellationToken token)
        {
            var stored = (await repository.ReadAsync(partition, runId, token))!;
            run["updatedAt"] = clock.GetUtcNow();
            await repository.CommitAsync(partition, [RecordWrite.Replace(run, stored.ETag)], token);
        }
        var start = clock.GetTimestamp();
        var attempts = 0;
        AiFailure? failure = null;
        DomainException? invitationAccessFailure = null;
        var inferenceNotDispatched=true;var providerRejected=false;
        T? result = default;
        var cacheHit = false;
        var receipts=new AiResultReceipts(repository,clock,ledger);
        AiResultReceipts.Handle? durable=null;
        var status = AiStatus.NotEvaluated;
        string? pendingCacheKey = null;
        using var providerDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(limits.TimeoutSeconds),clock);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct,providerDeadline.Token);
        try
        {
            var mock = config["Ai:Mode"] == "Mock";
            if (limits.Stopped || !mock && !limits.LiveOptIn) throw new AiException(AiFailure.Stopped);
            if (!mock && config["Ai:Mode"] != "Live") throw new AiException(AiFailure.Stopped);
            if (operation == "decide" && choices.Length == 0 && nouls.All(x => !x.HasEvidence))
            {
                result = (T)(object)new Decisions(new Dictionary<string, ChoiceAnswer>(), nouls.ToDictionary(x => x.Id, _ => new NoulAnswer(NoulState.Unknown, null)));
            }
            else
            {
                var model = mock ? MockAiTransport.Model : AiModel.Read(config, limits.OutputTokens);
                // Keep authoritative message IDs in the audit, fingerprint and stored draft only.
                Dictionary<string, string>? draftSources = null;
                if (operation == "knowledgeDraft")
                {
                    input = input.DeepClone().AsObject();
                    draftSources = new(StringComparer.Ordinal);
                    foreach (var source in input["evidence"]!.AsArray())
                    {
                        var localId = $"e{draftSources.Count + 1}";
                        draftSources.Add(localId, source!.AsObject().Text("id"));
                        source["id"] = localId;
                    }
                }
                var body = invitation is not null ? invitation.Batch.Request(model, limits.OutputTokens)
                    : operation == "decide" ? AiCodecs.DecisionRequest(model, input, choices, nouls, limits.OutputTokens)
                    : AiCodecs.OpenAiRequest(model, operation, input, limits.OutputTokens);
                if (searchRerank)
                {
                    List<EvidenceCut> plannedCuts = [];
                    body = SearchRerankBudget.Prepare(model, input, limits.OutputTokens, limits.InputTokens,
                        context.EvidenceBytesPerCandidate ?? 1200, plannedCuts);
                    var sentBytes = plannedCuts.ToDictionary(c => (c.CandidateId, c.EvidenceId), c => c.SentBytes);
                    cuts = cuts.Select(c => c with { SentBytes = sentBytes.GetValueOrDefault((c.CandidateId, c.EvidenceId)) }).ToList();
                    candidateEvidence.Clear();
                    foreach (var candidate in candidates)
                        candidateEvidence.Add(candidate!["id"]!.GetValue<string>(), candidate!["evidence"]!.AsArray().Select(e => e!["id"]!.GetValue<string>()).ToHashSet());
                    evidenceIds = context.Evidence.Select(e => e.Id).Concat(candidateEvidence.Values.SelectMany(ids => ids)).ToHashSet();
                    hashMaterial["input"] = input.DeepClone();
                    inputHash = Hash(RecordJson.Canonical(hashMaterial));
                    trace["inputHash"] = inputHash;
                    trace["evidenceIds"] = RecordJson.Array(evidenceIds.Order());
                    trace["evidenceCuts"] = AiCodecs.Node(cuts);
                    trace["inputBudgetVersion"] = "search-total-bytes-v1";
                }
                // UTF-8 byte count plus framing allowance is a conservative estimate, not measured tokens.
                var inputBound = Encoding.UTF8.GetByteCount(AiCodecs.SerializeRequest(body)) + 256;
                trace["inputByteBound"] = inputBound;
                if (context.PromptVersion == SkillSemanticMatching.Version || SkillChoiceMatching.IsVersion(context.PromptVersion)) trace["inputBudgetVersion"] = SkillSemanticBudget.Version;
                if (inputBound > limits.InputTokens) throw new AiException(AiFailure.InputLimit);
                if (operation == "decide")
                {
                    // Check that the complete distribution fits before reserving a call.
                    var outputBound = SkillChoiceMatching.IsVersion(context.PromptVersion)?SkillChoiceWire.OutputBound(choices.Single()):AiCodecs.DecisionOutputBound(choices, nouls);
                    trace["outputByteBound"]=outputBound;
                    if(SkillChoiceMatching.IsVersion(context.PromptVersion)){trace["choiceWireVersion"]=SkillChoiceWire.Version;trace["choiceWireMapHash"]=Hash(RecordJson.Canonical(AiCodecs.Node(SkillChoiceWire.IdMap(choices.Single()))));trace["choiceNumericBytes"]=SkillChoiceWire.NumericBytes;}
                    if (outputBound > limits.OutputTokens) throw new AiException(AiFailure.OutputLimit);
                }
                var key = Hash(inputHash + RecordJson.Canonical(AiCodecs.Node(model)) + actor.TenantId + ":" + actor.PrincipalId + ":" + context.SessionId);
                if(context.PipelineStage is not null)
                {
                    var binding=Hash(RecordJson.Canonical(new JsonObject {
                        ["version"]=AiResultReceipts.Version,["inputHash"]=inputHash,["model"]=AiCodecs.Node(model),["mode"]=config["Ai:Mode"],
                        ["actor"]=AiCodecs.Node(actor with{Roles=actor.Roles.Order().ToArray(),ScopeIds=actor.ScopeIds.Order().ToArray()}),
                        ["inputLimit"]=limits.InputTokens,["outputLimit"]=limits.OutputTokens,["wireHash"]=Hash(AiCodecs.SerializeRequest(body)) }));
                    durable=await receipts.BeginAsync(context,actor,binding,runId,deadline.Token);
                    trace["durableResultVersion"]=AiResultReceipts.Version;
                }
                if(durable?.Result is not null)
                {
                    result=durable.Result.Deserialize<T>(AiCodecs.Json)??throw new DomainException(422,"AI_RESULT_REVIEW_REQUIRED");
                    trace["cachedFromRunId"]=durable.OriginRunId;trace["cacheKind"]="durable";cacheHit=true;
                    pendingCacheKey=key;
                }
                else if (cache.TryGetValue<Cached>(key, out var cached) && cached is not null)
                {
                    result = JsonSerializer.Deserialize<T>(cached.Value, AiCodecs.Json)!;
                    trace["cachedFromRunId"] = cached.RunId; cacheHit = true;
                }
                else
                {
                    for (var attempt = 1; attempt <= limits.Attempts; attempt++)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        var currentLimits = AiLimits.Read(config);
                        if (currentLimits.Stopped || !mock && !currentLimits.LiveOptIn) throw new AiException(AiFailure.Stopped);
                        if(!mock)await SyntheticImportBudget.ReserveAsync(repository,config,actor,testDocuments,operation,context.PromptVersion,runId,attempt,deadline.Token);
                        AiReservation? reservation = mock ? null : await ledger.ReserveAsync(actor.TenantId, runId, model, limits, limits.InputTokens, limits.OutputTokens, deadline.Token);
                        attempts++;
                        trace["modelId"] = model.ModelId; trace["modelVersion"] = model.ModelVersion; trace["region"] = model.Region; trace["sku"] = model.Sku;
                        trace["attemptCount"] = attempts; trace["retryCount"] = attempts - 1;
                        AiUsage? usage = null;
                        AiException? retry = null;
                        var auditSaveCompleted=false;
                        var requestSent = false; var responseReceived = false; var uncertain = false; var notDispatched = false;
                        // A phone may disconnect while an invitation batch is already being billed.
                        // Respect cancellation through dispatch, then receive and settle that one
                        // response within the provider deadline. Never start a subsequent batch.
                        var responseToken = invitation is null ? deadline.Token : providerDeadline.Token;
                        // Reproducible for support even when the response headers never arrive.
                        // Do not transmit job, account, document, session or internal run IDs.
                        var dispatch = !mock && transport is IDispatchTrackingAiTransport
                            ? new AiDispatchState(ct) { ClientRequestId = Hash(FormattableString.Invariant($"openai-client-v1|{runId}|{attempt}")) }
                            : null;
                        PipelineDiagnostics.Stage? providerStage=null;
                        try
                        {
                            providerStage=PipelineDiagnostics.Measure("provider_attempt",operation,runId);
                            await Save(deadline.Token);
                            auditSaveCompleted=true;
                            Task<AiWireResponse> Send()
                            {
                                requestSent = true;
                                providerStage.TransportCalled();
                                return dispatch is not null
                                    ? ((IDispatchTrackingAiTransport)transport).SendAsync(model, body, limits.OutputTokens * 16 + 4096, responseToken, dispatch)
                                    : (mock ? MockAiTransport.Instance : transport).SendAsync(model, body, limits.OutputTokens * 16 + 4096, responseToken);
                            }
                            var request = invitation is null ? Send() :
                                await StartInvitationRequestAsync(actor, invitation, Send, deadline.Token);
                            _ = request.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                            var response = await request.WaitAsync(responseToken);
                            responseReceived = true;
                            if (response.RequestId is not null) trace["providerRequestIds"]!.AsArray().Add(response.RequestId);
                            usage = response.Usage;
                            if (usage is not null && (usage.Input > limits.InputTokens || usage.Output > limits.OutputTokens)) throw new AiException(AiFailure.OutputLimit);
                            result = parse(response.Body, model, (draftSources ?? workbookWireMap)?.Keys.ToHashSet() ?? evidenceIds, candidates);
                            if (invitation is not null) trace["responseModel"] = response.Body.Text("model");
                            if (draftSources is not null && result is KnowledgeSummary draft)
                                result = (T)(object)new KnowledgeSummary(draft.Sections.Select(section => section with
                                {
                                    EvidenceIds = section.EvidenceIds.Select(id => draftSources[id]).ToArray()
                                }).ToArray());
                            if (workbookWireMap is not null) result = WorkbookWire.Restore(result, workbookWireMap);
                            if (result is SpecificSkills skillResult)
                            {
                                if (context.PromptVersion == WorkbookRules.CellSkillPrompt)
                                    skillResult = skillResult with { Items = skillResult.Items?.Select(item => item with {
                                        Quote = evidence.FirstOrDefault(e => e!["id"]!.GetValue<string>() == item.EvidenceId)?["text"]?.GetValue<string>() ?? "[unknown evidence]"
                                    }).ToArray() };
                                result = (T)(object)SpecificSkillRules.Assess(skillResult, evidence.ToDictionary(e => e!["id"]!.GetValue<string>(), e => e!["text"]!.GetValue<string>()), sourceKind: "unresolved");
                            }
                            status = AiStatus.Succeeded;
                        }
                        catch (AiException e)
                        {
                            if (e.RequestId is not null) trace["providerRequestIds"]!.AsArray().Add(e.RequestId);
                            retry = e;
                        }
                        catch (OperationCanceledException) { retry = new(ct.IsCancellationRequested ? AiFailure.Cancelled : AiFailure.Timeout); }
                        catch (HttpRequestException) { retry = new(AiFailure.Unavailable, true); }
                        catch (IOException) { retry = new(AiFailure.Unavailable, true); }
                        catch (JsonException) { retry = new(AiFailure.InvalidJson); }
                        catch (Exception e) when (e is InvalidOperationException or FormatException or KeyNotFoundException or NullReferenceException or OverflowException or ArgumentException)
                        { retry = new(AiFailure.SchemaMismatch, validationIssue: AiValidationIssue.ResponseShape); }
                        finally
                        {
                            if(retry?.Failure is AiFailure.Timeout or AiFailure.Cancelled)providerStage?.Cancelled();else if(retry is not null)providerStage?.Failed(retry);
                            providerStage?.Dispose();
                            using var settlementStage=PipelineDiagnostics.Measure("ai_settlement",operation,runId);
                            using var settlement = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                            notDispatched = dispatch?.TryAbandonBeforeDispatch() == true || retry?.InferenceNotDispatched == true;
                            inferenceNotDispatched &= notDispatched;providerRejected |= retry?.ProviderRejected==true;
                            if (notDispatched) usage = new(0, 0, false);
                            uncertain = !notDispatched && retry?.ProviderRejected != true && requestSent && !responseReceived &&
                                (deadline.IsCancellationRequested || retry?.Failure is AiFailure.Timeout or AiFailure.Cancelled or AiFailure.Unavailable or AiFailure.OutputLimit);
                            if(uncertain)AccessFence.MarkUncertainResult();
                            if(!auditSaveCompleted)AccessFence.MarkUncertainResult();
                            var charged = mock ? new AiUsage(0, 0, false) : usage ?? new(limits.InputTokens, limits.OutputTokens, true);
                            trace["inputTokens"] = trace["inputTokens"]!.GetValue<long>() + charged.Input;
                            trace["outputTokens"] = trace["outputTokens"]!.GetValue<long>() + charged.Output;
                            trace["estimatedCostJpy"] = limits.AccountingEnabled ? trace["estimatedCostJpy"]!.GetValue<decimal>() + model.Cost(charged.Input, charged.Output, limits) : null;
                            trace["usageEstimated"] = trace["usageEstimated"]!.GetValue<bool>() || charged.Estimated;
                            try { if(reservation is not null&&!uncertain)await ledger.SettleAsync(reservation,usage,model,limits,settlement.Token); }
                            catch(Exception error){settlementStage.Failed(error);AccessFence.MarkUncertainResult();throw;}
                            finally { await Save(settlement.Token); }
                        }
                        if ((uncertain || notDispatched) && retry is not null) throw retry;
                        if (retry is null) break;
                        if (!retry.Retryable || attempt == limits.Attempts) throw retry;
                        var delay = retry.RetryAfter ?? TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
                        if (delay > TimeSpan.FromSeconds(limits.TimeoutSeconds) - clock.GetElapsedTime(start)) throw retry;
                        await Task.Delay(delay,clock,deadline.Token);
                    }
                    if (status == AiStatus.Succeeded)
                        pendingCacheKey = key;
                }
            }
            if(result is Decisions decisions && decisions.Choices.Count>0)
                trace["choiceProbabilityValidationVersion"]=ChoiceProbabilityRules.Version;
            if(result is Decisions validDecisions && validDecisions.Choices.Count>0)
                trace["choiceProbabilityValidation"]=AiCodecs.Node(validDecisions.Choices.ToDictionary(p=>p.Key,p=>ChoiceProbabilityRules.Validate(p.Value.Probabilities.Values)));
            using(var validationStage=PipelineDiagnostics.Measure("post_response_sources",operation,runId))
            {
                if (invitation is null) await guard.RequireSnapshotsAsync(actor,snapshots.Distinct(),deadline.Token);
                else await fence.BeforeEffectsAsync(actor.TenantId, async token =>
                {
                    await invitation.RequireCurrent(token);
                    return true;
                }, CancellationToken.None);
            }
            if(durable is {Result:null})
                await receipts.CompleteAsync(durable,result,trace.Text("cachedFromRunId") is {Length:>0} origin?origin:runId,deadline.Token);
            if (pendingCacheKey is not null)
                cache.Set(pendingCacheKey, new Cached(JsonSerializer.SerializeToUtf8Bytes(result, AiCodecs.Json), runId), new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
        }
        catch (AiException e) { failure = e.Failure;if(e.Failure is AiFailure.Timeout or AiFailure.Cancelled)AccessFence.MarkUncertainResult();if(e.Failure is AiFailure.Timeout or AiFailure.Cancelled)PipelineDiagnostics.Cancel(ct.IsCancellationRequested?"job_or_caller_cancelled":providerDeadline.IsCancellationRequested?"ai_deadline":"provider_timeout"); if (e.ValidationIssue is not null) trace["validationIssue"] = e.ValidationIssue.ToString(); }
        catch (OperationCanceledException) { AccessFence.MarkUncertainResult();PipelineDiagnostics.Cancel(ct.IsCancellationRequested?"job_or_caller_cancelled":"ai_deadline");failure = ct.IsCancellationRequested ? AiFailure.Cancelled : AiFailure.Timeout; }
        catch (DomainException e) when (invitation is not null)
        {
            // Keep the response private, settle the audit, and preserve the original
            // access error so the caller cannot mistake revocation for an empty search.
            invitationAccessFailure = e;
            failure = e.Status < 500 ? AiFailure.Unauthorized : AiFailure.Busy;
        }
        catch (Azure.RequestFailedException) { AccessFence.MarkUncertainResult();failure = AiFailure.Unavailable; }
        catch (Exception e) when (e is Azure.Identity.AuthenticationFailedException or Azure.Identity.CredentialUnavailableException)
        { failure = AiFailure.Unauthorized; }
        catch (Exception e) when (e is InvalidOperationException or FormatException or UriFormatException or OverflowException)
        { failure = AiFailure.Configuration; }
        if (failure is not null)
        {
            if(durable is {Result:null}&&(attempts==0||inferenceNotDispatched))
            {
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await receipts.NotDispatchedAsync(durable,cleanup.Token);
            }
            executionStage.Failed();
            result = default;
            cacheHit = false;
            status = attempts == 0 && failure is AiFailure.Stopped or AiFailure.Budget or AiFailure.Busy ? AiStatus.BudgetStopped : AiStatus.Failed;
        }
        if (cacheHit) status = AiStatus.Succeeded;
        run["status"] = status switch { AiStatus.Succeeded => "succeeded", AiStatus.BudgetStopped => "budget_stopped", AiStatus.NotEvaluated => "not_evaluated", _ => "failed" };
        run["errorCode"] = status == AiStatus.BudgetStopped ? "AI_BUDGET_STOPPED" : failure is null ? null : "AI_" + failure.ToString()!.ToUpperInvariant();
        trace["durationMs"] = (long)clock.GetElapsedTime(start).TotalMilliseconds;
        trace["preparationMs"]=prepared.PreparationMs;
        trace["pipelineDiagnostics"]=PipelineDiagnostics.Snapshot();
        using var finalSave = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Save(finalSave.Token);
        if (invitationAccessFailure is not null) throw invitationAccessFailure;
        return new(status, result, runId, failure, cacheHit){InferenceNotDispatched=inferenceNotDispatched,ProviderRejected=providerRejected};
    }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
