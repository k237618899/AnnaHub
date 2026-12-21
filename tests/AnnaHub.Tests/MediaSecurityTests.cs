using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using AnnaHub.Core.Media;
using AnnaHub.Server.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AnnaHub.Tests
{
    public sealed class MediaSecurityTests
    {
        private static byte[] Png(params byte[] trailing)
        {
            byte[] magic = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            return magic.Concat(trailing).ToArray();
        }

        [Fact]
        public void MediaUrlGuard_BlocksPrivateReservedAndSpecialAddresses()
        {
            string[] blocked =
            {
                "0.0.0.0", "10.1.2.3", "100.64.0.1", "127.0.0.1", "169.254.169.254",
                "172.16.0.1", "192.168.1.1", "192.0.2.1", "198.18.0.1", "198.51.100.1",
                "203.0.113.1", "224.0.0.1", "255.255.255.255",
                "::", "::1", "fc00::1", "fe80::1", "ff02::1", "2001:db8::1",
                "::ffff:127.0.0.1", "::ffff:10.0.0.1", "64:ff9b::7f00:1", "64:ff9b::a00:1"
            };

            foreach (string raw in blocked)
            {
                Assert.False(MediaUrlGuard.IsAllowedAddress(IPAddress.Parse(raw)), $"Expected {raw} to be blocked");
            }

            Assert.True(MediaUrlGuard.IsAllowedAddress(IPAddress.Parse("1.1.1.1")));
            Assert.True(MediaUrlGuard.IsAllowedAddress(IPAddress.Parse("2606:4700:4700::1111")));
        }

        [Fact]
        public async Task MediaUrlGuard_ValidateAsync_RejectsBadSchemesPortsAndLoopback()
        {
            var options = new MediaProxyOptions();

            await Assert.ThrowsAsync<MediaUrlRejectedException>(() => MediaUrlGuard.ValidateAsync(new Uri("http://127.0.0.1/a.png"), options));
            await Assert.ThrowsAsync<MediaUrlRejectedException>(() => MediaUrlGuard.ValidateAsync(new Uri("http://169.254.169.254/latest/meta-data"), options));
            await Assert.ThrowsAsync<MediaUrlRejectedException>(() => MediaUrlGuard.ValidateAsync(new Uri("file:///C:/Windows/win.ini"), options));
            await Assert.ThrowsAsync<MediaUrlRejectedException>(() => MediaUrlGuard.ValidateAsync(new Uri("ftp://example.com/a.png"), options));
            await Assert.ThrowsAsync<MediaUrlRejectedException>(() => MediaUrlGuard.ValidateAsync(new Uri("http://example.com:8080/a.png"), options));
            await Assert.ThrowsAsync<MediaUrlRejectedException>(() => MediaUrlGuard.ValidateAsync(new Uri("http://user:pass@example.com/a.png"), options));
        }

        [Fact]
        public async Task MediaProxyService_RejectsPrivateUrlBeforeAnyDownload()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-media-guard-" + Guid.NewGuid().ToString("N"));
            try
            {
                var service = new MediaProxyService(tempDir, "test-secret");
                var result = await service.ProxyExternalMediaAsync("image", "http://127.0.0.1:5100/media/a.png");

                Assert.Null(result.File);
                Assert.True(result.Rejected);
                Assert.False(string.IsNullOrEmpty(result.Error));
                Assert.Empty(Directory.GetFiles(tempDir));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task MediaProxyService_RejectsHtmlDeclaredContentAndMismatchedMagic()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-media-upstream-" + Guid.NewGuid().ToString("N"));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var options = new MediaProxyOptions
            {
                AllowPrivateNetworks = true,
                AllowedPorts = new[] { port },
                MaxDownloadBytes = 1024 * 1024
            };

            try
            {
                var service = new MediaProxyService(tempDir, "test-secret", options);

                string html = "<html><body><script>alert(1)</script></body></html>";
                var serveHtml = ServeOnceAsync(listener, "text/html", Encoding.UTF8.GetBytes(html));
                var htmlResult = await service.ProxyExternalMediaAsync("image", $"http://127.0.0.1:{port}/avatar.png");
                await serveHtml;
                Assert.Null(htmlResult.File);
                Assert.True(htmlResult.Rejected);
                Assert.Contains("content type", htmlResult.Error, StringComparison.OrdinalIgnoreCase);

                var serveFake = ServeOnceAsync(listener, "image/png", Encoding.UTF8.GetBytes(html));
                var fakeResult = await service.ProxyExternalMediaAsync("image", $"http://127.0.0.1:{port}/fake.png");
                await serveFake;
                Assert.Null(fakeResult.File);
                Assert.True(fakeResult.Rejected);
                Assert.Contains("does not match", fakeResult.Error, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(Directory.GetFiles(tempDir), f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                listener.Stop();
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void MediaFileInspector_ClassifiesAndroidGenericFtypAsM4aWhenAudioDeclared()
        {
            static byte[] FtypHeader(string brand)
            {
                byte[] header = new byte[16];
                Encoding.ASCII.GetBytes("ftyp").CopyTo(header, 4);
                Encoding.ASCII.GetBytes(brand).CopyTo(header, 8);
                return header;
            }

            foreach (string brand in new[] { "isom", "mp42", "mp41" })
            {
                byte[] header = FtypHeader(brand);
                Assert.Equal(".m4a", MediaFileInspector.ResolveUploadExtension(header, "audio/mp4", "voice.bin"));
                Assert.Equal(".m4a", MediaFileInspector.ResolveUploadExtension(header, "audio/x-m4a", "voice.bin"));
                Assert.Equal(".m4a", MediaFileInspector.ResolveUploadExtension(header, "application/octet-stream", "voice.m4a"));
                Assert.Equal(".mp4", MediaFileInspector.ResolveUploadExtension(header, "video/mp4", "clip.mp4"));
                Assert.Throws<MediaValidationException>(() =>
                    MediaFileInspector.ResolveUploadExtension(header, "text/html", "clip.mp4"));
                Assert.Throws<MediaValidationException>(() =>
                    MediaFileInspector.ResolveUploadExtension(header, "image/svg+xml", "voice.m4a"));
            }
        }

        [Fact]
        public async Task MediaProxyService_UploadRejectsActiveAndMismatchedContent()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-media-upload-" + Guid.NewGuid().ToString("N"));
            try
            {
                var service = new MediaProxyService(tempDir, "test-secret");

                await using (var html = new MemoryStream(Encoding.UTF8.GetBytes("<!doctype html><html><script>alert(1)</script></html>")))
                {
                    await Assert.ThrowsAsync<MediaValidationException>(() => service.SaveUploadAsync(html, "avatar.png", "image/png"));
                }

                await using (var svg = new MemoryStream(Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>")))
                {
                    await Assert.ThrowsAsync<MediaValidationException>(() => service.SaveUploadAsync(svg, "avatar.svg", "image/svg+xml"));
                }

                await using (var fakePng = new MemoryStream(Encoding.UTF8.GetBytes("not really a png")))
                {
                    await Assert.ThrowsAsync<MediaValidationException>(() => service.SaveUploadAsync(fakePng, "avatar.png", "image/png"));
                }

                Assert.Empty(Directory.GetFiles(tempDir));

                await using (var realPng = new MemoryStream(Png(1, 2, 3, 4)))
                {
                    var (mediaId, _) = await service.SaveUploadAsync(realPng, "avatar.exe", "application/octet-stream");
                    Assert.EndsWith(".png", mediaId);
                }
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task MediaProxyService_UploadEnforcesSizeLimitWithoutLeavingTempFiles()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-media-size-" + Guid.NewGuid().ToString("N"));
            try
            {
                var options = new MediaProxyOptions { MaxUploadBytes = 32 };
                var service = new MediaProxyService(tempDir, "test-secret", options);
                await using var oversized = new MemoryStream(Png(Enumerable.Repeat((byte)7, 128).ToArray()));

                var ex = await Assert.ThrowsAsync<MediaValidationException>(() => service.SaveUploadAsync(oversized, "large.png", "image/png"));
                Assert.True(ex.TooLarge);
                Assert.Empty(Directory.GetFiles(tempDir));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public async Task MediaProxyService_GeneratesAndPersistsSigningKeyWhenNoSecretConfigured()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-media-key-" + Guid.NewGuid().ToString("N"));
            try
            {
                var first = new MediaProxyService(tempDir);
                await using var png = new MemoryStream(Png(9, 9, 9));
                var (mediaId, _) = await first.SaveUploadAsync(png, "sample.png", "image/png");
                string token = first.CreateToken(mediaId);

                string keyPath = Path.Combine(tempDir, ".media-signing-key");
                Assert.True(File.Exists(keyPath));
                string keyBefore = File.ReadAllText(keyPath);

                var second = new MediaProxyService(tempDir);
                Assert.True(second.ValidateToken(mediaId, token));
                Assert.False(second.ValidateToken(mediaId, "forged-token"));
                Assert.Equal(keyBefore, File.ReadAllText(keyPath));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void MediaAccessAuth_FailsClosedAndAcceptsExpectedHeadersAndQuery()
        {
            var missing = new ConfigurationBuilder().Build();
            var configured = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Hub:ClientToken"] = "client-secret",
                    ["Hub:AdapterToken"] = "adapter-secret"
                })
                .Build();

            var ctx = new DefaultHttpContext();
            Assert.False(MediaAccessAuth.IsClientTokenConfigured(missing));
            Assert.False(MediaAccessAuth.HasValidClientAccess(ctx, missing));
            Assert.False(MediaAccessAuth.HasValidAdapterAccess(ctx, missing));

            ctx.Request.QueryString = new QueryString("?access_token=client-secret");
            Assert.True(MediaAccessAuth.HasValidClientAccess(ctx, configured));
            Assert.False(MediaAccessAuth.HasValidAdapterAccess(ctx, configured));

            var bearerCtx = new DefaultHttpContext();
            bearerCtx.Request.Headers["Authorization"] = "Bearer client-secret";
            Assert.True(MediaAccessAuth.HasValidClientAccess(bearerCtx, configured));

            var wrongCtx = new DefaultHttpContext();
            wrongCtx.Request.QueryString = new QueryString("?access_token=wrong");
            Assert.False(MediaAccessAuth.HasValidClientAccess(wrongCtx, configured));

            var adapterCtx = new DefaultHttpContext();
            adapterCtx.Request.Headers["X-Adapter-Token"] = "adapter-secret";
            Assert.True(MediaAccessAuth.HasValidAdapterAccess(adapterCtx, configured));
            Assert.False(MediaAccessAuth.HasValidClientAccess(adapterCtx, configured));

            adapterCtx.Request.Headers["X-Adapter-Token"] = "wrong";
            Assert.False(MediaAccessAuth.HasValidAdapterAccess(adapterCtx, configured));
        }

        private static async Task ServeOnceAsync(TcpListener listener, string contentType, byte[] body)
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var buffer = new byte[4096];
            var requestHead = new StringBuilder();
            while (!requestHead.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length);
                if (read <= 0) break;
                requestHead.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            string headers = "HTTP/1.1 200 OK\r\n" +
                             "Content-Type: " + contentType + "\r\n" +
                             "Content-Length: " + body.Length + "\r\n" +
                             "Connection: close\r\n\r\n";
            byte[] head = Encoding.ASCII.GetBytes(headers);
            await stream.WriteAsync(head, 0, head.Length);
            await stream.WriteAsync(body, 0, body.Length);
            await stream.FlushAsync();
        }
    }
}
