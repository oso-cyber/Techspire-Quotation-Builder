using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using Techspire.Api;

const string expectedDatabase = "TechspireQuotationBuilder";
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = 50 * 1024 * 1024);
var configuredConnectionString = builder.Configuration.GetConnectionString("Techspire");
var tenantId = builder.Configuration["Entra:TenantId"];
var apiClientId = builder.Configuration["Entra:ApiClientId"];

if (string.IsNullOrWhiteSpace(configuredConnectionString))
{
    throw new InvalidOperationException(
        "Configure the ConnectionStrings:Techspire setting before starting the API.");
}

var sqlConnectionString = new SqlConnectionStringBuilder(configuredConnectionString);
if (!string.Equals(sqlConnectionString.InitialCatalog, expectedDatabase, StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException(
        $"ConnectionStrings:Techspire must target the {expectedDatabase} database.");
}

if (!Guid.TryParse(tenantId, out _) || !Guid.TryParse(apiClientId, out _))
{
    throw new InvalidOperationException(
        "Configure valid Entra:TenantId and Entra:ApiClientId settings before starting the API.");
}

sqlConnectionString.Encrypt = true;
sqlConnectionString.TrustServerCertificate = false;

var authority = $"https://login.microsoftonline.com/{tenantId}/v2.0";
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = authority;
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = authority,
            ValidAudiences = [apiClientId, $"api://{apiClientId}"],
            NameClaimType = "name",
            RoleClaimType = "roles",
            ClockSkew = TimeSpan.FromMinutes(2),
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("ApiUser", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            context.User.FindAll("scp")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains("access_as_user", StringComparer.Ordinal));
        policy.RequireRole("admin", "sales_manager", "user");
    });
    options.AddPolicy("ApiAdmin", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            context.User.FindAll("scp")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains("access_as_user", StringComparer.Ordinal));
        policy.RequireRole("admin");
    });
    options.AddPolicy("ApiManager", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            context.User.FindAll("scp")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains("access_as_user", StringComparer.Ordinal));
        policy.RequireRole("admin", "sales_manager");
    });
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<AppSessionStore>();
builder.Services.AddSingleton(new SqlAppDataRepository(sqlConnectionString.ConnectionString));
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://tauri.localhost", "https://tauri.localhost"];
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy => policy
        .WithOrigins(allowedOrigins)
        .WithMethods("GET", "POST", "PUT", "DELETE")
        .WithHeaders("Authorization", "Content-Type", "X-Techspire-Session"));
});

builder.Services.AddSingleton<SqlServerHealthCheck>(services => new(
    sqlConnectionString.ConnectionString,
    services.GetRequiredService<ILogger<SqlServerHealthCheck>>()));
builder.Services.AddHealthChecks()
    .AddCheck<SqlServerHealthCheck>("sqlserver");

var app = builder.Build();

app.UseCors();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
    }

    await next();
});
app.UseAuthentication();
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var isSessionManagement = path.StartsWithSegments("/api/session/start") ||
        path.StartsWithSegments("/api/session/end");
    if (!isSessionManagement &&
        path.StartsWithSegments("/api") &&
        context.User.Identity?.IsAuthenticated == true)
    {
        var sessionId = context.Request.Headers["X-Techspire-Session"].ToString();
        if (!context.RequestServices.GetRequiredService<AppSessionStore>().TryTouch(sessionId, context.User))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "session_expired" });
            return;
        }
    }

    await next();
});
app.UseAuthorization();

app.MapHealthChecks("/health/database", new HealthCheckOptions
{
    ResponseWriter = (context, report) =>
    {
        context.Response.ContentType = "application/json";
        return JsonSerializer.SerializeAsync(
            context.Response.Body,
            new { status = report.Status.ToString().ToLowerInvariant() });
    },
});

app.MapPost("/api/session/start", (ClaimsPrincipal user, AppSessionStore sessions) =>
    Results.Ok(new { sessionId = sessions.Start(user) }))
.RequireAuthorization("ApiUser");

app.MapPost("/api/session/heartbeat", () => Results.NoContent())
.RequireAuthorization("ApiUser");

app.MapPost("/api/session/end", (HttpContext context, ClaimsPrincipal user, AppSessionStore sessions) =>
{
    sessions.End(context.Request.Headers["X-Techspire-Session"].ToString(), user);
    return Results.NoContent();
})
.RequireAuthorization("ApiUser");

app.MapGet("/api/me", (ClaimsPrincipal user) => Results.Ok(new
{
    objectId = user.FindFirst("oid")?.Value,
    displayName = user.FindFirst("name")?.Value,
    userPrincipalName = user.FindFirst("preferred_username")?.Value,
    roles = user.FindAll("roles").Select(claim => claim.Value),
}))
.RequireAuthorization("ApiUser");

app.MapGet("/api/data", async (
    ClaimsPrincipal user,
    SqlAppDataRepository repository,
    CancellationToken cancellationToken) =>
{
    var objectId = user.FindFirst("oid")?.Value;
    if (string.IsNullOrWhiteSpace(objectId))
    {
        return Results.Unauthorized();
    }

    var canViewAllQuotes = user.IsInRole("admin") || user.IsInRole("sales_manager");
    var snapshot = await repository.GetSnapshotAsync(objectId, canViewAllQuotes, cancellationToken);
    return Results.Ok(new
    {
        snapshot.Initialized,
        snapshot.Counts,
        snapshot.Data,
    });
})
.RequireAuthorization("ApiUser");

app.MapGet("/api/data/status", async (
    ClaimsPrincipal user,
    SqlAppDataRepository repository,
    CancellationToken cancellationToken) =>
{
    var objectId = user.FindFirst("oid")?.Value;
    if (string.IsNullOrWhiteSpace(objectId))
    {
        return Results.Unauthorized();
    }

    var canViewAllQuotes = user.IsInRole("admin") || user.IsInRole("sales_manager");
    var status = await repository.GetStatusAsync(objectId, canViewAllQuotes, cancellationToken);
    return Results.Ok(new { status.Initialized, status.Counts });
})
.RequireAuthorization("ApiUser");

app.MapPost("/api/data/import", async (
    JsonElement snapshot,
    ClaimsPrincipal user,
    SqlAppDataRepository repository,
    CancellationToken cancellationToken) =>
{
    var objectId = user.FindFirst("oid")?.Value;
    if (string.IsNullOrWhiteSpace(objectId))
    {
        return Results.Unauthorized();
    }

    try
    {
        await repository.ImportAsync(snapshot, objectId, cancellationToken);
        return Results.NoContent();
    }
    catch (AppDataValidationException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
    catch (AppDataConflictException exception)
    {
        return Results.Conflict(new { error = exception.Message });
    }
})
.RequireAuthorization("ApiAdmin");

app.MapPut("/api/data/catalogue", async (
    JsonElement items,
    SqlAppDataRepository repository,
    CancellationToken cancellationToken) =>
{
    try
    {
        await repository.SaveCatalogueItemsAsync(items, cancellationToken);
        return Results.NoContent();
    }
    catch (AppDataValidationException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
})
.RequireAuthorization("ApiManager");

app.MapPut("/api/data/{entityType}/{id}", async (
    string entityType,
    string id,
    JsonElement item,
    ClaimsPrincipal user,
    SqlAppDataRepository repository,
    CancellationToken cancellationToken) =>
{
    var objectId = user.FindFirst("oid")?.Value;
    if (string.IsNullOrWhiteSpace(objectId))
    {
        return Results.Unauthorized();
    }

    try
    {
        await repository.SaveAsync(
            entityType,
            id,
            item,
            objectId,
            user.FindFirst("name")?.Value ?? "Unknown user",
            user.IsInRole("admin") || user.IsInRole("sales_manager"),
            user.IsInRole("admin") || user.IsInRole("sales_manager"),
            cancellationToken);
        return Results.NoContent();
    }
    catch (AppDataValidationException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
    catch (AppDataForbiddenException)
    {
        return Results.Forbid();
    }
    catch (SqlException exception) when (exception.Number is 2601 or 2627)
    {
        return Results.Conflict(new { error = "That quotation number is already in use." });
    }
})
.RequireAuthorization("ApiUser");

app.MapDelete("/api/data/quoteTemplates/{id}", async (
    string id,
    ClaimsPrincipal user,
    SqlAppDataRepository repository,
    CancellationToken cancellationToken) =>
{
    var objectId = user.FindFirst("oid")?.Value;
    if (string.IsNullOrWhiteSpace(objectId))
    {
        return Results.Unauthorized();
    }

    var deleted = await repository.DeleteQuoteTemplateAsync(
        id,
        objectId,
        user.IsInRole("admin") || user.IsInRole("sales_manager"),
        cancellationToken);
    return deleted ? Results.NoContent() : Results.NotFound();
})
.RequireAuthorization("ApiUser");

app.Run();
