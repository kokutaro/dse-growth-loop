using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dse.Tests;

public partial class AiTests
{
    private const string WorkbookFirstOutput = "荷役設備の点検結果を表にし";
    private const string WorkbookSecondOutput = "現場へ異常を伝える連絡手順を整備した";
    private const string WorkbookPurposeOnly = "荷役設備の点検結果を表にする手順を整備した";
    private const string WorkbookOtherActor = "現場への連絡手順は別の担当者が整備した";

    private sealed class WorkbookDeliverableTransport(string original, string sample) : IAiTransport
    {
        internal List<string> Operations { get; } = [];

        public async Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int max, CancellationToken ct)
        {
            var op = model.Provider == "Jev" ? "decide" : body["response_format"]!["json_schema"]!.AsObject().Text("name");
            Operations.Add(op);
            var response = await MockAiTransport.Instance.SendAsync(model, body, max, ct);
            if (op is not ("structureWorkbook" or "extractSkills")) return response;
            var input = JsonNode.Parse(body["messages"]![1]!.AsObject().Text("content"))!.AsObject();
            var cell = Assert.Single(input["cells"]!.AsObject());
            Assert.Equal(original, cell.Value!.AsObject().Text("text"));
            JsonObject reply;
            if (op == "structureWorkbook")
                reply = new() { ["sections"] = new JsonArray(new JsonObject
                {
                    ["kind"] = "project", ["evidenceIds"] = new JsonArray(cell.Key),
                    ["startEvidenceId"] = null, ["endEvidenceId"] = null, ["precision"] = "unknown", ["endState"] = "unknown"
                }) };
            else
            {
                // Emulate the historical collapse for the positive case on the old contract.
                // The paired examples and explicit review instruction mark the updated contract.
                var instructions = body["messages"]![0]!.AsObject().Text("content");
                bool separate = instructions.Contains("two distinct work outputs", StringComparison.Ordinal) &&
                    instructions.Contains("designing a procedure does not prove its execution", StringComparison.Ordinal);
                var outputs = sample switch
                {
                    "independent" when separate => new[] { (WorkbookFirstOutput, "experience"), (WorkbookSecondOutput, "experience") },
                    "other_actor" => new[] { (WorkbookFirstOutput, "experience"), (WorkbookOtherActor, "not_experience") },
                    _ => [(original.TrimEnd('。'), "experience")]
                };
                reply = new() { ["state"] = "extracted", ["items"] = new JsonArray(outputs.Select(item => (JsonNode)new JsonObject
                {
                    ["raw"] = item.Item1, ["evidenceId"] = cell.Key, ["basis"] = item.Item2,
                    ["contentKind"] = "skill_statement", ["normalizationCandidate"] = null
                }).ToArray()) };
            }
            response.Body["choices"]![0]!["message"]!["content"] = reply.ToJsonString();
            return response with { Usage = new(100, 50, false) };
        }
    }

    [Theory]
    [InlineData("independent")]
    [InlineData("purpose_only")]
    [InlineData("other_actor")]
    public async Task Workbook_deliverables_are_searchable_separately_without_inventing_an_embedded_task(string sample)
    {
        var original = sample switch
        {
            "independent" => $"{WorkbookFirstOutput}、{WorkbookSecondOutput}。",
            "other_actor" => $"{WorkbookFirstOutput}、{WorkbookOtherActor}。",
            _ => $"{WorkbookPurposeOnly}。"
        };
        using var h = new IngestionHarness();
        var config = Config();
        config["AiUsage:AccountingMode"] = "Disabled";
        config["AiUsage:MaxInputTokens"] = "10240";
        config["AiUsage:MaxOutputTokens"] = "4096";
        config["Foundry:OutputLimit"] = "4096";
        config["Jev:OutputLimit"] = "4096";
        var transport = new WorkbookDeliverableTransport(original, sample);
        var fence = new AccessFence(h.Repo);
        using var ai = new AiService(config, h.Repo, new(h.Repo), fence, new(h.Store, h.Clock), transport, h.Clock);
        var pipeline = new ProfilePipeline(h.Repo, h.Store, fence, ai, ai, new(config), config, h.Clock, ai, ai);
        var worker = new IngestionProcessor(h.Repo, h.Blobs, h.Queue, new OfficeExtractor(new()), new(), fence, h.Clock,
            NullLogger<IngestionProcessor>.Instance, pipeline, h.Notifications);
        var sheet = $"<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"8\"><c r=\"K8\" t=\"inlineStr\"><is><t>{original}</t></is></c></row></sheetData></worksheet>";
        var accepted = await h.Upload(bytes: OfficeFixtures.Package(true, sheet), excel: true);
        Assert.True(await worker.RunOnceAsync(default));
        Assert.True(await worker.RunOnceAsync(default));
        Assert.Equal(new[] { "structureWorkbook", "decide", "extractSkills" }, transport.Operations);
        var partition = RecordPartition.Catalog("demo");
        var doc = (await h.Repo.ReadAsync(partition, accepted.Body!.AsObject().Text("documentId"), default))!.Value;
        var job = (await h.Repo.ReadAsync(partition, doc.Text("enrichmentJobId"), default))!.Value;
        Assert.Equal("ready", job.Text("status"));
        var person = (await h.Repo.ReadAsync(partition, IdentityResolver.Demo.PersonId, default))!.Value;
        var exp = (await h.Repo.ReadAsync(partition, Assert.Single(person.Strings("experienceIds")), default))!.Value;
        Assert.Equal(original, exp.Text("description"));
        var skills = exp["specificSkills"]!.Deserialize<SpecificSkills>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var expected = sample switch
        {
            "independent" => new[] { (WorkbookFirstOutput, "experience"), (WorkbookSecondOutput, "experience") },
            "other_actor" => new[] { (WorkbookFirstOutput, "experience"), (WorkbookOtherActor, "not_experience") },
            _ => [(WorkbookPurposeOnly, "experience")]
        };
        Assert.Equal(expected, skills.Items!.Select(i => (i.Raw, i.Basis!)));
        Assert.Null(skills.RejectedItems);
        var ev = Assert.Single(exp["evidenceRefs"]!.AsArray())!.AsObject();
        Assert.All(skills.Items!, i => { Assert.Equal(original, i.Quote); Assert.Equal(ev.Text("id"), i.EvidenceId); });
        Assert.Equal(expected.Where(x => x.Item2 == "experience").Select(x => x.Item1).Order(StringComparer.Ordinal), skills.SearchTerms);
        var catalog = new ValidatedCatalog(new MemoryProjectionRepository(h.Store), new SourceGuard(h.Repo, config), fence, h.Store);
        foreach (var (raw, basis) in expected)
        {
            var result = await catalog.SearchAsync(new([], [], []) { SpecificSkills = [raw] }, IdentityResolver.Demo, default);
            Assert.Equal(basis == "experience", result.Candidates.Any(c => c.EntityId == IdentityResolver.Demo.PersonId &&
                c.Routes.Contains("specificSkills") && c.Units.Any(u => u.UnitId == exp.Text("id"))));
        }
    }
}
