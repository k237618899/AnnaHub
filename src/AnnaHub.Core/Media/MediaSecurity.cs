using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AnnaHub.Core.Media
{
    /// <summary>
    /// Limits and policy for server-side media downloads and adapter uploads.
    /// Defaults are deliberately fail-closed; tests that use a local HTTP server can
    /// opt into loopback access and a custom port explicitly.
    /// </summary>
    public sealed class MediaProxyOptions
    {
        public bool AllowPrivateNetworks { get; set; }

        public long MaxDownloadBytes { get; set; } = 256L * 1024L * 1024L;

        public long MaxUploadBytes { get; set; } = 100L * 1024L * 1024L;

        public long MaxClientUploadBytes { get; set; } = 25L * 1024L * 1024L;

        public IReadOnlyCollection<int>? AllowedPorts { get; set; } = new[] { 80, 443 };

        public static MediaProxyOptions FromEnvironment()
        {
            static long ReadMb(string name, long fallback)
            {
                return long.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.None, CultureInfo.InvariantCulture, out long mb) && mb > 0
                    ? mb * 1024L * 1024L
                    : fallback;
            }

            return new MediaProxyOptions
            {
                MaxDownloadBytes = ReadMb("ANNAHUB_MEDIA_MAX_PROXY_DOWNLOAD_MB", 256L * 1024L * 1024L),
                MaxUploadBytes = ReadMb("ANNAHUB_MEDIA_MAX_UPLOAD_MB", 100L * 1024L * 1024L),
                MaxClientUploadBytes = ReadMb("ANNAHUB_MEDIA_MAX_CLIENT_UPLOAD_MB", 25L * 1024L * 1024L)
            };
        }
    }

    public sealed class MediaUrlRejectedException : Exception
    {
        public MediaUrlRejectedException(string message) : base(message) { }
    }

    public sealed class MediaValidationException : Exception
    {
        public bool TooLarge { get; }

        public MediaValidationException(string message, bool tooLarge = false) : base(message)
        {
            TooLarge = tooLarge;
        }
    }

    /// <summary>
    /// Outbound URL and IP policy for the media proxy. It blocks loopback, RFC1918,
    /// link-local/cloud-metadata, CGNAT, documentation, multicast and reserved ranges,
    /// including IPv4-mapped and NAT64 IPv6 addresses.
    /// </summary>
    public static class MediaUrlGuard
    {
        public static async Task ValidateAsync(Uri uri, MediaProxyOptions options, CancellationToken ct = default)
        {
            if (uri == null) throw new MediaUrlRejectedException("URL is required");
            if (!uri.IsAbsoluteUri) throw new MediaUrlRejectedException("URL must be absolute");
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new MediaUrlRejectedException("Only http and https URLs are allowed");
            }
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                throw new MediaUrlRejectedException("URLs with embedded credentials are not allowed");
            }
            if (string.IsNullOrWhiteSpace(uri.Host))
            {
                throw new MediaUrlRejectedException("URL host is required");
            }
            if (options.AllowedPorts != null && !options.AllowedPorts.Contains(uri.Port))
            {
                throw new MediaUrlRejectedException($"Port {uri.Port} is not allowed");
            }

            IPAddress[] addresses;
            if (IPAddress.TryParse(uri.DnsSafeHost, out var literal))
            {
                addresses = new[] { literal };
            }
            else
            {
                try
                {
                    addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new MediaUrlRejectedException("DNS resolution failed for upstream host");
                }
            }

            if (addresses.Length == 0)
            {
                throw new MediaUrlRejectedException("Upstream host did not resolve");
            }
            if (!options.AllowPrivateNetworks && addresses.Any(a => !IsAllowedAddress(a)))
            {
                throw new MediaUrlRejectedException("Upstream host resolves to a private or reserved address");
            }
        }

        public static bool IsAllowedAddress(IPAddress address)
        {
            if (address == null) return false;

            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                if (b[0] == 0) return false;                         // 0.0.0.0/8 "this network"
                if (b[0] == 10) return false;                        // 10.0.0.0/8
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false; // 100.64.0.0/10 CGNAT
                if (b[0] == 127) return false;                       // loopback
                if (b[0] == 169 && b[1] == 254) return false;        // link-local / cloud metadata
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;  // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 168) return false;        // 192.168.0.0/16
                if (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) return false; // IETF / TEST-NET-1
                if (b[0] == 192 && b[1] == 88 && b[2] == 99) return false;  // deprecated 6to4 relay
                if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return false; // benchmarking
                if (b[0] == 198 && b[1] == 51 && b[2] == 100) return false;  // TEST-NET-2
                if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;   // TEST-NET-3
                if (b[0] >= 224) return false;                       // multicast, reserved, broadcast
                return true;
            }

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                byte[] b = address.GetAddressBytes();

                // NAT64 64:ff9b::/96 embeds an IPv4 address; validate the embedded target.
                if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b &&
                    b.Skip(4).Take(8).All(x => x == 0))
                {
                    return IsAllowedAddress(new IPAddress(new[] { b[12], b[13], b[14], b[15] }));
                }

                // Only global unicast (2000::/3) is eligible. This excludes ::, ::1,
                // IPv4-mapped/compatible addresses (handled above), ULA fc00::/7,
                // link-local fe80::/10 and multicast ff00::/8.
                if ((b[0] & 0xE0) != 0x20) return false;
                if (b[0] == 0x20 && b[1] == 0x02) return false;      // deprecated 6to4 2002::/16
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false; // Teredo 2001::/32
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // documentation 2001:db8::/32
                if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x10) return false; // ORCHID
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Content inspection for cached uploads. File names and client supplied MIME
    /// types are never trusted; the stored extension and response MIME are derived
    /// from the actual bytes (with ZIP/OOXML distinguished by a safe allowlist).
    /// </summary>
    public static class MediaFileInspector
    {
        private static readonly HashSet<string> ActiveMimeTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "text/html", "application/xhtml+xml", "image/svg+xml", "text/css",
            "application/javascript", "text/javascript", "application/ecmascript",
            "application/xml", "text/xml", "application/x-shockwave-flash"
        };

        private static readonly HashSet<string> ActiveExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".html", ".htm", ".xhtml", ".xht", ".svg", ".svgz", ".js", ".mjs", ".cjs",
            ".css", ".xml", ".xsl", ".xslt", ".swf", ".wasm"
        };

        private static readonly HashSet<string> InlineSafeMimeTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "image/jpeg", "image/png", "image/gif", "image/webp", "image/bmp",
            "image/avif", "image/heic", "audio/mpeg", "audio/ogg", "audio/wav",
            "audio/webm", "audio/mp4", "audio/aac", "audio/amr", "audio/flac",
            "audio/opus", "audio/3gpp", "video/mp4", "video/webm", "video/quicktime",
            "video/3gpp", "video/x-matroska", "video/x-msvideo"
        };

        public static string? NormalizeMimeType(string? mimeType)
        {
            if (string.IsNullOrWhiteSpace(mimeType)) return null;
            int semicolon = mimeType.IndexOf(';');
            string value = (semicolon >= 0 ? mimeType.Substring(0, semicolon) : mimeType).Trim().ToLowerInvariant();
            return value.Length == 0 ? null : value;
        }

        public static bool IsActiveContent(string? mimeType, string? fileName)
        {
            string? normalized = NormalizeMimeType(mimeType);
            if (normalized != null && ActiveMimeTypes.Contains(normalized)) return true;
            string ext = Path.GetExtension(fileName ?? string.Empty);
            return ActiveExtensions.Contains(ext);
        }

        public static bool IsInlineSafeMime(string mimeType)
            => InlineSafeMimeTypes.Contains(NormalizeMimeType(mimeType) ?? "application/octet-stream");

        public static bool IsGenericBinaryMime(string? mimeType)
        {
            string? normalized = NormalizeMimeType(mimeType);
            return normalized == null || normalized is "application/octet-stream" or "binary/octet-stream" or "application/download" or "application/force-download";
        }

        public static bool IsDeclaredMimeAllowedForKind(string kind, string? mimeType)
        {
            if (IsGenericBinaryMime(mimeType)) return true;
            string normalized = NormalizeMimeType(mimeType)!;
            if (ActiveMimeTypes.Contains(normalized)) return false;

            return kind switch
            {
                "image" => normalized is "image/jpeg" or "image/jpg" or "image/pjpeg" or "image/png" or "image/gif" or "image/webp" or "image/bmp" or "image/x-ms-bmp" or "image/avif" or "image/heic" or "image/heif",
                "audio" => normalized is "audio/mpeg" or "audio/mp3" or "audio/mpeg3" or "audio/x-mpeg-3" or "audio/ogg" or "audio/opus" or "audio/aac" or "audio/mp4" or "audio/x-m4a" or "audio/wav" or "audio/x-wav" or "audio/wave" or "audio/webm" or "audio/amr" or "audio/flac" or "audio/x-flac" or "audio/3gpp",
                "video" => normalized is "video/mp4" or "video/webm" or "video/quicktime" or "video/3gpp" or "video/x-matroska" or "video/x-msvideo" or "video/avi" or "video/mpeg" or "video/x-m4v",
                _ => false
            };
        }

        public static bool ExtensionMatchesKind(string? extension, string kind)
        {
            if (string.IsNullOrEmpty(extension)) return false;
            extension = extension.ToLowerInvariant();
            return kind switch
            {
                "image" => extension is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" or ".avif" or ".heic",
                "audio" => extension is ".ogg" or ".mp3" or ".wav" or ".flac" or ".amr" or ".m4a" or ".aac" or ".opus",
                "video" => extension is ".mp4" or ".mov" or ".3gp" or ".webm" or ".avi" or ".mkv" or ".m4v" or ".mpg" or ".mpeg",
                _ => false
            };
        }

        /// <summary>
        /// Returns an extension only when the byte signature is recognized; otherwise null.
        /// </summary>
        public static string? DetectExtension(ReadOnlySpan<byte> header, string? fileName = null, string? declaredMime = null)
        {
            if (StartsWith(header, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A)) return ".png";
            if (StartsWith(header, 0xFF, 0xD8, 0xFF)) return ".jpg";
            if (StartsWithAscii(header, "GIF87a") || StartsWithAscii(header, "GIF89a")) return ".gif";
            if (StartsWithAscii(header, "RIFF") && header.Length >= 12)
            {
                if (header.Slice(8, 4).SequenceEqual("WEBP"u8)) return ".webp";
                if (header.Slice(8, 4).SequenceEqual("WAVE"u8)) return ".wav";
                if (header.Slice(8, 4).SequenceEqual("AVI "u8)) return ".avi";
            }
            if (StartsWithAscii(header, "BM")) return ".bmp";
            if (StartsWithAscii(header, "OggS")) return ".ogg";
            if (StartsWithAscii(header, "fLaC")) return ".flac";
            if (StartsWithAscii(header, "ID3")) return ".mp3";
            if (header.Length >= 2 && header[0] == 0xFF && (header[1] & 0xE0) == 0xE0)
            {
                // MPEG audio frame sync (MP3) or ADTS AAC (layer bits 00, often 0xFFF1/0xFFF9).
                if ((header[1] & 0x06) == 0x00 && header.Length >= 3) return ".aac";
                if ((header[1] & 0x06) != 0x00) return ".mp3";
            }
            if (StartsWithAscii(header, "#!AMR")) return ".amr";
            if (StartsWith(header, 0x1A, 0x45, 0xDF, 0xA3)) return ".webm";
            if (StartsWithAscii(header, "%PDF-")) return ".pdf";
            if (header.Length >= 12 && header.Slice(4, 4).SequenceEqual("ftyp"u8))
            {
                string brand = Encoding.ASCII.GetString(header.Slice(8, 4));
                if (brand is "qt  ") return ".mov";
                if (brand.StartsWith("3gp", StringComparison.Ordinal)) return ".3gp";
                if (brand is "M4A " or "M4B ") return ".m4a";
                if (brand is "avif" or "avis") return ".avif";
                if (brand is "heic" or "heix" or "hevc" or "hevx" or "mif1" or "msf1") return ".heic";
                if (brand is "isom" or "mp42" or "mp41")
                {
                    string? normalizedMime = NormalizeMimeType(declaredMime);
                    string ext = Path.GetExtension(fileName ?? string.Empty);
                    if (normalizedMime is "audio/mp4" or "audio/x-m4a" ||
                        string.Equals(ext, ".m4a", StringComparison.OrdinalIgnoreCase))
                    {
                        return ".m4a";
                    }
                }
                return ".mp4";
            }
            if (StartsWith(header, 0x50, 0x4B, 0x03, 0x04))
            {
                string ext = Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
                return ext is ".docx" or ".xlsx" or ".pptx" or ".zip" ? ext : ".zip";
            }
            return null;
        }

        /// <summary>
        /// Resolves the extension for an adapter upload; rejects active content and
        /// mismatched media while allowing opaque documents as .bin attachments.
        /// </summary>
        public static string ResolveUploadExtension(ReadOnlySpan<byte> header, string? declaredMime, string? fileName)
        {
            if (IsActiveContent(declaredMime, fileName) || LooksLikeMarkup(header))
            {
                throw new MediaValidationException("Active web content (HTML/SVG/XML/JS/CSS) is not allowed");
            }
            if (header.Length == 0)
            {
                throw new MediaValidationException("Upload is empty");
            }

            string? detected = DetectExtension(header, fileName, declaredMime);
            if (detected != null) return detected;

            string? normalized = NormalizeMimeType(declaredMime);
            bool declaresMedia = normalized != null && (normalized.StartsWith("image/", StringComparison.Ordinal) ||
                                                        normalized.StartsWith("audio/", StringComparison.Ordinal) ||
                                                        normalized.StartsWith("video/", StringComparison.Ordinal));
            if (declaresMedia)
            {
                throw new MediaValidationException("Media content does not match a recognized image/audio/video format");
            }
            return ".bin";
        }

        public static string GuessMimeType(string fileName)
        {
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            return ext switch
            {
                ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".avif" => "image/avif",
                ".heic" => "image/heic",
                ".mp4" => "video/mp4",
                ".m4v" => "video/x-m4v",
                ".mov" => "video/quicktime",
                ".3gp" => "video/3gpp",
                ".webm" or ".mkv" => "video/webm",
                ".avi" => "video/x-msvideo",
                ".mpg" or ".mpeg" => "video/mpeg",
                ".mp3" => "audio/mpeg",
                ".ogg" or ".oga" => "audio/ogg",
                ".opus" => "audio/ogg",
                ".wav" => "audio/wav",
                ".m4a" => "audio/mp4",
                ".aac" => "audio/aac",
                ".amr" => "audio/amr",
                ".flac" => "audio/flac",
                ".pdf" => "application/pdf",
                ".rtf" => "application/rtf",
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
                ".zip" => "application/zip",
                _ => "application/octet-stream"
            };
        }

        private static bool LooksLikeMarkup(ReadOnlySpan<byte> header)
        {
            int i = 0;
            if (header.Length >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF) i = 3;
            while (i < header.Length && (header[i] == (byte)' ' || header[i] == (byte)'\t' || header[i] == (byte)'\r' || header[i] == (byte)'\n')) i++;
            ReadOnlySpan<byte> rest = header.Slice(i);
            int max = Math.Min(rest.Length, 16);
            string prefix = Encoding.ASCII.GetString(rest.Slice(0, max)).ToLowerInvariant();
            return prefix.StartsWith("<html", StringComparison.Ordinal) ||
                   prefix.StartsWith("<!doctype", StringComparison.Ordinal) ||
                   prefix.StartsWith("<svg", StringComparison.Ordinal) ||
                   prefix.StartsWith("<?xml", StringComparison.Ordinal) ||
                   prefix.StartsWith("<script", StringComparison.Ordinal);
        }

        private static bool StartsWith(ReadOnlySpan<byte> data, params byte[] signature)
        {
            return data.Length >= signature.Length && data.Slice(0, signature.Length).SequenceEqual(signature);
        }

        private static bool StartsWithAscii(ReadOnlySpan<byte> data, string signature)
        {
            if (data.Length < signature.Length) return false;
            for (int i = 0; i < signature.Length; i++)
            {
                if (data[i] != (byte)signature[i]) return false;
            }
            return true;
        }
    }
}
