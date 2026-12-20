using System;
using System.Threading.Tasks;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AnnaHub.Server.Endpoints
{
    public static class MediaEndpoints
    {
        public static IEndpointRouteBuilder MapMediaEndpoints(this IEndpointRouteBuilder endpoints)
        {
            endpoints.MapGet("/media/proxy/{kind}", async (
                string kind,
                HttpContext context,
                MediaProxyService mediaService,
                HubRouterService router) =>
            {
                string? rawUrl = context.Request.Query["url"].ToString();
                if (string.IsNullOrWhiteSpace(rawUrl))
                {
                    return Results.BadRequest(new { error = "url query parameter is required" });
                }

                int? width = int.TryParse(context.Request.Query["w"].ToString(), out int w) ? w : null;
                if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var rawUri) &&
                    rawUri.AbsolutePath.StartsWith("/media/", StringComparison.OrdinalIgnoreCase) &&
                    !rawUri.AbsolutePath.StartsWith("/media/proxy/", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(rawUri.Host, context.Request.Host.Host, StringComparison.OrdinalIgnoreCase))
                {
                    string localMediaId = rawUri.AbsolutePath.Substring("/media/".Length).Trim('/');
                    var localRes = await mediaService.GetMediaAsync(localMediaId, thumb: string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase) && width.HasValue, width: width, transcode: string.Equals(kind, "video", StringComparison.OrdinalIgnoreCase) ? "mp4" : null, ct: context.RequestAborted).ConfigureAwait(false);
                    if (localRes == null)
                    {
                        return Results.NotFound(new { error = "Local cached media not found" });
                    }
                    return Results.File(localRes.FilePath, localRes.MimeType, enableRangeProcessing: true);
                }

                var result = await mediaService.ProxyExternalMediaAsync(kind, rawUrl, width, context.RequestAborted).ConfigureAwait(false);
                if (result.File == null && result.NeedsRefresh)
                {
                    string? platform = context.Request.Query["platform"].ToString();
                    string? chatId = context.Request.Query["chat_id"].ToString();
                    string? msgId = context.Request.Query["msg_id"].ToString();
                    string? fileId = context.Request.Query["file_id"].ToString();
                    if (!string.IsNullOrWhiteSpace(msgId) || !string.IsNullOrWhiteSpace(fileId))
                    {
                        string? freshUrl = await router.RefreshMediaUrlAsync(platform, chatId, msgId, fileId, kind, context.RequestAborted).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(freshUrl) && !string.Equals(freshUrl, rawUrl, StringComparison.Ordinal))
                        {
                            result = await mediaService.ProxyExternalMediaAsync(kind, freshUrl, width, context.RequestAborted).ConfigureAwait(false);
                        }
                    }
                }

                if (result.File == null)
                {
                    int statusCode = result.UpstreamStatusCode is 400 or 403 or 404 or 410 ? 502 : (result.UpstreamStatusCode > 0 ? 502 : 404);
                    return Results.Json(new { error = result.Error ?? "Media proxy failed" }, statusCode: statusCode);
                }

                return Results.File(result.File.FilePath, result.File.MimeType, enableRangeProcessing: true);
            });

            endpoints.MapGet("/media/{mediaId}", async (
                string mediaId,
                HttpContext context,
                MediaProxyService mediaService) =>
            {
                string? token = context.Request.Query["token"].ToString();
                if (!string.IsNullOrEmpty(token) && !mediaService.ValidateToken(mediaId, token))
                {
                    return Results.Unauthorized();
                }

                bool thumb = context.Request.Query["thumb"].ToString() == "1";
                int? width = int.TryParse(context.Request.Query["w"].ToString(), out int w) ? w : null;
                string? transcode = context.Request.Query["transcode"].ToString();

                var result = await mediaService.GetMediaAsync(mediaId, thumb, width, transcode, context.RequestAborted).ConfigureAwait(false);
                if (result == null)
                {
                    return Results.NotFound();
                }

                return Results.File(result.FilePath, result.MimeType, enableRangeProcessing: true);
            });

            endpoints.MapPost("/media/upload", async (
                HttpContext context,
                MediaProxyService mediaService) =>
            {
                if (context.Request.HasFormContentType)
                {
                    var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
                    var file = form.Files.Count > 0 ? form.Files[0] : null;
                    if (file == null)
                    {
                        return Results.BadRequest(new { error = "No file uploaded" });
                    }

                    await using var stream = file.OpenReadStream();
                    var (mediaId, url) = await mediaService.SaveUploadAsync(stream, file.FileName, file.ContentType, context.RequestAborted).ConfigureAwait(false);
                    return Results.Ok(new { media_id = mediaId, url });
                }

                string? fileName = context.Request.Headers["X-File-Name"].ToString();
                var (id, mediaUrl) = await mediaService.SaveUploadAsync(
                    context.Request.Body,
                    string.IsNullOrWhiteSpace(fileName) ? "upload.bin" : fileName,
                    context.Request.ContentType,
                    context.RequestAborted).ConfigureAwait(false);

                return Results.Ok(new { media_id = id, url = mediaUrl });
            });

            return endpoints;
        }
    }
}
