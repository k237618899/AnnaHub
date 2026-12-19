using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AnnaHub.Core.Media
{
    public sealed record MediaFileResult(string FilePath, string MimeType);

    public sealed record MediaProxyResult(
        MediaFileResult? File,
        bool NeedsRefresh = false,
        int UpstreamStatusCode = 0,
        string? Error = null);

    public sealed class MediaProxyService
    {
        private readonly string _cacheDir;
        private readonly byte[] _hmacKey;
        private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(120) };
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _hwProbeLock = new(1, 1);
        private readonly long _maxCacheBytes;
        private readonly TimeSpan _cacheTtl;
        private readonly string _hwAccelMode;
        private bool? _nvencAvailable;
        private long _lastCleanupTicks;

        public MediaProxyService(string cacheDir, string? signingSecret = null)
        {
            _cacheDir = cacheDir ?? throw new ArgumentNullException(nameof(cacheDir));
            Directory.CreateDirectory(_cacheDir);
            _hmacKey = SHA256.HashData(Encoding.UTF8.GetBytes(signingSecret ?? "annahub-media-default-secret"));

            int maxMb = int.TryParse(Environment.GetEnvironmentVariable("ANNAHUB_MEDIA_CACHE_MAX_MB"), out int parsedMb) && parsedMb > 0
                ? parsedMb
                : 512;
            int ttlHours = int.TryParse(Environment.GetEnvironmentVariable("ANNAHUB_MEDIA_CACHE_TTL_HOURS"), out int parsedTtl) && parsedTtl > 0
                ? parsedTtl
                : 72;
            _maxCacheBytes = maxMb * 1024L * 1024L;
            _cacheTtl = TimeSpan.FromHours(ttlHours);
            _hwAccelMode = (Environment.GetEnvironmentVariable("ANNAHUB_HWACCEL") ?? "auto").Trim().ToLowerInvariant();
            MaybeCleanupCache(force: true);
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

        public async Task<(string MediaId, string Url)> SaveUploadAsync(
            Stream content,
            string? fileName,
            string? mimeType,
            CancellationToken ct = default)
        {
            string ext = Path.GetExtension(fileName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".bin";
            string mediaId = $"{Guid.NewGuid():N}{ext}";
            string targetPath = Path.Combine(_cacheDir, mediaId);

            await using (var fs = File.Create(targetPath))
            {
                await content.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            string token = CreateToken(mediaId);
            return (mediaId, $"/media/{mediaId}?token={token}");
        }

        public async Task<MediaFileResult?> GetMediaAsync(
            string mediaId,
            bool thumb = false,
            int? width = null,
            string? transcode = null,
            CancellationToken ct = default)
        {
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

            return new MediaFileResult(sourcePath, GuessMimeType(safeId));
        }

        public async Task<MediaProxyResult> ProxyExternalMediaAsync(
            string kind,
            string rawUrl,
            int? width = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(rawUrl) ||
                !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return new MediaProxyResult(null, Error: "Invalid upstream media URL");
            }

            string normalizedKind = (kind ?? string.Empty).Trim().ToLowerInvariant();
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawUrl))).ToLowerInvariant();
            string srcPath = Path.Combine(_cacheDir, $"proxy_{hash}.src");

            string outExt;
            string outMime;
            string ffmpegFormat;
            int ffmpegTimeoutSec;
            if (normalizedKind == "image")
            {
                int w = width is > 0 and <= 2048 ? width.Value : 0;
                outExt = w > 0 ? $".w{w}.jpg" : ".jpg";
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
            else if (normalizedKind == "video")
            {
                outExt = ".h264.mp4";
                outMime = "video/mp4";
                ffmpegFormat = "mp4";
                ffmpegTimeoutSec = 180;
            }
            else
            {
                return new MediaProxyResult(null, Error: $"Unsupported proxy kind: {normalizedKind}");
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
                        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                        req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
                        using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                        int statusCode = (int)resp.StatusCode;
                        if (!resp.IsSuccessStatusCode)
                        {
                            string errHeader = string.Empty;
                            if (resp.Headers.TryGetValues("X-ErrNo", out var errs))
                            {
                                errHeader = $" X-ErrNo={string.Join(",", errs)}";
                            }
                            bool needsRefresh = resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone;
                            Console.WriteLine($"[MediaProxy] Upstream {normalizedKind} HTTP {statusCode}{errHeader}: {uri.Host}{uri.AbsolutePath}");
                            return new MediaProxyResult(null, NeedsRefresh: needsRefresh, UpstreamStatusCode: statusCode, Error: $"Upstream HTTP {statusCode}{errHeader}");
                        }

                        upstreamMime = resp.Content.Headers.ContentType?.MediaType;
                        await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                        await using (var fs = File.Create(tmpSrc))
                        {
                            await netStream.CopyToAsync(fs, ct).ConfigureAwait(false);
                        }

                        if (!IsNonEmptyFile(tmpSrc))
                        {
                            TryDeleteFile(tmpSrc);
                            Console.WriteLine($"[MediaProxy] Upstream {normalizedKind} returned empty body: {uri.Host}{uri.AbsolutePath}");
                            return new MediaProxyResult(null, NeedsRefresh: true, Error: "Upstream returned empty body");
                        }

                        File.Move(tmpSrc, srcPath, overwrite: true);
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
            const string scaleFilter = "scale='min(720,iw)':'min(720,ih)':force_original_aspect_ratio=decrease,scale=trunc(iw/2)*2:trunc(ih/2)*2";
            bool useNvenc = await IsNvencAvailableAsync(ct).ConfigureAwait(false);

            if (useNvenc)
            {
                string tmpGpu = $"{outPath}.{Guid.NewGuid():N}.tmp";
                var sw = Stopwatch.StartNew();
                try
                {
                    string nvencArgs = $"-y -hwaccel cuda -i \"{srcPath}\" -vf \"{scaleFilter}\" -c:v h264_nvenc -preset p3 -rc vbr -cq 28 -maxrate 1500k -bufsize 3000k -profile:v baseline -pix_fmt yuv420p -movflags +faststart -c:a aac -b:a 96k -f mp4 \"{tmpGpu}\"";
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
                string cpuArgs = $"-y -i \"{srcPath}\" -vf \"{scaleFilter}\" -c:v libx264 -preset veryfast -crf 28 -maxrate 1500k -bufsize 3000k -profile:v baseline -level 3.0 -pix_fmt yuv420p -movflags +faststart -c:a aac -b:a 96k -f mp4 \"{tmpCpu}\"";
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
                    TimeSpan age = utcNow - fi.LastWriteTimeUtc;
                    if (fi.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        if (age > TimeSpan.FromMinutes(30))
                        {
                            TryDeleteFile(fi.FullName);
                        }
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
