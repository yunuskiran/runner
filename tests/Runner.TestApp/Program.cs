// Stands in for a scheduled console application that knows nothing about Runner.
using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

switch (args.FirstOrDefault())
{
    case "host": // Host.CreateApplicationBuilder, without passing the command line on
    {
        var builder = Host.CreateApplicationBuilder();
        var early = builder.Configuration["Report:Day"];
        using var host = builder.Build();
        var log = host.Services.GetRequiredService<ILogger<Program>>();
        log.LogInformation("early={Early} day={Day}", early, host.Services.GetRequiredService<IConfiguration>()["Report:Day"]);
        log.LogDebug("hidden by the application's own filter");
        try { throw new InvalidOperationException("boom"); } catch (Exception e) { log.LogError(e, "caught"); }
        Console.WriteLine("plain line");
        return 0;
    }
    case "slow-host":
    {
        using var host = Host.CreateDefaultBuilder().Build(); var log = host.Services.GetRequiredService<ILogger<Program>>();
        log.LogInformation("started day={Day}", host.Services.GetRequiredService<IConfiguration>()["Report:Day"]);
        await Task.Delay(TimeSpan.FromSeconds(8)); log.LogWarning("finished"); return 0;
    }
    case "bare": // A host whose author never thought about logging
    {
        using var host = new HostBuilder().Build();
        host.Services.GetRequiredService<ILogger<Program>>().LogInformation("written without any logging setup"); return 0;
    }
    case "plain": // Neither a host nor a logger
        Console.WriteLine("started"); Console.Error.WriteLine("file is missing"); return 0;
    case "factory": // Replaces the logger factory, as Serilog's UseSerilog does; providers are then ignored
    {
        using var host = Host.CreateDefaultBuilder().ConfigureServices(s => s.AddSingleton<ILoggerFactory>(_ => new OwnLoggerFactory(args[1]))).Build();
        var log = host.Services.GetRequiredService<ILogger<Program>>();
        log.LogWarning("through the own factory"); log.LogDebug("below the own level");
        try { throw new InvalidOperationException("boom"); } catch (Exception e) { log.LogError(e, "failed"); }
        Console.WriteLine("plain line"); return 0;
    }
    case "strict": // Classic host builder whose configuration has no environment variables
    {
        using var host = new HostBuilder().ConfigureAppConfiguration(c => { c.Sources.Clear(); c.AddJsonFile("appsettings.json"); })
            .ConfigureLogging(l => l.AddConsole()).Build();
        host.Services.GetRequiredService<ILogger<Program>>().LogWarning("day={Day}", host.Services.GetRequiredService<IConfiguration>()["Report:Day"]);
        return 0;
    }
    case "raw": // No host at all
        Console.WriteLine("day=" + new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json").Build()["Report:Day"]);
        Console.WriteLine("config=" + File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "legacy.config")).ReplaceLineEndings(" "));
        Console.WriteLine("folder=" + AppContext.BaseDirectory);
        return 0;
    case "trace":
    {
        using var listener = new HttpListener(); listener.Prefixes.Add(args[1]); listener.Start();
        var answer = Task.Run(async () => { var c = await listener.GetContextAsync(); c.Response.StatusCode = 204; c.Response.Close(); });
        using var http = new HttpClient(); await http.GetAsync(args[1] + "secret-path?token=secret"); await answer;
        if (args.Length > 2)
        {
            await using var connection = new Microsoft.Data.SqlClient.SqlConnection(args[2]); await connection.OpenAsync();
            await using var command = connection.CreateCommand(); command.CommandText = "SELECT 'secret-sql'"; await command.ExecuteScalarAsync();
            command.CommandText = "SELECT * FROM missing_table_secret"; try { await command.ExecuteScalarAsync(); } catch (Exception) { Console.WriteLine("query failed"); }
        }
        return 0;
    }
    case "child": // The hook must not reach programs the application starts
    {
        using var child = Process.Start(new ProcessStartInfo("/usr/bin/env") { RedirectStandardOutput = true })!;
        Console.WriteLine(child.StandardOutput.ReadToEnd()); child.WaitForExit(); return 0;
    }
    case "crash": throw new InvalidOperationException("unhandled");
    case "slow":
        Console.WriteLine("first"); Console.Out.Flush(); await Task.Delay(TimeSpan.FromSeconds(60)); return 0;
    case "chatty":
        for (var i = 0; i < 60000; i++) Console.WriteLine($"line {i} ".PadRight(40, '.')); Console.WriteLine("the very last line"); return 3;
    default: return 64;
}
