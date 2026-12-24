# Set up from the dashboard

The **Set up** screen covers what used to need environment variables or JSON files. Everything on it takes effect at once, on every server.

![Set up](images/setup.png)

| Part | Who may use it |
|---|---|
| Connections and secret values, alert recipients, outside monitor | Admin, reading included |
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

The signed webhook from `Alerts__WebhookUrl` works as before, independently of the recipients. `Alerts__DeliveryEnabled=false` stops both.

## Notice when Runner itself stops

Runner cannot report that it is down. Use a monitoring service that expects regular calls ("heartbeat" or "dead man's switch", for example healthchecks.io, Uptime Kuma or Better Stack), paste the address it gives you, and set the same interval there. Runner calls it only while a server is working and can reach the database, so the calls also stop when the database is gone. One server of a cluster calls; if it fails, another takes over.

## Holidays and days off

![Holiday calendar](images/setup-calendar.png)

A calendar has free weekdays and single days. Enter the days, or read them from an `.ics` file. The file is read in the browser; events with a time are left out, and repeating events are added only once. Choose the calendar in a schedule and it does not run on those days. After a change the next runs are planned again.
