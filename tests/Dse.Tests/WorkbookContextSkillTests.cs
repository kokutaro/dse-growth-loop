using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Dse.Tests;

public sealed class WorkbookContextSkillTests
{
    private const string Context = "記入例：Gitで変更を管理した。未実施の業務も記入。";
    private const string Qualification = "架空検定二級";
    private const string Project = "配管の検査記録を作成した。";

    private sealed class Extractor : IConcreteSkillExtractor
    {
        public List<string> Calls { get; } = [];

        public static SpecificSkills Candidates(string text, string id)
        {
            SpecificSkill Skill(string raw, string basis, string kind = "skill_statement") =>
                new(raw, null, id, text) { Basis = basis, ContentKind = kind };
            if (text == Project) return new(SpecificSkillRules.Version, "extracted", [Skill(Project, "experience")]);
            var items = new List<SpecificSkill>
            {
                Skill("Git", "knowledge", "technology_list"),
                Skill("変更を管理した", "experience"),
                Skill("未実施の業務", "not_experience"),
                Skill("記入", "uncertain"),
                Skill("記入例", "knowledge", "context")
            };
            if (text.Contains(Qualification, StringComparison.Ordinal))
            {
                items.Add(Skill(Qualification, "qualification"));
                items.Add(Skill("原文にない資格", "qualification"));
            }
            return new(SpecificSkillRules.Version, "extracted", items.ToArray());
        }

        public Task<AiResult<SpecificSkills>> ExtractSkillsAsync(AiContext context, string text, CancellationToken ct)
        {
            Calls.Add(context.WorkbookSectionKind!);
            return Task.FromResult(new AiResult<SpecificSkills>(AiStatus.Succeeded,
                Candidates(text, Assert.Single(context.Evidence).Id), "fixture-" + context.WorkbookSectionKind, null));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Context_is_processed_and_audited_but_only_qualifications_survive_ingestion_and_reprojection(bool hasQualification)
    {
        using var h = new IngestionHarness();
        var text = hasQualification ? Context + "本人取得資格：" + Qualification : Context;
        var sheet = $"""
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
              <row r="1"><c r="A1" t="inlineStr"><is><t>{text}</t></is></c></row>
              <row r="2"><c r="A2" t="inlineStr"><is><t>{Project}</t></is></c></row>
            </sheetData></worksheet>
            """;
        var upload = await h.Upload(bytes: OfficeFixtures.Package(true, sheet), excel: true);
        Assert.True(await h.Processor.RunOnceAsync(default));
        var catalog = RecordPartition.Catalog("demo");
        async Task<StoredRecord> Read(string id) => (await h.Repo.ReadAsync(catalog, id, default))!;
        var doc = (await Read(upload.Body!.AsObject().Text("documentId"))).Value;
        var spans = await h.Repo.QueryAsync(catalog, "evidenceSpan", "documentId", doc.Text("id"), 100, null, default);
        var contextId = Assert.Single(spans.Items, s => s.Value.Text("text") == text).Value.Text("id");
        var ai = new PipelineAi { WorkbookFactory = c => new(c.Evidence.Select(e =>
            new WorkbookSection(e.Id == contextId ? "context" : "project", [e.Id])).ToArray()) };
        var extractor = new Extractor();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Data:Mode"] = "Demo", ["Ai:Mode"] = "Mock" }).Build();
        var pipeline = new ProfilePipeline(h.Repo, h.Store, new(h.Repo), ai, ai, new(config), config, h.Clock, extractor);
        async Task<PipelinePlan> Publish(JsonObject source, string operation)
        {
            var plan = await pipeline.BuildAsync(Jobs.Create(source, operation, h.Clock.GetUtcNow()), default);
            await pipeline.CommitAsync(plan, [], default);
            return plan;
        }

        void Check(PipelinePlan plan)
        {
            Assert.Equal(2, ai.Calls);
            Assert.Equal(new[] { "context", "project" }, extractor.Calls.Order(StringComparer.Ordinal));
            Assert.DoesNotContain(plan.Writes, w => w.Value.Text("kind") == "documentFragment");
            var row = Assert.Single(plan.Writes, w => w.Value.Text("workbookSectionKind") == "context").Value;
            Assert.Equal(text, row.Text("description"));
            Assert.Equal(contextId, Assert.Single(row["evidenceRefs"]!.AsArray())!.AsObject().Text("id"));
            Assert.NotNull(row["classificationResultId"]);
            Assert.Equal("fixture-context", row.Text("skillRunId"));
            var unit = Assert.Single(plan.Writes, w => w.Value.Text("unitId") == row.Text("id") && w.Value.Text("kind") == "searchUnit").Value;
            Assert.False(unit["available"]!.GetValue<bool>());
            var person = Assert.Single(plan.Writes, w => w.Value.Text("kind") == "person").Value;
            foreach (var record in new[] { row, unit, person })
            {
                var skills = record["specificSkills"]!.Deserialize<SpecificSkills>(ProjectionRules.Json)!;
                Assert.Equal("extracted", skills.State);
                var items = skills.Items!;
                if (record == person)
                {
                    Assert.Equal([Project], skills.SearchTerms);
                    items = items.Where(i => i.Raw != Project).ToArray();
                }
                else Assert.Empty(skills.SearchTerms);
                Assert.Empty(skills.ContentTerms);
                if (!hasQualification)
                {
                    Assert.Empty(items);
                    Assert.Empty(skills.RejectedItems ?? []);
                    continue;
                }
                var qualification = Assert.Single(items);
                Assert.Equal("qualification", qualification.Basis);
                Assert.Equal(Qualification, qualification.Raw);
                Assert.Equal(text, qualification.Quote);
                Assert.Equal(contextId, qualification.EvidenceId);
                Assert.Equal("raw_not_in_quote", Assert.Single(skills.RejectedItems!).Reason);
            }
        }

        var first = await Publish(doc, "enrichment");
        Check(first);
        // Simulate stored unfiltered results with a matching cache key.
        var original = await Read(Assert.Single(first.Writes, w => w.Value.Text("workbookSectionKind") == "context").Value.Text("id"));
        var cached = SpecificSkillRules.RequireContext(Extractor.Candidates(text, contextId));
        original.Value["specificSkills"] = JsonSerializer.SerializeToNode(SpecificSkillRules.Assess(cached,
            new Dictionary<string, string> { [contextId] = text }, text, "context"), ProjectionRules.Json);
        await h.Store.CommitAsync(catalog, [RecordWrite.Replace(original.Value, original.ETag)], default);
        var currentPerson = (await Read(IdentityResolver.Demo.PersonId)).Value;
        Check(await Publish(currentPerson, "projection"));
    }

    [Fact]
    public async Task Reprojection_applies_a_separate_example_heading_only_within_its_own_workbook()
    {
        using var h = new IngestionHarness();
        var catalog = RecordPartition.Catalog("demo");
        async Task<StoredRecord> Read(string id) => (await h.Repo.ReadAsync(catalog, id, default))!;
        string? headerId = null;
        var ai = new PipelineAi { WorkbookFactory = c => new(c.Evidence.Select(e =>
            new WorkbookSection(e.Id == headerId ? "context" : "project", [e.Id])).ToArray()) };
        var extractor = new Extractor();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Data:Mode"] = "Demo", ["Ai:Mode"] = "Mock" }).Build();
        var pipeline = new ProfilePipeline(h.Repo, h.Store, new(h.Repo), ai, ai, new(config), config, h.Clock, extractor);
        async Task<string> Import(string title, string key, bool example)
        {
            var header = example ? """<c r="A1" t="inlineStr"><is><t>記入例</t></is></c>""" : "";
            var sheet = $"""
                <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
                  <row r="1">{header}<c r="B1" t="inlineStr"><is><t>{Project}</t></is></c></row>
                </sheetData></worksheet>
                """;
            var upload = await h.Uploads.UploadAsync(IdentityResolver.Demo, title, "profile", "dummy.xlsx",
                OfficeExtractor.ExcelMime, OfficeFixtures.Package(true, sheet), key, default);
            Assert.True(await h.Processor.RunOnceAsync(default));
            var doc = (await Read(upload.Body!.AsObject().Text("documentId"))).Value;
            if (example)
            {
                var spans = await h.Repo.QueryAsync(catalog, "evidenceSpan", "documentId", doc.Text("id"), 100, null, default);
                headerId = Assert.Single(spans.Items, s => s.Value.Text("text") == "記入例").Value.Text("id");
            }
            var plan = await pipeline.BuildAsync(Jobs.Create(doc, "enrichment", h.Clock.GetUtcNow()), default);
            await pipeline.CommitAsync(plan, [], default);
            var row = Assert.Single(plan.Writes, w => w.Value.Text("kind") == "experience" &&
                w.Value.Text("documentId") == doc.Text("id") && w.Value.Text("description") == Project).Value;
            var terms = row["specificSkills"]!.Deserialize<SpecificSkills>(ProjectionRules.Json)!.SearchTerms;
            if (example) Assert.Empty(terms);
            else Assert.Equal([Project], terms);
            return row.Text("id");
        }
        var sample = await Import("架空の書式", "workbook-example", true);
        var actual = await Import("架空の職歴", "workbook-project", false);
        // Force a fresh extraction of the misleading example body without its heading.
        var stale = await Read(sample);
        stale.Value.Remove("skillInputHash");
        await h.Store.CommitAsync(catalog, [RecordWrite.Replace(stale.Value, stale.ETag)], default);
        var before = extractor.Calls.Count;
        var person = (await Read(IdentityResolver.Demo.PersonId)).Value;
        var projection = await pipeline.BuildAsync(Jobs.Create(person, "projection", h.Clock.GetUtcNow()), default);
        await pipeline.CommitAsync(projection, [], default);
        Assert.Equal(before + 1, extractor.Calls.Count);
        Assert.Empty((await Read(sample)).Value["specificSkills"]!.Deserialize<SpecificSkills>(ProjectionRules.Json)!.Items!);
        Assert.Equal([Project], (await Read(actual)).Value["specificSkills"]!.Deserialize<SpecificSkills>(ProjectionRules.Json)!.SearchTerms);
    }
}
