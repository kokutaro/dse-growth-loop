using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dse.Tests;

public partial class AiTests
{
    private const string WordOriginal = "春ごろから半年ほど、機材の貸出簿と保管棚の識別番号を照合し、返却遅れの一覧を作成した。";
    private static readonly string[] WordSkills = ["機材の貸出簿と保管棚の識別番号を照合し", "返却遅れの一覧を作成した"];

    private sealed class WordSelectionTransport(string reply) : IAiTransport
    {
        internal List<string> Operations { get; } = [];

        public async Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int max, CancellationToken ct)
        {
            var op = model.Provider == "Jev" ? "decide" : body["response_format"]!["json_schema"]!.AsObject().Text("name");
            Operations.Add(op);
            var response = await MockAiTransport.Instance.SendAsync(model, body, max, ct);
            if (op is "structure" or "extractSkills")
            {
                var input = JsonNode.Parse(body["messages"]![1]!.AsObject().Text("content"))!.AsObject();
                var evidence = Assert.Single(input["evidence"]!.AsArray())!.AsObject();
                var id = evidence.Text("id");
                Assert.Equal(WordOriginal, evidence.Text("text"));
                JsonObject content;
                if (op == "structure")
                {
                    Assert.Equal(AiCodecs.WordParagraphChoice, id);
                    Assert.False(input.ContainsKey("text"));
                    Assert.Equal(ProfilePipeline.WordEvidencePromptVersion, input.Text("structurePolicy"));
                    var schema = body["response_format"]!["json_schema"]!["schema"]!.AsObject();
                    Assert.Equal("evidenceId", Assert.Single(schema["properties"]!.AsObject()).Key);
                    Assert.False(schema["additionalProperties"]!.GetValue<bool>());
                    var options = schema["properties"]!["evidenceId"]!["enum"]!.AsArray();
                    Assert.Equal(2, options.Count);
                    Assert.Equal(id, options[0]!.GetValue<string>());
                    Assert.Null(options[1]);
                    content = new() { ["evidenceId"] = reply switch { "none" => null, "wrong" => "another-evidence-id", _ => id } };
                    if (reply == "extra-text") content["text"] = WordOriginal;
                }
                else
                {
                    Assert.Equal(WordOriginal, input.Text("text"));
                    content = new() { ["state"] = "extracted", ["items"] = new JsonArray(WordSkills.Select(raw => (JsonNode)new JsonObject
                    {
                        ["raw"] = raw, ["evidenceId"] = id, ["quote"] = WordOriginal, ["basis"] = "experience",
                        ["contentKind"] = "skill_statement", ["normalizationCandidate"] = null
                    }).ToArray()) };
                }
                response.Body["choices"]![0]!["message"]!["content"] = content.ToJsonString();
            }
            return response with { Usage = new(100, 50, false) };
        }
    }

    [Theory]
    [InlineData("selected", null)]
    [InlineData("none", "UNGROUNDED_EXTRACTION")]
    [InlineData("wrong", "AI_INVENTEDID")]
    [InlineData("extra-text", "AI_SCHEMAMISMATCH")]
    public async Task Word_reference_selection_runs_through_worker_and_holds_invalid_answers(string reply, string? failure)
    {
        using var h = new IngestionHarness();
        var config = Config();
        config["AiUsage:AccountingMode"] = "Disabled";
        config["AiUsage:MaxInputTokens"] = "10240";
        config["AiUsage:MaxOutputTokens"] = "4096";
        config["Foundry:OutputLimit"] = "4096";
        config["Jev:OutputLimit"] = "4096";
        var transport = new WordSelectionTransport(reply);
        var fence = new AccessFence(h.Repo);
        using var ai = new AiService(config, h.Repo, new(h.Repo), fence, new(h.Store, h.Clock), transport, h.Clock);
        var pipeline = new ProfilePipeline(h.Repo, h.Store, fence, ai, ai, new(config), config, h.Clock, ai, ai);
        var worker = new IngestionProcessor(h.Repo, h.Blobs, h.Queue, new OfficeExtractor(new()), new(), fence, h.Clock,
            NullLogger<IngestionProcessor>.Instance, pipeline, h.Notifications);
        var accepted = await h.Upload(bytes: OfficeFixtures.Package(body: $"<w:p><w:r><w:t>{WordOriginal}</w:t></w:r></w:p>"));
        Assert.True(await worker.RunOnceAsync(default));
        Assert.True(await worker.RunOnceAsync(default));
        var partition = RecordPartition.Catalog("demo");
        var doc = (await h.Repo.ReadAsync(partition, accepted.Body!.AsObject().Text("documentId"), default))!.Value;
        var job = (await h.Repo.ReadAsync(partition, doc.Text("enrichmentJobId"), default))!.Value;
        var person = (await h.Repo.ReadAsync(partition, IdentityResolver.Demo.PersonId, default))!.Value;
        if (failure is not null)
        {
            Assert.Equal("structure", Assert.Single(transport.Operations));
            Assert.Equal("needs_review", job.Text("status"));
            Assert.Equal(failure, job.Text("lastErrorCode"));
            Assert.Empty(person.Strings("experienceIds"));
            return;
        }
        Assert.Equal(new[] { "structure", "decide", "extractSkills" }, transport.Operations);
        Assert.Equal("ready", job.Text("status"));
        var exp = (await h.Repo.ReadAsync(partition, Assert.Single(person.Strings("experienceIds")), default))!.Value;
        Assert.Equal(WordOriginal, exp.Text("description"));
        var period = exp["period"]!.AsObject();
        Assert.Equal("unknown", period.Text("precision"));
        Assert.All(new[] { "start", "end", "months" }, key => Assert.Null(period[key]));
        var ev = Assert.Single(exp["evidenceRefs"]!.AsArray())!.AsObject();
        Assert.Equal(doc.Text("currentVersionId"), ev.Text("documentVersionId"));
        var span = (await h.Repo.ReadAsync(partition, ev.Text("id"), default))!.Value;
        Assert.Equal(WordOriginal, span.Text("text"));
        Assert.Equal(span.Number("sourceVersion"), ev.Number("sourceVersion"));
        var catalog = new ValidatedCatalog(new MemoryProjectionRepository(h.Store), new SourceGuard(h.Repo, config), fence, h.Store);
        foreach (var skill in WordSkills)
        {
            var result = await catalog.SearchAsync(new([], [], []) { SpecificSkills = [skill] }, IdentityResolver.Demo, default);
            Assert.Contains(result.Candidates, c => c.EntityId == IdentityResolver.Demo.PersonId &&
                c.Routes.Contains("specificSkills") && c.Units.Any(u => u.UnitId == exp.Text("id")));
        }
    }
    private sealed class WordNonPracticeTransport(string original, bool hasKnowledge) : IAiTransport
    {
        internal List<string> Operations { get; } = [];

        public async Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int max, CancellationToken ct)
        {
            var operation = model.Provider == "Jev" ? "decide" : body["response_format"]!["json_schema"]!.AsObject().Text("name");
            Operations.Add(operation);
            var response = await MockAiTransport.Instance.SendAsync(model, body, max, ct);
            if (operation is not ("structure" or "extractSkills")) return response;
            var input = JsonNode.Parse(body["messages"]![1]!.AsObject().Text("content"))!.AsObject();
            var evidence = Assert.Single(input["evidence"]!.AsArray())!.AsObject();
            Assert.Equal(original, evidence.Text("text"));
            var id = evidence.Text("id");
            JsonObject content;
            if (operation == "structure")
            {
                Assert.Equal(AiCodecs.WordParagraphChoice, id);
                var instructions = body["messages"]![0]!.AsObject().Text("content");
                // Reproduce the old model decision without sending the previously scored example.
                // The old work-activities-only gate returns null for learning and planned work.
                var acceptsNonPractice = instructions.Contains("learning or qualifications", StringComparison.Ordinal) &&
                    instructions.Contains("planned or explicitly unperformed work", StringComparison.Ordinal);
                content = new() { ["evidenceId"] = acceptsNonPractice ? id : null };
            }
            else
            {
                JsonObject Skill(string raw, string basis, string kind) => new()
                {
                    ["raw"] = raw, ["evidenceId"] = id, ["quote"] = original, ["basis"] = basis,
                    ["contentKind"] = kind, ["normalizationCandidate"] = null
                };
                var items = new JsonArray(Skill("端末棚卸しは次の四半期に予定しており、まだ実施していない", "not_experience", "skill_statement"));
                if (hasKnowledge) items.Add(Skill("PowerShell", "knowledge", "technology_list"));
                content = new() { ["state"] = "extracted", ["items"] = items };
            }
            response.Body["choices"]![0]!["message"]!["content"] = content.ToJsonString();
            return response with { Usage = new(100, 50, false) };
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Word_non_practice_source_is_retained_without_becoming_searchable_experience(bool hasKnowledge)
    {
        var original = (hasKnowledge ? "PowerShellを学習した。" : "") + "端末棚卸しは次の四半期に予定しており、まだ実施していない。";
        using var h = new IngestionHarness();
        var config = Config();
        config["AiUsage:AccountingMode"] = "Disabled";
        config["AiUsage:MaxInputTokens"] = "10240";
        config["AiUsage:MaxOutputTokens"] = "4096";
        config["Foundry:OutputLimit"] = "4096";
        config["Jev:OutputLimit"] = "4096";
        var transport = new WordNonPracticeTransport(original, hasKnowledge);
        var fence = new AccessFence(h.Repo);
        using var ai = new AiService(config, h.Repo, new(h.Repo), fence, new(h.Store, h.Clock), transport, h.Clock);
        var pipeline = new ProfilePipeline(h.Repo, h.Store, fence, ai, ai, new(config), config, h.Clock, ai, ai);
        var worker = new IngestionProcessor(h.Repo, h.Blobs, h.Queue, new OfficeExtractor(new()), new(), fence, h.Clock,
            NullLogger<IngestionProcessor>.Instance, pipeline, h.Notifications);
        var accepted = await h.Upload(bytes: OfficeFixtures.Package(body: $"<w:p><w:r><w:t>{original}</w:t></w:r></w:p>"));
        Assert.True(await worker.RunOnceAsync(default));
        Assert.True(await worker.RunOnceAsync(default));
        var partition = RecordPartition.Catalog("demo");
        var doc = (await h.Repo.ReadAsync(partition, accepted.Body!.AsObject().Text("documentId"), default))!.Value;
        var job = (await h.Repo.ReadAsync(partition, doc.Text("enrichmentJobId"), default))!.Value;
        Assert.Equal("ready", job.Text("status"));
        Assert.Equal(new[] { "structure", "decide", "extractSkills" }, transport.Operations);
        var person = (await h.Repo.ReadAsync(partition, IdentityResolver.Demo.PersonId, default))!.Value;
        var exp = (await h.Repo.ReadAsync(partition, Assert.Single(person.Strings("experienceIds")), default))!.Value;
        Assert.Equal(original, exp.Text("description"));
        var skills = exp["specificSkills"]!.Deserialize<SpecificSkills>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(hasKnowledge ? new[] { "knowledge", "not_experience" } : ["not_experience"], skills.Items!.Select(i => i.Basis).Order());
        Assert.All(skills.Items!, i => Assert.Equal(original, i.Quote));
        Assert.Empty(skills.SearchTerms);
        var projections = (await h.Store.QueryAsync(partition, "searchUnit", "entityId", IdentityResolver.Demo.PersonId, 100, null, default)).Items
            .Where(p => person.Strings("projectionIds").Contains(p.Value.Text("id"))).ToArray();
        Assert.Equal(2, projections.Length);
        Assert.All(projections, p => Assert.False(p.Value["available"]!.GetValue<bool>()));
        var catalog = new ValidatedCatalog(new MemoryProjectionRepository(h.Store), new SourceGuard(h.Repo, config), fence, h.Store);
        var result = await catalog.SearchAsync(new([], [], ["端末棚卸し"]) { SpecificSkills = ["端末棚卸し"] }, IdentityResolver.Demo, default);
        Assert.DoesNotContain(result.Candidates, c => c.EntityId == IdentityResolver.Demo.PersonId);
    }
}
