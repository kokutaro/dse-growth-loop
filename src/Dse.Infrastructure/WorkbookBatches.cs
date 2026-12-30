using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dse.Domain;
using Microsoft.Extensions.Configuration;

namespace Dse.Infrastructure;

// Partition *before* dispatch. Each cell belongs to exactly one batch. Later
// skill extraction and classification only read subsets of that same batch.
internal static class WorkbookBatches
{
    internal static StoredRecord[][] Plan(IReadOnlyList<StoredRecord> spans, IConfiguration config)
    {
        var limits = AiLimits.Read(config);
        var model = config["Ai:Mode"] == "Live" ? AiModel.Read(config, limits.OutputTokens) : MockAiTransport.Model;
        var batches = new List<StoredRecord[]>();
        var ordered = spans.OrderBy(s => s.Value.Text("id"), StringComparer.Ordinal).ToArray();
        var boundaries = new bool[ordered.Length + 1];
        for (var start = 0; start < ordered.Length;)
        {
            var sheet = Sheet(ordered[start]);
            var end = start;
            var mergedThrough = 0;
            while (end < ordered.Length && Sheet(ordered[end]) == sheet)
            {
                var cell = ordered[end].Value["sourceCell"] as JsonObject;
                var row = Row(cell?.Text("address"));
                // A vertical merged cell normally spans the rows of a project.
                boundaries[end] = row == 0 || row > mergedThrough;
                mergedThrough = Math.Max(mergedThrough, Math.Max(row, Row(cell?.Text("mergeRange"))));
                end++;
            }
            boundaries[end] = true;
            while (start < end)
            {
                var high = Math.Min(end, start + WorkbookRules.MaxEvidence);
                var low = start;
                while (low < high)
                {
                    var candidate = (low + high + 1) / 2;
                    if (Fits(ordered[start..candidate], model, limits)) low = candidate;
                    else high = candidate - 1;
                }
                if (low == start) throw new DomainException(422, "AI_INPUTLIMIT");
                var cut = low;
                while (cut > start && !boundaries[cut]) cut--;
                if (cut == start) cut = low; // a single very wide row
                batches.Add(ordered[start..cut]);
                start = cut;
            }
        }
        return batches.ToArray();

        static string? Sheet(StoredRecord row) => (row.Value["sourceCell"] as JsonObject)?.Text("sheet");
        static int Row(string? address)
        {
            if (string.IsNullOrEmpty(address)) return 0;
            var start = address.Length;
            while (start > 0 && char.IsAsciiDigit(address[start - 1])) start--;
            return int.TryParse(address.AsSpan(start), out var row) ? row : 0;
        }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Cell(string Id, string Text, CellSource Source, int Row, int Column, int LastRow, int LastColumn);

    // A merged heading alone is not enough: a project table may also be headed
    // "職務経歴". Restrict this case to columns explicitly listing employment metadata.
    private static bool IsEmploymentSummary(Cell anchor, Cell[] block)
    {
        if (anchor.Text is not ("職務経歴" or "職歴" or "雇用履歴" or "勤務先履歴")) return false;
        var headers = block.Where(c => c.Row == anchor.Row && c.Column > anchor.LastColumn &&
            c.Source.ValueState == "available").ToArray();
        return headers.Any(c => c.Text is "企業名" or "企業" or "会社名" or "勤務先") &&
            headers.Any(c => c.Text is "契約・雇用形態" or "雇用形態") &&
            headers.All(c => c.Text is "No." or "番号" or "企業名" or "企業" or "会社名" or "勤務先" or
                "期間" or "在籍期間" or "契約・雇用形態" or "雇用形態" or "担当職種" or "職種" or "事業内容") &&
            block.All(c => c == anchor || headers.Any(h => h.Column == c.Column && h.LastColumn == c.LastColumn));
    }

    private static bool IsExample(string text) =>
        text.Normalize(NormalizationForm.FormKC).ToLowerInvariant() is "例" or "記入例" or "入力例" or "サンプル" or "example" or "sample";

    private static string? ProjectName(string text)
    {
        var colon = text.IndexOfAny([':', '：']);
        return colon > 0 && text[..colon].Trim() == "案件名" ? text[(colon + 1)..].Trim() : null;
    }

    private static void AlignLabelledProjects(List<WorkbookSection> projects, HashSet<string> context, List<Cell> cells)
    {
        for (var i = 0; i < projects.Count; i++)
        {
            var project = projects[i];
            var ids = project.EvidenceIds.ToHashSet(StringComparer.Ordinal);
            var members = cells.Where(c => ids.Contains(c.Id)).ToArray();
            if (members.Length == 0 || members.Length != ids.Count || members.Any(c => c.Source.Sheet != members[0].Source.Sheet)) continue;
            var precision = WorkbookDates.LabelledPrecision(project, members.Select(c => (c.Id, c.Text, c.Source)));
            if (precision is null || project.Precision != "unknown" && project.Precision != precision) continue;
            projects[i] = project with { Precision = precision };

            // Move only a lone, explicit title. Every other cell of the row must
            // already belong to this one project, including both labelled dates.
            var first = members[0];
            if (members.Any(c => c.Row != first.Row)) continue;
            var row = cells.Where(c => c.Source.Sheet == first.Source.Sheet && c.Row == first.Row).ToArray();
            if (row.Length != members.Length + 1 || row.Any(c => c.Source.MergeRange is not null ||
                c.Source.ValueState != "available" || c.Source.ValueType == "e" || IsExample(c.Text))) continue;
            var titles = row.Select(c => (c.Id, Name: ProjectName(c.Text))).Where(t => t.Name is not null).ToArray();
            if (titles is not [var title] || title.Name is not { Length: > 0 } name ||
                name.IndexOfAny(['\r', '\n']) >= 0 || IsExample(name) || !context.Remove(title.Id)) continue;
            projects[i] = projects[i] with { EvidenceIds = ids.Append(title.Id).Order(StringComparer.Ordinal).ToArray() };
        }
    }

    private static List<Cell> ReadCells(IEnumerable<StoredRecord> spans)
    {
        var cells = new List<Cell>();
        foreach (var span in spans)
        {
            var row = span.Value;
            if (row["sourceCell"]?.Deserialize<CellSource>(Json) is not { } source ||
                WorkbookDates.Point(source.Address) is not { } first) continue;
            var last = source.MergeRange is { } range && range.Split(':')[0] == source.Address
                ? WorkbookDates.Point(range.Split(':')[^1]) ?? first : first;
            cells.Add(new(row.Text("id"), row.Text("text").Trim(), source, first.Row, first.Column, last.Row, last.Column));
        }
        return cells;
    }

    // In a role/size column the person's role sits immediately above the team.
    // Do not infer a role from the roster, a heading, or another project's cells.
    internal static string? ProjectRole(IEnumerable<StoredRecord> project)
    {
        static bool Visible(Cell cell) => cell.Source is
            { SheetState: "visible", HiddenColumn: false, HiddenRow: false, Formula: false, ValueState: "available" }
            && cell.Text == cell.Source.Text.Trim();
        var cells = ReadCells(project).Where(Visible).ToArray();
        var teams = cells.Where(c => c.Text.Split(['\r', '\n'], 2)[0].Trim() == "チーム構成").ToArray();
        if (teams is not [var team]) return null;
        var above = cells.Where(c => c.Source.Sheet == team.Source.Sheet && c.Column == team.Column &&
            c.LastColumn == team.LastColumn && c.Row == c.LastRow && c.Row + 1 == team.Row).ToArray();
        if (above is not [var role]) return null;
        return role.Text switch
        {
            "設計リーダー" or "設計責任者" or "実装リーダー" or "実装責任者" or
            "設計担当" or "実装担当" or "開発担当" or "評価担当" or "回路担当" or "担当" or
            "設計補助" or "実装補助" or "評価補助" or "開発補助" or "補助" => role.Text,
            _ => null
        };
    }

    // Interpret only explicit row headers. A sample job title or a self-
    // introduction cannot establish a qualification by itself.
    internal static HashSet<string> NonSkillEvidenceIds(IEnumerable<StoredRecord> spans)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sheet in ReadCells(spans).GroupBy(c => c.Source.Sheet))
        {
            var headers = sheet.GroupBy(c => c.Row).Select(row => row.MinBy(c => c.Column)!)
                .Where(c => c.Source.ValueState == "available" && (IsExample(c.Text) ||
                    c.Text.Normalize(NormalizationForm.FormKC).Replace(" ", "").TrimEnd(':').ToUpperInvariant()
                        is "自己PR" or "自己紹介" or "記入方法" or "入力方法" or "記入上の注意" or "提出方法" or "共有方法"))
                .OrderBy(c => c.Row).ToArray();
            if (headers.Length == 0) continue;
            var next = 0;
            var through = 0;
            foreach (var cell in sheet.OrderBy(c => c.Row))
            {
                while (next < headers.Length && headers[next].Row <= cell.Row)
                    through = Math.Max(through, headers[next++].LastRow);
                if (cell.LastRow <= through) ids.Add(cell.Id);
            }
        }
        return ids;
    }

    internal sealed record ProjectRow(int PeriodEnd, int DutyEnd, int TableEnd, int CellCount);

    // A table header can be in the previous batch. Carry only its geometry and
    // the size of each contiguous numbered row, never another batch's evidence.
    internal static Dictionary<string, ProjectRow> NumberedRows(IEnumerable<StoredRecord> spans)
    {
        var result = new Dictionary<string, ProjectRow>(StringComparer.Ordinal);
        foreach (var sheet in ReadCells(spans).GroupBy(c => c.Source.Sheet))
        {
            var rows = sheet.GroupBy(c => c.Row).OrderBy(g => g.Key).ToArray();
            for (var i = 0; i < rows.Length; i++)
            {
                var period = rows[i].MinBy(c => c.Column)!;
                if (period.Text is not ("期間" or "案件期間" or "作業期間") || period.Source.ValueState != "available") continue;
                var duty = rows[i].FirstOrDefault(c => c.Column == period.LastColumn + 1 && c.LastRow == period.LastRow &&
                    c.Source.ValueState == "available" && c.Text is "業務内容" or "作業内容");
                if (duty is null) continue;
                var right = rows[i].Max(c => c.LastColumn);
                var next = period.LastRow + 1;
                var number = 1;
                var j = i + 1;
                while (j < rows.Length && rows[j].Key < next) j++;
                while (j < rows.Length && rows[j].Key == next)
                {
                    var anchor = rows[j].MinBy(c => c.Column)!;
                    if (anchor.Column != period.Column || anchor.LastRow <= anchor.Row || anchor.Source.ValueState != "available") break;
                    var count = 0;
                    while (j < rows.Length && rows[j].Key <= anchor.LastRow) count += rows[j++].Count();
                    next = anchor.LastRow + 1;
                    if (number == 1 && IsExample(anchor.Text)) continue;
                    if (!int.TryParse(anchor.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var index) ||
                        index != number) break;
                    result[anchor.Id] = new(period.LastColumn, duty.LastColumn, right, count);
                    number++;
                }
            }
        }
        return result;
    }

    // Only bind an explicit range inside a single, vertically merged record.
    // A duration value on a later row is not an end date. Never transfer dates
    // between projects, across sheets, or across a request boundary.
    internal static WorkbookStructure AlignMergedRows(WorkbookStructure result, StoredRecord[] batch,
        IReadOnlyDictionary<string, ProjectRow>? numberedRows = null)
    {
        var cells = ReadCells(batch);
        var projects = result.Sections.Where(s => s.Kind == "project").ToList();
        var context = result.Sections.Where(s => s.Kind == "context").SelectMany(s => s.EvidenceIds).ToHashSet();
        foreach (var sheet in cells.GroupBy(c => c.Source.Sheet))
        foreach (var anchor in sheet.GroupBy(c => c.Row).Select(g => g.MinBy(c => c.Column)!))
        {
            if (anchor.LastRow <= anchor.Row || anchor.Source.ValueState != "available") continue;
            var block = sheet.Where(c => c.Row <= anchor.LastRow && c.LastRow >= anchor.Row).ToArray();
            if (block.Any(c => c.Row < anchor.Row || c.LastRow > anchor.LastRow || c.Column < anchor.Column)) continue;
            var summary = IsEmploymentSummary(anchor, block);
            if (!summary && !block.Any(c => c.Column > anchor.LastColumn && c.Row == anchor.Row && c.LastRow == anchor.LastRow)) continue;
            var ids = block.Select(c => c.Id).ToHashSet();
            var matches = projects.Where(p => p.EvidenceIds.Any(ids.Contains)).ToArray();
            void MoveBlockToContext()
            {
                context.UnionWith(ids);
                foreach (var project in matches)
                {
                    var remaining = project.EvidenceIds.Where(id => !ids.Contains(id)).ToArray();
                    if (remaining.Length == 0) projects.Remove(project);
                    else projects[projects.IndexOf(project)] = project with
                    {
                        EvidenceIds = remaining,
                        StartEvidenceId = remaining.Contains(project.StartEvidenceId) ? project.StartEvidenceId : null,
                        EndEvidenceId = remaining.Contains(project.EndEvidenceId) ? project.EndEvidenceId : null,
                        EndState = remaining.Contains(project.EndEvidenceId) ? project.EndState : "unknown"
                    };
                }
            }
            if (summary || IsExample(anchor.Text))
            {
                MoveBlockToContext();
                continue;
            }
            if (!int.TryParse(anchor.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var index) || index <= 0) continue;
            var dates = block.Select(c => (Cell: c, Date: WorkbookDates.Read(c.Text, c.Source)))
                .Where(x => x.Date.Value is not null).OrderBy(x => x.Cell.Column).ToArray();
            if (dates.Length != 2 || dates.Any(x => x.Cell.Row != anchor.Row)) continue;
            var (start, startDate) = dates[0];
            var (end, endDate) = dates[1];
            var separator = block.FirstOrDefault(c => c.Row == anchor.Row &&
                c.Column == start.LastColumn + 1 && c.LastColumn + 1 == end.Column &&
                c.Source.ValueState == "available" && c.Text is "-" or "－" or "–" or "〜" or "～" or "~");
            if (start.Column != anchor.LastColumn + 1 || separator is null) continue;

            // A model may treat all projects following an example as examples.
            // Require an intact record, aligned duty column and matching month
            // count before recovering a project from the table itself.
            if (numberedRows is not null && numberedRows.TryGetValue(anchor.Id, out var row) &&
                row.CellCount == block.Length && row.PeriodEnd == end.LastColumn &&
                block.All(c => c.LastColumn <= row.TableEnd) &&
                block.Any(c => c.Column == row.PeriodEnd + 1 && c.LastColumn == row.DutyEnd &&
                    c.LastRow == anchor.LastRow && c.Source.ValueState == "available" && c.Text.Length != 0 && !IsExample(c.Text)) &&
                startDate is { Precision: "month", Value: { } from } && endDate is { Precision: "month", Value: { } to } &&
                block.FirstOrDefault(c => c.Row == anchor.LastRow && c.Column == start.Column && c.LastColumn == row.PeriodEnd &&
                    c.Source.ValueState == "available") is { } duration &&
                int.TryParse(duration.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var months) &&
                months > 0 && months == WorkbookDates.InclusiveMonths(from, to))
            {
                MoveBlockToContext();
                var body = ids.Except([anchor.Id, separator.Id, duration.Id]).Order(StringComparer.Ordinal).ToArray();
                context.ExceptWith(body);
                projects.Add(new("project", body)
                {
                    StartEvidenceId = start.Id, EndEvidenceId = end.Id, EndState = "dated", Precision = "month"
                });
                continue;
            }
            if (matches.Length != 1 || !matches[0].EvidenceIds.All(ids.Contains) || matches[0].EndState == "ongoing") continue;
            var target = matches[0];
            if (target.StartEvidenceId == end.Id || target.EndEvidenceId == start.Id) continue;
            // A team breakdown attached directly below this project's role
            // belongs to the same record. Never infer the person's own duties.
            var attached = new HashSet<string> { start.Id, end.Id };
            foreach (var cell in block.Where(c => c.Row == anchor.Row + 1 && c.LastRow == anchor.LastRow &&
                c.LastRow > c.Row && c.Column > end.LastColumn && c.Source.ValueState == "available" &&
                c.Text.Split(['\r', '\n'], 2)[0].Trim() == "チーム構成" && context.Contains(c.Id)))
            {
                if (block.Any(top => top.Row == anchor.Row && top.LastRow == anchor.Row &&
                    top.Column == cell.Column && top.LastColumn == cell.LastColumn && target.EvidenceIds.Contains(top.Id)))
                    attached.Add(cell.Id);
            }
            context.ExceptWith(attached);
            projects[projects.IndexOf(target)] = target with
            {
                EvidenceIds = target.EvidenceIds.Union(attached).Order(StringComparer.Ordinal).ToArray(),
                StartEvidenceId = start.Id, EndEvidenceId = end.Id, EndState = "dated",
                Precision = startDate.Precision == endDate.Precision ? startDate.Precision : "unknown"
            };
        }
        AlignLabelledProjects(projects, context, cells);
        if (context.Count > 0) projects.Add(new("context", context.Order(StringComparer.Ordinal).ToArray()));
        return new(projects.OrderBy(p => p.EvidenceIds[0], StringComparer.Ordinal).ToArray());
    }

    internal static ChoiceQuestion DomainQuestion() => new("domain",
        "state.textの経験分野を分類。根拠は訂正前の場合もある。Probabilityは年数・熟練度ではない。", ProfileExtraction.Domains);
    internal static NoulQuestion[] ExperienceQuestions(string text) =>
        ProfileExtraction.Domains.Append(new KeyValuePair<string, string>("handover", "引き継ぎ"))
            .Select(p => new NoulQuestion(p.Key, p.Value + "の経験がstate.textに明記されているか。根拠は本人訂正前の場合もある。",
                ProfileExtraction.HasDomainEvidence(text, p.Key))).ToArray();

    // Use the actual serialized wire shapes and the same framing allowance as
    // AiService. Counting only source characters misses schema and address costs.
    private static bool Fits(StoredRecord[] batch, AiModel model, AiLimits limits)
    {
        var text = string.Join("\n", batch.Select(s => s.Value.Text("text")));
        if (text.Length > 8000) return false;
        var evidence = new JsonArray();
        foreach (var r in batch)
            evidence.Add(new JsonObject
            {
                ["id"] = r.Value.Text("id"), ["text"] = r.Value.Text("text"),
                ["location"] = r.Value["location"]?.DeepClone(), ["sourceCell"] = r.Value["sourceCell"]?.DeepClone()
            });
        var (input, _) = WorkbookWire.Prepare(new JsonObject
        {
            ["text"] = AiService.WorkbookInstruction, ["evidence"] = evidence,
            ["workbookPolicy"] = WorkbookRules.BatchVersion, ["sectionKind"] = null
        });
        bool Within(JsonObject request) => Encoding.UTF8.GetByteCount(AiCodecs.SerializeRequest(request)) + 256 <= limits.InputTokens;
        if (!Within(AiCodecs.OpenAiRequest(model, "structureWorkbook", input, limits.OutputTokens))) return false;
        input["workbookPolicy"] = WorkbookRules.DomainPrompt;
        input["sectionKind"] = "project";
        input["text"] = text;
        if (!Within(AiCodecs.DecisionRequest(model, input, [DomainQuestion()], ExperienceQuestions(text), limits.OutputTokens))) return false;
        input["workbookPolicy"] = WorkbookRules.CellSkillPrompt;
        input["skillContextPolicy"] = SpecificSkillRules.ContextPolicy;
        input["text"] = WorkbookWire.SkillInstruction;
        return Within(AiCodecs.OpenAiRequest(model, "extractSkills", input, limits.OutputTokens));
    }
}
