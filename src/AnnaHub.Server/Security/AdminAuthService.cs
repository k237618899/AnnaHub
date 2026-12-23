using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Core.Storage;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.AspNetCore.Http;

namespace AnnaHub.Server.Security
{
    public sealed class AdminAuthService
    {
        public const string SessionCookieName = "anna_admin_session";
        private const int Pbkdf2Iterations = 100_000;
        private const int SaltSize = 16;
        private const int HashSize = 32;
        private static readonly TimeSpan DefaultSessionTtl = TimeSpan.FromHours(12);
        private static readonly TimeSpan ChallengeTtl = TimeSpan.FromMinutes(5);

        private readonly IHubRepository _repository;
        private readonly byte[] _signingKey;
        private readonly string? _bootstrapPassword;
        private readonly ConcurrentDictionary<string, PendingChallenge> _challenges = new();

        private sealed record PendingChallenge(string OptionsJson, long ExpiresAtMs);

        public AdminAuthService(
            IHubRepository repository,
            string? sessionSecret = null,
            string? bootstrapPassword = null)
        {
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));

            string? secret = !string.IsNullOrWhiteSpace(sessionSecret)
                ? sessionSecret
                : Environment.GetEnvironmentVariable("ANNAHUB_SESSION_SECRET");

            _signingKey = !string.IsNullOrWhiteSpace(secret)
                ? SHA256.HashData(Encoding.UTF8.GetBytes(secret))
                : RandomNumberGenerator.GetBytes(32);

            _bootstrapPassword = !string.IsNullOrWhiteSpace(bootstrapPassword)
                ? bootstrapPassword
                : Environment.GetEnvironmentVariable("ADMIN_PASSWORD");
        }

        public static (string Hash, string Salt) HashPassword(string password)
        {
            ArgumentException.ThrowIfNullOrEmpty(password);
            byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
            byte[] hash = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password),
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                HashSize);

            return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
        }

        public static bool VerifyPassword(string password, string hashBase64, string saltBase64)
        {
            if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(hashBase64) || string.IsNullOrEmpty(saltBase64))
            {
                return false;
            }

            try
            {
                byte[] expectedHash = Convert.FromBase64String(hashBase64);
                byte[] salt = Convert.FromBase64String(saltBase64);
                byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password),
                    salt,
                    Pbkdf2Iterations,
                    HashAlgorithmName.SHA256,
                    expectedHash.Length);

                return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        public async Task<bool> HasPasswordConfiguredAsync(CancellationToken ct = default)
        {
            var existing = await _repository.GetAdminAuthAsync(ct).ConfigureAwait(false);
            return existing != null || !string.IsNullOrWhiteSpace(_bootstrapPassword);
        }

        public async Task<bool> VerifyOrBootstrapPasswordAsync(string password, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(password))
            {
                return false;
            }

            var existing = await _repository.GetAdminAuthAsync(ct).ConfigureAwait(false);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(_bootstrapPassword))
                {
                    return false;
                }

                var (hash, salt) = HashPassword(_bootstrapPassword);
                var record = new AdminAuthRecord(hash, salt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                await _repository.SaveAdminAuthAsync(record, ct).ConfigureAwait(false);
                existing = record;
            }

            return VerifyPassword(password, existing.PasswordHash, existing.Salt);
        }

        public string CreateSessionToken(string subject = "admin", TimeSpan? ttl = null)
        {
            long expMs = DateTimeOffset.UtcNow.Add(ttl ?? DefaultSessionTtl).ToUnixTimeMilliseconds();
            string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            string payload = $"{subject}|{expMs}|{nonce}";
            string payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payload));
            byte[] sig = ComputeHmac(payloadB64);
            string sigB64 = Base64UrlEncode(sig);
            return $"{payloadB64}.{sigB64}";
        }

        public bool ValidateSessionToken(string? token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            int dot = token.IndexOf('.');
            if (dot <= 0 || dot == token.Length - 1)
            {
                return false;
            }

            string payloadB64 = token[..dot];
            string sigB64 = token[(dot + 1)..];

            if (!TryBase64UrlDecode(sigB64, out byte[]? actualSig) || actualSig == null)
            {
                return false;
            }

            byte[] expectedSig = ComputeHmac(payloadB64);
            if (!CryptographicOperations.FixedTimeEquals(actualSig, expectedSig))
            {
                return false;
            }

            if (!TryBase64UrlDecode(payloadB64, out byte[]? payloadBytes) || payloadBytes == null)
            {
                return false;
            }

            string payload = Encoding.UTF8.GetString(payloadBytes);
            string[] parts = payload.Split('|');
            if (parts.Length < 2 || !long.TryParse(parts[1], out long expMs))
            {
                return false;
            }

            return expMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public bool IsAuthenticated(HttpContext ctx)
        {
            ArgumentNullException.ThrowIfNull(ctx);
            return ctx.Request.Cookies.TryGetValue(SessionCookieName, out string? token)
                && ValidateSessionToken(token);
        }

        public void SetSessionCookie(HttpContext ctx, string token)
        {
            ArgumentNullException.ThrowIfNull(ctx);
            ctx.Response.Cookies.Append(SessionCookieName, token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = ctx.Request.IsHttps,
                Path = "/",
                Expires = DateTimeOffset.UtcNow.Add(DefaultSessionTtl)
            });
        }

        public void ClearSessionCookie(HttpContext ctx)
        {
            ArgumentNullException.ThrowIfNull(ctx);
            ctx.Response.Cookies.Delete(SessionCookieName, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = ctx.Request.IsHttps,
                Path = "/"
            });
        }

        public async Task<(string ChallengeId, CredentialCreateOptions Options)> CreateRegisterOptionsAsync(
            HttpContext ctx,
            CancellationToken ct = default)
        {
            var fido2 = CreateFido2(ctx);
            var existing = await _repository.ListPasskeysAsync(ct).ConfigureAwait(false);
            var excludeCredentials = existing
                .Select(p => new PublicKeyCredentialDescriptor(Convert.FromBase64String(p.CredentialId)))
                .ToList();

            var user = new Fido2User
            {
                Id = Encoding.UTF8.GetBytes("anna-admin"),
                Name = "admin",
                DisplayName = "AnnaHub Admin"
            };

            var options = fido2.RequestNewCredential(new RequestNewCredentialParams
            {
                User = user,
                ExcludeCredentials = excludeCredentials,
                AuthenticatorSelection = new AuthenticatorSelection
                {
                    ResidentKey = ResidentKeyRequirement.Preferred,
                    UserVerification = UserVerificationRequirement.Preferred
                },
                AttestationPreference = AttestationConveyancePreference.None
            });

            string challengeId = StoreChallenge(options.ToJson());
            return (challengeId, options);
        }

        public async Task<PasskeyRecord> CompleteRegistrationAsync(
            HttpContext ctx,
            string challengeId,
            AuthenticatorAttestationRawResponse attestation,
            string? deviceName,
            CancellationToken ct = default)
        {
            string optionsJson = TakeChallenge(challengeId)
                ?? throw new InvalidOperationException("Registration challenge expired or not found.");

            var options = CredentialCreateOptions.FromJson(optionsJson);
            var fido2 = CreateFido2(ctx);

            var result = await fido2.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = attestation,
                OriginalOptions = options,
                IsCredentialIdUniqueToUserCallback = async (args, token) =>
                {
                    var existing = await _repository.ListPasskeysAsync(token).ConfigureAwait(false);
                    string candidate = Convert.ToBase64String(args.CredentialId);
                    return existing.All(p => !string.Equals(p.CredentialId, candidate, StringComparison.Ordinal));
                }
            }, ct).ConfigureAwait(false);

            var record = new PasskeyRecord(
                CredentialId: Convert.ToBase64String(result.Id),
                UserHandle: Convert.ToBase64String(result.User.Id),
                PublicKey: result.PublicKey,
                SignCount: result.SignCount,
                DeviceName: string.IsNullOrWhiteSpace(deviceName) ? "Passkey" : deviceName.Trim(),
                CreatedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            await _repository.SavePasskeyAsync(record, ct).ConfigureAwait(false);
            return record;
        }

        public async Task<(string ChallengeId, AssertionOptions Options)> CreateLoginOptionsAsync(
            HttpContext ctx,
            CancellationToken ct = default)
        {
            var fido2 = CreateFido2(ctx);
            var existing = await _repository.ListPasskeysAsync(ct).ConfigureAwait(false);
            var allowedCredentials = existing
                .Select(p => new PublicKeyCredentialDescriptor(Convert.FromBase64String(p.CredentialId)))
                .ToList();

            var options = fido2.GetAssertionOptions(new GetAssertionOptionsParams
            {
                AllowedCredentials = allowedCredentials,
                UserVerification = UserVerificationRequirement.Preferred
            });

            string challengeId = StoreChallenge(options.ToJson());
            return (challengeId, options);
        }

        public async Task<bool> CompleteLoginAsync(
            HttpContext ctx,
            string challengeId,
            AuthenticatorAssertionRawResponse assertion,
            CancellationToken ct = default)
        {
            string? optionsJson = TakeChallenge(challengeId);
            if (optionsJson == null)
            {
                return false;
            }

            var options = AssertionOptions.FromJson(optionsJson);
            var existing = await _repository.ListPasskeysAsync(ct).ConfigureAwait(false);
            string credIdB64 = Convert.ToBase64String(assertion.RawId);
            var passkey = existing.FirstOrDefault(p => string.Equals(p.CredentialId, credIdB64, StringComparison.Ordinal));
            if (passkey == null)
            {
                return false;
            }

            var fido2 = CreateFido2(ctx);
            var res = await fido2.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = assertion,
                OriginalOptions = options,
                StoredPublicKey = passkey.PublicKey,
                StoredSignatureCounter = passkey.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (args, token) => Task.FromResult(true)
            }, ct).ConfigureAwait(false);

            await _repository.UpdatePasskeySignCountAsync(passkey.CredentialId, res.SignCount, ct).ConfigureAwait(false);
            return true;
        }

        private static Fido2 CreateFido2(HttpContext ctx)
        {
            string? forwardedProto = ctx.Request.Headers["X-Forwarded-Proto"].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            string? forwardedHost = ctx.Request.Headers["X-Forwarded-Host"].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

            string scheme = !string.IsNullOrWhiteSpace(forwardedProto)
                ? forwardedProto
                : (string.IsNullOrWhiteSpace(ctx.Request.Scheme) ? "http" : ctx.Request.Scheme);

            string hostValue = !string.IsNullOrWhiteSpace(forwardedHost)
                ? forwardedHost
                : (ctx.Request.Host.HasValue ? ctx.Request.Host.Value : "localhost");

            string origin = $"{scheme}://{hostValue}";
            string host = hostValue;

            // Behind reverse proxies (e.g., Lucky/Cloudflare) that rewrite Host to the LAN IP,
            // prefer the browser's Origin header when present so rpId matches the active domain.
            string originHeader = ctx.Request.Headers.Origin.ToString();
            if (!string.IsNullOrWhiteSpace(originHeader) &&
                Uri.TryCreate(originHeader, UriKind.Absolute, out var originUri) &&
                (originUri.Scheme == Uri.UriSchemeHttps || originUri.Scheme == Uri.UriSchemeHttp))
            {
                origin = originUri.GetLeftPart(UriPartial.Authority);
                host = originUri.Host;
            }
            else if (Uri.TryCreate(origin, UriKind.Absolute, out var fallbackUri))
            {
                host = fallbackUri.Host;
            }

            return new Fido2(new Fido2Configuration
            {
                RPID = host,
                RPName = "AnnaHub",
                Origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { origin }
            });
        }

        private string StoreChallenge(string optionsJson)
        {
            CleanupExpiredChallenges();
            string id = Guid.NewGuid().ToString("N");
            long exp = DateTimeOffset.UtcNow.Add(ChallengeTtl).ToUnixTimeMilliseconds();
            _challenges[id] = new PendingChallenge(optionsJson, exp);
            return id;
        }

        private string? TakeChallenge(string challengeId)
        {
            if (string.IsNullOrWhiteSpace(challengeId))
            {
                return null;
            }

            if (_challenges.TryRemove(challengeId, out var entry)
                && entry.ExpiresAtMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            {
                return entry.OptionsJson;
            }

            return null;
        }

        private void CleanupExpiredChallenges()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var kvp in _challenges)
            {
                if (kvp.Value.ExpiresAtMs <= now)
                {
                    _challenges.TryRemove(kvp.Key, out _);
                }
            }
        }

        private byte[] ComputeHmac(string payloadB64)
        {
            using var hmac = new HMACSHA256(_signingKey);
            return hmac.ComputeHash(Encoding.UTF8.GetBytes(payloadB64));
        }

        private static string Base64UrlEncode(byte[] data)
            => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static bool TryBase64UrlDecode(string input, out byte[]? result)
        {
            try
            {
                string padded = input.Replace('-', '+').Replace('_', '/');
                int mod = padded.Length % 4;
                if (mod == 2) padded += "==";
                else if (mod == 3) padded += "=";
                else if (mod != 0)
                {
                    result = null;
                    return false;
                }

                result = Convert.FromBase64String(padded);
                return true;
            }
            catch (FormatException)
            {
                result = null;
                return false;
            }
        }
    }
}
