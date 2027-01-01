using System.Text.Json;
using Birko.AI;
using Birko.AI.Agents;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.Cli;
using FluentAssertions;
using Spectre.Console;
using Spectre.Console.Rendering;
using Spectre.Console.Testing;

namespace DraCode.KoboldLair.Tests.Cli;

/// <summary>
/// The command line as a person or a script meets it (TASK-400): questions reach the person and time out, a task not done
/// is a failure and the exit code says so, keys come from the environment, settings are kept, and nothing is asked without
/// a terminal. Runs the whole program on a test console with a scripted model.
/// </summary>
public class CliAppTests
{
    private sealed class ScriptedModel(Func<int, LlmResponse> script, List<string>? heard = null) : ILlmProvider
    {
        private int _calls;
        public string Name => "scripted";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt, CancellationToken cancellationToken = default)
        {
            heard?.Add(JsonSerializer.Serialize(messages[^1].Content));
            return Task.FromResult(script(_calls++));
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>A terminal at which nobody types.</summary>
    private sealed class SilentConsole(TestConsole inner) : IAnsiConsole, IAnsiConsoleInput
    {
        public Profile Profile => inner.Profile;
        public IAnsiConsoleCursor Cursor => inner.Cursor;
        public IAnsiConsoleInput Input => this;
        public IExclusivityMode ExclusivityMode => inner.ExclusivityMode;
        public RenderPipeline Pipeline => inner.Pipeline;
        public void Clear(bool home) => inner.Clear(home);
        public void Write(IRenderable renderable) => inner.Write(renderable);
        public bool IsKeyAvailable() => false;
        public ConsoleKeyInfo? ReadKey(bool intercept) => throw new NotSupportedException();
        public bool ReadEnded { get; private set; }

        public async Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken)
        {
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { ReadEnded = true; }
            return null;
        }
    }

    private static readonly LlmResponse Done = new() { StopReason = "end_turn", Content = [new ContentBlock { Type = "text", Text = "All done." }] };

    private static LlmResponse Calls(string tool, params (string Name, object Value)[] input) => new()
    {
        StopReason = "tool_use",
        Content = [new ContentBlock { Type = "tool_use", Id = "1", Name = tool, Input = input.ToDictionary(i => i.Name, i => i.Value) }]
    };

    private const string TwoProviders = """
        "Providers": {
          "openai": { "type": "openai", "apiKey": "${OPENAI_API_KEY}", "model": "gpt-4o" },
          "claude": { "type": "claude", "apiKey": "${ANTHROPIC_API_KEY}", "baseUrl": "http://${HOST}:${PORT}/" }
        }
        """;

    private readonly TestConsole _console = new TestConsole().Width(200).Interactive().SupportsAnsi(true);
    private readonly Dictionary<string, string> _environment = new() { ["OPENAI_API_KEY"] = "sk-1" };
    private readonly List<(string Type, AgentOptions Options, Dictionary<string, string> Settings)> _created = [];
    private readonly List<string> _heard = [];

    private string Output => _console.Output;

    private Task<int> Run(Func<int, LlmResponse> script, string[] args, string agent = TwoProviders, bool canAsk = true, IAnsiConsole? console = null)
    {
        using var settings = JsonDocument.Parse("{ \"Agent\": {" + agent + "} }");
        var root = settings.RootElement.Clone();
        var app = new CliApp(console ?? _console, canAsk, name => _environment.GetValueOrDefault(name), (type, options, config) =>
        {
            _created.Add((type, options, config));
            return new CodingAgent(new ScriptedModel(script, _heard), options);
        });
        // A prompt nobody answers waits for ever on the test console: a failure, not a run that never ends
        return Task.Run(() => app.RunAsync(root, args)).WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static string[] Args(params string[] more) => ["--provider=openai", "--verbose", "--interactive", .. more];

    [Fact]
    public async Task The_agents_question_reaches_the_person_and_the_answer_the_agent()
    {
        _console.Input.PushTextWithEnter("port 8080");

        var exit = await Run(call => call == 0 ? Calls("ask_user", ("question", "Which [port]?"), ("context", "The server")) : Done, Args("--task=Start it"));

        exit.Should().Be(0);
        Output.Should().Contain("Which [port]?").And.Contain("The server").And.Contain("Received: port 8080");
        _heard[1].Should().Contain("port 8080").And.NotContain("Error");
    }

    [Fact]
    public async Task A_message_of_a_kind_the_console_does_not_know_is_shown()
    {
        using var settings = JsonDocument.Parse("{ \"Agent\": {" + TwoProviders + "} }");
        var app = new CliApp(_console, true, _ => "x", (_, options, _) =>
            new CodingAgent(new Talkative(), options));

        (await app.RunAsync(settings.RootElement, Args("--task=Go"))).Should().Be(0);

        Output.Should().Contain("[news] hello [you]");
    }

    private sealed class Talkative : ILlmProvider
    {
        public string Name => "talkative";
        public Action<string, string>? MessageCallback { get; set; }

        public Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt, CancellationToken cancellationToken = default)
        {
            MessageCallback!("news", "hello [you]");
            return Task.FromResult(Done);
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_question_nobody_answers_times_out_and_stops_reading()
    {
        var silent = new SilentConsole(_console);

        var run = Run(call => call == 0 ? Calls("ask_user", ("question", "Anyone?")) : Done, Args("--task=Go", "--prompt-timeout=1"), console: silent);

        (await run).Should().Be(0);
        _heard[1].Should().Contain("timed out after 1 seconds");
        for (var i = 0; i < 100 && !silent.ReadEnded; i++) await Task.Delay(50);
        silent.ReadEnded.Should().BeTrue("a read left waiting takes the next question's answer");
    }

    public static TheoryData<string, LlmResponse, string> Unfinished() => new()
    {
        { "a failed call", LlmResponse.Error("no route [to] host"), "no route [to] host" },
        { "no key", new LlmResponse { StopReason = "NotConfigured" }, "not configured" },
        { "a cut reply", new LlmResponse { StopReason = "max_tokens", Content = [new ContentBlock { Type = "text", Text = "So" }] }, "cut off" },
        { "iterations", Calls("list_files"), "ran out of iterations (2)" },
        { "another stop", new LlmResponse { StopReason = "content_filter", Content = [] }, "content_filter" },
    };

    [Theory]
    [MemberData(nameof(Unfinished))]
    public async Task A_task_not_completed_is_a_failure_with_its_reason(string what, LlmResponse reply, string reason)
    {
        var exit = await Run(_ => reply, Args("--task=Go", "--max-iterations=2"));

        exit.Should().Be(1, what);
        Output.Should().NotContain("completed successfully");
        Output.Split('\n').Should().Contain(line => line.Contains("Task 1 failed:") && line.Contains(reason));
        Output.Should().Contain("Tasks Completed: 0/1");
    }

    [Fact]
    public async Task The_closing_line_counts_the_tasks_completed()
    {
        // Each task has an agent of its own; the second cannot be made
        using var settings = JsonDocument.Parse("{ \"Agent\": {" + TwoProviders + "} }");
        var made = 0;
        var exit = await new CliApp(_console, true, _ => "x", (_, options, _) => ++made == 2
            ? throw new InvalidOperationException("unknown type") : new CodingAgent(new ScriptedModel(_ => Done), options))
            .RunAsync(settings.RootElement, Args("--task=one,two,three"));

        exit.Should().Be(1);
        Output.Should().Contain("Tasks Completed: 2/3").And.Contain("Task 2 failed: unknown type").And.NotContain("All Tasks Complete");
    }

    [Fact]
    public async Task Every_task_completed_is_exit_code_zero()
    {
        (await Run(_ => Done, Args("--task=one,two"))).Should().Be(0);
        Output.Should().Contain("All Tasks Complete (2/2)");
    }

    [Fact]
    public async Task Placeholders_are_read_from_the_environment()
    {
        _environment["ANTHROPIC_API_KEY"] = "sk-ant";
        _environment["HOST"] = "box";
        _environment["PORT"] = "81";
        _environment["baseUrl"] = "a variable that only shares a setting's name";

        await Run(_ => Done, ["--provider=claude", "--quiet", "--no-interactive", "--task=Go"]);

        _created.Single().Type.Should().Be("claude");
        _created.Single().Settings.Should().Contain("apiKey", "sk-ant").And.Contain("baseUrl", "http://box:81/");
    }

    [Fact]
    public async Task A_key_whose_variable_is_not_set_is_named_and_its_placeholder_never_sent()
    {
        _environment.Clear();

        await Run(_ => Done, Args("--task=Go"));

        Output.Should().Contain("OPENAI_API_KEY is not set, so openai has no apiKey.");
        _created.Single().Settings.Should().NotContainKey("apiKey").And.Contain("model", "gpt-4o");
    }

    [Theory]
    [InlineData("Claude", "claude")]
    [InlineData("OPENAI", "openai")]
    public async Task A_provider_is_found_in_any_case(string given, string type)
    {
        (await Run(_ => Done, [$"--provider={given}", "--quiet", "--no-interactive", "--task=Go"])).Should().Be(0);
        _created.Single().Type.Should().Be(type);
    }

    [Fact]
    public async Task An_unknown_provider_stops_with_the_configured_names()
    {
        (await Run(_ => Done, ["--provider=zai", "--quiet", "--no-interactive", "--task=Go"])).Should().Be(1);
        Output.Should().Contain("'zai' is not configured").And.Contain("openai, claude");
        _created.Should().BeEmpty();
    }

    [Fact]
    public async Task The_settings_verbose_and_interactive_are_kept_and_not_asked_for()
    {
        await Run(_ => Done, ["--provider=openai", "--task=Go"], "\"Verbose\": false, \"Interactive\": false, " + TwoProviders);

        Output.Should().NotContain("Enable verbose").And.NotContain("Enable interactive");
        _created.Single().Options.Verbose.Should().BeFalse();
        _created.Single().Options.Interactive.Should().BeFalse();
    }

    [Fact]
    public async Task An_argument_wins_over_the_setting()
    {
        await Run(_ => Done, Args("--task=Go"), "\"Verbose\": false, \"Interactive\": false, " + TwoProviders);

        _created.Single().Options.Verbose.Should().BeTrue();
        _created.Single().Options.Interactive.Should().BeTrue();
    }

    [Fact]
    public async Task What_nothing_gives_is_asked_for()
    {
        _console.Input.PushKey(ConsoleKey.DownArrow); // not verbose
        _console.Input.PushKey(ConsoleKey.Enter);
        _console.Input.PushKey(ConsoleKey.Enter); // interactive

        await Run(_ => Done, ["--provider=openai", "--task=Go"]);

        _created.Single().Options.Verbose.Should().BeFalse();
        _created.Single().Options.Interactive.Should().BeTrue();
    }

    [Fact]
    public async Task Without_a_terminal_nothing_is_asked()
    {
        var agent = "\"Provider\": \"claude\", \"Interactive\": true, \"DefaultPromptResponse\": \"Go on\", " + TwoProviders;

        (await Run(_ => Done, ["--task=Go"], agent, canAsk: false)).Should().Be(0);

        _created.Single().Type.Should().Be("claude", "the configured default provider");
        _created.Single().Options.Interactive.Should().BeFalse("nobody can answer");
        Output.Should().Contain("no terminal").And.NotContain("Enable");

        (await Run(_ => Done, [], agent, canAsk: false)).Should().Be(1);
        Output.Should().Contain("No task given");
    }

    [Fact]
    public async Task The_default_provider_is_marked_and_chosen_by_enter()
    {
        _console.Input.PushKey(ConsoleKey.Enter);

        await Run(_ => Done, ["--quiet", "--no-interactive", "--task=Go"], "\"Provider\": \"Claude\", " + TwoProviders);

        _created.Single().Type.Should().Be("claude");
        Output.Should().Contain("claude (default)").And.NotContain("openai (default)");
    }

    [Theory]
    [InlineData("'")]
    [InlineData("\"")]
    public async Task A_task_that_is_one_quote_character_runs(string task)
    {
        (await Run(_ => Done, Args("--task=" + task))).Should().Be(0);
        _heard.Single().Should().Contain(JsonEncodedText.Encode(task).ToString());
    }

    [Fact]
    public async Task A_quoted_file_name_is_read_as_the_task()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "Task from the file");
            await Run(_ => Done, Args($"--task='{file}'"));
            _heard.Single().Should().Contain("Task from the file");
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Heading")]
    public async Task Displayed_text_is_shown_whole_in_the_body(string? title)
    {
        (string, object)[] input = [("text", "first line\nsecond line"), .. title == null ? [] : new[] { ("title", (object)title) }];

        await Run(call => call == 0 ? Calls("display_text", input) : Done, Args("--task=Go"));

        // A line of the panel's body, not its border, which a title was drawn into
        Output.Should().MatchRegex($@"│\s+{title ?? "first line"}\s+│");
        Output.Should().Contain("second line");
    }
}
