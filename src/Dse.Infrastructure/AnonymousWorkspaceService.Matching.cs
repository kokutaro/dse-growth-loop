using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dse.Domain;

namespace Dse.Infrastructure;

public sealed partial class AnonymousWorkspaceService
{
    private sealed record InvitationScope(string ChallengeId, string ChallengeEtag, string SessionId, string Question);
    private sealed record InvitationPlan(InvitationScope Scope, InvitationProject[] Projects);
    private sealed record MatchedSource(string Id, string? ExperienceEtag, string Fingerprint);

    private string? CandidateSearchModel()
    {
        if (config["Ai:Mode"] != "Live" || !bool.TryParse(config["AiUsage:LiveOptIn"], out var live) || !live ||
            !bool.TryParse(config["AiUsage:Stopped"] ?? config["AI_STOPPED"], out var stopped) || stopped) return null;
        var id = config["OpenAI:ModelId"];
        return id == "gpt-6-luna" || id?.StartsWith("gpt-6-luna-", StringComparison.Ordinal) == true ? id : null;
    }

    private async Task<ActorAccess?> InvitablePersonAsync(ActorAccess actor, string id, JsonObject session, CancellationToken ct)
    {
        if (id == actor.PersonId) return null;
        var person = await Person(actor, id, ct);
        if (person is null || person.PrincipalId == actor.PrincipalId || !person.HasRole("member") ||
            !AccessPolicy.InScope(person, session) || !await BoundProfileAsync(actor, person, ct)) return null;
        var participation = await repository.ReadAsync(RecordPartition.Conversation(actor.TenantId, session.Text("id")),
            ConversationService.ParticipationId(id), ct);
        return participation is not null && participation.Value.Text("accessEpoch") == person.AccessEpoch ? null : person;
    }

    private JsonObject CandidateMapping(ActorAccess actor, ActorAccess person, StoredRecord challenge, string sessionId)
    {
        var row = Mapping(actor, Opaque("awt-"), "candidate", sessionId);
        row["boundPrincipalId"] = actor.PrincipalId;
        row["boundChallengeId"] = challenge.Value.Text("id");
        row["boundChallengeEtag"] = challenge.ETag;
        row["authorityToken"] = person.AuthorityToken;
        row["targetAccessEpoch"] = person.AccessEpoch;
        row["expiresAt"] = clock.GetUtcNow().AddMinutes(10);
        return row;
    }

    // Reject obvious identifiers even if an old source predates workspace input checks.
    [GeneratedRegex(@"https?://|www\.|[^\s@]+@[^\s@]+|(?:\+?\d[\d ()-]{8,}\d)|(?:19|20)\d\d[-/年]\d{1,2}|(?:sk|proj)-[A-Za-z0-9_-]{10,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrivateLiteral();
    private static bool Shareable(string value, string[] identifiers)
    {
        var normalized = value.Normalize(NormalizationForm.FormKC);
        if (string.IsNullOrWhiteSpace(normalized) || PrivateLiteral().IsMatch(normalized) ||
            AnonymousWorkspaceKnownIdentifiers.Contains(normalized, identifiers)) return false;
        try { SearchInput.RequireSafe(normalized); return true; }
        catch (ArgumentException) { return false; }
    }

    internal static InvitationFact[] InvitationFacts(SearchUnit unit, string[] identifiers)
    {
        if (unit.EntityType != "person" || unit.SyntheticTest ||
            unit.SpecificSkills is not { Version: SpecificSkillRules.Version, State: "extracted", Items: { } items }) return [];
        List<InvitationFact> facts = [];
        foreach (var skill in items)
        {
            if (skill.Analysis is not { QuoteState: "quote_verified", SubjectScope: "person" } ||
                !unit.Summary.Contains(skill.Raw, StringComparison.Ordinal) || !Shareable(skill.Raw, identifiers)) continue;
            var kind = skill switch
            {
                _ when SpecificSkillRules.IsSearchExperience(skill) => FactKind.Work,
                { Basis: "knowledge", ContentKind: "technology_list", ContextPolicy: SpecificSkillRules.ContextPolicy,
                  Analysis.ExperienceState: "content_only" } => FactKind.Technology,
                { Basis: "knowledge", ContentKind: "skill_statement", ContextPolicy: SpecificSkillRules.ContextPolicy,
                  Analysis.ExperienceState: "content_only" } => FactKind.Learning,
                _ => (FactKind?)null
            };
            if (kind is not null) facts.Add(new(skill.Raw, kind.Value, skill.EvidenceId));
        }
        // An isolated list or learning claim is never a project or a candidate.
        if (!facts.Any(x => x.Kind == FactKind.Work)) return [];
        bool hasTechnology = facts.Any(x => x.Kind == FactKind.Technology);
        return facts.Where(x => x.Kind != FactKind.Learning || hasTechnology)
            .DistinctBy(x => (SpecificSkillRules.Normalize(x.Text), x.Kind)).ToArray();
    }

    private async Task<(StoredRecord Challenge, JsonObject Session)> InvitationRoomAsync(
        ActorAccess actor, string challengeId, CancellationToken ct)
    {
        Member(actor);
        await new AuthorityProvider(repository, config).RequireAsync(actor, ct);
        var room = await ResolveChallengeAsync(actor, challengeId, ct);
        if (room.Challenge.Value.Text("ownerId") != actor.PrincipalId ||
            room.Session.Value.Text("ownerId") != actor.PrincipalId) throw new DomainException(403, "FORBIDDEN");
        var session = await chat.SessionAsync(actor, room.Session.Value.Text("id"), ct);
        if (session.Value.Text("status") != "open") throw new DomainException(409, "INVALID_TRANSITION");
        if (session.Value.Text("challengeId") != room.Challenge.Value.Text("id"))
            throw new DomainException(409, "SOURCE_REVOKED");
        return (room.Challenge, session.Value);
    }

    private async Task<InvitationPlan> PlanInvitationsAsync(ActorAccess actor, string challengeId, CancellationToken ct)
    {
        using var budget = new SearchBudget();
        var (challenge, session) = await InvitationRoomAsync(actor, challengeId, ct);
        var question = challenge.Value.Text("title") + "\n" + challenge.Value.Text("summary");
        await FreeInputAsync(actor, [question], null, ct);
        var scope = new InvitationScope(challengeId, challenge.ETag, session.Text("id"), question);
        List<InvitationProject> projects = [];
        var phase = guard.ForReadPhase(out var validatedReads);
        Dictionary<string, ActorAccess?> people = new(StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { actor.PersonId, actor.PrincipalId, actor.TenantId };
        List<(ValidatedSource Source, ActorAccess Person)> permitted = [];
        await foreach (var page in projections.BrowseInvitationPagesAsync(actor.Search, ct))
        foreach (var raw in page)
        {
            if (raw.EntityId == actor.PersonId || raw.EntityType != "person" || raw.SyntheticTest ||
                raw.SpecificSkills?.Items is not { Length: > 0 }) continue;
            var source = await phase.ValidateAsync(actor, raw, ct);
            if (source is null || source.Unit.SyntheticTest) continue;
            if (!people.TryGetValue(raw.EntityId, out var person))
            {
                person = await InvitablePersonAsync(actor, raw.EntityId, session, ct);
                people.Add(raw.EntityId, person);
                if (person is not null) known.Add(person.PrincipalId);
            }
            if (person is not null) permitted.Add((source, person));
        }

        foreach (var id in people.Keys.Append(actor.PersonId))
        {
            known.Add(id);
            var profile = await repository.ReadAsync(Catalog(actor),id,ct);
            if (profile?.Value.Text("displayName") is { Length: > 1 } name) known.Add(name.Normalize(NormalizationForm.FormKC));
        }
        var identifiers = known.ToArray();
        if (!Shareable(question, identifiers)) throw new DomainException(422, "IDENTIFYING_CONTENT");
        foreach (var (source, person) in permitted)
        {
            var unit = source.Unit;
            var facts = InvitationFacts(unit, identifiers);
            if (facts.Length == 0) continue;
            var stored = await repository.ReadAsync(Catalog(actor), unit.UnitId, ct);
            var fragment = stored?.Value;
            if (fragment is not null && (fragment.Text("kind") != "experience" ||
                fragment.Text("personId") != person.PersonId || fragment.Text("ownerId") != person.PrincipalId ||
                fragment.Text("workbookSectionKind") == "context" || SyntheticTestAccess.IsTest(fragment))) continue;
            var period = fragment?.Text("periodState") == "source_precision_review" ? null
                : fragment?["period"]?.Deserialize<ExperiencePeriod>(Json);
            var role = fragment?.Text("role");
            if (string.IsNullOrWhiteSpace(role) && fragment?.Text("workbookSectionKind") == "project" &&
                fragment.Text("correctionState") == "none" && unit.EvidenceRefs is { Length: > 0 } references &&
                references.All(r => r.DocumentVersionId == references[0].DocumentVersionId))
            {
                // Use only this validated unit's cells from the same fenced read phase.
                // This also covers workbooks imported before role support was added.
                List<StoredRecord> spans = [];
                foreach (var reference in references)
                    spans.Add(await validatedReads.ReadAsync(Catalog(actor), reference.Id, ct)
                        ?? throw new DomainException(409, "SOURCE_REVOKED"));
                role = WorkbookBatches.ProjectRole(spans);
            }
            projects.Add(new(unit,source.Snapshots,stored?.ETag,person.AuthorityToken,person.AccessEpoch,
                role,period,fragment?.Text("periodEndState") == "ongoing",facts));
        }
        return new(scope, projects.OrderBy(p => p.Unit.Id, StringComparer.Ordinal).ToArray());
    }

    private static string SourceFingerprint(SearchUnit unit) =>
        ConversationService.Hash(RecordJson.Canonical(AiCodecs.Node(unit)));

    // All calls are made under a fresh tenant fence. There is no lease across a model response.
    private async Task<StoredRecord> RevalidateAsync(ActorAccess actor, InvitationScope scope,
        IEnumerable<InvitationProject> projects, CancellationToken ct)
    {
        if (CandidateSearchModel() is null) throw new DomainException(409,"CANDIDATE_AI_DISABLED");
        using var budget = new SearchBudget();
        var (challenge, session) = await InvitationRoomAsync(actor, scope.ChallengeId, ct);
        if (challenge.ETag != scope.ChallengeEtag || session.Text("id") != scope.SessionId)
            throw new DomainException(409, "SOURCE_REVOKED");
        var phase = guard.ForReadPhase();
        foreach (var group in projects.GroupBy(p => p.Unit.EntityId))
        {
            var person = await InvitablePersonAsync(actor, group.Key, session, ct);
            if (person is null) throw new DomainException(409, "SOURCE_REVOKED");
            foreach (var project in group)
            {
                if (person.AuthorityToken != project.AuthorityToken || person.AccessEpoch != project.AccessEpoch)
                    throw new DomainException(409, "SOURCE_REVOKED");
                var validated = await phase.RequireAsync(actor, project.Unit, ct);
                var fragment = await repository.ReadAsync(Catalog(actor), project.Unit.UnitId, ct);
                if (fragment?.ETag != project.ExperienceEtag || SourceFingerprint(validated.Unit) != SourceFingerprint(project.Unit))
                    throw new DomainException(409, "SOURCE_REVOKED");
            }
        }
        return challenge;
    }

    // Re-resolve every supporting unit immediately before an invitation. The operation
    // token contains only private references and hashes, never a copy of the workbook.
    private async Task<string> RequireInvitationSourcesAsync(ActorAccess actor, JsonObject row, CancellationToken ct)
    {
        var id = row.Text("boundPersonId");
        var required = row["matchedUnits"]!.Deserialize<MatchedSource[]>(Json)!.ToDictionary(u => u.Id);
        if (required.Count == 0 || string.IsNullOrEmpty(id)) throw new DomainException(409,"SOURCE_REVOKED");
        var phase = guard.ForReadPhase();
        using var budget = new SearchBudget();
        await foreach (var page in projections.BrowseInvitationPagesAsync(actor.Search, ct))
        foreach (var unit in page)
        {
            if (unit.EntityId != id || !required.Remove(unit.Id, out var expected)) continue;
            var source = await phase.RequireAsync(actor,unit,ct);
            var fragment = await repository.ReadAsync(Catalog(actor), unit.UnitId, ct);
            if (SourceFingerprint(source.Unit) != expected.Fingerprint || expected.ExperienceEtag != fragment?.ETag)
                throw new DomainException(409,"SOURCE_REVOKED");
            if (required.Count == 0) return id;
        }
        throw new DomainException(409,"SOURCE_REVOKED");
    }

    private static AnonymousMatchSummary PublicSummary(RankedCollaborator candidate, string question,
        ProjectMatch[] evidence)
    {
        // Show only a topic already present in the caller's question. Model output and
        // the source text itself are never used as display strings.
        var topic = SkillTokens().Matches(question.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
            .Select(m => m.Value.TrimEnd('.')).Where(t => t.Length is >= 2 and <= 36 && t.Any(char.IsLetter))
            .FirstOrDefault(t => evidence.Any(x => SkillTextMatch.Matches(x.TopicEvidence,t)));
        if (topic is not null)
        {
            var normalized = question.Normalize(NormalizationForm.FormKC);
            var start = normalized.IndexOf(topic, StringComparison.OrdinalIgnoreCase);
            topic = start >= 0 ? normalized.Substring(start, topic.Length) : null;
        }
        var strength = candidate.Match switch
        {
            InvitationMatch.Direct => "direct", InvitationMatch.Related => "related",
            InvitationMatch.Inferred => "inferred", _ => "listed"
        };
        var role = candidate.Role switch
        {
            WorkRole.Lead => "lead", WorkRole.Contributor => "contributor",
            WorkRole.Assisted => "assisted", _ => "unknown"
        };
        var period = candidate.Months switch
        {
            >= 24 => "twoYearsPlus", >= 12 => "oneToTwoYears", >= 6 => "sixToTwelveMonths",
            >= 3 => "threeToSixMonths", >= 1 => "underThreeMonths", _ => "unknown"
        };
        var activity = candidate.Role == WorkRole.Unknown ? null : evidence
            .Where(x => x.Match.Role == candidate.Role)
            .Select(x => InvitationRanking.ActivityOf(x.Work)).FirstOrDefault(a => a is not null);
        var summary = new AnonymousMatchSummary(strength, role, period, topic) { Activity = activity };
        if (candidate.Match != InvitationMatch.Inferred) return summary;
        List<string> support = ["projectWork"];
        if (candidate.Support.HasFlag(PracticeSupport.AcquiredSkill)) support.Add("acquiredSkill");
        if (candidate.Support.HasFlag(PracticeSupport.MultipleProjects)) support.Add("multipleProjects");
        return summary with { Confidence = support.Count > 1 ? "high" : "moderate", Support = support.ToArray() };
    }

    public async Task SearchAndConsumeCandidatesAsync(ActorAccess actor, string challengeId, AiService ai,
        Func<AnonymousCandidateResults, CancellationToken, Task> consume, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (CandidateSearchModel() is null) throw new DomainException(409,"CANDIDATE_AI_DISABLED");
        // Only these bounded phases use the access fence. Client cancellation between
        // phases must not leave a half-written mapping or an orphaned tenant lock.
        var plan = await fence.BeforeEffectsAsync(actor.TenantId,
            token => PlanInvitationsAsync(actor,challengeId,token),CancellationToken.None);
        var limits = AiLimits.Read(config);
        var model = AiModel.Read(config,limits.OutputTokens);
        var batches = InvitationBatch.Plan(plan.Scope.Question, plan.Projects, model, limits);
        var jobId = Opaque("invitation-search-");
        List<(InvitationProject Project, InvitationDecision Decision)> decisions = [];
        int fresh = 0;
        foreach (var batch in batches)
        {
            ct.ThrowIfCancellationRequested();
            var result = await ai.MatchInvitationAsync(actor,jobId,plan.Scope.ChallengeEtag,batch,
                token => RevalidateAsync(actor,plan.Scope,batch.Projects,token),ct);
            ct.ThrowIfCancellationRequested();
            if (result is { Status: AiStatus.BudgetStopped, Failure: AiFailure.Busy })
                throw new DomainException(503, "CANDIDATE_AI_BUSY");
            if (result.Status != AiStatus.Succeeded || result.Value is null || result.Value.Length != batch.Projects.Length)
                throw new DomainException(503,"CANDIDATE_AI_FAILED");
            if (!result.Cached) fresh++;
            for (int i = 0; i < batch.Projects.Length; i++)
                decisions.Add((batch.Projects[i], result.Value[i]));
        }

        var matches = CombineDecisions(plan.Scope.Question, decisions);
        var ranked = InvitationRanking.Rank(matches.Select(x => x.Match),
            DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(9)).Date));
        var sources = plan.Projects.ToDictionary(p => p.Unit.Id, StringComparer.Ordinal);
        var mode = batches.Length == 0 ? "noSources" : fresh == 0 ? "cached" : fresh == batches.Length ? "openai" : "mixed";
        ct.ThrowIfCancellationRequested();
        await fence.BeforeEffectsAsync(actor.TenantId, token => chat.LockedAsync(actor,plan.Scope.SessionId,async () =>
        {
            var challenge = await RevalidateAsync(actor,plan.Scope,plan.Projects,token);
            if (ct.IsCancellationRequested) return false;
            List<AnonymousWorkspaceCandidate> response = [];
            List<RecordWrite> writes = [];
            foreach (var candidate in ranked.Take(10))
            {
                var person = await Person(actor,candidate.PersonId,token) ?? throw new DomainException(409,"SOURCE_REVOKED");
                var row = CandidateMapping(actor,person,challenge,plan.Scope.SessionId);
                row["boundPersonId"] = person.PersonId;
                row["matchedUnits"] = AiCodecs.Node(candidate.Sources.Select(unit =>
                    new MatchedSource(unit.Id,sources[unit.Id].ExperienceEtag,SourceFingerprint(unit))));
                writes.Add(RecordWrite.Create(row));
                var facts = matches.Where(x => x.Match.Match == candidate.Match &&
                    candidate.Sources.Any(u => u.Id == x.Match.Unit.Id)).ToArray();
                var summary = PublicSummary(candidate,plan.Scope.Question,facts);
                response.Add(new(row.Text("id"),"協力候補" + (response.Count + 1),
                    candidate.Match switch
                    {
                        InvitationMatch.Listed => ["technologyList"], InvitationMatch.Inferred => ["inferredPractice"],
                        _ => ["semanticPractice"]
                    }) { Match = summary });
            }
            if (writes.Count > 0) await repository.CommitAsync(Catalog(actor),writes,token);
            if (ct.IsCancellationRequested) return false;
            try { await consume(new(response.ToArray(),mode),token); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
            return true;
        },token),CancellationToken.None);
    }
}
