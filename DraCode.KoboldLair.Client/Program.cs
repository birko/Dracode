using DraCode.KoboldLair.Client;

var builder = WebApplication.CreateBuilder(args);

// Add Aspire service defaults
builder.AddServiceDefaults();

var app = builder.Build();
var logger = app.Services.GetRequiredService<ILogger<Program>>();

// Bind configuration
var koboldLairConfig = builder.Configuration.GetSection("KoboldLair");
var serverUrl = koboldLairConfig.GetValue<string>("ServerUrl") ?? "ws://localhost:57087";
// Where this host's own /dragon and /wyvern proxies reach the server, when that differs from the address the browser is
// given as ServerUrl: in a container network the server is "http://server:8080" to this host and a published port to the
// browser (TASK-008). Defaults to ServerUrl.
var proxyServerUrl = koboldLairConfig.GetValue<string>("ProxyServerUrl") is { Length: > 0 } proxy ? proxy : serverUrl;
// Whether the server requires sign-in (its Authentication:Jwt:Enabled). The browser's route guard sends a signed-out
// user to #/login only when this is true; with auth off, the server's default, every screen is open (TASK-113).
var authRequired = koboldLairConfig.GetValue<bool>("AuthRequired");

logger.LogInformation("KoboldLair Client starting with server URL: {ServerUrl}", serverUrl);

// Map Aspire default endpoints
app.MapDefaultEndpoints();

// Enable WebSockets
app.UseWebSockets();

// Serve configuration endpoint for frontend. It carries no token (TASK-119): anyone who reaches this host can read it,
// so the browser gets its token through sign-in instead.
app.MapGet("/api/config", () => Results.Json(new
{
    serverUrl,
    authRequired,
    endpoints = new
    {
        wyvern = "/wyvern",
        dragon = "/dragon"
    }
}));

// The server sockets, on Birko's WebSocket proxy (TASK-140): certificate validated, the caller's own token and Dragon
// session id passed on, close status relayed.
ServerSocketProxies.Map(app, proxyServerUrl, ownPagesOnly: !authRequired);

// wwwroot/archive keeps the legacy vanilla-JS pages for reference only; they are never served (TASK-056): they still
// carry the old token-paste fields, and the TypeScript shell signs in with GitHub.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/archive"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});

// Serve static files
var staticFileOptions = new StaticFileOptions();

// Disable caching in development
if (app.Environment.IsDevelopment())
{
    staticFileOptions.OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.Append("Cache-Control", "no-cache, no-store, must-revalidate");
        ctx.Context.Response.Headers.Append("Pragma", "no-cache");
        ctx.Context.Response.Headers.Append("Expires", "0");
    };
}

app.UseStaticFiles(staticFileOptions);

// Serve index.html as default
app.MapFallbackToFile("index.html");

app.Run();
