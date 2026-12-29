using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dse.Tests;

public partial class AiTests
{
    private sealed class ProfileDomainTransport(string source, string label) : IAiTransport
    {
        internal List<string> Decisions { get; } = [];

        public async Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int max, CancellationToken ct)
        {
            var response = await MockAiTransport.Instance.SendAsync(model, body, max, ct);
            if (body["response_format"]!["json_schema"]!["name"]!.GetValue<string>() != "decide") return response;
            body = JsonNode.Parse(body["messages"]![1]!["content"]!.GetValue<string>())!.AsObject();
            Assert.Equal(source, body["state"]!.AsObject().Text("text"));
            var domain = body["questions"]!["domain"]!.AsObject();
            var instructions = domain.Text("instructions");
            var criteria = domain["criteria"]!.AsObject();
            Assert.Equal(ProfileExtraction.Domains.Keys.Order(), criteria.Select(x => x.Key).Order());
            var groundedPolicy = instructions.Contains("対象と目的", StringComparison.Ordinal) &&
                criteria.Text("manufacturing").Contains("生産設備", StringComparison.Ordinal) &&
                criteria.Text("operations").Contains("社内事務", StringComparison.Ordinal) &&
                criteria.Text("unknown").Contains("設備名だけ", StringComparison.Ordinal);
            var selected = groundedPolicy ? label : "operations";
            Decisions.Add(selected);
            var content = AiCodecs.OpenAiContent(response.Body, model);
            var answer = content["answers"]!["domain"]!.AsObject();
            answer["choice"] = selected;
            answer["confidence"] = 0.8;
            answer["probabilities"] = new JsonObject(criteria.Select(p =>
                KeyValuePair.Create<string, JsonNode?>(p.Key, JsonValue.Create(p.Key == selected ? 0.85 : 0.03))));
            response.Body["choices"]![0]!["message"]!["content"] = content.ToJsonString();
            return response with { Usage = new(100, 20, false) };
        }
    }

    [Theory]
    [InlineData("組立ラインの塗装乾燥炉の稼働記録から停止の傾向を集計した。", "manufacturing")]
    [InlineData("社内申請の受付記録から滞留件数を集計した。", "operations")]
    [InlineData("設置場所と用途が不明な送風機の稼働記録を集計した。", "unknown")]
    public async Task Word_profile_domain_uses_work_purpose_without_overwriting_provider_distribution(string source, string label)
    {
        using var h = new IngestionHarness();
        var config = Config();
        config["AiUsage:AccountingMode"] = "Disabled";
        config["AiUsage:MaxInputTokens"] = "10240";
        config["AiUsage:MaxOutputTokens"] = "4096";
        config["OpenAI:OutputLimit"] = "4096";
        var transport = new ProfileDomainTransport(source, label);
        var fence = new AccessFence(h.Repo);
        using var ai = new AiService(config, h.Repo, new(h.Repo), fence, new(h.Store, h.Clock), transport, h.Clock);
        var pipeline = new ProfilePipeline(h.Repo, h.Store, fence, ai, ai, new(config), config, h.Clock, ai, ai);
        var worker = new IngestionProcessor(h.Repo, h.Blobs, h.Queue, new OfficeExtractor(new()), new(), fence, h.Clock,
            NullLogger<IngestionProcessor>.Instance, pipeline, h.Notifications);
        var accepted = await h.Upload(bytes: OfficeFixtures.Package(body: $"<w:p><w:r><w:t>{source}</w:t></w:r></w:p>"));
        Assert.True(await worker.RunOnceAsync(default));
        Assert.True(await worker.RunOnceAsync(default));
        var partition = RecordPartition.Catalog("demo");
        var doc = (await h.Repo.ReadAsync(partition, accepted.Body!.AsObject().Text("documentId"), default))!.Value;
        var job = (await h.Repo.ReadAsync(partition, doc.Text("enrichmentJobId"), default))!.Value;
        Assert.Equal("ready", job.Text("status"));
        Assert.NotEmpty(transport.Decisions);
        Assert.All(transport.Decisions, v => Assert.Equal(label, v));
        var person = (await h.Repo.ReadAsync(partition, IdentityResolver.Demo.PersonId, default))!.Value;
        var exp = (await h.Repo.ReadAsync(partition, Assert.Single(person.Strings("experienceIds")), default))!.Value;
        Assert.Equal(source, exp.Text("description"));
        Assert.NotEmpty(exp.Text("classificationResultId"));
        var decision = (await h.Repo.ReadAsync(partition, exp.Text("classificationResultId"), default))!.Value;
        Assert.Equal(label, decision.Text("choice"));
        Assert.Equal(0.85d, decision["probabilities"]![label]!.GetValue<double>(), 8);
        Assert.Equal(0.8d, decision["confidence"]!.GetValue<double>(), 8);
        Assert.Equal("profile-domain-v2", decision.Text("promptVersion"));
        Assert.True(JsonNode.DeepEquals(exp["evidenceRefs"], decision["evidenceRefs"]));
        var units = (await h.Store.QueryAsync(partition, "searchUnit", "entityId", IdentityResolver.Demo.PersonId, 100, null, default)).Items
            .Where(p => person.Strings("projectionIds").Contains(p.Value.Text("id")))
            .Select(p => p.Value.Deserialize<SearchUnit>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!).ToArray();
        Assert.NotEmpty(units);
        Assert.All(units, unit => Assert.Contains(unit.Classifications, p => p.CategoryId == label && Math.Abs(p.Probability - 0.85d) < 1e-8));
    }
}
