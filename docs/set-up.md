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

## Notice when Runner itself stops

Runner cannot report that it is down. Use a monitoring service that expects regular calls ("heartbeat" or "dead man's switch", for example healthchecks.io, Uptime Kuma or Better Stack), paste the address it gives you, and set the same interval there. Runner calls it only while a server is working and can reach the database, so the calls also stop when the database is gone. One server of a cluster calls; if it fails, another takes over.

## Holidays and days off

![Holiday calendar](images/setup-calendar.png)

A calendar has free weekdays and single days. Enter the days, or read them from an `.ics` file. The file is read in the browser; events with a time are left out, and repeating events are added only once. Choose the calendar in a schedule and it does not run on those days. After a change the next runs are planned again.
