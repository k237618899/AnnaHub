using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Adapters.Teams;
using AnnaHub.Core.Media;
using Newtonsoft.Json.Linq;
using Xunit;

namespace AnnaHub.Tests
{
    public sealed class TeamsAndMediaTests
    {
        [Fact]
        public void DetectSelfAadFromChatIds_FindsCommonGuidAcrossOneOnOneChats()
        {
            string selfGuid = "11111111-2222-3333-4444-555555555555";
            var chatIds = new[]
            {
                $"19:{selfGuid}_aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee@unq.gbl.spaces",
                $"19:ffffffff-0000-1111-2222-333333333333_{selfGuid}@unq.gbl.spaces",
                "19:some-group-chat@thread.v2"
            };

            string? detected = TeamsHubAdapter.DetectSelfAadFromChatIds(chatIds);
            Assert.Equal(selfGuid, detected);
        }

        [Fact]
        public void DecodeBomJson_StripsUtf8BomAndParses()
        {
            string withBom = "\ufeff{\"status\":\"ok\",\"count\":3}";
            JToken parsed = TeamsHubAdapter.DecodeBomJson(withBom);
            Assert.Equal("ok", parsed.Value<string>("status"));
            Assert.Equal(3, parsed.Value<int>("count"));
        }

        [Fact]
        public void BuildGraphBody_MapsQqFaceToEmojiAndIncludesHostedContents()
        {
            var segments = new List<HubSegmentDto>
            {
                new() { Type = "text", Text = "Hi " },
                new() { Type = "face", Text = "76" },
                new() { Type = "image", Url = "AQIDBA==", MimeType = "image/png" }
            };

            JObject graphBody = TeamsHubAdapter.BuildGraphBody(segments);
            string html = graphBody["body"]?["content"]?.Value<string>() ?? string.Empty;

            Assert.Contains("Hi 👍", System.Net.WebUtility.HtmlDecode(html));
            Assert.Contains("../hostedContents/1/$value", html);

            var hosted = graphBody["hostedContents"] as JArray;
            Assert.NotNull(hosted);
            Assert.Single(hosted!);
            Assert.Equal("AQIDBA==", hosted![0]["contentBytes"]?.Value<string>());
        }

        [Fact]
        public void NormalizeOutgoingSegmentsForEcho_ConvertsFaceToEmojiText()
        {
            var normalized = TeamsHubAdapter.NormalizeOutgoingSegmentsForEcho(new List<HubSegmentDto>
            {
                new() { Type = "text", Text = "ok " },
                new() { Type = "face", TargetId = "76" }
            });

            Assert.Equal(2, normalized.Count);
            Assert.Equal("text", normalized[1].Type);
            Assert.Equal("👍", normalized[1].Text);
        }

        [Fact]
        public async Task MediaProxyService_UploadAndTokenValidationRoundtrip()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "annahub-media-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var service = new MediaProxyService(tempDir, "test-secret");
                await using var ms = new MemoryStream(new byte[]
                {
                    0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                    (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o'
                });
                var (mediaId, url) = await service.SaveUploadAsync(ms, "sample.png", "image/png");

                Assert.EndsWith(".png", mediaId);
                Assert.Contains(mediaId, url);

                string token = service.CreateToken(mediaId);
                Assert.True(service.ValidateToken(mediaId, token));
                Assert.False(service.ValidateToken(mediaId, "invalid-token"));

                var fetched = await service.GetMediaAsync(mediaId);
                Assert.NotNull(fetched);
                Assert.Equal("image/png", fetched!.MimeType);
                Assert.True(File.Exists(fetched.FilePath));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
