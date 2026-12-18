using System.IO;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using AnnaHub.Core.Storage;
using AnnaHub.Server.Endpoints;
using Microsoft.Extensions.Configuration;

var builder = WebApplication.CreateBuilder(args);

string? pgConn = builder.Configuration.GetConnectionString("Postgres")
    ?? Environment.GetEnvironmentVariable("ANNAHUB_PG_CONN")
    ?? "Host=localhost;Port=5432;Database=annahub;Username=annahub;Password=annahub";

builder.Services.AddSingleton<IHubRepository>(_ => new PgHubRepository(pgConn));
builder.Services.AddSingleton<HubRouterService>();
builder.Services.AddSingleton<SidecarAdapterHost>();
builder.Services.AddSingleton(_ => new MediaProxyService(
    Path.Combine(builder.Environment.ContentRootPath, "media-cache"),
    builder.Configuration["Hub:MediaSecret"]));

var app = builder.Build();

app.UseWebSockets();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Map("/ws", (HttpContext ctx, HubRouterService router, IConfiguration cfg) =>
    HubWebSocketMiddleware.HandleClientWebSocketAsync(ctx, router, cfg));

app.Map("/internal/adapter", (HttpContext ctx, SidecarAdapterHost host, IConfiguration cfg) =>
    HubWebSocketMiddleware.HandleAdapterWebSocketAsync(ctx, host, cfg));

app.MapMediaEndpoints();

app.Run();
