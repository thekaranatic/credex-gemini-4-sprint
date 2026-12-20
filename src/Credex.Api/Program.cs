using Credex.Api.Data;
using Credex.Api.Services;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var rawConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection") is { Length: > 0 } envConn
    ? envConn
    : Environment.GetEnvironmentVariable("DATABASE_URL") is { Length: > 0 } dbUrl
        ? dbUrl
        : builder.Configuration.GetConnectionString("DefaultConnection")
            ?? "Host=localhost;Port=5432;Database=credex;Username=credex;Password=credex_dev";
var connectionString = NormalizePostgresConnectionString(rawConnectionString);

builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddDbContext<CredexDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddScoped<DeterministicRiskEngine>();
builder.Services.AddScoped<GeminiRiskService>();

var app = builder.Build();

// Ensure Postgres schema exists on startup (non-fatal log if DB isn't booted yet)
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var db = scope.ServiceProvider.GetRequiredService<CredexDbContext>();
    try
    {
        db.Database.EnsureCreated();
        logger.LogInformation("PostgreSQL database schema verified.");
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "PostgreSQL is not reachable at startup. Start Postgres before calling /api/risk/* endpoints.");
    }
}

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var feature = context.Features.Get<IExceptionHandlerFeature>();
        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        if (feature?.Error is not null)
        {
            logger.LogError(feature.Error, "Unhandled exception while processing {Path}", context.Request.Path);
        }

        context.Response.ContentType = "application/json";

        if (feature?.Error is GeminiNotConfiguredException notConfigured)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = notConfigured.Message });
            return;
        }

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "An unexpected error occurred while processing the request."
        });
    });
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
else
{
    app.UseHttpsRedirection();
}

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", async (CredexDbContext db, CancellationToken ct) =>
{
    var dbOk = false;
    try
    {
        dbOk = await db.Database.CanConnectAsync(ct);
    }
    catch
    {
        dbOk = false;
    }

    var geminiConfigured = !string.IsNullOrWhiteSpace(
        app.Configuration["Gemini:ApiKey"] ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY"));

    return Results.Ok(new
    {
        status = dbOk ? "healthy" : "degraded",
        database = dbOk ? "connected" : "unreachable",
        geminiConfigured,
        timestampUtc = DateTimeOffset.UtcNow
    });
});

app.MapControllers();

// SPA fallback for client-side routes
app.MapFallbackToFile("index.html");

app.Run();

static string NormalizePostgresConnectionString(string input)
{
    var trimmed = input.Trim();
    if (!trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
        !trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
    {
        return trimmed;
    }

    var uri = new Uri(trimmed);
    var userInfo = uri.UserInfo.Split(':', 2);
    var username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : string.Empty;
    var password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : string.Empty;

    var csb = new NpgsqlConnectionStringBuilder
    {
        Host = uri.Host,
        Port = uri.Port > 0 ? uri.Port : 5432,
        Database = uri.AbsolutePath.TrimStart('/'),
        Username = username,
        Password = password,
        SslMode = SslMode.Require
    };

    return csb.ConnectionString;
}
