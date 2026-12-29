using System.Globalization;
using System.Text.RegularExpressions;

namespace Dse.Domain;

// Points are per question. They are never written to a profile or exposed by the API.
public enum InvitationMatch { None, Listed, Inferred, Related, Direct }
public enum WorkRole { Unknown, Assisted, Contributor, Lead }
[Flags]
public enum PracticeSupport { None = 0, AcquiredSkill = 1, MultipleProjects = 2 }
public sealed record MatchedProject(SearchUnit Unit, InvitationMatch Match, WorkRole Role, ExperiencePeriod? Period, bool Ongoing)
{
    // These are server-side source bindings. No text, IDs or exact scores go to the client.
    public string? TechnologyKey { get; init; }
    public string? TechnologyEvidence { get; init; }
    public string? WorkEvidence { get; init; }
    public bool AcquiredSkill { get; init; }
}
public sealed record RankedCollaborator(string PersonId, InvitationMatch Match, WorkRole Role, int Months, int Score, SearchUnit[] Sources)
{
    public PracticeSupport Support { get; init; }
}

public static partial class InvitationRanking
{
    public const string Version = "invitation-ranking-v3";

    // Only examine work that was actually selected. A title or a technology list
    // elsewhere in the same workbook is not evidence of a leadership role.
    [GeneratedRegex(@"未経験|未実施|希望|予定|を学習|ではない|せず|していない|していません|しなかった|担当外|他の担当|未担当|見学|指導された|主導者のもと")]
    private static partial Regex Uncertain();
    [GeneratedRegex(@"補助|補佐|手伝|アシスタント|サポート役|指導を受け|指示のもと|指示の下|支援として")]
    private static partial Regex Assistance();
    [GeneratedRegex(@"主導|統括|責任者として|リーダーとして|をリード|を指導|への指導|指導した|指導を担当|指導しました|育成を担当")]
    private static partial Regex Leadership();
    [GeneratedRegex(@"担当|設計|実装|開発|構築|コーディング|テスト|試験|検証|運用|保守|改修|作成|導入|移行|分析|調査|改善|要件定義|対応した|実施|製作|制作|執筆|調整を行|策定|支援した|(?:測定|計測|実測|評価|照合|調整|確認)し|を測(?:り|っ)")]
    private static partial Regex Contributed();

    public static WorkRole RoleOf(string work, string? registeredRole = null)
    {
        if (string.IsNullOrWhiteSpace(work) || Uncertain().IsMatch(work)) return WorkRole.Unknown;
        if (Assistance().IsMatch(work) || Assistance().IsMatch(registeredRole ?? "")) return WorkRole.Assisted;
        if (Leadership().IsMatch(work) ||
            (registeredRole is "設計リーダー" or "設計責任者" && work.Contains("設計", StringComparison.Ordinal)) ||
            (registeredRole is "実装リーダー" or "実装責任者" && work.Contains("実装", StringComparison.Ordinal)))
            return WorkRole.Lead;
        // A project-wide title alone cannot establish leadership of a particular task.
        if (Contributed().IsMatch(work) || registeredRole is "担当" or "実装担当" or "設計担当" or "開発担当" or "評価担当" or "回路担当")
            return WorkRole.Contributor;
        return WorkRole.Unknown;
    }

    // Return only coarse labels derived from the work cited for that role.
    public static string? ActivityOf(string work)
    {
        if (work.Contains("実装", StringComparison.Ordinal) || work.Contains("コーディング", StringComparison.Ordinal)) return "implementation";
        if (work.Contains("設計", StringComparison.Ordinal)) return "design";
        if (work.Contains("試験", StringComparison.Ordinal) || work.Contains("テスト", StringComparison.Ordinal)) return "testing";
        if (work.Contains("運用", StringComparison.Ordinal) || work.Contains("保守", StringComparison.Ordinal)) return "operations";
        return null;
    }

    public static int PeriodPoints(int months) => months switch
    {
        >= 24 => 20, >= 12 => 16, >= 6 => 12, >= 3 => 8, >= 1 => 4, _ => 0
    };

    public static int Points(InvitationMatch match, WorkRole role, int months, PracticeSupport support = PracticeSupport.None)
    {
        var duration = PeriodPoints(months);
        var responsibility = role switch
        {
            WorkRole.Lead => 20, WorkRole.Contributor => 14, WorkRole.Assisted => 7, _ => 0
        };
        return match switch
        {
            InvitationMatch.Direct => 60 + responsibility + duration,
            InvitationMatch.Related => 45 + responsibility + duration,
            InvitationMatch.Inferred => 36 + (support.HasFlag(PracticeSupport.AcquiredSkill) ? 8 : 0)
                + (support.HasFlag(PracticeSupport.MultipleProjects) ? 8 : 0) + responsibility + duration,
            InvitationMatch.Listed => 20 + duration / 4,
            _ => 0
        };
    }

    // Count distinct, evidenced calendar months. Never add a cached "months"
    // value to another one, since two projects can run concurrently.
    private static int Months(IEnumerable<MatchedProject> projects, DateOnly today)
    {
        static int Month(DateOnly d) => d.Year * 12 + d.Month - 1;
        static bool Parse(string? s, out DateOnly date) =>
            DateOnly.TryParseExact(s?.Length == 7 ? s + "-01" : s, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
        List<(int From, int To)> ranges = [];
        foreach (var project in projects)
        {
            if (project.Period is not { Precision: "month" or "day" } period ||
                !Parse(period.Start, out var start) || start > today) continue;
            var end = today;
            if (period.End is null)
            {
                if (!project.Ongoing) continue;
            }
            else if (!Parse(period.End, out end) || end < start) continue;
            ranges.Add((Month(start), Math.Min(Month(end), Month(today))));
        }
        int count = 0, last = -1;
        foreach (var range in ranges.OrderBy(r => r.From))
        {
            count += Math.Max(0, range.To - Math.Max(range.From, last + 1) + 1);
            last = Math.Max(last, range.To);
        }
        return count;
    }

    private static RankedCollaborator ScoreGroup(MatchedProject[] selected, DateOnly today)
    {
        var first = selected[0];
        var role = first.Match == InvitationMatch.Listed ? WorkRole.Unknown : selected.Max(x => x.Role);
        var months = Months(selected, today);
        var sources = selected.Select(p => p.Unit);
        var support = PracticeSupport.None;
        if (first.Match == InvitationMatch.Inferred)
        {
            if (selected.Any(p => p.AcquiredSkill)) support |= PracticeSupport.AcquiredSkill;
            // Splitting a request, repeating a list cell or reprojecting the same
            // duty must never count as having worked on another project.
            if (selected.Any(a => selected.Any(b => a.Unit.UnitId != b.Unit.UnitId &&
                a.TechnologyEvidence != b.TechnologyEvidence && a.WorkEvidence != b.WorkEvidence)))
                support |= PracticeSupport.MultipleProjects;
        }
        return new(first.Unit.EntityId, first.Match, role, months, Points(first.Match, role, months, support),
            sources.DistinctBy(u => u.Id).ToArray()) { Support = support };
    }

    public static RankedCollaborator[] Rank(IEnumerable<MatchedProject> projects, DateOnly today) =>
        projects.Where(p => p.Match != InvitationMatch.None)
            .GroupBy(p => (p.Unit.EntityId, p.Match, Topic: p.Match == InvitationMatch.Inferred ? p.TechnologyKey : null))
            .Select(group => ScoreGroup(group.ToArray(), today))
            // Keep an explicit statement when present. Otherwise choose one coherent
            // body of evidence; never borrow a longer period or role from another.
            .GroupBy(x => x.PersonId, StringComparer.Ordinal)
            .Select(person => person.OrderByDescending(x => x.Match == InvitationMatch.Direct)
                .ThenByDescending(x => x.Score).ThenByDescending(x => x.Match).ThenByDescending(x => x.Role)
                .ThenByDescending(x => x.Months).ThenBy(x => x.Sources[0].Id, StringComparer.Ordinal).First())
            .OrderByDescending(p => p.Score).ThenByDescending(p => p.Match)
            .ThenByDescending(p => p.Role).ThenByDescending(p => p.Months)
            .ThenBy(p => p.PersonId, StringComparer.Ordinal).ToArray();
}
