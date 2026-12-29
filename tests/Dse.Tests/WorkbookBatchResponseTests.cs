using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public sealed class WorkbookBatchResponseTests
{
    private static StoredRecord Cell(string id, string span, string text, bool date = false)
    {
        var cell = new CellSource("架空", span.Split(':')[0], span, "visible", false, false,
            date ? "n" : "s", text, text, date ? "yyyy-mm" : null, false, "available");
        return new(new JsonObject { ["id"] = id, ["text"] = text, ["sourceCell"] = AiCodecs.Node(cell) }, "test");
    }

    [Theory]
    [InlineData("設計リーダー", "設計リーダー")]
    [InlineData("設計担当", "設計担当")]
    [InlineData("評価補助", "評価補助")]
    [InlineData("リーダー希望", null)]
    [InlineData("設計リーダー1名", null)]
    public void Only_the_single_role_above_this_teams_roster_counts(string title, string? expected)
    {
        var role = Cell("role", "M7", title);
        var team = Cell("team", "M8:M10", "チーム構成\nリーダー1名\n担当者3名");
        Assert.Equal(expected, WorkbookBatches.ProjectRole([team, role]));
        Assert.Null(WorkbookBatches.ProjectRole([role]));
        Assert.Null(WorkbookBatches.ProjectRole([team, Cell("other", "M3", "設計リーダー")]));
        Assert.Null(WorkbookBatches.ProjectRole([team, Cell("other", "N7", "設計リーダー")]));
        Assert.Null(WorkbookBatches.ProjectRole([team, role, Cell("other-team", "M12:M14", "チーム構成")]));
        role.Value["sourceCell"]!["hiddenRow"] = true;
        Assert.Null(WorkbookBatches.ProjectRole([team, role]));
        role.Value["sourceCell"]!["hiddenRow"] = false;
        role.Value["sourceCell"]!["sheet"] = "別シート";
        Assert.Null(WorkbookBatches.ProjectRole([team, role]));
    }

    private static StoredRecord[] MergedRecord(string marker, string separator = "〜")
    {
        return [Cell("marker", "F7:F9", marker), Cell("start", "G7:H8", "2023-01-01T00:00:00", true),
            Cell("sep", "I7:I8", separator), Cell("end", "J7:J8", "2023-09-01T00:00:00", true),
            Cell("task", "K7:K9", "架空の開発"), Cell("duration", "G9:J9", "9")];
    }

    [Theory]
    [InlineData("事業内容", 0)]
    [InlineData("案件・業務内容", 1)]
    public void Employment_metadata_is_context_only_when_the_entire_table_is_an_employer_listing(string column, int projects)
    {
        StoredRecord[] cells = [Cell("marker", "C2:D5", "職務経歴"), Cell("name", "E2:F2", "企業名"),
            Cell("type", "G2:H2", "雇用形態"), Cell("description", "I2:J2", column),
            Cell("company", "E3:F3", "架空企業"), Cell("status", "G3:H3", "正社員"), Cell("body", "I3:J3", "製造")];
        var input = new WorkbookStructure([new("context", ["marker", "name", "type", "description"]),
            new("project", ["company", "status", "body"])]);
        var result = WorkbookBatches.AlignMergedRows(input, cells);
        WorkbookRules.Validate(result, cells.Select(c => c.Value.Text("id")).ToArray(), false);
        Assert.Equal(projects, result.Sections.Count(s => s.Kind == "project"));
    }

    private static WorkbookStructure WithMisplacedDates() => new([
        new("context", ["marker", "start", "sep", "end"]),
        new("project", ["task", "duration"]) { EndEvidenceId = "duration", EndState = "dated" }
    ]);

    [Theory]
    [InlineData("1.0", "期間", "9", true)]
    [InlineData("例", "期間", "9", false)]
    [InlineData("1", "期間", "8", false)]
    [InlineData("1", "在籍期間", "9", false)]
    [InlineData("3", "期間", "9", false)]
    public void Numbered_project_after_example_requires_a_matching_table_and_duration(
        string marker, string heading, string months, bool recover)
    {
        StoredRecord[] header = [Cell("period", "F2:J3", heading), Cell("duty", "K2:K3", "業務内容")];
        StoredRecord[] batch = [Cell("sample", "F4:F6", "例"), Cell("sample-task", "K4:K6", "記入内容"),
            .. MergedRecord(marker)[..^1], Cell("duration", "G9:J9", months)];
        var rows = WorkbookBatches.NumberedRows([.. header, .. batch]);
        var ids = batch.Select(c => c.Value.Text("id")).ToArray();
        var result = WorkbookBatches.AlignMergedRows(new([new("context", ids)]), batch, rows);
        WorkbookRules.Validate(result, ids, false);
        Assert.Equal(recover ? 1 : 0, result.Sections.Count(s => s.Kind == "project"));
        if (!recover) return;
        var project = Assert.Single(result.Sections, s => s.Kind == "project");
        Assert.Equal(["end", "start", "task"], project.EvidenceIds);
        Assert.Equal(9, WorkbookDates.Resolve(project, batch).Period.Months);
        Assert.Contains("sample-task", Assert.Single(result.Sections, s => s.Kind == "context").EvidenceIds);
    }

    [Fact]
    public void A_merged_example_is_context_even_when_some_cells_were_labelled_as_a_project()
    {
        var cells = MergedRecord("記入例");
        var result = WorkbookBatches.AlignMergedRows(WithMisplacedDates(), cells);
        WorkbookRules.Validate(result, cells.Select(c => c.Value.Text("id")).ToArray(), false);
        Assert.Equal("context", Assert.Single(result.Sections).Kind);
    }

    [Fact]
    public void Examples_cannot_supply_qualifications_but_a_personal_credential_outside_the_example_can()
    {
        StoredRecord[] cells = [.. MergedRecord("例"), Cell("role", "L7", "PG"), Cell("example-qualification", "L8:L9", "架空資格"),
            Cell("actual-qualification", "L10", "本人資格"), Cell("other", "A6", "説明"),
            Cell("intro", "A11:C11", "自己 ＰＲ"), Cell("strength", "D11:F11", "C#が得意です。"),
            Cell("project", "A12", "自己PR画面の開発")];
        var examples = WorkbookBatches.NonSkillEvidenceIds(cells);
        Assert.Contains("role", examples);
        Assert.Contains("example-qualification", examples);
        Assert.DoesNotContain("actual-qualification", examples);
        Assert.Contains("strength", examples);
        Assert.DoesNotContain("project", examples);
        Assert.DoesNotContain("other", examples);
        Assert.Empty(WorkbookBatches.NonSkillEvidenceIds(MergedRecord("記入例を含む案件")));
    }

    [Fact]
    public void Team_breakdown_stays_with_the_role_in_one_numbered_record_without_pulling_in_instructions()
    {
        StoredRecord[] cells = [.. MergedRecord("3"), Cell("role", "L7", "担当者"), Cell("team", "L8:L9", "チーム構成\n担当者 2名"),
            Cell("instructions", "M8:M9", "共有方法")];
        var input = new WorkbookStructure([new("context", ["marker", "sep", "team", "instructions"]),
            new("project", ["task", "duration", "start", "end", "role"])]);
        var result = WorkbookBatches.AlignMergedRows(input, cells);
        WorkbookRules.Validate(result, cells.Select(c => c.Value.Text("id")).ToArray(), false);
        Assert.Contains("team", Assert.Single(result.Sections, s => s.Kind == "project").EvidenceIds);
        Assert.Contains("instructions", Assert.Single(result.Sections, s => s.Kind == "context").EvidenceIds);
    }

    [Fact]
    public void An_explicit_range_in_one_numbered_record_binds_both_dates_instead_of_the_month_count()
    {
        var cells = MergedRecord("1.0");
        var result = WorkbookBatches.AlignMergedRows(WithMisplacedDates(), cells);
        WorkbookRules.Validate(result, cells.Select(c => c.Value.Text("id")).ToArray(), false);
        var project = Assert.Single(result.Sections, x => x.Kind == "project");
        Assert.Equal("start", project.StartEvidenceId);
        Assert.Equal("end", project.EndEvidenceId);
        var period = WorkbookDates.Resolve(project, cells);
        Assert.Equal(9, period.Period.Months);
        Assert.Empty(period.Warnings);
    }

    [Theory]
    [InlineData("1", "、", false)]
    [InlineData("記入例を参考にした案件", "-", false)]
    [InlineData("2", "-", true)]
    public void Ambiguous_or_unrelated_dates_do_not_move_between_sections(string marker, string separator, bool twoProjects)
    {
        var cells = MergedRecord(marker, separator);
        var input = WithMisplacedDates();
        if (twoProjects) input = new([input.Sections[0], new("project", ["task"]), new("project", ["duration"])]);
        var result = WorkbookBatches.AlignMergedRows(input, cells);
        WorkbookRules.Validate(result, cells.Select(c => c.Value.Text("id")).ToArray(), false);
        Assert.Equal(twoProjects ? 2 : 1, result.Sections.Count(s => s.Kind == "project"));
        Assert.Equal(input.Sections[0].EvidenceIds.Order(), Assert.Single(result.Sections, s => s.Kind == "context").EvidenceIds.Order());
    }

    [Fact]
    public void Cell_skills_constrain_candidate_sizes_and_only_allow_this_batches_evidence_ids()
    {
        var cells = new JsonObject();
        for (var i = 0; i < 47; i++) cells[$"c{i}"] = new JsonObject { ["text"] = "架空" };
        var request = AiCodecs.OpenAiRequest(MockAiTransport.Model, "extractSkills", new JsonObject
        {
            ["workbookPolicy"] = WorkbookRules.CellSkillPrompt, ["cells"] = cells,
            ["skillContextPolicy"] = SpecificSkillRules.ContextPolicy
        }, 4096);
        var schema = request["response_format"]!["json_schema"]!["schema"]!;
        Assert.Equal("items", Assert.Single(schema["properties"]!.AsObject()).Key);
        Assert.Equal("items", Assert.Single(schema["required"]!.AsArray())!.GetValue<string>());
        var items = schema["properties"]!["items"]!;
        Assert.Equal(40, items["maxItems"]!.GetValue<int>());
        var properties = items["items"]!["properties"]!;
        var raw = properties["raw"]!;
        Assert.Equal(1, raw["minLength"]!.GetValue<int>());
        Assert.Equal(100, raw["maxLength"]!.GetValue<int>());
        Assert.Equal(@"\S", raw["pattern"]!.GetValue<string>());
        var name = properties["normalizationCandidate"]!["anyOf"]!;
        Assert.Equal(32, name[0]!["maxLength"]!.GetValue<int>());
        Assert.Equal(1, name[0]!["minLength"]!.GetValue<int>());
        Assert.Equal(@"\S", name[0]!["pattern"]!.GetValue<string>());
        Assert.Equal("null", name[1]!["type"]!.GetValue<string>());
        Assert.Null(properties["quote"]);
        Assert.Equal(cells.Select(p => p.Key),
            properties["evidenceId"]!["enum"]!.AsArray().Select(p => p!.GetValue<string>()));
        // A nonconforming provider response must not be truncated to fit.
        var tooMany = new JsonArray();
        for (var i = 0; i < 41; i++) tooMany.Add(new JsonObject());
        var error = Assert.Throws<AiException>(() => AiCodecs.Skills(
            new JsonObject { ["items"] = tooMany }, ["c0"], true, true));
        Assert.Equal(AiFailure.SchemaMismatch, error.Failure);
    }

    [Fact]
    public void Non_project_cells_request_personal_credentials_without_using_the_project_prompt()
    {
        static string Instructions(string section, bool synthetic = false)
        {
            var request = AiCodecs.OpenAiRequest(MockAiTransport.Model, "extractSkills", new JsonObject
            {
                ["workbookPolicy"] = WorkbookRules.CellSkillPrompt, ["sectionKind"] = section,
                ["syntheticWorkbook"] = synthetic, ["skillContextPolicy"] = SpecificSkillRules.ContextPolicy,
                ["cells"] = new JsonObject { ["c0"] = new JsonObject { ["text"] = "記入例。ファイルを共有してください。" } }
            }, 4096);
            return request["messages"]![0]!["content"]!.GetValue<string>();
        }
        var context = Instructions("context");
        Assert.Contains("only qualifications explicitly held", context);
        Assert.Contains("empty items array", context);
        Assert.DoesNotContain("personal skill sheet describes", context);
        Assert.DoesNotContain("only qualifications explicitly held", Instructions("context", true));
        var project = Instructions("project");
        Assert.Contains("Exclude template instructions", project);
        Assert.Contains("at most 32 characters", project);
        Assert.Contains("exact contiguous substring", project);
    }

    [Fact]
    public void Cell_skills_distinguish_an_unknown_result_from_an_empty_assessment()
    {
        static SpecificSkills Parse(string json) =>
            AiCodecs.Skills(JsonNode.Parse(json)!.AsObject(), ["c0"], true, true);
        var unknown = Parse("""{"items":null}""");
        Assert.Equal("unknown", unknown.State);
        Assert.Null(unknown.Items);
        var empty = Parse("""{"items":[]}""");
        Assert.Equal("extracted", empty.State);
        Assert.Empty(empty.Items!);
        Assert.Throws<AiException>(() => Parse("{}"));
        Assert.Throws<AiException>(() => Parse("""{"state":"extracted","items":null}"""));
        Assert.Throws<AiException>(() => Parse("""{"state":"unknown","items":[]}"""));
        Assert.Throws<AiException>(() => AiCodecs.Skills(new JsonObject { ["items"] = new JsonArray() }, ["c0"]));
    }

    [Fact]
    public void Response_schema_requires_every_local_cell_once_and_only_offers_project_or_context_labels()
    {
        var cells = new JsonObject();
        for (var i = 0; i < WorkbookRules.MaxEvidence; i++) cells["c" + i] = new JsonObject { ["text"] = "架空" };
        var request = AiCodecs.OpenAiRequest(MockAiTransport.Model, "structureWorkbook",
            new JsonObject { ["workbookPolicy"] = WorkbookRules.BatchVersion, ["cells"] = cells }, 4096);
        var schema = request["response_format"]!["json_schema"]!["schema"]!;
        var assignments = schema["properties"]!["assignments"]!;
        Assert.Equal(cells.Select(c => c.Key), assignments["required"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.False(assignments["additionalProperties"]!.GetValue<bool>());
        var labels = schema["$defs"]!["assignment"]!["enum"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
        Assert.Contains("context", labels);
        Assert.Contains("p1.start", labels);
        Assert.Contains("p2.ongoing", labels);
        Assert.Contains("p100.end", labels);
        Assert.DoesNotContain("p101", labels);
        Assert.DoesNotContain("context.end", labels);
    }

    [Theory]
    [InlineData(21)]
    [InlineData(100)]
    public void Every_cell_may_describe_a_separate_project_in_one_batch(int count)
    {
        var assignments = new JsonObject();
        for (var i = 1; i <= count; i++) assignments[$"c{i}"] = $"p{i}";
        var content = new JsonObject { ["assignments"] = assignments };
        var sources = assignments.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var result = AiCodecs.WorkbookBatch(content, sources);
        WorkbookRules.Validate(result, sources, false);
        Assert.Equal(count, result.Sections.Length);
        Assert.All(result.Sections, s => Assert.Single(s.EvidenceIds));
        assignments["c1"] = $"p{count + 1}";
        Assert.Throws<AiException>(() => AiCodecs.WorkbookBatch(content, sources));
    }

    [Fact]
    public void Period_sources_are_selected_inside_their_project_and_restored_with_the_correct_batch_map()
    {
        var content = new JsonObject { ["assignments"] = new JsonObject {
            ["c0"] = "context", ["c1"] = "p1.start", ["c2"] = "p2.start", ["c3"] = "p1.end", ["c4"] = "p2.ongoing" } };
        var map = Enumerable.Range(0, 5).ToDictionary(i => "c" + i, i => "original-" + (100 + i));
        var result = WorkbookWire.Restore(AiCodecs.WorkbookBatch(content, map.Keys.ToHashSet()), map);
        WorkbookRules.Validate(result, map.Values, false);
        Assert.Equal("context", result.Sections[0].Kind);
        Assert.Equal("original-101", result.Sections[1].StartEvidenceId);
        Assert.Equal("original-103", result.Sections[1].EndEvidenceId);
        Assert.Equal("dated", result.Sections[1].EndState);
        Assert.Equal("original-102", result.Sections[2].StartEvidenceId);
        Assert.Equal("original-104", result.Sections[2].EndEvidenceId);
        Assert.Equal("ongoing", result.Sections[2].EndState);
    }

    [Theory]
    [InlineData("""{"c0":"context"}""")]
    [InlineData("""{"c0":"context","c1":"p1","c2":"p1.end"}""")]
    [InlineData("""{"c0":"context","c1":"other-batch"}""")]
    public void Missing_invented_and_unknown_assignments_fail_validation(string json)
    {
        var content = new JsonObject { ["assignments"] = JsonNode.Parse(json) };
        Assert.Throws<AiException>(() => AiCodecs.WorkbookBatch(content, ["c0", "c1"]));
    }
}
