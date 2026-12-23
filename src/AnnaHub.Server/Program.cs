using System;
using System.IO;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using AnnaHub.Core.Storage;
using AnnaHub.Server.Endpoints;
using AnnaHub.Server.Push;
using AnnaHub.Server.Security;
using Microsoft.Extensions.Configuration;

var builder = WebApplication.CreateBuilder(args);

string? pgConn = builder.Configuration.GetConnectionString("Postgres")
    ?? Environment.GetEnvironmentVariable("ANNAHUB_PG_CONN")
    ?? Environment.GetEnvironmentVariable("DATABASE_URL");

string effectivePgConn = pgConn
    ?? "Host=localhost;Port=5432;Database=annahub;Username=annahub;Password=annahub";

string secretKey = builder.Configuration["Hub:SecretKey"]
    ?? Environment.GetEnvironmentVariable("ANNAHUB_SECRET_KEY")
    ?? "annahub-dev-secret-key-change-me";

builder.Services.AddSingleton(_ => Npgsql.NpgsqlDataSource.Create(effectivePgConn));
builder.Services.AddSingleton<IHubRepository>(sp => new PgHubRepository(sp.GetRequiredService<Npgsql.NpgsqlDataSource>()));
builder.Services.AddSingleton(_ => new SecretBox(secretKey));
builder.Services.AddSingleton(sp => new AdminAuthService(
    sp.GetRequiredService<IHubRepository>(),
    builder.Configuration["Hub:SessionSecret"],
    builder.Configuration["Hub:AdminPassword"]));
builder.Services.AddSingleton<HubRouterService>();
builder.Services.AddSingleton<SidecarAdapterHost>();
string? mediaSecret = builder.Configuration["Hub:MediaSecret"]
    ?? Environment.GetEnvironmentVariable("ANNAHUB_MEDIA_SECRET");
builder.Services.AddSingleton(_ => new MediaProxyService(
    Path.Combine(builder.Environment.ContentRootPath, "media-cache"),
    mediaSecret,
    MediaProxyOptions.FromEnvironment()));
builder.Services.AddSingleton<IHubMediaStore>(sp => sp.GetRequiredService<MediaProxyService>());
builder.Services.AddSingleton(sp => new WebPushService(
    sp.GetRequiredService<Npgsql.NpgsqlDataSource>(),
    Path.Combine(builder.Environment.ContentRootPath, "media-cache"),
    sp.GetRequiredService<ILogger<WebPushService>>()));

var app = builder.Build();

if (!string.IsNullOrWhiteSpace(pgConn))
{
    var repo = app.Services.GetRequiredService<IHubRepository>();
    await repo.InitializeAsync();

    var router = app.Services.GetRequiredService<HubRouterService>();
    var pushService = app.Services.GetRequiredService<WebPushService>();
    router.IncomingMessagePersisted += pushService.EnqueueIncomingMessagePush;
    var secretBox = app.Services.GetRequiredService<SecretBox>();
    var mediaProxy = app.Services.GetRequiredService<MediaProxyService>();
    var mediaStore = app.Services.GetRequiredService<IHubMediaStore>();
    var configs = await repo.GetAdapterConfigsAsync();
    foreach (var cfg in configs)
    {
        if (!cfg.Enabled) continue;
        try
        {
            string rawJson = secretBox.Decrypt(cfg.ConfigJsonEncrypted);
            var adapter = AdminEndpoints.CreateBuiltInAdapter(cfg.Platform, rawJson, repo, mediaStore, mediaProxy);
            if (adapter != null)
            {
                router.RegisterAdapter(adapter);
                _ = adapter.StartAsync(app.Lifetime.ApplicationStopping);
            }
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Failed to start configured adapter {Platform}", cfg.Platform);
        }
    }
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseWebSockets();

app.MapGet("/", () => Results.Redirect("/setup/"));
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Map("/ws", (HttpContext ctx, HubRouterService router, IConfiguration cfg) =>
    HubWebSocketMiddleware.HandleClientWebSocketAsync(ctx, router, cfg));

app.Map("/internal/adapter", (HttpContext ctx, SidecarAdapterHost host, IConfiguration cfg) =>
    HubWebSocketMiddleware.HandleAdapterWebSocketAsync(ctx, host, cfg));

app.MapMediaEndpoints();
app.MapWebPushEndpoints();
app.MapAdminEndpoints();
app.MapFallbackToFile("/setup/{*path:nonfile}", "setup/index.html");
app.MapFallbackToFile("/web/{*path:nonfile}", "web/index.html");

app.Run();
