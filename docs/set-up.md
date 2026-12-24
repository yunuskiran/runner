# Set up from the dashboard

The **Set up** screen covers what used to need environment variables or JSON files. Everything on it takes effect at once, on every server.

![Set up](images/setup.png)

| Part | Who may use it |
|---|---|
| Connections and secret values, alert recipients, folders to watch, outside monitor | Admin, reading included |
| Holidays and days off | Operator |

## Connections and secret values

![A database connection](images/setup-connection.png)

- **Database**: used by database commands, flows, integrations and packages.
- **Mail server**: used by flows and alert e-mails. Encrypted connections use STARTTLS, usually port 587; port 465 is not supported.
- **Web address**: the base address and secret headers of a flow's or integration's HTTP connection.
- **Secret value**: a password or key for your own applications, see below.

Passwords are stored encrypted in Runner's database. The API, the screen, jobs, logs and the audit trail never return them; an empty password field means "keep the stored one". If the server address changes, the password must be entered again, so that it is not sent somewhere else by accident. A connection that an application, a database schedule or an alert recipient uses cannot be deleted. Flow definitions are not checked: a flow whose connection is gone fails with a clear error.

Connections from configuration keep working. They are listed without details, and win over a stored one with the same name.

**Keep the keys.** The passwords are encrypted with the keys in `Security:KeyDirectory`. `deploy/setup.ps1` sets this folder. With several servers it must be one shared folder. Restrict access to it and include it in the backup: with the database alone the passwords cannot be read, and they have to be entered again.

### Passwords for applications

![Stored values of an application](images/application-secrets.png)

In **Set up applications**, under **Passwords and connections**, choose a setting such as `ConnectionStrings:Main` and the stored secret or database connection it receives. Runner passes the value at each start, in the same way as other settings. A job cannot set or see it, and Runner replaces it with `***` in the application's output (values shorter than four characters are not replaced, because they would match ordinary text). The application itself can of course read its own password.

## Alert recipients

![Alerts by e-mail](images/setup-alerts.png)

Each recipient is a list of e-mail addresses or a Teams channel. Choose what it hears about (failed jobs, missed deadlines, unusual runs) and for which schedules. **Send a test** tries it.

- For Teams, create a workflow in the channel from the template that posts when a webhook request is received, and paste its address. The address is a secret and is stored like a password.
- After a message, further alerts of the same schedule (or job type) and kind are only counted for 15 minutes; the next message says how many there were. All of them stay in the alert inbox.
- A recipient receives only alerts raised after it was added or switched on.
- Messages contain the names, times, error code and a link, but no payload, output or SQL.
- Delivery is at least once: after a crash a message can arrive twice. After eight failed attempts it is given up, and the screen shows why.

### Daily summary

Tick **Daily summary** and choose a time. The recipient gets one message a day: how many runs ended yesterday and how, which failed, missed their deadline or were unusual, what runs today and whether maintenance is planned. With **Only these schedules** it covers just those. **Send the summary now** shows what it looks like. A recipient may have only the summary and no alerts. After a longer stop of Runner there is one summary, not one for each missed day. It is sent at least once, like alerts.

The signed webhook from `Alerts__WebhookUrl` works as before, independently of the recipients. `Alerts__DeliveryEnabled=false` stops both.

## Start when a file arrives

![Watching a folder](images/setup-files.png)

Choose the schedule, the folder and the names to look for, for example `*.csv;*.txt`. Every new file starts the schedule once. How the application receives the file is described under [Start when a file arrives](platform.md#start-when-a-file-arrives).

- A file counts as complete when its size and time have not changed for the chosen number of seconds and no program has it open for writing. On Linux and on some network folders an open file cannot be noticed, so choose a longer time there, or let the sender rename the file at the end. Names ending in `.tmp`, `.part`, `.partial`, `.filepart` and `.crdownload` are ignored.
- Files that are already there when you save are left alone, unless you tick the option. The same applies after changing the folder or names and after switching on again.
- Runner does not move or delete files. It remembers them by name, size and time: the same name with new contents starts again.
- Several files start one after the other, oldest first. If the schedule allows overlapping runs, they start together.
- Only the folder itself is watched, not its subfolders, and it may hold at most 10,000 matching files.
- With several servers, one of them watches. All of them must reach the folder under the same path, so use a network folder there. If the folder cannot be read, the reason is shown in the list.

`Operations__FileFolders__0` limits the folders that can be chosen; without it, the limit for programs (`Operations__ApplicationFolders__0`) applies.

### Several files in one run

**Start** decides how many runs the files cause:

| Choice | What happens |
|---|---|
| Once for every file | One run per file, as described above |
| Once for all files, when no more arrive | One run for all new files, as soon as none of them has changed for the waiting time. Choose that time longer than the pause between two files of one delivery. |
| When all of these files are there | Write one name per file, for example `orders-*.csv;prices.csv`. The run starts when there is a new file for each name. If one is missing, nothing starts and the others wait. |

The parameter **Arrived files: all names** hands over `a.csv;b.csv`, **all full paths** the same with the folder. **Arrived file** is the first one. One parameter holds about 4,000 characters; a longer list becomes several runs, and so do more than 1,000 files.

## Check before the start

**Set up applications → Edit → Before the start** lists what a program needs. When something is missing, the program is not started at all, so it cannot stop halfway, and the job log says what it was.

![What to check before the start](images/application-before.png)

| Check | Error |
| --- | --- |
| Free disk space, on the disks of the program, its working folder and the folders below | `start_disk_full` |
| Folders that exist and that Runner's account can read | `start_folder_missing` |
| Databases that answer, chosen from the stored connections | `start_database_unreachable` |

A folder or database that does not answer is asked three times within a few seconds. After that the attempt has failed, and the attempts of the job apply as usual. The free space of a network folder is not checked on Windows.

## Check a result, and return to a version that worked

Both are part of an application: **Set up applications → Edit**.

### Ask the database whether the work was done

![Check of a result](images/application-check.png)

Some programs report success although nothing arrived. Under **When a run counts as failed**, choose a database connection and write a query:

```sql
SELECT COUNT(*) FROM Sales WHERE LoadedAt >= @started
```

- It runs after every run that ended well. No row, an empty value, `0` or `false` makes the run fail with `result_check_failed`, so that retries, alerts and follow-ups treat it like any other failure.
- `@started` is the start of the run in UTC. A parameter of the run is available under its name with `_` for other characters: `Report:Day` is `@Report_Day`. The values are passed as parameters, never put into the text, and arrive as text.
- A database that cannot be reached is asked three times. After that the run fails with `result_check_not_possible`; the program has done its work then, so look before you start it again.
- Runner does not check what the query does. Use a login that may only read.

### Keep the last working version

![Run again with the last working version](images/previous-version.png)

With **Keep the last working version**, Runner copies the program's folder after a successful run, and notices by its files when a new version has been installed. It keeps the two last versions that worked.

- **Yes · a failed run gets a button**: the details of a failed job offer **Run again with the last working version**. Operators can use it.
- **Yes · and use it at once**: if a version that has never worked fails, Runner starts the last working one for the same run. The run then succeeds and raises the alert `ran_previous_version`, because the new version still needs a repair. A version that worked before is not replaced: its problem lies elsewhere. A run that was stopped by its time limit is not repeated either.

The program is started a second time then, so choose this only if repeating a run that broke off does no harm. The installed files are never changed. The whole folder is copied with its settings files; folders above 512 MB or 20,000 files are not kept, and the job log says so. Files elsewhere, and changes that the new version made to a database, are not undone.

The copies are in `data/versions` below Runner's working folder (`Operations__VersionsFolder`) and can be read by Runner's account only. Each server keeps its own, unless they share that folder.

### Try a new version first

![A new version beside the installed one](images/application-trial.png)

Put the new version into another folder and choose it under **Try a new version first**. After every successful run Runner starts it with the same parameters and compares both.

![What the new version did differently](images/application-compare.png)

**Compare** in the list of applications shows the last 20 comparisons: exit code, output, number of SQL commands, HTTP requests, warnings and log lines, and a clearly different duration. Times, durations and GUIDs in the output are not compared, and only the first 8,192 characters are. Counts are known only when Runner collects the log messages of both.

- **The new version really does its work.** Give it a connection to a test database and another output folder as its own values.
- It runs as a job of its own after the real run, never delays it and cannot make it fail. Whatever it does wrong is shown as a difference and raises no alert.
- **Use the new version from now on** replaces the installed one and ends the comparison. The values that were only for the trial are dropped.

## Notice when Runner itself stops

Runner cannot report that it is down. Use a monitoring service that expects regular calls ("heartbeat" or "dead man's switch", for example healthchecks.io, Uptime Kuma or Better Stack), paste the address it gives you, and set the same interval there. Runner calls it only while a server is working and can reach the database, so the calls also stop when the database is gone. One server of a cluster calls; if it fails, another takes over.

## Holidays and days off

![Holiday calendar](images/setup-calendar.png)

A calendar has free weekdays and single days. Enter the days, or read them from an `.ics` file. The file is read in the browser; events with a time are left out, and repeating events are added only once. Choose the calendar in a schedule and it does not run on those days. After a change the next runs are planned again.
