using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public sealed class WorkbookDomainDecisionTests
{
    private static readonly ChoiceQuestion Question = new("domain", "経験分野",
        new Dictionary<string, string> { ["other"] = "その他", ["software"] = "開発", ["sales"] = "営業" });
    private static readonly AiModel Model = MockAiTransport.Model;

    private static JsonObject Answer(double sales = .45, double software = .45) => new()
    {
        ["type"] = "choice",
        // Deliberately reverse the option order on the wire.
        ["probabilities"] = new JsonObject { ["sales"] = sales, ["software"] = software, ["other"] = .1 },
        ["confidence"] = .73
    };

    private static JsonObject Response(JsonObject answer, string question = "domain") => new()
    {
        ["model"] = Model.ModelId,
        ["choices"] = new JsonArray(new JsonObject
        {
            ["finish_reason"] = "stop",
            ["message"] = new JsonObject
            {
                ["content"] = new JsonObject { ["answers"] = new JsonObject { [question] = answer } }.ToJsonString()
            }
        })
    };

    [Theory]
    [InlineData(.45, .45, "software")]
    [InlineData(.46, .44, "sales")]
    public void Highest_validated_probability_wins_with_ties_in_question_order(double sales, double software, string expected)
    {
        var result = AiCodecs.Decisions(Response(Answer(sales, software)), Model, [Question], [], workbookDomain: true);
        var choice = result.Choices["domain"];
        Assert.Equal(expected, choice.Choice);
        Assert.Equal(.73, choice.Confidence);
        Assert.Equal(software, choice.Probabilities["software"]);
        Assert.Equal(sales, choice.Probabilities["sales"]);
    }

    [Theory]
    [InlineData("question", AiValidationIssue.Keys)]
    [InlineData("missing", AiValidationIssue.Keys)]
    [InlineData("invented", AiValidationIssue.Keys)]
    [InlineData("choice", AiValidationIssue.Keys)]
    [InlineData("confidence", AiValidationIssue.Probability)]
    [InlineData("negative", AiValidationIssue.Probability)]
    [InlineData("range", AiValidationIssue.Probability)]
    [InlineData("sum", AiValidationIssue.DistributionSum)]
    public void Derived_choice_requires_the_entire_valid_distribution(string fault, AiValidationIssue expected)
    {
        var answer = Answer();
        var p = answer["probabilities"]!.AsObject();
        switch (fault)
        {
            case "missing": p.Remove("other"); break;
            case "invented": p["extra"] = 0d; break;
            case "choice": answer["choice"] = "software"; break;
            case "confidence": answer["confidence"] = 1.1; break;
            case "negative": p["other"] = -.1; break;
            case "range": p["sales"] = 1.1; break;
            case "sum": p["sales"] = .8; break;
        }
        var response = Response(answer, fault == "question" ? "foreign" : Question.Id);
        var error = Assert.Throws<AiException>(() => AiCodecs.Decisions(response, Model, [Question], [], workbookDomain: true));
        Assert.Equal(AiFailure.SchemaMismatch, error.Failure);
        Assert.Equal(expected, error.ValidationIssue);
    }

    [Fact]
    public void Legacy_answers_still_require_the_selected_option_and_reject_a_lower_probability()
    {
        Assert.Equal(AiValidationIssue.Keys,
            Assert.Throws<AiException>(() => AiCodecs.Decisions(Response(Answer()), Model, [Question], [])).ValidationIssue);
        var answer = Answer();
        answer["choice"] = "other";
        Assert.Equal(AiValidationIssue.SelectedMaximum,
            Assert.Throws<AiException>(() => AiCodecs.Decisions(Response(answer), Model, [Question], [])).ValidationIssue);
    }

    [Theory]
    [InlineData(WorkbookRules.DomainPrompt, true)]
    [InlineData("workbook-domain-v1", false)]
    public async Task Request_schema_and_mock_match_and_preserve_noul_evidence_rules(string policy, bool derived)
    {
        var state = new JsonObject { ["workbookPolicy"] = policy, ["sectionKind"] = "project" };
        NoulQuestion[] binary = [new("task", "作業経験", true), new("unknown", "不明", false)];
        var request = AiCodecs.DecisionRequest(Model, state, [Question], binary, 4096);
        var schema = request["response_format"]!["json_schema"]!;
        Assert.True(schema["strict"]!.GetValue<bool>());
        var answers = schema["schema"]!["properties"]!["answers"]!["properties"]!;
        var choice = answers["domain"]!.AsObject();
        Assert.False(choice["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(!derived, choice["properties"]!.AsObject().ContainsKey("choice"));
        Assert.Equal(!derived, choice.Strings("required").Contains("choice"));
        Assert.Equal(Question.Options.Keys, choice["properties"]!["probabilities"]!.AsObject().Strings("required"));
        Assert.Null(answers["unknown"]);
        var mock = await MockAiTransport.Instance.SendAsync(Model, request, 10000, default);
        var result = AiCodecs.Decisions(mock.Body, Model, [Question], binary, workbookDomain: derived);
        Assert.Equal("other", result.Choices["domain"].Choice);
        Assert.Equal(.5, result.Nouls["task"].YesProbability);
        Assert.Equal(NoulState.Unknown, result.Nouls["unknown"].State);
    }

    [Fact]
    public async Task Ordinary_projects_and_context_use_new_prompt_while_synthetic_profiles_keep_the_approved_contract()
    {
        var partition = RecordPartition.Catalog("demo");
        using var h = new IngestionHarness();
        var upload = await h.Upload(excel: true);
        await h.Processor.RunOnceAsync(default);
        var document = (await h.Repo.ReadAsync(partition, upload.Body!.AsObject().Text("documentId"), default))!.Value;
        var ai = new PipelineAi
        {
            WorkbookFactory = c => new([new("project", [c.Evidence[0].Id]), new("context", c.Evidence.Skip(1).Select(e => e.Id).ToArray())])
        };
        var pipeline = ProfilePipelineTests.Create(h, ai);
        var plan = await pipeline.BuildAsync(Jobs.Create(document, "enrichment", h.Clock.GetUtcNow()), default);
        var regular = plan.Writes.Where(w => w.Value.Text("kind") == "classificationResult").ToArray();
        Assert.Equal(2, regular.Length);
        Assert.All(regular, r => Assert.Equal(WorkbookRules.DomainPrompt, r.Value.Text("promptVersion")));

        using var synthetic = new SyntheticHarness();
        var person = await synthetic.Person();
        await synthetic.Upload(person);
        await synthetic.Processor.RunOnceAsync(default);
        await synthetic.Processor.RunOnceAsync(default);
        var decisions = await synthetic.Repo.QueryAsync(partition, "classificationResult", "entityId", person.Text("id"), 100, null, default);
        Assert.NotEmpty(decisions.Items);
        Assert.All(decisions.Items, r => Assert.Equal(ProfilePipeline.PromptVersion, r.Value.Text("promptVersion")));
    }
}
