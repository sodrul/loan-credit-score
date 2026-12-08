using System.Security.Claims;
using System.Security.Cryptography;
using CreditScore.Engine;
using CreditScore.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;
var dev = builder.Environment.IsDevelopment();
var demoAuth = dev && configuration.GetValue<bool>("DevelopmentFixtures:Enabled");
var connection = configuration.GetConnectionString("CreditScore");
if (!demoAuth && string.IsNullOrWhiteSpace(connection))
    throw new InvalidOperationException("ConnectionStrings:CreditScore is required.");
if (demoAuth)
{
    builder.Services.AddAuthentication("Development").AddScheme<AuthenticationSchemeOptions, DevelopmentAuth>("Development", _ => { });
    builder.Services.AddSingleton<ISourceClient, DevelopmentSources>();
}
else
{
    var authority = configuration["Oidc:Authority"] ?? throw new InvalidOperationException("Oidc:Authority is required.");
    var audience = configuration["Oidc:Audience"] ?? throw new InvalidOperationException("Oidc:Audience is required.");
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
    {
        options.Authority = authority;
        options.Audience = audience;
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters { NameClaimType = "sub", RoleClaimType = "role" };
    });
    builder.Services.AddSingleton<ICredentialVault, MountedCredentialVault>();
    builder.Services.AddSingleton<ISourceClient>(services => new HttpSourceClient(
        new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan },
        services.GetRequiredService<ICredentialVault>(),
        (org, source) => Uri.TryCreate(configuration[$"SourceEndpoints:{org}:{source}"], UriKind.Absolute, out var uri) ? uri : null));
}

if (string.IsNullOrWhiteSpace(connection))
{
    var fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");
    var snapshots = Directory.GetFiles(fixtures, "*.json").Select(path =>
    {
        var item = Snapshot.Create(Path.GetFileNameWithoutExtension(path), 1, File.ReadAllText(path));
        Validation.Check(item.Card());
        return item;
    }).ToArray();
    builder.Services.AddSingleton<IStore>(new MemoryStore(snapshots));
}
else
{
    builder.Services.AddDbContext<ConfigurationDb>(options => options.UseSqlServer(connection));
    builder.Services.AddScoped<IStore>(services => new SqlStore(connection, services.GetRequiredService<ConfigurationDb>()));
}

var key = configuration["Security:MasterKey"];
builder.Services.AddSingleton(new SensitiveData(key is not null ? Convert.FromBase64String(key) :
    demoAuth && string.IsNullOrWhiteSpace(connection) ? RandomNumberGenerator.GetBytes(32) :
    throw new InvalidOperationException("Security:MasterKey is required for persistent storage.")));
builder.Services.AddScoped<EvaluationService>();
builder.Services.AddScoped<FactLoader>();
builder.Services.AddAuthorization();
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new() { Title = "Jamuna Bank Credit Score Engine", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new() { Type = SecuritySchemeType.Http, Scheme = "bearer" });
    options.AddSecurityRequirement(new()
    {
        [new() { Reference = new() { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = []
    });
});
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.AspNetCore.Diagnostics.ExceptionHandlerMiddleware", LogLevel.None);

var app = builder.Build();
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()!.Error;
    var (status, detail) = error switch
    {
        AccessException => (403, "Tenant or workflow access denied"),
        ResourceException => (404, error.Message),
        ConflictException => (409, error.Message),
        ConfigurationException => (400, error.Message),
        BadHttpRequestException or System.Text.Json.JsonException or FormatException or OverflowException => (400, "Malformed request or configuration"),
        SourceUnavailableException => (503, "A required source is unavailable"),
        _ => (500, "An unexpected error occurred")
    };
    if (status == 500) app.Logger.LogError("Unhandled error of type {ErrorType}", error.GetType().Name);
    await Results.Problem(statusCode: status, detail: detail).ExecuteAsync(context);
}));
app.UseStatusCodePages();
app.UseSwagger();
app.UseAuthentication();
app.UseAuthorization();

var api = app.MapGroup("/api/v1");
api.MapPost("/scoring/evaluate", (ScoreRequest request, ClaimsPrincipal user, EvaluationService service, CancellationToken ct) =>
    service.Evaluate(user, request, ct)).WithName("evaluate").ProducesProblem(400).ProducesProblem(403).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503).RequireAuthorization(role => role.RequireRole("Operator"));
var history = api.MapGroup("/scoring/evaluations").RequireAuthorization(role => role.RequireRole("Operator", "Auditor"));
history.MapGet("", async (string org, string? account, ClaimsPrincipal user, EvaluationService service, IStore store, CancellationToken ct) =>
{
    org = EvaluationService.Tenant(user, org);
    await service.Snapshot(org, null, ct);
    return (await store.History(org, account is null ? null : service.AccountKey(org, account), ct))
        .Select(EvaluationResponse.From).ToArray();
}).WithName("history");
history.MapGet("/{id:guid}", async (string org, Guid id, ClaimsPrincipal user, EvaluationService service, CancellationToken ct) =>
    EvaluationResponse.From(await service.Find(EvaluationService.Tenant(user, org), id, ct))).WithName("evaluation");
api.MapPost("/scoring/evaluations/{id:guid}/replay", (string org, Guid id, ClaimsPrincipal user, EvaluationService service, CancellationToken ct) =>
    service.Replay(EvaluationService.Tenant(user, org), id, ct)).WithName("replay").RequireAuthorization(role => role.RequireRole("Auditor"));

var admin = api.MapGroup("/admin");
admin.MapGet("/config/live", async (string org, ClaimsPrincipal user, EvaluationService service, CancellationToken ct) =>
    View(await service.Snapshot(EvaluationService.Tenant(user, org), null, ct))).WithName("live")
    .RequireAuthorization(role => role.RequireRole("Designer", "Approver", "Auditor"));
admin.MapGet("/snapshots/{org}/{version:int}", async (string org, int version, ClaimsPrincipal user, EvaluationService service, CancellationToken ct) =>
    View(await service.Snapshot(EvaluationService.Tenant(user, org), version, ct))).WithName("snapshot")
    .RequireAuthorization(role => role.RequireRole("Approver", "Auditor"));
admin.MapGet("/audit", async (string org, ClaimsPrincipal user, EvaluationService service, IStore store, CancellationToken ct) =>
{
    org = EvaluationService.Tenant(user, org);
    await service.Snapshot(org, null, ct);
    return await store.Audits(org, ct);
}).WithName("audit").RequireAuthorization(role => role.RequireRole("Auditor"));
admin.MapGet("/changes", async (string org, ClaimsPrincipal user, EvaluationService service, IStore store, CancellationToken ct) =>
{
    org = EvaluationService.Tenant(user, org);
    await service.Snapshot(org, null, ct);
    return (await store.Changes(org, ct)).Select(ChangeView.From).ToArray();
}).WithName("changes").RequireAuthorization(role => role.RequireRole("Designer", "Approver", "Auditor"));
admin.MapPost("/changes", async (string org, DraftRequest draft, ClaimsPrincipal user, IStore store, CancellationToken ct) =>
    ChangeView.From(await store.Mutate(EvaluationService.Tenant(user, org), Guid.NewGuid(), Actor(user), "CREATE",
        draft.Scorecard is null ? null : Data.Write(draft.Scorecard), null, ct))).WithName("createChange")
    .RequireAuthorization(role => role.RequireRole("Designer"));
admin.MapPut("/changes/{id:guid}", async (string org, Guid id, DraftRequest draft, ClaimsPrincipal user, IStore store, CancellationToken ct) =>
    ChangeView.From(await store.Mutate(EvaluationService.Tenant(user, org), id, Actor(user), "UPDATE",
        Data.Write(draft.Scorecard ?? throw new ConfigurationException("Scorecard is required")), null, ct))).WithName("updateChange")
    .RequireAuthorization(role => role.RequireRole("Designer"));
admin.MapPost("/changes/{id:guid}/validate", async (string org, Guid id, ClaimsPrincipal user, IStore store, CancellationToken ct) =>
{
    var change = await GetChange(store, EvaluationService.Tenant(user, org), id, ct);
    if (change.Maker != Actor(user)) throw new AccessException();
    Validation.Check(Data.Read<Scorecard>(change.Payload));
    return TypedResults.Ok();
}).WithName("validateChange").RequireAuthorization(role => role.RequireRole("Designer"));
admin.MapPost("/changes/{id:guid}/submit", async (string org, Guid id, ClaimsPrincipal user, IStore store, CancellationToken ct) =>
    ChangeView.From(await store.Mutate(EvaluationService.Tenant(user, org), id, Actor(user), "SUBMIT", null, null, ct))).WithName("submitChange")
    .RequireAuthorization(role => role.RequireRole("Designer"));
admin.MapPost("/changes/{id:guid}/approve", async (string org, Guid id, ReviewRequest review, ClaimsPrincipal user, IStore store, CancellationToken ct) =>
    ChangeView.From(await store.Mutate(EvaluationService.Tenant(user, org), id, Actor(user), "APPROVE", null, CheckNote(review.Note), ct))).WithName("approveChange")
    .RequireAuthorization(role => role.RequireRole("Approver"));
admin.MapPost("/changes/{id:guid}/reject", async (string org, Guid id, ReviewRequest review, ClaimsPrincipal user, IStore store, CancellationToken ct) =>
    ChangeView.From(await store.Mutate(EvaluationService.Tenant(user, org), id, Actor(user), "REJECT", null,
        CheckNote(review.Note) ?? throw new ConfigurationException("A rejection reason is required"), ct))).WithName("rejectChange")
    .RequireAuthorization(role => role.RequireRole("Approver"));
admin.MapPost("/simulate", async (SimulationRequest simulation, ClaimsPrincipal user, EvaluationService service, IStore store, CancellationToken ct) =>
{
    if (simulation.Request is null) throw new ConfigurationException("Simulation request is required");
    var org = EvaluationService.Tenant(user, simulation.Request.OrganizationCode);
    var card = (await service.Snapshot(org, null, ct)).Card();
    if (simulation.ChangeId is { } id)
    {
        var change = await GetChange(store, org, id, ct);
        if (change.Maker != Actor(user)) throw new AccessException();
        card = Data.Read<Scorecard>(change.Payload);
    }
    return await service.Simulate(org, card, simulation.Request, ct);
}).WithName("simulate").RequireAuthorization(role => role.RequireRole("Designer"));

app.Run();

static string Actor(ClaimsPrincipal principal) => principal.FindFirstValue("sub") is { Length: > 0 and <= 256 } actor
    ? actor : throw new AccessException();
static string? CheckNote(string? note) => note?.Trim() switch
{
    { Length: > 1000 } => throw new ConfigurationException("Review note is too long"),
    { Length: > 0 } value => value,
    _ => null
};
static ConfigView View(Snapshot snapshot) => new(snapshot.Version, snapshot.Hash, snapshot.Card());
static async Task<Change> GetChange(IStore store, string org, Guid id, CancellationToken ct) =>
    (await store.Changes(org, ct)).SingleOrDefault(change => change.Id == id) ?? throw new ResourceException("Unknown change");
