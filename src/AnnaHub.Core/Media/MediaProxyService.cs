using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AnnaHub.Core.Media
{
    public sealed record MediaFileResult(string FilePath, string MimeType);

    public sealed class MediaProxyService
    {
        private readonly string _cacheDir;
        private readonly byte[] _hmacKey;
        private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(25) };

        public MediaProxyService(string cacheDir, string? signingSecret = null)
        {
            _cacheDir = cacheDir ?? throw new ArgumentNullException(nameof(cacheDir));
            Directory.CreateDirectory(_cacheDir);
            _hmacKey = SHA256.HashData(Encoding.UTF8.GetBytes(signingSecret ?? "annahub-media-default-secret"));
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
                if (!File.Exists(mp4Path))
                {
                    await TryRunFfmpegAsync(
                        $"-y -i \"{sourcePath}\" -c:v libx264 -profile:v baseline -level 3.0 -pix_fmt yuv420p -c:a aac \"{mp4Path}\"",
                        ct).ConfigureAwait(false);
                }

                if (File.Exists(mp4Path))
                {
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

        public async Task<MediaFileResult?> ProxyExternalMediaAsync(
            string kind,
            string rawUrl,
            int? width = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(rawUrl) ||
                !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return null;
            }

            string normalizedKind = (kind ?? string.Empty).Trim().ToLowerInvariant();
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawUrl))).ToLowerInvariant();
            string srcPath = Path.Combine(_cacheDir, $"proxy_{hash}.src");

            string outExt;
            string outMime;
            if (normalizedKind == "image")
            {
                int w = width is > 0 and <= 2048 ? width.Value : 0;
                outExt = w > 0 ? $".w{w}.jpg" : ".jpg";
                outMime = "image/jpeg";
            }
            else if (normalizedKind == "audio")
            {
                outExt = ".mp3";
                outMime = "audio/mpeg";
            }
            else if (normalizedKind == "video")
            {
                outExt = ".h264.mp4";
                outMime = "video/mp4";
            }
            else
            {
                return null;
            }

            string outPath = Path.Combine(_cacheDir, $"proxy_{hash}{outExt}");
            if (File.Exists(outPath))
            {
                return new MediaFileResult(outPath, outMime);
            }

            if (!File.Exists(srcPath))
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                    req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
                    using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return null;

                    await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var fs = File.Create(srcPath);
                    await netStream.CopyToAsync(fs, ct).ConfigureAwait(false);
                }
                catch
                {
                    if (File.Exists(srcPath)) try { File.Delete(srcPath); } catch { }
                    return null;
                }
            }

            string ffmpegArgs = normalizedKind switch
            {
                "image" when width is > 0 and <= 2048 =>
                    $"-y -i \"{srcPath}\" -vf \"scale={width.Value}:-1\" -frames:v 1 -q:v 4 \"{outPath}\"",
                "image" =>
                    $"-y -i \"{srcPath}\" -frames:v 1 -q:v 3 \"{outPath}\"",
                "audio" =>
                    $"-y -i \"{srcPath}\" -vn -ar 24000 -ac 1 -b:a 48k \"{outPath}\"",
                "video" =>
                    $"-y -i \"{srcPath}\" -c:v libx264 -profile:v baseline -level 3.0 -pix_fmt yuv420p -movflags +faststart -c:a aac -b:a 96k \"{outPath}\"",
                _ => string.Empty
            };

            if (!string.IsNullOrEmpty(ffmpegArgs))
            {
                await TryRunFfmpegAsync(ffmpegArgs, ct).ConfigureAwait(false);
            }

            if (File.Exists(outPath) && new FileInfo(outPath).Length > 0)
            {
                return new MediaFileResult(outPath, outMime);
            }

            return File.Exists(srcPath) ? new MediaFileResult(srcPath, "application/octet-stream") : null;
        }

        private static async Task TryRunFfmpegAsync(string args, CancellationToken ct)
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    Arguments = args,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    UseShellExecute = false
                });
                if (proc != null)
                {
                    await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                }
            }
            catch
            {
                // FFmpeg not installed or failed; caller falls back to original file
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
