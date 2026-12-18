using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace AnnaHub.Server.Security
{
    public static class AdminLanFilter
    {
        public static bool IsLanRequest(HttpContext ctx, bool allowLanOnly, ISet<IPAddress>? trustedProxies = null)
        {
            ArgumentNullException.ThrowIfNull(ctx);

            if (!allowLanOnly)
            {
                return true;
            }

            var remoteIp = ctx.Connection.RemoteIpAddress;
            if (remoteIp == null)
            {
                return false;
            }

            var normalizedRemote = Normalize(remoteIp);
            var effectiveIp = normalizedRemote;

            if (trustedProxies != null && (trustedProxies.Contains(remoteIp) || trustedProxies.Contains(normalizedRemote)))
            {
                if (ctx.Request.Headers.TryGetValue("X-Forwarded-For", out var xffValues))
                {
                    var raw = xffValues.ToString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var first = raw.Split(',')[0].Trim();
                        if (IPAddress.TryParse(first, out var forwardedIp))
                        {
                            effectiveIp = Normalize(forwardedIp);
                        }
                    }
                }
            }

            return IsLanAddress(effectiveIp);
        }

        public static bool IsLanAddress(IPAddress ip)
        {
            ip = Normalize(ip);

            if (IPAddress.IsLoopback(ip))
            {
                return true;
            }

            byte[] bytes = ip.GetAddressBytes();

            if (ip.AddressFamily == AddressFamily.InterNetwork && bytes.Length == 4)
            {
                // 10.0.0.0/8
                if (bytes[0] == 10)
                {
                    return true;
                }

                // 172.16.0.0/12
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                {
                    return true;
                }

                // 192.168.0.0/16
                if (bytes[0] == 192 && bytes[1] == 168)
                {
                    return true;
                }

                return false;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6 && bytes.Length == 16)
            {
                // ULA fc00::/7
                if ((bytes[0] & 0xFE) == 0xFC)
                {
                    return true;
                }

                // Link-local fe80::/10
                if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
                {
                    return true;
                }

                return false;
            }

            return false;
        }

        private static IPAddress Normalize(IPAddress ip)
            => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    }
}
