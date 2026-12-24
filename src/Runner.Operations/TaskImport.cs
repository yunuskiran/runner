using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Runner.Engine;
namespace Runner.Operations;

/// <summary>One timetable of a task: a five-field cron expression, a calendar rule for every few days or weeks, or an interval.</summary>
public sealed record ImportedTimetable(string Text, string? Cron, int IntervalSeconds, string TimeZoneId, string MisfirePolicy, string? Rule = null);
/// <param name="Problem">Why the task cannot be imported; null when it can.</param>
/// <param name="Notes">What differs from Task Scheduler and is worth knowing before switching over.</param>
public sealed record ImportedTask(string Name, bool Enabled, string Program, ApplicationDefinition? Definition, int TimeoutSeconds, int MaxAttempts,
    IReadOnlyList<ImportedTimetable> Timetables, IReadOnlyList<string> Notes, string? Problem, string OverlapPolicy = OverlapPolicies.Skip);

/// <summary>Reads tasks exported from Windows Task Scheduler (<c>Export…</c>, or <c>schtasks /query /xml</c>). It only reads: nothing is run or saved.</summary>
public static partial class TaskImport
{
    public const int MaxTasks = 500, MaxLength = 4 * 1024 * 1024;
    private const int MaxTimetables = 8, Day = 1440;
    private static readonly string[] Weekdays = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    private static readonly string[] Months = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    [GeneratedRegex(@"<\?xml[^>]*\?>")] private static partial Regex Declaration();

    /// <summary>The declared encoding is often wrong: redirecting the output of schtasks writes another one than UTF-16.</summary>
    public static string Decode(byte[] data)
    {
        if (data is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(data, 2, data.Length - 2);
        if (data is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2);
        if (data is [0xEF, 0xBB, 0xBF, ..]) return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        if (data is [_, 0, ..]) return Encoding.Unicode.GetString(data);
        try { return new UTF8Encoding(false, true).GetString(data); } catch (DecoderFallbackException) { return Encoding.Latin1.GetString(data); }
    }

    /// <summary>Throws <see cref="FormatException"/> when the text holds no exported tasks. Windows' own tasks are left out.</summary>
    public static List<ImportedTask> Read(string xml, string timeZone, DateTime localNow)
    {
        XElement root;
        try
        {
            // Without "ONE", schtasks writes several documents after each other.
            using var reader = XmlReader.Create(new StringReader("<all>" + Declaration().Replace(xml, "") + "</all>"), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxLength + 100 });
            root = XElement.Load(reader);
        }
        catch (XmlException) { throw new FormatException("This is not an XML file exported from Task Scheduler"); }
        var tasks = root.Descendants().Where(x => x.Name.LocalName == "Task" && Child(x, "Actions") is not null).ToList();
        if (tasks.Count == 0) throw new FormatException("The file contains no exported tasks");
        var named = tasks.Select(x => (Task: x, Path: PathOf(x))).Where(x => !x.Path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)).ToList();
        if (named.Count == 0) throw new FormatException("The file contains only Windows' own tasks");
        if (named.Count > MaxTasks) throw new FormatException($"The file contains more than {MaxTasks} tasks");
        return [.. named.Select(x => Read(x.Task, x.Path, timeZone, localNow))];
    }

    private static string PathOf(XElement task)
    {
        if (Text(Child(task, "RegistrationInfo"), "URI") is { Length: > 0 } uri) return uri;
        for (var node = task.PreviousNode; node is not null and not XElement; node = node.PreviousNode)
            if (node is XComment comment && comment.Value.Trim().StartsWith('\\')) return comment.Value.Trim();
        return "";
    }

    private static ImportedTask Read(XElement task, string path, string timeZone, DateTime localNow)
    {
        var name = path.Split('\\')[^1]; var settings = Child(task, "Settings"); var notes = new List<string>(); string? problem = null;
        ApplicationDefinition? definition = null; var program = "";
        var actions = Child(task, "Actions")!.Elements().ToList();
        if (actions.Count != 1) problem = actions.Count == 0 ? "The task has no action" : "The task has several actions. Set up each program and connect them with a workflow or flow";
        else if (actions[0].Name.LocalName != "Exec") problem = "The task does not start a program";
        else
        {
            program = Expand(Text(actions[0], "Command")?.Trim().Trim('"') ?? "");
            var arguments = Expand(Text(actions[0], "Arguments") ?? "");
            if (arguments.Contains("$(", StringComparison.Ordinal)) problem = "The arguments use Task Scheduler variables, which only exist there";
            definition = new() { FileName = Locate(program), Arguments = [.. SplitArguments(arguments)], WorkingDirectory = Expand(Text(actions[0], "WorkingDirectory")?.Trim().Trim('"') ?? "") };
        }
        if (definition is not null && new[] { definition.FileName, definition.WorkingDirectory }.Concat(definition.Arguments).Select(x => Variable().Match(x)).FirstOrDefault(x => x.Success) is { } left)
            notes.Add($"{left.Value} is not replaced by Runner. Change the application after the import");
        var misfire = Text(settings, "StartWhenAvailable") == "true" ? "Coalesce" : "Skip";
        // Task Scheduler's default does not start a second instance.
        var instances = Text(settings, "MultipleInstancesPolicy"); var overlap = instances switch { "Parallel" => OverlapPolicies.Allow, "Queue" => OverlapPolicies.Wait, _ => OverlapPolicies.Skip };
        if (instances == "StopExisting") notes.Add("Task Scheduler stopped the running program for the next one. Runner leaves out the next run instead, until the running one has finished");
        if (overlap == OverlapPolicies.Wait && misfire == "Skip") { misfire = "Coalesce"; notes.Add("A start missed while Runner was stopped is made up once, because this task waits for its previous run"); }
        var timetables = new List<ImportedTimetable>();
        foreach (var trigger in Child(task, "Triggers")?.Elements() ?? [])
        {
            if (Text(trigger, "Enabled") == "false") continue;
            if (Instant(Text(trigger, "EndBoundary")) is { } end) { if (end.Time < localNow) continue; notes.Add($"One timetable ends on {end.Time:yyyy-MM-dd}. Runner has no end date: pause the schedule then"); }
            var found = Convert(trigger, out var note);
            if (note is not null) notes.Add(note);
            if (Instant(Text(trigger, "StartBoundary")) is { } start && start.Time > localNow && found.Count > 0) notes.Add($"One timetable starts on {start.Time:yyyy-MM-dd}. Resume the schedule then");
            timetables.AddRange(found.Select(x => x with { TimeZoneId = Instant(Text(trigger, "StartBoundary"))?.Utc == true ? "UTC" : timeZone, MisfirePolicy = misfire }));
        }
        timetables = [.. timetables.Distinct()];
        if (timetables.Count > MaxTimetables) { problem ??= "The task has too many different start times"; timetables.Clear(); }
        if (timetables.Count == 0) notes.Add("No timetable is imported. Start it by hand, or add a schedule afterwards");
        var principal = Child(Child(task, "Principals"), "Principal");
        if ((Text(principal, "UserId") ?? Text(principal, "GroupId")) is { Length: > 0 } user) notes.Add($"It ran as {(user == "S-1-5-18" ? "SYSTEM" : user)}. In Runner it runs as Runner's own user, which needs the same access");
        var limit = Duration(Text(settings, "ExecutionTimeLimit")) ?? TimeSpan.FromDays(3);
        var restart = Child(settings, "RestartOnFailure"); var attempts = int.TryParse(Text(restart, "Count"), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? Math.Min(count, 19) + 1 : 1;
        return new(name, Text(settings, "Enabled") != "false", program, definition, limit <= TimeSpan.Zero ? 86400 : (int)Math.Clamp(limit.TotalSeconds, 1, 86400), attempts, timetables, notes, problem, overlap);
    }

    /// <summary>Only well-known folders: the server's environment also holds secrets, which a file must not be able to read.</summary>
    private static string Expand(string text) => Variable().Replace(text, x => KnownVariables.Contains(x.Groups[1].Value) ? Environment.GetEnvironmentVariable(x.Groups[1].Value) ?? x.Value : x.Value);
    [GeneratedRegex("%([^%]+)%")] private static partial Regex Variable();
    private static readonly HashSet<string> KnownVariables = new(["SystemRoot", "windir", "SystemDrive", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData", "CommonProgramFiles", "Public"], StringComparer.OrdinalIgnoreCase);

    /// <summary>A name without a folder is looked up as Windows would, so that <c>dotnet</c> becomes a full path.</summary>
    private static string Locate(string program)
    {
        if (program.Length == 0 || program.Contains('\\') || program.Contains('/')) return program;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (var candidate in new[] { program, program + ".exe" })
                if (Path.IsPathFullyQualified(folder) && File.Exists(Path.Combine(folder, candidate))) return Path.Combine(folder, candidate);
        return program;
    }

    /// <summary>Splits a Windows command line like the C runtime: quotes group, and backslashes escape only before a quote.</summary>
    public static List<string> SplitArguments(string line)
    {
        var result = new List<string>(); var current = new StringBuilder(); bool quoted = false, any = false;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\')
            {
                var slashes = 1; while (i + slashes < line.Length && line[i + slashes] == '\\') slashes++;
                var quote = i + slashes < line.Length && line[i + slashes] == '"';
                current.Append('\\', quote ? slashes / 2 : slashes); any = true; i += slashes - 1;
                if (quote && slashes % 2 == 1) { current.Append('"'); i++; }
            }
            else if (line[i] == '"')
            {
                any = true;
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; } else quoted = !quoted;
            }
            else if (!quoted && (line[i] is ' ' or '\t')) { if (any) result.Add(current.ToString()); current.Clear(); any = false; }
            else { current.Append(line[i]); any = true; }
        }
        if (any) result.Add(current.ToString());
        return result;
    }

    // ---- Timetables ------------------------------------------------------------------------------------------------

    private static List<ImportedTimetable> Convert(XElement trigger, out string? note)
    {
        note = null; var kind = trigger.Name.LocalName;
        if (kind is not ("CalendarTrigger" or "TimeTrigger")) { note = $"The trigger \"{Words(kind)}\" has no counterpart in Runner"; return []; }
        if (Instant(Text(trigger, "StartBoundary")) is not { } start) { note = "A trigger without a start time was left out"; return []; }
        var at = start.Time.Hour * 60 + start.Time.Minute;
        var repetition = Child(trigger, "Repetition"); var every = Duration(Text(repetition, "Interval")); var lasts = Duration(Text(repetition, "Duration"));
        if (every is { } wrong && (wrong < TimeSpan.FromMinutes(1) || wrong.Ticks % TimeSpan.TicksPerMinute != 0)) { note = "A repetition of less than a minute or with seconds was left out"; return []; }
        var step = every is { } e ? (int)Math.Min(e.TotalMinutes, 366 * Day) : 0;
        if (kind == "TimeTrigger")
        {
            if (step == 0) { note = $"It ran once on {start.Time:yyyy-MM-dd HH:mm}; a single run is not imported"; return []; }
            if (lasts is not null) { note = "A repetition that ended after one period was left out"; return []; }
            // Steps that do not fit into a day drift from day to day, which only an interval can express.
            if (Day % step != 0) { note = $"It is started every {Span(step)}, counted from the moment the schedule is created"; return [new("Every " + Span(step), null, step * 60, "", "")]; }
            return Crons([.. Enumerable.Range(0, Day / step).Select(i => (at + i * step) % Day)], "* * *", "Every " + Span(step), out note);
        }
        var window = lasts is { } l ? (int)Math.Min(l.TotalMinutes, Day) : Day;
        var times = step == 0 ? [at] : Enumerable.Range(0, (window + step - 1) / step).Select(i => at + i * step).ToArray();
        var text = step == 0 ? $"at {start.Time:HH:mm}" : $"every {Span(step)} from {start.Time:HH:mm}" + (window < Day ? $" for {Span(window)}" : "");
        if (Child(trigger, "ScheduleByDay") is { } daily)
        {
            var days = Number(daily, "DaysInterval");
            if (days != 1 && step == 0 && days is >= 1 and <= 366)
                return [Rule($"Every {days} days {text}, counted from {start.Time:yyyy-MM-dd}", new("day", days, $"{start.Time:HH:mm}", DateOnly.FromDateTime(start.Time)))];
            if (days != 1) { note = $"\"Every {days} days\" with a repetition cannot be taken over exactly; it was left out"; return []; }
            return Crons([.. times.Select(x => x % Day)], "* * *", "Every day " + text, out note);
        }
        if (times[^1] >= Day) { note = "A repetition past midnight on selected days was left out"; return []; }
        if (Child(trigger, "ScheduleByWeek") is { } weekly)
        {
            var days = Names(Child(weekly, "DaysOfWeek"), Weekdays); var weeks = Number(weekly, "WeeksInterval");
            if (days.Count == 0) { note = "A weekly trigger without a day was left out"; return []; }
            // Which week a day before the start day belongs to depends on where a week begins, so such a combination is not guessed.
            var first = (int)start.Time.DayOfWeek;
            if (weeks is > 1 and <= 52 && step == 0 && (days is [var only] ? only == first : first > 0 && days.All(x => x >= first)))
                return [Rule($"{string.Join(", ", days.Select(x => Weekdays[x]))} {text}, every {weeks} weeks counted from {start.Time:yyyy-MM-dd}", new("week", weeks, $"{start.Time:HH:mm}", DateOnly.FromDateTime(start.Time), [.. days]))];
            if (weeks != 1) { note = $"\"Every {weeks} weeks\" with these days or repetitions cannot be taken over exactly; it was left out"; return []; }
            return Crons(times, "* * " + List(days), string.Join(", ", days.Select(x => Weekdays[x])) + " " + text, out note);
        }
        var months = Names(Child(Child(trigger, "ScheduleByMonth") ?? Child(trigger, "ScheduleByMonthDayOfWeek"), "Months"), Months).Select(x => x + 1).ToList();
        var month = months.Count is 0 or 12 ? "*" : List(months); var suffix = months.Count is 0 or 12 ? " of every month" : " of " + string.Join(", ", months.Select(x => Months[x - 1]));
        if (Child(trigger, "ScheduleByMonth") is { } monthly)
        {
            var all = Child(monthly, "DaysOfMonth")?.Elements().Select(x => x.Value.Trim()).ToList() ?? [];
            var numbers = all.Where(x => x != "Last").Select(x => int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 31 ? n : 0).ToList();
            if (all.Count == 0 || numbers.Contains(0)) { note = "A monthly trigger without a valid day was left out"; return []; }
            var result = numbers.Count == 0 ? [] : Crons(times, $"{List(numbers)} {month} *", $"Day {string.Join(", ", numbers)}{suffix} {text}", out note);
            if (all.Contains("Last")) result.AddRange(Crons(times, $"L {month} *", $"Last day{suffix} {text}", out note));
            return result;
        }
        if (Child(trigger, "ScheduleByMonthDayOfWeek") is { } nth)
        {
            var result = new List<ImportedTimetable>();
            foreach (var week in Child(nth, "Weeks")?.Elements().Select(x => x.Value.Trim()) ?? [])
                foreach (var day in Names(Child(nth, "DaysOfWeek"), Weekdays))
                    if (week is "1" or "2" or "3" or "4" or "Last")
                        result.AddRange(Crons(times, $"* {month} {day}{(week == "Last" ? "L" : "#" + week)}", $"{(week == "Last" ? "Last" : week + ".")} {Weekdays[day]}{suffix} {text}", out note));
            if (result.Count == 0) note = "A monthly trigger without a valid day was left out";
            return result;
        }
        note = "A trigger was not understood and left out"; return [];
    }

    private static ImportedTimetable Rule(string text, CalendarRule rule) => new(text, null, 60, "", "", JsonSerializer.Serialize(rule, JsonSerializerOptions.Web));

    /// <summary>Hours with the same minutes share one expression: 09:00 every 40 minutes becomes <c>0,40</c> and <c>20</c> in alternating hours.</summary>
    private static List<ImportedTimetable> Crons(int[] times, string days, string text, out string? note)
    {
        note = null;
        var groups = times.Distinct().GroupBy(x => x / 60).Select(h => (Hour: h.Key, Minutes: List([.. h.Select(x => x % 60)]))).GroupBy(x => x.Minutes).ToList();
        return [.. groups.Select(g => new ImportedTimetable(text, $"{(g.Key == "0-59" ? "*" : g.Key)} {(g.Count() == 24 ? "*" : List([.. g.Select(x => x.Hour)]))} {days}", 60, "", ""))];
    }

    /// <summary><c>1,2,3,5</c> → <c>1-3,5</c>; keeps cron expressions within their length limit.</summary>
    private static string List(List<int> values)
    {
        var sorted = values.Distinct().Order().ToList(); var parts = new List<string>();
        var step = sorted.Count > 3 ? sorted[1] - sorted[0] : 0;
        if (step > 1 && Enumerable.Range(1, sorted.Count - 1).All(i => sorted[i] - sorted[i - 1] == step)) return $"{sorted[0]}-{sorted[^1]}/{step}";
        for (int i = 0, j; i < sorted.Count; i = j + 1)
        {
            for (j = i; j + 1 < sorted.Count && sorted[j + 1] == sorted[j] + 1; j++) { }
            parts.Add(j - i > 1 ? $"{sorted[i]}-{sorted[j]}" : string.Join(',', sorted.Skip(i).Take(j - i + 1)));
        }
        return string.Join(',', parts);
    }

    private static string Span(int minutes) => minutes % 60 != 0 ? $"{minutes} minutes" : minutes == 60 ? "hour" : $"{minutes / 60} hours";
    private static string Words(string trigger) => trigger switch { "BootTrigger" => "at startup", "LogonTrigger" => "at log on", "EventTrigger" => "on an event", "IdleTrigger" => "on idle", "SessionStateChangeTrigger" => "on session change", "RegistrationTrigger" => "at task creation", _ => trigger };

    // ---- XML -------------------------------------------------------------------------------------------------------

    private static XElement? Child(XElement? parent, string name) => parent?.Elements().FirstOrDefault(x => x.Name.LocalName == name);
    private static string? Text(XElement? parent, string name) => Child(parent, name)?.Value.Trim();
    private static int Number(XElement parent, string name) => int.TryParse(Text(parent, name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 1;
    private static List<int> Names(XElement? parent, string[] names) => [.. (parent?.Elements() ?? []).Select(x => Array.IndexOf(names, x.Name.LocalName)).Where(x => x >= 0).Distinct()];
    private static TimeSpan? Duration(string? text) { try { return string.IsNullOrEmpty(text) ? null : XmlConvert.ToTimeSpan(text); } catch (Exception e) when (e is FormatException or OverflowException) { return null; } }

    /// <summary>A time without an offset is local time. With one, the task was synchronized across time zones and does not follow daylight saving.</summary>
    private static (DateTime Time, bool Utc)? Instant(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var fixedZone = text.EndsWith('Z') || Regex.IsMatch(text, @"[+-]\d\d:\d\d$");
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)) return null;
        return (fixedZone ? value.UtcDateTime : value.DateTime, fixedZone);
    }
}
