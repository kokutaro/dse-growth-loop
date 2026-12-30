using System.Text.Json.Nodes;

namespace Dse.Infrastructure;

// Deterministic dummy responses exercise the same validation as HTTP, without a credential or socket.
public sealed class MockAiTransport : IAiTransport
{
    public static MockAiTransport Instance { get; } = new();
    public static AiModel Model { get; } = new("Mock", "mock-v1", "mock-v1", "local", "mock",
        new Uri("https://example.invalid/"), 0, 0, 8000);
    public Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int maxResponseBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var operation = body["response_format"]!["json_schema"]!["name"]!.GetValue<string>();
        var input = JsonNode.Parse(body["messages"]![1]!["content"]!.GetValue<string>())!;
        if (operation == "decide")
        {
            var answers = new JsonObject();
            foreach (var pair in input["questions"]!.AsObject())
            {
                var q = pair.Value!.AsObject();
                if (q["type"]!.GetValue<string>() == "noul") answers[pair.Key] = new JsonObject { ["type"] = "noul", ["noul"] = pair.Key == "assistance" ? 0.9 : 0.5 };
                else
                {
                    var keys = q["criteria"]!.AsObject().Select(x => x.Key).ToArray();
                    var p = new JsonObject(); foreach (var key in keys) p[key] = 1d / keys.Length;
                    var answer = new JsonObject { ["type"] = "choice" };
                    if (input["state"]?["workbookPolicy"]?.GetValue<string>() != Dse.Domain.WorkbookRules.DomainPrompt)
                        answer["choice"] = keys[0];
                    answer["probabilities"] = p;
                    answer["confidence"] = 0d;
                    answers[pair.Key] = answer;
                }
            }
            return Reply(new JsonObject { ["answers"] = answers });
        }
        if (input["cells"] is JsonObject cells)
            input["evidence"] = new JsonArray(cells.Select(p => { var e=p.Value!.DeepClone().AsObject();e["id"]=p.Key;return (JsonNode)e; }).ToArray());
        var evidenceIds = input["evidence"]!.AsArray().Select(x => x!["id"]!.GetValue<string>()).ToArray();
        JsonObject content;
        if (operation == "structure" && input["structurePolicy"]?.GetValue<string>() == ProfilePipeline.WordEvidencePromptVersion)
            content = new() { ["evidenceId"] = evidenceIds.Single() };
        else if (operation == "structureWorkbook" && input["workbookPolicy"]?.GetValue<string>() == Dse.Domain.WorkbookRules.BatchVersion)
        {
            var assignments = new JsonObject();
            foreach (var id in evidenceIds) assignments[id] = "context";
            content = new() { ["assignments"] = assignments };
        }
        else if (operation == "structureWorkbook")
            content = new() { ["sections"] = new JsonArray(new JsonObject { ["kind"] = "context", ["evidenceIds"] = Dse.Domain.RecordJson.Array(evidenceIds), ["startEvidenceId"] = null, ["endEvidenceId"] = null, ["precision"] = "unknown", ["endState"]="unknown" }) };
        else if (operation == "extractSkills")
        {
            // Explicit canned examples, never a semantic/ownership classifier or quality claim.
            var examples = new[] {
                (Text: "C#で回帰試験を実施した。", Raw: new[]{"C#","回帰試験"}, Basis:"experience"),
                (Text: "Azureを利用したい。", Raw: new[]{"Azure"}, Basis:"not_experience"),
                (Text: "同僚が回帰試験を実施した。", Raw: new[]{"回帰試験"}, Basis:"not_experience"),
                (Text: "アプリ開発担当 ／ TypeScript、SQLite、Git", Raw:new[]{"TypeScript","SQLite","Git"},Basis:"knowledge"),
                (Text: "通信処理の開発担当 ／ Go、Linux、Git", Raw:new[]{"Go","Linux","Git"},Basis:"knowledge") };
            var items = new JsonArray();
            foreach (var e in input["evidence"]!.AsArray())
            {
                var text = e!["text"]!.GetValue<string>();
                foreach (var example in examples.Where(x=>text.Contains(x.Text,StringComparison.Ordinal)))
                    foreach(var raw in example.Raw)
                        items.Add(new JsonObject { ["raw"]=raw,["normalizationCandidate"]=null,
                            ["evidenceId"]=e["id"]!.DeepClone(),["quote"]=example.Text,["basis"]=example.Basis });
            }
            if (input["skillContextPolicy"]?.GetValue<string>() == Dse.Domain.SpecificSkillRules.ContextPolicy)
                foreach (var item in items) item!["contentKind"] = item!["basis"]!.GetValue<string>()=="knowledge"?"technology_list":"skill_statement";
            if (input["workbookPolicy"]?.GetValue<string>() == Dse.Domain.WorkbookRules.CellSkillPrompt)
            {
                foreach (var item in items) item!.AsObject().Remove("quote");
                content = new() { ["items"] = items };
            }
            else content = new() { ["state"] = "extracted", ["items"] = items };
        }
        else if (operation == "knowledgeDraft") content = new() { ["sections"] = new JsonArray(Dse.Domain.KnowledgeSummary.Fields.Select(f => (JsonNode)new JsonObject
        { ["field"] = f, ["text"] = f == "attempts" ? input["evidence"]![0]!["text"]!.DeepClone() : "不明（ダミー下書き・要確認）", ["basis"] = f == "attempts" ? "participant_report" : "unknown", ["evidenceIds"] = Dse.Domain.RecordJson.Array(f == "attempts" ? evidenceIds.Take(1) : []) }).ToArray()) };
        else if (operation == "rerank") content = new() { ["items"] = new JsonArray(input["candidates"]!.AsArray().Select(x => (JsonNode)new JsonObject
        {
            ["candidateId"] = x!["id"]!.DeepClone(),
            ["evidenceIds"] = new JsonArray(x["evidence"]!.AsArray().Select(e => e!["id"]!.DeepClone()).ToArray())
        }).ToArray()) };
        else
        {
            var item = new JsonObject { ["text"] = "Dummy fixture", ["evidenceIds"] = Dse.Domain.RecordJson.Array(evidenceIds) };
            content = operation == "summarize" ? item : new() { ["items"] = new JsonArray(input["evidence"]!.AsArray().Select(e => (JsonNode)new JsonObject
            { ["text"] = e!["text"]!.DeepClone(), ["evidenceIds"] = Dse.Domain.RecordJson.Array([e["id"]!.GetValue<string>()]) }).ToArray()) };
        }
        return Reply(content);

        Task<AiWireResponse> Reply(JsonObject value) => Task.FromResult(new AiWireResponse(new()
        {
            ["model"] = model.ModelId, ["choices"] = new JsonArray(new JsonObject
            { ["finish_reason"] = "stop", ["message"] = new JsonObject { ["content"] = value.ToJsonString() } })
        }, new(0, 0, false)));
    }
}
