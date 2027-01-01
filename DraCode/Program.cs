using Birko.AI.Agents;
using DraCode.Cli;
using Spectre.Console;
using System.Text.Json;

// Prefer local debug settings if present, allow explicit override via APPSETTINGS_PATH
var explicitPath = Environment.GetEnvironmentVariable("APPSETTINGS_PATH");
var localPath = Path.Combine(AppContext.BaseDirectory, "appsettings.local.json");
var defaultPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
var jsonPath = !string.IsNullOrWhiteSpace(explicitPath)
    ? explicitPath
    : (File.Exists(localPath) ? localPath : defaultPath);
using var doc = JsonDocument.Parse(File.Exists(jsonPath) ? File.ReadAllText(jsonPath) : "{}");

// Prompts need a person at a terminal: a script's or CI's redirected input or output has none
var canAsk = !Console.IsInputRedirected && !Console.IsOutputRedirected && AnsiConsole.Profile.Capabilities.Interactive;

return await new CliApp(AnsiConsole.Console, canAsk, Environment.GetEnvironmentVariable,
    (type, options, settings) => AgentRegistration.Create(type, options, settings)).RunAsync(doc.RootElement, args);
