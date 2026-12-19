using DraCode.KoboldLair.Server.Models.WebSocket;
using System.Net.WebSockets;
using Birko.Communication.WebSocket.Messaging;
using System.Text;
using System.Text.Json;

namespace DraCode.KoboldLair.Server.Services
{
    public class WyrmService
    {
        // Cached JsonSerializerOptions to avoid reflection overhead on every message
        private static readonly JsonSerializerOptions s_jsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };

        private readonly ILogger<WyrmService> _logger;
        private readonly WebSocketCommandHandler? _commandHandler;

        // submit_task (the Wyrm delegator's recommendation, no client sent it since 7cb5e3c) and the get_task(s) /
        // get_markdown commands that only read what it recorded were retired by TASK-328; ping and the web client's
        // command router remain.
        public WyrmService(ILogger<WyrmService> logger, WebSocketCommandHandler? commandHandler = null)
        {
            _logger = logger;
            _commandHandler = commandHandler;
        }

        public async Task HandleWebSocketAsync(WebSocket webSocket, int maxMessageBytes, KoboldCaller? caller = null)
        {
            try
            {
                while (webSocket.State == WebSocketState.Open)
                {
                    var received = await webSocket.ReceiveMessageAsync(maxMessageBytes);
                    if (!received.IsMessage)
                    {
                        if (received.Outcome == WebSocketReceiveOutcome.TooBig)
                            _logger.LogWarning("Wyrm WebSocket: {Reason}; connection closed", received.CloseDescription);
                        else
                            _logger.LogInformation("Wyrm WebSocket close received");
                        break;
                    }

                    var message = received.GetText();
                    _logger.LogDebug("Wyrm received message ({Count} bytes): {Message}", received.Data.Length, message);

                    await ProcessMessageAsync(webSocket, message, caller);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "WebSocket error");
                if (webSocket.State == WebSocketState.Open)
                {
                    await SendErrorAsync(webSocket, ex.Message);
                }
            }
        }

        private async Task ProcessMessageAsync(WebSocket webSocket, string message, KoboldCaller? caller)
        {
            try
            {
                var request = JsonSerializer.Deserialize<WebSocketRequest>(message, s_jsonOptions);
                if (request == null)
                {
                    await SendErrorAsync(webSocket, "Invalid request format");
                    return;
                }

                // Support both 'action' and 'command' fields
                var actionOrCommand = (request.Action ?? request.Command)?.ToLowerInvariant();

                switch (actionOrCommand)
                {
                    case "ping":
                        await SendMessageAsync(webSocket, new { type = "pong" });
                        break;


                    default:
                        // Try to handle as API command if command handler is available
                        if (_commandHandler != null && actionOrCommand != null)
                        {
                            await _commandHandler.HandleCommandAsync(webSocket, message, caller);
                        }
                        else
                        {
                            await SendErrorAsync(webSocket, $"Unknown action: {actionOrCommand}");
                        }
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing message");
                await SendErrorAsync(webSocket, ex.Message);
            }
        }

        private async Task SendMessageAsync(WebSocket webSocket, object data)
        {
            if (webSocket.State != WebSocketState.Open) return;

            var json = JsonSerializer.Serialize(data, s_jsonOptions);
            _logger.LogDebug("Wyrm sending message: {Message}", json);
            var bytes = Encoding.UTF8.GetBytes(json);
            await webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        private async Task SendErrorAsync(WebSocket webSocket, string error)
        {
            await SendMessageAsync(webSocket, new { type = "error", error });
        }
    }
}
