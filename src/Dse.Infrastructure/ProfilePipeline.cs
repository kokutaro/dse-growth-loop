using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dse.Domain;
using Microsoft.Extensions.Configuration;

namespace Dse.Infrastructure;

public sealed record PipelinePlan(string Tenant, Dictionary<string, string?> Expected, RecordWrite[] Writes, string ResultId);

// Bounded atomic publication: no row becomes searchable until the complete generation commits.
public sealed class ProfilePipeline(IPrimaryRepository repository, IRecordStore store, AccessFence fence, ITextStructurer structurer,
    IDecisionProvider decisions, IdentityResolver identities, IConfiguration config, TimeProvider clock, IConcreteSkillExtractor? skillExtractor = null, IWorkbookStructurer? workbookStructurer = null)
{
    private static void SetWorkbookPeriod(JsonObject value, WorkbookPeriodResult period)
    {
        value["periodState"] = period.Warnings.Length == 0 ? "source_precision_resolved" : "source_precision_review";
        value["periodWarnings"] = RecordJson.Array(period.Warnings);
        value["periodEndState"] = period.EndState;
        value["workbookPeriodVersion"] = WorkbookDates.Version;
    }

    public const string PromptVersion = "profile-v1";
    internal const string WordEvidencePromptVersion = "profile-word-evidence-v2";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static JsonNode Node<T>(T value) => JsonSerializer.SerializeToNode(value, Json)!;
    private static string Id(string prefix, string text) => prefix + OfficeExtractor.Hash(Encoding.UTF8.GetBytes(text));
    public async Task<PipelinePlan> BuildAsync(JsonObject job, CancellationToken ct)
    {
        var tenant = job.Text("tenantId"); var partition = RecordPartition.Catalog(tenant);
        Dictionary<string, string?> expected = []; Dictionary<string, RecordWrite> writes = [];
        async Task<StoredRecord?> Read(string id)
        {
            var row = await repository.ReadAsync(partition, id, ct); if (expected.TryGetValue(id, out var prior) && prior != row?.ETag) throw new DomainException(409, "SOURCE_REVOKED");
            expected[id] = row?.ETag; return row;
        }
        void Write(JsonObject value) => writes[value.Text("id")] = new(value, expected[value.Text("id")]);
        var aggregate = await Read(job.Text("aggregateId")) ?? throw new DomainException(409, "SOURCE_REVOKED");
        if (aggregate.Value.Number("sourceVersion") != job.Number("aggregateVersion")) throw new DomainException(409, "SOURCE_REVOKED");
        var enrichment = job.Text("jobType") == "enrichment";
        var document = enrichment ? aggregate : null;
        var personId = enrichment ? aggregate.Value.Text("personId") : aggregate.Value.Text("id");
        _ = identities.Configuration;
        var managerId = SyntheticTestAccess.IsTest(aggregate.Value) ? aggregate.Value.Text("managedByPersonId") : personId;
        var actor = await new AuthorityProvider(repository,config).PersonAsync(tenant,managerId,ct);
        await Read(AuthorityProvider.ControlId); await Read(AuthorityProvider.PersonId(managerId));
        if (actor is null || actor.PrincipalId != aggregate.Value.Text("ownerId")) throw new DomainException(409, "SOURCE_REVOKED");
        var person = enrichment ? await Read(personId) ?? throw new DomainException(409, "SOURCE_REVOKED") : aggregate;
        if(SyntheticTestAccess.IsTest(aggregate.Value))
        {
            await SyntheticTestAccess.RequireAsync(repository,actor,personId,ct);
            await SyntheticTestAccess.RequireLinkedAsync(repository,actor,aggregate.Value,ct);
        }
        else AccessPolicy.RequireSelf(actor, person.Value);
        if (person.Value.Text("publicationState") == "withdrawn") throw new DomainException(409, "SOURCE_REVOKED");
        var department = enrichment && document!.Value.Text("documentType") == "report";
        var nonSkillEvidence = new HashSet<string>(StringComparer.Ordinal);
        StoredRecord? departmentRecord = null;
        JsonObject entity;
        if (department)
        {
            var id = Id("activity-", actor.PrincipalId + ":" + document!.Value.Text("title"));
            departmentRecord = await Read(id);
            entity = departmentRecord?.Value.Copy() ?? RecordJson.New("departmentActivity", id, tenant, actor.PrincipalId, document.Value.Strings("scopeIds"), clock.GetUtcNow());
            var departmentId=document.Value.Text("departmentId");
            if(departmentId=="")departmentId=person.Value.Text("departmentId");
            if(!RecordJson.IsId(departmentId))throw new DomainException(422,"REPORT_DEPARTMENT_UNKNOWN");
            entity["departmentId"] = departmentId; entity["title"] = document.Value.Text("title"); entity["accessVersion"] = entity.Number("accessVersion") + 1;
        }
        else entity = person.Value.Copy();
        var fragments = new List<JsonObject>();
        if (!department)
            foreach (var id in person.Value.Strings("experienceIds"))
            {
                var row = await Read(id) ?? throw new DomainException(409, "SOURCE_REVOKED");
                if (row.Value.Text("personId") != personId) throw new DomainException(409, "SOURCE_REVOKED");
                fragments.Add(row.Value.Copy());
            }
        if (enrichment)
        {
            var generation = document!.Value.Text("generationParentId")!="";
            if (!AccessPolicy.CanUse(actor, document!.Value) || document.Value.Text("status") != "ready" ||
                document.Value.Text("enrichmentJobId") is { Length: > 0 } currentJob && currentJob != job.Text("id"))
                throw new DomainException(409, "SOURCE_REVOKED");
            if (document.Value.Text("importKey") is { Length: > 0 } importKey && person.Value["documentHeads"]?[importKey]?.GetValue<string>() != (generation ? document.Value.Text("generationParentId") : document.Value.Text("id")))
                throw new DomainException(409, "SOURCE_REVOKED");
            if(generation)
            {
                await GenerationAccess.RequireProcessingAsync(repository,actor,document.Value,ct);
                var ancestor=document.Value;
                while(ancestor.Text("generationParentId") is {Length:>0} parentId)
                {
                    var parent=await Read(parentId)??throw new DomainException(409,"SOURCE_REVOKED");
                    if(parent.ETag!=ancestor.Text("generationParentEtag"))throw new DomainException(409,"SOURCE_REVOKED");
                    await Read(ancestor.Text("generationOriginalVersionId"));ancestor=parent.Value;
                }
            }
            var priorFragments = fragments.ToDictionary(x => x.Text("id"), StringComparer.Ordinal);
            var imported = new List<JsonObject>();
            var version = await Read(document.Value.Text("currentVersionId")) ?? throw new DomainException(409, "SOURCE_REVOKED");
            var spans = new List<StoredRecord>(); string? cursor = null;
            do
            {
                var page = await repository.QueryAsync(partition, "evidenceSpan", "documentVersionId", version.Value.Text("id"), 100, cursor, ct);
                spans.AddRange(page.Items); cursor = page.ContinuationToken;
                if (spans.Count > 50000) throw new DomainException(422, "WORKBOOK_CAPTURE_CELL_LIMIT");
            } while (cursor is not null);
            if (spans.Count == 0) throw new DomainException(422, "UNGROUNDED_EXTRACTION");
            var workbook = document.Value["workbookCapture"] is not null;
            if (version.Value.Text("mediaType") == OfficeExtractor.ExcelMime && !workbook)
                throw new DomainException(422, "WORKBOOK_CAPTURE_REQUIRED");
            var sections = new Dictionary<string, WorkbookSection>();
            if (workbook)
            {
                var capture = document.Value["workbookCapture"]!.AsObject();
                if (capture.Number("spanCount") != spans.Count || spans.Select(x => x.Value.Text("id")).Distinct().Count() != spans.Count)
                    throw new DomainException(422, "WORKBOOK_STRUCTURE_COVERAGE");
                var synthetic = SyntheticTestAccess.IsTest(document.Value);
                if (!synthetic && !department) nonSkillEvidence = WorkbookBatches.NonSkillEvidenceIds(spans);
                var split = spans.Count > WorkbookRules.MaxEvidence || spans.Sum(s => s.Value.Text("text").Length + 1) > 8000;
                // Synthetic imports have an explicit one-structure-call approval.
                if (synthetic && split)
                    throw new DomainException(422, spans.Count > WorkbookRules.MaxEvidence ? "WORKBOOK_AI_EVIDENCE_LIMIT" : "WORKBOOK_PROFILE_TEXT_LIMIT");
                foreach (var spanRow in spans)
                {
                    expected[spanRow.Value.Text("id")] = spanRow.ETag;
                    if (spanRow.Value.Text("validationState") != "validated" || spanRow.Value.Number("sourceVersion") != document.Value.Number("activeVersion"))
                        throw new DomainException(422, "UNGROUNDED_EXTRACTION");
                }
                var workbookAi = workbookStructurer ?? structurer as IWorkbookStructurer ?? throw new DomainException(422, "WORKBOOK_STRUCTURER_UNAVAILABLE");
                var batches = split ? WorkbookBatches.Plan(spans, config) : [spans.ToArray()];
                var numberedRows = split ? WorkbookBatches.NumberedRows(spans) : null;
                var prompt = split ? WorkbookRules.BatchVersion : WorkbookRules.Version;
                var runs = new List<string>();
                foreach (var batch in batches)
                {
                    ct.ThrowIfCancellationRequested();
                    var references = batch.Select(r => new EvidenceReference(r.Value.Text("id"), version.Value.Text("id"), r.Value.Number("sourceVersion"))).ToArray();
                    var stage = split ? $"structure-workbook:{prompt}:{runs.Count}" : "structure-workbook";
                    var structured = await workbookAi.StructureWorkbookAsync(new(actor, job.Text("id"), prompt, Retriever.TaxonomyVersion,
                        job.Number("aggregateVersion"), references, []) { PipelineStage = stage }, ct);
                    if (structured.Status != AiStatus.Succeeded || structured.Value is null) throw Failure(structured.Status, structured.Failure);
                    var result = structured.Value;
                    try
                    {
                        var ids = references.Select(r => r.Id).ToArray();
                        WorkbookRules.Validate(result, ids, synthetic);
                        if (split)
                        {
                            result = WorkbookBatches.AlignMergedRows(result, batch, numberedRows);
                            WorkbookRules.Validate(result, ids, false);
                        }
                    }
                    catch (ArgumentException) { throw new DomainException(422, "WORKBOOK_STRUCTURE_COVERAGE"); }
                    runs.Add(structured.RunId);
                    foreach (var section in result.Sections)
                        sections.Add(section.EvidenceIds.Order(StringComparer.Ordinal).First(), section);
                    IngestionProcessor.WorkbookProgress(sections.Count, split);
                }
                var complete = new WorkbookStructure(sections.Values.ToArray());
                try { WorkbookRules.Validate(complete, spans.Select(r => r.Value.Text("id")).ToArray(), synthetic); }
                catch (ArgumentException) { throw new DomainException(422, "WORKBOOK_STRUCTURE_COVERAGE"); }
                document.Value["workbookStructure"] = Node(complete);
                document.Value["workbookStructureVersion"] = prompt;
                if (split)
                {
                    document.Value.Remove("workbookStructureRunId");
                    document.Value["workbookStructureRunIds"] = RecordJson.Array(runs);
                }
                else
                {
                    document.Value.Remove("workbookStructureRunIds");
                    document.Value["workbookStructureRunId"] = runs.Single();
                }
            }
            var groupByEvidence = sections.SelectMany(s => s.Value.EvidenceIds.Select(id => (id, key:s.Key))).ToDictionary(p => p.id, p => p.key);
            var groups = spans.OrderBy(x => x.Value.Text("id"), StringComparer.Ordinal)
                .GroupBy(s => workbook ? groupByEvidence[s.Value.Text("id")] : WordFragmentKey(s)).ToArray();
            async Task RebindUnchangedEvidence(JsonObject previous, JsonObject value, string text, EvidenceReference[] current)
            {
                // Historical reads prove lineage only; they never authorize old evidence for search/AI.
                // Every current reference still passes SourceGuard below, and all reads join commit CAS.
                if (JsonNode.DeepEquals(previous["evidenceRefs"], Node(current))) return;
                bool SameAccess(JsonObject row) => row.Text("tenantId") == tenant && row.Text("ownerId") == actor.PrincipalId &&
                    row.Strings("scopeIds").ToHashSet(StringComparer.Ordinal).SetEquals(document.Value.Strings("scopeIds")) && AccessPolicy.CanRead(actor, row);
                if (generation || previous.Text("documentId") != document.Value.Text("id") || previous.Text("personId") != personId ||
                    !SameAccess(previous) || document.Value.Text("personId") != personId || document.Value.Text("ownerId") != actor.PrincipalId)
                    throw new DomainException(409, "SOURCE_REVOKED");
                var oldReferences = previous["evidenceRefs"]?.Deserialize<EvidenceReference[]>(Json);
                if (oldReferences is not { Length: > 0 } || oldReferences.Length > 50000 || oldReferences.Distinct().Count() != oldReferences.Length ||
                    oldReferences.Select(r => r.DocumentVersionId).Distinct().Count() != 1 || oldReferences.Select(r => r.SourceVersion).Distinct().Count() != 1)
                    throw new DomainException(409, "SOURCE_REVOKED");
                foreach (var reference in current)
                {
                    var span = (await Read(reference.Id))?.Value;
                    var source = (await Read(reference.DocumentVersionId))?.Value;
                    if (span is null || source is null || !SameAccess(span) || !SameAccess(source)) throw new DomainException(409, "SOURCE_REVOKED");
                }
                List<string> oldText = [];
                foreach (var oldReference in oldReferences)
                {
                    var oldSpan = (await Read(oldReference.Id))?.Value;
                    var oldVersion = (await Read(oldReference.DocumentVersionId))?.Value;
                    if (oldSpan is null || oldVersion is null || oldSpan.Text("kind") != "evidenceSpan" || oldVersion.Text("kind") != "documentVersion" ||
                        !SameAccess(oldSpan) || !SameAccess(oldVersion) || oldSpan.Text("validationState") != "validated" || oldVersion.Text("status") != "ready" ||
                        oldSpan.Text("documentId") != document.Value.Text("id") || oldVersion.Text("documentId") != document.Value.Text("id") ||
                        oldSpan.Text("documentVersionId") != oldReference.DocumentVersionId || oldSpan.Number("sourceVersion") != oldReference.SourceVersion ||
                        oldVersion.Number("sourceVersion") != oldReference.SourceVersion || oldReference.SourceVersion < 1 ||
                        oldReference.SourceVersion >= document.Value.Number("activeVersion"))
                        throw new DomainException(409, "SOURCE_REVOKED");
                    oldText.Add(oldSpan.Text("text"));
                }
                if (string.Join(workbook ? "\n" : " ", oldText) != text) throw new DomainException(409, "SOURCE_REVOKED");
                value["evidenceRefs"] = Node(current);
                var auditId = Id("audit-evidence-", job.Text("id") + ":" + previous.Text("id") + ":" + version.Value.Text("id"));
                await Read(auditId);
                var audit = RecordJson.New("audit", auditId, tenant, actor.PrincipalId, document.Value.Strings("scopeIds"), clock.GetUtcNow());
                audit["action"] = "confirmed_evidence_rebound"; audit["aggregateId"] = previous.Text("id");
                audit["documentId"] = document.Value.Text("id"); audit["previousVersion"] = previous.Number("sourceVersion");
                audit["confirmationState"] = previous.Text("confirmationState");
                audit["beforeEvidenceRefs"] = Node(oldReferences); audit["afterEvidenceRefs"] = Node(current);
                SyntheticTestAccess.Mark(audit, person.Value); Write(audit);
            }
            foreach (var group in groups)
            {
                foreach (var row in group)
                {
                    expected[row.Value.Text("id")] = row.ETag;
                    if (row.Value.Text("validationState") != "validated" || row.Value.Number("sourceVersion") != document.Value.Number("activeVersion")) throw new DomainException(422, "UNGROUNDED_EXTRACTION");
                }
                var span = group.First();
                var text = string.Join(workbook ? "\n" : " ", group.Select(row => row.Value.Text("text")));
                if (text.Length > 8000) throw new DomainException(422, "WORKBOOK_SECTION_TEXT_LIMIT");
                var fragmentRefs = group.Select(row => new EvidenceReference(row.Value.Text("id"), version.Value.Text("id"), row.Value.Number("sourceVersion"))).ToArray();
                var reference = fragmentRefs[0];
                // Dates and cells stay mechanical. Only prose without a recognizable date range needs structuring.
                var workbookPeriod=workbook?WorkbookDates.Resolve(sections[group.Key],group):null;
                var period = workbookPeriod?.Period ?? ProfileExtraction.Period(text);
                period.Validate();
                string? structureRun = null;
                if (group.Count() == 1 && span.Value["location"]?["type"]?.GetValue<string>() == "paragraph" && period.Precision == "unknown")
                {
                    var structurePrompt = version.Value.Text("mediaType") == OfficeExtractor.WordMime ? WordEvidencePromptVersion : PromptVersion;
                    var structured = await structurer.StructureAsync(new(actor, job.Text("id"), structurePrompt, Retriever.TaxonomyVersion, job.Number("aggregateVersion"), [reference], []) {PipelineStage="structure:"+span.Value.Text("id")}, text, ct);
                    structureRun = structured.RunId;
                    if (structured.Status != AiStatus.Succeeded || structured.Value is null) throw Failure(structured.Status, structured.Failure);
                    // Require one current, original-source-backed selection. The Word codec fills the text locally; legacy adapters must still prove grounding.
                    if (structured.Value.Items.Length == 0 || structured.Value.Items.Any(i => string.IsNullOrWhiteSpace(i.Text) || !text.Contains(i.Text, StringComparison.Ordinal) ||
                        i.EvidenceIds.Length != 1 || i.EvidenceIds[0] != reference.Id)) throw new DomainException(422, "UNGROUNDED_EXTRACTION");
                }
                var fragmentId = Id("experience-", actor.PrincipalId + ":" + document.Value.Text("documentType") + ":" + document.Value.Text("title") + ":" +
                    group.Key);
                priorFragments.Remove(fragmentId, out var existing);
                if (!expected.ContainsKey(fragmentId)) await Read(fragmentId);
                var value = existing?.Copy() ?? RecordJson.New("experience", fragmentId, tenant, actor.PrincipalId, document.Value.Strings("scopeIds"), clock.GetUtcNow());
                var humanConfirmed = existing?.Text("confirmationState") is "self_corrected" or "self_confirmed";
                if (humanConfirmed && existing is not null)
                {
                    if (existing.Text("description") != text || !JsonNode.DeepEquals(existing["period"], Node(period)) ||
                        workbookPeriod is not null && existing.Text("periodEndState") != workbookPeriod.EndState)
                    {
                        value["correctionState"] = "conflict";
                        value["pendingAiVersion"] = document.Value.Number("sourceVersion");
                        var pending = new JsonObject { ["description"] = text, ["period"] = Node(period), ["evidenceRefs"] = Node(fragmentRefs) };
                        if (workbookPeriod is not null) SetWorkbookPeriod(pending, workbookPeriod);
                        value["pendingExtraction"] = pending;
                    }
                    else await RebindUnchangedEvidence(existing, value, text, fragmentRefs);
                }
                else
                {
                    value["description"] = text; value["period"] = Node(period); value["evidenceRefs"] = Node(fragmentRefs);
                    value["confirmationState"] = "ai_unconfirmed"; value["correctionState"] = "none"; value["pendingAiVersion"] = null;
                }
                SyntheticTestAccess.Mark(value,person.Value);
                value["importKey"] = document.Value.Text("importKey");
                value["title"] = document.Value.Text("title");
                if (workbook)
                {
                    value["workbookSectionKind"] = sections[group.Key].Kind;
                    value["workbookStructureVersion"] = document.Value.Text("workbookStructureVersion");
                    if (!humanConfirmed) SetWorkbookPeriod(value, workbookPeriod!);
                    value["skillQuotePolicy"] = WorkbookRules.CellQuotePolicy;
                }
                value["personId"] = personId; value["documentId"] = document.Value.Text("id"); value["structureRunId"] = structureRun;
                value["processingMode"] = config["Ai:Mode"] == "Mock" ? "fixture" : "live";
                value["updatedAt"] = clock.GetUtcNow();
                value["sourceVersion"] = (existing?.Number("sourceVersion") ?? 0) + 1;
                imported.Add(value);
            }
            fragments.Clear();
            foreach (var removed in priorFragments.Values)
            {
                if (removed.Text("importKey") != document.Value.Text("importKey")) fragments.Add(removed);
                else if (removed.Text("confirmationState") is "self_corrected" or "self_confirmed")
                {
                    removed["correctionState"] = "conflict";
                    removed["pendingExtraction"] = new JsonObject { ["description"] = "再取込原本から削除されています", ["removed"] = true };
                    fragments.Add(removed);
                }
                else if(generation){removed["generationSupersededBy"]=document.Value.Text("id");removed["sourceVersion"]=removed.Number("sourceVersion")+1;Write(removed);}
            }
            fragments.AddRange(imported);
        }
        if (fragments.Count == 0) throw new DomainException(422, "UNGROUNDED_EXTRACTION");
        // Each phase resolves current authority and every span, with repeated document/version
        // reads shared only while the same fence is held. No authority survives an AI wait.
        async Task<ProfileEvidenceSnapshot[]> CaptureSources(EvidenceReference[] references,string stageName,bool collectWorkbookHeaders = false)
        {
            return await PipelineDiagnostics.DuringAsync(stageName,()=>fence.PrepareThenRunAsync(tenant,
                async (reads,token)=>
                {
                    var context = new ProfileEvidenceReadContext(reads,partition,expected,config);
                    var captured = await context.CaptureAsync(actor,references,token);
                    if (collectWorkbookHeaders)
                    {
                        // A heading and the cells it governs can belong to different sections.
                        // Reuse this phase's validated reads, never sharing rows across workbooks.
                        var importedVersion = document?.Value.Text("currentVersionId");
                        foreach (var version in references.Where(r => r.DocumentVersionId != importedVersion)
                                     .Distinct().GroupBy(r => r.DocumentVersionId, StringComparer.Ordinal))
                        {
                            token.ThrowIfCancellationRequested();
                            nonSkillEvidence.UnionWith(context.NonSkillEvidenceIds(version));
                        }
                    }
                    return captured;
                },
                (captured,token)=>Task.FromResult(captured),ct));
        }
        var dependencies=await CaptureSources(fragments.SelectMany(f=>f["evidenceRefs"]!.Deserialize<EvidenceReference[]>(Json)!).ToArray(),
            "profile_dependencies", collectWorkbookHeaders: !department && !SyntheticTestAccess.IsTest(person.Value));
        var refs=dependencies.Select(s=>s.Reference).Distinct().ToArray();
        // The person-wide summary is optional. Do not truncate it or send a
        // second oversized request: the full source is in the individual sections.
        var sectionProjection = refs.Length > WorkbookRules.MaxEvidence ||
            fragments.Sum(f => (long)f.Text("description").Length + 1) - 1 > 8000;
        var combined = sectionProjection ? "" : string.Join("\n", fragments.Select(f => f.Text("description")));
        if (sectionProjection)
        {
            entity.Remove("description");
            entity.Remove("evidenceRefs");
        }
        else
        {
            entity["description"] = combined;
            entity["evidenceRefs"] = Node(refs);
        }
        entity["sourceVersion"] = entity.Number("sourceVersion") + 1;
        entity["accessVersion"] = Math.Max(1, entity.Number("accessVersion"));
        entity["activeVersion"] = entity.Number("sourceVersion");
        entity["processingMode"] = config["Ai:Mode"] == "Mock" ? "fixture" : "live";
        if (entity.Text("confirmationState") is not ("self_corrected" or "self_confirmed")) entity["confirmationState"] = "ai_unconfirmed";
        entity["totalExperienceMonths"] = ProfileExtraction.TotalMonths(fragments.Where(f => f.Text("workbookSectionKind") != "context").Select(f => f["period"]!.Deserialize<ExperiencePeriod>(Json)!));
        if (!department) entity["experienceIds"] = RecordJson.Array(fragments.Select(f => f.Text("id")));
        else
        {
            entity["summary"] = sectionProjection ? document!.Value.Text("title") : combined;
            if (sectionProjection) entity["evidenceRefs"] = Node(refs);
            entity["period"] = Node(new ExperiencePeriod(null, null, "unknown", null));
        }
        entity["correctionState"] = fragments.Any(f => f.Text("correctionState") == "conflict") ? "conflict" : "none";
        async Task<SourceRef[]> SourceRefs(EvidenceReference[] references) =>
            (await CaptureSources(references,"profile_secondary_sources")).Select(s=>s.Source).ToArray();
        var projectionIds = new List<string>();
        // Workbook sections are explicitly structured from the complete capture. This is only
        // the aggregate classification policy; source/ACL/ETag validation above and at commit stays.
        var fragmentsOnly = sectionProjection || !department && fragments.All(f => f.Text("workbookSectionKind") is "project" or "context");
        if (fragmentsOnly) { entity.Remove("classificationResultId"); entity.Remove("decisions"); }
        var projectionFragments = new List<JsonObject>(fragments);
        SpecificSkills CombinedSkills()
        {
            var parts = fragments.Select(f => f["specificSkills"]?.Deserialize<SpecificSkills>(Json) ?? SpecificSkills.NotEvaluated).ToArray();
            return parts.Any(p => p.State == "not_evaluated") ? SpecificSkills.NotEvaluated :
                parts.Any(p => p.State == "unknown") || parts.Sum(p => (p.Items?.Length ?? 0) + (p.RejectedItems?.Length ?? 0)) > 40 ? new(SpecificSkillRules.Version, "unknown", null) :
                new(SpecificSkillRules.Version, "extracted", parts.SelectMany(p => p.Items ?? []).Distinct().ToArray()) { RejectedItems = parts.SelectMany(p => p.RejectedItems ?? []).Distinct().ToArray(), GuardVersion = SpecificSkillRules.GuardVersion };
        }
        var secondaryParents = new Dictionary<string, JsonObject>();
        if (!department && config.GetValue<bool>("Profile:SecondaryWorkFragments"))
            foreach (var fragment in fragments)
            {
                var secondary = ProfileExtraction.SecondaryWorkText(fragment.Text("description"));
                if (secondary is null) continue;
                var references = fragment["evidenceRefs"]!.Deserialize<EvidenceReference[]>(Json)!;
                var sourceRefs = await SourceRefs(references);
                var grounded = references.Where(r => sourceRefs.Any(s => s.Id == r.Id && s.Text.Contains(secondary, StringComparison.Ordinal))).ToArray();
                // 本人訂正にしかない文言を原本引用として追加しない。元断片はそのまま再分類する。
                if (grounded.Length == 0) continue;
                var derived = fragment.Copy();
                derived["id"] = Id("secondary-", fragment.Text("id") + ":" + ProfileExtraction.SecondaryWorkRuleVersion);
                derived["description"] = secondary; derived["evidenceRefs"] = Node(grounded);
                projectionFragments.Add(derived); secondaryParents.Add(derived.Text("id"), fragment);
            }
        IngestionProcessor.WorkbookProgress(projectionFragments.Count, sectionProjection);
        foreach (var fragment in fragmentsOnly ? projectionFragments : projectionFragments.Append(entity))
        {
            var evidence = fragment["evidenceRefs"]!.Deserialize<EvidenceReference[]>(Json)!;
            // Synthetic workbook imports retain the contract bound to their approved budget.
            var workbookSection = fragment.Text("workbookSectionKind") is "project" or "context";
            var wordProfile = !department && !workbookSection;
            var classificationPrompt = wordProfile ? WordProfileDomainClassification.Version :
                workbookSection && !SyntheticTestAccess.IsTest(person.Value) ? WorkbookRules.DomainPrompt : PromptVersion;
            var domainQuestion = wordProfile ? WordProfileDomainClassification.Question() :
                WorkbookBatches.DomainQuestion();
            var fingerprint = Id("classification-", RecordJson.Canonical(new JsonObject { ["text"] = fragment.Text("description"), ["refs"] = Node(evidence),
                ["prompt"] = classificationPrompt, ["taxonomy"] = Retriever.TaxonomyVersion, ["mode"] = config["Ai:Mode"], ["model"] = config["Ai:Mode"] == "Mock" ? "mock-v1" : config["OpenAI:ModelId"], ["entity"] = fragment.Text("id") }));
            var saved = await Read(fingerprint);
            Decisions answer;
            if (saved is not null) answer = saved.Value["decisions"]!.Deserialize<Decisions>(Json)!;
            else
            {
                var result = await decisions.DecideAsync(new(actor, job.Text("id"), classificationPrompt, Retriever.TaxonomyVersion, entity.Number("sourceVersion"), evidence, []) { PipelineStage="classify:"+fragment.Text("id"),WorkbookSectionKind=fragment.Text("workbookSectionKind") is {Length:>0} sectionKind?sectionKind:null }, fragment.Text("description"),
                    [domainQuestion],
                    WorkbookBatches.ExperienceQuestions(fragment.Text("description")), ct);
                if (result.Status != AiStatus.Succeeded || result.Value is null) throw Failure(result.Status, result.Failure);
                answer = result.Value;
                var record = RecordJson.New("classificationResult", fingerprint, tenant, actor.PrincipalId, entity.Strings("scopeIds"), clock.GetUtcNow());
                var choice = answer.Choices["domain"];
                record["axis"] = "domain"; record["choice"] = choice.Choice; record["probabilities"] = Node(choice.Probabilities); record["confidence"] = choice.Confidence;
                record["origin"] = config["Ai:Mode"] == "Mock" ? "mock" : "ai";
                record["entityId"] = entity.Text("id"); record["unitId"] = fragment.Text("id"); record["decisions"] = Node(answer);
                record["dataVersion"] = entity.Number("sourceVersion");
                record["aiRunId"] = result.RunId; record["promptVersion"] = classificationPrompt; record["taxonomyVersion"] = Retriever.TaxonomyVersion;
                record["evidenceRefs"] = Node(evidence); record["processingMode"] = entity.Text("processingMode");
                Write(record);
            }
            fragment["classificationResultId"] = fingerprint;
            fragment["decisions"] = Node(answer);
            // A single contract for prose and all workbook cells. Technical column values are
            // already present in authoritative evidence; never promote imported hints directly.
            var qualificationsOnly = !department && fragment.Text("workbookSectionKind") == "context" && !SyntheticTestAccess.IsTest(person.Value);
            var skillPrompt = fragment.Text("skillQuotePolicy") == WorkbookRules.CellQuotePolicy ? WorkbookRules.CellSkillPrompt : SpecificSkillRules.ContextPrompt;
            var skillInputHash = Id("skills-", RecordJson.Canonical(new JsonObject {
                ["text"] = fragment["description"]!.DeepClone(), ["refs"] = Node(evidence),
                ["version"] = qualificationsOnly ? skillPrompt + ":context-qualifications" : skillPrompt,
                ["model"] = config["Ai:Mode"] == "Mock" ? "mock-v1" : config["OpenAI:ModelId"],
                ["mode"] = config["Ai:Mode"] ?? "Mock" }));
            SpecificSkills specific;
            if (fragment == entity) specific = CombinedSkills();
            else if (department || skillExtractor is null) specific = SpecificSkills.NotEvaluated;
            else if (secondaryParents.TryGetValue(fragment.Text("id"), out var parent))
            {
                // The complete source is extracted and validated first. A search-only
                // excerpt keeps its own domain classification, but never asks the model
                // to reinterpret the same skills without the surrounding context.
                var original = parent["specificSkills"]!.Deserialize<SpecificSkills>(Json)!;
                var secondaryText = fragment.Text("description");
                var sourceIds = evidence.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
                specific = original with
                {
                    Items = original.Items?.Where(item => sourceIds.Contains(item.EvidenceId) &&
                        secondaryText.Contains(item.Raw, StringComparison.Ordinal)).ToArray(),
                    RejectedItems = null
                };
            }
            else if (fragment.Text("skillInputHash") == skillInputHash && fragment["specificSkills"] is not null)
                specific = fragment["specificSkills"]!.Deserialize<SpecificSkills>(Json)!;
            else
            {
                var skillResult = await skillExtractor.ExtractSkillsAsync(new(actor, job.Text("id"), skillPrompt,
                    Retriever.TaxonomyVersion, entity.Number("sourceVersion"), evidence, []) { PipelineStage="skills:"+fragment.Text("id"),WorkbookSectionKind = fragment.Text("workbookSectionKind") is { Length: > 0 } kind ? kind : null }, fragment.Text("description"), ct);
                if (skillResult.Status != AiStatus.Succeeded || skillResult.Value is null) throw Failure(skillResult.Status, skillResult.Failure);
                specific = SpecificSkillRules.RequireContext(skillResult.Value);
                fragment["skillRunId"] = skillResult.RunId;
            }
            var unitId = Id("projection-", entity.Text("id") + ":" + entity.Number("sourceVersion") + ":" + fragment.Text("id"));
            var projection=await PipelineDiagnostics.DuringAsync("profile_projection_sources",()=>fence.PrepareThenRunAsync(tenant,async (reads,token)=>
            {
                var context=new ProfileEvidenceReadContext(reads,partition,expected,config);
                var captured=await context.CaptureAsync(actor,evidence,token);
                var sourceRefs=captured.Select(s=>s.Source).ToArray();
                specific = SpecificSkillRules.Assess(specific, sourceRefs.ToDictionary(e => e.Id, e => e.Text), fragment.Text("description"), fragment.Text("workbookSectionKind") == "context" ? "context" : entity.Text("kind"));
                // Keep full source coverage and audit runs. Apply this after validation on
                // both new and cached results, before building any profile or document view.
                if (workbookSection && !department && !SyntheticTestAccess.IsTest(person.Value))
                {
                    bool Keep(SpecificSkill skill) => !nonSkillEvidence.Contains(skill.EvidenceId) &&
                        (!qualificationsOnly || skill.Basis == "qualification");
                    var rejected = specific.RejectedItems?.Where(r => Keep(r.Item)).ToArray();
                    specific = specific with
                    {
                        Items = specific.Items?.Where(Keep).ToArray(),
                        RejectedItems = rejected is { Length: > 0 } ? rejected : null
                    };
                }
                fragment["specificSkills"] = Node(specific); fragment["skillInputHash"] = skillInputHash;
                // Knowledge is a document claim, not an assertion about someone's performed work.
                // Keep the complete current evidence for normal operator collection and review.
                if(document is not null && fragment != entity && specific.ContentTerms.Length>0)
                {
                    var contentId=Id("document-fragment-",document.Value.Text("id")+":"+document.Value.Number("sourceVersion")+":"+fragment.Text("id"));
                    await context.ReadAsync(partition,contentId,token);
                    var content=RecordJson.New("documentFragment",contentId,tenant,actor.PrincipalId,fragment.Strings("scopeIds"),clock.GetUtcNow());
                    content["documentId"]=document.Value.Text("id");content["description"]=fragment["description"]!.DeepClone();
                    content["evidenceRefs"]=Node(evidence);content["specificSkills"]=Node(specific with{Items=specific.Items?.Where(i=>i.Analysis?.ExperienceState=="content_only").ToArray()});
                    content["workbookSectionKind"]="context";content["sourceVersion"]=document.Value.Number("sourceVersion");content["activeVersion"]=document.Value.Number("activeVersion");
                    content["accessVersion"]=document.Value.Number("accessVersion");content["processingMode"]=entity.Text("processingMode");SyntheticTestAccess.Mark(content,document.Value);Write(content);
                }
                await context.ReadAsync(partition,unitId,token);
                // A source-backed plan, explicit non-execution, or qualification alone is not a work recommendation.
                bool nonPracticeOnly = specific.SearchTerms.Length == 0 &&
                    (specific.ContentTerms.Length > 0 || specific.Items is { Length: > 0 } items &&
                        items.All(item => item.Basis is "knowledge" or "qualification" or "not_experience"));
                var unit = new SearchUnit(unitId, entity.Text("id"), entity.Text("kind"), tenant, fragment.Text("id"),
                    department ? entity.Text("title") : entity.Text("displayName"), fragment.Text("description"), entity.Strings("scopeIds"), "active",
                    fragment.Text("workbookSectionKind") != "context" && !(entity.Text("kind") == "person" && nonPracticeOnly) && (department || entity["available"]!.GetValue<bool>()), Retriever.TaxonomyVersion,
                    answer.Choices.SelectMany(q => q.Value.Probabilities.Select(p => new CategoryProbability(q.Key, p.Key, p.Value))).ToArray(),
                    answer.Nouls.Select(p => new ExperienceSignal(p.Key, p.Value.YesProbability, p.Value.State switch { NoulState.Supported => "supported", NoulState.Unknown => "unknown", _ => "not_evaluated" })).ToArray(),
                    (fragment.Text("workbookSectionKind") is "project" or "context" ? specific.SearchTerms : ProfileExtraction.Terms(fragment.Text("description"))).Distinct().Order(StringComparer.Ordinal).Take(100).ToArray(),
                    sourceRefs, fragment.Text("confirmationState"))
                { SourceVersion = entity.Number("sourceVersion"), ProjectionVersion = entity.Number("sourceVersion"), AccessVersion = entity.Number("accessVersion"), ProjectionState = "ready", EvidenceRefs = evidence,
                    SpecificSkills = specific, SyntheticTest = SyntheticTestAccess.IsTest(entity), ProcessingMode = entity.Text("processingMode") };
                var prepared = Node(unit).AsObject();
                foreach (var pair in RecordJson.New("searchUnit", unitId, tenant, actor.PrincipalId, entity.Strings("scopeIds"), clock.GetUtcNow()))
                    if (!prepared.ContainsKey(pair.Key)) prepared[pair.Key] = pair.Value?.DeepClone();
                SyntheticTestAccess.Mark(prepared,entity);
                return prepared;
            },(prepared,token)=>Task.FromResult(prepared),ct));
            projection["classificationResultIds"] = RecordJson.Array([fingerprint]); Write(projection); projectionIds.Add(unitId);
            if (!department && fragment != entity && !secondaryParents.ContainsKey(fragment.Text("id"))) Write(fragment);
            IngestionProcessor.WorkbookProgress();
        }
        if (fragmentsOnly && !department) entity["specificSkills"] = Node(CombinedSkills());
        if (department)
        {
            entity["fragments"] = Node(fragments.Select(f => { var value = f.Copy(); value["kind"] = "departmentActivityFragment"; value.Remove("personId"); return value; }).ToArray());
        }
        entity["updatedAt"] = clock.GetUtcNow();
        entity["projectionIds"] = RecordJson.Array(projectionIds); Write(entity);
        if (document is not null)
        {
            if(document.Value.Text("generationParentId")!="")
            {
                entity["documentHeads"]![document.Value.Text("importKey")]=document.Value.Text("id");
                entity.Remove("pendingGenerationId");
                document.Value["generationState"]="published";document.Value["generationPublishedAt"]=clock.GetUtcNow();
                var auditId=Id("audit-generation-",document.Value.Text("id")+":published");await Read(auditId);
                var audit=RecordJson.New("audit",auditId,tenant,actor.PrincipalId,document.Value.Strings("scopeIds"),clock.GetUtcNow());
                audit["aggregateId"]=document.Value.Text("id");audit["parentDocumentId"]=document.Value.Text("generationParentId");audit["action"]="reextraction_generation_published";
                SyntheticTestAccess.Mark(audit,entity);Write(audit);
                Write(entity); // replace the already-planned value after switching the head atomically
            }
            document.Value["aiState"] = "complete"; document.Value["processingMode"] = entity.Text("processingMode"); document.Value["profileResultId"] = entity.Text("id"); Write(document.Value);
        }
        return new(tenant, expected, writes.Values.ToArray(), entity.Text("id"));
    }
    private static string WordFragmentKey(StoredRecord span)
    {
        var label = span.Value["location"]!["label"]!.GetValue<string>();
        var table = Regex.Match(label, @"^(.*?) / paragraph \d+ / table (\d+) row (\d+) cell \d+$");
        return table.Success ? $"{table.Groups[1].Value} / table {table.Groups[2].Value} row {table.Groups[3].Value}" : label;
    }
    private static DomainException Failure(AiStatus status, AiFailure? failure) => new(422, status == AiStatus.BudgetStopped ? "AI_BUDGET_STOPPED" : "AI_" + (failure?.ToString().ToUpperInvariant() ?? "FAILED"));
    public Task CommitAsync(PipelinePlan plan, RecordWrite[] extra, CancellationToken ct) => fence.RunAsync(plan.Tenant, async token =>
    {
        var partition = RecordPartition.Catalog(plan.Tenant);
        foreach (var (id, etag) in plan.Expected)
            if ((await repository.ReadAsync(partition, id, token))?.ETag != etag) throw new DomainException(409, "SOURCE_REVOKED");
        await store.CommitProfileAsync(partition, [.. plan.Writes, .. extra], token);
        return true;
    }, ct);
}
