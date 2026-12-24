using Birko.VersionControl.Git;
using DraCode.KoboldLair.Discovery;
using Birko.AI.Resilience.Services;
using Birko.Communication.WebSocket.Middleware;
using Birko.Communication.OAuth;
using Birko.Communication.OAuth.Providers;
using Birko.Security;
using DraCode.KoboldLair.Server.Daemon;
using Birko.Security.AspNetCore;
using Birko.Security.Authorization;
using Birko.Security.Jwt;
using Birko.Security.OAuth.Server;
using Birko.Security.OAuth.Server.AspNetCore;
using Birko.Security.OAuth.Server.Stores;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Birko.AI;
using Birko.AI.Agents;
using Birko.EventBus;
using Birko.EventBus.Extensions;
using Birko.AI.Orchestration.Dispatch;
using Birko.MessageQueue;
using Birko.MessageQueue.InMemory;
using Birko.Data.EventSourcing.Events;
using DraCode.KoboldLair.Data;
using DraCode.KoboldLair.Data.Migrations;
using DraCode.KoboldLair.Data.Repositories;
using DraCode.KoboldLair.Data.Repositories.Sql;
using DraCode.KoboldLair.Events;
using DraCode.KoboldLair.Events.Handlers;
using DraCode.KoboldLair.Factories;
using DraCode.KoboldLair.Models.Configuration;
using DraCode.KoboldLair.Security;
using DraCode.KoboldLair.Services;
using Birko.BackgroundJobs;
using Birko.BackgroundJobs.Hosting;
using DraCode.KoboldLair.Server.Jobs;
using DraCode.KoboldLair.Server.Services;
using DraCode.KoboldLair.Server.Api;
using Scalar.AspNetCore;
using Birko.Validation;
using DraCode.KoboldLair.Models.Projects;
using DraCode.KoboldLair.Models.Tasks;
using DraCode.KoboldLair.Validation;
using DraCode.KoboldLair.Server.Auth;
using DraCode.KoboldLair.Events.Specification;
using DraCode.KoboldLair.Services.EventSourcing;
using DraCode.KoboldLair.Messages;
using DraCode.KoboldLair.MessageQueue;

// Daemon mode (TASK-047): --daemon starts a detached server and returns once it is up, --stop and --status talk to it;
// none of the three starts a server here. The detached server itself runs with DaemonCommandLine.RunFlag and must
// hold the per-user lock first (exit code 2 when another daemon has it).
var daemonVerb = DaemonCommandLine.Parse(args);
if (daemonVerb is DaemonVerb.Spawn or DaemonVerb.Stop or DaemonVerb.Status)
{
    Environment.ExitCode = await DaemonCli.RunAsync(daemonVerb, args, Console.Out);
    return;
}
DaemonPaths? daemonPaths = null;
DaemonLock? daemonLock = null;
if (daemonVerb == DaemonVerb.Run)
{
    daemonPaths = DaemonPaths.Resolve();
    daemonLock = DaemonLock.TryAcquire(daemonPaths);
    if (daemonLock == null)
    {
        Environment.ExitCode = 2;
        return;
    }
    args = args.Where(a => a != DaemonCommandLine.RunFlag).ToArray();
}

var builder = WebApplication.CreateBuilder(args);

// Load local configuration (not committed to git). It belongs to the developer's machine, so the Testing environment
// never reads it — tests must behave the same on every machine (TASK-104).
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);

if (daemonPaths != null)
    DaemonHost.Configure(builder, daemonPaths, daemonLock!);

// user-settings.json sits beside the settings: the daemon's working directory is its home, not its content root
var userSettingsPath = daemonPaths != null
    ? Path.Combine(builder.Environment.ContentRootPath, "user-settings.json")
    : "./user-settings.json";

// Add services
builder.AddServiceDefaults();

// TASK-118: the one place that resolves the JWT signing secret (token provider, bearer validation, OAuth server).
// This fallback is public, so it is only accepted in Development, or when JWT auth is off and nothing signs with it.
const string DevelopmentJwtSecret = "KoboldLair-Development-Secret-Key-Do-Not-Use-In-Production!";
static string ResolveJwtSecret(JwtAuthenticationConfiguration jwt, IHostEnvironment env)
{
    var secret = jwt.ResolveSecret();
    if (!string.IsNullOrEmpty(secret))
        return secret;
    if (jwt.Enabled && !env.IsDevelopment())
        throw new InvalidOperationException(
            "Authentication:Jwt:Enabled is true but Authentication:Jwt:Secret is empty (by default it reads the " +
            "KOBOLDLAIR_JWT_SECRET environment variable). Set a secret of at least 32 characters; the built-in " +
            $"development secret is only accepted in the Development environment, not in '{env.EnvironmentName}'.");
    return DevelopmentJwtSecret;
}

// Register Birko.Security.Jwt authentication
builder.Services.Configure<JwtAuthenticationConfiguration>(
    builder.Configuration.GetSection("Authentication:Jwt"));
// Sign-in sessions on the Birko OAuth server (TASK-108): refresh tokens persist with the OAuth stores below.
builder.Services.AddSingleton<FederatedSessions>();

// GitHub federation (TASK-033 / FEATURE-019 D1, D11, D13). Bound + registered unconditionally so
// the services are inert when disabled; the endpoints are only mapped when Enabled (see below).
builder.Services.Configure<GitHubFederationConfiguration>(
    builder.Configuration.GetSection("Authentication:GitHub"));
// The allowlist may also come as one comma-separated string, from .env (TASK-275)
builder.Services.PostConfigure<GitHubFederationConfiguration>(PublicAccess.MergeAllowedIds);
// A public URL (TASK-275): the client's origins, trusted proxies, and whether a server may run open
builder.Services.Configure<NetworkOptions>(builder.Configuration.GetSection(NetworkOptions.SectionName));
builder.Services.AddKoboldLairForwardedHeaders(builder.Configuration);
// Birko's sign-in pieces (TASK-111): states bound to the starting browser and spent once, five minutes; the code
// exchanger and the user client over one named HttpClient (GitHub refuses a request without a User-Agent).
builder.Services.AddHttpClient("github", http => http.DefaultRequestHeaders.UserAgent.ParseAdd("DraCode-KoboldLair"));
builder.Services.AddSingleton<IOAuthStateStore>(sp => new InMemoryOAuthStateStore(
    new OAuthStateStoreOptions { Lifetime = GitHubAuthEndpoints.SignInLifetime },
    sp.GetService<TimeProvider>() ?? TimeProvider.System));
builder.Services.AddTransient<IGitHubUserClient>(sp =>
    new GitHubUserClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient("github"), "DraCode-KoboldLair"));
builder.Services.AddTransient<IOAuthCodeExchanger>(sp => new OAuthCodeExchanger(
    GitHubAuthEndpoints.WebFlowSettings(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubFederationConfiguration>>().Value),
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("github")));
builder.Services.AddScoped<GitHubFederationService>();

// Daemon loopback bypass switch (TASK-032). Bound from Authentication:Daemon; off by default. Birko's middleware
// applies it (TASK-111, below).
builder.Services.Configure<DaemonAuthOptions>(
    builder.Configuration.GetSection("Authentication:Daemon"));

// Birko JWT Bearer validation services (TASK-032). Registered UNCONDITIONALLY so the authorization
// pipeline (AddAuthorization) is always available; the middleware itself is added only when
// Authentication:Jwt:Enabled (see the pipeline section), preserving auth-disabled-by-default behavior.
// Registering the services when disabled is inert — with no UseAuthentication/UseAuthorization in the
// pipeline, no route is enforced. (Gating registration on a build-time config read instead diverges
// from the runtime IOptions read under WebApplicationFactory — one decision point avoids that.)
// AddBirkoSecurity wires AddAuthentication + AddJwtBearer (reads ?token= from the query for SSE/WS) +
// AddAuthorization, plus claims-based ICurrentUser/IPermissionChecker used by PermissionEndpointFilter.
// The JWT secret/issuer/audience are reused so login- and OAuth-issued tokens validate by construction.
{
    var jwtCfgForSecurity = builder.Configuration
        .GetSection("Authentication:Jwt").Get<JwtAuthenticationConfiguration>() ?? new JwtAuthenticationConfiguration();
    var securitySecret = ResolveJwtSecret(jwtCfgForSecurity, builder.Environment);

    builder.Services.AddBirkoSecurity(options =>
    {
        options.Jwt.Secret = securitySecret;
        options.Jwt.Issuer = jwtCfgForSecurity.Issuer;
        options.Jwt.Audience = jwtCfgForSecurity.Audience;
        options.Jwt.ExpirationMinutes = jwtCfgForSecurity.ExpirationMinutes;
        options.Jwt.RefreshExpirationDays = jwtCfgForSecurity.RefreshExpirationDays;
        // Service-account tokens carry their granted scopes in the "scope" claim; interactive login
        // tokens emit the same claim (AuthEndpoints). Read permissions from it so PermissionEndpointFilter
        // enforces both. With PermissionClaim = "scope", ClaimsCurrentUser also splits on spaces (Birko TASK-520), so a
        // space-delimited multi-scope OAuth token reads as separate permissions; commas still work.
        options.Jwt.Claims.PermissionClaim = "scope";
    });
}

// AddBirkoSecurity builds its token provider and bearer key from the configuration read above, before the host is
// built — which a WebApplicationFactory's test configuration has not reached yet, so test hosts validated with the
// public development secret. The token provider and the bearer key resolve the secret from the runtime options instead,
// the source the OAuth server signs with (TASK-108), so every token is signed and checked with one secret.
builder.Services.Replace(ServiceDescriptor.Singleton<ITokenProvider>(sp =>
{
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<JwtAuthenticationConfiguration>>().Value;
    return new JwtTokenProvider(new TokenOptions
    {
        Secret = ResolveJwtSecret(config, sp.GetRequiredService<IHostEnvironment>()),
        Issuer = config.Issuer,
        Audience = config.Audience,
        ExpirationMinutes = config.ExpirationMinutes,
        RefreshExpirationDays = config.RefreshExpirationDays
    });
}));
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .PostConfigure<Microsoft.Extensions.Options.IOptions<JwtAuthenticationConfiguration>, IHostEnvironment>((bearer, jwt, env) =>
    {
        var config = jwt.Value;
        bearer.TokenValidationParameters.IssuerSigningKey =
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(ResolveJwtSecret(config, env)));
        bearer.TokenValidationParameters.ValidIssuer = config.Issuer;
        bearer.TokenValidationParameters.ValidAudience = config.Audience;
    });

// Register Birko OAuth 2.1 authorization server (TASK-030). Endpoints are mapped only when
// Authentication:OAuth:Enabled; the server + stores register unconditionally (harmless DI singletons).
// Issuer/Audience/Secret reuse the JWT config so OAuth-issued tokens validate under the JWT bearer
// middleware (TASK-032) by construction.
builder.Services.Configure<OAuthServerConfiguration>(
    builder.Configuration.GetSection("Authentication:OAuth"));
// OAuth stores — singletons, ONE shared instance each (the device-code flow creates a record in one
// request and reads/mutates it across later requests). On the configured database through its store factory (TASK-230,
// Birko TASK-1013), with the tables the SQLite stores used before (TASK-031).
var oauthDataConfig = builder.Configuration.GetSection("KoboldLair:Data").Get<DataStorageConfig>()
    ?? new DataStorageConfig();
oauthDataConfig.ProjectsPath =
    builder.Configuration.GetSection("KoboldLair").Get<KoboldLairConfiguration>()?.ProjectsPath
    ?? oauthDataConfig.ProjectsPath;
// Also every OAuth client's name, for a new key's uniqueness check (TASK-194), read from the same database
builder.Services.AddKoboldLairOAuthStores(RepositoryFactory.StoreFactoryFor(oauthDataConfig));
// Who created each service-account key (TASK-162): the OAuth client store cannot be listed. On the configured database
// (TASK-228); resolved when first used, so a test host's settings are seen.
builder.Services.AddSingleton(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    return new ServiceKeyRegistry(RepositoryFactory.StoreFactoryFor(dataConfig));
});
builder.Services.AddSingleton<OAuthServer>(sp =>
{
    var jwt = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<JwtAuthenticationConfiguration>>().Value;
    var oauth = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OAuthServerConfiguration>>().Value;
    var secret = ResolveJwtSecret(jwt, sp.GetRequiredService<IHostEnvironment>());
    var settings = new OAuthServerSettings
    {
        Issuer = jwt.Issuer,
        AccessTokenLifetimeSeconds = oauth.AccessTokenLifetimeSeconds,
        RefreshTokenLifetimeSeconds = oauth.RefreshTokenLifetimeSeconds,
        AuthorizationCodeLifetimeSeconds = oauth.AuthorizationCodeLifetimeSeconds,
        DeviceCodeLifetimeSeconds = oauth.DeviceCodeLifetimeSeconds,
        DeviceCodePollingIntervalSeconds = oauth.DeviceCodePollingIntervalSeconds,
        RotateRefreshTokens = oauth.RotateRefreshTokens,
        RequirePkceForPublicClients = oauth.RequirePkceForPublicClients
    };
    var tokenOptions = new TokenOptions
    {
        Secret = secret,
        Issuer = jwt.Issuer,
        Audience = jwt.Audience,
        ExpirationMinutes = jwt.ExpirationMinutes,
        RefreshExpirationDays = jwt.RefreshExpirationDays
    };
    var server = new OAuthServer(
        settings,
        sp.GetRequiredService<ITokenProvider>(),
        tokenOptions,
        sp.GetRequiredService<IOAuthClientStore>(),
        sp.GetRequiredService<IAuthorizationCodeStore>(),
        sp.GetRequiredService<IRefreshTokenStore>(),
        sp.GetRequiredService<IDeviceCodeStore>(),
        sp.GetRequiredService<IConsentStore>(),
        oauth.DeviceVerificationUri,
        new Birko.Time.SystemDateTimeProvider());
    // A client_credentials token names its service account (TASK-035, FEATURE-019 D14; on Birko's hook since TASK-110)
    server.Token.ShapeClientCredentialsToken = ServiceAccounts.ShapeToken;
    return server;
});

// Register Birko.Validation validators
builder.Services.AddSingleton<IValidator<Specification>, SpecificationValidator>();
builder.Services.AddSingleton<IValidator<Feature>, FeatureValidator>();
builder.Services.AddSingleton<IValidator<AgentsConfig>, ProjectConfigValidator>();

// Configure KoboldLair settings (providers, defaults, limits - all in one place)
builder.Services.Configure<KoboldLairConfiguration>(
    builder.Configuration.GetSection("KoboldLair"));

// Register provider configuration service.
// TASK-073: when a provider-config master key is configured (config or KOBOLDLAIR_MASTER_KEY env), run in
// DB-backed mode — providers + models + agent assignments in the database, API keys encrypted at rest. The
// master key is resolved through Birko's ISecretProvider (Phase 1 = config; Phase 2 = Vault, a DI swap here
// only). Without a master key, stay in legacy appsettings/user-settings/env mode (no behaviour change).
// Registered lazily (only constructed when something resolves them) and decided from IConfiguration at
// construction time — NOT from builder.Configuration pre-Build, so test hosts that inject config via
// WebApplicationFactory are honoured. In legacy mode the repo/cipher are never resolved (the service goes
// legacy and the admin endpoints aren't mapped), so these factories never run.
static string? ResolveProviderMasterKey(IConfiguration cfg) =>
    cfg["KoboldLair:ProviderConfig:MasterKey"] ?? Environment.GetEnvironmentVariable("KOBOLDLAIR_MASTER_KEY");

builder.Services.AddSingleton<SqlProviderConfigRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<SqlProviderConfigRepository>();
    var repo = new SqlProviderConfigRepository(RepositoryFactory.StoreFactoryFor(dataConfig), logger);
    repo.InitializeAsync().GetAwaiter().GetResult();
    return repo;
});

// The master keys by id (TASK-130): the current one (MasterKeyId, default k1) and PreviousMasterKeys { id: master },
// read through Birko's ISecretProvider (constructed here, not registered, so it never collides with another
// ISecretProvider; a Vault provider replaces this one line).
builder.Services.AddSingleton<ProviderKeyProtection>(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var currentId = cfg["KoboldLair:ProviderConfig:MasterKeyId"] is { Length: > 0 } id ? id : ProviderKeyProtection.DefaultKeyId;
    var masters = cfg.GetSection("KoboldLair:ProviderConfig:PreviousMasterKeys").GetChildren()
        .Where(c => !string.IsNullOrEmpty(c.Value))
        .ToDictionary(c => c.Key, c => c.Value!, StringComparer.Ordinal);
    masters[currentId] = ResolveProviderMasterKey(cfg) ?? "";
    return ProviderKeyProtection.FromMasters(currentId, masters);
});

builder.Services.AddSingleton<ProviderConfigurationService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<ProviderConfigurationService>>();
    var options = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>();
    var masterKey = ResolveProviderMasterKey(sp.GetRequiredService<IConfiguration>());
    if (string.IsNullOrWhiteSpace(masterKey))
        return new ProviderConfigurationService(logger, options, userSettingsPath); // legacy: appsettings + user-settings + env

    var svc = new ProviderConfigurationService(
        logger, options, userSettingsPath,
        sp.GetRequiredService<SqlProviderConfigRepository>(),
        sp.GetRequiredService<ProviderKeyProtection>());
    svc.InitializeAsync().GetAwaiter().GetResult();
    return svc;
});

// Canonical spec/feature persistence (TASK-043) — shared by the Dragon council tools and the
// /api/v1 resource endpoints so the two surfaces can't drift on the on-disk spec layout.
builder.Services.AddSingleton<SpecificationService>(sp =>
{
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    // Its saves (REST, definitions) are recorded as history, and the ids it loads are settled against it (TASK-226)
    return new SpecificationService(config.ProjectsPath ?? "./projects") { EventService = sp.GetService<SpecificationEventService>() };
});

// The provider circuit breaker, its state kept in the database (TASK-128): a circuit open before a restart stays open
builder.Services.AddSingleton(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("ProviderCircuitBreaker");
    return ResilienceStores.CircuitBreakerAsync(RepositoryFactory.StoreFactoryFor(dataConfig), logger).GetAwaiter().GetResult();
});

// Register rate limiter
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("ProviderRateLimiter");
    return new ProviderRateLimiter(config.RateLimiting, logger);
});

// Usage records (cost tracking) on Birko's store, in the configured database (TASK-128); the old history is dropped
builder.Services.AddSingleton<Birko.AI.Resilience.Stores.IUsageRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    return ResilienceStores.UsageAsync(RepositoryFactory.StoreFactoryFor(dataConfig)).GetAwaiter().GetResult();
});

// Budgets an admin set in Settings (TASK-163): stored in the database, written over appsettings' at startup
builder.Services.AddSingleton<SqlBudgetRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var repo = new SqlBudgetRepository(RepositoryFactory.StoreFactoryFor(dataConfig),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<SqlBudgetRepository>());
    repo.InitializeAsync().GetAwaiter().GetResult();
    return repo;
});
// Each person's workspace layouts (TASK-058), in the database
builder.Services.AddSingleton<SqlLayoutRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var repo = new SqlLayoutRepository(RepositoryFactory.StoreFactoryFor(dataConfig),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<SqlLayoutRepository>());
    repo.InitializeAsync().GetAwaiter().GetResult();
    return repo;
});
builder.Services.AddSingleton(sp => new BudgetSettingsService(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>(),
    sp.GetService<SqlBudgetRepository>(), sp.GetService<Birko.AI.Resilience.Stores.IUsageRepository>(), sp.GetService<IProjectRepository>()));

// Register cost tracking service
builder.Services.AddSingleton<CostTrackingService>(sp =>
{
    // The stored budgets go over appsettings' before the first check (TASK-163)
    sp.GetRequiredService<BudgetSettingsService>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var logger = sp.GetRequiredService<ILogger<CostTrackingService>>();
    var usageRepo = sp.GetService<Birko.AI.Resilience.Stores.IUsageRepository>();
    return new CostTrackingService(config.CostTracking, logger, usageRepo);
});

// Register git service for version control integration
// Git (TASK-132): Birko's service; its commands run through ProcessRunner, with a timeout and both pipes drained. A
// project's repository holds KoboldLair's own ever-changing files (features, task files), so a merge lets git judge
// local changes (Birko TASK-1051) and is refused only when it would overwrite one; KoboldLair commits as committer (TASK-270)
builder.Services.AddSingleton(_ => new GitService(ProjectGit.ServerOptions()));
builder.Services.AddSingleton<ProjectStatsService>(); // a project's numbers for the Stats tab (TASK-158)

// Register project management components
// The database every store uses (TASK-200); a configuration naming the removed JSON backend refuses to start (TASK-227)
builder.Services.Configure<DataStorageConfig>(
    builder.Configuration.GetSection("KoboldLair:Data"));
// The database lives under KoboldLair:ProjectsPath for every store, however early it is built (TASK-163). The factories
// below used to set it only as they ran, so a store built before them opened ./projects/ instead.
builder.Services.AddOptions<DataStorageConfig>()
    .PostConfigure<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>((data, kobold) =>
        data.ProjectsPath = kobold.Value.ProjectsPath ?? "./projects")
    .Validate(data => { data.EnsureSupported(); return true; })
    .ValidateOnStart();

// Projects, on the configured database
builder.Services.AddSingleton<IProjectRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var koboldConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    dataConfig.ProjectsPath = koboldConfig.ProjectsPath ?? "./projects";

    var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
    var repo = RepositoryFactory.CreateProjectRepositoryAsync(dataConfig, loggerFactory).GetAwaiter().GetResult();
    return repo;
});

// Users (TASK-034 / FEATURE-019), on the configured database.
// Keyed by the stable `sub`; populated lazily when a caller first creates a project.
builder.Services.AddSingleton<IUserRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var koboldConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    dataConfig.ProjectsPath = koboldConfig.ProjectsPath ?? "./projects";

    var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
    var repo = RepositoryFactory.CreateUserRepositoryAsync(dataConfig, loggerFactory).GetAwaiter().GetResult();
    return repo;
});

// Tasks, on the configured database (Drake's TaskTracker writes its copy here; TASK-153)
builder.Services.AddSingleton<ITaskRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var koboldConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    dataConfig.ProjectsPath = koboldConfig.ProjectsPath ?? "./projects";

    var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
    var repo = RepositoryFactory.CreateTaskRepositoryAsync(dataConfig, loggerFactory).GetAwaiter().GetResult();
    return repo;
});

// Kobold plans, on the configured database
builder.Services.AddSingleton<SqlPlanRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<SqlPlanRepository>();
    var repo = new SqlPlanRepository(RepositoryFactory.StoreFactoryFor(dataConfig), logger);
    repo.InitializeAsync().GetAwaiter().GetResult();
    return repo;
});

// The pending-decision store parked tasks wait on (TASK-019), in the database
builder.Services.AddSingleton<SqlPendingDecisionRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<SqlPendingDecisionRepository>();
    var repo = new SqlPendingDecisionRepository(RepositoryFactory.StoreFactoryFor(dataConfig), logger);
    repo.InitializeAsync().GetAwaiter().GetResult();
    return repo;
});

// Specification event store on the configured database (TASK-127, TASK-228): Birko's SQL event store (__Events) on a
// SQL backend, its MongoDB one on MongoDB.
builder.Services.AddSingleton<IAsyncEventStore>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    dataConfig.ProjectsPath = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value.ProjectsPath ?? "./projects";
    return RepositoryFactory.StoreFactoryFor(dataConfig).EventStore();
});

// Register SpecificationEventService for recording specification change events
builder.Services.AddSingleton<SpecificationEventService>(sp =>
{
    var eventStore = sp.GetService<IAsyncEventStore>();
    if (eventStore == null) return null!;
    var logger = sp.GetRequiredService<ILogger<SpecificationEventService>>();
    // The scan reads the same rows the event store does, to gather a specification's older history once (TASK-226)
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    return new SpecificationEventService(eventStore, logger, RepositoryFactory.StoreFactoryFor(dataConfig).SpecificationEventScan());
});

// Register plan service for implementation plan persistence
builder.Services.AddSingleton<KoboldPlanService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<KoboldPlanService>>();
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var planRepository = sp.GetService<SqlPlanRepository>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var debounceIntervalMs = config.Planning?.PlanSaveDebounceIntervalMs ?? 2500;
    return new KoboldPlanService(config.ProjectsPath ?? "./projects", logger, projectRepository, debounceIntervalMs, planRepository);
});

// Register shared planning context service for cross-agent coordination
builder.Services.AddSingleton<SharedPlanningContextService>(sp =>
{
    var planService = sp.GetRequiredService<KoboldPlanService>();
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var logger = sp.GetRequiredService<ILogger<SharedPlanningContextService>>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    return new SharedPlanningContextService(config.ProjectsPath ?? "./projects", planService, projectRepository, logger);
});

builder.Services.AddSingleton<WyvernFactory>(sp =>
{
    var providerConfigService = sp.GetRequiredService<ProviderConfigurationService>();
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var gitService = sp.GetRequiredService<GitService>();
    var wyverns = new WyvernFactory(providerConfigService, projectRepository, config, gitService: gitService,
        loggerFactory: sp.GetRequiredService<ILoggerFactory>(), taskRepository: sp.GetService<ITaskRepository>(),
        rateLimiter: sp.GetService<ProviderRateLimiter>(), costTracker: sp.GetService<CostTrackingService>());
    // The overseer reads the project's decisions (TASK-204), when the decisions live in the database
    if (sp.GetService<SqlPendingDecisionRepository>() is { } decisionStore)
        wyverns.ProjectDecisions = async projectId => await decisionStore.GetForProjectAsync(projectId);
    return wyverns;
});

// Register factories as singletons
// Register DrakeFactory before ProjectService since ProjectService depends on it
builder.Services.AddSingleton<DrakeFactory>(sp =>
{
    var koboldFactory = sp.GetRequiredService<KoboldFactory>();
    var providerConfigService = sp.GetRequiredService<ProviderConfigurationService>();
    var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
    var gitService = sp.GetRequiredService<GitService>();
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var circuitBreaker = sp.GetRequiredService<ProviderCircuitBreaker>();
    var sharedPlanningContext = sp.GetRequiredService<SharedPlanningContextService>();
    var taskRepository = sp.GetService<ITaskRepository>();
    var eventBus = sp.GetService<IEventBus>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var factory = new DrakeFactory(koboldFactory, providerConfigService, config,
        loggerFactory, gitService, projectRepository, circuitBreaker, sharedPlanningContext, taskRepository, eventBus,
        sp.GetService<ProviderRateLimiter>(), sp.GetService<CostTrackingService>(),
        sp.GetService<SqlPendingDecisionRepository>());
    // Every Drake shares the server's plan service and its SQLite store (TASK-267)
    factory.PlanService = sp.GetRequiredService<KoboldPlanService>();

    // Wire feature completion notifications so users get notified when branches are ready for merge
    var notificationService = sp.GetRequiredService<ProjectNotificationService>();
    factory.OnFeatureBranchReady = (projectName, featureName, branchName) =>
    {
        notificationService.NotifyFeatureBranchReady(projectName, featureName, branchName);
    };

    // The decision gate (TASK-023): each escalation and question reads its project's policy over the server default,
    // so a change applies to the next one
    var decisionGate = new DraCode.KoboldLair.Services.DecisionGate(projectId =>
        DraCode.KoboldLair.Models.Projects.DecisionGatePolicy.Effective(projectRepository.GetById(projectId)?.DecisionGate, config.DecisionGate));
    factory.DispositionPolicy = decisionGate;
    factory.AskHumanPolicy = decisionGate;
    factory.ProposalPolicy = decisionGate;

    // A task parked on a decision raises an answerable card; its answer or timeout retires it (TASK-020, TASK-160)
    factory.OnDecisionRequired = (projectName, decision) => DecisionNotifications.Required(notificationService, projectName, decision);
    factory.OnDecisionResolved = (projectName, decision) => DecisionNotifications.Resolved(notificationService, projectName, decision);
    // The question chain (TASK-201): no level answers yet, so every question still reaches the person; the levels are
    // registered here as FEATURE-078's tasks add them
    // The cross-step coherence check (TASK-028) runs on the model the Kobold planner uses, tracked as plan-coherence;
    // Drakes hand it to their Kobolds only while KoboldLair:Planning:CoherenceCheck is on
    var coherenceProviders = sp.GetRequiredService<ProviderConfigurationService>();
    factory.CoherenceCheck = new DraCode.KoboldLair.Agents.PlanCoherenceCheck(
        projectId =>
        {
            var (type, config, _) = coherenceProviders.GetProviderSettingsForAgent("kobold");
            return DraCode.KoboldLair.Agents.KoboldLairAgentFactory.CreateLlmProvider(type, config, "plan-coherence",
                sp.GetService<ProviderRateLimiter>(), sp.GetService<CostTrackingService>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("PlanCoherence"), projectId);
        },
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Agents.PlanCoherenceCheck>());
    // A finished task's handoff note (TASK-274), on the same model, tracked as handoff-note; handed to Drakes while
    // KoboldLair:Planning:HandoffNotes is on (the default)
    factory.HandoffNotes = new DraCode.KoboldLair.Agents.HandoffNoteWriter(
        projectId =>
        {
            var (type, config, _) = coherenceProviders.GetProviderSettingsForAgent("kobold");
            return DraCode.KoboldLair.Agents.KoboldLairAgentFactory.CreateLlmProvider(type, config, "handoff-note",
                sp.GetService<ProviderRateLimiter>(), sp.GetService<CostTrackingService>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("HandoffNotes"), projectId);
        },
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Agents.HandoffNoteWriter>());
    factory.Chain = new DraCode.KoboldLair.Services.QuestionChain(
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Services.QuestionChain>());
    // Drake answers a worker's question from the task, its plan, the constraints and earlier answers (TASK-203), with
    // the model the Kobold planner uses; its calls are tracked like every agent's
    var supervisorProviders = sp.GetRequiredService<ProviderConfigurationService>();
    factory.Chain.Register(new DraCode.KoboldLair.Services.SupervisorLevel(
        (projectId, taskId) => factory.GetDrakesByProject(projectId).FirstOrDefault(d => d.HoldsTask(taskId)),
        projectId =>
        {
            var (type, config, _) = supervisorProviders.GetProviderSettingsForAgent("kobold");
            return DraCode.KoboldLair.Agents.KoboldLairAgentFactory.CreateLlmProvider(type, config, "drake-supervisor",
                sp.GetService<ProviderRateLimiter>(), sp.GetService<CostTrackingService>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("SupervisorLevel"), projectId);
        },
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Services.SupervisorLevel>()));
    // Dragon answers from the specification and the project's answered decisions, and otherwise asks the person to
    // define it (TASK-206), with Dragon's own model
    var dragonProjects = sp.GetRequiredService<IProjectRepository>();
    // Wyvern answers from the specification, its analysis and the project's decisions (TASK-205), with Wyvern's model
    factory.Chain.Register(new DraCode.KoboldLair.Services.OverseerLevel(
        projectId => dragonProjects.GetById(projectId)?.Paths.Output,
        sp.GetService<SqlPendingDecisionRepository>(),
        projectId =>
        {
            var (type, config, _) = supervisorProviders.GetProviderSettingsForAgent("wyvern");
            return DraCode.KoboldLair.Agents.KoboldLairAgentFactory.CreateLlmProvider(type, config, "wyvern-answer",
                sp.GetService<ProviderRateLimiter>(), sp.GetService<CostTrackingService>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("OverseerLevel"), projectId);
        },
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Services.OverseerLevel>()));
    factory.Chain.Register(new DraCode.KoboldLair.Services.DragonLevel(
        projectId =>
        {
            var specPath = dragonProjects.GetById(projectId)?.Paths.Specification;
            return !string.IsNullOrEmpty(specPath) && File.Exists(specPath) ? File.ReadAllText(specPath) : null;
        },
        sp.GetService<SqlPendingDecisionRepository>(),
        projectId =>
        {
            var (type, config, _) = supervisorProviders.GetProviderSettingsForAgent("dragon");
            return DraCode.KoboldLair.Agents.KoboldLairAgentFactory.CreateLlmProvider(type, config, "dragon-answer",
                sp.GetService<ProviderRateLimiter>(), sp.GetService<CostTrackingService>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("DragonLevel"), projectId);
        },
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Services.DragonLevel>(),
        // What the person defines goes into the specification as a new version (TASK-207); no re-analysis is triggered
        recordDefinition: async (projectId, question, answer) =>
        {
            if (dragonProjects.GetById(projectId) is { } project)
                await sp.GetRequiredService<SpecificationService>().AppendDefinitionAsync(project.Name, question, answer);
        },
        // The features' decision ledgers are a source too (TASK-239), kept beside the specification
        projectFolderFor: projectId => dragonProjects.GetById(projectId)?.Paths.Specification is { Length: > 0 } specPath
            ? Path.GetDirectoryName(Path.GetFullPath(specPath))
            : null));
    // The checkers a finished task passes before Done, cheapest first (TASK-217); they run inside the acceptance check, which
    // runs when KoboldLair:Verification:TaskAcceptanceEnabled is on or the project's lifecycle layer is (TASK-237). Each checker agent runs with the Kobold model, tracked under its
    // own name: intent (TASK-218), correctness (TASK-221), conventions (TASK-219, against Wyrm's records in the project
    // folder, TASK-215), then comments (TASK-220)
    Func<string, Birko.AI.Providers.ILlmProvider?> checkModel(string trackedAs) => projectId =>
    {
        var (type, config, _) = supervisorProviders.GetProviderSettingsForAgent("kobold");
        return DraCode.KoboldLair.Agents.KoboldLairAgentFactory.CreateLlmProvider(type, config, trackedAs,
            sp.GetService<ProviderRateLimiter>(), sp.GetService<CostTrackingService>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger(trackedAs), projectId);
    };
    factory.TaskChecks = new DraCode.KoboldLair.Services.Checks.TaskCheckRunner([
        new DraCode.KoboldLair.Services.Checks.IntentChecker(checkModel("intent-check"),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Services.Checks.IntentChecker>()),
        new DraCode.KoboldLair.Services.Checks.CorrectnessChecker(checkModel("correctness-check"),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Services.Checks.CorrectnessChecker>()),
        new DraCode.KoboldLair.Services.Checks.ConventionsChecker(checkModel("conventions-check"),
            projectId => dragonProjects.GetById(projectId)?.Paths.Output,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Services.Checks.ConventionsChecker>()),
        new DraCode.KoboldLair.Services.Checks.CommentChecker(checkModel("comment-check"),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<DraCode.KoboldLair.Services.Checks.CommentChecker>())
    ]);

    // Wire escalation notifications to Dragon client
    factory.OnEscalation = (projectName, alert, resolution) =>
    {
        notificationService.Notify(projectName, "escalation",
            $"[{alert.Type}] Task {DraCode.KoboldLair.Server.Helpers.LogFormatHelper.ShortId(alert.TaskId)}: {alert.Summary}. Action: {resolution}",
            new Dictionary<string, string>
            {
                ["taskId"] = alert.TaskId ?? "",
                ["escalationType"] = alert.Type.ToString(),
                ["source"] = alert.Source.ToString(),
                ["resolution"] = resolution
            });
    };

    return factory;
});

builder.Services.AddSingleton<ProjectService>(sp =>
{
    var repository = sp.GetRequiredService<IProjectRepository>();
    var wyvernFactory = sp.GetRequiredService<WyvernFactory>();
    var logger = sp.GetRequiredService<ILogger<ProjectService>>();
    var gitService = sp.GetRequiredService<GitService>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var drakeFactory = sp.GetRequiredService<DrakeFactory>();
    return new ProjectService(repository, wyvernFactory, logger, gitService, config, drakeFactory,
        sp.GetService<ITaskRepository>(), sp.GetService<SqlPlanRepository>())
    {
        Previews = sp.GetRequiredService<PreviewService>(),
        Decisions = sp.GetService<SqlPendingDecisionRepository>(),
    };
});

// Public previews (TASK-143, FEATURE-026 D23): KoboldLair:Previews { Path, Domain, MaxBytes, MaxFiles, ReminderDays }.
// Off until Path and Domain are both set; a separate static server serves Path on the preview domain (TASK-248).
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<IConfiguration>().GetSection("KoboldLair:Previews").Get<PreviewOptions>() ?? new PreviewOptions());
builder.Services.AddSingleton(sp => new PreviewService(sp.GetRequiredService<IProjectRepository>(),
    sp.GetRequiredService<PreviewOptions>(), sp.GetService<TimeProvider>()));

// Register remaining factories
// Per-run telemetry stream (TASK-037) — shared foundation for the /kobold WS (TASK-038) and SSE
// (TASK-045) transports. Singleton; Kobolds publish to it, transports subscribe by runId.
builder.Services.AddSingleton<RunEvents>();

// Queryable run directory (TASK-044) — folds the live event stream into per-run status that outlives the
// run, so REST/SSE callers can poll a runId after completion. Shared by the /kobold WS + /api/v1/runs.
// It also registers the runs nobody started over a transport — the pipeline's own Kobolds (TASK-184) — owned by their
// project's owner.
// The records are stored in the database (TASK-185), so the run list survives a restart; runs left in flight read failed.
builder.Services.AddSingleton<SqlRunRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var repo = new SqlRunRepository(RepositoryFactory.StoreFactoryFor(dataConfig),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger<SqlRunRepository>());
    repo.InitializeAsync().GetAwaiter().GetResult();
    return repo;
});
builder.Services.AddSingleton<RunRegistry>(sp =>
{
    var registry = new RunRegistry(sp.GetRequiredService<RunEvents>(), store: sp.GetRequiredService<SqlRunRepository>(),
        logger: sp.GetRequiredService<ILoggerFactory>().CreateLogger<RunRegistry>());
    registry.LoadAsync().GetAwaiter().GetResult();
    var projects = sp.GetRequiredService<IProjectRepository>();
    registry.TrackUnregisteredRuns(projectId => string.IsNullOrEmpty(projectId) ? null : projects.GetById(projectId)?.OwnerId);
    return registry;
});

// /kobold WebSocket endpoint (TASK-038): mode-handler strategies + the protocol service that
// subscribes to RunEvents and relays kobold_* frames. Ad-hoc/project mechanics are TASK-039/040.
builder.Services.AddSingleton<IKoboldRunModeHandler, AdHocRunModeHandler>();
builder.Services.AddSingleton<IKoboldRunModeHandler, ProjectRunModeHandler>();
builder.Services.AddSingleton<KoboldEndpointService>();
// What runs in each project (TASK-046): Warden's agent_status and GET /api/v1/agents/active
builder.Services.AddSingleton(sp => new AgentStatusService(sp.GetService<KoboldFactory>(), sp.GetService<DrakeFactory>()));
// The cap on a WebSocket message (TASK-135); a value out of range stops the server at startup.
builder.Services.AddOptions<WebSocketLimits>()
    .BindConfiguration(WebSocketLimits.SectionName)
    .Validate(limits => limits.IsValid, WebSocketLimits.InvalidMessage)
    .ValidateOnStart();

builder.Services.AddSingleton<KoboldFactory>(sp =>
{
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;

    var rateLimiter = sp.GetRequiredService<ProviderRateLimiter>();
    var costTracker = sp.GetRequiredService<CostTrackingService>();
    var runEventSource = sp.GetRequiredService<RunEvents>();
    _ = sp.GetRequiredService<RunRegistry>(); // exists before any Kobold runs, so the pipeline's runs are registered
    return new KoboldFactory(projectRepository, loggerFactory, config,
        rateLimiter: rateLimiter, costTracker: costTracker, runEventSource: runEventSource);
});
builder.Services.AddSingleton<WyrmFactory>(sp =>
{
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var providerConfigService = sp.GetRequiredService<ProviderConfigurationService>();
    return new WyrmFactory(projectRepository, providerConfigService, sp.GetService<ProviderRateLimiter>(),
        sp.GetService<CostTrackingService>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger<TrackedLlmProvider>());
});
builder.Services.AddSingleton<ProjectNotificationService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<ProjectNotificationService>>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    return new ProjectNotificationService(logger, config.ProjectsPath ?? "./projects");
});

// The /wyvern commands (TASK-137), on Birko's command router
builder.Services.AddSingleton<WebSocketCommandHandler>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<WebSocketCommandHandler>>();
    var projectService = sp.GetRequiredService<ProjectService>();
    var dragonService = sp.GetRequiredService<DragonService>();
    var providerConfigService = sp.GetRequiredService<ProviderConfigurationService>();
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var drakeFactory = sp.GetRequiredService<DrakeFactory>();
    var wyvernFactory = sp.GetRequiredService<WyvernFactory>();
    var costTracker = sp.GetRequiredService<CostTrackingService>();
    var rateLimiter = sp.GetRequiredService<ProviderRateLimiter>();
    var planService = sp.GetRequiredService<KoboldPlanService>();
    return new WebSocketCommandHandler(logger, projectService, dragonService, providerConfigService, projectRepository, drakeFactory, wyvernFactory, costTracker, rateLimiter, planService);
});
builder.Services.AddSingleton<WyrmService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<WyrmService>>();
    return new WyrmService(logger, sp.GetRequiredService<WebSocketCommandHandler>());
});

// Dragon conversation history, on the configured database
builder.Services.AddSingleton<SqlHistoryRepository>(sp =>
{
    var dataConfig = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<SqlHistoryRepository>();
    var repo = new SqlHistoryRepository(RepositoryFactory.StoreFactoryFor(dataConfig), logger);
    repo.InitializeAsync().GetAwaiter().GetResult();
    return repo;
});


builder.Services.AddSingleton<DragonService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<DragonService>>();
    var providerConfigService = sp.GetRequiredService<ProviderConfigurationService>();
    var projectService = sp.GetRequiredService<ProjectService>();
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var gitService = sp.GetRequiredService<GitService>();
    var koboldFactory = sp.GetRequiredService<KoboldFactory>();
    var drakeFactory = sp.GetRequiredService<DrakeFactory>();
    var planService = sp.GetRequiredService<KoboldPlanService>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var maxConcurrent = config.Limits?.MaxConcurrentDragonRequests ?? 5;
    var notificationService = sp.GetRequiredService<ProjectNotificationService>();
    var historyRepository = sp.GetService<SqlHistoryRepository>();
    var specEventService = sp.GetService<SpecificationEventService>();
    var userRepository = sp.GetService<IUserRepository>();
    var costTracker = sp.GetService<CostTrackingService>();
    var rateLimiter = sp.GetService<ProviderRateLimiter>();
    // The person's side of pending decisions: answered over /dragon and by Warden's tool (TASK-024)
    // A test host may register its own (TASK-262)
    var decisionDesk = sp.GetService<DecisionDesk>() ?? new DecisionDesk(sp.GetService<SqlPendingDecisionRepository>(),
        drakeFactory.ResolvePendingDecisionAsync, drakeFactory.ReviewAgentAnswerAsync);
    return new DragonService(logger, providerConfigService, projectService, projectRepository, gitService, config, koboldFactory, drakeFactory, planService, maxConcurrent, notificationService, historyRepository, specEventService, userRepository, costTracker, rateLimiter, decisionDesk);
});

// Graceful shutdown (TASK-121): the host cancels each background service's stopping token and waits for it, up to
// ShutdownTimeout. DrakeExecutionService's runs take that token, save their plans and end; ShutdownFlushService is
// registered before the background services, so it stops after them and saves what is left in memory.
builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(
        builder.Configuration.GetValue<int?>("KoboldLair:Shutdown:TimeoutSeconds") is > 0 and var seconds ? seconds : 30));
builder.Services.AddHostedService<ShutdownFlushService>();

// Register background monitoring service
builder.Services.AddHostedService<DrakeMonitoringService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<DrakeMonitoringService>>();
    var drakeFactory = sp.GetRequiredService<DrakeFactory>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var limits = config.Limits;
    return new DrakeMonitoringService(
        logger,
        drakeFactory,
        monitoringIntervalSeconds: limits.MonitoringIntervalSeconds,
        stuckKoboldTimeoutMinutes: limits.StuckKoboldTimeoutMinutes);
});

// Register Drake execution service (picks up analyzed projects and starts Kobolds)
builder.Services.AddHostedService<DrakeExecutionService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<DrakeExecutionService>>();
    var projectService = sp.GetRequiredService<ProjectService>();
    var drakeFactory = sp.GetRequiredService<DrakeFactory>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var maxIterations = config.Iterations?.MaxKoboldIterations ?? 100;
    var notificationService = sp.GetRequiredService<ProjectNotificationService>();
    return new DrakeExecutionService(
        logger,
        projectService,
        drakeFactory,
        notificationService,
        executionIntervalSeconds: 30,
        maxKoboldIterations: maxIterations);
});

// Register Wyrm processing background service (New → WyrmAssigned, checks every 60 seconds)
builder.Services.AddHostedService<WyrmProcessingService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<WyrmProcessingService>>();
    var projectService = sp.GetRequiredService<ProjectService>();
    var wyrmFactory = sp.GetRequiredService<WyrmFactory>();
    var sharedPlanningContext = sp.GetRequiredService<SharedPlanningContextService>();
    return new WyrmProcessingService(logger, projectService, wyrmFactory, sharedPlanningContext, checkIntervalSeconds: 60);
});

// Register Wyvern processing background service (WyrmAssigned → Analyzed, checks every 60 seconds)
builder.Services.AddHostedService<WyvernProcessingService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<WyvernProcessingService>>();
    var projectService = sp.GetRequiredService<ProjectService>();
    return new WyvernProcessingService(logger, projectService, checkIntervalSeconds: 60);
});

// Register Wyvern Verification Service (AwaitingVerification → Verified, checks every 30 seconds)
builder.Services.AddHostedService<WyvernVerificationService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<WyvernVerificationService>>();
    var projectService = sp.GetRequiredService<ProjectService>();
    var configuration = sp.GetRequiredService<IConfiguration>();
    return new WyvernVerificationService(logger, projectService, configuration, checkIntervalSeconds: 30,
        notifications: sp.GetRequiredService<ProjectNotificationService>());
});

// Register Reasoning Monitor Service (detects stuck/stalled Kobolds, triggers escalations)
builder.Services.AddHostedService<ReasoningMonitorService>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<ReasoningMonitorService>>();
    var koboldFactory = sp.GetRequiredService<KoboldFactory>();
    var drakeFactory = sp.GetRequiredService<DrakeFactory>();
    var config = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var reflectionConfig = config.Reflection ?? new DraCode.KoboldLair.Models.Configuration.ReflectionConfiguration();
    return new ReasoningMonitorService(
        logger,
        koboldFactory,
        drakeFactory,
        reflectionConfig,
        monitorIntervalSeconds: reflectionConfig.MonitorIntervalSeconds);
});

// Register FailureRecoveryJob for DI resolution by JobExecutor
builder.Services.AddTransient<FailureRecoveryJob>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<FailureRecoveryJob>>();
    var projectRepository = sp.GetRequiredService<IProjectRepository>();
    var projectService = sp.GetRequiredService<ProjectService>();
    var circuitBreaker = sp.GetRequiredService<ProviderCircuitBreaker>();
    var drakeFactory = sp.GetRequiredService<DrakeFactory>();
    return new FailureRecoveryJob(logger, projectRepository, projectService, circuitBreaker, drakeFactory, maxRetryAttempts: 5);
});

// Background jobs on Birko's hosting (TASK-136): the in-memory queue, the processor and the recurring scheduler as hosted
// services, each job resolved from its own DI scope; FailureRecoveryJob (registered above) every five minutes
builder.Services.AddBackgroundJobs();
builder.Services.AddRecurringJob<FailureRecoveryJob>("failure-recovery", TimeSpan.FromMinutes(5));
// The preview reminder (TASK-143): every hour, one notification per preview public for 30 days since its last publish
builder.Services.AddRecurringJob<PreviewReminderJob>("preview-reminders", TimeSpan.FromHours(1));

// Register Birko.EventBus (in-process) and event handlers
builder.Services.AddEventBus();
builder.Services.AddEventHandler<TaskStatusChangedEvent, TaskStatusChangedHandler>();
builder.Services.AddEventHandler<KoboldLifecycleEvent, KoboldLifecycleHandler>();

// Register Birko.MessageQueue (InMemory for dev, MQTT for production)
{
    var koboldConfig = builder.Configuration.GetSection("KoboldLair").Get<KoboldLairConfiguration>() ?? new KoboldLairConfiguration();
    var messagingConfig = koboldConfig.Messaging ?? new MessagingConfiguration();

    if (messagingConfig.Enabled)
    {
        // Register InMemory message queue (default for dev)
        builder.Services.AddSingleton<IMessageQueue>(sp =>
        {
            var queue = new InMemoryMessageQueue();
            queue.ConnectAsync().GetAwaiter().GetResult();
            return queue;
        });
        builder.Services.AddSingleton(sp => sp.GetRequiredService<IMessageQueue>().Producer);
        builder.Services.AddSingleton(sp => sp.GetRequiredService<IMessageQueue>().Consumer);

        // Register queue-based dispatcher
        builder.Services.AddSingleton<ITaskDispatcher>(sp =>
        {
            var producer = sp.GetRequiredService<IMessageProducer>();
            var logger = sp.GetRequiredService<ILogger<QueueTaskDispatcher>>();
            return new QueueTaskDispatcher(producer, messagingConfig.Queues.TaskAssignment, logger);
        });

        // Register task completion handler
        builder.Services.AddSingleton<TaskCompletionHandler>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<TaskCompletionHandler>>();
            var eventBus = sp.GetService<IEventBus>();
            return new TaskCompletionHandler(logger, eventBus);
        });
    }
    else
    {
        // Default: direct in-process dispatcher (no message queue)
        builder.Services.AddSingleton<ITaskDispatcher>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<DirectTaskDispatcher>>();
            return new DirectTaskDispatcher(logger: logger);
        });
    }
}

// CORS for the web client: any origin with sign-in off (a local run), only the client's with it on (TASK-275)
builder.Services.AddKoboldLairCors();

// /api/v1 REST facade (TASK-042): built-in OpenAPI document generation, and camelCase JSON for
// minimal-API endpoints (matches the JS client conventions). The explicit snake_case options the
// OAuth/Auth endpoints pass to Results.Json are unaffected — they win over these global defaults.
builder.Services.AddOpenApi();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
});

var app = builder.Build();

// A specification's stable id is mirrored to its project's row (TASK-226)
if (app.Services.GetService<SpecificationEventService>() is { } specificationEvents)
{
    specificationEvents.IdAssigned = spec => app.Services.GetRequiredService<ProjectService>().MirrorSpecificationIdAsync(spec);
    // An approval is recorded in the specification's history too (TASK-233)
    app.Services.GetRequiredService<ProjectService>().SpecificationEvents = specificationEvents;
}

// Stored budgets in force from the start, for the stats and get_metrics too, not only from the first LLM call (TASK-163)
app.Services.GetRequiredService<BudgetSettingsService>();

// Move a pre-database projects.json into the database once, on the first startup that finds it
using (var scope = app.Services.CreateScope())
{
    var dataConfig = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<DataStorageConfig>>().Value;
    var koboldConfig = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value;
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    dataConfig.ProjectsPath = koboldConfig.ProjectsPath ?? "./projects";

    var dbPath = Path.IsPathRooted(dataConfig.SqLitePath)
        ? dataConfig.SqLitePath
        : Path.Combine(dataConfig.ProjectsPath, dataConfig.SqLitePath);

    var projectsJsonPath = Path.Combine(dataConfig.ProjectsPath, "projects.json");
    var migrationMarker = dbPath + ".migrated";

    // Only migrate if projects.json exists and we haven't migrated yet
    if (File.Exists(projectsJsonPath) && !File.Exists(migrationMarker))
    {
        logger.LogInformation("Migrating projects.json into the database...");
        try
        {
            var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();
            var migration = await JsonToSqlMigration.CreateAsync(dataConfig, loggerFactory);
            var result = await migration.MigrateAsync();

            logger.LogInformation(
                "Migration complete: {Projects} projects, {Tasks} tasks migrated. Errors: {Errors}",
                result.ProjectsMigrated, result.TasksMigrated, result.Errors.Count);

            foreach (var error in result.Errors)
            {
                logger.LogWarning("Migration error: {Error}", error);
            }

            // Write marker so we don't re-migrate on every restart
            await File.WriteAllTextAsync(migrationMarker,
                $"Migrated at {DateTime.UtcNow:O} — {result.ProjectsMigrated} projects, {result.TasksMigrated} tasks");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Moving projects.json into the database failed; its projects are not loaded");
        }
    }
    else if (File.Exists(migrationMarker))
    {
        logger.LogDebug("projects.json was already moved into the database, skipping");
    }
}

// Initialize project configurations on startup
using (var scope = app.Services.CreateScope())
{
    var projectService = scope.ServiceProvider.GetRequiredService<ProjectService>();
    var providerConfigService = scope.ServiceProvider.GetRequiredService<ProviderConfigurationService>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    if (logger?.IsEnabled(LogLevel.Information) ?? false)
    {
        logger.LogInformation("Environment: {EnvironmentName}", builder.Environment.EnvironmentName);
        logger.LogInformation("Projects loaded: {Count}", projectService.GetAllProjects().Count);
        logger.LogInformation("Initializing configurations for existing projects...");
    }
    await projectService.InitializeProjectConfigurationsAsync(providerConfigService);
    if (logger?.IsEnabled(LogLevel.Information) ?? false)
    {
        logger.LogInformation("Configuration initialization complete");
    }

    // Sandbox modes are enforced (TASK-246): projects that relied on granted paths in workspace mode keep them
    await projectService.RelaxProjectsWithGrantedPathsAsync();

    // Commands are bounded by bubblewrap where it runs (TASK-245); say so loudly where it does not
    if (!Birko.AI.Tools.BubblewrapSandbox.IsAvailable())
    {
        if (scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<KoboldLairConfiguration>>().Value.Security?.RequireCommandSandbox == true)
            logger?.LogWarning("Commands cannot be sandboxed on this server (bubblewrap is not available), and " +
                               "KoboldLair:Security:RequireCommandSandbox is on: Kobolds' commands and verification steps will be refused");
        else
            logger?.LogWarning("Commands are NOT sandboxed on this server (bubblewrap is not available): Kobolds' commands and " +
                               "verification steps run with a clean environment only and can reach the whole file system the server can. " +
                               "Set KoboldLair:Security:RequireCommandSandbox to refuse them instead");
    }

    // Prune stale git worktrees left by previous crashes
    var gitService = scope.ServiceProvider.GetRequiredService<GitService>();
    foreach (var project in projectService.GetAllProjects())
    {
        try
        {
            // Resolve the git root: external SourcePath or KoboldLair project folder
            string? projectFolder = null;
            if (project.Metadata.TryGetValue("IsExistingProject", out var isExisting) &&
                isExisting == "true" &&
                project.Metadata.TryGetValue("SourcePath", out var sourcePath) &&
                Directory.Exists(sourcePath))
            {
                projectFolder = sourcePath;
            }
            else
            {
                // For new projects: resolve from specification path
                var specDir = Path.GetDirectoryName(
                    Path.IsPathRooted(project.Paths.Specification)
                        ? project.Paths.Specification
                        : Path.Combine(projectService.ProjectsPath, project.Paths.Specification));
                if (!string.IsNullOrEmpty(specDir) && Directory.Exists(specDir))
                    projectFolder = specDir;
            }

            if (!string.IsNullOrEmpty(projectFolder))
                await gitService.TryPruneWorktreesAsync(projectFolder);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to prune worktrees for project {ProjectName}", project.Name);
        }
    }
    logger?.LogInformation("Stale worktree cleanup complete");
}

// Sign-in off on an address beyond loopback refuses to run, unless KoboldLair:Network:AllowOpenAccess (TASK-275)
var signInOn = app.Services
    .GetRequiredService<Microsoft.Extensions.Options.IOptions<JwtAuthenticationConfiguration>>().Value.Enabled;
app.UseOpenAccessGuard(signInOn, isDaemon: daemonPaths != null);
if (signInOn)
{
    var origins = PublicAccess.AllowedOrigins(
        app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<NetworkOptions>>().Value,
        app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubFederationConfiguration>>().Value);
    if (origins.Count == 0)
        app.Logger.LogWarning("Sign-in is on and no client origin is configured ({Setting}): CORS allows loopback origins only.",
            NetworkOptions.SectionName + ":ClientOrigins");
}

app.MapDefaultEndpoints();

// Enable CORS
app.UseCors();

// WebSockets before authentication (TASK-174): Birko reads a `?token=` query only on a request it knows is a WebSocket
// upgrade, and on Kestrel only this middleware tells it so. A browser cannot put a header on a WebSocket.
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

// JWT validation middleware (TASK-032). Enabled only when Authentication:Jwt:Enabled; otherwise the
// server stays auth-free (backward compatible). UseAuthentication is always safe to run (it only
// populates HttpContext.User from a valid bearer/?token= when present); UseAuthorization is what
// enforces .RequireAuthorization()/.RequirePermission() metadata.
var jwtRuntimeConfig = app.Services
    .GetRequiredService<Microsoft.Extensions.Options.IOptions<JwtAuthenticationConfiguration>>().Value;
var jwtRuntimeEnabled = jwtRuntimeConfig.Enabled;

app.UseAuthentication();
// The daemon's door (TASK-049): its token, or (with JWT on) the JWT rules; with JWT off nothing else gets in
if (daemonPaths != null)
    app.UseMiddleware<DaemonTokenGate>(jwtRuntimeEnabled);
// Birko TASK-161: AddBirkoSecurity requires the tenant header guard by default, and the host refuses to start
// without it — with JWT off too, since AddBirkoSecurity is registered unconditionally. It compares an X-Tenant-Id
// header with the token's tenant claim; DraCode sends neither, so it is inert.
app.UseBirkoTenantHeaderGuard();

if (jwtRuntimeEnabled)
{
    // TASK-118: resolve the secret here, at startup, so a host without one fails now and not at the first login.
    if (ResolveJwtSecret(jwtRuntimeConfig, app.Environment) == DevelopmentJwtSecret)
        app.Logger.LogWarning(
            "Authentication:Jwt:Secret is not set; tokens are signed with the public development secret. " +
            "Set KOBOLDLAIR_JWT_SECRET before exposing this server.");

    // Daemon loopback bypass (TASK-111, Birko TASK-522): with Authentication:Daemon:LoopbackBypass on, a request with
    // no token runs as a "*"-permission principal while every address Kestrel bound is loopback, decided per request
    // from the bound addresses. Copied onto Birko's option here, where the runtime configuration (a test host's too)
    // has been read; the host refuses to start with it on and the middleware missing.
    var daemonOpts = app.Services
        .GetRequiredService<Microsoft.Extensions.Options.IOptions<DaemonAuthOptions>>().Value;
    // A daemon never uses it (TASK-049): it would let in every local user; the daemon's token does that job
    app.Services.GetRequiredService<BirkoSecurityOptions>().LoopbackBypass = daemonOpts.LoopbackBypass && daemonPaths == null;
    if (daemonOpts.LoopbackBypass && daemonPaths != null)
        app.Logger.LogWarning("Authentication:Daemon:LoopbackBypass is ignored by a daemon: it lets in its token's holders only.");
    else if (daemonOpts.LoopbackBypass)
        app.Logger.LogWarning(
            "⚠ Daemon loopback bypass is ON: requests without a token are let in while every bound address is loopback. " +
            "Never enable it behind a reverse proxy on this machine.");
    app.UseBirkoLoopbackBypass();

    app.UseAuthorization();
}

// Map JWT auth endpoints (login, refresh, logout)
if (jwtRuntimeEnabled)
{
    app.MapAuthEndpoints();

    // The /api/v1 REST facade group (TASK-042 / STORY-016) — group-wide RequireAuthorization +
    // whoami + the agents/active stub. Resource endpoints (TASK-043/044/046) extend the same group.
    // Mapped here (under jwtRuntimeEnabled) because RequireAuthorization only bites once
    // UseAuthorization is in the pipeline, which is itself gated on JWT being enabled.
    var apiV1 = app.MapApiV1();
    apiV1.MapRunEndpoints(); // POST/GET /api/v1/runs (TASK-044)
    apiV1.MapResourceEndpoints(); // projects/spec/features/tasks/plans (TASK-043)
    DraCode.KoboldLair.Server.Api.DecisionGateEndpoints.Map(apiV1); // a project's decision gate (TASK-023)
    apiV1.MapNotificationEndpoints(); // the bell and project badges (TASK-159)
    apiV1.MapNeedsYouEndpoints(); // the homepage's Needs you list and the header pill (TASK-147)
    apiV1.MapGitEndpoints(); // the workspace's Git tab: branches and their diffs (TASK-156)
    apiV1.MapStatsEndpoints(); // the workspace's Stats tab (TASK-158)
    apiV1.MapBudgetEndpoints(); // Settings → Budgets (TASK-163)
    apiV1.MapLayoutEndpoints(); // Workspace layouts (TASK-058)
    // Admin /api/v1/providers CRUD (TASK-073) — only in DB mode. Read post-build so test-host config is seen.
    var providersEnabled = !string.IsNullOrWhiteSpace(ResolveProviderMasterKey(app.Configuration));
    if (providersEnabled)
        apiV1.MapProviderEndpoints();
    // Service-account API keys (TASK-162): a key is exchanged for a token at /token, so they need the OAuth server
    var keysEnabled = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OAuthServerConfiguration>>().Value.Enabled;
    if (keysEnabled)
        apiV1.MapKeyEndpoints();
    apiV1.MapSettingsEndpoints(providersEnabled, keysEnabled); // what the Settings screen may show the caller (TASK-161)
}

// OpenAPI document + Scalar docs UI for the /api/v1 facade (TASK-042). Mapped anonymously (NOT under
// the authed group) so a browser can open the docs / fetch the spec without a token.
app.MapOpenApi("/api/v1/openapi.json");
app.MapScalarApiReference("/api/v1/docs", o => o.WithOpenApiRoutePattern("/api/v1/openapi.json"));

// Map OAuth 2.1 authorization-server endpoints (TASK-030) when enabled.
{
    var oauthConfig = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OAuthServerConfiguration>>().Value;
    if (oauthConfig.Enabled)
    {
        // OAuth issues JWTs that the bearer middleware validates, and its admin routes require the
        // authorization pipeline. Enabling OAuth without JWT would 500 on those routes — fail fast
        // with a clear message instead.
        if (!jwtRuntimeEnabled)
            throw new InvalidOperationException(
                "Authentication:OAuth:Enabled requires Authentication:Jwt:Enabled — the OAuth server " +
                "issues JWTs validated by the JWT bearer middleware, and its /device/approve and " +
                "/register routes require the authorization pipeline (TASK-032).");

        // Birko's routes (TASK-110). Registration is admin-only, and the admin who registers a client owns it (TASK-162)
        app.MapOAuthServer(o =>
        {
            o.AllowDynamicRegistration = oauthConfig.AllowDynamicRegistration;
            o.ConfigureRegistration = b => b.RequirePermission(KoboldLairPermissionChecker.ManageUsers);
            o.OnClientRegistered = ServiceAccounts.RecordOwnerAsync;
            // A renewal follows the allowlist and the roles as they are now (TASK-366)
            o.GrantHandlers[Birko.Security.OAuth.Server.OAuthGrantTypes.RefreshToken] = (request, http, ct) =>
                http.RequestServices.GetRequiredService<FederatedSessions>().RenewForClientAsync(request, ct);
            // An approved device gets no permission its approver lacks (TASK-348), read as every endpoint reads them
            var http = app.Services.GetRequiredService<IHttpContextAccessor>();
            o.ResolveUserScopes = _ => KoboldLairPermissionChecker.Expand(
                http.HttpContext!.RequestServices.GetRequiredService<ICurrentUser>().Permissions);
        });
    }
}

// Map GitHub federation endpoints (TASK-033) when enabled.
{
    var gitHubConfig = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GitHubFederationConfiguration>>().Value;
    if (gitHubConfig.Enabled)
    {
        // Federation mints DraCode JWTs validated by the bearer middleware, so JWT must be on.
        // Fail fast with a clear message rather than 500 on the callback (mirrors the OAuth gate).
        if (!jwtRuntimeEnabled)
            throw new InvalidOperationException(
                "Authentication:GitHub:Enabled requires Authentication:Jwt:Enabled — GitHub federation " +
                "mints JWTs validated by the JWT bearer middleware (TASK-033 / FEATURE-019 D11).");

        app.MapGitHubAuthEndpoints();
    }
}

// WebSocket endpoints (TASK-134). With JWT on they require an authenticated caller: UseAuthentication fills
// context.User from the `?token=` query on the upgrade, and an anonymous upgrade is refused with 401 before the
// socket is accepted. RequireAuthorization is only added then, since UseAuthorization is only in the pipeline then.
// requireAuthentication: false turns off Birko's static-token check, which is not per-user auth.
// A request that is not a WebSocket request falls through to 404.
// Every endpoint reads whole messages up to KoboldLair:WebSocket:MaxMessageBytes (TASK-135).
var maxMessageBytes = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<WebSocketLimits>>().Value.MaxMessageBytes;
IEndpointConventionBuilder[] webSocketEndpoints =
[
    app.MapWebSocketEndpoint("/wyvern", (webSocket, context) =>
        // The caller, for the commands that act on a person's own Dragon session (TASK-250)
        context.RequestServices.GetRequiredService<WyrmService>().HandleWebSocketAsync(webSocket, maxMessageBytes,
            WebSocketCaller.From(context.RequestServices.GetRequiredService<ICurrentUser>())),
        requireAuthentication: false),

    app.MapWebSocketEndpoint("/dragon", (webSocket, context) =>
    {
        var caller = WebSocketCaller.From(context.RequestServices.GetRequiredService<ICurrentUser>());
        return context.RequestServices.GetRequiredService<DragonService>().HandleWebSocketAsync(
            webSocket, maxMessageBytes, context.Request.Query["sessionId"].FirstOrDefault(),
            caller.Sub, caller.IsAdmin, caller.Name, caller.Email,
            caller.Permissions);
    }, requireAuthentication: false),

    app.MapWebSocketEndpoint("/kobold", (webSocket, context) =>
        context.RequestServices.GetRequiredService<KoboldEndpointService>().HandleWebSocketAsync(
            webSocket,
            WebSocketCaller.From(context.RequestServices.GetRequiredService<ICurrentUser>()),
            maxMessageBytes,
            context.RequestAborted),
        requireAuthentication: false),
];
if (jwtRuntimeEnabled)
{
    foreach (var endpoint in webSocketEndpoints)
        endpoint.RequireAuthorization();
}

// Health check endpoint
app.MapGet("/", () => new { status = "running", endpoints = new[] { "/wyvern", "/dragon", "/kobold" } });

app.Run();

// Exposes the implicit Program entry point to the test host (WebApplicationFactory<Program>, TASK-032).
public partial class Program { }
