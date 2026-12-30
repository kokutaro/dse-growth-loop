using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public sealed partial class AnonymousWorkspaceTests
{
    private sealed class InvitationProvider : IAiTransport
    {
        public int Calls { get; private set; }
        public Func<JsonObject, string> Select { get; set; } = _ => "listed_t2";
        public Func<JsonObject, string> Work { get; init; } = _ => "none";
        public Func<JsonObject, string> Learning { get; init; } = _ => "none";
        public Func<Task>? Pending { get; init; }
        public List<JsonObject> Bodies { get; } = [];
        public string? ReturnedModel { get; init; }
        public async Task<AiWireResponse> SendAsync(AiModel model, JsonObject body, int maxResponseBytes, CancellationToken ct)
        {
            Calls++;
            Bodies.Add(body);
            var payload = JsonNode.Parse(body["messages"]![1]!["content"]!.GetValue<string>())!.AsObject();
            var result = new JsonObject();
            foreach (var project in payload["projects"]!.AsObject())
            {
                var facts = project.Value!.AsObject();
                result[project.Key] = new JsonObject { ["match"] = Select(facts), ["work"] = Work(facts), ["learning"] = Learning(facts) };
            }
            if (Pending is not null) await Pending();
            ct.ThrowIfCancellationRequested();
            var response = new JsonObject
            {
                ["model"] = ReturnedModel ?? model.ModelId,
                ["choices"] = new JsonArray(new JsonObject
                {
                    ["finish_reason"] = "stop",
                    ["message"] = new JsonObject { ["content"] = result.ToJsonString() }
                })
            };
            return new(response,new(100,20,false),"req-"+Calls);
        }
    }

    private static AiService Matcher(Setup s, InvitationProvider provider)
    {
        s.Config["Ai:Mode"]="Live";
        s.Config["Data:LocalPath"]="in-memory-test";
        s.Config["AiUsage:AccountingMode"]="Disabled";
        s.Config["AiUsage:Stopped"]="false";
        s.Config["AiUsage:LiveOptIn"]="true";
        s.Config["AiUsage:MaxAttempts"]="1";
        s.Config["AiUsage:MaxInputTokens"]="16000";
        s.Config["AiUsage:MaxOutputTokens"]="8000";
        s.Config["OpenAI:ModelId"]="gpt-6-luna";
        s.Config["OpenAI:OutputLimit"]="8000";
        s.Config["OpenAI:InputUsdPerMillion"]="1";
        s.Config["OpenAI:OutputUsdPerMillion"]="1";
        return new(s.Config,s.Repo,new(s.Repo,s.Config),s.Fence,new(s.Store,TimeProvider.System),provider,TimeProvider.System);
    }

    private static async Task<AnonymousCandidateResults> FindSemantic(Setup s,AiService ai,ActorAccess? actor=null)
    {
        AnonymousCandidateResults? result=null;
        await s.Workspace.SearchAndConsumeCandidatesAsync(actor ?? s.Owner,s.Challenge,ai,
            (page,_) => { result=page;return Task.CompletedTask; },default);
        return Assert.IsType<AnonymousCandidateResults>(result);
    }

    private static async Task AttachPeriod(Setup s,int row,string start,string end)
    {
        var r=RecordJson.New("experience","experience-"+row,s.Guest.TenantId,s.Guest.PrincipalId,s.Guest.ScopeIds,DateTimeOffset.UtcNow);
        r["personId"]=s.Guest.PersonId;
        r["workbookSectionKind"]="project";
        r["period"]=new JsonObject { ["start"]=start,["end"]=end,["precision"]="month" };
        await s.Repo.CommitAsync(RecordPartition.Catalog(s.Owner.TenantId),[RecordWrite.Create(r)],default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_after_dispatch_settles_one_batch_and_never_publishes_a_candidate(bool multipleBatches)
    {
        var s = await Create(question: BlazorQuestion);
        await AddProject(s, 1, "Blazor WebAssembly");
        if (multipleBatches) await AddProject(s, 2, "Mud Blazor");
        using var client = new CancellationTokenSource();
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new InvitationProvider { Pending = () => { dispatched.TrySetResult(); return finish.Task; } };
        using var ai = Matcher(s, provider);
        if (multipleBatches) s.Config["AiUsage:MaxOutputTokens"] = "320";
        var sent = false;
        var searching = s.Workspace.SearchAndConsumeCandidatesAsync(s.Owner, s.Challenge, ai,
            (_, _) => { sent = true; return Task.CompletedTask; }, client.Token);
        await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10));
        client.Cancel();
        finish.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => searching);
        Assert.False(sent);
        var p = RecordPartition.Catalog(s.Owner.TenantId);
        var gate = (await s.Store.ReadAsync(p, "system-ai-gate", default))!;
        Assert.Empty(gate.Value.Strings("active"));
        var execution = Assert.Single((await s.Store.QueryAsync(p, "aiExecution", null, null, 20, null, default)).Items);
        Assert.Equal("completed", execution.Value.Text("state"));
        Assert.DoesNotContain((await s.Store.QueryAsync(p, "idempotency", null, null, 100, null, default)).Items,
            entry => entry.Value.Text("mappingType") == "candidate");
        Assert.Equal(1, provider.Calls);
        Assert.Equal(multipleBatches ? "mixed" : "cached", (await FindSemantic(s, ai)).Mode);
        Assert.Equal(multipleBatches ? 2 : 1, provider.Calls);
    }

    [Fact]
    public async Task Occupied_AI_slot_does_not_dispatch_or_disclose_or_remove_the_other_run()
    {
        var s = await Create(question: BlazorQuestion);
        await AddProject(s, 1, "Blazor WebAssembly");
        var provider = new InvitationProvider();
        using var ai = Matcher(s, provider);
        var ledger = new AiLedger(s.Store, TimeProvider.System);
        var limits = AiLimits.Read(s.Config);
        await ledger.ReserveAsync("demo", "previous-search", AiModel.Read(s.Config, limits.OutputTokens), limits, 100, 100, default);
        var partition = RecordPartition.Catalog("demo");
        var before = (await s.Store.ReadAsync(partition, "system-ai-gate", default))!;
        var error = await Assert.ThrowsAsync<DomainException>(() => FindSemantic(s, ai));
        Assert.Equal(503, error.Status);
        Assert.Equal("CANDIDATE_AI_BUSY", error.Code);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(before.ETag, (await s.Store.ReadAsync(partition, "system-ai-gate", default))!.ETag);
        Assert.DoesNotContain((await s.Store.QueryAsync(partition, "idempotency", null, null, 100, null, default)).Items,
            entry => entry.Value.Text("mappingType") == "candidate");
        Assert.Single(await Candidates(s));
    }

    [Fact]
    public void Disconnect_before_dispatch_prevents_the_send()
    {
        using var caller = new CancellationTokenSource();
        var dispatch = new AiDispatchState(caller.Token);
        caller.Cancel();
        Assert.Throws<OperationCanceledException>(() => dispatch.MarkDispatched(default));
        Assert.True(dispatch.TryAbandonBeforeDispatch());
    }

    [Fact]
    public async Task Semantic_invitation_sends_only_selected_fields_and_rechecks_every_supporting_project()
    {
        var s=await Create(question:BlazorQuestion);
        await AddProject(s,1,"Blazor WebAssembly");
        await AddProject(s,2,"Mud Blazor");
        await AttachPeriod(s,1,"2021-01","2021-07");
        await AttachPeriod(s,2,"2021-08","2022-05");
        var provider=new InvitationProvider();
        using var ai=Matcher(s,provider);
        Assert.Equal("gpt-6-luna",s.Workspace.Capabilities().CandidateSearchModel);
        var page=await FindSemantic(s,ai);
        var candidate=Assert.Single(page.Items);
        Assert.Equal("openai",page.Mode);
        Assert.Equal(new AnonymousMatchSummary("listed","unknown","oneToTwoYears","Blazor"),candidate.Match);
        PrivateIdentifiersAbsent(s,page);
        var serialized=JsonSerializer.Serialize(page,Json);
        Assert.DoesNotContain("score",serialized);
        Assert.DoesNotContain("WebAssembly",serialized);
        var body=Assert.Single(provider.Bodies);
        Assert.False(body["store"]!.GetValue<bool>());
        Assert.True(body["response_format"]!["json_schema"]!["strict"]!.GetValue<bool>());
        var outgoing=body["messages"]![1]!["content"]!.GetValue<string>();
        Assert.Contains("Mud Blazor",outgoing);
        foreach(var privateValue in new[]{s.Sid,s.Guest.PersonId,s.Guest.PrincipalId,s.Owner.PersonId,"架空の職歴表","evidence-","experience-","2021-","2022-","sourceRefs","score"})
            Assert.DoesNotContain(privateValue,outgoing);
        Assert.Equal("cached",(await FindSemantic(s,ai)).Mode);
        Assert.Equal(1,provider.Calls);
        var partition=RecordPartition.Catalog(s.Owner.TenantId);
        var row=(await s.Repo.ReadAsync(partition,candidate.Token,default))!;
        Assert.Equal(2,row.Value["matchedUnits"]!.AsArray().Count);
        Assert.Null(row.Value["unit"]);
        Assert.DoesNotContain("Mud Blazor",row.Value.ToJsonString());
        var span=(await s.Repo.ReadAsync(partition,"evidence-I2",default))!;
        span.Value["validationState"]="revoked";
        await s.Repo.CommitAsync(partition,[RecordWrite.Replace(span.Value,span.ETag)],default);
        var session=await s.Chat.SessionAsync(s.Owner,s.Sid,default);
        var error=await Assert.ThrowsAsync<DomainException>(()=>s.Workspace.InviteAsync(s.Owner,s.Room,Key(),session.ETag,new(candidate.Token),default));
        Assert.Equal("SOURCE_REVOKED",error.Code);
    }

    [Fact]
    public async Task Semantic_search_is_not_lexically_prefiltered_and_invite_stays_explicit()
    {
        var s=await Create(question:new("自己保持回路の書き方","接点と出力コイルをどうつなぐか知りたい"));
        await AddProject(s,1,"ラダー","ラダーのスキャンタイムを考慮した設計を担当した。");
        await AttachPeriod(s,1,"2022-06","2023-02");
        var provider=new InvitationProvider { Select=_=>"direct_w1" };
        using var ai=Matcher(s,provider);
        Assert.Empty(await Candidates(s));
        var page=await FindSemantic(s,ai);
        var candidate=Assert.Single(page.Items);
        Assert.Equal(new AnonymousMatchSummary("direct","contributor","sixToTwelveMonths",null) { Activity="design" },candidate.Match);
        PrivateIdentifiersAbsent(s,page);
        Assert.DoesNotContain("ラダー",JsonSerializer.Serialize(page,Json));
        var room=await s.Workspace.ResolveRoomAsync(s.Owner,s.Room,default);
        Assert.Single(room.Participants);
        var invite=await s.Workspace.InviteAsync(s.Owner,s.Room,Key(),room.SessionEtag,new(candidate.Token),default);
        Assert.Equal("requested",invite.Status);
        var after=await FindSemantic(s,ai);
        Assert.Empty(after.Items);
        Assert.Equal("noSources",after.Mode);
        Assert.Equal(1,provider.Calls);
        await Assert.ThrowsAsync<DomainException>(()=>FindSemantic(s,ai,s.Guest));
        Assert.Equal(1,provider.Calls);
    }

    [Theory]
    [InlineData("direct_t2", null)]
    [InlineData("related_w999", null)]
    [InlineData("listed_w1", null)]
    [InlineData("listed_t2", "wrong-model")]
    public async Task Invalid_or_overstated_AI_evidence_does_not_produce_a_partial_list(string choice,string? responseModel)
    {
        var s=await Create(question:BlazorQuestion);
        await AddProject(s,1,"Blazor WebAssembly");
        var provider=new InvitationProvider { Select=_=>choice,ReturnedModel=responseModel };
        using var ai=Matcher(s,provider);
        var error=await Assert.ThrowsAsync<DomainException>(()=>FindSemantic(s,ai));
        Assert.Equal("CANDIDATE_AI_FAILED",error.Code);
        Assert.Equal(1,provider.Calls);
        Assert.Single(await Candidates(s)); // The explicit lexical path remains available.
    }

    [Fact]
    public async Task Generic_coding_is_not_proof_of_implementation_in_a_listed_technology()
    {
        var s=await Create(question:BlazorQuestion);
        await AddProject(s,1,"Blazor WebAssembly","コーディング");
        using var ai=Matcher(s,new InvitationProvider { Select=_=>"direct_w1" });
        var match=Assert.Single((await FindSemantic(s,ai)).Items).Match;
        Assert.Equal(new AnonymousMatchSummary("listed","unknown","unknown","Blazor"),match);
    }

    [Fact]
    public async Task Compatible_project_work_learning_and_repeated_projects_support_an_inference_but_do_not_create_a_claim()
    {
        var s = await Create(question: new("Terraformの始め方", "環境をコードで管理したいです。"));
        await AddProject(s, 1, "Terraform", "インフラの構築コードを実装した。", learning: "Terraformへの理解");
        await AddProject(s, 2, "Terraform", "クラウド環境を構築した。");
        await AttachPeriod(s, 1, "2020-01", "2020-08");
        await AttachPeriod(s, 2, "2020-06", "2021-05");
        var transport = new InvitationProvider { Work = _ => "w1", Learning = p => p.ContainsKey("k3") ? "k3" : "none" };
        using var ai = Matcher(s, transport);
        var result = Assert.Single((await FindSemantic(s, ai)).Items);
        Assert.Equal(["inferredPractice"],result.MatchingRoutes);
        var match = Assert.IsType<AnonymousMatchSummary>(result.Match);
        Assert.Equal("inferred",match.Relevance);
        Assert.Equal("high", match.Confidence);
        Assert.Equal(["projectWork","acquiredSkill","multipleProjects"],Assert.IsType<string[]>(match.Support));
        Assert.Equal("Terraform",match.Topic);
        Assert.Equal("contributor",match.Role);
        Assert.Equal("oneToTwoYears",match.PeriodBand);
        Assert.DoesNotContain("構築コード",JsonSerializer.Serialize(result,Json));
        PrivateIdentifiersAbsent(s,result);
        var payload = Assert.Single(transport.Bodies)["messages"]![1]!["content"]!.GetValue<string>();
        Assert.Contains("Terraformへの理解",payload);
        Assert.DoesNotContain("evidence-",payload);
        var cached = await FindSemantic(s, ai);
        Assert.Equal("cached",cached.Mode);
        Assert.Equal(match.Support, Assert.Single(cached.Items).Match!.Support);
        Assert.Equal(1,transport.Calls);
        // Revoking the second source must invalidate an invitation that used its support.
        var partition = RecordPartition.Catalog(s.Owner.TenantId);
        var tokenRow = (await s.Repo.ReadAsync(partition,result.Token,default))!.Value;
        Assert.Equal(2,tokenRow["matchedUnits"]!.AsArray().Count);
        var span = (await s.Repo.ReadAsync(partition,"evidence-F2",default))!;
        span.Value["validationState"] = "revoked";
        await s.Repo.CommitAsync(partition,[RecordWrite.Replace(span.Value,span.ETag)],default);
        var room = await s.Chat.SessionAsync(s.Owner,s.Sid,default);
        var revoked = await Assert.ThrowsAsync<DomainException>(() => s.Workspace.InviteAsync(
            s.Owner,s.Room,Key(),room.ETag,new(result.Token),default));
        Assert.Equal("SOURCE_REVOKED",revoked.Code);
    }

    [Theory]
    [InlineData("PostgreSQLのクエリ最適化への理解","high")]
    [InlineData("Pythonへの理解","moderate")]
    [InlineData("PostgreSQL","moderate")]
    public async Task Only_distinct_knowledge_of_the_selected_technology_adds_support(string learning,string confidence)
    {
        var s = await Create(question: new("PostgreSQLの性能改善", "クエリの速度を改善したい。"));
        await AddProject(s, 1, "PostgreSQL", "データベースの設計を担当した。", learning: learning);
        using var ai = Matcher(s,new InvitationProvider { Work = _ => "w1", Learning = _ => "k3" });
        var result = Assert.Single((await FindSemantic(s,ai)).Items).Match!;
        Assert.Equal(confidence,result.Confidence);
        Assert.Equal("inferred",result.Relevance);
        Assert.Equal(confidence == "high",result.Support!.Contains("acquiredSkill"));
    }

    [Theory]
    [InlineData("t2","none")]
    [InlineData("w1","w1")]
    [InlineData("w99","k3")]
    [InlineData("w1","k99")]
    public async Task Cross_kind_or_invented_support_is_rejected_before_publication(string work,string learning)
    {
        var s = await Create(question: BlazorQuestion);
        await AddProject(s, 1, "Blazor", "画面の実装を担当した。", learning: "Blazorへの理解");
        using var ai = Matcher(s,new InvitationProvider { Work = _ => work, Learning = _ => learning });
        var error = await Assert.ThrowsAsync<DomainException>(()=>FindSemantic(s,ai));
        Assert.Equal("CANDIDATE_AI_FAILED",error.Code);
    }

    [Fact]
    public async Task Technology_and_learning_without_matching_work_remain_listed_and_denials_cannot_be_promoted()
    {
        var s = await Create(question: BlazorQuestion);
        await AddProject(s, 1, "Blazor", "日程調整を担当", learning: "Blazorへの理解");
        await AddProject(s, 2, "Blazor", "プログラムを実装", learning: "Blazorは担当外", learningBasis: "not_experience");
        await AttachPeriod(s, 2, "2020-01","2023-01");
        var provider = new InvitationProvider {
            Work = p => p.ContainsKey("k3") ? "none" : "w1",
            Learning = p => p.ContainsKey("k3") ? "k3" : "none"
        };
        using var ai = Matcher(s,provider);
        var result = Assert.Single((await FindSemantic(s,ai)).Items);
        Assert.Equal(new AnonymousMatchSummary("listed","unknown","unknown","Blazor"),result.Match);
        Assert.DoesNotContain("担当外",Assert.Single(provider.Bodies).ToJsonString());
    }

    [Fact]
    public async Task Explicit_technical_duty_wins_even_when_the_model_picked_the_technology_list()
    {
        var s = await Create(question: new("PLCのラダーの書き方","動作を安定させたい。"));
        await AddProject(s, 1, "ラダー", "スキャンタイム（ラダーの実行時間）を考慮して設計した。");
        using var ai = Matcher(s,new InvitationProvider { Work = _ => "w1" });
        var result = Assert.Single((await FindSemantic(s,ai)).Items);
        Assert.Equal(new AnonymousMatchSummary("direct","contributor","unknown","ラダー") { Activity="design" },result.Match);
    }

    [Fact]
    public async Task A_slow_provider_does_not_hold_the_fence_and_concurrent_revocation_stops_publication()
    {
        var s=await Create(question:BlazorQuestion);
        await AddProject(s,1,"Blazor WebAssembly");
        var pending=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider=new InvitationProvider { Pending=async ()=>{ pending.SetResult(); await finish.Task; } };
        using var ai=Matcher(s,provider);
        var finding=FindSemantic(s,ai);
        try
        {
            await pending.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await s.Fence.BeforeEffectsAsync(s.Owner.TenantId,async ct=>
            {
                var partition=RecordPartition.Catalog(s.Owner.TenantId);
                var span=(await s.Repo.ReadAsync(partition,"evidence-I1",ct))!;
                span.Value["validationState"]="revoked";
                await s.Repo.CommitAsync(partition,[RecordWrite.Replace(span.Value,span.ETag)],ct);
                return true;
            },default).WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { finish.TrySetResult(); }
        var error=await Assert.ThrowsAsync<DomainException>(()=>finding);
        Assert.Equal("SOURCE_REVOKED",error.Code);
        var runs=await s.Repo.QueryAsync(RecordPartition.Catalog(s.Owner.TenantId),"aiRun",null,null,100,null,default);
        var run=Assert.Single(runs.Items,r=>r.Value.Text("operation")==InvitationBatch.Operation);
        Assert.Equal("failed",run.Value.Text("status"));
        Assert.Empty(await Candidates(s));
    }

    [Fact]
    public async Task Split_batches_cover_all_projects_without_a_twenty_batch_limit()
    {
        var s=await Create(question:BlazorQuestion);
        using var ai=Matcher(s,new());
        var source=new SearchUnit("u","guest","person","demo","fragment","","",["demo"],"active",true,
            Retriever.TaxonomyVersion,[],[],[],[],"");
        var projects=Enumerable.Range(0,135).Select(i=>new InvitationProject(source with { Id="u"+i },[],null,null,null,
            null,null,false,[new("プログラム設計を担当した",FactKind.Work,"source-"+i)])).ToArray();
        var limits=AiLimits.Read(s.Config) with {OutputTokens=512};
        var model=AiModel.Read(s.Config,limits.OutputTokens);
        var plan=InvitationBatch.Plan("ソフトウェア設計",projects,model,limits);
        Assert.True(plan.Length>20);
        Assert.Equal(projects.Select(p=>p.Unit.Id),plan.SelectMany(p=>p.Projects).Select(p=>p.Unit.Id));
        var wide=projects[0] with { Facts=Enumerable.Range(0,220).Select(i=>new InvitationFact("開発を担当",FactKind.Work,"f"+i)).ToArray() };
        var split=InvitationBatch.Plan("ソフトウェア設計",[wide],model,limits);
        Assert.Equal(wide.Facts,split.SelectMany(b=>b.Projects).SelectMany(p=>p.Facts).ToArray());
        Assert.All(split,b=>Assert.True(System.Text.Encoding.UTF8.GetByteCount(AiCodecs.SerializeRequest(b.Request(model,limits.OutputTokens)))+256<=limits.InputTokens));
        Assert.Throws<AiException>(()=>plan[0].Parse(new()));
        Assert.Throws<DomainException>(()=>InvitationBatch.Plan("質問",projects,model,limits with { InputTokens=10 }));
    }

    [Fact]
    public void Fragmented_evidence_is_rejoined_only_for_the_same_project_and_does_not_count_twice()
    {
        var unit = new SearchUnit("a","person-1","person","demo","project","","",["demo"],"active",true,
            Retriever.TaxonomyVersion,[],[],[],[],"");
        var first = new InvitationProject(unit,[],null,null,null,null,null,false,
            [new("Kubernetes",FactKind.Technology,"list")]);
        var second = first with { Facts = [new("コンテナ基盤を構築",FactKind.Work,"task"),
            new("Kubernetes の運用知識",FactKind.Learning,"task")] };
        var listed = new InvitationDecision(InvitationMatch.Listed,0);
        var supports = new InvitationDecision(InvitationMatch.None,-1,0,1);
        var combined = AnonymousWorkspaceService.CombineDecisions("Kubernetesの使い方",
            [(first,listed),(second,supports)]);
        var match = Assert.Single(combined).Match;
        Assert.Equal(InvitationMatch.Inferred,match.Match);
        Assert.Equal(PracticeSupport.AcquiredSkill,Assert.Single(
            InvitationRanking.Rank([match],new DateOnly(2026,12,28))).Support);
        var separate = AnonymousWorkspaceService.CombineDecisions("Kubernetesの使い方",
            [(first,listed),(second with { Unit = unit with { Id="b",UnitId="project-other" } },supports)]);
        Assert.Equal(InvitationMatch.Listed,Assert.Single(separate).Match.Match);
    }

    [Fact]
    public async Task Second_batch_failure_cannot_publish_first_batch_or_issue_a_token()
    {
        var s=await Create(question:BlazorQuestion);
        await AddProject(s,1,"Blazor WebAssembly");
        await AddProject(s,2,"Mud Blazor");
        var provider=new InvitationProvider();
        provider.Select=_=>provider.Calls==1?"listed_t2":"invented";
        using var ai=Matcher(s,provider);
        s.Config["AiUsage:MaxOutputTokens"]="320";
        var emitted=false;
        var failure=await Assert.ThrowsAsync<DomainException>(()=>s.Workspace.SearchAndConsumeCandidatesAsync(s.Owner,s.Challenge,ai,(_,_)=>{emitted=true;return Task.CompletedTask;},default));
        Assert.Equal("CANDIDATE_AI_FAILED",failure.Code);
        Assert.Equal(2,provider.Calls);
        Assert.False(emitted);
        var maps=await s.Store.QueryAsync(RecordPartition.Catalog(s.Owner.TenantId),"idempotency",null,null,100,null,default);
        Assert.DoesNotContain(maps.Items,r=>r.Value.Text("mappingType")=="candidate");
    }

    [Fact]
    public async Task Private_or_ineligible_technology_is_not_sent_and_configuration_is_fail_closed()
    {
        var s=await Create(question:BlazorQuestion);
        Assert.Null(s.Workspace.Capabilities().CandidateSearchModel);
        await AddProject(s,1,"Blazor WebAssembly",kind:"skill_statement");
        await AddProject(s,2,"contact@example.com");
        await AddProject(s,3,"https://invalid.example.com/");
        await AddProject(s,4,"Azure",basis:"qualification");
        await AddProject(s,5,"Docker",learning:"private@example.com の講座");
        var provider=new InvitationProvider { Select=_=>"none" };
        using var ai=Matcher(s,provider);
        Assert.Empty((await FindSemantic(s,ai)).Items);
        var body=Assert.Single(provider.Bodies);
        var input=body["messages"]![1]!["content"]!.GetValue<string>();
        Assert.DoesNotContain("example.com",input);
        Assert.DoesNotContain("WebAssembly",input);
        Assert.DoesNotContain("Azure",input);
        s.Config["AiUsage:Stopped"]="true";
        Assert.Null(s.Workspace.Capabilities().CandidateSearchModel);
        var failure=await Assert.ThrowsAsync<DomainException>(()=>FindSemantic(s,ai));
        Assert.Equal("CANDIDATE_AI_DISABLED",failure.Code);
        Assert.Single(provider.Bodies);
    }
}
