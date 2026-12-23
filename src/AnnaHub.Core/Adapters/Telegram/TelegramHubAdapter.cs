using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AnnaHub.Contracts;
using AnnaHub.Core.Hub;
using AnnaHub.Core.Media;
using AnnaHub.Core.Storage;
using Newtonsoft.Json.Linq;
using QRCoder;
using TL;

namespace AnnaHub.Core.Adapters.Telegram
{
    public sealed class TelegramAdapterConfig
    {
        public int ApiId { get; set; }
        public string ApiHash { get; set; } = string.Empty;
        public string? SessionPath { get; set; }
        public string AuthMode { get; set; } = "qr";
        public string? PhoneNumber { get; set; }

        public static TelegramAdapterConfig Parse(string configJson)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(configJson) ? "{}" : configJson);
            var root = doc.RootElement;

            int apiId = 0;
            if (root.TryGetProperty("apiId", out var apiIdProp))
            {
                if (apiIdProp.ValueKind == JsonValueKind.Number && apiIdProp.TryGetInt32(out int num))
                {
                    apiId = num;
                }
                else if (apiIdProp.ValueKind == JsonValueKind.String && int.TryParse(apiIdProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    apiId = parsed;
                }
            }

            string apiHash = root.TryGetProperty("apiHash", out var hashProp) && hashProp.ValueKind == JsonValueKind.String
                ? hashProp.GetString() ?? string.Empty
                : string.Empty;

            string? sessionPath = root.TryGetProperty("sessionPath", out var spProp) && spProp.ValueKind == JsonValueKind.String
                ? spProp.GetString()
                : null;

            string authMode = root.TryGetProperty("authMode", out var modeProp) && modeProp.ValueKind == JsonValueKind.String
                ? (modeProp.GetString() ?? "qr").Trim().ToLowerInvariant()
                : "qr";
            if (authMode != "phone") authMode = "qr";

            string? phoneNumber = root.TryGetProperty("phoneNumber", out var phoneProp) && phoneProp.ValueKind == JsonValueKind.String
                ? phoneProp.GetString()
                : null;

            return new TelegramAdapterConfig
            {
                ApiId = apiId,
                ApiHash = apiHash.Trim(),
                SessionPath = string.IsNullOrWhiteSpace(sessionPath) ? null : sessionPath.Trim(),
                AuthMode = authMode,
                PhoneNumber = string.IsNullOrWhiteSpace(phoneNumber) ? null : phoneNumber.Trim()
            };
        }
    }

    public sealed class TelegramHubAdapter : IPlatformAdapter, IInteractiveAuthAdapter, IDisposable
    {
        public const long MaxAutoDownloadBytes = 25L * 1024L * 1024L;
        public const string DefaultDockerSessionDir = "/data/telegram";
        public const string DefaultSessionFileName = "telegram.session";

        private static int _loggerConfigured;
        private static readonly object SecretsLock = new();
        private static readonly Dictionary<string, int> ActiveSecretRefCounts = new(StringComparer.Ordinal);

        private sealed record TelegramMediaRef(
            Photo? Photo,
            Document? Document,
            string FileName,
            string MimeType);

        private readonly TelegramAdapterConfig _config;
        private readonly string _sessionPath;
        private readonly IHubRepository _repository;
        private readonly IHubMediaStore? _mediaStore;
        private readonly MediaProxyService? _mediaProxy;

        private readonly ConcurrentDictionary<long, User> _users = new();
        private readonly ConcurrentDictionary<long, ChatBase> _chats = new();
        private readonly ConcurrentDictionary<string, TelegramMediaRef> _mediaRefs = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _cachedMediaUrls = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _avatarUrlCache = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _avatarInFlight = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _avatarSemaphore = new(1, 1);

        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
        private readonly object _authLock = new();
        private TaskCompletionSource<string>? _pendingPasswordTcs;
        private TaskCompletionSource<string>? _pendingCodeTcs;
        private bool _secretsRegistered;

        private WTelegram.Client? _client;
        private CancellationTokenSource? _cts;
        private Task? _authTask;
        private volatile bool _requiresTwoFactorPassword;
        private volatile string? _authPrompt;
        private volatile string? _qrCodeData;
        private AdapterStatus _status = AdapterStatus.Disconnected;

        public TelegramHubAdapter(
            TelegramAdapterConfig config,
            IHubRepository repository,
            IHubMediaStore? mediaStore = null,
            MediaProxyService? mediaProxy = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
            _mediaStore = mediaStore;
            _mediaProxy = mediaProxy ?? mediaStore as MediaProxyService;
            _sessionPath = ResolveSessionPath(config.SessionPath);

            EnsureSafeWTelegramLogger();
            RegisterConfigSecrets();
        }

        public string Platform => HubPlatforms.Telegram;
        public string DisplayName => "Telegram";
        public string? SelfId { get; private set; }
        public string? SelfDisplayName { get; private set; }
        public AdapterStatus Status => _status;
        public string? QrCodeData => _qrCodeData;
        public bool RequiresTwoFactorPassword => _requiresTwoFactorPassword;
        public string? AuthPrompt => _authPrompt;
        public string SessionPath => _sessionPath;

        public HubCapabilities Capabilities { get; } = new()
        {
            SupportsGroups = true,
            SupportsThreads = false,
            SupportsReactions = false,
            SupportsRecall = true,
            SupportsTyping = false,
            SupportsReadReceipts = true,
            SupportsMediaUpload = true
        };

        public event EventHandler<HubAdapterEvent>? EventReceived;

        public static string GenerateQrDataUri(string payload, int pixelsPerModule = 8)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(payload);
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
            var png = new PngByteQRCode(data);
            byte[] bytes = png.GetGraphic(pixelsPerModule);
            return "data:image/png;base64," + Convert.ToBase64String(bytes);
        }

        public static string FormatUserChatId(long userId) => $"telegram:user:{userId}";
        public static string FormatGroupChatId(long chatId) => $"telegram:chat:{chatId}";
        public static string FormatChannelChatId(long channelId) => $"telegram:channel:{channelId}";
        public static string FormatMessageId(int messageId) => $"telegram:{messageId}";

        public static bool TryParseChatId(string chatId, out string kind, out long id)
        {
            kind = string.Empty;
            id = 0;
            if (string.IsNullOrWhiteSpace(chatId)) return false;

            string trimmed = chatId.Trim();
            if (trimmed.StartsWith("telegram:", StringComparison.OrdinalIgnoreCase))
            {
                string rest = trimmed.Substring("telegram:".Length);
                int sep = rest.IndexOf(':');
                if (sep > 0)
                {
                    string rawKind = rest.Substring(0, sep).Trim().ToLowerInvariant();
                    string rawId = rest.Substring(sep + 1).Trim();
                    if (rawKind is not ("user" or "chat" or "channel"))
                    {
                        return false;
                    }
                    return TryParseAndNormalizeId(rawId, rawKind, out kind, out id);
                }

                return TryParseAndNormalizeId(rest.Trim(), "user", out kind, out id);
            }

            return TryParseAndNormalizeId(trimmed, "user", out kind, out id);
        }

        private static bool TryParseAndNormalizeId(string rawId, string defaultKind, out string kind, out long id)
        {
            kind = string.Empty;
            id = 0;
            if (string.IsNullOrWhiteSpace(rawId)) return false;

            if (rawId.StartsWith("-100", StringComparison.Ordinal) &&
                long.TryParse(rawId.Substring(4), NumberStyles.None, CultureInfo.InvariantCulture, out long channelId) &&
                channelId > 0)
            {
                kind = "channel";
                id = channelId;
                return true;
            }

            if (!long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) ||
                parsed == long.MinValue)
            {
                return false;
            }

            if (parsed < 0)
            {
                kind = "chat";
                id = Math.Abs(parsed);
                return true;
            }

            kind = defaultKind;
            id = parsed;
            return true;
        }

        public static bool TryParseMessageId(string? messageId, out int tgMessageId)
        {
            tgMessageId = 0;
            if (string.IsNullOrWhiteSpace(messageId)) return false;

            string raw = messageId.Trim();
            if (raw.StartsWith("tgid:", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw.Substring("tgid:".Length);
            }
            else if (raw.StartsWith("telegram:msg:", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw.Substring("telegram:msg:".Length);
            }
            else if (raw.StartsWith("telegram:", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw.Substring("telegram:".Length);
            }
            else if (raw.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            {
                raw = raw.Substring("id:".Length);
            }

            int lastColon = raw.LastIndexOf(':');
            if (lastColon >= 0 && lastColon + 1 < raw.Length)
            {
                raw = raw.Substring(lastColon + 1);
            }

            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out tgMessageId) && tgMessageId > 0;
        }

        public static int ParseHistoryCursor(string? cursor)
        {
            if (string.IsNullOrWhiteSpace(cursor)) return 0;
            return TryParseMessageId(cursor, out int id) ? id : 0;
        }

        public static string ResolveSessionPath(string? configuredPath)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                return configuredPath.Trim();
            }

            string? envPath = Environment.GetEnvironmentVariable("TELEGRAM_SESSION_PATH");
            if (!string.IsNullOrWhiteSpace(envPath))
            {
                return envPath.Trim();
            }

            if (IsDirectoryExistingAndWritable(DefaultDockerSessionDir))
            {
                return Path.Combine(DefaultDockerSessionDir, DefaultSessionFileName);
            }

            return Path.Combine(Directory.GetCurrentDirectory(), "media-cache", ".telegram", DefaultSessionFileName);
        }

        public bool SubmitTwoFactorPassword(string password)
        {
            if (string.IsNullOrEmpty(password)) return false;

            TaskCompletionSource<string>? tcs;
            lock (_authLock)
            {
                tcs = _pendingPasswordTcs;
                if (tcs == null || tcs.Task.IsCompleted)
                {
                    return false;
                }
            }

            return tcs.TrySetResult(password);
        }

        public bool SubmitVerificationCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;
            string trimmed = code.Trim();

            TaskCompletionSource<string>? tcs;
            lock (_authLock)
            {
                tcs = _pendingCodeTcs;
                if (tcs == null || tcs.Task.IsCompleted)
                {
                    return false;
                }
            }

            return tcs.TrySetResult(trimmed);
        }

        public async Task StartAsync(CancellationToken ct = default)
        {
            await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_status is AdapterStatus.Connected or AdapterStatus.Connecting)
                {
                    return;
                }

                if (_config.ApiId <= 0 || string.IsNullOrWhiteSpace(_config.ApiHash))
                {
                    _status = AdapterStatus.Error;
                    _authPrompt = "Telegram apiId and apiHash are required.";
                    EmitStatus();
                    return;
                }

                RegisterConfigSecrets();
                _status = AdapterStatus.Connecting;
                _qrCodeData = null;
                _requiresTwoFactorPassword = false;
                _authPrompt = "Connecting to Telegram...";
                EmitStatus();

                _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var runToken = _cts.Token;
                _authTask = Task.Run(() => RunClientLoopAsync(runToken), runToken);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task StopAsync(CancellationToken ct = default)
        {
            await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var cts = _cts;
                _cts = null;
                try
                {
                    cts?.Cancel();
                }
                catch
                {
                }

                CancelPendingAuthPrompts();

                var authTask = _authTask;
                _authTask = null;
                if (authTask != null)
                {
                    try
                    {
                        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        waitCts.CancelAfter(TimeSpan.FromSeconds(5));
                        await authTask.WaitAsync(waitCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                DetachAndDisposeClient(Interlocked.Exchange(ref _client, null));
                cts?.Dispose();
                UnregisterConfigSecrets();

                _qrCodeData = null;
                _requiresTwoFactorPassword = false;
                _authPrompt = null;
                _status = AdapterStatus.Disconnected;
                EmitStatus();
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public void Dispose()
        {
            try
            {
                _cts?.Cancel();
            }
            catch
            {
            }
            CancelPendingAuthPrompts();
            DetachAndDisposeClient(Interlocked.Exchange(ref _client, null));
            UnregisterConfigSecrets();
            _cts?.Dispose();
            _cts = null;
        }

        private void DetachAndDisposeClient(WTelegram.Client? client)
        {
            if (client == null) return;
            try
            {
                client.OnUpdates -= OnUpdatesAsync;
                client.OnOther -= OnOtherAsync;
                client.Dispose();
            }
            catch
            {
            }
        }

        private async Task RunClientLoopAsync(CancellationToken ct)
        {
            WTelegram.Client? client = null;
            try
            {
                string? sessionDir = Path.GetDirectoryName(_sessionPath);
                if (!string.IsNullOrWhiteSpace(sessionDir))
                {
                    Directory.CreateDirectory(sessionDir);
                }
                RestrictSessionPermissions(_sessionPath);

                client = new WTelegram.Client(ConfigCallback);
                client.OnUpdates += OnUpdatesAsync;
                client.OnOther += OnOtherAsync;
                _client = client;

                await client.ConnectAsync().ConfigureAwait(false);
                RestrictSessionPermissions(_sessionPath);
                ct.ThrowIfCancellationRequested();

                bool sessionExists = File.Exists(_sessionPath);
                long sessionBytes = sessionExists ? new FileInfo(_sessionPath).Length : 0;
                Console.WriteLine($"[Telegram] ConnectAsync complete: sessionPath={_sessionPath}, exists={sessionExists}, size={sessionBytes}, userId={client.UserId}, hasUser={client.User != null}");

                User? user = await TryResumeExistingSessionAsync(client, ct).ConfigureAwait(false);
                if (user == null)
                {
                    Console.WriteLine($"[Telegram] Session resume returned null; falling back to authMode={_config.AuthMode}");
                    if (_config.AuthMode == "phone" && !string.IsNullOrWhiteSpace(_config.PhoneNumber))
                    {
                        user = await LoginWithPhoneAsync(client, _config.PhoneNumber!, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        user = await LoginWithQrAnd2FaAsync(client, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    Console.WriteLine($"[Telegram] Resumed existing session for userId={user.id}");
                }

                if (user == null)
                {
                    throw new InvalidOperationException("Telegram login did not return an authorized user.");
                }

                RestrictSessionPermissions(_sessionPath);
                _users[user.id] = user;
                SelfId = FormatUserChatId(user.id);
                SelfDisplayName = BuildUserDisplayName(user);
                _qrCodeData = null;
                _requiresTwoFactorPassword = false;
                _authPrompt = null;
                _status = AdapterStatus.Connected;
                EmitStatus();

                try
                {
                    await SyncDirectoryAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch
                {
                    // Best-effort initial directory sync
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Clean shutdown
            }
            catch (Exception ex)
            {
                _qrCodeData = null;
                _requiresTwoFactorPassword = false;
                _authPrompt = SanitizeErrorMessage(ex);
                _status = AdapterStatus.Error;
                EmitStatus();
            }
            finally
            {
                if (ct.IsCancellationRequested && client != null && ReferenceEquals(_client, client))
                {
                    Interlocked.CompareExchange(ref _client, null, client);
                    DetachAndDisposeClient(client);
                }
            }
        }

        private async Task<User?> TryResumeExistingSessionAsync(WTelegram.Client client, CancellationToken ct)
        {
            if (client.User != null)
            {
                return client.User;
            }

            if (!File.Exists(_sessionPath))
            {
                Console.WriteLine($"[Telegram] TryResume: session file missing at {_sessionPath}");
                return null;
            }

            try
            {
                if (new FileInfo(_sessionPath).Length == 0)
                {
                    Console.WriteLine("[Telegram] TryResume: session file is empty");
                    return null;
                }

                if (client.UserId != 0)
                {
                    try
                    {
                        var users = await client.Users_GetUsers(new InputUserBase[] { InputUser.Self }).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        var selfUser = users?.OfType<User>().FirstOrDefault(u => u.id == client.UserId)
                            ?? users?.OfType<User>().FirstOrDefault();
                        if (selfUser != null)
                        {
                            return selfUser;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[Telegram] TryResume Users_GetUsers failed: {SanitizeErrorMessage(ex)}");
                        if (!IsSessionInvalidatedError(ex))
                        {
                            throw;
                        }
                        return null;
                    }
                }

                string? needed = await client.Login(null).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                Console.WriteLine($"[Telegram] TryResume Login(null): needed={needed ?? "null"}, hasUser={client.User != null}, userId={client.UserId}");
                if (needed == null && client.User != null)
                {
                    return client.User;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (RpcException ex) when (IsSessionInvalidatedError(ex))
            {
                Console.Error.WriteLine($"[Telegram] TryResume session invalidated: {SanitizeErrorMessage(ex)}");
                return null;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Telegram] TryResume failed: {SanitizeErrorMessage(ex)}");
                throw;
            }

            return null;
        }

        private static bool IsSessionInvalidatedError(Exception ex)
        {
            if (ex is RpcException rpc)
            {
                string msg = rpc.Message ?? string.Empty;
                return msg.Contains("AUTH_KEY_UNREGISTERED", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("SESSION_REVOKED", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("SESSION_EXPIRED", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("USER_DEACTIVATED", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("AUTH_KEY_INVALID", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("AUTH_KEY_DUPLICATED", StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        private async Task<User> LoginWithPhoneAsync(WTelegram.Client client, string phoneNumber, CancellationToken ct)
        {
            string? needed = await client.Login(phoneNumber).ConfigureAwait(false);
            while (needed != null)
            {
                ct.ThrowIfCancellationRequested();
                if (string.Equals(needed, "verification_code", StringComparison.OrdinalIgnoreCase))
                {
                    _qrCodeData = null;
                    _requiresTwoFactorPassword = false;
                    _authPrompt = "Enter the verification code sent to your Telegram app.";
                    _status = AdapterStatus.QrRequired;
                    EmitStatus();

                    string code = await WaitForVerificationCodeAsync(ct).ConfigureAwait(false);
                    needed = await client.Login(code).ConfigureAwait(false);
                }
                else if (string.Equals(needed, "password", StringComparison.OrdinalIgnoreCase))
                {
                    needed = await PromptPasswordWithRetryAsync(
                        hint: null,
                        async password => await client.Login(password).ConfigureAwait(false),
                        ct).ConfigureAwait(false);
                }
                else
                {
                    throw new InvalidOperationException($"Unsupported Telegram login step: {needed}");
                }
            }

            if (client.User == null)
            {
                throw new InvalidOperationException("Telegram phone login completed without user profile.");
            }

            return client.User;
        }

        private async Task<User> LoginWithQrAnd2FaAsync(WTelegram.Client client, CancellationToken ct)
        {
            try
            {
                return await client.LoginWithQRCode(
                    qrDisplay: (loginUrl, expirationUtc) =>
                    {
                        try
                        {
                            _qrCodeData = GenerateQrDataUri(loginUrl);
                            _requiresTwoFactorPassword = false;
                            _authPrompt = $"Scan with Telegram app (expires {expirationUtc:HH:mm:ss} UTC)";
                            _status = AdapterStatus.QrRequired;
                            EmitStatus();
                        }
                        catch (Exception ex)
                        {
                            _authPrompt = SanitizeErrorMessage(ex);
                            _status = AdapterStatus.Error;
                            EmitStatus();
                        }
                    },
                    except_ids: null,
                    logoutFirst: false,
                    ct: ct).ConfigureAwait(false);
            }
            catch (RpcException ex) when (string.Equals(ex.Message, "SESSION_PASSWORD_NEEDED", StringComparison.OrdinalIgnoreCase))
            {
                return await CompleteTwoFactorAsync(client, ct).ConfigureAwait(false);
            }
        }

        private async Task<User> CompleteTwoFactorAsync(WTelegram.Client client, CancellationToken ct)
        {
            var passwordInfo = await client.Account_GetPassword().ConfigureAwait(false);
            return await PromptPasswordWithRetryAsync(
                passwordInfo.hint,
                async password =>
                {
                    var currentInfo = await client.Account_GetPassword().ConfigureAwait(false);
                    var srp = await WTelegram.Client.InputCheckPassword(currentInfo, password).ConfigureAwait(false);
                    var auth = await client.Auth_CheckPassword(srp).ConfigureAwait(false);
                    return client.LoginAlreadyDone(auth);
                },
                ct).ConfigureAwait(false);
        }

        private async Task<T> PromptPasswordWithRetryAsync<T>(
            string? hint,
            Func<string, Task<T>> submitAsync,
            CancellationToken ct)
        {
            string? prefixError = null;
            string hintPart = !string.IsNullOrWhiteSpace(hint) ? $" (hint: {hint})" : string.Empty;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                _qrCodeData = null;
                _requiresTwoFactorPassword = true;
                _authPrompt = prefixError != null
                    ? $"{prefixError} Enter your Telegram 2FA password{hintPart}."
                    : $"Enter your Telegram Two-Step Verification (2FA) password{hintPart}.";
                _status = AdapterStatus.QrRequired;
                EmitStatus();

                string password = await WaitForPasswordAsync(ct).ConfigureAwait(false);
                RegisterSensitiveValue(password);
                try
                {
                    return await submitAsync(password).ConfigureAwait(false);
                }
                catch (RpcException ex) when (ex.Message.StartsWith("PASSWORD_HASH_INVALID", StringComparison.OrdinalIgnoreCase))
                {
                    prefixError = "Incorrect 2FA password.";
                }
                finally
                {
                    UnregisterSensitiveValue(password);
                }
            }
        }

        private async Task<string> WaitForPasswordAsync(CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_authLock)
            {
                _pendingPasswordTcs = tcs;
            }

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            try
            {
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_authLock)
                {
                    if (ReferenceEquals(_pendingPasswordTcs, tcs))
                    {
                        _pendingPasswordTcs = null;
                    }
                }
            }
        }

        private async Task<string> WaitForVerificationCodeAsync(CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_authLock)
            {
                _pendingCodeTcs = tcs;
            }

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            try
            {
                return await tcs.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_authLock)
                {
                    if (ReferenceEquals(_pendingCodeTcs, tcs))
                    {
                        _pendingCodeTcs = null;
                    }
                }
            }
        }

        private void CancelPendingAuthPrompts()
        {
            TaskCompletionSource<string>? pwdTcs;
            TaskCompletionSource<string>? codeTcs;
            lock (_authLock)
            {
                pwdTcs = _pendingPasswordTcs;
                codeTcs = _pendingCodeTcs;
                _pendingPasswordTcs = null;
                _pendingCodeTcs = null;
            }

            pwdTcs?.TrySetCanceled();
            codeTcs?.TrySetCanceled();
        }

        private string? ConfigCallback(string what) => what switch
        {
            "api_id" => _config.ApiId.ToString(CultureInfo.InvariantCulture),
            "api_hash" => _config.ApiHash,
            "session_pathname" => _sessionPath,
            "phone_number" => _config.AuthMode == "phone" ? _config.PhoneNumber : null,
            // Interactive secrets are always awaited asynchronously, never blocked here.
            "verification_code" => null,
            "password" => null,
            "first_name" => null,
            "last_name" => null,
            _ => null
        };

        private Task OnOtherAsync(IObject arg)
        {
            return Task.CompletedTask;
        }

        private async Task OnUpdatesAsync(UpdatesBase updates)
        {
            if (updates == null) return;
            try
            {
                updates.CollectUsersChats(_users, _chats);
            }
            catch
            {
            }

            if (updates is UpdateShortMessage usm)
            {
                bool isOut = usm.flags.HasFlag(UpdateShortMessage.Flags.out_);
                long senderUid = isOut ? (_client?.UserId ?? 0) : usm.user_id;
                string chatId = FormatUserChatId(usm.user_id);
                string senderId = isOut ? (SelfId ?? FormatUserChatId(senderUid)) : FormatUserChatId(usm.user_id);
                string senderName = ResolveSenderName(senderUid, senderId);
                string senderAvatar = GetCachedAvatarUrl(senderId);
                if (string.IsNullOrEmpty(senderAvatar)) QueueSenderAvatarIfMissing(senderUid, senderId);
                var dto = new HubMessageDto
                {
                    Platform = Platform,
                    ChatId = chatId,
                    MessageId = FormatMessageId(usm.id),
                    SenderId = senderId,
                    SenderName = senderName,
                    SenderAvatarUrl = senderAvatar,
                    Timestamp = ToUnixMs(usm.date),
                    ReplyToMessageId = usm.reply_to is MessageReplyHeader r ? FormatMessageId(r.reply_to_msg_id) : string.Empty,
                    IsOutgoing = isOut,
                    Segments = new List<HubSegmentDto> { new() { Type = "text", Text = usm.message ?? string.Empty } }
                };
                EmitMessageEvent("message.created", dto);
                return;
            }

            if (updates is UpdateShortChatMessage uscm)
            {
                bool isOut = uscm.flags.HasFlag(UpdateShortChatMessage.Flags.out_);
                string chatId = FormatGroupChatId(uscm.chat_id);
                string senderId = FormatUserChatId(uscm.from_id);
                string senderAvatar = GetCachedAvatarUrl(senderId);
                if (string.IsNullOrEmpty(senderAvatar)) QueueSenderAvatarIfMissing(uscm.from_id, senderId);
                var dto = new HubMessageDto
                {
                    Platform = Platform,
                    ChatId = chatId,
                    MessageId = FormatMessageId(uscm.id),
                    SenderId = senderId,
                    SenderName = ResolveSenderName(uscm.from_id, senderId),
                    SenderAvatarUrl = senderAvatar,
                    Timestamp = ToUnixMs(uscm.date),
                    ReplyToMessageId = uscm.reply_to is MessageReplyHeader r ? FormatMessageId(r.reply_to_msg_id) : string.Empty,
                    IsOutgoing = isOut,
                    Segments = new List<HubSegmentDto> { new() { Type = "text", Text = uscm.message ?? string.Empty } }
                };
                EmitMessageEvent("message.created", dto);
                return;
            }

            foreach (var update in updates.UpdateList)
            {
                try
                {
                    switch (update)
                    {
                        case UpdateNewMessage unm when unm.message is Message msg:
                        {
                            var dto = await MapMessageAsync(msg, emitMediaDownload: true, CancellationToken.None).ConfigureAwait(false);
                            if (dto != null) EmitMessageEvent("message.created", dto);
                            break;
                        }
                        case UpdateNewChannelMessage uncm when uncm.message is Message cmsg:
                        {
                            var dto = await MapMessageAsync(cmsg, emitMediaDownload: true, CancellationToken.None).ConfigureAwait(false);
                            if (dto != null) EmitMessageEvent("message.created", dto);
                            break;
                        }
                        case UpdateEditMessage uem when uem.message is Message emsg:
                        {
                            var dto = await MapMessageAsync(emsg, emitMediaDownload: true, CancellationToken.None).ConfigureAwait(false);
                            if (dto != null) EmitMessageEvent("message.updated", dto);
                            break;
                        }
                        case UpdateEditChannelMessage uecm when uecm.message is Message ecmsg:
                        {
                            var dto = await MapMessageAsync(ecmsg, emitMediaDownload: true, CancellationToken.None).ConfigureAwait(false);
                            if (dto != null) EmitMessageEvent("message.updated", dto);
                            break;
                        }
                        case UpdateReadHistoryInbox urhi:
                        {
                            string readChatId = PeerToChatId(urhi.peer);
                            if (!string.IsNullOrEmpty(readChatId))
                            {
                                if (urhi.still_unread_count == 0)
                                {
                                    await _repository.MarkChatReadAsync(Platform, readChatId, CancellationToken.None).ConfigureAwait(false);
                                }
                                EventReceived?.Invoke(this, new HubAdapterEvent
                                {
                                    Platform = Platform,
                                    Event = "message.read",
                                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                    Data = new JObject
                                    {
                                        ["chat_id"] = readChatId,
                                        ["max_id"] = FormatMessageId(urhi.max_id),
                                        ["still_unread_count"] = urhi.still_unread_count
                                    }
                                });
                            }
                            break;
                        }
                        case UpdateReadChannelInbox urchi:
                        {
                            string readChannelId = FormatChannelChatId(urchi.channel_id);
                            if (urchi.still_unread_count == 0)
                            {
                                await _repository.MarkChatReadAsync(Platform, readChannelId, CancellationToken.None).ConfigureAwait(false);
                            }
                            EventReceived?.Invoke(this, new HubAdapterEvent
                            {
                                Platform = Platform,
                                Event = "message.read",
                                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                Data = new JObject
                                {
                                    ["chat_id"] = readChannelId,
                                    ["max_id"] = FormatMessageId(urchi.max_id),
                                    ["still_unread_count"] = urchi.still_unread_count
                                }
                            });
                            break;
                        }
                        case UpdateDeleteMessages udm when udm.messages != null:
                        {
                            foreach (int mid in udm.messages)
                            {
                                EventReceived?.Invoke(this, new HubAdapterEvent
                                {
                                    Platform = Platform,
                                    Event = "message.recalled",
                                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                    Data = new JObject
                                    {
                                        ["message_id"] = FormatMessageId(mid)
                                    }
                                });
                            }
                            break;
                        }
                        case UpdateDeleteChannelMessages udcm when udcm.messages != null:
                        {
                            string channelChatId = FormatChannelChatId(udcm.channel_id);
                            foreach (int mid in udcm.messages)
                            {
                                EventReceived?.Invoke(this, new HubAdapterEvent
                                {
                                    Platform = Platform,
                                    Event = "message.recalled",
                                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                    Data = new JObject
                                    {
                                        ["chat_id"] = channelChatId,
                                        ["message_id"] = FormatMessageId(mid)
                                    }
                                });
                            }
                            break;
                        }
                    }
                }
                catch
                {
                    // Never allow one malformed update to break the update stream
                }
            }
        }

        public async Task SyncDirectoryAsync(CancellationToken ct = default)
        {
            var client = RequireConnectedClient();
            var dialogs = await client.Messages_GetAllDialogs().ConfigureAwait(false);
            dialogs.CollectUsersChats(_users, _chats);

            var msgById = new Dictionary<string, MessageBase>(StringComparer.Ordinal);
            if (dialogs.messages != null)
            {
                foreach (var m in dialogs.messages)
                {
                    if (m == null) continue;
                    string key = $"{PeerToChatId(m.Peer)}#{m.ID}";
                    msgById[key] = m;
                }
            }

            Dictionary<string, HubChatDto> existingMap;
            try
            {
                existingMap = await LoadExistingChatsMapAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                existingMap = new Dictionary<string, HubChatDto>(StringComparer.Ordinal);
            }

            var contacts = new List<HubContactDto>();
            var groups = new List<HubGroupDto>();
            var avatarQueue = new List<(string ChatId, IPeerInfo Peer, string Title, string ChatType, string LastMsgId, string Preview, long LastTs, int Unread)>();

            foreach (var dBase in dialogs.dialogs ?? Array.Empty<DialogBase>())
            {
                if (dBase is not Dialog d || d.peer == null) continue;
                string chatId = PeerToChatId(d.peer);
                if (string.IsNullOrEmpty(chatId)) continue;

                string chatType = "private";
                string title = chatId;
                IPeerInfo? avatarPeer = null;
                if (d.peer is PeerUser pu && _users.TryGetValue(pu.user_id, out var u))
                {
                    title = BuildUserDisplayName(u);
                    chatType = "private";
                    avatarPeer = u;
                }
                else if (d.peer is PeerChat pc && _chats.TryGetValue(pc.chat_id, out var c))
                {
                    title = c.Title ?? chatId;
                    chatType = "group";
                    avatarPeer = c;
                }
                else if (d.peer is PeerChannel pch && _chats.TryGetValue(pch.channel_id, out var ch))
                {
                    title = ch.Title ?? chatId;
                    chatType = ch is Channel chan && chan.flags.HasFlag(Channel.Flags.broadcast) ? "channel" : "group";
                    avatarPeer = ch;
                }

                string preview = string.Empty;
                long lastTs = 0;
                string lastMsgId = d.top_message > 0 ? FormatMessageId(d.top_message) : string.Empty;
                if (msgById.TryGetValue($"{chatId}#{d.top_message}", out var topMsg) && topMsg is Message fullMsg)
                {
                    lastTs = ToUnixMs(fullMsg.date);
                    preview = BuildPreview(fullMsg);
                }

                string cachedAvatar = GetCachedAvatarUrl(chatId);
                existingMap.TryGetValue(chatId, out var existingChat);
                await _repository.UpsertChatAsync(new HubChatDto
                {
                    Platform = Platform,
                    ChatId = chatId,
                    ChatType = chatType,
                    Title = title,
                    AvatarUrl = string.IsNullOrEmpty(cachedAvatar) ? (existingChat?.AvatarUrl ?? string.Empty) : cachedAvatar,
                    LastMessageId = lastMsgId,
                    LastMessagePreview = preview,
                    LastMessageTime = lastTs,
                    UnreadCount = d.unread_count,
                    IsPinned = existingChat?.IsPinned ?? false,
                    IsMuted = existingChat?.IsMuted ?? false
                }, ct).ConfigureAwait(false);

                if (avatarPeer != null && string.IsNullOrEmpty(cachedAvatar) && !_avatarUrlCache.ContainsKey(chatId))
                {
                    avatarQueue.Add((chatId, avatarPeer, title, chatType, lastMsgId, preview, lastTs, d.unread_count));
                }
            }

            foreach (var u in _users.Values)
            {
                if (u.IsBot || u.flags.HasFlag(User.Flags.deleted)) continue;
                string uid = FormatUserChatId(u.id);
                contacts.Add(new HubContactDto
                {
                    Platform = Platform,
                    UserId = uid,
                    DisplayName = BuildUserDisplayName(u),
                    Remark = string.Empty,
                    AvatarUrl = GetCachedAvatarUrl(uid),
                    CategoryName = "Telegram",
                    CategoryOrder = 0
                });
            }

            foreach (var c in _chats.Values)
            {
                if (c is Chat chat && !chat.flags.HasFlag(Chat.Flags.deactivated))
                {
                    string gid = FormatGroupChatId(chat.id);
                    groups.Add(new HubGroupDto
                    {
                        Platform = Platform,
                        GroupId = gid,
                        Name = chat.title ?? gid,
                        AvatarUrl = GetCachedAvatarUrl(gid),
                        MemberCount = chat.participants_count
                    });
                }
                else if (c is Channel channel && !channel.flags.HasFlag(Channel.Flags.left))
                {
                    string gid = FormatChannelChatId(channel.id);
                    groups.Add(new HubGroupDto
                    {
                        Platform = Platform,
                        GroupId = gid,
                        Name = channel.title ?? gid,
                        AvatarUrl = GetCachedAvatarUrl(gid),
                        MemberCount = channel.participants_count
                    });
                }
            }

            if (avatarQueue.Count > 0 && _mediaProxy != null)
            {
                var bgCt = _cts?.Token ?? ct;
                _ = Task.Run(() => SyncAvatarsInBackgroundAsync(client, avatarQueue, bgCt), CancellationToken.None);
            }

            if (contacts.Count > 0)
            {
                await _repository.UpsertContactsAsync(Platform, contacts, ct).ConfigureAwait(false);
                EventReceived?.Invoke(this, new HubAdapterEvent
                {
                    Platform = Platform,
                    Event = "contacts.synced",
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Data = JArray.FromObject(contacts)
                });
            }

            if (groups.Count > 0)
            {
                await _repository.UpsertGroupsAsync(Platform, groups, ct).ConfigureAwait(false);
                EventReceived?.Invoke(this, new HubAdapterEvent
                {
                    Platform = Platform,
                    Event = "groups.synced",
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Data = JArray.FromObject(groups)
                });
            }
        }

        public async Task<HubMessageDto> SendMessageAsync(
            string chatId,
            IReadOnlyList<HubSegmentDto> segments,
            string? replyToMessageId = null,
            string? clientMsgId = null,
            CancellationToken ct = default)
        {
            var client = RequireConnectedClient();
            var peer = await ResolveInputPeerAsync(chatId, ct).ConfigureAwait(false);

            int replyToId = 0;
            if (TryParseMessageId(replyToMessageId, out int parsedReply))
            {
                replyToId = parsedReply;
            }

            var textBuilder = new StringBuilder();
            var mediaSegments = new List<HubSegmentDto>();

            foreach (var seg in segments ?? Array.Empty<HubSegmentDto>())
            {
                if (seg == null) continue;
                string segType = (seg.Type ?? string.Empty).Trim().ToLowerInvariant();
                if (segType == "reply" && replyToId == 0 && TryParseMessageId(seg.TargetId, out int segReply))
                {
                    replyToId = segReply;
                }
                else if (segType == "text")
                {
                    textBuilder.Append(seg.Text ?? string.Empty);
                }
                else if (segType == "face")
                {
                    textBuilder.Append(!string.IsNullOrEmpty(seg.Text) ? seg.Text : $"[Emoji:{seg.TargetId}]");
                }
                else if (segType is "at" or "mention")
                {
                    textBuilder.Append(!string.IsNullOrEmpty(seg.Text) ? seg.Text : $"@{seg.TargetName ?? seg.TargetId}");
                }
                else if (segType is "image" or "audio" or "video" or "file")
                {
                    mediaSegments.Add(seg);
                }
            }

            string caption = textBuilder.ToString();
            Message? lastSent = null;

            if (mediaSegments.Count > 0)
            {
                for (int i = 0; i < mediaSegments.Count; i++)
                {
                    var seg = mediaSegments[i];
                    var loaded = await LoadOutgoingMediaAsync(seg, ct).ConfigureAwait(false);
                    if (loaded == null)
                    {
                        throw new InvalidOperationException($"Unable to load outgoing media for segment type '{seg.Type}'.");
                    }

                    string fileName = !string.IsNullOrWhiteSpace(seg.FileName) ? seg.FileName : loaded.FileName ?? $"upload{ExtensionForMime(loaded.MimeType)}";
                    await using var ms = new MemoryStream(loaded.Data, writable: false);
                    var uploaded = await client.UploadFileAsync(ms, fileName).ConfigureAwait(false);

                    string segType = (seg.Type ?? "file").Trim().ToLowerInvariant();
                    string? tgMime = segType switch
                    {
                        "image" => "photo",
                        "video" => "video",
                        _ => !string.IsNullOrWhiteSpace(seg.MimeType) ? seg.MimeType : loaded.MimeType
                    };

                    string partCaption = i == 0 ? caption : string.Empty;
                    int partReply = i == 0 ? replyToId : 0;
                    lastSent = await client.SendMediaAsync(peer, partCaption, uploaded, tgMime, partReply).ConfigureAwait(false);
                }
            }
            else
            {
                lastSent = await client.SendMessageAsync(peer, caption, reply_to_msg_id: replyToId).ConfigureAwait(false);
            }

            if (lastSent != null)
            {
                var dto = await MapMessageAsync(lastSent, emitMediaDownload: false, ct).ConfigureAwait(false);
                if (dto != null)
                {
                    dto.Platform = Platform;
                    dto.ChatId = chatId;
                    dto.IsOutgoing = true;
                    return dto;
                }
            }

            return new HubMessageDto
            {
                Platform = Platform,
                ChatId = chatId,
                MessageId = clientMsgId ?? Guid.NewGuid().ToString("N"),
                SenderId = SelfId ?? string.Empty,
                SenderName = SelfDisplayName ?? "Me",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ReplyToMessageId = replyToId > 0 ? FormatMessageId(replyToId) : string.Empty,
                IsOutgoing = true,
                Segments = new List<HubSegmentDto>(segments ?? Array.Empty<HubSegmentDto>())
            };
        }

        public async Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(
            string chatId,
            string? cursor,
            int limit,
            CancellationToken ct = default)
        {
            var client = RequireConnectedClient();
            var peer = await ResolveInputPeerAsync(chatId, ct).ConfigureAwait(false);
            int effectiveLimit = Math.Clamp(limit, 1, 100);
            int offsetId = ParseHistoryCursor(cursor);

            var history = await client.Messages_GetHistory(
                peer,
                offset_id: offsetId,
                limit: effectiveLimit).ConfigureAwait(false);

            history.CollectUsersChats(_users, _chats);

            var items = new List<HubMessageDto>();
            int oldestId = 0;

            foreach (var msgBase in history.Messages ?? Array.Empty<MessageBase>())
            {
                if (msgBase is not Message msg) continue;
                var dto = await MapMessageAsync(msg, emitMediaDownload: false, ct).ConfigureAwait(false);
                if (dto == null) continue;
                dto.ChatId = chatId;
                items.Add(dto);

                if (oldestId == 0 || msg.id < oldestId)
                {
                    oldestId = msg.id;
                }
            }

            bool hasMore = items.Count >= effectiveLimit && oldestId > 1;
            return new HubPageResult<HubMessageDto>
            {
                Items = items,
                HasMore = hasMore,
                NextCursor = hasMore ? $"tgid:{oldestId}" : null,
                Complete = !hasMore
            };
        }

        public async Task<AdapterMediaResult?> FetchMediaAsync(string mediaIdOrUrl, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(mediaIdOrUrl)) return null;

            if (LocalOutgoingMediaResolver.IsLocalHubMediaCandidate(mediaIdOrUrl))
            {
                var resolution = await LocalOutgoingMediaResolver.ResolveSourceAsync(
                    mediaIdOrUrl,
                    declaredMimeType: null,
                    fileName: null,
                    _mediaStore,
                    maxBytes: MaxAutoDownloadBytes,
                    ct: ct).ConfigureAwait(false);
                return resolution.Media;
            }

            if (_mediaRefs.TryGetValue(mediaIdOrUrl, out var mediaRef))
            {
                var bytes = await DownloadMediaRefBytesAsync(mediaRef, ct).ConfigureAwait(false);
                if (bytes != null && bytes.Length > 0)
                {
                    return new AdapterMediaResult(bytes, mediaRef.MimeType, mediaRef.FileName);
                }
            }

            return null;
        }

        public async Task<HubMessageDto?> FetchMessageAsync(string chatId, string messageId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(chatId) || !TryParseMessageId(messageId, out int tgMessageId))
            {
                return null;
            }

            var client = RequireConnectedClient();
            if (!TryParseChatId(chatId, out string kind, out long peerId))
            {
                return null;
            }

            Messages_MessagesBase? result;
            if (kind == "channel")
            {
                if (!_chats.TryGetValue(peerId, out var cb) || cb is not Channel ch)
                {
                    return null;
                }
                result = await client.Channels_GetMessages(
                    new InputChannel(ch.id, ch.access_hash),
                    new InputMessage[] { new InputMessageID { id = tgMessageId } }).ConfigureAwait(false);
            }
            else
            {
                result = await client.Messages_GetMessages(
                    new InputMessage[] { new InputMessageID { id = tgMessageId } }).ConfigureAwait(false);
            }

            if (result == null) return null;
            result.CollectUsersChats(_users, _chats);
            var msg = result.Messages?.OfType<Message>().FirstOrDefault(m => m.id == tgMessageId);
            if (msg == null) return null;

            var dto = await MapMessageAsync(msg, emitMediaDownload: true, ct).ConfigureAwait(false);
            if (dto != null)
            {
                dto.ChatId = chatId;
            }
            return dto;
        }

        public async Task<string?> ResolveMediaUrlAsync(string resourceId, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(resourceId)) return null;
            string? existing = TryGetLiveCachedMediaUrl(resourceId);
            if (!string.IsNullOrEmpty(existing))
            {
                return existing;
            }

            if (_mediaRefs.TryGetValue(resourceId, out var mediaRef))
            {
                return await CacheTelegramMediaAsync(resourceId, mediaRef, ct).ConfigureAwait(false);
            }

            return null;
        }

        public async Task<bool> MarkReadAsync(string chatId, CancellationToken ct = default)
        {
            var client = RequireConnectedClient();
            var peer = await ResolveInputPeerAsync(chatId, ct).ConfigureAwait(false);
            if (TryParseChatId(chatId, out string kind, out long id) && kind == "channel" && _chats.TryGetValue(id, out var cb) && cb is Channel channel)
            {
                await client.Channels_ReadHistory(channel, max_id: 0).ConfigureAwait(false);
                return true;
            }

            await client.Messages_ReadHistory(peer, max_id: 0).ConfigureAwait(false);
            return true;
        }

        public async Task<bool> RecallMessageAsync(string chatId, string messageId, CancellationToken ct = default)
        {
            if (!TryParseMessageId(messageId, out int tgMsgId)) return false;

            var client = RequireConnectedClient();
            if (TryParseChatId(chatId, out string kind, out long id) && kind == "channel")
            {
                if (!_chats.TryGetValue(id, out var cb) || cb is not Channel channel)
                {
                    await SyncDirectoryAsync(ct).ConfigureAwait(false);
                    if (!_chats.TryGetValue(id, out cb) || cb is not Channel loadedChannel)
                    {
                        return false;
                    }
                    channel = loadedChannel;
                }

                await client.Channels_DeleteMessages(channel, tgMsgId).ConfigureAwait(false);
                return true;
            }

            await client.Messages_DeleteMessages(new[] { tgMsgId }, revoke: true).ConfigureAwait(false);
            return true;
        }

        private async Task<HubMessageDto?> MapMessageAsync(Message msg, bool emitMediaDownload, CancellationToken ct)
        {
            string chatId = PeerToChatId(msg.peer_id);
            if (string.IsNullOrEmpty(chatId)) return null;

            bool isOutgoing = msg.flags.HasFlag(Message.Flags.out_);
            long senderUserId = 0;
            if (msg.from_id is PeerUser fromUser)
            {
                senderUserId = fromUser.user_id;
            }
            else if (isOutgoing)
            {
                senderUserId = _client?.UserId ?? 0;
            }
            else if (msg.peer_id is PeerUser peerUser)
            {
                senderUserId = peerUser.user_id;
            }

            string senderId = senderUserId > 0 ? FormatUserChatId(senderUserId) : chatId;
            string senderName = ResolveSenderName(senderUserId, senderId);
            string senderAvatar = GetCachedAvatarUrl(senderId);
            if (string.IsNullOrEmpty(senderAvatar) && senderUserId > 0)
            {
                QueueSenderAvatarIfMissing(senderUserId, senderId);
            }
            string replyTo = msg.reply_to is MessageReplyHeader r ? FormatMessageId(r.reply_to_msg_id) : string.Empty;

            var segments = new List<HubSegmentDto>();
            if (msg.media != null)
            {
                var mediaSeg = await MapMediaSegmentAsync(msg.media, emitMediaDownload, ct).ConfigureAwait(false);
                if (mediaSeg != null)
                {
                    segments.Add(mediaSeg);
                }
            }

            if (!string.IsNullOrEmpty(msg.message))
            {
                segments.Add(new HubSegmentDto { Type = "text", Text = msg.message });
            }

            if (segments.Count == 0)
            {
                segments.Add(new HubSegmentDto { Type = "text", Text = string.Empty });
            }

            return new HubMessageDto
            {
                Platform = Platform,
                ChatId = chatId,
                MessageId = FormatMessageId(msg.id),
                SenderId = senderId,
                SenderName = senderName,
                SenderAvatarUrl = senderAvatar,
                Timestamp = ToUnixMs(msg.date),
                ReplyToMessageId = replyTo,
                IsOutgoing = isOutgoing,
                Segments = segments
            };
        }

        private async Task<HubSegmentDto?> MapMediaSegmentAsync(MessageMedia media, bool emitMediaDownload, CancellationToken ct)
        {
            if (media is MessageMediaPhoto mmp && mmp.photo is Photo photo)
            {
                string refId = $"tg:photo:{photo.id}";
                string fileName = $"tg_photo_{photo.id}.jpg";
                var mediaRef = new TelegramMediaRef(photo, null, fileName, "image/jpeg");
                _mediaRefs[refId] = mediaRef;

                string? url = null;
                if (emitMediaDownload)
                {
                    url = await CacheTelegramMediaAsync(refId, mediaRef, ct).ConfigureAwait(false);
                }
                else
                {
                    url = TryGetLiveCachedMediaUrl(refId);
                }

                return new HubSegmentDto
                {
                    Type = "image",
                    FileId = refId,
                    FileName = fileName,
                    MimeType = "image/jpeg",
                    Url = url
                };
            }

            if (media is MessageMediaDocument mmd && mmd.document is Document doc)
            {
                string refId = $"tg:doc:{doc.id}";
                string mime = string.IsNullOrWhiteSpace(doc.mime_type) ? "application/octet-stream" : doc.mime_type;
                string? attrFileName = doc.attributes?.OfType<DocumentAttributeFilename>().FirstOrDefault()?.file_name;
                bool isSticker = doc.attributes?.OfType<DocumentAttributeSticker>().Any() == true;
                bool isVoice = doc.attributes?.OfType<DocumentAttributeAudio>().Any(a => a.flags.HasFlag(DocumentAttributeAudio.Flags.voice)) == true;
                bool isVideo = doc.attributes?.OfType<DocumentAttributeVideo>().Any() == true || mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

                string segType;
                if (isSticker && string.Equals(mime, "image/webp", StringComparison.OrdinalIgnoreCase))
                {
                    segType = "image";
                }
                else if (isVoice || mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                {
                    segType = "audio";
                }
                else if (isVideo)
                {
                    segType = "video";
                }
                else if (mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    segType = "image";
                }
                else
                {
                    segType = "file";
                }

                string fileName = !string.IsNullOrWhiteSpace(attrFileName)
                    ? attrFileName
                    : $"tg_doc_{doc.id}{ExtensionForMime(mime)}";

                var mediaRef = new TelegramMediaRef(null, doc, fileName, mime);
                _mediaRefs[refId] = mediaRef;

                string? url = null;
                bool shouldAutoDownload = emitMediaDownload &&
                    !isVideo &&
                    doc.size > 0 &&
                    doc.size <= MaxAutoDownloadBytes &&
                    !(isSticker && !string.Equals(mime, "image/webp", StringComparison.OrdinalIgnoreCase));

                if (shouldAutoDownload)
                {
                    url = await CacheTelegramMediaAsync(refId, mediaRef, ct).ConfigureAwait(false);
                }
                else
                {
                    url = TryGetLiveCachedMediaUrl(refId);
                }

                return new HubSegmentDto
                {
                    Type = segType,
                    FileId = refId,
                    FileName = fileName,
                    MimeType = mime,
                    FileSize = doc.size,
                    Url = url
                };
            }

            return null;
        }

        private string? TryGetLiveCachedMediaUrl(string refId)
        {
            if (!_cachedMediaUrls.TryGetValue(refId, out var existing) || string.IsNullOrEmpty(existing))
            {
                return null;
            }
            if (_mediaProxy != null && !_mediaProxy.CachedFileExists(existing))
            {
                _cachedMediaUrls.TryRemove(refId, out _);
                return null;
            }
            return existing;
        }

        private async Task<string?> CacheTelegramMediaAsync(string refId, TelegramMediaRef mediaRef, CancellationToken ct)
        {
            if (_mediaProxy == null) return null;
            string? existing = TryGetLiveCachedMediaUrl(refId);
            if (!string.IsNullOrEmpty(existing))
            {
                return existing;
            }

            try
            {
                byte[]? bytes = await DownloadMediaRefBytesAsync(mediaRef, ct).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) return null;

                await using var ms = new MemoryStream(bytes, writable: false);
                bool isImage = mediaRef.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
                bool isVideo = mediaRef.MimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
                var (_, url) = await _mediaProxy.SaveUploadAsync(
                    ms,
                    mediaRef.FileName,
                    mediaRef.MimeType,
                    ct,
                    compressImage1024: isImage,
                    transcodeVideo540p: isVideo).ConfigureAwait(false);
                _cachedMediaUrls[refId] = url;
                return url;
            }
            catch
            {
                return null;
            }
        }

        private async Task<byte[]?> DownloadMediaRefBytesAsync(TelegramMediaRef mediaRef, CancellationToken ct)
        {
            var client = _client;
            if (client == null || _status != AdapterStatus.Connected) return null;

            await using var ms = new MemoryStream();
            if (mediaRef.Photo != null)
            {
                await client.DownloadFileAsync(mediaRef.Photo, ms).ConfigureAwait(false);
                return ms.ToArray();
            }

            if (mediaRef.Document != null)
            {
                await client.DownloadFileAsync(mediaRef.Document, ms).ConfigureAwait(false);
                return ms.ToArray();
            }

            return null;
        }

        private async Task<AdapterMediaResult?> LoadOutgoingMediaAsync(HubSegmentDto seg, CancellationToken ct)
        {
            var resolution = await LocalOutgoingMediaResolver.ResolveAsync(
                seg,
                _mediaStore,
                maxBytes: MaxAutoDownloadBytes,
                ct: ct).ConfigureAwait(false);
            return resolution.Media;
        }

        private async Task<InputPeer> ResolveInputPeerAsync(string chatId, CancellationToken ct)
        {
            if (!TryParseChatId(chatId, out string kind, out long id))
            {
                throw new ArgumentException($"Invalid Telegram chat_id: {chatId}", nameof(chatId));
            }

            if (TryGetCachedInputPeer(kind, id, out var cached))
            {
                return cached;
            }

            await SyncDirectoryAsync(ct).ConfigureAwait(false);

            if (TryGetCachedInputPeer(kind, id, out var refreshed))
            {
                return refreshed;
            }

            throw new InvalidOperationException($"Telegram peer not found in cache for '{chatId}'. Sync dialogs first.");
        }

        private bool TryGetCachedInputPeer(string kind, long id, out InputPeer peer)
        {
            peer = InputPeer.Self;
            if (kind == "user" && _users.TryGetValue(id, out var user))
            {
                peer = user.ToInputPeer();
                return true;
            }
            if ((kind == "chat" || kind == "channel") && _chats.TryGetValue(id, out var chat))
            {
                peer = chat.ToInputPeer();
                return true;
            }
            return false;
        }

        private WTelegram.Client RequireConnectedClient()
        {
            var client = _client;
            if (client == null || _status != AdapterStatus.Connected)
            {
                throw new InvalidOperationException("Telegram adapter is not connected.");
            }
            return client;
        }

        private string PeerToChatId(Peer? peer) => peer switch
        {
            PeerUser pu => FormatUserChatId(pu.user_id),
            PeerChat pc => FormatGroupChatId(pc.chat_id),
            PeerChannel pch => FormatChannelChatId(pch.channel_id),
            _ => string.Empty
        };

        private void QueueSenderAvatarIfMissing(long userId, string senderId)
        {
            if (userId <= 0 || string.IsNullOrEmpty(senderId) || _mediaProxy == null) return;
            if (_avatarUrlCache.ContainsKey(senderId)) return;
            if (!_users.TryGetValue(userId, out var user)) return;
            var client = _client;
            if (client == null || _status != AdapterStatus.Connected) return;
            if (!_avatarInFlight.TryAdd(senderId, 1)) return;

            var bgCt = _cts?.Token ?? CancellationToken.None;
            _ = Task.Run(async () =>
            {
                bool acquired = false;
                try
                {
                    await _avatarSemaphore.WaitAsync(bgCt).ConfigureAwait(false);
                    acquired = true;
                    if (bgCt.IsCancellationRequested || _status != AdapterStatus.Connected || !ReferenceEquals(_client, client))
                    {
                        return;
                    }
                    if (_avatarUrlCache.ContainsKey(senderId)) return;

                    using var ms = new MemoryStream();
                    await client.DownloadProfilePhotoAsync(user, ms, big: false).ConfigureAwait(false);
                    if (ms.Length == 0)
                    {
                        _avatarUrlCache[senderId] = string.Empty;
                        return;
                    }

                    ms.Position = 0;
                    string safeName = $"tg_avatar_{senderId.Replace(':', '_')}.jpg";
                    var (_, url) = await _mediaProxy.SaveUploadAsync(ms, safeName, "image/jpeg", bgCt, persistent: true).ConfigureAwait(false);
                    _avatarUrlCache[senderId] = url;
                }
                catch
                {
                }
                finally
                {
                    if (acquired) _avatarSemaphore.Release();
                    _avatarInFlight.TryRemove(senderId, out _);
                }
            }, CancellationToken.None);
        }

        private string GetCachedAvatarUrl(string? peerKey)
        {
            if (string.IsNullOrEmpty(peerKey)) return string.Empty;
            return _avatarUrlCache.TryGetValue(peerKey, out var url) ? url : string.Empty;
        }

        private async Task<Dictionary<string, HubChatDto>> LoadExistingChatsMapAsync(CancellationToken ct)
        {
            var map = new Dictionary<string, HubChatDto>(StringComparer.Ordinal);
            string? cursor = null;
            for (int page = 0; page < 10; page++)
            {
                var res = await _repository.ListChatsAsync(Platform, cursor, 200, ct).ConfigureAwait(false);
                if (res.Items != null)
                {
                    foreach (var c in res.Items)
                    {
                        if (!string.IsNullOrEmpty(c.ChatId))
                        {
                            map[c.ChatId] = c;
                        }
                    }
                }
                if (!res.HasMore || string.IsNullOrEmpty(res.NextCursor))
                {
                    break;
                }
                cursor = res.NextCursor;
            }
            return map;
        }

        private async Task SyncAvatarsInBackgroundAsync(
            WTelegram.Client client,
            List<(string ChatId, IPeerInfo Peer, string Title, string ChatType, string LastMsgId, string Preview, long LastTs, int Unread)> items,
            CancellationToken ct)
        {
            if (_mediaProxy == null) return;
            bool acquired = false;
            try
            {
                await _avatarSemaphore.WaitAsync(ct).ConfigureAwait(false);
                acquired = true;

                Dictionary<string, HubChatDto> existingMap;
                try
                {
                    existingMap = await LoadExistingChatsMapAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    existingMap = new Dictionary<string, HubChatDto>(StringComparer.Ordinal);
                }

                foreach (var item in items)
                {
                    if (ct.IsCancellationRequested || _status != AdapterStatus.Connected || !ReferenceEquals(_client, client))
                    {
                        break;
                    }
                    if (_avatarUrlCache.ContainsKey(item.ChatId) || !_avatarInFlight.TryAdd(item.ChatId, 1))
                    {
                        continue;
                    }

                    try
                    {
                        using var ms = new MemoryStream();
                        await client.DownloadProfilePhotoAsync(item.Peer, ms, big: false).ConfigureAwait(false);
                        if (ms.Length == 0)
                        {
                            _avatarUrlCache[item.ChatId] = string.Empty;
                            continue;
                        }

                        ms.Position = 0;
                        string safeName = $"tg_avatar_{item.ChatId.Replace(':', '_')}.jpg";
                        var (_, url) = await _mediaProxy.SaveUploadAsync(ms, safeName, "image/jpeg", ct, persistent: true).ConfigureAwait(false);
                        _avatarUrlCache[item.ChatId] = url;

                        existingMap.TryGetValue(item.ChatId, out var existing);
                        var updatedChat = new HubChatDto
                        {
                            Platform = Platform,
                            ChatId = item.ChatId,
                            ChatType = item.ChatType,
                            Title = item.Title,
                            AvatarUrl = url,
                            LastMessageId = existing != null && existing.LastMessageTime >= item.LastTs && !string.IsNullOrEmpty(existing.LastMessageId)
                                ? existing.LastMessageId
                                : item.LastMsgId,
                            LastMessagePreview = existing != null && existing.LastMessageTime >= item.LastTs && !string.IsNullOrEmpty(existing.LastMessagePreview)
                                ? existing.LastMessagePreview
                                : item.Preview,
                            LastMessageTime = existing != null ? Math.Max(existing.LastMessageTime, item.LastTs) : item.LastTs,
                            UnreadCount = existing != null ? Math.Max(existing.UnreadCount, item.Unread) : item.Unread,
                            IsPinned = existing?.IsPinned ?? false,
                            IsMuted = existing?.IsMuted ?? false
                        };
                        await _repository.UpsertChatAsync(updatedChat, ct).ConfigureAwait(false);
                        EventReceived?.Invoke(this, new HubAdapterEvent
                        {
                            Platform = Platform,
                            Event = "chat.updated",
                            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                            Data = JToken.FromObject(updatedChat)
                        });
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[Telegram] avatar fetch skipped for {item.ChatId}: {SanitizeErrorMessage(ex)}");
                    }
                    finally
                    {
                        _avatarInFlight.TryRemove(item.ChatId, out _);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            finally
            {
                if (acquired) _avatarSemaphore.Release();
            }
        }

        private string ResolveSenderName(long userId, string fallback)
        {
            if (userId > 0 && _users.TryGetValue(userId, out var u))
            {
                return BuildUserDisplayName(u);
            }
            if (!string.IsNullOrWhiteSpace(fallback) && TryParseChatId(fallback, out string kind, out long peerId))
            {
                if ((kind == "channel" || kind == "chat") && _chats.TryGetValue(peerId, out var ch) && !string.IsNullOrWhiteSpace(ch.Title))
                {
                    return ch.Title;
                }
                if (kind == "user" && _users.TryGetValue(peerId, out var fu))
                {
                    return BuildUserDisplayName(fu);
                }
            }
            return fallback;
        }

        private static string BuildUserDisplayName(User user)
        {
            string full = $"{user.first_name} {user.last_name}".Trim();
            if (!string.IsNullOrEmpty(full)) return full;
            if (!string.IsNullOrWhiteSpace(user.username)) return "@" + user.username;
            return user.id.ToString(CultureInfo.InvariantCulture);
        }

        private static string BuildPreview(Message msg)
        {
            if (!string.IsNullOrWhiteSpace(msg.message))
            {
                string trimmed = msg.message.Trim();
                return trimmed.Length > 120 ? trimmed.Substring(0, 120) : trimmed;
            }
            if (msg.media is MessageMediaPhoto) return "[Photo]";
            if (msg.media is MessageMediaDocument mmd && mmd.document is Document doc)
            {
                if (doc.attributes?.OfType<DocumentAttributeSticker>().Any() == true) return "[Sticker]";
                if (doc.attributes?.OfType<DocumentAttributeAudio>().Any(a => a.flags.HasFlag(DocumentAttributeAudio.Flags.voice)) == true) return "[Voice]";
                if (doc.attributes?.OfType<DocumentAttributeVideo>().Any() == true) return "[Video]";
                return "[File]";
            }
            return string.Empty;
        }

        private static string ExtensionForMime(string? mime) => (mime ?? string.Empty).ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "video/mp4" => ".mp4",
            "video/webm" => ".webm",
            "audio/ogg" => ".ogg",
            "audio/mpeg" => ".mp3",
            "audio/mp4" => ".m4a",
            "application/pdf" => ".pdf",
            _ => ".bin"
        };

        private static long ToUnixMs(DateTime dt)
        {
            var utc = dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            return new DateTimeOffset(utc).ToUnixTimeMilliseconds();
        }

        private static bool IsDirectoryExistingAndWritable(string dirPath)
        {
            try
            {
                if (!Directory.Exists(dirPath)) return false;
                string probe = Path.Combine(dirPath, $".write-probe-{Guid.NewGuid():N}");
                using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.WriteByte(0);
                }
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void RegisterConfigSecrets()
        {
            if (_secretsRegistered) return;
            _secretsRegistered = true;
            RegisterSensitiveValue(_config.ApiHash);
            RegisterSensitiveValue(_config.PhoneNumber);
        }

        private void UnregisterConfigSecrets()
        {
            if (!_secretsRegistered) return;
            _secretsRegistered = false;
            UnregisterSensitiveValue(_config.ApiHash);
            UnregisterSensitiveValue(_config.PhoneNumber);
        }

        private static void RegisterSensitiveValue(string? value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 4) return;
            lock (SecretsLock)
            {
                ActiveSecretRefCounts.TryGetValue(value, out int count);
                ActiveSecretRefCounts[value] = count + 1;
            }
        }

        private static void UnregisterSensitiveValue(string? value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 4) return;
            lock (SecretsLock)
            {
                if (!ActiveSecretRefCounts.TryGetValue(value, out int count)) return;
                if (count <= 1)
                {
                    ActiveSecretRefCounts.Remove(value);
                }
                else
                {
                    ActiveSecretRefCounts[value] = count - 1;
                }
            }
        }

        public static string RedactSecrets(string? input)
        {
            if (string.IsNullOrEmpty(input)) return string.Empty;
            string result = input;
            string[] snapshot;
            lock (SecretsLock)
            {
                if (ActiveSecretRefCounts.Count == 0) return result;
                snapshot = ActiveSecretRefCounts.Keys.ToArray();
            }

            foreach (string secret in snapshot)
            {
                if (secret.Length >= 4 && result.Contains(secret, StringComparison.OrdinalIgnoreCase))
                {
                    result = result.Replace(secret, "[redacted]", StringComparison.OrdinalIgnoreCase);
                }
            }

            return result;
        }

        private static void RestrictSessionPermissions(string sessionPath)
        {
            if (OperatingSystem.IsWindows()) return;
            try
            {
                string? sessionDir = Path.GetDirectoryName(sessionPath);
                if (!string.IsNullOrWhiteSpace(sessionDir) && Directory.Exists(sessionDir))
                {
                    File.SetUnixFileMode(
                        sessionDir,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }

                if (File.Exists(sessionPath))
                {
                    File.SetUnixFileMode(
                        sessionPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch
            {
                // Best-effort hardening on filesystems that do not support POSIX permissions.
            }
        }

        private static void EnsureSafeWTelegramLogger()
        {
            if (Interlocked.CompareExchange(ref _loggerConfigured, 1, 0) != 0)
            {
                return;
            }

            // Keep WTelegram logs quiet and never emit secrets (api_hash, phone, codes, 2FA password).
            WTelegram.Helpers.Log = (lvl, str) =>
            {
                if (lvl < 3 || string.IsNullOrWhiteSpace(str)) return;
                if (str.Contains("password", StringComparison.OrdinalIgnoreCase) ||
                    str.Contains("verification_code", StringComparison.OrdinalIgnoreCase) ||
                    str.Contains("api_hash", StringComparison.OrdinalIgnoreCase) ||
                    str.Contains("phone_number", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                Console.Error.WriteLine($"[WTelegram:{lvl}] {RedactSecrets(str)}");
            };
        }

        private string SanitizeErrorMessage(Exception ex)
        {
            string msg = ex.Message ?? "Telegram error.";
            if (!string.IsNullOrEmpty(_config.ApiHash))
            {
                msg = msg.Replace(_config.ApiHash, "[redacted]", StringComparison.OrdinalIgnoreCase);
            }
            if (!string.IsNullOrEmpty(_config.PhoneNumber))
            {
                msg = msg.Replace(_config.PhoneNumber, "[redacted]", StringComparison.OrdinalIgnoreCase);
            }
            return RedactSecrets(msg);
        }

        private void EmitMessageEvent(string eventName, HubMessageDto dto)
        {
            EventReceived?.Invoke(this, new HubAdapterEvent
            {
                Platform = Platform,
                Event = eventName,
                Timestamp = dto.Timestamp > 0 ? dto.Timestamp : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = JToken.FromObject(dto)
            });
        }

        private void EmitStatus()
        {
            var data = new JObject
            {
                ["platform"] = Platform,
                ["connected"] = _status == AdapterStatus.Connected,
                ["status"] = _status.ToString().ToLowerInvariant(),
                ["requires_2fa"] = _requiresTwoFactorPassword
            };

            if (!string.IsNullOrEmpty(_qrCodeData))
            {
                data["qr_code"] = _qrCodeData;
            }
            if (!string.IsNullOrEmpty(_authPrompt))
            {
                data["auth_prompt"] = _authPrompt;
            }
            if (!string.IsNullOrEmpty(SelfId))
            {
                data["self_id"] = SelfId;
            }
            if (!string.IsNullOrEmpty(SelfDisplayName))
            {
                data["self_name"] = SelfDisplayName;
            }

            EventReceived?.Invoke(this, new HubAdapterEvent
            {
                Platform = Platform,
                Event = "platform.status",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = data
            });
        }
    }
}
