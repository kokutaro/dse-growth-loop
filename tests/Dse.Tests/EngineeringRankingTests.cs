using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

// Work excerpts and periods from the four dummy workbooks. Relevance is fixed
// in this fixture to test the ranking stage independently of model quality.
public sealed class EngineeringRankingTests
{
    private static InvitationProject Project(string person, int number, string start, string end, string role, string quote)
    {
        var id = $"{person}-{number}";
        var unit = new SearchUnit(id, person, "person", "demo", id, "", "", ["demo"], "active", true,
            Retriever.TaxonomyVersion, [], [], [], [], "");
        return new(unit, [], null, null, null, role, new(start, end, "month", null), false,
            [new(quote, FactKind.Work, $"work-{id}")]);
    }

    private static RankedCollaborator[] Rank(string title, params (InvitationProject Project, InvitationMatch Relevance)[] cases)
    {
        var matches = AnonymousWorkspaceService.CombineDecisions(title,
            cases.Select(c => (c.Project, new InvitationDecision(c.Relevance, 0))));
        return InvitationRanking.Rank(matches.Select(x => x.Match), new DateOnly(2026, 12, 29));
    }

    [Fact]
    public void Only_related_engineering_work_contributes_months_and_design_lead_is_task_specific()
    {
        var cover = Project("M02", 7, "2025-10", "2026-12", "設計担当", "卓上外観検査機の板金筐体と遮光カバーの詳細設計を担当しました。");
        var duct = Project("M02", 5, "2023-07", "2024-09", "設計担当", "基板の発熱分布をもとに通風ダクトを設計し");
        var board = Project("E01", 7, "2025-01", "2026-12", "設計リーダー", "筐体担当と密閉時の基板温度を測り");
        var optical = Project("M01", 7, "2025-01", "2026-12", "設計リーダー", "レンズから治具までの寸法公差を積み上げ");
        var results = Rank("遮光カバーを閉じると筐体内に熱がこもる",
            (board, InvitationMatch.Related), (optical, InvitationMatch.None), (cover, InvitationMatch.Direct),
            (duct, InvitationMatch.Direct), (cover, InvitationMatch.Direct));
        Assert.Equal(["M02", "E01"], results.Select(x => x.PersonId));
        Assert.Equal([30, 24], results.Select(x => x.Months));
        Assert.Equal([94, 79], results.Select(x => x.Score));
        Assert.All(results, x => Assert.Equal(WorkRole.Contributor, x.Role));
        Assert.Equal(2, results.First().Sources.Length);
    }

    [Fact]
    public void Equal_scores_use_distinct_months_when_both_durations_exceed_two_years()
    {
        var frame = Project("M01", 6, "2023-01", "2024-12", "設計リーダー", "搬送停止直後の振動を加速度計で測定し");
        var motion = Project("M01", 7, "2025-01", "2026-12", "設計リーダー", "回路担当と位置決め完了信号と撮像開始の時間差を計測しました。");
        var trigger = Project("E02", 6, "2024-10", "2025-06", "設計担当", "目標位置での撮像信号の出力を実装しました。");
        var timing = Project("E02", 7, "2025-07", "2026-12", "設計担当", "照明担当と点灯から露光までの待ち時間を調整しました。");
        var ranked = Rank("高速搬送を止めた直後だけワークが揺れる",
            (trigger, InvitationMatch.Direct), (timing, InvitationMatch.Direct),
            (frame, InvitationMatch.Direct), (motion, InvitationMatch.Direct));
        Assert.Equal(["M01", "E02"], ranked.Select(x => x.PersonId));
        Assert.Equal([48, 27], ranked.Select(x => x.Months));
        Assert.All(ranked, r =>
        {
            Assert.Equal(94, r.Score);
            Assert.Equal(WorkRole.Contributor, r.Role);
            Assert.Equal(2, r.Sources.Length);
        });
    }

    [Fact]
    public void Changing_the_question_selects_a_different_specialist_from_the_same_device_projects()
    {
        var led = Project("E01", 6, "2022-04", "2024-12", "設計リーダー", "LED定電流駆動回路の設計を主導し");
        var exposure = Project("E01", 7, "2025-01", "2026-12", "設計リーダー", "撮像担当と点灯電流と露光信号を同時に測定し");
        var trigger = Project("E02", 6, "2024-10", "2025-06", "設計担当", "エンコーダーのパルスを数えるFPGA回路を設計し");
        var camera = Project("E02", 7, "2025-07", "2026-12", "設計担当", "照明担当と点灯から露光までの待ち時間を調整しました。");
        var light = Rank("LEDの発光時間を短くすると明るさがばらつく",
            (camera, InvitationMatch.Related), (led, InvitationMatch.Direct), (exposure, InvitationMatch.Direct));
        Assert.Equal(["E01", "E02"], light.Select(x => x.PersonId));
        Assert.Equal([57, 18], light.Select(x => x.Months));
        Assert.Equal([WorkRole.Lead, WorkRole.Contributor], light.Select(x => x.Role));
        Assert.Equal([100, 75], light.Select(x => x.Score));

        var frames = Rank("FPGAの撮像トリガーでフレームが抜ける",
            (led, InvitationMatch.None), (exposure, InvitationMatch.Related),
            (trigger, InvitationMatch.Direct), (camera, InvitationMatch.Direct));
        Assert.Equal(["E02", "E01"], frames.Select(x => x.PersonId));
        Assert.Equal([27, 24], frames.Select(x => x.Months));
        Assert.Equal([94, 79], frames.Select(x => x.Score));
    }
}
