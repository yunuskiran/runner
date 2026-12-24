using System.Text.Json;

// An older application that reads its file itself, without IConfiguration. Under "How the application receives them", choose its appsettings.json instead of "Directly":
// Runner then starts a temporary copy in which the file is edited. The installed file never changes.
using var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "appsettings.json")));
Console.WriteLine("Report for " + settings.RootElement.GetProperty("Report").GetProperty("Day").GetString());
