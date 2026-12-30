using System.Text.RegularExpressions;
using Dse.Domain;

namespace Dse.Infrastructure;

public sealed partial class AnonymousWorkspaceService
{
    internal sealed record ProjectMatch(MatchedProject Match, string TopicEvidence, string Work);

    [GeneratedRegex(@"^(?:(?:基本設計|詳細設計|設計|実装|開発|コーディング|プログラミング|単体試験|結合試験|試験|テスト|要件定義)(?:から|までの工程|からの|、|・|と|及び|および|\s)*)+(?:を担当|を実施|した|を担当した|を実施した|を担当しました)?[。.]?$",
        RegexOptions.NonBacktracking)]
    private static partial Regex GenericDuty();

    private static IEnumerable<string> QuestionTerms(string question) =>
        SkillTokens().Matches(SpecificSkillRules.Normalize(question)).Select(m => m.Value.TrimEnd('.'))
            .Where(t => t.Length >= 2 && t.Any(char.IsLetter)).Distinct(StringComparer.Ordinal);

    // A generic duty can support a hypothesis, never a direct claim. Check the
    // whole project here, even when a large project was split across API calls.
    private static InvitationFact? ListedAlternative(string question, string duty, InvitationFact[] facts)
    {
        if (!GenericDuty().IsMatch(duty.Trim())) return null;
        foreach (var word in QuestionTerms(question))
        {
            if (SkillTextMatch.Matches(duty, word)) continue;
            var listed = facts.FirstOrDefault(f => f.Kind == FactKind.Technology && SkillTextMatch.Matches(f.Text, word));
            if (listed is not null) return listed;
        }
        return null;
    }

    internal static ProjectMatch[] CombineDecisions(string question,
        IEnumerable<(InvitationProject Project, InvitationDecision Decision)> decisions)
    {
        List<ProjectMatch> result = [];
        foreach (var parts in decisions.GroupBy(x => x.Project.Unit.Id, StringComparer.Ordinal))
        {
            var (project, decision) = parts.MaxBy(x => x.Decision.Match);
            if (decision.Match == InvitationMatch.None) continue;
            var unit = project.Unit;
            var fact = project.Facts[decision.FactIndex];
            var match = decision.Match;
            if (fact.Kind == FactKind.Work)
            {
                var fallback = ListedAlternative(question, fact.Text, parts.SelectMany(x => x.Project.Facts).ToArray());
                if (fallback is null)
                {
                    result.Add(new(new(unit, match, InvitationRanking.RoleOf(fact.Text, project.RegisteredRole),
                        project.Period, project.Ongoing), fact.Text, fact.Text));
                    continue;
                }
                fact = fallback;
            }

            var tech = SpecificSkillRules.Normalize(fact.Text);
            var key = QuestionTerms(question).FirstOrDefault(t => SkillTextMatch.Matches(tech, t)) ?? tech;
            // A rejected or explicitly non-practised claim must not become a
            // positive through another cell of this project.
            if (unit.SpecificSkills?.Items?.Any(x => x.Basis == "not_experience" &&
                x.Analysis?.QuoteState == "quote_verified" && SkillTextMatch.Matches(x.Raw, key)) == true) continue;

            // The model can select a list entry even though a more specific verified
            // duty names the very same technology. Require both that exact name and
            // an action on the same line. Never upgrade an unrelated or "none" project.
            var explicitDuty = parts.SelectMany(x => x.Project.Facts)
                .Where(w => w.Kind == FactKind.Work && SkillTextMatch.Matches(w.Text, tech) &&
                    InvitationRanking.ActivityOf(w.Text) is not null && InvitationRanking.RoleOf(w.Text) != WorkRole.Unknown)
                .OrderByDescending(w => InvitationRanking.RoleOf(w.Text, project.RegisteredRole)).FirstOrDefault();
            if (explicitDuty is not null)
            {
                result.Add(new(new(unit, InvitationMatch.Direct, InvitationRanking.RoleOf(explicitDuty.Text, project.RegisteredRole),
                    project.Period, project.Ongoing), explicitDuty.Text, explicitDuty.Text));
                continue;
            }

            var work = parts.Where(x => x.Decision.WorkIndex >= 0)
                .Select(x => x.Project.Facts[x.Decision.WorkIndex])
                .FirstOrDefault(w => w.Kind == FactKind.Work && SpecificSkillRules.Normalize(w.Text) != tech &&
                    InvitationRanking.RoleOf(w.Text, project.RegisteredRole) != WorkRole.Unknown);
            if (work is null)
            {
                result.Add(new(new(unit, InvitationMatch.Listed, WorkRole.Unknown, project.Period, project.Ongoing),
                    fact.Text, ""));
                continue;
            }

            var acquired = parts.Where(x => x.Decision.LearningIndex >= 0)
                .Select(x => x.Project.Facts[x.Decision.LearningIndex])
                .Any(k => k.Kind == FactKind.Learning && SpecificSkillRules.Normalize(k.Text) != tech &&
                    k.Text != work.Text && (SkillTextMatch.Matches(k.Text, key) || SkillTextMatch.Matches(k.Text, tech)));
            var inferred = new MatchedProject(unit, InvitationMatch.Inferred,
                InvitationRanking.RoleOf(work.Text, project.RegisteredRole), project.Period, project.Ongoing)
            {
                TechnologyKey = key, TechnologyEvidence = fact.EvidenceId, WorkEvidence = work.EvidenceId,
                AcquiredSkill = acquired
            };
            result.Add(new(inferred, fact.Text, work.Text));
        }
        return result.ToArray();
    }
}
