using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Runner.Engine;

/// <summary>
/// Dates in a payload that change with the day of the run: <c>{date:yesterday}</c> or <c>{date:yesterday|dd.MM.yyyy}</c> inside any
/// text value. They become plain text when the job is created, so every attempt of a job works with the same day.
/// </summary>
public static partial class RunDates
{
    public const string DefaultFormat = "yyyy-MM-dd";
    public static readonly IReadOnlyList<(string Name, string Title)> Names =
    [
        ("today", "Day of the run"), ("yesterday", "Yesterday"), ("previous-workday", "Previous working day"), ("today-2", "2 days before"), ("today-7", "7 days before"), ("tomorrow", "Tomorrow"),
        ("week-start", "Monday of this week"), ("last-week-start", "Monday of last week"), ("last-week-end", "Sunday of last week"),
        ("month-start", "First day of this month"), ("month-end", "Last day of this month"), ("last-month-start", "First day of last month"), ("last-month-end", "Last day of last month"),
        ("year-start", "First day of this year")
    ];
    public static readonly IReadOnlyList<string> Formats = [DefaultFormat, "dd.MM.yyyy", "dd/MM/yyyy", "MM/dd/yyyy", "yyyyMMdd", "yyyy-MM", "yyyy"];

    private const string Marker = "{date:";
    // SQL text stays as written; dates reach a command as parameters.
    private const string SqlText = "commandText";
    internal static readonly JsonSerializerOptions Readable = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"\{date:([^{}|]*)(?:\|([^{}|]*))?\}")] private static partial Regex Token();
    [GeneratedRegex(@"^today-(\d{1,4})$")] private static partial Regex DaysBefore();
    [GeneratedRegex(@"^[yMd .\-/_]{1,32}$")] private static partial Regex Format();

    /// <summary>One text value that depends on the day: where it is and what it became.</summary>
    public sealed record Change(string Path, string Value);

    /// <summary>Whether a payload may hold such dates; a cheap check for the many that do not.</summary>
    public static bool Any(string payload) => payload.Contains(Marker, StringComparison.Ordinal);

    /// <summary>The payload for one day. Never throws: what cannot be read stays as it is.</summary>
    public static string Resolve(string payload, DateOnly day, WorkCalendar? calendar = null, List<Change>? changes = null)
    {
        if (!Any(payload)) return payload;
        try
        {
            var root = JsonNode.Parse(payload);
            return Walk(root, "", (path, text) =>
            {
                var value = Token().Replace(text, x => Date(x.Groups[1].Value, day, calendar) is { } date && Text(date, x.Groups[2]) is { } written ? written : x.Value);
                if (value != text) changes?.Add(new(path, value));
                return value;
            }) ? root!.ToJsonString(Readable) : payload;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return payload; }
    }

    /// <summary>What is wrong with the dates of a payload that is being saved, or null.</summary>
    public static string? Problem(string payload)
    {
        if (!Any(payload)) return null;
        string? problem = null;
        if (JsonHasDateInSql(payload)) return "A changing date works in a parameter, not in the SQL command itself";
        try
        {
            Walk(JsonNode.Parse(payload), "", (_, text) =>
            {
                var rest = Token().Replace(text, x =>
                {
                    if (Date(x.Groups[1].Value, new(2026, 1, 1), null) is not { } date) problem ??= $"Unknown date \"{x.Groups[1].Value}\"";
                    else if (Text(date, x.Groups[2]) is null) problem ??= $"The date format \"{x.Groups[2].Value}\" is not valid; use y, M and d, for example dd.MM.yyyy";
                    return "";
                });
                if (rest.Contains(Marker, StringComparison.Ordinal)) problem ??= "A date is not closed with \"}\"";
                return text;
            });
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return "The payload could not be read"; }
        return problem;
    }

    private static bool JsonHasDateInSql(string payload) => Flatten(payload).Any(x => IsSql(x.Key) && Any(x.Value));
    internal static bool IsSql(string path) => path == SqlText || path.EndsWith("." + SqlText, StringComparison.Ordinal);

    /// <summary>Text values of a payload by path, for example <c>settings.Report:Day</c>.</summary>
    internal static Dictionary<string, string> Flatten(string payload)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal);
        try { Collect(JsonNode.Parse(payload), "", all); } catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { }
        return all;
    }

    private static void Collect(JsonNode? node, string path, Dictionary<string, string> all)
    {
        if (all.Count >= 200) return;
        if (node is JsonObject map) foreach (var (name, value) in map) Collect(value, Join(path, name), all);
        else if (node is JsonArray list) for (var i = 0; i < list.Count; i++) Collect(list[i], Join(path, (i + 1).ToString(CultureInfo.InvariantCulture)), all);
        else all[path] = node?.ToJsonString() ?? "null";
    }

    internal static bool Walk(JsonNode? node, string path, Func<string, string, string> replace)
    {
        var changed = false;
        if (node is JsonObject map)
        {
            foreach (var (name, value) in map.ToList())
                if (name == SqlText) continue;
                else if (Text(value) is not { } text) changed |= Walk(value, Join(path, name), replace);
                else if (replace(Join(path, name), text) is var next && next != text) { map[name] = next; changed = true; }
        }
        else if (node is JsonArray list)
            for (var i = 0; i < list.Count; i++)
            {
                var at = Join(path, (i + 1).ToString(CultureInfo.InvariantCulture));
                if (Text(list[i]) is not { } text) changed |= Walk(list[i], at, replace);
                else if (replace(at, text) is var next && next != text) { list[i] = next; changed = true; }
            }
        return changed;
    }
    private static string Join(string path, string name) => path.Length == 0 ? name : path + "." + name;
    private static string? Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    /// <summary>The date a name stands for on a day, or null for an unknown name.</summary>
    public static DateOnly? Date(string name, DateOnly day, WorkCalendar? calendar)
    {
        var monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7)); var month = new DateOnly(day.Year, day.Month, 1);
        return name switch
        {
            "today" => day,
            "yesterday" => day.AddDays(-1),
            "tomorrow" => day.AddDays(1),
            "previous-workday" => PreviousWorkday(day, calendar ?? WorkCalendar.Weekdays),
            "week-start" => monday,
            "last-week-start" => monday.AddDays(-7),
            "last-week-end" => monday.AddDays(-1),
            "month-start" => month,
            "month-end" => month.AddMonths(1).AddDays(-1),
            "last-month-start" => month.AddMonths(-1),
            "last-month-end" => month.AddDays(-1),
            "year-start" => new DateOnly(day.Year, 1, 1),
            _ => DaysBefore().Match(name) is { Success: true } match ? day.AddDays(-int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)) : null
        };
    }

    private static DateOnly PreviousWorkday(DateOnly day, WorkCalendar calendar)
    {
        for (var i = 1; i <= 1000; i++) if (calendar.Works(day.AddDays(-i))) return day.AddDays(-i);
        return day.AddDays(-1);
    }

    public static string? Text(DateOnly date, string format) => !Format().IsMatch(format) ? null
        // A single letter would be a standard format with another meaning.
        : date.ToString(format.Length == 1 ? "%" + format : format, CultureInfo.InvariantCulture);
    private static string? Text(DateOnly date, Group format)
    {
        try { return Text(date, format.Success ? format.Value : DefaultFormat); } catch (FormatException) { return null; }
    }

    // ---- The day a run stands for ----------------------------------------------------------------------------------

    /// <summary>
    /// The local day of the occurrence that is dispatched now. When several were missed and only one run makes up for them
    /// (<c>Coalesce</c>), that is the newest of them.
    /// </summary>
    public static DateOnly DayOf(Schedule schedule, DateTime now, WorkCalendar? calendar)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId); var first = CalendarSchedule.LocalDate(schedule.NextUtc, zone);
        if (schedule.MisfirePolicy == "CatchUp") return first;
        var day = CalendarSchedule.LocalDate(now, zone);
        for (var i = 0; i < 366 && day > first; i++, day = day.AddDays(-1))
            if (Occurs(schedule, day, zone, calendar) is { } at && at <= now) return day;
        return first;
    }

    /// <summary>The first occurrence on a local day, or null. A schedule with a plain interval has one on every day it is needed.</summary>
    private static DateTime? Occurs(Schedule schedule, DateOnly day, TimeZoneInfo zone, WorkCalendar? calendar)
    {
        var start = CalendarSchedule.ToUtc(day, TimeOnly.MinValue, zone);
        if (schedule.Cron is null && schedule.Rule is null)
        {
            if (calendar?.Works(day) == false) return null;
            var after = (start - schedule.NextUtc).TotalSeconds;
            var at = schedule.NextUtc.AddSeconds(Math.Ceiling(after / schedule.IntervalSeconds) * schedule.IntervalSeconds);
            return CalendarSchedule.LocalDate(at, zone) == day ? at : null;
        }
        try { return CalendarSchedule.Next(schedule, start.AddTicks(-1), calendar) is var next && CalendarSchedule.LocalDate(next, zone) == day ? next : null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>The days of a range on which the schedule runs, or all of them.</summary>
    public static List<DateOnly> Days(Schedule schedule, DateOnly from, DateOnly to, bool every, WorkCalendar? calendar)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId); var days = new List<DateOnly>();
        for (var day = from; day <= to; day = day.AddDays(1)) if (every || Occurs(schedule, day, zone, calendar) is not null) days.Add(day);
        return days;
    }
}
