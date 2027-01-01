using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Tools;
using Spectre.Console;
using System.Text.Json;

namespace DraCode.Cli;

/// <summary>Creates the agent of one task: the provider's type, the options and the provider's settings.</summary>
public delegate Agent CreateAgent(string type, AgentOptions options, Dictionary<string, string> providerSettings);

/// <summary>
/// The command line from its settings to its exit code: 0 when every task was completed, 1 when one was not or the run
/// could not start.
/// </summary>
/// <param name="canAsk">
/// Whether a person is at the terminal. Without one (a script, CI) nothing is asked, and the agent runs non-interactively.
/// </param>
public sealed class CliApp(IAnsiConsole console, bool canAsk, Func<string, string?> environment, CreateAgent createAgent)
{
    public async Task<int> RunAsync(JsonElement root, IEnumerable<string> args)
    {
        var settings = CliSettings.Read(root, args);

        if (!settings.ProviderGiven && settings.Providers.Count > 1 && canAsk)
            settings.Provider = ChooseProvider(settings);
        if (settings.FindProvider(settings.Provider) is not { } provider)
            return Refuse(settings.Providers.Count == 0
                ? "No provider is configured: add one under Agent:Providers in appsettings.json."
                : $"Provider '{settings.Provider}' is not configured. Configured: {string.Join(", ", settings.Providers.Select(p => p.Name))}.");

        var verbose = settings.Verbose ?? (!canAsk || Choose("Enable verbose output?",
            "Yes - Show detailed execution info", "No - Show only results"));
        var interactive = ChooseInteractive(settings);

        var missing = new List<(string Setting, string Variable)>();
        var providerSettings = settings.ProviderSettings(provider, environment, missing);
        var type = providerSettings.GetValueOrDefault("type", "openai");

        if (canAsk)
            console.Clear();
        ShowSettings(settings, provider, type, verbose, interactive);
        foreach (var (setting, variable) in missing)
            RenderMessage("warning", $"{variable} is not set, so {provider} has no {setting}.");

        if (settings.Tasks.Count == 0)
        {
            if (!canAsk)
                return Refuse("No task given: use --task=\"...\" or Agent:Tasks in appsettings.json.");
            AskForTasks(settings.Tasks);
        }

        var tasks = settings.Tasks.Select(t => ResolveTask(t, settings.WorkingDirectory)).ToList();
        if (tasks.Count == 0)
            return 0;

        console.WriteLine();
        console.Write(new Rule($"[bold green]Starting Execution of {tasks.Count} Task{(tasks.Count > 1 ? "s" : "")}[/]") { Justification = Justify.Left });
        console.WriteLine();

        var completed = 0;
        for (var i = 0; i < tasks.Count; i++)
        {
            console.WriteLine();
            console.Write(new Rule($"[bold yellow]Task {i + 1}/{tasks.Count}[/]") { Justification = Justify.Left });
            console.WriteLine();
            var preview = tasks[i].Length > 100 ? tasks[i][..100] + "..." : tasks[i];
            console.MarkupLine($"[dim]📝 {Markup.Escape(preview)}[/]");
            console.WriteLine();

            var options = new AgentOptions
            {
                WorkingDirectory = settings.WorkingDirectory,
                Interactive = interactive,
                MaxIterations = settings.MaxIterations,
                Verbose = verbose,
                PromptTimeout = settings.PromptTimeout,
                DefaultPromptResponse = settings.DefaultPromptResponse,
                ModelDepth = settings.ModelDepth
            };
            if (await RunTaskAsync(tasks[i], type, options, providerSettings) is { } problem)
                console.MarkupLine($"[red]✗ Task {i + 1} failed: {Markup.Escape(problem)}[/]");
            else
            {
                completed++;
                console.MarkupLine($"[green]✓ Task {i + 1} completed successfully[/]");
            }
        }

        console.WriteLine();
        console.Write(new Rule(completed == tasks.Count
            ? $"[bold green]All Tasks Complete ({completed}/{tasks.Count})[/]"
            : $"[bold red]Tasks Completed: {completed}/{tasks.Count}[/]") { Justification = Justify.Left });
        return completed == tasks.Count ? 0 : 1;
    }

    /// <summary>Runs one task on an agent of its own. Returns why it was not completed, or null when it was.</summary>
    private async Task<string?> RunTaskAsync(string task, string type, AgentOptions options, Dictionary<string, string> providerSettings)
    {
        try
        {
            var agent = createAgent(type, options, providerSettings);
            agent.SetMessageCallback(RenderMessage);
            if (options.Interactive && agent.Tools.OfType<AskUserTool>().FirstOrDefault() is { } askUser)
                askUser.PromptCallback = (question, context) => AskAsync(question, context, options.PromptTimeout);

            var result = await agent.RunWithOutcomeAsync(task);
            return result.Outcome switch
            {
                AgentRunOutcome.Completed => null,
                AgentRunOutcome.LlmFailed => result.Detail ?? "the model call failed",
                AgentRunOutcome.NotConfigured => result.Detail ?? "the provider is not configured; check its API key",
                AgentRunOutcome.MaxIterationsReached => $"it ran out of iterations ({options.MaxIterations}); allow more with --max-iterations",
                AgentRunOutcome.Truncated => "the model's output was cut off by its token limit",
                AgentRunOutcome.MissingToolCall => "the model stopped for a tool call but sent none",
                _ => result.Detail ?? $"it stopped unexpectedly ({result.StopReason ?? "no reason given"})"
            };
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// Asks the person the agent's question. The read ends at the timeout: one left waiting would take the answer to the
    /// next question.
    /// </summary>
    private async Task<string> AskAsync(string question, string context, int timeoutSeconds)
    {
        var panelContent = new Markup($"[bold cyan]❓ Question:[/] [white]{Markup.Escape(question)}[/]");
        
        if (!string.IsNullOrWhiteSpace(context))
        {
            panelContent = new Markup(
                $"[dim]💡 Context:[/] [grey]{Markup.Escape(context)}[/]\n\n" +
                $"[bold cyan]❓ Question:[/] [white]{Markup.Escape(question)}[/]");
        }

        var panel = new Panel(panelContent)
        {
            Border = BoxBorder.Double,
            BorderStyle = new Style(Color.Cyan1),
            Header = new PanelHeader("[bold yellow]🤔 Agent Needs Your Input[/]", Justify.Center),
            Padding = new Padding(2, 1)
        };

        console.Write(panel);
        console.WriteLine();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        string answer;
        try
        {
            answer = await new TextPrompt<string>("[bold green]Your answer:[/]").ShowAsync(console, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            console.WriteLine();
            return $"Error: Prompt timed out after {timeoutSeconds} seconds.";
        }

        if (string.IsNullOrWhiteSpace(answer))
            return "User provided no response (empty input)";
        console.MarkupLine($"[dim]✓ Received:[/] [white]{Markup.Escape(answer)}[/]");
        console.WriteLine();
        return answer;
    }

    private string ChooseProvider(CliSettings settings)
    {
        var standard = settings.FindProvider(settings.Provider);
        console.Clear();
        // The list opens on its first choice, so the default one is put there
        var chosen = console.Prompt(new SelectionPrompt<string>()
            .Title("[bold cyan]Select an AI Provider:[/]")
            .PageSize(10)
            .MoreChoicesText("[grey](Move up and down to reveal more providers)[/]")
            .HighlightStyle(new Style(Color.Cyan1))
            .UseConverter(name => $"{Icon(name)} {Markup.Escape(name)}{(name == standard ? " [dim](default)[/]" : "")}")
            .AddChoices(settings.Providers.Select(p => p.Name).OrderByDescending(name => name == standard)));
        console.WriteLine();
        return chosen;

        static string Icon(string name) => name.ToLowerInvariant() switch
        {
            "openai" => "🤖",
            "claude" or "anthropic" => "🧠",
            "gemini" or "google" => "✨",
            "githubcopilot" => "🐙",
            "azureopenai" => "☁️",
            "ollama" => "🦙",
            _ => "🔧"
        };
    }

    private bool ChooseInteractive(CliSettings settings)
    {
        if (!canAsk)
        {
            if (settings.Interactive == true)
                RenderMessage("warning", "There is no terminal to ask on, so the agent runs non-interactively.");
            return false;
        }
        if (settings.Interactive is { } given)
            return given;

        var interactive = Choose("Enable interactive mode?", "Yes - Agent can prompt for user input",
            "No - Non-interactive mode (auto-respond to prompts)");
        if (!interactive && string.IsNullOrEmpty(settings.DefaultPromptResponse)
            && console.Confirm("[yellow]Set a default response for prompts?[/]", false))
            settings.DefaultPromptResponse = console.Prompt(
                new TextPrompt<string>("[green]Default response:[/]").DefaultValue("I don't have that information"));
        return interactive;
    }

    private bool Choose(string question, string yes, string no)
    {
        var choice = console.Prompt(new SelectionPrompt<string>()
            .Title($"[bold cyan]{question}[/]")
            .AddChoices(yes, no)
            .HighlightStyle(new Style(Color.Cyan1)));
        console.WriteLine();
        return choice == yes;
    }

    private void AskForTasks(List<string> tasks)
    {
        console.MarkupLine("[bold cyan]Enter tasks (one per line, empty line to finish):[/]");
        while (true)
        {
            var task = console.Prompt(new TextPrompt<string>($"[green]Task {tasks.Count + 1}:[/]").AllowEmpty());
            if (string.IsNullOrWhiteSpace(task)) break;
            tasks.Add(task);
        }
    }

    /// <summary>A task as the agent gets it: the text of the file it names, else the task itself.</summary>
    private string ResolveTask(string task, string workingDirectory)
    {
        var candidate = task.Trim();
        if (candidate.Length >= 2 && (candidate[0] is '"' or '\'') && candidate[^1] == candidate[0])
            candidate = candidate[1..^1];

        var inWorkingDirectory = Path.Combine(workingDirectory, candidate);
        var file = File.Exists(candidate) ? candidate : File.Exists(inWorkingDirectory) ? inWorkingDirectory : null;
        if (file == null)
            return task;
        try
        {
            var content = File.ReadAllText(file);
            console.MarkupLine($"[dim]📄 Loaded task from file: {Markup.Escape(file)}[/]");
            return content;
        }
        catch (Exception ex)
        {
            RenderMessage("error", $"Failed to read task file '{file}': {ex.Message}");
            return task;
        }
    }

    private int Refuse(string problem)
    {
        RenderMessage("error", problem);
        return 1;
    }

    private void ShowSettings(CliSettings settings, string provider, string type, bool verbose, bool interactive)
    {
        var banner = new FigletText("DraCode")
            .Centered()
            .Color(Color.Cyan1);
        console.Write(banner);

        var infoTable = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Grey)
            .AddColumn(new TableColumn("[bold cyan]Setting[/]").Centered())
            .AddColumn(new TableColumn("[bold white]Value[/]").LeftAligned());

        infoTable.AddRow("[cyan]Provider[/]", $"[yellow]{Markup.Escape(provider)}[/]");
        infoTable.AddRow("[cyan]Type[/]", $"[yellow]{Markup.Escape(type)}[/]");
        infoTable.AddRow("[cyan]Working Directory[/]", $"[dim]{Markup.Escape(settings.WorkingDirectory)}[/]");
        infoTable.AddRow("[cyan]Interactive Mode[/]", interactive ? "[green]Yes[/]" : "[red]No[/]");
        infoTable.AddRow("[cyan]Verbose[/]", verbose ? "[green]Yes[/]" : "[red]No[/]");
        infoTable.AddRow("[cyan]Max Iterations[/]", $"[yellow]{settings.MaxIterations}[/]");
        infoTable.AddRow("[cyan]Model Depth[/]", $"[yellow]{settings.ModelDepth}[/] [dim]({GetDepthLabel(settings.ModelDepth)})[/]");
        if (!interactive && !string.IsNullOrEmpty(settings.DefaultPromptResponse))
        {
            infoTable.AddRow("[cyan]Default Response[/]", $"[dim]{Markup.Escape(settings.DefaultPromptResponse)}[/]");
        }

        console.Write(infoTable);
        console.WriteLine();

        static string GetDepthLabel(int depth) => depth switch
        {
            <= 3 => "Quick",
            >= 7 => "Deep",
            _ => "Balanced"
        };
    }

    private void RenderMessage(string messageType, string content)
    {
        switch (messageType)
        {
            case "info":
                if (content.StartsWith("ITERATION"))
                {
                    console.Write(new Rule($"[bold cyan]{Markup.Escape(content)}[/]")
                    {
                        Justification = Justify.Left
                    });
                }
                else if (content.StartsWith("Stop reason:"))
                {
                    var stopReason = content.Replace("Stop reason:", "").Trim();
                    var stopReasonColor = stopReason switch
                    {
                        "tool_use" => "yellow",
                        "end_turn" => "green",
                        "error" => "red",
                        _ => "grey"
                    };
                    console.MarkupLine($"[dim]Stop reason:[/] [{stopReasonColor}]{Markup.Escape(stopReason)}[/]");
                }
                else
                {
                    console.MarkupLine($"[dim]{Markup.Escape(content)}[/]");
                }
                break;

            case "tool_call":
                var toolPanel = new Panel(new Markup($"[white]{Markup.Escape(content)}[/]"))
                {
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Yellow),
                    Header = new PanelHeader("🔧 [yellow]Tool Call[/]", Justify.Left)
                };
                console.Write(toolPanel);
                break;

            case "tool_result":
                var isError = content.Contains("Error:", StringComparison.OrdinalIgnoreCase);
                var resultPanel = new Panel(new Markup($"[{(isError ? "red" : "green")}]{Markup.Escape(content)}[/]"))
                {
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(isError ? Color.Red : Color.Green),
                    Header = new PanelHeader("📋 [white]Result[/]", Justify.Left)
                };
                console.Write(resultPanel);
                break;

            case "assistant":
                var assistantPanel = new Panel(new Markup($"[white]{Markup.Escape(content)}[/]"))
                {
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Cyan1),
                    Header = new PanelHeader("💬 [cyan]Assistant[/]", Justify.Left)
                };
                console.Write(assistantPanel);
                break;

            case "assistant_final":
                var finalPanel = new Panel(new Markup($"[white]{Markup.Escape(content)}[/]"))
                {
                    Border = BoxBorder.Double,
                    BorderStyle = new Style(Color.Green),
                    Header = new PanelHeader("💬 [green]Assistant[/]", Justify.Left)
                };
                console.Write(finalPanel);
                break;

            case "display":
                // The message does not tell a title from a first line, so neither is made a header
                var displayPanel = new Panel(new Markup($"[white]{Markup.Escape(content)}[/]"))
                {
                    Border = BoxBorder.Rounded,
                    BorderStyle = new Style(Color.Blue),
                    Padding = new Padding(2, 1)
                };
                console.Write(displayPanel);
                console.WriteLine();
                break;

            case "warning":
                console.MarkupLine($"[yellow]⚠️  {Markup.Escape(content)}[/]");
                break;

            case "error":
                console.MarkupLine($"[red]❌ {Markup.Escape(content)}[/]");
                break;

            case "prompt":
                // AskAsync draws the question
                break;

            default:
                console.MarkupLine($"[dim][[{Markup.Escape(messageType)}]] {Markup.Escape(content)}[/]");
                break;
        }
    }
}
