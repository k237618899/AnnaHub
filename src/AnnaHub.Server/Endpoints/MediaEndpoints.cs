using System;
using System.Threading.Tasks;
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
                MediaProxyService mediaService) =>
            {
                string? rawUrl = context.Request.Query["url"].ToString();
                if (string.IsNullOrWhiteSpace(rawUrl))
                {
                    return Results.BadRequest(new { error = "url query parameter is required" });
                }

                int? width = int.TryParse(context.Request.Query["w"].ToString(), out int w) ? w : null;
                var result = await mediaService.ProxyExternalMediaAsync(kind, rawUrl, width, context.RequestAborted).ConfigureAwait(false);
                if (result == null)
                {
                    return Results.NotFound();
                }

                return Results.File(result.FilePath, result.MimeType, enableRangeProcessing: true);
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
