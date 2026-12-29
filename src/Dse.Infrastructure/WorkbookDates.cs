using System.Text.Json;
using System.Globalization;
using System.Text.RegularExpressions;
using Dse.Domain;

namespace Dse.Infrastructure;

public sealed record WorkbookDate(string? Value, string Precision, string? DisplayValue);
public sealed record WorkbookPeriodResult(ExperiencePeriod Period, string EndState, string[] Warnings);

// Reads explicit value/format syntax only. Never guesses dates from a cell address,
// a first-of-month serial, prose keywords, the clock, or another project's dates.
public static class WorkbookDates
{
    public const string Version = "workbook-period-v2";
    public static WorkbookDate Read(string text, CellSource? cell)
    {
        if(cell is not null && (cell.ValueState!="available" || cell.ValueType=="e"))return new(null,"unknown",null);
        var raw=text.Trim();
        if(cell is {ValueType: "n" or "d"} && TypedCalendar(raw,out var date))
        {
            var formatPrecision=FormatPrecision(cell.NumberFormat);
            var precision=formatPrecision!="unknown"?formatPrecision:cell.ValueType=="d"&&string.IsNullOrEmpty(cell.NumberFormat)?"day":"unknown";
            return precision switch {
                "month"=>new(date.ToString("yyyy-MM",CultureInfo.InvariantCulture),precision,date.ToString("yyyy年M月",CultureInfo.InvariantCulture)),
                "day"=>new(date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),precision,date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)),
                _=>new(null,"unknown",null)
            };
        }
        // A text date needs an explicit four-digit year and unambiguous component order.
        if(Regex.IsMatch(raw,@"^\d{4}(?:-\d{1,2}|年\d{1,2}月)$",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)))
        {
            return DateTime.TryParseExact(raw,["yyyy-M","yyyy-MM","yyyy年M月","yyyy年MM月"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var month) && month.Year<=9998
                ? new(month.ToString("yyyy-MM",CultureInfo.InvariantCulture),"month",raw) : new(null,"unknown",null);
        }
        if(DateTime.TryParseExact(raw,["yyyy-MM-dd","yyyy-M-d","yyyy年M月d日"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var day))
            return new(day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),"day",raw);
        return new(null,"unknown",null);
    }
    // Excel cells are calendar values. Preserve the written date even when an ISO offset
    // is present; converting to server-local/UTC can move a project across a day/month.
    private static bool TypedCalendar(string raw,out DateTime date)
    {
        if(DateTime.TryParseExact(raw,["yyyy-MM-dd","yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"],CultureInfo.InvariantCulture,DateTimeStyles.None,out date))return true;
        if(raw.Length<=40&&DateTimeOffset.TryParseExact(raw,["yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'","yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz"],CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var offset))
        {date=offset.DateTime;return true;}
        return false;
    }
    public static string FormatPrecision(string? format)
    {
        if(format is null || format.Length>256)return "unknown";
        if(int.TryParse(format,out var id))return id switch { 17=>"month",14 or 15 or 22=>"day",_=>"unknown" };
        // Formatting grammar, not natural-language interpretation. Literals/escaped/bracket
        // sections do not become date tokens (e.g. yyyy\"days\" is still year-only).
        var tokens=Regex.Replace(format,"\"[^\"]*\"|\\\\.|\\[[^]]*\\]","",RegexOptions.CultureInvariant,TimeSpan.FromMilliseconds(100)).ToLowerInvariant();
        if(tokens.Contains(';') || !tokens.Contains('y') || !tokens.Contains('m'))return "unknown";
        if(tokens.Contains('d'))return "day";
        return tokens.IndexOfAny(['h','s'])<0?"month":"unknown";
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly WorkbookDate Unknown = new(null, "unknown", null);
    private static readonly Regex Address = new(@"^([A-Z]{1,3})([1-9][0-9]{0,6})$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private sealed record Source(string Id, string Text, CellSource? Cell)
    {
        public bool Available => Cell is null or {ValueState: "available", ValueType: not "e"};
        public WorkbookDate Date => Read(Text, Cell);
    }
    private sealed record Boundary(string Id, WorkbookDate Date, bool Ongoing = false);

    private static string? Role(string label) => label.Trim() switch
    {
        "開始日" or "開始年月" or "開始年月日" or "案件開始日" or "参画開始日" => "start",
        "終了日" or "終了年月" or "終了年月日" or "案件終了日" or "参画終了日" => "end",
        _ => null
    };

    private static bool IsOngoing(string text) => text.Trim() is "継続中" or "参画中" or "進行中" or "現在" or "現在も継続中";
    private static bool IsUnknown(string text) => text.Trim() is "不明" or "未入力" or "未記入" or "記載なし" or "-" or "－" or "—";

    internal static (int Column, int Row)? Point(string address)
    {
        var match = Address.Match(address);
        if (!match.Success || !int.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, out var row)) return null;
        var column = match.Groups[1].Value.Aggregate(0, (value, c) => value * 26 + c - 'A' + 1);
        return (column, row);
    }

    // Use only explicitly named endpoints within this project. A standalone label
    // may describe its immediately adjacent cell to the right or below, including a merged label.
    // Never search a date column across other projects, sheets, or unlabeled prose.
    private static IEnumerable<(string Role, Boundary Value)> Labelled(Source[] sources)
    {
        foreach (var source in sources.Where(s => s.Available))
        {
            var separator = source.Text.IndexOfAny([':', '：']);
            if (separator > 0 && Role(source.Text[..separator]) is { } inline)
            {
                var text = source.Text[(separator + 1)..].Trim();
                yield return (inline, new(source.Id, Read(text, null), inline == "end" && IsOngoing(text)));
                continue;
            }
            if (Role(source.Text) is not { } role || source.Cell is not { } label || Point(label.Address) is not { } first) continue;
            var last = label.MergeRange is { } range && Point(range.Split(':')[^1]) is { } edge ? edge : first;
            foreach (var neighbor in sources)
            {
                if (neighbor.Cell is not { } cell || cell.Sheet != label.Sheet || Point(cell.Address) is not { } at ||
                    !((at.Row == first.Row && at.Column == last.Column + 1) || (at.Column == first.Column && at.Row == last.Row + 1))) continue;
                var date = neighbor.Date;
                var ongoing = neighbor.Available && role == "end" && IsOngoing(neighbor.Text);
                // A text header's neighboring column can be another label; it is not a date value.
                if (date.Value is not null || ongoing || !neighbor.Available || IsUnknown(neighbor.Text))
                    yield return (role, new(neighbor.Id, date, ongoing));
            }
        }
    }

    // The split response encodes start/end roles but has no precision field.
    // Only fill this omission when both selected roles exactly match a unique
    // labelled pair. All other cases keep the usual review path in Resolve.
    internal static string? LabelledPrecision(WorkbookSection section, IEnumerable<(string Id, string Text, CellSource Cell)> cells)
    {
        if (section.StartEvidenceId is null || section.EndEvidenceId is null ||
            section.StartEvidenceId == section.EndEvidenceId || section.EndState != "dated") return null;
        var rows = cells.Select(c => new Source(c.Id, c.Text, c.Cell)).ToArray();
        var labelled = Labelled(rows).ToLookup(x => x.Role, x => x.Value);
        if (labelled["start"].ToArray() is not [var start] || labelled["end"].ToArray() is not [var end] ||
            start.Id != section.StartEvidenceId || end.Id != section.EndEvidenceId ||
            start.Date.Value is null || end.Date.Value is null || start.Date.Precision != end.Date.Precision ||
            string.CompareOrdinal(start.Date.Value, end.Date.Value) > 0) return null;
        return start.Date.Precision;
    }

    internal static int InclusiveMonths(string start, string end) =>
        (int.Parse(end[..4], CultureInfo.InvariantCulture) - int.Parse(start[..4], CultureInfo.InvariantCulture)) * 12 +
        int.Parse(end[5..7], CultureInfo.InvariantCulture) - int.Parse(start[5..7], CultureInfo.InvariantCulture) + 1;

    public static WorkbookPeriodResult Resolve(WorkbookSection section, IEnumerable<StoredRecord> cells)
    {
        if (section.Kind != "project") return new(new(null, null, "unknown", null), "unknown", []);
        var evidence = section.EvidenceIds.ToHashSet(StringComparer.Ordinal);
        var rows = cells.Where(x => evidence.Contains(x.Value.Text("id"))).Select(x => new Source(x.Value.Text("id"),
            x.Value.Text("text"), x.Value["sourceCell"]?.Deserialize<CellSource>(Json))).ToArray();
        var byId = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        var labelled = Labelled(rows).ToLookup(entry => entry.Role, entry => entry.Value, StringComparer.Ordinal);
        List<string> warnings = [];

        Boundary Select(string role, string? aiId)
        {
            var explicitValues = labelled[role].DistinctBy(x => x.Id).ToArray();
            if (explicitValues.Length == 1) return explicitValues[0];
            if (explicitValues.Length > 1)
            {
                warnings.Add(role == "start" ? "WORKBOOK_START_AMBIGUOUS" : "WORKBOOK_END_AMBIGUOUS");
                return new("", Unknown);
            }
            if (aiId is not null && byId.TryGetValue(aiId, out var row) &&
                !labelled[role == "start" ? "end" : "start"].Any(x => x.Id == aiId))
                return new(row.Id, row.Date, role == "end" && row.Available && IsOngoing(row.Text));
            return new("", Unknown);
        }

        var startSource = Select("start", section.StartEvidenceId);
        var endSource = Select("end", section.EndEvidenceId);
        if (startSource.Id.Length > 0 && startSource.Id == endSource.Id)
            return new(new(null, null, "unknown", null), "unknown", ["WORKBOOK_ENDPOINT_REUSED"]);
        var start = startSource.Date;
        var end = endSource.Date;
        // The final state always agrees with source-backed output. Without an explicit
        // label, a date cited alongside "unknown" or "ongoing" is not a confirmed end.
        if (end.Value is not null && !labelled["end"].Any(x => x.Id == endSource.Id) && section.EndState is ("unknown" or "ongoing"))
        {
            warnings.Add("WORKBOOK_END_STATE_CONFLICT");
            end = Unknown;
        }
        var endState = end.Value is not null ? "dated" : endSource.Ongoing ? "ongoing" : "unknown";
        if (section.EndState is { } suggested && suggested != endState && !warnings.Contains("WORKBOOK_END_STATE_CONFLICT"))
            warnings.Add(suggested == "dated" && endState == "unknown" ? "WORKBOOK_END_UNRESOLVED" : "WORKBOOK_END_STATE_CONFLICT");
        if (section.StartEvidenceId is not null && start.Value is null) warnings.Add("WORKBOOK_START_UNRESOLVED");
        if (endSource.Id.Length > 0 && endSource.Id != section.EndEvidenceId && endState != "unknown") warnings.Add("WORKBOOK_END_FROM_LABELLED_SOURCE");

        var known = new[] {start, end}.Where(d => d.Value is not null).ToArray();
        if (known.Length == 0) return new(new(null, null, "unknown", null), endState, warnings.ToArray());
        var mixed = known.Select(d => d.Precision).Distinct().Count() != 1;
        if (start.Value is not null && end.Value is not null &&
            (mixed ? string.CompareOrdinal(start.Value[..7], end.Value[..7]) : string.CompareOrdinal(start.Value, end.Value)) > 0)
            return new(new(null, null, "unknown", null), "unknown", [..warnings, "WORKBOOK_REVERSED_PERIOD"]);
        if (mixed)
            return new(new(null, null, "unknown", null), "unknown", [..warnings, "WORKBOOK_MIXED_DATE_PRECISION"]);
        var precision = known[0].Precision;
        if (precision != section.Precision) warnings.Add("WORKBOOK_PRECISION_FROM_SOURCE");
        int? months = start.Value is null || end.Value is null ? null : precision == "month"
            ? InclusiveMonths(start.Value, end.Value)
            : ProfileExtraction.Period(start.Value + "〜" + end.Value).Months;
        var period = new ExperiencePeriod(start.Value, end.Value, precision, months); period.Validate();
        return new(period, endState, warnings.ToArray());
    }
}
