using System.Text.Json.Nodes;
using Dse.Domain;
using Dse.Infrastructure;
using Xunit;

namespace Dse.Tests;

public sealed class WorkbookLabelledBatchTests
{
    private static StoredRecord Cell(string id, string address, string text, string sheet = "架空業務", string? merge = null)
    {
        var source = new CellSource(sheet, address, merge, "visible", false, false, "inlineStr", text, text, null, false, "available");
        return new(new JsonObject { ["id"] = id, ["text"] = text, ["sourceCell"] = AiCodecs.Node(source) }, "test");
    }

    private static StoredRecord[] Row(string start = "開始年月：2022-01", string end = "終了年月：2022-01") =>
        [Cell("title", "F7", "案件名：架空の在庫管理システム改修"), Cell("start", "G7", start),
            Cell("end", "H7", end), Cell("work", "I7", "担当業務：架空の在庫データの検査処理を実装した。")];

    private static WorkbookSection Project(params string[] ids) =>
        new("project", ids) { StartEvidenceId = "start", EndEvidenceId = "end", EndState = "dated" };

    private static WorkbookStructure Align(StoredRecord[] cells, params WorkbookSection[] sections)
    {
        var ids = cells.Select(c => c.Value.Text("id")).ToArray();
        var input = new WorkbookStructure(sections);
        WorkbookRules.Validate(input, ids, false);
        var result = WorkbookBatches.AlignMergedRows(input, cells);
        WorkbookRules.Validate(result, ids, false);
        return result;
    }

    [Theory]
    [InlineData("開始年月：2022-01", "終了年月：2022-01", "month", 1)]
    [InlineData("開始日: 2024-02-29", "終了日: 2024-03-29", "day", 1)]
    public void Split_assignments_bind_the_only_context_title_and_resolve_explicit_granularity(
        string start, string end, string precision, int months)
    {
        var cells = Row(start, end);
        var assignments = new JsonObject { ["title"] = "context", ["start"] = "p1.start", ["end"] = "p1.end", ["work"] = "p1" };
        var input = AiCodecs.WorkbookBatch(new() { ["assignments"] = assignments }, cells.Select(c => c.Value.Text("id")).ToHashSet());
        var section = Assert.Single(Align(cells, input.Sections).Sections);
        Assert.Equal("project", section.Kind);
        Assert.Contains("title", section.EvidenceIds);
        Assert.Equal(precision, section.Precision);
        var actual = WorkbookDates.Resolve(section, cells);
        Assert.Equal(months, actual.Period.Months);
        Assert.Equal("dated", actual.EndState);
        Assert.Empty(actual.Warnings);
    }

    [Fact]
    public void Multiple_rows_keep_their_own_titles_and_never_promote_an_unassigned_row()
    {
        StoredRecord[] cells = [.. Row(), Cell("unrelated", "F8", "案件名：別の見出し")];
        var result = Align(cells, new("context", ["title", "unrelated"]), Project("start", "end", "work"));
        Assert.Equal(["unrelated"], Assert.Single(result.Sections, s => s.Kind == "context").EvidenceIds);
        Assert.Empty(WorkbookDates.Resolve(Assert.Single(result.Sections, s => s.Kind == "project"), cells).Warnings);
        Assert.Equal("context", Assert.Single(Align(cells, new WorkbookSection("context", ["title", "start", "end", "work", "unrelated"])).Sections).Kind);
    }

    [Theory]
    [InlineData("F8", "架空業務", "案件名：架空の案件", null)]
    [InlineData("F7", "別シート", "案件名：架空の案件", null)]
    [InlineData("F7", "架空業務", "案件名：架空の案件", "F7:F8")]
    [InlineData("F7", "架空業務", "案件名：", null)]
    [InlineData("F7", "架空業務", "記入例：架空の案件", null)]
    [InlineData("F7", "架空業務", "案件名：記入例", null)]
    public void A_foreign_or_ambiguous_title_is_left_in_context(string address, string sheet, string title, string? merge)
    {
        var cells = Row();
        cells[0] = Cell("title", address, title, sheet, merge);
        var result = Align(cells, new("context", ["title"]), Project("start", "end", "work"));
        Assert.Equal(["title"], Assert.Single(result.Sections, s => s.Kind == "context").EvidenceIds);
    }

    [Fact]
    public void A_second_title_or_project_on_the_same_row_prevents_reassignment()
    {
        var project = Project("start", "end", "work");
        StoredRecord[] cells = [.. Row(), Cell("other", "J7", "案件名：別案件")];
        var titles = Align(cells, new("context", ["title", "other"]), project);
        Assert.Equal(2, Assert.Single(titles.Sections, s => s.Kind == "context").EvidenceIds.Length);
        var projects = Align(cells, new("context", ["title"]), project, new("project", ["other"]));
        Assert.Equal(["title"], Assert.Single(projects.Sections, s => s.Kind == "context").EvidenceIds);
        var duplicate = Align(cells, new("context", ["title"]), Project("start", "end", "work", "other"));
        Assert.Equal(["title"], Assert.Single(duplicate.Sections, s => s.Kind == "context").EvidenceIds);
    }

    [Theory]
    [InlineData("2022-01", "2022-01", "unknown", "WORKBOOK_PRECISION_FROM_SOURCE")]
    [InlineData("開始年月：2022-01", "終了年月：2022-01", "day", "WORKBOOK_PRECISION_FROM_SOURCE")]
    [InlineData("開始年月：2022-01", "終了日：2022-01-31", "unknown", "WORKBOOK_MIXED_DATE_PRECISION")]
    [InlineData("開始年月：2022-03", "終了年月：2022-01", "unknown", "WORKBOOK_REVERSED_PERIOD")]
    [InlineData("開始年月：2022-01", "終了年月：不明", "unknown", "WORKBOOK_END_UNRESOLVED")]
    public void Conflicting_or_incomplete_dates_preserve_review_warnings(string start, string end, string precision, string warning)
    {
        var cells = Row(start, end);
        var result = Align(cells, new("context", ["title"]), Project("start", "end", "work") with { Precision = precision });
        var section = Assert.Single(result.Sections, s => s.Kind == "project");
        Assert.Equal(precision, section.Precision);
        Assert.Contains(warning, WorkbookDates.Resolve(section, cells).Warnings);
        Assert.DoesNotContain("title", section.EvidenceIds);
    }

    [Fact]
    public void Swapped_roles_cannot_be_disguised_by_equal_month_values()
    {
        var cells = Row();
        var input = Project("start", "end", "work") with { StartEvidenceId = "end", EndEvidenceId = "start" };
        var result = Align(cells, new("context", ["title"]), input);
        var section = Assert.Single(result.Sections, s => s.Kind == "project");
        Assert.Equal("unknown", section.Precision);
        Assert.Contains("WORKBOOK_PRECISION_FROM_SOURCE", WorkbookDates.Resolve(section, cells).Warnings);
        Assert.DoesNotContain("title", section.EvidenceIds);
    }

    [Fact]
    public void Matching_month_labels_resolve_the_missing_precision_when_the_title_is_already_assigned()
    {
        var cells = Row();
        var input = Project("title", "start", "end", "work");
        var section = Assert.Single(Align(cells, input).Sections);
        Assert.Equal("month", section.Precision);
        Assert.Equal(input.EvidenceIds, section.EvidenceIds);
        Assert.Empty(WorkbookDates.Resolve(section, cells).Warnings);
        Assert.Contains("WORKBOOK_PRECISION_FROM_SOURCE", WorkbookDates.Resolve(input, cells).Warnings);
    }

    [Fact]
    public void Multiple_end_labels_do_not_resolve_the_missing_precision()
    {
        StoredRecord[] cells = [.. Row(), Cell("extra-end", "J7", "終了年月：2022-04")];
        var result = Align(cells, new("context", ["title"]), Project("start", "end", "work", "extra-end"));
        var section = Assert.Single(result.Sections, s => s.Kind == "project");
        Assert.Equal("unknown", section.Precision);
        Assert.Contains("WORKBOOK_END_AMBIGUOUS", WorkbookDates.Resolve(section, cells).Warnings);
        Assert.DoesNotContain("title", section.EvidenceIds);
    }
}
