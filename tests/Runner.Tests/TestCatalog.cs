using Microsoft.Extensions.Options;
using Runner.Engine;
using Runner.Flows;
namespace Runner.Tests;

internal static class TestCatalog
{
    /// <summary>Only configured connections; nothing is read from a database.</summary>
    public static ConnectionCatalog Of(FlowOptions? connectors = null, OperationOptions? operations = null) => new(Options.Create(operations ?? new OperationOptions()), Options.Create<ConnectorOptions>(connectors ?? new FlowOptions()));
}
