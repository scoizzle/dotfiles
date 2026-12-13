#!/usr/bin/env dotnet run
#:package ModelContextProtocol@2.4.1
#:package Microsoft.Extensions.Hosting@10.0.14
#:property TargetFramework=net11.0

// notify-bot: a stdio MCP (Model Context Protocol) server that wakes a Grok Bot
// assistant through its authenticated webhook, plus a small command line for
// storing those credentials securely. See README.md next to this file.
//
// Registered MCP clients launch the published binary, not `dotnet run`, so the
// caller's project, global.json, and build output cannot interfere. Use
// `dotnet run --file notify-bot.cs` only while developing.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

if (args.Length > 0 && NotifyBotCli.Subcommands.Contains(args[0]))
{
    Environment.ExitCode = await NotifyBotCli.RunAsync(args);
    return;
}

var builder = Host.CreateApplicationBuilder(args);

// stdout carries the MCP protocol. Drop logging so nothing corrupts it.
builder.Logging.ClearProviders();

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithTools<NotifyBotTools>(NotifyJsonContext.Default.Options);

await builder.Build().RunAsync();

/// <summary>The outcome a caller reports back to Grok Bot.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<NotifyStatus>))]
public enum NotifyStatus
{
    done,
    blocked,
    failed,
    progress,
}

// Source-generated JSON metadata keeps the tool free of trimming warnings.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(NotifyStatus))]
internal partial class NotifyJsonContext : JsonSerializerContext;

[McpServerToolType]
public sealed class NotifyBotTools
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [McpServerTool(Name = "notify_bot")]
    [Description("Notify a Grok Bot assistant via its webhook that work finished, is blocked, failed, or has progress. " +
        "POSTs a short summary to the assistant's authenticated webhook.")]
    public static async Task<string> NotifyBot(
        [Description("Outcome: done, blocked, failed, or progress.")] NotifyStatus status,
        [Description("One or two sentences on what happened or what is needed.")] string summary,
        [Description("Optional URL with more detail, such as a pull request.")] string? link = null,
        [Description("Optional source label, such as the repo or thread name.")] string? source = null,
        [Description("Optional bot name; credentials come from the environment, the OS credential store, or a 0600 config file.")] string? bot = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return "notify_bot failed: summary is required and must not be blank.";
        }

        var botName = CredentialStore.NormalizeBot(bot);
        if (botName is null)
        {
            return "notify_bot failed: bot name may only use letters, digits, dot, dash, and underscore.";
        }

        var lookup = CredentialStore.Load(botName);
        if (lookup.Credentials is null)
        {
            return $"notify_bot failed: {lookup.Error}";
        }

        var credentials = lookup.Credentials;
        if (!CredentialStore.TryValidateWebhookUrl(credentials.Url, out var error))
        {
            return $"notify_bot failed: {error}";
        }

        var payload = new JsonObject
        {
            ["status"] = status.ToString(),
            ["summary"] = summary,
        };
        if (!string.IsNullOrWhiteSpace(link))
        {
            payload["link"] = link;
        }

        if (!string.IsNullOrWhiteSpace(source))
        {
            payload["source"] = source;
        }

        // No automatic redirects: a redirect would turn the signed POST into a
        // bodyless GET and could look like success.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { Timeout = Timeout };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, credentials.Url)
                {
                    Content = new StringContent(
                        payload.ToJsonString(),
                        Encoding.UTF8,
                        "application/json"),
                };
                // Added without validation because the value is a whole header,
                // for example "Bearer abc" or a bare token.
                request.Headers.TryAddWithoutValidation("Authorization", credentials.Auth);
                request.Headers.TryAddWithoutValidation("User-Agent", "notify-bot-mcp/1.0");

                using var response = await client.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var detail = Truncate(Redact(body, credentials.Auth), 300);

                if ((int)response.StatusCode is >= 300 and < 400)
                {
                    return $"notify_bot failed ({status}): HTTP {(int)response.StatusCode} {response.ReasonPhrase}; " +
                        "redirects are not followed.";
                }

                return response.IsSuccessStatusCode
                    ? $"notify_bot sent ({status}): HTTP {(int)response.StatusCode} {response.ReasonPhrase}."
                    : $"notify_bot failed ({status}): HTTP {(int)response.StatusCode} {response.ReasonPhrase}." +
                      (detail.Length > 0 ? $" Response: {detail}" : string.Empty);
            }
            catch (Exception ex) when (
                !cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or TaskCanceledException or IOException)
            {
                // One retry, and only for transport problems: a timeout or a
                // connection error. A non-success HTTP status already returned.
                if (attempt >= 2)
                {
                    return $"notify_bot failed ({status}): {Describe(ex)} after {attempt} attempts.";
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Never let an unexpected fault escape into the MCP host.
                return $"notify_bot failed ({status}): {Describe(ex)}";
            }
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => $"no response within {Timeout.TotalSeconds:0}s",
        HttpRequestException http => http.HttpRequestError is { } error
            ? $"{error}: {http.Message}"
            : http.Message,
        _ => $"{ex.GetType().Name}: {ex.Message}",
    };

    private static string Redact(string body, string auth)
    {
        var result = body.Replace(auth, "[redacted]", StringComparison.OrdinalIgnoreCase);
        var space = auth.IndexOf(' ');
        if (space >= 0)
        {
            var token = auth[(space + 1)..];
            if (token.Length >= 6)
            {
                result = result.Replace(token, "[redacted]", StringComparison.OrdinalIgnoreCase);
            }
        }

        return result;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value.Trim() : value[..max].Trim() + "...";
}

internal sealed record BotCredentials(string Url, string Auth, string Source);

internal sealed record CredentialLookup(BotCredentials? Credentials, string? Error);

/// <summary>
/// Finds a bot's URL and Authorization value in this order: environment,
/// macOS Keychain, Windows Credential Manager, then a 0600 JSON file under the
/// XDG config directory on Unix. Nothing here writes to stdout, so it is safe
/// inside the MCP server.
/// </summary>
internal static class CredentialStore
{
    internal const string DefaultBot = "jarvis";
    internal const string ServiceName = "grokbot-webhook";
    internal const string ForceFileVariable = "GROKBOT_FORCE_FILE";

    internal static string? NormalizeBot(string? bot)
    {
        var name = string.IsNullOrWhiteSpace(bot) ? DefaultBot : bot.Trim().ToLowerInvariant();
        return name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            ? name
            : null;
    }

    internal static string UrlVariable(string bot) =>
        BotVariable("GROKBOT_WEBHOOK_URL", bot);

    internal static string AuthVariable(string bot) =>
        BotVariable("GROKBOT_WEBHOOK_AUTH", bot);

    private static string BotVariable(string prefix, string bot)
    {
        if (bot == DefaultBot)
        {
            return prefix;
        }

        // Environment variable names cannot hold a dash or dot.
        var suffix = string.Concat(bot.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));
        return $"{prefix}_{suffix}";
    }

    internal static string ConfigDirectory =>
        Path.Combine(
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg
                ? xdg
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
            "grokbot");

    internal static string ConfigPath(string bot) => Path.Combine(ConfigDirectory, $"{bot}.json");

    /// <summary>Force the file store on Unix only; Windows always uses Credential Manager.</summary>
    internal static bool UseFileStore() =>
        !OperatingSystem.IsWindows() &&
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ForceFileVariable));

    internal static bool TryValidateWebhookUrl(string raw, out string? error)
    {
        error = null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = "the webhook URL must be absolute and start with http:// or https://.";
            return false;
        }

        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            error = "plain http:// is allowed only for loopback hosts (localhost, 127.0.0.0/8, ::1); use https.";
            return false;
        }

        return true;
    }

    /// <summary>Trims surrounding whitespace and rejects header injection.</summary>
    internal static bool TryCleanAuth(string? raw, out string auth, out string? error)
    {
        auth = (raw ?? string.Empty).Trim();
        error = null;
        if (auth.Length == 0)
        {
            error = "the Authorization header value is empty.";
            return false;
        }

        if (auth.Contains('\r') || auth.Contains('\n'))
        {
            error = "the Authorization header value must not contain CR or LF.";
            return false;
        }

        return true;
    }

    internal static CredentialLookup Load(string bot)
    {
        var urlVariable = UrlVariable(bot);
        var authVariable = AuthVariable(bot);
        var url = Environment.GetEnvironmentVariable(urlVariable);
        var auth = Environment.GetEnvironmentVariable(authVariable);

        if (!string.IsNullOrWhiteSpace(url) || !string.IsNullOrWhiteSpace(auth))
        {
            if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(auth))
            {
                return new(null, $"{urlVariable} and {authVariable} must both be set, or both be unset so stored credentials can be used.");
            }

            if (!TryCleanAuth(auth, out var envAuth, out var authError))
            {
                return new(null, $"{authVariable} is invalid: {authError}");
            }

            return new(new BotCredentials(url.Trim(), envAuth, $"environment variables {urlVariable} and {authVariable}"), null);
        }

        if (OperatingSystem.IsMacOS() && !UseFileStore())
        {
            var keychain = LoadFromKeychain(bot);
            if (keychain.Credentials is not null || keychain.Error is not null)
            {
                return keychain;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            return LoadFromCredentialManager(bot);
        }

        return LoadFromFile(bot);
    }

    internal static CredentialLookup LoadFromKeychain(string bot)
    {
        var result = MacKeychain.Read(bot);
        if (result.Json is null)
        {
            return result.Error is null
                ? new(null, null)
                : new(null, result.Error);
        }

        return Parse(result.Json, $"macOS Keychain (service {ServiceName}, account {bot})");
    }

    internal static CredentialLookup LoadFromCredentialManager(string bot)
    {
        var result = WindowsCredentialManager.Read(bot);
        if (result.Json is null)
        {
            return new(null, result.Error ??
                $"no Windows Credential Manager entry for target {WindowsCredentialManager.Target(bot)}");
        }

        return Parse(result.Json, $"Windows Credential Manager (target {WindowsCredentialManager.Target(bot)})");
    }

    internal static CredentialLookup LoadFromFile(string bot)
    {
        if (OperatingSystem.IsWindows())
        {
            return new(null, "the 0600 file store is not used on Windows; use Windows Credential Manager.");
        }

        var path = ConfigPath(bot);
        if (!File.Exists(path))
        {
            return new(null,
                $"no credentials for bot '{bot}'. Run the binary with `set-key --bot {bot}`, " +
                $"or set {UrlVariable(bot)} and {AuthVariable(bot)}.");
        }

        var mode = File.GetUnixFileMode(path);
        var unsafeBits = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((mode & unsafeBits) != 0)
        {
            return new(null,
                $"{path} is accessible by group or others (mode {Mode(mode)}). " +
                "It must be 0600; run `chmod 600` on it.");
        }

        try
        {
            return Parse(File.ReadAllText(path), $"file {path} (mode {Mode(mode)})");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(null, $"could not read {path}: {ex.Message}");
        }
    }

    private static CredentialLookup Parse(string json, string source)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("url", out var url) &&
                root.TryGetProperty("auth", out var auth) &&
                url.GetString() is { } urlValue &&
                auth.GetString() is { } authValue)
            {
                var cleanUrl = urlValue.Trim();
                if (cleanUrl.Length == 0)
                {
                    return new(null, $"stored credentials in {source} have an empty \"url\".");
                }

                if (!TryCleanAuth(authValue, out var cleanAuth, out var authError))
                {
                    return new(null, $"stored credentials in {source} are invalid: {authError}");
                }

                return new(new BotCredentials(cleanUrl, cleanAuth, source), null);
            }
        }
        catch (JsonException)
        {
            // Fall through to the shared error.
        }

        return new(null, $"stored credentials in {source} must be JSON with non-empty \"url\" and \"auth\" strings.");
    }

    internal static bool Save(string bot, string url, string auth, out string message)
    {
        var json = new JsonObject { ["url"] = url, ["auth"] = auth }.ToJsonString();

        if (OperatingSystem.IsMacOS() && !UseFileStore())
        {
            var error = MacKeychain.Write(bot, json);
            message = error ?? $"stored credentials for '{bot}' in the macOS Keychain (service {ServiceName}, account {bot}).";
            return error is null;
        }

        if (OperatingSystem.IsWindows())
        {
            var result = WindowsCredentialManager.Write(bot, json);
            message = result.Error ??
                $"stored credentials for '{bot}' in Windows Credential Manager (target {WindowsCredentialManager.Target(bot)}).";
            return result.Error is null;
        }

        try
        {
            Directory.CreateDirectory(ConfigDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = ConfigPath(bot);
            // Create the secret-bearing file at 0600 and rename it into place,
            // so an older 0644 file never holds the new value while readable.
            var temporary = Path.Combine(ConfigDirectory, $".{bot}.{Guid.NewGuid():N}.tmp");
            try
            {
                var fileOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
                };
                using (var stream = new FileStream(temporary, fileOptions))
                {
                    stream.Write(Encoding.UTF8.GetBytes(json));
                }

                File.Move(temporary, path, overwrite: true);
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }

            message = $"stored credentials for '{bot}' in {path} (mode 0600).";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message = $"could not write {ConfigPath(bot)}: {ex.Message}";
            return false;
        }
    }

    internal static bool Clear(string bot, out string message)
    {
        var removed = new List<string>();

        if (OperatingSystem.IsMacOS() && !UseFileStore())
        {
            var deleted = MacKeychain.Delete(bot);
            if (deleted.Error is not null)
            {
                message = deleted.Error;
                return false;
            }

            if (deleted.Removed)
            {
                removed.Add($"macOS Keychain (service {ServiceName}, account {bot})");
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var deleted = WindowsCredentialManager.Delete(bot);
            if (deleted.Error is not null)
            {
                message = deleted.Error;
                return false;
            }

            if (deleted.Removed)
            {
                removed.Add($"Windows Credential Manager (target {WindowsCredentialManager.Target(bot)})");
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            var path = ConfigPath(bot);
            if (File.Exists(path))
            {
                try
                {
                    File.Delete(path);
                    removed.Add($"file {path}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    message = $"could not delete {path}: {ex.Message}";
                    return false;
                }
            }
        }

        message = removed.Count == 0
            ? $"no stored credentials for '{bot}'."
            : $"removed credentials for '{bot}' from {string.Join(" and ", removed)}.";
        return true;
    }

    private static string Mode(UnixFileMode mode) =>
        "0" + Convert.ToString((int)mode & 0x1FF, 8).PadLeft(3, '0');
}

/// <summary>
/// macOS Keychain generic passwords through the Security framework, so the
/// value is written and read without the `security` command line tool (which
/// prompts on a TTY and truncates long password data).
/// </summary>
internal static class MacKeychain
{
    private const string CoreFoundationPath = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string SecurityPath = "/System/Library/Frameworks/Security.framework/Security";
    private const uint Utf8Encoding = 0x08000100;
    private const int ErrSecSuccess = 0;
    private const int ErrSecItemNotFound = -25300;
    private const int ErrSecDuplicateItem = -25299;

    private static readonly IntPtr CoreFoundation = NativeLibrary.Load(CoreFoundationPath);
    private static readonly IntPtr Security = NativeLibrary.Load(SecurityPath);
    private static readonly IntPtr DictionaryKeyCallbacks =
        NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryKeyCallBacks");
    private static readonly IntPtr DictionaryValueCallbacks =
        NativeLibrary.GetExport(CoreFoundation, "kCFTypeDictionaryValueCallBacks");
    private static readonly IntPtr Class = Symbol("kSecClass");
    private static readonly IntPtr ClassGenericPassword = Symbol("kSecClassGenericPassword");
    private static readonly IntPtr AttrService = Symbol("kSecAttrService");
    private static readonly IntPtr AttrAccount = Symbol("kSecAttrAccount");
    private static readonly IntPtr ValueData = Symbol("kSecValueData");
    private static readonly IntPtr ReturnData = Symbol("kSecReturnData");
    private static readonly IntPtr MatchLimit = Symbol("kSecMatchLimit");
    private static readonly IntPtr MatchLimitOne = Symbol("kSecMatchLimitOne");
    private static readonly IntPtr True = Marshal.ReadIntPtr(NativeLibrary.GetExport(CoreFoundation, "kCFBooleanTrue"));

    private static IntPtr Symbol(string name) => Marshal.ReadIntPtr(NativeLibrary.GetExport(Security, name));

    internal static (string? Json, string? Error) Read(string bot)
    {
        using var scope = new CfObjects();
        var query = scope.NewDictionary();
        scope.Set(query, Class, ClassGenericPassword);
        scope.Set(query, AttrService, scope.NewString(CredentialStore.ServiceName));
        scope.Set(query, AttrAccount, scope.NewString(bot));
        scope.Set(query, ReturnData, True);
        scope.Set(query, MatchLimit, MatchLimitOne);

        var status = SecItemCopyMatching(query, out var data);
        if (status == ErrSecItemNotFound)
        {
            return (null, null);
        }

        if (status != ErrSecSuccess)
        {
            return (null, $"macOS Keychain read failed with status {status}.");
        }

        try
        {
            var length = CFDataGetLength(data);
            if (length <= 0)
            {
                return (null, "the macOS Keychain item is empty or unreadable.");
            }

            var bytes = new byte[(int)length];
            Marshal.Copy(CFDataGetBytePtr(data), bytes, 0, bytes.Length);
            return (Encoding.UTF8.GetString(bytes), null);
        }
        finally
        {
            CFRelease(data);
        }
    }

    internal static string? Write(string bot, string json)
    {
        using var scope = new CfObjects();
        var service = scope.NewString(CredentialStore.ServiceName);
        var account = scope.NewString(bot);
        var data = scope.NewData(Encoding.UTF8.GetBytes(json));

        var attributes = scope.NewDictionary();
        scope.Set(attributes, Class, ClassGenericPassword);
        scope.Set(attributes, AttrService, service);
        scope.Set(attributes, AttrAccount, account);
        scope.Set(attributes, ValueData, data);

        var status = SecItemAdd(attributes, IntPtr.Zero);
        if (status == ErrSecDuplicateItem)
        {
            var query = scope.NewDictionary();
            scope.Set(query, Class, ClassGenericPassword);
            scope.Set(query, AttrService, service);
            scope.Set(query, AttrAccount, account);

            var update = scope.NewDictionary();
            scope.Set(update, ValueData, data);
            status = SecItemUpdate(query, update);
        }

        return status == ErrSecSuccess
            ? null
            : $"macOS Keychain write failed with status {status}.";
    }

    internal static (bool Removed, string? Error) Delete(string bot)
    {
        using var scope = new CfObjects();
        var query = scope.NewDictionary();
        scope.Set(query, Class, ClassGenericPassword);
        scope.Set(query, AttrService, scope.NewString(CredentialStore.ServiceName));
        scope.Set(query, AttrAccount, scope.NewString(bot));

        var status = SecItemDelete(query);
        return status switch
        {
            ErrSecSuccess => (true, null),
            ErrSecItemNotFound => (false, null),
            _ => (false, $"macOS Keychain delete failed with status {status}."),
        };
    }

    private sealed class CfObjects : IDisposable
    {
        private readonly List<IntPtr> _objects = [];

        internal IntPtr NewDictionary()
        {
            var dictionary = CFDictionaryCreateMutable(IntPtr.Zero, 0, DictionaryKeyCallbacks, DictionaryValueCallbacks);
            _objects.Add(dictionary);
            return dictionary;
        }

        internal IntPtr NewString(string value)
        {
            var cfString = CFStringCreateWithCString(IntPtr.Zero, value, Utf8Encoding);
            _objects.Add(cfString);
            return cfString;
        }

        internal IntPtr NewData(byte[] bytes)
        {
            var cfData = CFDataCreate(IntPtr.Zero, bytes, bytes.Length);
            _objects.Add(cfData);
            return cfData;
        }

        internal void Set(IntPtr dictionary, IntPtr key, IntPtr value) =>
            CFDictionarySetValue(dictionary, key, value);

        public void Dispose()
        {
            for (var i = _objects.Count - 1; i >= 0; i--)
            {
                CFRelease(_objects[i]);
            }

            _objects.Clear();
        }
    }

    [DllImport(CoreFoundationPath)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string value, uint encoding);

    [DllImport(CoreFoundationPath)]
    private static extern IntPtr CFDataCreate(IntPtr allocator, byte[] bytes, nint length);

    [DllImport(CoreFoundationPath)]
    private static extern IntPtr CFDictionaryCreateMutable(
        IntPtr allocator, nint capacity, IntPtr keyCallbacks, IntPtr valueCallbacks);

    [DllImport(CoreFoundationPath)]
    private static extern void CFDictionarySetValue(IntPtr dictionary, IntPtr key, IntPtr value);

    [DllImport(CoreFoundationPath)]
    private static extern nint CFDataGetLength(IntPtr data);

    [DllImport(CoreFoundationPath)]
    private static extern IntPtr CFDataGetBytePtr(IntPtr data);

    [DllImport(CoreFoundationPath)]
    private static extern void CFRelease(IntPtr value);

    [DllImport(SecurityPath)]
    private static extern int SecItemAdd(IntPtr attributes, IntPtr result);

    [DllImport(SecurityPath)]
    private static extern int SecItemUpdate(IntPtr query, IntPtr attributesToUpdate);

    [DllImport(SecurityPath)]
    private static extern int SecItemCopyMatching(IntPtr query, out IntPtr result);

    [DllImport(SecurityPath)]
    private static extern int SecItemDelete(IntPtr query);
}

/// <summary>
/// Windows Credential Manager generic credentials, called through advapi32 so
/// no extra package is needed. Only invoked on Windows.
/// </summary>
internal static class WindowsCredentialManager
{
    private const uint CredentialTypeGeneric = 1;
    private const uint CredentialPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    internal static string Target(string bot) => $"grokbot-webhook:{bot}";

    internal static (string? Json, string? Error) Read(string bot)
    {
        if (!CredReadW(Target(bot), CredentialTypeGeneric, 0, out var pointer))
        {
            var code = Marshal.GetLastPInvokeError();
            return code == ErrorNotFound
                ? (null, null)
                : (null, $"Windows Credential Manager read failed with error {code}.");
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            var bytes = new byte[credential.CredentialBlobSize];
            if (bytes.Length > 0)
            {
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            }

            return (Encoding.UTF8.GetString(bytes), null);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    internal static (bool Removed, string? Error) Delete(string bot)
    {
        if (CredDeleteW(Target(bot), CredentialTypeGeneric, 0))
        {
            return (true, null);
        }

        var code = Marshal.GetLastPInvokeError();
        return code == ErrorNotFound
            ? (false, null)
            : (false, $"Windows Credential Manager delete failed with error {code}.");
    }

    internal static (string? Error, bool Written) Write(string bot, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var target = Marshal.StringToCoTaskMemUni(Target(bot));
        var userName = Marshal.StringToCoTaskMemUni("grokbot");
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);

            var credential = new Credential
            {
                Type = CredentialTypeGeneric,
                TargetName = target,
                UserName = userName,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)bytes.Length,
                Persist = CredentialPersistLocalMachine,
            };

            if (!CredWriteW(ref credential, 0))
            {
                return ($"Windows Credential Manager write failed with error {Marshal.GetLastPInvokeError()}.", false);
            }

            return (null, true);
        }
        finally
        {
            Marshal.FreeCoTaskMem(target);
            Marshal.FreeCoTaskMem(userName);
            Marshal.FreeHGlobal(blob);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWriteW(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}

/// <summary>set-key, show-config and clear-key for storing credentials.</summary>
internal static class NotifyBotCli
{
    internal static readonly HashSet<string> Subcommands = ["set-key", "show-config", "clear-key"];

    internal static async Task<int> RunAsync(string[] args)
    {
        var command = args[0];
        var bot = CredentialStore.DefaultBot;
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--bot")
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("--bot needs a name.");
                    return 2;
                }

                bot = args[++i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown option: {args[i]}");
                return 2;
            }
        }

        var botName = CredentialStore.NormalizeBot(bot);
        if (botName is null)
        {
            Console.Error.WriteLine("Bot name may only use letters, digits, dot, dash, and underscore.");
            return 2;
        }

        switch (command)
        {
            case "set-key":
            {
                var url = ReadHidden("Webhook URL: ");
                var auth = ReadHidden("Authorization header value: ");
                if (!CredentialStore.TryValidateWebhookUrl(url, out var urlError))
                {
                    Console.Error.WriteLine(urlError);
                    return 1;
                }

                if (!CredentialStore.TryCleanAuth(auth, out var cleanAuth, out var authError))
                {
                    Console.Error.WriteLine(authError);
                    return 1;
                }

                if (!CredentialStore.Save(botName, url.Trim(), cleanAuth, out var message))
                {
                    Console.Error.WriteLine(message);
                    return 1;
                }

                Console.WriteLine(message);
                return 0;
            }

            case "show-config":
            {
                var lookup = CredentialStore.Load(botName);
                if (lookup.Credentials is null)
                {
                    Console.Error.WriteLine(lookup.Error);
                    return 1;
                }

                Console.WriteLine($"bot: {botName}");
                Console.WriteLine($"found in: {lookup.Credentials.Source}");
                Console.WriteLine("webhook URL and Authorization value: present (not shown)");
                return 0;
            }

            case "clear-key":
            {
                if (!CredentialStore.Clear(botName, out var message))
                {
                    Console.Error.WriteLine(message);
                    return 1;
                }

                Console.WriteLine(message);
                return 0;
            }

            default:
                Console.Error.WriteLine($"Unknown command: {command}");
                return 2;
        }
    }

    private static string ReadHidden(string label)
    {
        Console.Write(label);
        Console.Out.Flush();

        // Redirected input means a test or script; no echo to hide.
        if (Console.IsInputRedirected)
        {
            var redirected = Console.ReadLine() ?? string.Empty;
            Console.WriteLine();
            return redirected;
        }

        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0)
                {
                    value.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                value.Append(key.KeyChar);
            }
        }

        Console.WriteLine();
        return value.ToString();
    }
}
