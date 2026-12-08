using Paysys.Api.Auth;
using Paysys.Api.Endpoints;
using Paysys.Api.Diagnostics;
using Paysys.BLL.DependencyInjection;
using Paysys.DAL.DependencyInjection;
using Paysys.Tokenization.DependencyInjection;
using OpenTelemetry.Metrics;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi(options => options.AddDocumentTransformer<Paysys.Api.OpenApi.BearerSecuritySchemeTransformer>());
builder.Services.AddDataAccess(builder.Configuration);
builder.Services.AddBusinessLogic(builder.Environment.IsDevelopment());
builder.Services.AddTokenization();
builder.Services.AddPaysysAuth(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddSingleton<AuditChainStatus>();
builder.Services.Configure<Paysys.Api.Gateway.GatewayOptions>(builder.Configuration.GetSection(Paysys.Api.Gateway.GatewayOptions.Section));
// The gateway address is set by the operator, not by users, so this client needs no address policy.
builder.Services.AddHttpClient(Paysys.Api.Gateway.GatewayNotifier.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(8))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
builder.Services.AddSingleton<Paysys.Api.Gateway.GatewayNotifier>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Paysys.Api.Gateway.GatewayNotifier>());
builder.Services.AddSingleton<Paysys.Api.Gateway.GatewayClient>();
builder.Services.AddHostedService<AuditChainVerificationService>();
builder.Services.AddHostedService<Paysys.Api.DemoBank.DemoBankCardConfirmer>();
builder.Services.AddHostedService<SharedStateCleanupService>();
builder.Services.AddHostedService<Paysys.Api.Gateway.GatewayReconciliationService>();
// CORS only tells *browsers* which origins may read responses. curl, scripts and
// any non-browser client ignore it entirely, so it is not a security boundary -
// authentication and authorization below are what protect the API.
builder.Services.AddCors(options =>
{
    options.AddPolicy("BlazorWeb", policy =>
    {
        // Origins come from Cors:AllowedOrigins (env var Cors__AllowedOrigins__0, __1, ...).
        // When none are configured the two local development origins apply, as before.
        var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();
        policy.WithOrigins(allowedOrigins is { Length: > 0 }
                ? allowedOrigins
                : ["http://localhost:5273", "https://localhost:7075"])
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddPrometheusExporter());

var app = builder.Build();

// Before everything else, so every later step sees the client address. Only when trusted networks are configured
// (see TrustedProxySetup); otherwise the API reads the connection's own address and ignores X-Forwarded-For.
var forwarded = TrustedProxySetup.Build(builder.Configuration);
if (forwarded is not null)
    app.UseForwardedHeaders(forwarded);

// First in the pipeline so it sees everything. An exception nothing else handled is logged at
// Error by this middleware; the client gets a small JSON body carrying the trace id (so the
// log line can be found from a bug report) instead of a stack trace or an empty 500.
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await context.Response.WriteAsJsonAsync(new { message = "An unexpected error occurred.", traceId = context.TraceIdentifier });
}));

// A request the framework cannot read (a malformed id in the JSON or the query string, say) is the
// caller's mistake: answer 400, not 500, and do not log it as a server error.
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = ex.StatusCode;
        await context.Response.WriteAsJsonAsync(new { message = "The request is not valid." });
    }
});

// Headers that tell browsers not to guess content types and not to share responses across origins.
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-site";
    await next();
});

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseCors("BlazorWeb");
app.UseAuthentication();
// A token issued only for the two-step setup (a role that must use two-step sign-in, not yet set up) can read the profile
// and set two-step sign-in up, and nothing else.
app.Use(async (context, next) =>
{
    if (context.User.HasClaim(Paysys.Api.Auth.TokenService.SetupOnlyClaim, "1"))
    {
        var path = context.Request.Path;
        var allowed = path.Equals("/api/profile", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/api/profile/mfa", StringComparison.OrdinalIgnoreCase);
        if (!allowed)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { message = "Set up two-step sign-in first." });
            return;
        }
    }

    await next();
});
app.UseRequestOutcomeLogging();     // after authentication so the user is known; before authorization so it sees the final status
app.UseAuthorization();

app.MapAuthEndpoints();
app.MapAuditEndpoints();
app.MapPlatformEndpoints();
app.MapAccountEndpoints();
app.MapPayeeEndpoints();
app.MapBankEndpoints();
app.MapTransactionEndpoints();
app.MapPaymentEndpoints();
app.MapProfileEndpoints();
app.MapMfaEndpoints();
app.MapCardEndpoints();
app.MapGatewayEndpoints();
app.MapExchangeRateEndpoints();
app.MapTokenizationEndpoints();
app.MapBankStubEndpoints();
app.MapHealthEndpoints();
app.MapPrometheusScrapingEndpoint();

// Opt-in: `dotnet run --project src/Paysys.Api -- --seed-demo` loads sample data into an
// empty database and exits without starting the server.
if (args.Contains("--seed-demo"))
{
    await using var seedScope = app.Services.CreateAsyncScope();
    Environment.ExitCode = await Paysys.Api.Seeding.DemoSeeder.RunAsync(seedScope.ServiceProvider);
    return;
}

// Opt-in: `dotnet run --project src/Paysys.Api -- --import-users` copies the Auth:Users
// configuration entries into the Users table (see ConfigUserImporter) and exits without
// starting the server. Login reads only the Users table. Adding `--update-existing` also
// updates the Role and PasswordHash of rows that match by Id and username; it refuses to
// leave the table without an admin.
if (args.Contains("--import-users"))
{
    await using var importScope = app.Services.CreateAsyncScope();
    var importer = importScope.ServiceProvider.GetRequiredService<ConfigUserImporter>();
    Environment.ExitCode = await importer.RunAsync(Console.Out, Console.Error, args.Contains("--update-existing"));
    return;
}

// Opt-in: `dotnet run --project src/Paysys.Api -- --backfill-account-numbers` gives every
// account without a payee code (account number) a new one and exits. Run it once.
if (args.Contains("--backfill-account-numbers"))
{
    await using var backfillScope = app.Services.CreateAsyncScope();
    var backfillDb = backfillScope.ServiceProvider.GetRequiredService<Paysys.DAL.Persistence.PaysysDbContext>();
    var added = await Paysys.Api.Seeding.AccountNumberBackfill.RunAsync(backfillDb);
    Console.WriteLine($"Account numbers added: {added}");
    return;
}

// Opt-in: `dotnet run --project src/Paysys.Api -- --create-account-for <username>` gives that
// existing user one empty account with an account number and exits.
var createForIndex = Array.IndexOf(args, "--create-account-for");
if (createForIndex >= 0)
{
    if (createForIndex + 1 >= args.Length)
    {
        Console.WriteLine("Usage: --create-account-for <username>");
        return;
    }

    await using var createScope = app.Services.CreateAsyncScope();
    var createDb = createScope.ServiceProvider.GetRequiredService<Paysys.DAL.Persistence.PaysysDbContext>();
    Console.WriteLine(await Paysys.Api.Seeding.AccountCreator.RunAsync(createDb, args[createForIndex + 1]));
    return;
}

app.Run();
