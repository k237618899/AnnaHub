using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Core.Hub;

namespace AnnaHub.Core.Media
{
    public interface IHubMediaStore
    {
        long MaxOutgoingReadBytes { get; }
        bool ValidateToken(string mediaId, string? token);
        Task<AdapterMediaResult?> ReadCachedMediaAsync(string mediaId, CancellationToken ct = default)
            => ReadCachedMediaAsync(mediaId, MaxOutgoingReadBytes, ct);
        Task<AdapterMediaResult?> ReadCachedMediaAsync(string mediaId, long maxBytes, CancellationToken ct = default);
    }

    public sealed record MediaFileResult(string FilePath, string MimeType);

    public sealed record MediaProxyResult(
        MediaFileResult? File,
        bool NeedsRefresh = false,
        int UpstreamStatusCode = 0,
        string? Error = null,
        bool Rejected = false);

    public sealed class MediaProxyService : IHubMediaStore
    {
        private readonly string _cacheDir;
        private readonly byte[] _hmacKey;
        private readonly HttpClient _httpClient;
        private readonly MediaProxyOptions _options;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _hwProbeLock = new(1, 1);
        private readonly long _maxCacheBytes;
        private readonly TimeSpan _cacheTtl;
        private readonly string _hwAccelMode;
        private bool? _nvencAvailable;
        private long _lastCleanupTicks;

        public MediaProxyService(string cacheDir, string? signingSecret = null, MediaProxyOptions? options = null)
        {
            _cacheDir = cacheDir ?? throw new ArgumentNullException(nameof(cacheDir));
            Directory.CreateDirectory(_cacheDir);
            _hmacKey = LoadOrCreateSigningKey(_cacheDir, signingSecret);
            _options = options ?? MediaProxyOptions.FromEnvironment();

            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectCallback = async (ctx, cancellationToken) =>
                {
                    string host = ctx.DnsEndPoint.Host;
                    int port = ctx.DnsEndPoint.Port;
                    if (_options.AllowedPorts != null && !_options.AllowedPorts.Contains(port))
                    {
                        throw new MediaUrlRejectedException($"Port {port} is not allowed");
                    }

                    IPAddress[] addresses;
                    if (IPAddress.TryParse(host, out var literal))
                    {
                        addresses = new[] { literal };
                    }
                    else
                    {
                        addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
                    }

                    Exception? lastError = null;
                    foreach (var address in addresses)
                    {
                        if (!_options.AllowPrivateNetworks && !MediaUrlGuard.IsAllowedAddress(address))
                        {
                            lastError = new MediaUrlRejectedException("Upstream host resolved to a private or reserved address");
                            continue;
                        }

                        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                        {
                            NoDelay = true
                        };
                        try
                        {
                            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            socket.Dispose();
                            lastError = ex;
                        }
                    }

                    throw lastError ?? new HttpRequestException("Upstream host has no allowed address");
                }
            };
            _httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(120) };

            int maxMb = int.TryParse(Environment.GetEnvironmentVariable("ANNAHUB_MEDIA_CACHE_MAX_MB"), out int parsedMb) && parsedMb > 0
                ? parsedMb
                : 1536;
            int ttlHours = int.TryParse(Environment.GetEnvironmentVariable("ANNAHUB_MEDIA_CACHE_TTL_HOURS"), out int parsedTtl) && parsedTtl > 0
                ? parsedTtl
                : 72;
            _maxCacheBytes = maxMb * 1024L * 1024L;
            _cacheTtl = TimeSpan.FromHours(ttlHours);
            _hwAccelMode = (Environment.GetEnvironmentVariable("ANNAHUB_HWACCEL") ?? "auto").Trim().ToLowerInvariant();
            MaybeCleanupCache(force: true);
        }

        public long MaxUploadBytes => _options.MaxUploadBytes;

        public long MaxClientUploadBytes => _options.MaxClientUploadBytes;

        public long MaxOutgoingReadBytes => _options.MaxClientUploadBytes;

        private static byte[] LoadOrCreateSigningKey(string cacheDir, string? signingSecret)
        {
            if (!string.IsNullOrWhiteSpace(signingSecret))
            {
                return SHA256.HashData(Encoding.UTF8.GetBytes(signingSecret));
            }

            // No hard-coded fallback secret: generate a random key on first use and
            // persist it next to the cache so previously issued media URLs stay valid
            // across restarts. Production multi-instance deployments should set
            // ANNAHUB_MEDIA_SECRET explicitly.
            string keyPath = Path.Combine(cacheDir, ".media-signing-key");
            if (File.Exists(keyPath))
            {
                return ReadSigningKey(keyPath);
            }

            byte[] generated = RandomNumberGenerator.GetBytes(32);
            try
            {
                using (var fs = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] text = Encoding.ASCII.GetBytes(Convert.ToHexString(generated));
                    fs.Write(text, 0, text.Length);
                    fs.Flush(true);
                }
                if (!OperatingSystem.IsWindows())
                {
                    try { File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
                }
                return generated;
            }
            catch (IOException) when (File.Exists(keyPath))
            {
                return ReadSigningKey(keyPath);
            }
        }

        private static byte[] ReadSigningKey(string keyPath)
        {
            string text = File.ReadAllText(keyPath).Trim();
            byte[]? key = null;
            try { key = Convert.FromHexString(text); } catch (FormatException) { }
            if (key == null || key.Length < 32)
            {
                throw new InvalidOperationException("Media signing key file is invalid: " + keyPath);
            }
            return key;
        }

        public string CreateToken(string mediaId)
        {
            byte[] mac = HMACSHA256.HashData(_hmacKey, Encoding.UTF8.GetBytes(mediaId));
            return Convert.ToHexString(mac).ToLowerInvariant();
        }

        public bool ValidateToken(string mediaId, string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return false;
            string expected = CreateToken(mediaId);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expected),
                Encoding.UTF8.GetBytes(token.ToLowerInvariant()));
        }

        public bool CachedFileExists(string? urlOrMediaId)
        {
            if (string.IsNullOrWhiteSpace(urlOrMediaId)) return false;
            string raw = urlOrMediaId.Trim();
            int queryIdx = raw.IndexOf('?');
            if (queryIdx >= 0) raw = raw.Substring(0, queryIdx);
            int mediaMarker = raw.IndexOf("/media/", StringComparison.OrdinalIgnoreCase);
            if (mediaMarker >= 0)
            {
                raw = raw.Substring(mediaMarker + "/media/".Length);
            }
            string fileName = Path.GetFileName(raw);
            if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains("..")) return false;
            return IsNonEmptyFile(Path.Combine(_cacheDir, fileName));
        }

        public async Task<(string MediaId, string Url)> SaveUploadAsync(
            Stream content,
            string? fileName,
            string? mimeType,
            CancellationToken ct = default,
            long? maxBytesOverride = null,
            bool persistent = false,
            bool compressImage1024 = false,
            bool transcodeVideo540p = false)
        {
            long maxBytes = maxBytesOverride ?? _options.MaxUploadBytes;
            string tmpPath = Path.Combine(_cacheDir, $".upload-{Guid.NewGuid():N}.tmp");
            try
            {
                long total = 0;
                byte[] buffer = new byte[81920];
                await using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    int read;
                    while ((read = await content.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > maxBytes)
                        {
                            throw new MediaValidationException("Upload exceeds the configured size limit", tooLarge: true);
                        }
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }

                if (total == 0)
                {
                    throw new MediaValidationException("Upload is empty");
                }

                byte[] header = ReadHeader(tmpPath, 4096);
                string ext = MediaFileInspector.ResolveUploadExtension(header, mimeType, fileName);
                string prefix = persistent ? "avatar_" : string.Empty;
                string mediaId = $"{prefix}{Guid.NewGuid():N}{ext}";
                string targetPath = Path.Combine(_cacheDir, mediaId);

                if (transcodeVideo540p && !persistent)
                {
                    string mp4Id = $"{Guid.NewGuid():N}.mp4";
                    string mp4Target = Path.Combine(_cacheDir, mp4Id);
                    var (ok, _) = await TranscodeVideoWithFallbackAsync(tmpPath, mp4Target, TimeSpan.FromSeconds(180), ct).ConfigureAwait(false);
                    if (ok && IsNonEmptyFile(mp4Target))
                    {
                        TryDeleteFile(tmpPath);
                        mediaId = mp4Id;
                        targetPath = mp4Target;
                    }
                    else
                    {
                        File.Move(tmpPath, targetPath, overwrite: false);
                    }
                }
                else if (compressImage1024 && !persistent && total > 40 * 1024 &&
                         (string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(ext, ".webp", StringComparison.OrdinalIgnoreCase)))
                {
                    string jpgId = $"{Guid.NewGuid():N}.jpg";
                    string jpgTarget = Path.Combine(_cacheDir, jpgId);
                    bool compressed = await TryCompressImage1024Async(tmpPath, jpgTarget, total, ct).ConfigureAwait(false);
                    if (compressed && IsNonEmptyFile(jpgTarget))
                    {
                        TryDeleteFile(tmpPath);
                        mediaId = jpgId;
                        targetPath = jpgTarget;
                    }
                    else
                    {
                        TryDeleteFile(jpgTarget);
                        File.Move(tmpPath, targetPath, overwrite: false);
                    }
                }
                else
                {
                    File.Move(tmpPath, targetPath, overwrite: false);
                }

                if (!persistent)
                {
                    MaybeCleanupCache(force: false);
                }

                string token = CreateToken(mediaId);
                return (mediaId, $"/media/{mediaId}?token={token}");
            }
            catch
            {
                TryDeleteFile(tmpPath);
                throw;
            }
        }

        private static async Task<bool> TryCompressImage1024Async(
            string srcPath,
            string outPath,
            long originalBytes,
            CancellationToken ct)
        {
            string tmpOut = $"{outPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                string args = $"-y -i \"{srcPath}\" -vf \"scale='min(1024,iw)':'min(1024,ih)':force_original_aspect_ratio=decrease\" -frames:v 1 -q:v 4 -f image2 \"{tmpOut}\"";
                var (ok, _) = await TryRunFfmpegAsync(args, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                if (ok && IsNonEmptyFile(tmpOut))
                {
                    long newBytes = new FileInfo(tmpOut).Length;
                    if (newBytes > 0 && newBytes < originalBytes)
                    {
                        File.Move(tmpOut, outPath, overwrite: true);
                        return true;
                    }
                }
                TryDeleteFile(tmpOut);
                return false;
            }
            catch
            {
                TryDeleteFile(tmpOut);
                return false;
            }
        }

        private static byte[] ReadHeader(string path, int maxBytes)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] buffer = new byte[(int)Math.Min(maxBytes, fs.Length)];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = fs.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0) break;
                offset += read;
            }
            return offset == buffer.Length ? buffer : buffer.AsSpan(0, offset).ToArray();
        }

        public static bool IsSafeMediaId(string mediaId)
        {
            if (string.IsNullOrEmpty(mediaId) || mediaId.Length > 200 || mediaId[0] == '.') return false;
            foreach (char c in mediaId)
            {
                if (!char.IsLetterOrDigit(c) && c != '.' && c != '_' && c != '-') return false;
            }
            return !mediaId.Contains("..", StringComparison.Ordinal);
        }

        public static bool IsProxyCacheFile(string? mediaId)
            => !string.IsNullOrEmpty(mediaId) && mediaId.StartsWith("proxy_", StringComparison.OrdinalIgnoreCase);

        internal static bool IsLocalProxyEndpointPath(string reference, Uri? allowedHubOrigin)
        {
            if (string.IsNullOrWhiteSpace(reference)) return false;
            string trimmed = reference.Trim();
            string path;
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                if (allowedHubOrigin == null) return false;
                if (!string.Equals(uri.Scheme, allowedHubOrigin.Scheme, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(uri.Host, allowedHubOrigin.Host, StringComparison.OrdinalIgnoreCase) ||
                    uri.Port != allowedHubOrigin.Port)
                {
                    return false;
                }
                path = uri.AbsolutePath;
            }
            else
            {
                int cut = trimmed.IndexOfAny(new[] { '?', '#' });
                path = cut >= 0 ? trimmed.Substring(0, cut) : trimmed;
            }

            return path.StartsWith("/media/proxy/", StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith("media/proxy/", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool TryParseLocalMediaPathAndQuery(
            string reference,
            Uri? allowedHubOrigin,
            out string rawMediaSegment,
            out string? token)
        {
            rawMediaSegment = string.Empty;
            token = null;
            if (string.IsNullOrWhiteSpace(reference)) return false;

            string trimmed = reference.Trim();
            if (trimmed.StartsWith("media:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string path;
            string query = string.Empty;
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                if (allowedHubOrigin == null) return false;
                if (!string.Equals(uri.Scheme, allowedHubOrigin.Scheme, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(uri.Host, allowedHubOrigin.Host, StringComparison.OrdinalIgnoreCase) ||
                    uri.Port != allowedHubOrigin.Port)
                {
                    return false;
                }
                path = uri.AbsolutePath;
                query = uri.Query;
            }
            else
            {
                int hashIdx = trimmed.IndexOf('#');
                string noFrag = hashIdx >= 0 ? trimmed.Substring(0, hashIdx) : trimmed;
                int qIdx = noFrag.IndexOf('?');
                path = qIdx >= 0 ? noFrag.Substring(0, qIdx) : noFrag;
                query = qIdx >= 0 ? noFrag.Substring(qIdx) : string.Empty;
            }

            string prefix;
            if (path.StartsWith("/media/", StringComparison.OrdinalIgnoreCase))
            {
                prefix = "/media/";
            }
            else if (path.StartsWith("media/", StringComparison.OrdinalIgnoreCase))
            {
                prefix = "media/";
            }
            else
            {
                return false;
            }

            if (path.StartsWith("/media/proxy/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("media/proxy/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string escaped = path.Substring(prefix.Length).TrimEnd('/');
            try
            {
                rawMediaSegment = Uri.UnescapeDataString(escaped);
            }
            catch (UriFormatException)
            {
                rawMediaSegment = escaped;
            }

            token = ExtractQueryParam(query, "token");
            return true;
        }

        private static string? ExtractQueryParam(string query, string key)
        {
            if (string.IsNullOrEmpty(query)) return null;
            string q = query[0] == '?' ? query.Substring(1) : query;
            if (q.Length == 0) return null;

            foreach (string part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string name = part.Substring(0, eq);
                if (!string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) continue;
                string val = part.Substring(eq + 1);
                try
                {
                    return Uri.UnescapeDataString(val);
                }
                catch (UriFormatException)
                {
                    return val;
                }
            }
            return null;
        }

        public static bool TryExtractLocalMediaId(string? reference, out string mediaId)
            => TryExtractLocalMediaId(reference, out mediaId, out _, allowedHubOrigin: null);

        public static bool TryExtractLocalMediaId(
            string? reference,
            out string mediaId,
            out string? token,
            Uri? allowedHubOrigin = null)
        {
            mediaId = string.Empty;
            token = null;
            if (!TryParseLocalMediaPathAndQuery(reference ?? string.Empty, allowedHubOrigin, out string candidate, out string? parsedToken))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsedToken) ||
                candidate.Contains('/', StringComparison.Ordinal) ||
                candidate.Contains('\\', StringComparison.Ordinal) ||
                !IsSafeMediaId(candidate) ||
                IsProxyCacheFile(candidate))
            {
                return false;
            }

            mediaId = candidate;
            token = parsedToken;
            return true;
        }

        public Task<AdapterMediaResult?> ReadCachedMediaAsync(string mediaId, CancellationToken ct = default)
            => ReadCachedMediaAsync(mediaId, MaxOutgoingReadBytes, ct);

        public async Task<AdapterMediaResult?> ReadCachedMediaAsync(string mediaId, long maxBytes, CancellationToken ct = default)
        {
            if (!IsSafeMediaId(mediaId) || IsProxyCacheFile(mediaId)) return null;
            string safeId = Path.GetFileName(mediaId);
            string sourcePath = Path.Combine(_cacheDir, safeId);
            if (!File.Exists(sourcePath))
            {
                return null;
            }

            if (maxBytes > 0)
            {
                long length = new FileInfo(sourcePath).Length;
                if (length > maxBytes)
                {
                    throw new MediaValidationException(
                        $"Cached media '{safeId}' exceeds the maximum allowed size of {maxBytes} bytes.",
                        tooLarge: true);
                }
            }

            byte[] data = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
            string mime = MediaFileInspector.GuessMimeType(safeId);
            return new AdapterMediaResult(data, mime, safeId);
        }

        public async Task<MediaFileResult?> GetMediaAsync(
            string mediaId,
            bool thumb = false,
            int? width = null,
            string? transcode = null,
            CancellationToken ct = default)
        {
            if (!IsSafeMediaId(mediaId)) return null;
            string safeId = Path.GetFileName(mediaId);
            string sourcePath = Path.Combine(_cacheDir, safeId);
            if (!File.Exists(sourcePath))
            {
                return null;
            }

            if (string.Equals(transcode, "mp4", StringComparison.OrdinalIgnoreCase))
            {
                string mp4Path = Path.Combine(_cacheDir, $"{safeId}.h264.mp4");
                if (!IsNonEmptyFile(mp4Path))
                {
                    await TranscodeVideoWithFallbackAsync(sourcePath, mp4Path, TimeSpan.FromSeconds(180), ct).ConfigureAwait(false);
                }

                if (IsNonEmptyFile(mp4Path))
                {
                    TouchFile(mp4Path);
                    return new MediaFileResult(mp4Path, "video/mp4");
                }
            }

            if (thumb)
            {
                int w = width is > 0 and <= 2048 ? width.Value : 256;
                string thumbPath = Path.Combine(_cacheDir, $"{safeId}.w{w}.jpg");
                if (!File.Exists(thumbPath))
                {
                    await TryRunFfmpegAsync(
                        $"-y -i \"{sourcePath}\" -vf \"scale={w}:-1\" -frames:v 1 \"{thumbPath}\"",
                        ct).ConfigureAwait(false);
                }

                if (File.Exists(thumbPath))
                {
                    return new MediaFileResult(thumbPath, "image/jpeg");
                }
            }

            return new MediaFileResult(sourcePath, MediaFileInspector.GuessMimeType(safeId));
        }

        public async Task<MediaProxyResult> ProxyExternalMediaAsync(
            string kind,
            string rawUrl,
            int? width = null,
            CancellationToken ct = default)
        {
            string normalizedKind = (kind ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(rawUrl) ||
                !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
            {
                return new MediaProxyResult(null, Error: "Invalid upstream media URL", Rejected: true);
            }
            if (normalizedKind is not ("image" or "audio" or "video"))
            {
                return new MediaProxyResult(null, Error: $"Unsupported proxy kind: {normalizedKind}", Rejected: true);
            }
            try
            {
                await MediaUrlGuard.ValidateAsync(uri, _options, ct).ConfigureAwait(false);
            }
            catch (MediaUrlRejectedException ex)
            {
                return new MediaProxyResult(null, Error: "Upstream URL is not allowed: " + ex.Message, Rejected: true);
            }

            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawUrl))).ToLowerInvariant();
            string srcPath = Path.Combine(_cacheDir, $"proxy_{hash}.src");

            string outExt;
            string outMime;
            string ffmpegFormat;
            int ffmpegTimeoutSec;
            if (normalizedKind == "image")
            {
                int w = width is > 0 and <= 2048 ? width.Value : 1024;
                outExt = $".w{w}.jpg";
                outMime = "image/jpeg";
                ffmpegFormat = "mjpeg";
                ffmpegTimeoutSec = 45;
            }
            else if (normalizedKind == "audio")
            {
                outExt = ".mp3";
                outMime = "audio/mpeg";
                ffmpegFormat = "mp3";
                ffmpegTimeoutSec = 45;
            }
            else
            {
                outExt = ".h264.mp4";
                outMime = "video/mp4";
                ffmpegFormat = "mp4";
                ffmpegTimeoutSec = 180;
            }
            string outPath = Path.Combine(_cacheDir, $"proxy_{hash}{outExt}");
            if (IsNonEmptyFile(outPath))
            {
                TouchFile(outPath);
                MaybeCleanupCache(force: false);
                return new MediaProxyResult(new MediaFileResult(outPath, outMime));
            }

            var gate = _locks.GetOrAdd($"{hash}:{outExt}", _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (IsNonEmptyFile(outPath))
                {
                    TouchFile(outPath);
                    return new MediaProxyResult(new MediaFileResult(outPath, outMime));
                }

                string? upstreamMime = null;
                if (!IsNonEmptyFile(srcPath))
                {
                    TryDeleteFile(srcPath);
                    string tmpSrc = $"{srcPath}.{Guid.NewGuid():N}.tmp";
                    try
                    {
                        Uri current = uri;
                        int redirects = 0;
                        while (true)
                        {
                            await MediaUrlGuard.ValidateAsync(current, _options, ct).ConfigureAwait(false);
                            using var req = new HttpRequestMessage(HttpMethod.Get, current);
                            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
                            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                            int statusCode = (int)resp.StatusCode;

                            if (statusCode is 301 or 302 or 303 or 307 or 308)
                            {
                                Uri? location = resp.Headers.Location;
                                if (location == null)
                                {
                                    return new MediaProxyResult(null, UpstreamStatusCode: statusCode, Error: "Upstream redirect has no Location header");
                                }
                                if (++redirects > 5)
                                {
                                    return new MediaProxyResult(null, UpstreamStatusCode: statusCode, Error: "Upstream redirected too many times");
                                }
                                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                                continue;
                            }

                            if (!resp.IsSuccessStatusCode)
                            {
                                string errHeader = string.Empty;
                                if (resp.Headers.TryGetValues("X-ErrNo", out var errs))
                                {
                                    errHeader = $" X-ErrNo={string.Join(",", errs)}";
                                }
                                bool needsRefresh = resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone;
                                Console.WriteLine($"[MediaProxy] Upstream {normalizedKind} HTTP {statusCode}{errHeader}: {current.Host}{current.AbsolutePath}");
                                return new MediaProxyResult(null, NeedsRefresh: needsRefresh, UpstreamStatusCode: statusCode, Error: $"Upstream HTTP {statusCode}{errHeader}");
                            }

                            string? declaredMime = resp.Content.Headers.ContentType?.MediaType;
                            if (!MediaFileInspector.IsDeclaredMimeAllowedForKind(normalizedKind, declaredMime))
                            {
                                return new MediaProxyResult(null, Rejected: true, Error: $"Upstream content type '{declaredMime}' is not allowed for {normalizedKind}");
                            }
                            long? contentLength = resp.Content.Headers.ContentLength;
                            if (contentLength.HasValue && contentLength.Value > _options.MaxDownloadBytes)
                            {
                                return new MediaProxyResult(null, Rejected: true, Error: "Upstream media exceeds the configured download size limit");
                            }

                            long written = 0;
                            byte[] buffer = new byte[81920];
                            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                            await using (var fs = new FileStream(tmpSrc, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                            {
                                int read;
                                while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                                {
                                    written += read;
                                    if (written > _options.MaxDownloadBytes)
                                    {
                                        fs.Close();
                                        TryDeleteFile(tmpSrc);
                                        return new MediaProxyResult(null, Rejected: true, Error: "Upstream media exceeds the configured download size limit");
                                    }
                                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                                }
                            }

                            if (written == 0)
                            {
                                TryDeleteFile(tmpSrc);
                                Console.WriteLine($"[MediaProxy] Upstream {normalizedKind} returned empty body: {current.Host}{current.AbsolutePath}");
                                return new MediaProxyResult(null, NeedsRefresh: true, Error: "Upstream returned empty body");
                            }

                            byte[] header = ReadHeader(tmpSrc, 4096);
                            string? detectedExt = MediaFileInspector.DetectExtension(header);
                            if (detectedExt == null || !MediaFileInspector.ExtensionMatchesKind(detectedExt, normalizedKind))
                            {
                                TryDeleteFile(tmpSrc);
                                return new MediaProxyResult(null, Rejected: true, Error: "Upstream content does not match the requested media kind");
                            }

                            upstreamMime = MediaFileInspector.GuessMimeType(detectedExt);
                            File.Move(tmpSrc, srcPath, overwrite: true);
                            break;
                        }
                    }
                    catch (Exception ex) when (IsUrlRejected(ex))
                    {
                        TryDeleteFile(tmpSrc);
                        string message = ex is MediaUrlRejectedException ? ex.Message : (ex.InnerException?.Message ?? ex.Message);
                        Console.WriteLine($"[MediaProxy] Blocked upstream URL: {message}");
                        return new MediaProxyResult(null, Error: "Upstream URL is not allowed: " + message, Rejected: true);
                    }
                    catch (Exception ex)
                    {
                        TryDeleteFile(tmpSrc);
                        Console.WriteLine($"[MediaProxy] Upstream {normalizedKind} download error: {ex.Message}");
                        return new MediaProxyResult(null, Error: $"Upstream download failed: {ex.Message}");
                    }
                }

                if (normalizedKind == "video")
                {
                    var (videoOk, videoErr) = await TranscodeVideoWithFallbackAsync(
                        srcPath,
                        outPath,
                        TimeSpan.FromSeconds(ffmpegTimeoutSec),
                        ct).ConfigureAwait(false);
                    if (videoOk && IsNonEmptyFile(outPath))
                    {
                        MaybeCleanupCache(force: false);
                        return new MediaProxyResult(new MediaFileResult(outPath, outMime));
                    }

                    return new MediaProxyResult(null, Error: videoErr ?? "Video transcode failed");
                }

                string tmpOut = $"{outPath}.{Guid.NewGuid():N}.tmp";
                string ffmpegArgs = normalizedKind switch
                {
                    "image" when width is > 0 and <= 2048 =>
                        $"-y -i \"{srcPath}\" -vf \"scale={width.Value}:-1\" -frames:v 1 -q:v 4 -f {ffmpegFormat} \"{tmpOut}\"",
                    "image" =>
                        $"-y -i \"{srcPath}\" -frames:v 1 -q:v 3 -f {ffmpegFormat} \"{tmpOut}\"",
                    "audio" =>
                        $"-y -i \"{srcPath}\" -vn -ar 24000 -ac 1 -b:a 48k -f {ffmpegFormat} \"{tmpOut}\"",
                    _ => string.Empty
                };

                try
                {
                    if (!string.IsNullOrEmpty(ffmpegArgs))
                    {
                        var (ok, stderr) = await TryRunFfmpegAsync(ffmpegArgs, TimeSpan.FromSeconds(ffmpegTimeoutSec), ct).ConfigureAwait(false);
                        if (ok && IsNonEmptyFile(tmpOut))
                        {
                            File.Move(tmpOut, outPath, overwrite: true);
                            MaybeCleanupCache(force: false);
                            return new MediaProxyResult(new MediaFileResult(outPath, outMime));
                        }

                        TryDeleteFile(tmpOut);
                        Console.WriteLine($"[MediaProxy] FFmpeg {normalizedKind} failed: {TrimForLog(stderr)}");
                    }
                }
                catch
                {
                    TryDeleteFile(tmpOut);
                    throw;
                }

                if (IsNonEmptyFile(srcPath))
                {
                    TouchFile(srcPath);
                    string fallbackMime = !string.IsNullOrWhiteSpace(upstreamMime) ? upstreamMime : outMime;
                    return new MediaProxyResult(new MediaFileResult(srcPath, fallbackMime));
                }

                return new MediaProxyResult(null, Error: "Transcoded output unavailable");
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task<bool> IsNvencAvailableAsync(CancellationToken ct)
        {
            if (_hwAccelMode == "cpu" || _hwAccelMode == "none" || _hwAccelMode == "off")
            {
                return false;
            }
            if (_nvencAvailable.HasValue)
            {
                return _nvencAvailable.Value;
            }

            await _hwProbeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_nvencAvailable.HasValue)
                {
                    return _nvencAvailable.Value;
                }

                var (ok, stderr) = await TryRunFfmpegAsync(
                    "-hide_banner -f lavfi -i color=c=black:s=256x256:d=0.1 -frames:v 1 -c:v h264_nvenc -profile:v baseline -f null -",
                    TimeSpan.FromSeconds(10),
                    ct).ConfigureAwait(false);
                _nvencAvailable = ok;
                if (ok)
                {
                    Console.WriteLine("[MediaProxy] Video encoder probe: h264_nvenc (GPU) enabled");
                }
                else
                {
                    Console.WriteLine($"[MediaProxy] Video encoder probe: falling back to libx264 (CPU): {TrimForLog(stderr)}");
                }
                return ok;
            }
            finally
            {
                _hwProbeLock.Release();
            }
        }

        private async Task<(bool Ok, string? Error)> TranscodeVideoWithFallbackAsync(
            string srcPath,
            string outPath,
            TimeSpan timeout,
            CancellationToken ct)
        {
            const string scaleFilter = "scale='min(960,iw)':'min(540,ih)':force_original_aspect_ratio=decrease,scale=trunc(iw/2)*2:trunc(ih/2)*2";
            bool useNvenc = await IsNvencAvailableAsync(ct).ConfigureAwait(false);

            if (useNvenc)
            {
                string tmpGpu = $"{outPath}.{Guid.NewGuid():N}.tmp";
                var sw = Stopwatch.StartNew();
                try
                {
                    string nvencArgs = $"-y -hwaccel cuda -i \"{srcPath}\" -vf \"{scaleFilter}\" -c:v h264_nvenc -preset p3 -rc vbr -cq 28 -maxrate 900k -bufsize 1800k -profile:v baseline -pix_fmt yuv420p -movflags +faststart -c:a aac -b:a 64k -f mp4 \"{tmpGpu}\"";
                    var (ok, stderr) = await TryRunFfmpegAsync(nvencArgs, timeout, ct).ConfigureAwait(false);
                    sw.Stop();
                    if (ok && IsNonEmptyFile(tmpGpu))
                    {
                        File.Move(tmpGpu, outPath, overwrite: true);
                        Console.WriteLine($"[MediaProxy] Video transcoded via h264_nvenc in {sw.ElapsedMilliseconds}ms ({new FileInfo(outPath).Length / 1024} KB)");
                        return (true, null);
                    }
                    TryDeleteFile(tmpGpu);
                    Console.WriteLine($"[MediaProxy] h264_nvenc failed ({sw.ElapsedMilliseconds}ms), falling back to libx264: {TrimForLog(stderr)}");
                }
                catch
                {
                    TryDeleteFile(tmpGpu);
                    throw;
                }
            }

            string tmpCpu = $"{outPath}.{Guid.NewGuid():N}.tmp";
            var swCpu = Stopwatch.StartNew();
            try
            {
                string cpuArgs = $"-y -i \"{srcPath}\" -vf \"{scaleFilter}\" -c:v libx264 -preset veryfast -crf 28 -maxrate 900k -bufsize 1800k -profile:v baseline -level 3.0 -pix_fmt yuv420p -movflags +faststart -c:a aac -b:a 64k -f mp4 \"{tmpCpu}\"";
                var (ok, stderr) = await TryRunFfmpegAsync(cpuArgs, timeout, ct).ConfigureAwait(false);
                swCpu.Stop();
                if (ok && IsNonEmptyFile(tmpCpu))
                {
                    File.Move(tmpCpu, outPath, overwrite: true);
                    Console.WriteLine($"[MediaProxy] Video transcoded via libx264 in {swCpu.ElapsedMilliseconds}ms ({new FileInfo(outPath).Length / 1024} KB)");
                    return (true, null);
                }
                TryDeleteFile(tmpCpu);
                Console.WriteLine($"[MediaProxy] libx264 failed ({swCpu.ElapsedMilliseconds}ms): {TrimForLog(stderr)}");
                return (false, "Video transcode failed");
            }
            catch
            {
                TryDeleteFile(tmpCpu);
                throw;
            }
        }

        private void MaybeCleanupCache(bool force)
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            long prevTicks = Interlocked.Read(ref _lastCleanupTicks);
            if (!force && prevTicks > 0 && (nowTicks - prevTicks) < TimeSpan.FromMinutes(10).Ticks)
            {
                return;
            }
            if (Interlocked.CompareExchange(ref _lastCleanupTicks, nowTicks, prevTicks) != prevTicks && !force)
            {
                return;
            }

            try
            {
                var dir = new DirectoryInfo(_cacheDir);
                if (!dir.Exists) return;

                DateTime utcNow = DateTime.UtcNow;
                var activeFiles = new List<FileInfo>();
                long totalBytes = 0;

                foreach (var fi in dir.EnumerateFiles())
                {
                    // Never treat internal dotfiles (such as the persisted signing key)
                    // as cache entries: cleanup must not evict them as expired media.
                    if (fi.Name.StartsWith(".", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    TimeSpan age = utcNow - fi.LastWriteTimeUtc;
                    if (fi.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        if (age > TimeSpan.FromMinutes(30))
                        {
                            TryDeleteFile(fi.FullName);
                        }
                        continue;
                    }

                    if (fi.Name.StartsWith("avatar_", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (age > _cacheTtl)
                    {
                        TryDeleteFile(fi.FullName);
                        continue;
                    }

                    activeFiles.Add(fi);
                    totalBytes += fi.Length;
                }

                if (totalBytes <= _maxCacheBytes) return;

                long targetBytes = (long)(_maxCacheBytes * 0.85);
                int evicted = 0;
                foreach (var fi in activeFiles.OrderBy(f => f.LastWriteTimeUtc))
                {
                    if (totalBytes <= targetBytes) break;
                    if ((utcNow - fi.LastWriteTimeUtc) < TimeSpan.FromMinutes(2)) continue;
                    long len = fi.Length;
                    TryDeleteFile(fi.FullName);
                    if (!File.Exists(fi.FullName))
                    {
                        totalBytes -= len;
                        evicted++;
                    }
                }

                if (evicted > 0)
                {
                    Console.WriteLine($"[MediaProxy] Cache cleanup evicted {evicted} file(s); remaining ~{totalBytes / (1024 * 1024)} MB");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[MediaProxy] Cache cleanup error: {ex.Message}");
            }
        }

        private static void TouchFile(string path)
        {
            try
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch
            {
            }
        }

        private static bool IsNonEmptyFile(string path)
        {
            try
            {
                return File.Exists(path) && new FileInfo(path).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
            }
        }

        private static string TrimForLog(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "(no stderr)";
            string trimmed = value.Trim();
            return trimmed.Length > 400 ? trimmed.Substring(trimmed.Length - 400) : trimmed;
        }

        private static bool IsUrlRejected(Exception ex)
        {
            for (Exception? current = ex; current != null; current = current.InnerException)
            {
                if (current is MediaUrlRejectedException) return true;
            }
            return false;
        }

        private static async Task<(bool Ok, string Stderr)> TryRunFfmpegAsync(string args, CancellationToken ct)
            => await TryRunFfmpegAsync(args, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);

        private static async Task<(bool Ok, string Stderr)> TryRunFfmpegAsync(string args, TimeSpan timeout, CancellationToken ct)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            Process? proc = null;
            try
            {
                proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = args,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                });
                if (proc == null)
                {
                    return (false, "ffmpeg process failed to start");
                }

                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                return (proc.ExitCode == 0, stderrTask.Result);
            }
            catch (OperationCanceledException)
            {
                try { proc?.Kill(entireProcessTree: true); } catch { }
                return (false, ct.IsCancellationRequested ? "client canceled transcode" : $"ffmpeg timed out after {timeout.TotalSeconds:0}s");
            }
            catch (Exception ex)
            {
                try { proc?.Kill(entireProcessTree: true); } catch { }
                return (false, ex.Message);
            }
            finally
            {
                proc?.Dispose();
            }
        }

        private static string GuessMimeType(string fileName)
        {
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            return ext switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".mp4" => "video/mp4",
                ".mp3" => "audio/mpeg",
                ".ogg" => "audio/ogg",
                _ => "application/octet-stream"
            };
        }
    }
}
