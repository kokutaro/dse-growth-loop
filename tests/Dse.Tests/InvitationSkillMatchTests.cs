using System.Text.Json;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public class InvitationSkillMatchTests
{
    private static readonly SearchAccess Access = new("demo", ["demo"]);

    [Fact]
    public void Japanese_questions_keep_technical_identifiers_and_normalize_width()
    {
        var request = AnonymousWorkspaceService.Conditions(
            "ﾗﾀﾞｰの書き方とＢｌａｚｏｒの使い方。C#、.NETでNode.jsやC++を使う。2026年。Blazor.");
        Assert.Equal(["ラダー", "blazor", "c#", ".net", "node.js", "c++"], request.SpecificSkills);
        request.Validate();
    }

    [Fact]
    public void Only_server_created_invitation_queries_prefetch_person_technology_evidence()
    {
        var request = AnonymousWorkspaceService.Conditions("Blazorの使い方");
        var query = CosmosCatalog.BuildQuery(request, Access);
        const string personContent = "u.entityType = 'person' AND EXISTS(SELECT VALUE t FROM t IN u.specificSkills.contentTerms";
        Assert.Contains(personContent, query.QueryText);
        Assert.DoesNotContain("blazor", query.QueryText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(query.GetQueryParameters(), p => p.Name.StartsWith("@skillQuery") && p.Value.Equals("blazor"));

        var external = JsonSerializer.Deserialize<SearchRequest>(
            """{"categories":[],"signalIds":[],"terms":["blazor"],"matchInvitationTechnologies":true}""",
            JsonSerializerOptions.Web)!;
        Assert.False(external.MatchInvitationTechnologies);
        Assert.DoesNotContain(personContent, CosmosCatalog.BuildQuery(external, Access).QueryText);
    }

    private static SpecificSkill Grounded(string text, string basis, string kind)
    {
        var item = new SpecificSkill(text, null, "source", text)
        {
            Basis = basis, ContentKind = kind, ContextPolicy = SpecificSkillRules.ContextPolicy
        };
        return item with { Analysis = SkillElements.Analyze(item, text, "person", null) };
    }

    [Theory]
    [InlineData("Blazor WebAssembly", "Blazor", true)]
    [InlineData("Radzen Blazor", "Blazor", true)]
    [InlineData("MyBlazor", "Blazor", false)]
    [InlineData("GitHub", "Git", false)]
    [InlineData("C++", "C#", false)]
    public void Only_literal_technology_names_match_without_changing_experience_search(string listed, string term, bool matches)
    {
        var work = Grounded("画面を設計した", "experience", "skill_statement");
        var tech = Grounded(listed, "knowledge", "technology_list") with { NormalizationCandidate = term };
        var skills = new SpecificSkills(SpecificSkillRules.Version, "extracted", [work, tech]);
        var unit = new SearchUnit("projection", "guest", "person", "demo", "project", "架空資料",
            work.Raw + "\n" + listed, ["demo"], "active", true, Retriever.TaxonomyVersion, [], [], [], [], "source_checked")
            { SpecificSkills = skills };
        var invitation = AnonymousWorkspaceService.Conditions(term + "の使い方について");
        Assert.Equal(matches, Retriever.Search([unit], invitation, Access).Candidates.Any());
        Assert.Empty(Retriever.Search([unit], invitation with { MatchInvitationTechnologies = false }, Access).Candidates);
        Assert.Empty(Retriever.Search([unit with { Summary = work.Raw }], invitation, Access).Candidates);
        Assert.Empty(Retriever.Search([unit with { SpecificSkills = skills with { Items = [tech] } }], invitation, Access).Candidates);
        Assert.Equal([work.Raw], skills.SearchTerms);
    }
}
