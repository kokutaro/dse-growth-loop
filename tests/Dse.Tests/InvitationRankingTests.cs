using Dse.Domain;
using Xunit;

namespace Dse.Tests;

public class InvitationRankingTests
{
    private static readonly DateOnly Today = new(2026, 12, 28);
    private static MatchedProject Example(string id, string? start, string? end,
        InvitationMatch match = InvitationMatch.Direct, WorkRole role = WorkRole.Contributor, bool ongoing = false) =>
        new(new SearchUnit(id + start, id, "person", "demo", "unit", "", "", ["demo"], "active", true,
            Retriever.TaxonomyVersion, [], [], [], [], ""), match, role, new(start, end, "month", null), ongoing);

    [Fact]
    public void More_independent_support_changes_the_order_with_equal_role_and_months()
    {
        MatchedProject Inferred(string person, string source, string start, string end, bool acquired = false)
        {
            var item = Example(person,start,end,InvitationMatch.Inferred);
            return item with { Unit = item.Unit with { UnitId = source }, TechnologyKey = "terraform",
                AcquiredSkill = acquired, WorkEvidence = "w-" + source, TechnologyEvidence = "t-" + source };
        }
        var a = Inferred("A","one","2021-01","2022-05");
        var b = Inferred("B","two","2021-01","2021-07",true);
        var c = Inferred("B","three","2021-06","2022-05");
        var ranked = InvitationRanking.Rank([a,a,b,c,c,
            Example("C","2021-01","2022-05",InvitationMatch.Listed),
            Example("D","2021-01","2022-05")], Today);
        Assert.Equal(["D","B","A","C"], ranked.Select(p => p.PersonId));
        Assert.Equal([90,82,66,24], ranked.Select(p => p.Score));
        Assert.All(ranked,p => Assert.Equal(17,p.Months));
        Assert.Equal(PracticeSupport.AcquiredSkill | PracticeSupport.MultipleProjects, ranked[1].Support);
        Assert.Equal(PracticeSupport.None,ranked[2].Support);
        Assert.Single(ranked[2].Sources);
        Assert.Equal(2,ranked[1].Sources.Length);
    }

    [Fact]
    public void Different_technologies_or_repeated_source_cells_do_not_add_independent_support()
    {
        var a = Example("A","2021-01","2021-07",InvitationMatch.Inferred) with
            { TechnologyKey="postgresql",WorkEvidence="work",TechnologyEvidence="tech" };
        var b = Example("A","2021-08","2022-05",InvitationMatch.Inferred) with
            { TechnologyKey="python",WorkEvidence="other",TechnologyEvidence="other-tech" };
        b = b with { Unit = b.Unit with { UnitId = "other" } };
        var different = Assert.Single(InvitationRanking.Rank([a,b],Today));
        Assert.Equal(PracticeSupport.None,different.Support);
        Assert.Single(different.Sources);
        Assert.Equal(10,different.Months);
        foreach (var duplicate in new[] { b with { WorkEvidence="work" }, b with { TechnologyEvidence="tech" },
                     b with { Unit = b.Unit with { UnitId = a.Unit.UnitId } } })
            Assert.Equal(PracticeSupport.None,Assert.Single(InvitationRanking.Rank(
                [a,duplicate with { TechnologyKey="postgresql" }],Today)).Support);
    }

    [Fact]
    public void Related_lead_can_outrank_a_direct_assistant_and_listed_never_implies_practice()
    {
        var ranked = InvitationRanking.Rank([
            Example("A","2022-06","2023-02"),
            Example("B","2020-01","2021-06",role:WorkRole.Assisted),
            Example("C","2021-01","2022-12",InvitationMatch.Related,WorkRole.Lead),
            Example("D","2021-01","2021-07",InvitationMatch.Listed,WorkRole.Lead),
            Example("D","2021-08","2022-05",InvitationMatch.Listed),
            Example("E","2020-01","2024-01",InvitationMatch.None)
        ], Today);
        Assert.Equal(["A","C","B","D"], ranked.Select(x => x.PersonId));
        Assert.Equal([86,85,83,24], ranked.Select(x => x.Score));
        Assert.Equal([9,24,18,17], ranked.Select(x => x.Months));
        Assert.Equal(WorkRole.Unknown,ranked.Last().Role);
        Assert.Equal(2,ranked.Last().Sources.Length);
    }

    [Fact]
    public void Union_is_per_person_and_best_relevance_excludes_unrelated_role_or_time()
    {
        var a = Example("A","2020-01","2020-08");
        var b = Example("A","2020-05","2020-12");
        var c = Example("A","2000-01","2019-12",InvitationMatch.Related,WorkRole.Lead);
        var result = Assert.Single(InvitationRanking.Rank([b,c,a,a], Today));
        Assert.Equal(12,result.Months);
        Assert.Equal(90,result.Score);
        Assert.Equal(2,result.Sources.Length);
        Assert.Equal(WorkRole.Contributor,result.Role);
    }

    [Fact]
    public void Missing_or_unreliable_dates_are_not_open_ended_and_future_months_are_excluded()
    {
        var ranked = InvitationRanking.Rank([
            Example("A","2026-09",null,ongoing:true),
            Example("B","2026-12","2027-02"),
            Example("C","2026-04",null),
            Example("D",null,"2026-01"),
            Example("E","2026-13","2026-09"),
            Example("F","2027-01","2027-10"),
            Example("G","2026-11","2026-09")
        ], Today);
        Assert.Equal([4,1,0,0,0,0,0],ranked.Select(x => x.Months));
        Assert.Equal(["A","B","C","D","E","F","G"],ranked.Select(x => x.PersonId));
    }

    [Theory]
    [InlineData("開発の主導","SE",WorkRole.Lead)]
    [InlineData("位置決め機構を設計しました。","設計リーダー",WorkRole.Lead)]
    [InlineData("光量を測り、露光時間を確認しました。","設計リーダー",WorkRole.Contributor)]
    [InlineData("基板の温度を測定しました。","評価補助",WorkRole.Assisted)]
    [InlineData("点灯の遅れを調整しました。",null,WorkRole.Contributor)]
    [InlineData("温度を測定していません。","評価担当",WorkRole.Unknown)]
    [InlineData("治具の公差を確認しました。","設計補助",WorkRole.Assisted)]
    [InlineData("ラダーの設計を担当","SE",WorkRole.Contributor)]
    [InlineData("ラダーの設計を担当","設計責任者",WorkRole.Lead)]
    [InlineData("ラダーの設計を担当","実装責任者",WorkRole.Contributor)]
    [InlineData("コンポーネントを実装","実装リーダー",WorkRole.Lead)]
    [InlineData("移行作業の補助を担当","PG",WorkRole.Assisted)]
    [InlineData("テストを実施","リーダー補佐",WorkRole.Assisted)]
    [InlineData("開発リーダーとして指導を受けた",null,WorkRole.Assisted)]
    [InlineData("Blazor","SE",WorkRole.Unknown)]
    [InlineData("PLC","プロジェクトリーダー",WorkRole.Unknown)]
    [InlineData("設計を主導したいと希望",null,WorkRole.Unknown)]
    public void Only_selected_work_supports_the_role(string work, string? registeredRole, WorkRole expected) =>
        Assert.Equal(expected, InvitationRanking.RoleOf(work,registeredRole));

    [Theory]
    [InlineData(0,0)][InlineData(1,4)][InlineData(2,4)][InlineData(3,8)][InlineData(5,8)]
    [InlineData(6,12)][InlineData(11,12)][InlineData(12,16)][InlineData(23,16)]
    [InlineData(24,20)][InlineData(96,20)]
    public void Month_bands_are_capped_and_discounted_for_listed_technologies(int months, int bonus)
    {
        Assert.Equal(80+bonus,InvitationRanking.Points(InvitationMatch.Direct,WorkRole.Lead,months));
        Assert.Equal(20+bonus/4,InvitationRanking.Points(InvitationMatch.Listed,WorkRole.Lead,months));
        Assert.Equal(0,InvitationRanking.Points(InvitationMatch.None,WorkRole.Lead,months));
    }
}
