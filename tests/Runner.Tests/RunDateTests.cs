using System.Text.Json;
using Runner.Engine;
using Xunit;
namespace Runner.Tests;

public sealed class RunDateTests
{
    private static readonly DateOnly Friday = new(2027, 1, 1);

    [Theory]
    [InlineData("today", "2027-01-01")] [InlineData("yesterday", "2026-12-31")] [InlineData("tomorrow", "2027-01-02")] [InlineData("today-7", "2026-12-25")]
    [InlineData("week-start", "2026-12-28")] [InlineData("last-week-start", "2026-12-21")] [InlineData("last-week-end", "2026-12-27")]
    [InlineData("month-start", "2027-01-01")] [InlineData("month-end", "2027-01-31")] [InlineData("last-month-start", "2026-12-01")] [InlineData("last-month-end", "2026-12-31")] [InlineData("year-start", "2027-01-01")]
    public void Names_become_dates(string name, string expected) => Assert.Equal(expected, RunDates.Date(name, Friday, null)!.Value.ToString("yyyy-MM-dd"));

    [Fact] public void The_previous_working_day_respects_weekends_and_holidays()
    {
        var monday = new DateOnly(2027, 1, 4); Assert.Equal(Friday, RunDates.Date("previous-workday", monday, null));
        Assert.Equal(new DateOnly(2026, 12, 31), RunDates.Date("previous-workday", monday, new WorkCalendar([DayOfWeek.Saturday, DayOfWeek.Sunday], [Friday])));
        Assert.Equal(new DateOnly(2028, 2, 29), RunDates.Date("month-end", new(2028, 2, 3), null));
        Assert.Equal(new DateOnly(2026, 12, 28), RunDates.Date("week-start", new(2027, 1, 3), null)); // Sunday belongs to the week that ends
    }

    [Fact] public void Every_text_value_is_resolved_and_everything_else_is_kept()
    {
        const string payload = """{"application":"report","timeoutSeconds":60,"commandText":"SELECT '{date:today}'","settings":{"Report:Day":"{date:yesterday|dd.MM.yyyy}","Title":"Şube {date:today|yyyy}/{date:today|M}"},"arguments":["--day","{date:today}"]}""";
        var changes = new List<RunDates.Change>(); using var json = JsonDocument.Parse(RunDates.Resolve(payload, Friday, null, changes)); var root = json.RootElement;
        Assert.Equal(("31.12.2026", "Şube 2027/1"), (root.GetProperty("settings").GetProperty("Report:Day").GetString(), root.GetProperty("settings").GetProperty("Title").GetString()));
        Assert.Equal(("2027-01-01", 60, "SELECT '{date:today}'"), (root.GetProperty("arguments")[1].GetString(), root.GetProperty("timeoutSeconds").GetInt32(), root.GetProperty("commandText").GetString()));
        Assert.Equal(["settings.Report:Day", "settings.Title", "arguments.2"], changes.Select(x => x.Path));
        const string plain = """{ "a" : "{{ flow }} {other}" }"""; Assert.Same(plain, RunDates.Resolve(plain, Friday)); Assert.Null(RunDates.Problem(plain));
        Assert.Equal("{date:", RunDates.Resolve("{date:", Friday)); // Unreadable text never stops a dispatch.
    }

    [Theory]
    [InlineData("{date:someday}")] [InlineData("{date:today|HH:mm}")] [InlineData("{date:today|}")] [InlineData("{date:today")] [InlineData("{date:Today}")] [InlineData("{date:today-}")]
    public void Mistakes_are_reported_when_saving(string text) => Assert.NotNull(RunDates.Problem(JsonSerializer.Serialize(new { a = new[] { text } })));

    [Fact] public void Valid_dates_are_accepted_but_not_in_sql_text()
    {
        Assert.Null(RunDates.Problem("""{"a":"{date:yesterday}","b":["{date:today-3|yyyyMMdd}"]}"""));
        Assert.Contains("parameter", RunDates.Problem("""{"commandText":"SELECT '{date:today}'"}"""));
        Assert.All(RunDates.Names, x => Assert.NotNull(RunDates.Date(x.Name, Friday, null))); Assert.All(RunDates.Formats, x => Assert.NotNull(RunDates.Text(Friday, x)));
    }

    [Fact] public void One_run_for_several_missed_occurrences_stands_for_the_newest()
    {
        var schedule = new Schedule { Cron = "55 23 * * *", TimeZoneId = "Europe/Istanbul", NextUtc = new(2026, 12, 20, 20, 55, 0, DateTimeKind.Utc) };
        DateOnly Day(DateTime now) => RunDates.DayOf(schedule, now, null);
        Assert.Equal(new DateOnly(2026, 12, 20), Day(new(2026, 12, 20, 20, 55, 1, DateTimeKind.Utc)));
        Assert.Equal(new DateOnly(2026, 12, 20), Day(new(2026, 12, 20, 21, 30, 0, DateTimeKind.Utc))); // Late, after local midnight.
        Assert.Equal(new DateOnly(2026, 12, 22), Day(new(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc)));
        schedule.MisfirePolicy = "CatchUp"; Assert.Equal(new DateOnly(2026, 12, 20), Day(new(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc)));
        schedule = new Schedule { IntervalSeconds = 2 * 86400, NextUtc = new(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc) };
        Assert.Equal(new DateOnly(2026, 12, 22), Day(new(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc)));
    }

    [Fact] public void Days_of_a_range_follow_the_timetable_across_a_clock_change()
    {
        // 28 March 2027: Berlin skips 02:00–03:00.
        var schedule = new Schedule { Cron = "30 2 * * 0,1,5", TimeZoneId = "Europe/Berlin", NextUtc = DateTime.UtcNow };
        Assert.Equal([26, 28, 29], RunDates.Days(schedule, new(2027, 3, 26), new(2027, 3, 31), false, null).Select(x => x.Day));
        Assert.Equal([26, 29], RunDates.Days(schedule, new(2027, 3, 26), new(2027, 3, 31), false, WorkCalendar.Weekdays).Select(x => x.Day));
        Assert.Equal(6, RunDates.Days(schedule, new(2027, 3, 26), new(2027, 3, 31), true, null).Count);
        Assert.Equal(6, RunDates.Days(new Schedule { IntervalSeconds = 60, TimeZoneId = "Europe/Berlin", NextUtc = DateTime.UtcNow }, new(2027, 3, 26), new(2027, 3, 31), false, null).Count);
    }

    // ---- What changed ----------------------------------------------------------------------------------------------

    private static Dictionary<string, string> Facts(params (string, string)[] facts) => facts.ToDictionary(x => x.Item1, x => x.Item2);

    [Fact] public void Differences_are_named_without_values()
    {
        var before = Facts(("server", "A"), ("system", "Linux 1"), ("main", "Daily.exe"), ("setup", "1"), ("file:Daily.exe", "a"), ("file:Daily.dll", "a"), ("version:Daily.exe", "1.4.0.0"), ("file:appsettings.json", "a"), ("file:Old.dll", "a"),
            ("value:settings.Report:Branch", "x"), ("value:arguments.2", "x"), ("connection:ERP", "1"));
        Assert.Empty(RunFacts.Compare(before, before));
        var after = Facts(("server", "A"), ("system", "Linux 2"), ("main", "Daily.exe"), ("setup", "2"), ("file:Daily.exe", "b"), ("file:Daily.dll", "b"), ("version:Daily.exe", "1.5.0.0"), ("file:appsettings.json", "b"), ("file:New.dll", "a"),
            ("value:settings.Report:Branch", "y"), ("value:arguments.2", "y"), ("connection:ERP", "2"));
        Assert.Equal(["Daily.exe changed (1.4.0.0 → 1.5.0.0)", "appsettings.json changed", "New.dll is new", "Old.dll is no longer there", "The setup of the application in Runner changed",
            "The stored value \"ERP\" was changed", "Argument 2 changed", "Parameter Report:Branch changed", "The operating system was updated (Linux 1 → Linux 2)"], RunFacts.Compare(before, after));
        // Another server explains another operating system; without a report nothing is said about files.
        Assert.Equal(["Ran on another server (A → B)"], RunFacts.Compare(Facts(("server", "A"), ("system", "1"), ("main", "x"), ("file:x", "1")), Facts(("server", "B"), ("system", "2"))));
        Assert.Equal(["x was not found"], RunFacts.Compare(Facts(("main", "x"), ("file:x", "1")), Facts(("main", "x"))));
        var many = Enumerable.Range(1, 9).Select(x => ("file:L" + x + ".dll", "1")).Append(("main", "x")).Append(("file:x", "1"));
        Assert.Equal(["9 other program files changed, for example L1.dll"], RunFacts.Compare(Facts(("main", "x"), ("file:x", "1")), many.ToDictionary(x => x.Item1, x => x.Item2)));
    }

    [Fact] public void Program_files_are_read_again_only_after_a_change_and_data_files_are_ignored()
    {
        var folder = Directory.CreateTempSubdirectory("runner-facts-").FullName;
        try
        {
            string At(string name) => Path.Combine(folder, name);
            File.WriteAllText(At("Report"), "program"); File.WriteAllText(At("appsettings.json"), "{\"Password\":\"secret\"}"); File.WriteAllText(At("result.json"), "1"); File.WriteAllText(At("Report.deps.json"), "{}");
            File.Copy(typeof(RunDates).Assembly.Location, At("Report.dll")); File.WriteAllText(At("legacy.txt"), "x");
            var definition = new ApplicationDefinition { FileName = At("Report"), Arguments = ["legacy.txt", "--x"] };
            var first = ProgramFacts.Collect(definition, default);
            Assert.Equal(["Report", "Report.deps.json", "Report.dll", "appsettings.json", "legacy.txt"], first.Keys.Where(x => x.StartsWith("file:")).Select(x => x[5..]).Order(StringComparer.Ordinal));
            Assert.True(first.ContainsKey("version:Report")); Assert.DoesNotContain(first, x => x.Value.Contains("secret") || x.Value.Contains(folder) || x.Key.Contains(folder));
            Assert.Empty(RunFacts.Compare(first, ProgramFacts.Collect(definition, default)));
            File.WriteAllText(At("appsettings.json"), "{\"Password\":\"other!\"}"); File.WriteAllText(At("result.json"), "2");
            Assert.Equal(["appsettings.json changed"], RunFacts.Compare(first, ProgramFacts.Collect(definition, default)));
            definition.FileName = At("gone"); Assert.Equal(["gone was not found", "The setup of the application in Runner changed"], RunFacts.Compare(first, ProgramFacts.Collect(definition, default)));
        }
        finally { Directory.Delete(folder, true); }
    }
}
