using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dse.Domain;
using Microsoft.Extensions.Configuration;

namespace Dse.Infrastructure;

public sealed record PipelinePlan(string Tenant, Dictionary<string, string?> Expected, RecordWrite[] Writes, string ResultId);

// Bounded atomic publication: no row becomes searchable until the complete generation commits.
// Oversized inputs are held for review rather than silently truncating their experiences.
public sealed class ProfilePipeline(IPrimaryRepository repository, IRecordStore store, AccessFence fence, ITextStructurer structurer,
    IDecisionProvider decisions, IdentityResolver identities, IConfiguration config, TimeProvider clock, IConcreteSkillExtractor? skillExtractor = null, IWorkbookStructurer? workbookStructurer = null)
{
    public const int MaxFragments = 20;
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
            var touched = new HashSet<string>();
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
                // Capture is complete even when AI capacity cannot cover it. Never silently sample cells.
                if (spans.Count > WorkbookRules.MaxEvidence) throw new DomainException(422, "WORKBOOK_AI_EVIDENCE_LIMIT");
                if (spans.Sum(s => s.Value.Text("text").Length + 1) > 8000) throw new DomainException(422, "WORKBOOK_PROFILE_TEXT_LIMIT");
                var references = spans.Select(r => new EvidenceReference(r.Value.Text("id"), version.Value.Text("id"), r.Value.Number("sourceVersion"))).ToArray();
                foreach (var spanRow in spans)
                {
                    expected[spanRow.Value.Text("id")] = spanRow.ETag;
                    if (spanRow.Value.Text("validationState") != "validated" || spanRow.Value.Number("sourceVersion") != document.Value.Number("activeVersion"))
                        throw new DomainException(422, "UNGROUNDED_EXTRACTION");
                }
                var workbookAi = workbookStructurer ?? structurer as IWorkbookStructurer ?? throw new DomainException(422, "WORKBOOK_STRUCTURER_UNAVAILABLE");
                var structured = await workbookAi.StructureWorkbookAsync(new(actor, job.Text("id"), WorkbookRules.Version, Retriever.TaxonomyVersion,
                    job.Number("aggregateVersion"), references, []) {PipelineStage="structure-workbook"}, ct);
                if (structured.Status != AiStatus.Succeeded || structured.Value is null) throw Failure(structured.Status, structured.Failure);
                try { WorkbookRules.Validate(structured.Value, references.Select(r => r.Id).ToArray(), SyntheticTestAccess.IsTest(document.Value)); }
                catch (ArgumentException) { throw new DomainException(422, "WORKBOOK_STRUCTURE_COVERAGE"); }
                foreach (var section in structured.Value.Sections)
                    sections.Add(section.EvidenceIds.Order(StringComparer.Ordinal).First(), section);
                document.Value["workbookStructure"] = Node(structured.Value);
                document.Value["workbookStructureRunId"] = structured.RunId;
                document.Value["workbookStructureVersion"] = WorkbookRules.Version;
            }
            var groupByEvidence = sections.SelectMany(s => s.Value.EvidenceIds.Select(id => (id, key:s.Key))).ToDictionary(p => p.id, p => p.key);
            var groups = spans.OrderBy(x => x.Value.Text("id"), StringComparer.Ordinal)
                .GroupBy(s => workbook ? groupByEvidence[s.Value.Text("id")] : WordFragmentKey(s)).ToArray();
            if (groups.Length > MaxFragments) throw new DomainException(422, "PROFILE_FRAGMENT_LIMIT");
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
                touched.Add(fragmentId);
                var existing = department ? null : fragments.Find(x => x.Text("id") == fragmentId);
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
                    value["workbookStructureVersion"] = WorkbookRules.Version;
                    if (!humanConfirmed) SetWorkbookPeriod(value, workbookPeriod!);
                    value["skillQuotePolicy"] = WorkbookRules.CellQuotePolicy;
                }
                value["personId"] = personId; value["documentId"] = document.Value.Text("id"); value["structureRunId"] = structureRun;
                value["processingMode"] = config["Ai:Mode"] == "Mock" ? "fixture" : "live";
                value["updatedAt"] = clock.GetUtcNow();
                value["sourceVersion"] = (existing?.Number("sourceVersion") ?? 0) + 1;
                fragments.RemoveAll(x => x.Text("id") == fragmentId); fragments.Add(value);
            }
            foreach (var removed in fragments.Where(f => f.Text("importKey") == document.Value.Text("importKey") && !touched.Contains(f.Text("id"))).ToArray())
            {
                if (removed.Text("confirmationState") is "self_corrected" or "self_confirmed")
                {
                    removed["correctionState"] = "conflict";
                    removed["pendingExtraction"] = new JsonObject { ["description"] = "再取込原本から削除されています", ["removed"] = true };
                }
                else
                {
                    if(generation){removed["generationSupersededBy"]=document.Value.Text("id");removed["sourceVersion"]=removed.Number("sourceVersion")+1;Write(removed);}
                    fragments.Remove(removed);
                }
            }
        }
        if (fragments.Count is 0 or > MaxFragments) throw new DomainException(422, "PROFILE_FRAGMENT_LIMIT");
        // Each phase resolves current authority and every span, with repeated document/version
        // reads shared only while the same fence is held. No authority survives an AI wait.
        async Task<ProfileEvidenceSnapshot[]> CaptureSources(EvidenceReference[] references,string stageName)
        {
            return await PipelineDiagnostics.DuringAsync(stageName,()=>fence.PrepareThenRunAsync(tenant,
                (reads,token)=>new ProfileEvidenceReadContext(reads,partition,expected,config).CaptureAsync(actor,references,token),
                (captured,token)=>Task.FromResult(captured),ct));
        }
        var dependencies=await CaptureSources(fragments.SelectMany(f=>f["evidenceRefs"]!.Deserialize<EvidenceReference[]>(Json)!).ToArray(),"profile_dependencies");
        var refs=dependencies.Select(s=>s.Reference).Distinct().ToArray();
        var combined = string.Join("\n", fragments.Select(f => f.Text("description")));
        if (combined.Length > 8000) throw new DomainException(422, "PROFILE_TEXT_LIMIT");
        entity["description"] = combined;
        entity["evidenceRefs"] = Node(refs);
        entity["sourceVersion"] = entity.Number("sourceVersion") + 1;
        entity["accessVersion"] = Math.Max(1, entity.Number("accessVersion"));
        entity["activeVersion"] = entity.Number("sourceVersion");
        entity["processingMode"] = config["Ai:Mode"] == "Mock" ? "fixture" : "live";
        if (entity.Text("confirmationState") is not ("self_corrected" or "self_confirmed")) entity["confirmationState"] = "ai_unconfirmed";
        entity["totalExperienceMonths"] = ProfileExtraction.TotalMonths(fragments.Where(f => f.Text("workbookSectionKind") != "context").Select(f => f["period"]!.Deserialize<ExperiencePeriod>(Json)!));
        if (!department) entity["experienceIds"] = RecordJson.Array(fragments.Select(f => f.Text("id")));
        else { entity["summary"] = combined; entity["period"] = Node(new ExperiencePeriod(null, null, "unknown", null)); }
        entity["correctionState"] = fragments.Any(f => f.Text("correctionState") == "conflict") ? "conflict" : "none";
        async Task<SourceRef[]> SourceRefs(EvidenceReference[] references) =>
            (await CaptureSources(references,"profile_secondary_sources")).Select(s=>s.Source).ToArray();
        var projectionIds = new List<string>();
        // Workbook sections are explicitly structured from the complete capture. This is only
        // the aggregate classification policy; source/ACL/ETag validation above and at commit stays.
        var workbookOnly = !department && fragments.All(f => f.Text("workbookSectionKind") is "project" or "context");
        if (workbookOnly) { entity.Remove("classificationResultId"); entity.Remove("decisions"); }
        var projectionFragments = new List<JsonObject>(fragments);
        SpecificSkills CombinedSkills()
        {
            var parts = projectionFragments.Select(f => f["specificSkills"]?.Deserialize<SpecificSkills>(Json) ?? SpecificSkills.NotEvaluated).ToArray();
            return parts.Any(p => p.State == "not_evaluated") ? SpecificSkills.NotEvaluated :
                parts.Any(p => p.State == "unknown") || parts.Sum(p => (p.Items?.Length ?? 0) + (p.RejectedItems?.Length ?? 0)) > 40 ? new(SpecificSkillRules.Version, "unknown", null) :
                new(SpecificSkillRules.Version, "extracted", parts.SelectMany(p => p.Items ?? []).Distinct().ToArray()) { RejectedItems = parts.SelectMany(p => p.RejectedItems ?? []).Distinct().ToArray(), GuardVersion = SpecificSkillRules.GuardVersion };
        }
        var searchOnlyIds = new HashSet<string>();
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
                projectionFragments.Add(derived); searchOnlyIds.Add(derived.Text("id"));
            }
        // 正本の月数・訂正対象は増やさず、検索断片だけを上限内で追加する。
        if (projectionFragments.Count > MaxFragments) throw new DomainException(422, "PROFILE_FRAGMENT_LIMIT");
        foreach (var fragment in workbookOnly ? projectionFragments : projectionFragments.Append(entity))
        {
            var evidence = fragment["evidenceRefs"]!.Deserialize<EvidenceReference[]>(Json)!;
            // Word-backed personal fragments and their person aggregate share this domain boundary.
            // Workbook sections and department reports keep their explicitly budgeted legacy prompt.
            bool wordProfile = !department && fragment.Text("workbookSectionKind") is not ("project" or "context");
            var classificationPrompt = wordProfile ? WordProfileDomainClassification.Version : PromptVersion;
            var domainQuestion = wordProfile ? WordProfileDomainClassification.Question() :
                new ChoiceQuestion("domain", "state.textの経験分野を分類。根拠は訂正前の場合もある。Probabilityは年数・熟練度ではない。", ProfileExtraction.Domains);
            var fingerprint = Id("classification-", RecordJson.Canonical(new JsonObject { ["text"] = fragment.Text("description"), ["refs"] = Node(evidence),
                ["prompt"] = classificationPrompt, ["taxonomy"] = Retriever.TaxonomyVersion, ["mode"] = config["Ai:Mode"], ["model"] = config["Jev:Model"] ?? "mock-v1", ["entity"] = fragment.Text("id") }));
            var saved = await Read(fingerprint);
            Decisions answer;
            if (saved is not null) answer = saved.Value["decisions"]!.Deserialize<Decisions>(Json)!;
            else
            {
                var result = await decisions.DecideAsync(new(actor, job.Text("id"), classificationPrompt, Retriever.TaxonomyVersion, entity.Number("sourceVersion"), evidence, []) { PipelineStage="classify:"+fragment.Text("id"),WorkbookSectionKind=fragment.Text("workbookSectionKind") is {Length:>0} sectionKind?sectionKind:null }, fragment.Text("description"),
                    [domainQuestion],
                    ProfileExtraction.Domains.Concat(new[] { new KeyValuePair<string, string>("handover", "引き継ぎ") }).Select(p => new NoulQuestion(p.Key, p.Value + "の経験がstate.textに明記されているか。根拠は本人訂正前の場合もある。", ProfileExtraction.HasDomainEvidence(fragment.Text("description"), p.Key))).ToArray(), ct);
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
            var skillInputHash = Id("skills-", RecordJson.Canonical(new JsonObject {
                ["text"] = fragment["description"]!.DeepClone(), ["refs"] = Node(evidence),
                ["version"] = fragment.Text("skillQuotePolicy") == WorkbookRules.CellQuotePolicy ? WorkbookRules.CellSkillPrompt : SpecificSkillRules.ContextPrompt, ["model"] = config["Foundry:ModelId"] ?? "mock-v1",
                ["mode"] = config["Ai:Mode"] ?? "Mock" }));
            SpecificSkills specific;
            if (fragment == entity) specific = CombinedSkills();
            else if (department || skillExtractor is null) specific = SpecificSkills.NotEvaluated;
            else if (fragment.Text("skillInputHash") == skillInputHash && fragment["specificSkills"] is not null)
                specific = fragment["specificSkills"]!.Deserialize<SpecificSkills>(Json)!;
            else
            {
                var skillResult = await skillExtractor.ExtractSkillsAsync(new(actor, job.Text("id"), fragment.Text("skillQuotePolicy") == WorkbookRules.CellQuotePolicy ? WorkbookRules.CellSkillPrompt : SpecificSkillRules.ContextPrompt,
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
            if (!department && fragment != entity && !searchOnlyIds.Contains(fragment.Text("id"))) Write(fragment);
        }
        if (workbookOnly) entity["specificSkills"] = Node(CombinedSkills());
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
        await store.CommitAsync(partition, [.. plan.Writes, .. extra], token);
        return true;
    }, ct);
}
