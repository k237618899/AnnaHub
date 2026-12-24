using System;
using System.Text.Json.Serialization;
using AnnaHub.Server.Push;
using AnnaHub.Server.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;

namespace AnnaHub.Server.Endpoints
{
    public static class WebPushEndpoints
    {
        public sealed record PushKeysDto(string? P256dh, string? Auth);
        public sealed record PushSubscribeRequest(
            string? Endpoint,
            PushKeysDto? Keys,
            [property: JsonPropertyName("mute_groups")] bool? MuteGroups = null);
        public sealed record PushPreferencesRequest(
            string? Endpoint,
            [property: JsonPropertyName("mute_groups")] bool MuteGroups);
        public sealed record PushUnsubscribeRequest(string? Endpoint);

        public static IEndpointRouteBuilder MapWebPushEndpoints(this IEndpointRouteBuilder endpoints)
        {
            endpoints.MapGet("/web/api/push/public-key", (
                HttpContext context,
                WebPushService pushService,
                IConfiguration config) =>
            {
                if (!MediaAccessAuth.IsClientTokenConfigured(config))
                {
                    return Results.Json(new { error = "Push is disabled: ANNAHUB_CLIENT_TOKEN is not configured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (!MediaAccessAuth.HasValidClientAccess(context, config))
                {
                    return Results.Json(new { error = "Valid Hub client token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                return Results.Ok(new
                {
                    enabled = true,
                    public_key = pushService.PublicKey
                });
            });

            endpoints.MapPost("/web/api/push/subscribe", async (
                PushSubscribeRequest req,
                HttpContext context,
                WebPushService pushService,
                IConfiguration config) =>
            {
                if (!MediaAccessAuth.IsClientTokenConfigured(config))
                {
                    return Results.Json(new { error = "Push is disabled: ANNAHUB_CLIENT_TOKEN is not configured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (!MediaAccessAuth.HasValidClientAccess(context, config))
                {
                    return Results.Json(new { error = "Valid Hub client token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                if (string.IsNullOrWhiteSpace(req.Endpoint) ||
                    req.Keys == null ||
                    string.IsNullOrWhiteSpace(req.Keys.P256dh) ||
                    string.IsNullOrWhiteSpace(req.Keys.Auth))
                {
                    return Results.BadRequest(new { error = "Invalid push subscription payload" });
                }

                if (!Uri.TryCreate(req.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                {
                    return Results.BadRequest(new { error = "Push endpoint must be a valid https:// URL" });
                }

                string userAgent = context.Request.Headers.UserAgent.ToString();
                if (userAgent.Length > 256) userAgent = userAgent.Substring(0, 256);

                await pushService.SaveSubscriptionAsync(
                    req.Endpoint.Trim(),
                    req.Keys.P256dh.Trim(),
                    req.Keys.Auth.Trim(),
                    userAgent,
                    req.MuteGroups ?? false,
                    context.RequestAborted).ConfigureAwait(false);

                return Results.Ok(new { ok = true });
            });

            endpoints.MapPost("/web/api/push/preferences", async (
                PushPreferencesRequest req,
                HttpContext context,
                WebPushService pushService,
                IConfiguration config) =>
            {
                if (!MediaAccessAuth.IsClientTokenConfigured(config))
                {
                    return Results.Json(new { error = "Push is disabled: ANNAHUB_CLIENT_TOKEN is not configured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (!MediaAccessAuth.HasValidClientAccess(context, config))
                {
                    return Results.Json(new { error = "Valid Hub client token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }
                if (string.IsNullOrWhiteSpace(req.Endpoint))
                {
                    return Results.BadRequest(new { error = "Invalid push endpoint" });
                }

                await pushService.UpdateSubscriptionPreferencesAsync(
                    req.Endpoint.Trim(),
                    req.MuteGroups,
                    context.RequestAborted).ConfigureAwait(false);

                return Results.Ok(new { ok = true });
            });

            endpoints.MapPost("/web/api/push/unsubscribe", async (
                PushUnsubscribeRequest req,
                HttpContext context,
                WebPushService pushService,
                IConfiguration config) =>
            {
                if (!MediaAccessAuth.IsClientTokenConfigured(config))
                {
                    return Results.Json(new { error = "Push is disabled: ANNAHUB_CLIENT_TOKEN is not configured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (!MediaAccessAuth.HasValidClientAccess(context, config))
                {
                    return Results.Json(new { error = "Valid Hub client token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                if (!string.IsNullOrWhiteSpace(req.Endpoint))
                {
                    await pushService.RemoveSubscriptionAsync(req.Endpoint.Trim(), context.RequestAborted).ConfigureAwait(false);
                }

                return Results.Ok(new { ok = true });
            });

            return endpoints;
        }
    }
}
