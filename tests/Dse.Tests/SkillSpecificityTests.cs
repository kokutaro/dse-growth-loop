using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;
namespace Dse.Tests;

public partial class AiTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Work_granularity_preserves_exact_candidates_and_shared_source(bool workbook, bool split)
    {
        const string implementation = "帳票をCSVに出力する機能を実装した";
        const string check = "対象が0件のときにヘッダーが出ることを確認した";
        var source = split ? $"{implementation}。{check}。" : $"{implementation}後、動作確認した。";
        string[] expected = split ? [implementation, check] : [source];

        var store = new MemoryRecordStore();
        await DemoRecords.SeedAsync(store, "demo", default);
        var unit = (await new MemoryProjectionRepository(store).FindAsync(new([], [], ["dummy"]), IdentityResolver.Demo.Search, default))[0];
        var reference = unit.EvidenceRefs![0];
        var partition = RecordPartition.Catalog("demo");
        var span = (await store.ReadAsync(partition, reference.Id, default))!;
        span.Value["text"] = source;
        await store.CommitAsync(partition, [RecordWrite.Replace(span.Value, span.ETag)], default);

        var handler = new Handler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            var system = body["messages"]![0]!["content"]!.GetValue<string>();
            Assert.Contains("independently searchable action and object", system);
            Assert.Contains("even when the result of one is used by another", system);
            Assert.Contains("Keep purpose, conditions, means, and subordinate steps", system);
            Assert.Contains("Keep a generic check with its implementation", system);
            Assert.Contains("Timing alone is not a check target", system);
            Assert.Contains("Separate candidates may cite the same source evidence", system);
            Assert.Contains("Do not split a single action at particles", system);

            var items = new JsonArray();
            foreach (var raw in expected)
            {
                var item = new JsonObject
                {
                    ["raw"] = raw, ["normalizationCandidate"] = null,
                    ["evidenceId"] = workbook ? "c0" : reference.Id,
                    ["basis"] = "experience", ["contentKind"] = "skill_statement"
                };
                if (!workbook) item["quote"] = source;
                items.Add(item);
            }
            return Response(OpenAiReply(new JsonObject { ["state"] = "extracted", ["items"] = items }.ToJsonString()));
        });

        using var ai = Service(Config(), store, handler);
        var result = await ai.ExtractSkillsAsync(Context() with
        {
            Evidence = [reference],
            PromptVersion = workbook ? WorkbookRules.CellSkillPrompt : SpecificSkillRules.ContextPrompt
        }, source, default);

        Assert.Equal(AiStatus.Succeeded, result.Status);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(expected, result.Value!.Items!.Select(item => item.Raw));
        Assert.All(result.Value.Items!, item =>
        {
            Assert.Equal(source, item.Quote);
            Assert.Equal(reference.Id, item.EvidenceId);
            Assert.Equal("experience", item.Basis);
        });
    }

    [Theory]
    [InlineData(false, "verbatim")]
    [InlineData(true, "verbatim")]
    [InlineData(false, "rewritten")]
    [InlineData(true, "rewritten")]
    [InlineData(false, "other_actor")]
    [InlineData(true, "other_actor")]
    public async Task Split_single_sentence_keeps_original_verb_and_never_stitches_source(bool workbook, string sample)
    {
        const string period = "春ごろから半年ほど、";
        const string first = "棚札の番号を照合し";
        const string second = "差分一覧を作成した";
        const string otherActor = "差分一覧は別の担当者が作成した";
        var source = sample == "other_actor"
            ? $"棚札の番号は照合したが、{otherActor}。"
            : $"{period}{first}、{second}。";
        (string Raw, string Basis)[] response = sample switch
        {
            "verbatim" => [(first, "experience"), (second, "experience")],
            "rewritten" => [($"{first}た", "experience"), ($"{period}{second}", "experience")],
            _ => [("棚札の番号は照合した", "experience"), (otherActor, "not_experience")]
        };
        var store = new MemoryRecordStore();
        await DemoRecords.SeedAsync(store, "demo", default);
        var unit = (await new MemoryProjectionRepository(store).FindAsync(new([], [], ["dummy"]), IdentityResolver.Demo.Search, default))[0];
        var reference = unit.EvidenceRefs![0];
        var partition = RecordPartition.Catalog("demo");
        var span = (await store.ReadAsync(partition, reference.Id, default))!;
        span.Value["text"] = source;
        await store.CommitAsync(partition, [RecordWrite.Replace(span.Value, span.ETag)], default);

        var handler = new Handler(async (req, ct) =>
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            var system = body["messages"]![0]!["content"]!.GetValue<string>();
            Assert.Contains("exact contiguous substring", system);
            Assert.Contains("preserving the original Japanese verb ending", system);
            Assert.Contains("Do not paraphrase, repair conjugation, or join noncontiguous spans", system);
            Assert.Contains("If the source says another person made the list", system);
            Assert.Contains(first, system);
            Assert.Contains(second, system);
            var items = new JsonArray();
            foreach (var (raw, basis) in response)
            {
                var item = new JsonObject
                {
                    ["raw"] = raw, ["normalizationCandidate"] = null,
                    ["evidenceId"] = workbook ? "c0" : reference.Id,
                    ["basis"] = basis, ["contentKind"] = "skill_statement"
                };
                if (!workbook) item["quote"] = source;
                items.Add(item);
            }
            return Response(OpenAiReply(new JsonObject { ["state"] = "extracted", ["items"] = items }.ToJsonString()));
        });
        using var ai = Service(Config(), store, handler);
        var result = await ai.ExtractSkillsAsync(Context() with
        {
            Evidence = [reference],
            PromptVersion = workbook ? WorkbookRules.CellSkillPrompt : SpecificSkillRules.ContextPrompt
        }, source, default);
        Assert.Equal(AiStatus.Succeeded, result.Status);
        Assert.Equal(1, handler.Calls);
        var skills = result.Value!;
        if (sample == "rewritten")
        {
            Assert.Empty(skills.Items!);
            Assert.Equal(response.Select(x => x.Raw), skills.RejectedItems!.Select(x => x.Item.Raw));
            Assert.All(skills.RejectedItems!, x => Assert.Equal("raw_not_in_quote", x.Reason));
            Assert.Empty(skills.SearchTerms);
            return;
        }

        Assert.Null(skills.RejectedItems);
        Assert.Equal(response, skills.Items!.Select(x => (x.Raw, x.Basis!)));
        Assert.All(skills.Items!, x =>
        {
            Assert.Equal(source, x.Quote);
            Assert.Equal(reference.Id, x.EvidenceId);
        });
        var personSkills = SpecificSkillRules.Assess(skills, new Dictionary<string, string> { [reference.Id] = source }, source, "person");
        Assert.Equal(response.Where(x => x.Basis == "experience").Select(x => SpecificSkillRules.Normalize(x.Raw))
            .Order(StringComparer.Ordinal), personSkills.SearchTerms);
        if (sample == "other_actor")
            Assert.DoesNotContain(SpecificSkillRules.Normalize(otherActor), personSkills.SearchTerms);
    }

    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task Specificity_prompt_requests_sufficient_context_but_never_backfills_a_saved_short_response(bool workbook)
    {
        const string source="同じ受付番号の電文を再受信した場合、記録を二重に保存しない照合処理を作成した。実機運転は未実施。";
        const string raw="照合処理を作成した";
        var store=new MemoryRecordStore();await DemoRecords.SeedAsync(store,"demo",default);
        var unit=(await new MemoryProjectionRepository(store).FindAsync(new([],[],["dummy"]),IdentityResolver.Demo.Search,default))[0];
        var reference=unit.EvidenceRefs![0];var span=(await store.ReadAsync(RecordPartition.Catalog("demo"),reference.Id,default))!;span.Value["text"]=source;
        await store.CommitAsync(RecordPartition.Catalog("demo"),[RecordWrite.Replace(span.Value,span.ETag)],default);
        var handler=new Handler(async(req,ct)=>{
            var body=JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;var system=body["messages"]![0]!["content"]!.GetValue<string>();
            Assert.DoesNotContain("short exact",system);Assert.Contains("minimum sufficient source passage",system);Assert.Contains("100",system);
            Assert.Contains("For independent entries in a technology list",system);
            Assert.Contains("Do not repeat the whole list as raw",system);
            var input=JsonNode.Parse(body["messages"]![1]!["content"]!.GetValue<string>())!;Assert.Equal(source,(workbook?input["cells"]!["c0"]!["text"]:input["evidence"]![0]!["text"])!.GetValue<string>());
            var item=new JsonObject{["raw"]=raw,["normalizationCandidate"]="電文の重複保存防止",["evidenceId"]=workbook?"c0":reference.Id,["basis"]="experience"};if(!workbook)item["quote"]=source;
            return Response(OpenAiReply(new JsonObject{["state"]="extracted",["items"]=new JsonArray(item)}.ToJsonString()));
        });
        using var ai=Service(Config(),store,handler);var result=await ai.ExtractSkillsAsync(Context() with{Evidence=[reference],PromptVersion=workbook?WorkbookRules.CellSkillPrompt:SpecificSkillRules.ContextPrompt},source,default);
        Assert.Empty(result.Value!.Items!);var held=Assert.Single(result.Value.RejectedItems!);Assert.Equal("skill_context_unverified",held.Reason);var actual=held.Item;Assert.Equal(raw,actual.Raw);Assert.Equal(source,actual.Quote);Assert.Equal(1,handler.Calls);
    }
}
public sealed class SkillSpecificityTests
{
    [Theory]
    [InlineData(null)][InlineData("原文にない資格を保有したことにする")]
    public void Missing_or_misleading_hint_never_changes_source_elements_or_choice_boundaries(string? hint)
    {
        var item=new SpecificSkill("手順を学習した",hint,"evidence","手順を学習した。運用での実施は未実施。 "){Basis="knowledge"};
        var element=Assert.Single(SkillElements.Analyze(item,item.Quote,"person",null).Elements);
        var concept=new SkillConcept("stable-id","運用作業","実施した運用作業","知識のみは実務と同等にしない",["scope"],"active",null,1,[new("運用","practice",null,[])]);
        var input=JsonNode.Parse(SkillChoiceMatching.Input(item,element,[concept]))!;
        Assert.Equal(hint,input["candidate"]!["normalizationCandidate"]?.GetValue<string>());
        Assert.Equal(item.Raw,input["candidate"]!["raw"]!.GetValue<string>());Assert.Equal(item.Quote,input["candidate"]!["quote"]!.GetValue<string>());
        Assert.Equal("knowledge",element.Kind);Assert.Equal("knowledge",input["candidate"]!["basis"]!.GetValue<string>());
        Assert.Contains("上書きしない",input["policy"]!.GetValue<string>());Assert.Equal(concept.Boundary,input["sharedBoundary"]!.GetValue<string>());
        Assert.Equal("specific-skills-cell-v1",WorkbookRules.CellQuotePolicy);Assert.NotEqual(WorkbookRules.CellQuotePolicy,WorkbookRules.CellSkillPrompt);
    }

    [Fact]
    public void Choice_input_carries_unapproved_normalization_without_replacing_source_or_dictionary_boundary()
    {
        const string source="旧台帳の項目を新しい構造へ変換し、移行先へ登録する処理を作成した。";
        var item=new SpecificSkill(source,"台帳データの移行処理","source-id",source){Basis="experience"};
        var element=Assert.Single(SkillElements.Atomize(item));var concept=new SkillConcept("stable-id","データ移行","承認者が定義する対象と処理","運用実行と処理開発の範囲を勝手に同一視しない",["scope"],"active",null,1,[new("移行","practice",null,[])]);
        var input=JsonNode.Parse(SkillChoiceMatching.Input(item,element,[concept]))!;
        Assert.Equal(item.NormalizationCandidate,input["candidate"]!["normalizationCandidate"]!.GetValue<string>());Assert.Equal(source,input["candidate"]!["raw"]!.GetValue<string>());Assert.Equal(source,input["candidate"]!["quote"]!.GetValue<string>());
        Assert.Contains("未承認",input["policy"]!.GetValue<string>());Assert.Equal(concept.Boundary,input["sharedBoundary"]!.GetValue<string>());
        Assert.Equal("skill-catalogue-choice-v3",SkillChoiceMatching.Version);
    }
}
