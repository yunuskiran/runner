using Runner.Engine;
using System.Text;
using Cronos;
using Runner.Operations;
using Xunit;
namespace Runner.Tests;

public sealed class TaskImportTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0);
    private static string Task(string triggers, string settings = "", string action = "<Exec><Command>/usr/bin/printf</Command></Exec>", string uri = @"\Reports\Daily") => $"""
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><RegistrationInfo><URI>{uri}</URI></RegistrationInfo>
        <Triggers>{triggers}</Triggers><Settings>{settings}</Settings><Actions Context="Author">{action}</Actions></Task>
        """;
    private static ImportedTask One(string xml) => Assert.Single(TaskImport.Read(xml, "Europe/Istanbul", Now));
    private static string Calendar(string body, string start = "2024-01-15T09:30:00", string repetition = "") => $"<CalendarTrigger>{repetition}<StartBoundary>{start}</StartBoundary><Enabled>true</Enabled>{body}</CalendarTrigger>";
    private const string Daily = "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>";
    private static string Repeat(string interval, string duration = "") => $"<Repetition><Interval>{interval}</Interval>{(duration.Length > 0 ? $"<Duration>{duration}</Duration>" : "")}</Repetition>";

    public static TheoryData<string, string[]> Triggers => new()
    {
        { Calendar(Daily), ["30 9 * * *"] },
        { Calendar("<ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek><Monday/><Tuesday/><Wednesday/><Thursday/><Friday/></DaysOfWeek></ScheduleByWeek>"), ["30 9 * * 1-5"] },
        { Calendar("<ScheduleByMonth><DaysOfMonth><Day>1</Day><Day>15</Day><Day>Last</Day></DaysOfMonth><Months><January/><July/></Months></ScheduleByMonth>"), ["30 9 1,15 1,7 *", "30 9 L 1,7 *"] },
        { Calendar("<ScheduleByMonthDayOfWeek><Weeks><Week>2</Week><Week>Last</Week></Weeks><DaysOfWeek><Friday/></DaysOfWeek><Months><January/><February/><March/><April/><May/><June/><July/><August/><September/><October/><November/><December/></Months></ScheduleByMonthDayOfWeek>"), ["30 9 * * 5#2", "30 9 * * 5L"] },
        { Calendar(Daily, "2024-01-15T00:05:00", Repeat("PT15M", "P1D")), ["5-50/15 * * * *"] },
        { Calendar(Daily, "2024-01-15T08:00:00", Repeat("PT30M", "PT4H")), ["0,30 8-11 * * *"] },
        { Calendar(Daily, "2024-01-15T22:00:00", Repeat("PT1H", "PT4H")), ["0 0,1,22,23 * * *"] },
        { "<TimeTrigger><Repetition><Interval>PT5M</Interval></Repetition><StartBoundary>2024-01-01T00:00:00</StartBoundary></TimeTrigger>", ["0-55/5 * * * *"] },
        { "<TimeTrigger><Repetition><Interval>PT2H</Interval></Repetition><StartBoundary>2024-01-01T01:10:00</StartBoundary></TimeTrigger>", ["10 1-23/2 * * *"] },
        { Calendar(Daily, "2024-01-15T00:00:00", Repeat("PT1M")), ["* * * * *"] },
    };
    [Theory, MemberData(nameof(Triggers))] public void Timetables_become_cron(string trigger, string[] expected)
    {
        var task = One(Task(trigger)); Assert.Equal(expected, task.Timetables.Select(x => x.Cron)); Assert.All(task.Timetables, x => { CronExpression.Parse(x.Cron!); Assert.Equal("Europe/Istanbul", x.TimeZoneId); });
    }

    [Fact] public void Repetition_that_does_not_fit_the_hour_starts_at_the_same_times()
    {
        var task = One(Task(Calendar(Daily, "2024-01-15T09:00:00", Repeat("PT40M", "PT4H"))));
        var from = new DateTime(2027, 1, 5, 0, 0, 0, DateTimeKind.Utc);
        var found = task.Timetables.SelectMany(x => CronExpression.Parse(x.Cron!).GetOccurrences(from, from.AddDays(1))).Order().Select(x => x.ToString("HH:mm"));
        Assert.Equal(["09:00", "09:40", "10:20", "11:00", "11:40", "12:20"], found);
    }

    [Fact] public void What_runner_cannot_do_is_said_and_never_guessed()
    {
        foreach (var (trigger, text) in new[] { ("<LogonTrigger/>", "at log on"), (Calendar("<ScheduleByDay><DaysInterval>2</DaysInterval></ScheduleByDay>", repetition: Repeat("PT1H")), "Every 2 days"),
            (Calendar("<ScheduleByWeek><WeeksInterval>2</WeeksInterval><DaysOfWeek><Monday/><Sunday/></DaysOfWeek></ScheduleByWeek>"), "Every 2 weeks"), ("<TimeTrigger><StartBoundary>2024-01-01T01:00:00</StartBoundary></TimeTrigger>", "ran once") })
        { var task = One(Task(trigger)); Assert.Empty(task.Timetables); Assert.Contains(task.Notes, x => x.Contains(text)); Assert.Null(task.Problem); }
        Assert.Contains("several actions", One(Task("", action: "<Exec><Command>a</Command></Exec><Exec><Command>b</Command></Exec>")).Problem);
        Assert.Contains("does not start", One(Task("", action: "<ComHandler/>")).Problem);
        Assert.Contains("variables", One(Task("", action: "<Exec><Command>a</Command><Arguments>$(Arg0)</Arguments></Exec>")).Problem);
        var drifting = One(Task("<TimeTrigger><Repetition><Interval>PT7H</Interval></Repetition><StartBoundary>2024-01-01T00:00:00</StartBoundary></TimeTrigger>")).Timetables[0]; Assert.Equal((null, 25200), (drifting.Cron, drifting.IntervalSeconds));
        Assert.Empty(One(Task($"<CalendarTrigger><StartBoundary>2024-01-01T01:00:00</StartBoundary><EndBoundary>2025-01-01T00:00:00</EndBoundary>{Daily}</CalendarTrigger>")).Timetables);
    }

    [Fact] public void Every_few_days_or_weeks_become_rules()
    {
        string? Rule(string body) => Assert.Single(One(Task(Calendar(body))).Timetables).Rule;
        Assert.Equal("""{"every":"day","count":2,"time":"09:30","from":"2024-01-15","days":null}""", Rule("<ScheduleByDay><DaysInterval>2</DaysInterval></ScheduleByDay>"));
        Assert.Equal("""{"every":"week","count":2,"time":"09:30","from":"2024-01-15","days":[1,5]}""", Rule("<ScheduleByWeek><WeeksInterval>2</WeeksInterval><DaysOfWeek><Monday/><Friday/></DaysOfWeek></ScheduleByWeek>"));
    }

    [Theory] [InlineData("", "Skip", "Skip")] [InlineData("IgnoreNew", "Skip", "Skip")] [InlineData("Parallel", "Allow", "Skip")] [InlineData("Queue", "Wait", "Coalesce")] [InlineData("StopExisting", "Skip", "Skip")]
    public void The_rule_for_running_instances_is_taken_over(string policy, string overlap, string misfire)
    {
        var task = One(Task(Calendar(Daily), policy.Length == 0 ? "" : $"<MultipleInstancesPolicy>{policy}</MultipleInstancesPolicy>"));
        Assert.Equal((overlap, misfire), (task.OverlapPolicy, task.Timetables[0].MisfirePolicy)); Assert.Equal(policy == "StopExisting", task.Notes.Any(x => x.Contains("stopped the running program")));
        CalendarSchedule.Validate(new Schedule { Cron = task.Timetables[0].Cron, OverlapPolicy = task.OverlapPolicy, MisfirePolicy = task.Timetables[0].MisfirePolicy });
    }

    [Fact] public void Settings_and_program_are_taken_over()
    {
        var task = One(Task(Calendar(Daily, "2024-01-15T09:30:00Z"), "<Enabled>false</Enabled><StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT2H</ExecutionTimeLimit><RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>",
            """<Exec><Command>"/usr/bin/printf"</Command><Arguments>--day "to day" x</Arguments><WorkingDirectory>/tmp</WorkingDirectory></Exec>"""));
        Assert.Equal(("Daily", false, 7200, 4), (task.Name, task.Enabled, task.TimeoutSeconds, task.MaxAttempts)); Assert.Equal(("/usr/bin/printf", "/tmp"), (task.Definition!.FileName, task.Definition.WorkingDirectory));
        Assert.Equal(["--day", "to day", "x"], task.Definition.Arguments); Assert.Equal(("UTC", "Coalesce"), (task.Timetables[0].TimeZoneId, task.Timetables[0].MisfirePolicy));
        var plain = One(Task(Calendar(Daily), action: "<Exec><Command>printf</Command></Exec>")); Assert.Equal((86400, 1, "Skip"), (plain.TimeoutSeconds, plain.MaxAttempts, plain.Timetables[0].MisfirePolicy)); Assert.EndsWith("/printf", plain.Definition!.FileName);
    }

    [Theory]
    [InlineData("""a "b c" d""", "a", "b c", "d")] [InlineData("""--path "C:\My Apps\\" x""", "--path", @"C:\My Apps\", "x")] [InlineData("""C:\a\b \"q\" "" """, @"C:\a\b", "\"q\"", "")] [InlineData("""a"b"" c d""", "ab\" c d")]
    public void Command_line_is_split_like_windows_does(string line, params string[] expected) => Assert.Equal(expected, TaskImport.SplitArguments(line));

    [Fact] public void Server_environment_cannot_be_read_with_a_file()
    {
        Environment.SetEnvironmentVariable("TASK_IMPORT_SECRET", "hidden"); if (Environment.GetEnvironmentVariable("ProgramData") is null) Environment.SetEnvironmentVariable("ProgramData", "/data");
        var task = One(Task(Calendar(Daily), action: "<Exec><Command>%ProgramData%/a</Command><Arguments>%TASK_IMPORT_SECRET%</Arguments></Exec>"));
        Assert.Equal("%TASK_IMPORT_SECRET%", Assert.Single(task.Definition!.Arguments)); Assert.DoesNotContain("%", task.Definition.FileName); Assert.Contains(task.Notes, x => x.StartsWith("%TASK_IMPORT_SECRET%"));
    }

    [Fact] public void Every_kind_of_export_is_read()
    {
        const string head = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n"; var one = head + Task(Calendar(Daily), uri: @"\Ödeme raporu");
        foreach (var data in new[] { [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(one)], Encoding.Unicode.GetBytes(one), Encoding.UTF8.GetBytes(one), [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(one)] })
            Assert.Equal("Ödeme raporu", One(TaskImport.Decode(data)).Name);
        var all = head + "<Tasks>" + Task("", uri: @"\Microsoft\Windows\Defrag") + "<!-- \\Second -->" + Task("", uri: "").Replace("<URI></URI>", "") + Task("") + "</Tasks>";
        Assert.Equal(["Second", "Daily"], TaskImport.Read(all, "UTC", Now).Select(x => x.Name));
        Assert.Equal(2, TaskImport.Read(one + "\r\n" + one, "UTC", Now).Count);
        foreach (var bad in new[] { "", "text", "<a/>", "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><Task>&e;</Task>", Task("", uri: @"\Microsoft\X") }) Assert.Throws<FormatException>(() => TaskImport.Read(bad, "UTC", Now));
    }
}
