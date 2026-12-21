using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace AnnaHub.Server.Security
{
    /// <summary>
    /// Fail-closed access checks for the Hub media routes.
    /// Client routes accept the same client token as `/ws` (Authorization Bearer or
    /// `access_token` query). Adapter uploads accept the adapter token from
    /// `X-Adapter-Token`, matching `/internal/adapter`.
    /// </summary>
    public static class MediaAccessAuth
    {
        public static string? ConfiguredClientToken(IConfiguration config)
        {
            string? value = config["Hub:ClientToken"];
            if (string.IsNullOrWhiteSpace(value))
            {
                value = Environment.GetEnvironmentVariable("ANNAHUB_CLIENT_TOKEN");
            }
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        public static string? ConfiguredAdapterToken(IConfiguration config)
        {
            string? value = config["Hub:AdapterToken"];
            if (string.IsNullOrWhiteSpace(value))
            {
                value = Environment.GetEnvironmentVariable("ANNAHUB_ADAPTER_TOKEN");
            }
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        public static bool IsClientTokenConfigured(IConfiguration config) => ConfiguredClientToken(config) != null;

        public static bool IsAdapterTokenConfigured(IConfiguration config) => ConfiguredAdapterToken(config) != null;

        public static bool HasValidClientAccess(HttpContext context, IConfiguration config)
        {
            string? expected = ConfiguredClientToken(config);
            if (expected == null) return false;

            string? provided = ExtractBearer(context);
            if (string.IsNullOrEmpty(provided))
            {
                provided = context.Request.Query["access_token"].ToString();
            }
            return StaticEquals(provided, expected);
        }

        public static bool HasValidAdapterAccess(HttpContext context, IConfiguration config)
        {
            string? expected = ConfiguredAdapterToken(config);
            if (expected == null) return false;

            string? provided = context.Request.Headers["X-Adapter-Token"].ToString();
            if (string.IsNullOrEmpty(provided))
            {
                provided = ExtractBearer(context);
            }
            return StaticEquals(provided, expected);
        }

        public static string? ExtractBearer(HttpContext context)
        {
            string auth = context.Request.Headers["Authorization"].ToString();
            if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return auth.Substring("Bearer ".Length).Trim();
            }
            return null;
        }

        private static bool StaticEquals(string? provided, string expected)
        {
            if (string.IsNullOrEmpty(provided)) return false;
            byte[] a = Encoding.UTF8.GetBytes(provided);
            byte[] b = Encoding.UTF8.GetBytes(expected);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }
    }
}
