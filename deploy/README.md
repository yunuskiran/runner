# Installing and updating on Windows servers

`setup.ps1` installs Runner, updates it and stops it without interrupting jobs. It works with Windows PowerShell 5.1 and PowerShell 7 and needs the ASP.NET Core 11 runtime on the server.

Runner is started by a **scheduled task** with the computer, not as a Windows service. That is the only task you need: your programs are started by Runner.

## First installation

1. On a computer with the .NET SDK, create the package (or take it from the pipeline below):

   ```powershell
   ./deploy/package.ps1 -Version 1.0.0
   ```

2. Copy `artifacts/deploy/runner-1.0.0.zip` to the server, unpack it into a temporary folder and start PowerShell there **as administrator**:

   ```powershell
   ./setup.ps1 Install
   ```

It asks for the address, the database and the longest time a job may run. Nothing has to be written into a file. At the end it shows the address and where the operator key is.

The programs that Runner starts run as Runner's account, by default `NETWORK SERVICE`. If they need access to shares or databases, choose an account that has it: `-Credential (Get-Credential)`, or a managed account with `-Account 'DOMAIN\runner$'`. The account needs the right **Log on as a batch job**.

For more servers with the same SQL Server or PostgreSQL database, install the first one, then the others with the same operator key and a shared folder for the sign-in keys; the setup asks for both.

## Commands

After the installation, `setup.ps1` is in `C:\Runner`.

| Command | What it does |
|---|---|
| `setup.ps1 Status` | Version, state and running jobs |
| `setup.ps1 Stop` | Takes no new jobs, waits for the running ones, then stops |
| `setup.ps1 Start` | Starts and waits until Runner is ready |
| `setup.ps1 Update -Package runner-1.1.0.zip` | Stops as above, copies a SQLite database, updates the tables and starts. If the new version does not start, the earlier one runs again |
| `setup.ps1 Rollback` | Back to the version before the last update |
| `setup.ps1 Configure` | Asks for the settings again, or changes some: `-Set 'Scripting__Enabled=true'` |
| `setup.ps1 UpdateApplication -Name DailyReport -Package DailyReport.zip -Folder C:\Apps\DailyReport` | Replaces your own program once it is not running. `-Keep appsettings.Production.json` keeps files of the server |
| `setup.ps1 Uninstall` | Removes the task; data stays |

**When jobs are running:** the commands wait up to `-DrainMinutes` (30). If a job needs longer, nothing is stopped, the server takes jobs again and the command fails. `-Force` cancels the jobs instead; a cancelled job runs again only if it has attempts left.

`UpdateApplication` also makes the server take no new jobs for that time, but it waits only for this one application. It looks at Runner's jobs and at the processes of the folder, so a program that somebody started by hand is noticed too. The earlier files stay in `<folder>.previous`.

## Files

| In `C:\Runner` | |
|---|---|
| `settings.json` | All settings as environment variables, with the operator key and the database password. Readable only for administrators and Runner's account |
| `releases`, `current.txt` | One folder for each version, and the one that runs |
| `data` | SQLite database, sign-in keys, installed plugin packages |
| `backup` | Copy of the SQLite database before each update. A database server needs its own backup |
| `logs` | Output of Runner, 30 days |

The setup consists of small modules in `modules`: `Settings` (questions and settings), `Releases` (versions and database), `Host` (task and processes), `Api` (jobs and controlled stop), `Applications` and `Common`.

## Azure DevOps

[azure-devops/azure-pipelines.yml](azure-devops/azure-pipelines.yml) builds, tests, creates the package and updates all servers:

1. **Stop**: every server waits for its own jobs and stops.
2. **Update**: one server after the other. The database is updated while no other version uses it.
3. **Recover**: if something failed, servers that are stopped are started again.

Setting it up:

1. Install Runner on every server once, as described above.
2. **Pipelines → Environments → New environment**, name `runner-production`, resource **Virtual machines**. Run the script shown there on each server, as an account that is administrator.
3. In the environment, **Approvals and checks → Approvals**: choose who releases an update. Back up the database server before approving.
4. **Pipelines → New pipeline**, and choose the file `deploy/azure-devops/azure-pipelines.yml`.

The pipeline holds no passwords or keys. They stay in `settings.json` on the servers.

[azure-devops/application-pipeline.yml](azure-devops/application-pipeline.yml) is an example for your own applications.
