using System;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Hub;

namespace AnnaHub.Core.Media
{
    public enum OutgoingMediaKind
    {
        None,
        LocalBytes,
        Base64Bytes,
        RemoteUrl,
        Other
    }

    public sealed record OutgoingMediaResolution(
        OutgoingMediaKind Kind,
        AdapterMediaResult? Media = null,
        string? RawValue = null,
        string? RawBase64 = null);

    /// <summary>
    /// Shared outgoing media resolver used by OneBot11, Teams, and Telegram adapters.
    /// Precedence:
    ///   1. Local Hub /media/{id}?token=... ref (strictly requires valid HMAC token,
    ///      rejects proxy_* cache files, traversal, missing/oversized files; never falls through).
    ///   2. data:*;base64,... or base64://... payload (decoded safely with size enforcement).
    ///   3. Remote http:// or https:// URL (left untouched unless matching allowedHubOrigin).
    /// </summary>
    public static class LocalOutgoingMediaResolver
    {
        public static bool IsLocalHubMediaCandidate(string? reference, Uri? allowedHubOrigin = null)
        {
            if (string.IsNullOrWhiteSpace(reference)) return false;
            string trimmed = reference.Trim();
            if (trimmed.StartsWith("media:", StringComparison.OrdinalIgnoreCase)) return true;
            if (MediaProxyService.IsLocalProxyEndpointPath(trimmed, allowedHubOrigin)) return true;
            return MediaProxyService.TryParseLocalMediaPathAndQuery(trimmed, allowedHubOrigin, out _, out _);
        }

        public static Task<OutgoingMediaResolution> ResolveAsync(
            HubSegmentDto seg,
            IHubMediaStore? mediaStore,
            long? maxBytes = null,
            Uri? allowedHubOrigin = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(seg);
            string source = !string.IsNullOrWhiteSpace(seg.Url) ? seg.Url.Trim() : (seg.FileId?.Trim() ?? string.Empty);
            return ResolveSourceAsync(source, seg.MimeType, seg.FileName, mediaStore, maxBytes, allowedHubOrigin, ct);
        }

        public static async Task<OutgoingMediaResolution> ResolveSourceAsync(
            string? source,
            string? declaredMimeType,
            string? fileName,
            IHubMediaStore? mediaStore,
            long? maxBytes = null,
            Uri? allowedHubOrigin = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(source))
            {
                return new OutgoingMediaResolution(OutgoingMediaKind.None);
            }

            string trimmed = source.Trim();

            // 1. Local Hub media reference (never silently fall through on failure)
            if (IsLocalHubMediaCandidate(trimmed, allowedHubOrigin))
            {
                if (trimmed.StartsWith("media:", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Unauthenticated 'media:' references are not allowed.");
                }

                if (MediaProxyService.IsLocalProxyEndpointPath(trimmed, allowedHubOrigin))
                {
                    throw new InvalidOperationException("Proxy endpoint references cannot be sent as outgoing local media.");
                }

                if (!MediaProxyService.TryParseLocalMediaPathAndQuery(trimmed, allowedHubOrigin, out string mediaId, out string? token))
                {
                    throw new InvalidOperationException("Invalid local media reference.");
                }

                if (mediaId.Contains('/', StringComparison.Ordinal) ||
                    mediaId.Contains('\\', StringComparison.Ordinal) ||
                    !MediaProxyService.IsSafeMediaId(mediaId))
                {
                    throw new InvalidOperationException("Invalid local media identifier.");
                }

                if (MediaProxyService.IsProxyCacheFile(mediaId))
                {
                    throw new InvalidOperationException("Proxy cache files cannot be sent as outgoing local media.");
                }

                if (mediaStore == null)
                {
                    throw new InvalidOperationException("Local media store is not configured.");
                }

                if (string.IsNullOrWhiteSpace(token) || !mediaStore.ValidateToken(mediaId, token))
                {
                    throw new InvalidOperationException("Local media reference is missing a valid HMAC token.");
                }

                long effectiveMax = maxBytes ?? mediaStore.MaxOutgoingReadBytes;
                AdapterMediaResult? cached;
                try
                {
                    cached = await mediaStore.ReadCachedMediaAsync(mediaId, effectiveMax, ct).ConfigureAwait(false);
                }
                catch (MediaValidationException ex)
                {
                    throw new InvalidOperationException(ex.Message, ex);
                }

                if (cached == null || cached.Data.Length == 0)
                {
                    throw new InvalidOperationException($"Cached local media '{mediaId}' was not found.");
                }

                return new OutgoingMediaResolution(
                    OutgoingMediaKind.LocalBytes,
                    Media: cached,
                    RawBase64: Convert.ToBase64String(cached.Data));
            }

            // 2. Inline base64 payloads
            if (trimmed.StartsWith("base64://", StringComparison.OrdinalIgnoreCase))
            {
                string rawB64 = trimmed.Substring("base64://".Length);
                byte[] data = DecodeBase64WithCap(rawB64, maxBytes ?? mediaStore?.MaxOutgoingReadBytes, "base64://");
                string mime = !string.IsNullOrWhiteSpace(declaredMimeType) ? declaredMimeType! : "application/octet-stream";
                return new OutgoingMediaResolution(
                    OutgoingMediaKind.Base64Bytes,
                    Media: new AdapterMediaResult(data, mime, fileName),
                    RawBase64: Convert.ToBase64String(data));
            }

            if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = trimmed.IndexOf(',');
                if (comma <= 0)
                {
                    throw new InvalidOperationException("Malformed data: URI payload.");
                }

                string meta = trimmed.Substring(5, comma - 5);
                if (!meta.Contains(";base64", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Unsupported data: URI encoding; expected base64.");
                }

                string mime = meta.Split(';')[0].Trim();
                if (string.IsNullOrWhiteSpace(mime))
                {
                    mime = !string.IsNullOrWhiteSpace(declaredMimeType) ? declaredMimeType! : "application/octet-stream";
                }

                string rawB64 = trimmed.Substring(comma + 1);
                byte[] data = DecodeBase64WithCap(rawB64, maxBytes ?? mediaStore?.MaxOutgoingReadBytes, "data:");
                return new OutgoingMediaResolution(
                    OutgoingMediaKind.Base64Bytes,
                    Media: new AdapterMediaResult(data, mime, fileName),
                    RawBase64: Convert.ToBase64String(data));
            }

            // 3. Remote http/https URL (not matching allowedHubOrigin)
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return new OutgoingMediaResolution(OutgoingMediaKind.RemoteUrl, RawValue: trimmed);
            }

            return new OutgoingMediaResolution(OutgoingMediaKind.Other, RawValue: trimmed);
        }

        private static byte[] DecodeBase64WithCap(string rawBase64, long? maxBytes, string schemeLabel)
        {
            if (string.IsNullOrWhiteSpace(rawBase64))
            {
                throw new InvalidOperationException($"Empty {schemeLabel} media payload.");
            }

            // Fast upper-bound rejection before allocating decoded buffer.
            if (maxBytes.HasValue && maxBytes.Value > 0)
            {
                long approxMaxEncodedChars = ((maxBytes.Value + 2) / 3) * 4 + 1024;
                if (rawBase64.Length > approxMaxEncodedChars)
                {
                    throw new InvalidOperationException($"Inline {schemeLabel} media payload exceeds maximum allowed size of {maxBytes.Value} bytes.");
                }
            }

            byte[] data;
            try
            {
                data = Convert.FromBase64String(rawBase64);
            }
            catch (FormatException ex)
            {
                throw new InvalidOperationException($"Malformed {schemeLabel} base64 media payload.", ex);
            }

            if (maxBytes.HasValue && maxBytes.Value > 0 && data.Length > maxBytes.Value)
            {
                throw new InvalidOperationException($"Inline {schemeLabel} media payload exceeds maximum allowed size of {maxBytes.Value} bytes.");
            }

            return data;
        }
    }
}
