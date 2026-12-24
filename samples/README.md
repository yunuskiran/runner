# Samples

Start Runner (`bash scripts/dev.sh`, or `setup.ps1`), then register the samples with one command. Nothing is started by it, and schedules are created paused:

```powershell
$env:RUNNER_API_KEY = '<operator key>'
./samples/load.ps1 -Url http://localhost:5080
```

| Sample | Shows | Try it |
|---|---|---|
| [applications/DailyReport](applications/DailyReport) | An ordinary .NET console application with `ILogger` and `appsettings.json`, without any reference to Runner | [Below](#an-existing-application) |
| [applications/FileOnlyReport](applications/FileOnlyReport) | An older application that reads its settings file itself | Same steps; under **How the application receives them** choose `appsettings.json` instead of "Directly" |
| [task-scheduler/tasks.xml](task-scheduler/tasks.xml) | An export from Windows Task Scheduler with three tasks; one of them is a shell command and is refused | **Ready to run → Set up applications → Import from Windows Task Scheduler** |
| [plugins/CustomerImport](plugins/CustomerImport) | A plugin that reports how many rows it imported | [Below](#a-plugin) |
| [Plugin.FromNuGet](Plugin.FromNuGet) | A plugin outside this repository: SDK package, sequential mode, DbQueue | `bash scripts/pack-plugin-sdk.sh`, then publish and upload it |
| [flows/sample.purchase-approval](flows/sample.purchase-approval.json) | Waiting for an approval without holding a worker | **Flows**, input `{"amount": 5000}`, then approve it under **Job activity** |
| [flows/sample.batch-with-errors](flows/sample.batch-with-errors.json) | Loop, error handling per item, variables, output | Input `{"orders":[{"id":1,"total":5},{"id":2,"total":0}]}` |
| [flows/sample.order-messages](flows/sample.order-messages.json) | Reading a queue and parking bad messages | Send `{"id":1,"lines":0}` to `sample-orders` under **Queues**, then run the flow |
| [functions/sample.order-total](functions/sample.order-total.csx) | A C# function; needs `Scripting__Enabled=true` | Arguments `{"quantity": 6, "price": 12.5}` |
| [workflows/sample.nightly](workflows/sample.nightly.json) | Jobs that wait for each other | `POST /api/workflows` with the file as body |
| [schedules](schedules) | Working days with a time zone and missed-run alert; an interval | **Schedules → Resume** |
| [webhooks/send.ps1](webhooks/send.ps1) | Starting a flow with a signed request | See the comment in the script |
| [flows/needs-connections](flows/needs-connections), [integrations](integrations) | Endpoint → database → mail, and an incremental copy between databases | Configure the connections `shop`, `smtp`, `erp` and `reporting`, then `load.ps1 -WithConnections` |

## An existing application

```bash
dotnet publish samples/applications/DailyReport -c Release -o artifacts/samples/DailyReport
```

1. **Ready to run → Set up applications → Add an application**, and choose `DailyReport` in that folder.
2. Tick `Report:Day` and `Report:Customers`, keep **Collect its log messages and trace** ticked, and save.
3. Fill in `Report:Day` and start it. The messages of its `ILogger` appear in the job log with their level.

To see **Warn about unusual runs**: create a schedule for it, let 10 runs succeed (**Run now**), then change `Report:Customers` to `0` in the schedule and run it once more. The run succeeds, and an alert says that it wrote far fewer log lines than usual.

## A plugin

```bash
dotnet publish samples/plugins/CustomerImport -c Release -o artifacts/samples/CustomerImport
```

Upload the folder under **Plugin packages** with the entry DLL `CustomerImport.dll`, activate the version, and queue a job with `{"rows": 1200}`. On a schedule with the warning ticked, the number of rows is compared with earlier runs.
