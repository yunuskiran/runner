using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using var host = Host.CreateDefaultBuilder(args).ConfigureServices(s => s.AddTransient<ReportService>()).Build();
try
{
    await host.Services.GetRequiredService<ReportService>().RunAsync();
    return 0;
}
catch (Exception e)
{
    host.Services.GetRequiredService<ILogger<ReportService>>().LogError(e, "The report failed");
    return 1; // Tells Runner that the run failed.
}

/// <summary>Started by Runner, the settings come from the job and the log messages go to the job's log. Started by hand, it behaves as always.</summary>
internal sealed class ReportService(IConfiguration configuration, ILogger<ReportService> log)
{
    public async Task RunAsync()
    {
        var day = DateOnly.TryParse(configuration["Report:Day"], CultureInfo.InvariantCulture, out var chosen) ? chosen : DateOnly.FromDateTime(DateTime.Today.AddDays(-1));
        var customers = configuration.GetValue("Report:Customers", 40);
        log.LogInformation("Report for {Day}", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        for (var i = 1; i <= customers; i++)
        {
            await Task.Delay(5);
            log.LogInformation("Customer {Customer} done", i);
        }
        if (configuration.GetValue<bool>("Report:Fail")) throw new InvalidOperationException("Report:Fail is set");
        // With 0 customers the run still ends with exit code 0. "Warn about unusual runs" is there to notice that.
        log.LogInformation("Finished, {Customers} customers", customers);
    }
}
