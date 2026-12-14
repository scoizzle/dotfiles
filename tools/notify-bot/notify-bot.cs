#!/usr/bin/env dotnet run
#:package ModelContextProtocol@2.4.1
#:package Microsoft.Extensions.Hosting@10.0.14
#:property TargetFramework=net11.0
#:property PublishAot=true
#:property AllowUnsafeBlocks=true

// notify-bot: a stdio MCP (Model Context Protocol) server that wakes a Grok Bot
// assistant through its authenticated webhook, plus a small command line for
// storing those credentials securely. See README.md next to this file.
//
// Registered MCP clients launch the published binary, not `dotnet run`, so the
// caller's project, global.json, and build output cannot interfere. Use
// `dotnet run --file notify-bot.cs` only while developing.

using System.ComponentModel;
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
                // for example "Bearer abc".
                request.Headers.TryAddWithoutValidation("Authorization", credentials.HeaderAuth);
                request.Headers.TryAddWithoutValidation("User-Agent", "notify-bot-mcp/1.0");

                using var response = await client.SendAsync(request, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                // Redact the value as sent and the value as stored: a bare key
                // may be echoed on its own at any length.
                var detail = Truncate(
                    Redact(Redact(body, credentials.HeaderAuth), credentials.Auth),
                    300);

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

        // Mask every whitespace-separated token too, with quotes, commas and
        // colons trimmed, so a key echoed alone or wrapped in punctuation is
        // still hidden. Short keys stay masked at any length.
        foreach (var raw in auth.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim('"', '\'', '`', ',', ':', ';');
            if (token.Length > 0)
            {
                result = result.Replace(token, "[redacted]", StringComparison.OrdinalIgnoreCase);
            }
        }

        return result;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value.Trim() : value[..max].Trim() + "...";
}

// Auth is the cleaned value as stored; HeaderAuth is the value actually sent,
// which may have a "Bearer " prefix added. BearerPrefixAdded and LabelStripped
// record the normalization decisions for show-config.
internal sealed record BotCredentials(
    string Url,
    string Auth,
    string HeaderAuth,
    bool BearerPrefixAdded,
    bool LabelStripped,
    string Source);

internal sealed record CredentialLookup(BotCredentials? Credentials, string? Error);

/// <summary>
/// Finds a bot's URL and Authorization value: environment variables first,
/// then Windows Credential Manager on Windows or the 0600 file on macOS and
/// Linux. Nothing here writes to stdout, so it is safe inside the MCP server.
/// </summary>
internal static class CredentialStore
{
    internal const string DefaultBot = "jarvis";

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

    private const string ShapeError =
        "the Authorization header value must be the key alone or \"<scheme> <key>\" " +
        "with no quotes left and no ':' in the scheme.";

    /// <summary>
    /// Cleans a pasted Authorization value, rejects header injection, and
    /// decides how the value is sent. Cleaning trims surrounding whitespace,
    /// removes one pair of surrounding single or double quotes, removes one
    /// pair of quotes around the key after the scheme, and removes a leading
    /// "Authorization:" label in any case. After that the value must be either
    /// a bare key or exactly two whitespace-separated tokens: a scheme and a
    /// key, with no quotes left and no ':' in the scheme. Anything else fails
    /// closed, with an error that never includes the value. A bare key gets
    /// "Bearer " in front; a scheme value is stored and sent with a single
    /// space. A value that is just the "Bearer" word has no key and is
    /// rejected, and a value that is empty after cleaning is an error.
    /// Everything that reads a credential goes through this one function, so
    /// the decision is the same for environment variables, the 0600 file, and
    /// Windows Credential Manager. The cleaned value is what set-key stores.
    /// </summary>
    internal static bool TryNormalizeAuth(
        string? raw,
        out string stored,
        out string header,
        out bool bearerPrefixAdded,
        out bool labelStripped,
        out string? error)
    {
        var value = (raw ?? string.Empty).Trim();
        stored = value;
        header = value;
        bearerPrefixAdded = false;
        labelStripped = false;
        error = null;

        // Reject before cleaning, so a newline hidden next to a label or quote
        // cannot slip through.
        if (value.Contains('\r') || value.Contains('\n'))
        {
            error = "the Authorization header value must not contain CR or LF.";
            return false;
        }

        if (TryStripAuthorizationLabel(value, out var afterLabel))
        {
            labelStripped = true;
            value = afterLabel.Trim();
        }

        // One pair of quotes around the value after the label, or around the
        // whole value when there is no label.
        value = Unquote(value);
        stored = value;
        header = value;

        if (value.Length == 0)
        {
            error = "the Authorization header value is empty.";
            return false;
        }

        var tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 1)
        {
            var key = tokens[0];
            if (HasQuote(key))
            {
                error = ShapeError;
                return false;
            }

            // "Bearer" alone would be sent as "Bearer Bearer". It is an error,
            // not a key.
            if (key.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            {
                error = "the Authorization header value is only \"Bearer\" with no key; " +
                    "paste the key alone or the full \"Bearer <key>\" value.";
                return false;
            }

            stored = key;
            header = "Bearer " + key;
            bearerPrefixAdded = true;
            return true;
        }

        if (tokens.Length == 2)
        {
            var scheme = tokens[0];
            var key = Unquote(tokens[1]);
            if (!IsScheme(scheme) || key.Length == 0 || HasQuote(scheme) || HasQuote(key))
            {
                error = ShapeError;
                return false;
            }

            stored = scheme + " " + key;
            header = stored;
            return true;
        }

        // Three or more tokens is a paste we do not understand: fail closed
        // rather than send a header that might echo the key.
        error = ShapeError;
        return false;
    }

    // Removes one pair of matching single or double quotes around the whole
    // value, then trims what was inside.
    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] is '"' or '\'') && value[^1] == value[0]
            ? value[1..^1].Trim()
            : value;

    private static bool HasQuote(string value) =>
        value.Contains('"') || value.Contains('\'') || value.Contains('`');

    // An HTTP auth scheme is a simple token, never a leftover paste separator.
    private static bool IsScheme(string value) =>
        value.Length > 0 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    // Matches "Authorization" in any case, optional whitespace, then a colon.
    private static bool TryStripAuthorizationLabel(string value, out string rest)
    {
        const string label = "Authorization";
        rest = value;
        if (value.Length < label.Length ||
            !value.AsSpan(0, label.Length).Equals(label, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var i = label.Length;
        while (i < value.Length && char.IsWhiteSpace(value[i]))
        {
            i++;
        }

        if (i >= value.Length || value[i] != ':')
        {
            return false;
        }

        rest = value[(i + 1)..];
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

            if (!TryNormalizeAuth(auth, out var cleanAuth, out var headerAuth, out var bearerAdded, out var labelStripped, out var authError))
            {
                return new(null, $"{authVariable} is invalid: {authError}");
            }

            return new(new BotCredentials(
                url.Trim(), cleanAuth, headerAuth, bearerAdded, labelStripped,
                $"environment variables {urlVariable} and {authVariable}"), null);
        }

        if (OperatingSystem.IsWindows())
        {
            return LoadFromCredentialManager(bot);
        }

        return LoadFromFile(bot);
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

        var unsafeBits = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

        // Refuse a loose directory on read as well, so the file protection is
        // not undermined by group or other access to the folder holding it.
        var directoryMode = File.GetUnixFileMode(ConfigDirectory);
        if ((directoryMode & unsafeBits) != 0)
        {
            return new(null,
                $"{ConfigDirectory} is accessible by group or others (mode {Mode(directoryMode)}). " +
                "It must be 0700; run `chmod 700` on it.");
        }

        var mode = File.GetUnixFileMode(path);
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
                url.ValueKind == JsonValueKind.String &&
                auth.ValueKind == JsonValueKind.String &&
                url.GetString() is { } urlValue &&
                auth.GetString() is { } authValue)
            {
                var cleanUrl = urlValue.Trim();
                if (cleanUrl.Length == 0)
                {
                    return new(null, $"stored credentials in {source} have an empty \"url\".");
                }

                if (!TryNormalizeAuth(authValue, out var cleanAuth, out var headerAuth, out var bearerAdded, out var labelStripped, out var authError))
                {
                    return new(null, $"stored credentials in {source} are invalid: {authError}");
                }

                // set-key stores the cleaned value, so a label it stripped is
                // remembered as a marker. A value that still carries a label,
                // such as a hand-written file or an environment variable, is
                // detected above instead.
                var labelWasStripped = labelStripped ||
                    (root.TryGetProperty("labelStripped", out var marker) &&
                     marker.ValueKind == JsonValueKind.True);

                return new(new BotCredentials(cleanUrl, cleanAuth, headerAuth, bearerAdded, labelWasStripped, source), null);
            }
        }
        catch (JsonException)
        {
            // Fall through to the shared error.
        }

        return new(null, $"stored credentials in {source} must be JSON with non-empty \"url\" and \"auth\" strings.");
    }

    internal static bool Save(string bot, string url, string auth, bool labelStripped, out string message)
    {
        var stored = new JsonObject { ["url"] = url, ["auth"] = auth };
        if (labelStripped)
        {
            // Metadata only: the saved auth value is already cleaned.
            stored["labelStripped"] = true;
        }

        var json = stored.ToJsonString();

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
            // Tighten an existing directory too; the file protection relies on it.
            File.SetUnixFileMode(ConfigDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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
/// Windows Credential Manager generic credentials, called through advapi32 so
/// no extra package is needed. Only invoked on Windows.
/// </summary>
internal static partial class WindowsCredentialManager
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

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWriteW(ref Credential credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDeleteW(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(IntPtr buffer);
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
                var auth = ReadHidden("Authorization value (the key alone, \"Bearer <key>\", or the whole \"Authorization: ...\" line): ");
                if (!CredentialStore.TryValidateWebhookUrl(url, out var urlError))
                {
                    Console.Error.WriteLine(urlError);
                    return 1;
                }

                if (!CredentialStore.TryNormalizeAuth(auth, out var cleanAuth, out _, out _, out var labelStripped, out var authError))
                {
                    Console.Error.WriteLine(authError);
                    return 1;
                }

                if (!CredentialStore.Save(botName, url.Trim(), cleanAuth, labelStripped, out var message))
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
                if (lookup.Credentials.LabelStripped)
                {
                    Console.WriteLine("Authorization: label stripped");
                }

                Console.WriteLine(lookup.Credentials.BearerPrefixAdded
                    ? "Authorization: Bearer prefix will be added"
                    : "Authorization: sent as stored");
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
