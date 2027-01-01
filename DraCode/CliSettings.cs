using System.Text.Json;
using System.Text.RegularExpressions;

namespace DraCode.Cli;

/// <summary>
/// What one run of the command line uses: the settings file's <c>Agent</c> section, with the arguments over it.
/// <see cref="Verbose"/> and <see cref="Interactive"/> are null when neither gives a value, and only then asked for.
/// </summary>
public sealed partial class CliSettings
{
    public string Provider { get; set; } = "openai";
    public bool ProviderGiven { get; private set; }
    public bool? Verbose { get; set; }
    public bool? Interactive { get; set; }
    public int MaxIterations { get; private set; } = 10;
    public int PromptTimeout { get; private set; } = 300;
    public string? DefaultPromptResponse { get; set; }
    public int ModelDepth { get; private set; } = 5;
    public string WorkingDirectory { get; private set; } = Environment.CurrentDirectory;
    public List<string> Tasks { get; } = [];

    /// <summary>The configured providers in the file's order, each with its settings as written.</summary>
    public List<(string Name, Dictionary<string, string> Settings)> Providers { get; } = [];

    public static CliSettings Read(JsonElement root, IEnumerable<string> args)
    {
        var settings = new CliSettings();
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Agent", out var agent) && agent.ValueKind == JsonValueKind.Object)
            settings.ReadFile(agent);
        settings.ReadArguments(args);
        return settings;
    }

    private void ReadFile(JsonElement agent)
    {
        Provider = Text(agent, "Provider") ?? Provider;
        Interactive = Flag(agent, "Interactive");
        Verbose = Flag(agent, "Verbose");
        MaxIterations = Number(agent, "MaxIterations") ?? MaxIterations;
        PromptTimeout = Number(agent, "PromptTimeout") ?? PromptTimeout;
        ModelDepth = Number(agent, "ModelDepth") ?? ModelDepth;
        DefaultPromptResponse = Text(agent, "DefaultPromptResponse");
        WorkingDirectory = Text(agent, "WorkingDirectory") ?? WorkingDirectory;

        // One task, or a list of them
        if (agent.TryGetProperty("Tasks", out var tasks))
            Tasks.AddRange((tasks.ValueKind switch
            {
                JsonValueKind.Array => tasks.EnumerateArray().Select(t => t.ToString()),
                JsonValueKind.String => [tasks.GetString()!],
                _ => Enumerable.Empty<string>()
            }).Where(t => !string.IsNullOrWhiteSpace(t)));

        if (agent.TryGetProperty("Providers", out var providers) && providers.ValueKind == JsonValueKind.Object)
            foreach (var provider in providers.EnumerateObject())
            {
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (provider.Value.ValueKind == JsonValueKind.Object)
                    foreach (var value in provider.Value.EnumerateObject())
                        values[value.Name] = value.Value.ToString();
                Providers.Add((provider.Name, values));
            }
    }

    private void ReadArguments(IEnumerable<string> args)
    {
        foreach (var arg in args)
        {
            if (Value(arg, "--provider=") is { } provider)
            {
                Provider = provider;
                ProviderGiven = true;
            }
            else if (Value(arg, "--task=") is { } task)
                Tasks.AddRange(task.Contains(',')
                    ? task.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : string.IsNullOrWhiteSpace(task) ? [] : [task]);
            else if (Value(arg, "--verbose=") is { } verbose)
                Verbose = bool.Parse(verbose);
            else if (Is(arg, "--verbose"))
                Verbose = true;
            else if (Is(arg, "--no-verbose") || Is(arg, "--quiet"))
                Verbose = false;
            else if (Value(arg, "--interactive=") is { } interactive)
                Interactive = bool.Parse(interactive);
            else if (Is(arg, "--interactive"))
                Interactive = true;
            else if (Is(arg, "--no-interactive") || Is(arg, "--non-interactive"))
                Interactive = false;
            else if (Value(arg, "--max-iterations=") is { } iterations)
                MaxIterations = int.Parse(iterations);
            else if (Value(arg, "--prompt-timeout=") is { } timeout)
                PromptTimeout = int.Parse(timeout);
            else if (Value(arg, "--default-prompt-response=") is { } response)
                DefaultPromptResponse = response;
            else if (Value(arg, "--model-depth=") is { } depth)
                ModelDepth = int.Parse(depth);
        }

        static bool Is(string arg, string name) => arg.Equals(name, StringComparison.OrdinalIgnoreCase);
        static string? Value(string arg, string name) =>
            arg.StartsWith(name, StringComparison.OrdinalIgnoreCase) ? arg[name.Length..] : null;
    }

    /// <summary>
    /// The configured name <paramref name="name"/> means: exactly, else in any case; null when there is none. It must never
    /// run on another provider instead.
    /// </summary>
    public string? FindProvider(string name) =>
        Providers.Select(p => p.Name).FirstOrDefault(n => n == name)
        ?? Providers.Select(p => p.Name).FirstOrDefault(n => n.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A provider's settings with each <c>${NAME}</c> replaced by that environment variable. A setting whose variable is
    /// not set is left out and named in <paramref name="missing"/>, so the placeholder's own text is never sent as a key.
    /// </summary>
    public Dictionary<string, string> ProviderSettings(string name, Func<string, string?> environment, List<(string Setting, string Variable)> missing)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, written) in Providers.First(p => p.Name == name).Settings)
        {
            var complete = true;
            var value = Placeholder().Replace(written, match =>
            {
                var variable = match.Groups[1].Value;
                if (environment(variable) is { } set && !string.IsNullOrWhiteSpace(set))
                    return set;
                missing.Add((key, variable));
                complete = false;
                return "";
            });
            if (complete)
                settings[key] = value;
        }
        return settings;
    }

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex Placeholder();

    private static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private static int? Number(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;

    private static bool? Flag(JsonElement parent, string name) => parent.TryGetProperty(name, out var value)
        ? value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var written) => written,
            _ => null
        }
        : null;
}
