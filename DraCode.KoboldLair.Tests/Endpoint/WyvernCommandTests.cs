using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Birko.AI;
using Birko.AI.Models;
using Birko.AI.Providers;
using Birko.AI.Tools;
using DraCode.KoboldLair.Agents;
using DraCode.KoboldLair.Server.Models.Dragon;
using DraCode.KoboldLair.Server.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DraCode.KoboldLair.Tests.Endpoint;

/// <summary>
/// The /wyvern commands on Birko's command router (TASK-137, Birko TASK-539): every reply carries the request's id (a
/// failed one used to carry none, so the client waited out its timeout); an expected error says what is wrong; an
/// unexpected one tells the client only an error reference, which the server log carries with the full exception; and
/// cancel_dragon_request reaches the queue Dragon's requests are actually in.
/// </summary>
public class WyvernCommandTests : IDisposable
{
    private readonly string _projects = Path.Combine(Path.GetTempPath(), "kl-wyvern-commands", Guid.NewGuid().ToString("N"));
    private readonly CapturingLoggerProvider _log = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_projects, recursive: true); } catch { }
    }

    private WebApplicationFactory<Program> Host() => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["KoboldLair:ProjectsPath"] = _projects,
        }));
        builder.ConfigureLogging(logging => logging.AddProvider(_log));
        builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
    });

    /// <summary>Sends one command the way the web client's ApiClient does, and returns the reply.</summary>
    private static async Task<JsonElement> CommandAsync(WebApplicationFactory<Program> host, string command, object? data = null)
    {
        var socket = new RecordingSocket();
        var message = JsonSerializer.Serialize(new { type = "command", id = "req-42", command, data });
        await host.Services.GetRequiredService<WebSocketCommandHandler>().HandleCommandAsync(socket, message);
        return socket.Sent.Should().ContainSingle().Subject;
    }

    [Fact]
    public async Task A_command_is_answered_with_its_id()
    {
        using var host = Host();

        var reply = await CommandAsync(host, "get_projects");

        reply.GetProperty("id").GetString().Should().Be("req-42");
        reply.GetProperty("type").GetString().Should().Be("response");
    }

    [Theory]
    [InlineData("no_such_command", null, "no_such_command")]
    [InlineData("get_project_config", "missing", "Project not found")]
    [InlineData("get_project_config", "none", "needs data")]
    public async Task An_expected_error_says_what_is_wrong_and_carries_the_id(string command, string? data, string expected)
    {
        using var host = Host();

        var reply = await CommandAsync(host, command, data switch { "missing" => new { projectId = "nope" }, _ => null });

        reply.GetProperty("id").GetString().Should().Be("req-42", "the client pairs the error with its request instead of timing out");
        reply.GetProperty("type").GetString().Should().Be("error");
        reply.GetProperty("error").GetString().Should().Contain(expected);
    }

    [Fact]
    public async Task An_unexpected_error_gives_the_client_only_a_reference_that_the_server_log_explains()
    {
        using var host = Host();

        // data that is not an object: reading a property from it throws inside the handler
        var reply = await CommandAsync(host, "get_project_config", data: "just a string");

        reply.GetProperty("id").GetString().Should().Be("req-42");
        var error = reply.GetProperty("error").GetString()!;
        error.Should().MatchRegex(@"^Command 'get_project_config' failed unexpectedly \(error ref [0-9A-F]{8}\); the server log has the details\.$");
        var reference = System.Text.RegularExpressions.Regex.Match(error, "ref ([0-9A-F]{8})").Groups[1].Value;
        _log.Snapshot().Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains(reference) && e.Exception != null,
            "the full exception is in the server log under the same reference");
    }

    [Fact]
    public async Task Cancel_dragon_request_drops_a_waiting_request_in_the_queue_Dragon_actually_uses()
    {
        using var host = Host();
        var queue = host.Services.GetRequiredService<DragonService>().RequestQueue;
        var provider = new HangProvider();
        var dragon = new DragonAgent(provider, new AgentOptions { Verbose = false });
        var socket = new RecordingSocket();
        await queue.EnqueueAsync(Request("s-1", "please hang", dragon, socket));
        await queue.EnqueueAsync(Request("s-1", "waiting", dragon, socket));
        var until = DateTime.UtcNow.AddSeconds(10);
        while (provider.Started == 0 && DateTime.UtcNow < until) await Task.Delay(20);

        var reply = await CommandAsync(host, "cancel_dragon_request", new { sessionId = "s-1" });

        reply.GetProperty("data").GetProperty("success").GetBoolean().Should().BeTrue("the waiting request was in this queue");
        await queue.EndSessionAsync("s-1");
    }

    private static DragonRequest Request(string sessionId, string message, DragonAgent dragon, WebSocket socket) => new()
    {
        RequestId = Guid.NewGuid().ToString(), SessionId = sessionId, Message = message, WebSocket = socket,
        CancellationTokenSource = new CancellationTokenSource(), QueuedAt = DateTime.UtcNow, Dragon = dragon,
    };

    private sealed class HangProvider : ILlmProvider
    {
        public int Started;
        public string Name => "hang";
        public Action<string, string>? MessageCallback { get; set; }

        public async Task<LlmResponse> SendMessageAsync(List<Message> messages, List<Tool> tools, string systemPrompt,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Started);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new LlmResponse();
        }

        public Task<LlmStreamingResponse> SendMessageStreamingAsync(List<Message> messages, List<Tool> tools,
            string systemPrompt, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class RecordingSocket : WebSocket
    {
        public readonly List<JsonElement> Sent = new();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken c) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken c) => throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken c)
        {
            lock (Sent) Sent.Add(JsonDocument.Parse(Encoding.UTF8.GetString(buffer)).RootElement.Clone());
            return Task.CompletedTask;
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public readonly List<LogEntry> Entries = new();
        public ILogger CreateLogger(string categoryName) => new Logger(this);

        /// <summary>A copy taken under the lock: the host's background services log while a test reads.</summary>
        public List<LogEntry> Snapshot()
        {
            lock (Entries) return Entries.ToList();
        }
        public void Dispose() { }

        private sealed class Logger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries) owner.Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
            }
        }
    }
}
