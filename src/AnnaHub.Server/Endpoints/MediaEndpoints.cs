using System;
using System.Threading.Tasks;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using AnnaHub.Server.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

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
                HubRouterService router,
                IConfiguration config) =>
            {
                if (!MediaAccessAuth.IsClientTokenConfigured(config))
                {
                    return Results.Json(new { error = "Media access is disabled: Hub:ClientToken / ANNAHUB_CLIENT_TOKEN is not configured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (!MediaAccessAuth.HasValidClientAccess(context, config))
                {
                    return Results.Json(new { error = "Valid Hub client token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }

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
                    string localMediaId = Uri.UnescapeDataString(rawUri.AbsolutePath.Substring("/media/".Length).Trim('/'));
                    string? localToken = QueryHelpers.ParseQuery(rawUri.Query)["token"].ToString();
                    if (string.IsNullOrEmpty(localToken) || !mediaService.ValidateToken(localMediaId, localToken))
                    {
                        return Results.Json(new { error = "Local media requires a valid media token" }, statusCode: StatusCodes.Status401Unauthorized);
                    }

                    var localRes = await mediaService.GetMediaAsync(localMediaId, thumb: string.Equals(kind, "image", StringComparison.OrdinalIgnoreCase) && width.HasValue, width: width, transcode: string.Equals(kind, "video", StringComparison.OrdinalIgnoreCase) ? "mp4" : null, ct: context.RequestAborted).ConfigureAwait(false);
                    if (localRes == null)
                    {
                        return Results.NotFound(new { error = "Local cached media not found" });
                    }
                    return Results.File(localRes.FilePath, localRes.MimeType, enableRangeProcessing: true);
                }

                var result = await mediaService.ProxyExternalMediaAsync(kind, rawUrl, width, context.RequestAborted).ConfigureAwait(false);
                if (result.File == null && result.NeedsRefresh && !result.Rejected)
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
                    int statusCode = result.Rejected
                        ? StatusCodes.Status400BadRequest
                        : (result.UpstreamStatusCode > 0 ? StatusCodes.Status502BadGateway : StatusCodes.Status404NotFound);
                    return Results.Json(new { error = result.Error ?? "Media proxy failed" }, statusCode: statusCode);
                }

                return Results.File(result.File.FilePath, result.File.MimeType, enableRangeProcessing: true);
            });

            endpoints.MapGet("/media/{mediaId}", async (
                string mediaId,
                HttpContext context,
                MediaProxyService mediaService,
                IConfiguration config) =>
            {
                bool clientConfigured = MediaAccessAuth.IsClientTokenConfigured(config);
                bool adapterConfigured = MediaAccessAuth.IsAdapterTokenConfigured(config);
                if (!clientConfigured && !adapterConfigured)
                {
                    return Results.Json(new { error = "Media access is disabled: neither Hub:ClientToken/ANNAHUB_CLIENT_TOKEN nor Hub:AdapterToken/ANNAHUB_ADAPTER_TOKEN is configured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                bool clientAuthorized = clientConfigured && MediaAccessAuth.HasValidClientAccess(context, config);
                bool adapterAuthorized = adapterConfigured && MediaAccessAuth.HasValidAdapterAccess(context, config);
                if (!clientAuthorized && !adapterAuthorized)
                {
                    return Results.Json(new { error = "Valid Hub client or adapter token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                string? token = context.Request.Query["token"].ToString();
                if (string.IsNullOrEmpty(token) || !mediaService.ValidateToken(mediaId, token))
                {
                    return Results.Json(new { error = "Valid media token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                bool thumb = context.Request.Query["thumb"].ToString() == "1";
                int? width = int.TryParse(context.Request.Query["w"], out int w) ? w : null;
                string? transcode = context.Request.Query["transcode"].ToString();

                var result = await mediaService.GetMediaAsync(mediaId, thumb, width, transcode, context.RequestAborted).ConfigureAwait(false);
                if (result == null)
                {
                    return Results.NotFound();
                }

                bool isPersistentAvatar = mediaId.StartsWith("avatar_", StringComparison.OrdinalIgnoreCase);
                context.Response.Headers.CacheControl = isPersistentAvatar
                    ? "private, max-age=604800, immutable"
                    : "private, max-age=86400";
                string? rawName = context.Request.Query["name"].ToString();
                string? downloadName = null;
                if (!string.IsNullOrWhiteSpace(rawName))
                {
                    var cleaned = Path.GetFileName(rawName.Trim());
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        downloadName = cleaned;
                    }
                }
                return Results.File(result.FilePath, result.MimeType, fileDownloadName: downloadName, enableRangeProcessing: true);
            });

            endpoints.MapPost("/media/upload", async (
                HttpContext context,
                MediaProxyService mediaService,
                IConfiguration config) =>
            {
                if (!MediaAccessAuth.IsAdapterTokenConfigured(config))
                {
                    return Results.Json(new { error = "Uploads are disabled: Hub:AdapterToken / ANNAHUB_ADAPTER_TOKEN is not configured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (!MediaAccessAuth.HasValidAdapterAccess(context, config))
                {
                    return Results.Json(new { error = "Valid adapter token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                return await HandleUploadAsync(context, mediaService, mediaService.MaxUploadBytes, allowPersistent: true).ConfigureAwait(false);
            });

            endpoints.MapPost("/media/client-upload", async (
                HttpContext context,
                MediaProxyService mediaService,
                IConfiguration config) =>
            {
                if (!MediaAccessAuth.IsClientTokenConfigured(config))
                {
                    return Results.Json(new { error = "Client uploads are disabled: Hub:ClientToken / ANNAHUB_CLIENT_TOKEN is not configured" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (!MediaAccessAuth.HasValidClientAccess(context, config))
                {
                    return Results.Json(new { error = "Valid Hub client token is required" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                return await HandleUploadAsync(context, mediaService, mediaService.MaxClientUploadBytes, allowPersistent: false).ConfigureAwait(false);
            });

            return endpoints;
        }

        private static bool IsPersistentAvatarUpload(string? fileName, string? mimeType, HttpContext context, bool allowPersistent)
        {
            if (!allowPersistent) return false;
            if (string.Equals(context.Request.Query["persistent"].ToString(), "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(fileName) &&
                fileName.StartsWith("avatar", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(mimeType) &&
                mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private static async Task<IResult> HandleUploadAsync(
            HttpContext context,
            MediaProxyService mediaService,
            long maxBytes,
            bool allowPersistent)
        {
            // Allow a small margin for multipart boundaries/headers, but refuse
            // obviously oversized or unbounded multipart bodies before buffering.
            const long multipartOverheadAllowance = 1024 * 1024;
            if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value > maxBytes + multipartOverheadAllowance)
            {
                return Results.Json(new { error = "Upload exceeds the configured size limit" }, statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            try
            {
                if (context.Request.HasFormContentType)
                {
                    if (!context.Request.ContentLength.HasValue)
                    {
                        return Results.Json(new { error = "Multipart upload requires a Content-Length header" }, statusCode: StatusCodes.Status411LengthRequired);
                    }

                    var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
                    var file = form.Files.Count > 0 ? form.Files[0] : null;
                    if (file == null)
                    {
                        return Results.BadRequest(new { error = "No file uploaded" });
                    }

                    string declaredMime = file.ContentType;
                    if (MediaFileInspector.IsGenericBinaryMime(declaredMime))
                    {
                        string headerMime = context.Request.Headers["X-Mime-Type"].ToString();
                        if (!string.IsNullOrWhiteSpace(headerMime)) declaredMime = headerMime;
                    }

                    await using var stream = file.OpenReadStream();
                    bool persistent = IsPersistentAvatarUpload(file.FileName, declaredMime, context, allowPersistent);
                    var (mediaId, url) = await mediaService.SaveUploadAsync(
                        stream,
                        file.FileName,
                        declaredMime,
                        context.RequestAborted,
                        maxBytesOverride: maxBytes,
                        persistent: persistent).ConfigureAwait(false);
                    return Results.Ok(new { media_id = mediaId, url });
                }

                string? fileName = context.Request.Headers["X-File-Name"].ToString();
                string effectiveName = string.IsNullOrWhiteSpace(fileName) ? "upload.bin" : fileName;
                bool bodyPersistent = IsPersistentAvatarUpload(effectiveName, context.Request.ContentType, context, allowPersistent);
                var (id, mediaUrl) = await mediaService.SaveUploadAsync(
                    context.Request.Body,
                    effectiveName,
                    context.Request.ContentType,
                    context.RequestAborted,
                    maxBytesOverride: maxBytes,
                    persistent: bodyPersistent).ConfigureAwait(false);

                return Results.Ok(new { media_id = id, url = mediaUrl });
            }
            catch (MediaValidationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: ex.TooLarge ? StatusCodes.Status413PayloadTooLarge : StatusCodes.Status400BadRequest);
            }
            catch (InvalidDataException)
            {
                return Results.BadRequest(new { error = "Malformed upload payload" });
            }
            catch (BadHttpRequestException)
            {
                return Results.BadRequest(new { error = "Malformed upload request" });
            }
        }
    }
}
