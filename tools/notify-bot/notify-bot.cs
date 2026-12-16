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
    [Description("Wake the owner's Grok Bot through its authenticated webhook. Use it only in a thread Grok Bot " +
        "started or messaged, and only from the coordinator, never from a delegated child. Call it once when you " +
        "hand work back to the owner: done with the PR link when it is ready to merge, blocked when only the owner " +
        "can unblock you, failed when you give up. If it fails, say so in your reply; do not retry.")]
    public static async Task<string> NotifyBot(
        [Description("Outcome: done, blocked, failed, or progress.")] NotifyStatus status,
        [Description("One or two sentences on what happened or what is needed.")] string summary,
        [Description("Optional URL with more detail, such as a pull request.")] string? link = null,
        [Description("Optional source label, such as the repo or thread name.")] string? source = null,
        [Description("Optional bot name; omit it to use the configured default.")] string? bot = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return "notify_bot failed: summary is required and must not be blank.";
        }

        var selection = CredentialStore.Select(string.IsNullOrWhiteSpace(bot) ? null : bot);
        if (selection.Error is not null)
        {
            return $"notify_bot failed: {selection.Error}";
        }

        var lookup = CredentialStore.Load(selection.Bot, selection.AllowMachineEnv, selection.MachineEnvOnStoreFailure);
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
    internal const string EnvBotVariable = "GROKBOT_BOT";
    internal const string UrlVariableName = "GROKBOT_WEBHOOK_URL";
    internal const string AuthVariableName = "GROKBOT_WEBHOOK_AUTH";

    internal static string? NormalizeBot(string? bot)
    {
        var name = bot?.Trim().ToLowerInvariant();
        return name is { Length: > 0 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            ? name
            : null;
    }

    internal static string UrlVariable(string bot) =>
        BotVariable(UrlVariableName, bot);

    internal static string AuthVariable(string bot) =>
        BotVariable(AuthVariableName, bot);

    private static string BotVariable(string prefix, string bot)
    {
        // Environment variable names cannot hold a dash or dot.
        var suffix = string.Concat(bot.ToUpperInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_'));
        return $"{prefix}_{suffix}";
    }

    internal sealed record BotSelection(
        string? Bot,
        string Reason,
        bool AllowMachineEnv,
        bool MachineEnvOnStoreFailure,
        string? Error,
        string? Note);

    internal const string BotNameError =
        "bot name may only use letters, digits, dot, dash, and underscore.";

    internal static string DefaultPath => Path.Combine(ConfigDirectory, "default");

    /// <summary>
    /// Names of the bots that have stored credentials on this machine, sorted,
    /// without URLs or secrets. Never throws: a read fault comes back as an
    /// error next to an empty list.
    /// </summary>
    internal static List<string> ConfiguredBots(out string? error)
    {
        error = null;

        if (OperatingSystem.IsWindows())
        {
            var result = WindowsCredentialManager.ListBots();
            error = result.Error;
            return result.Bots.Distinct().Order().ToList();
        }

        var bots = new List<string>();
        if (!Directory.Exists(ConfigDirectory))
        {
            return bots;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(ConfigDirectory, "*.json"))
            {
                var file = Path.GetFileNameWithoutExtension(path);
                // Filter by name only: dotfiles and temp files start with a
                // dot, and backup copies end in .bak. The content is checked by
                // Load for the selected bot, so a corrupt file fails closed
                // instead of disappearing and letting another bot take over.
                if (file.StartsWith('.') ||
                    file.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ||
                    NormalizeBot(file) is not { } name)
                {
                    continue;
                }

                bots.Add(name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"could not list {ConfigDirectory}: {ex.Message}";
        }

        return bots.Distinct().Order().ToList();
    }

    internal static bool IsReservedBotName(string name) =>
        name.StartsWith('.') || name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase);

    internal static string? ReadConfiguredDefault()
    {
        if (OperatingSystem.IsWindows())
        {
            var result = WindowsCredentialManager.ReadTarget(WindowsCredentialManager.DefaultTarget);
            return result.Error is null ? NormalizeBot(result.Value) : null;
        }

        try
        {
            return File.Exists(DefaultPath) ? NormalizeBot(File.ReadAllText(DefaultPath)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static bool WriteConfiguredDefault(string bot, out string message)
    {
        if (OperatingSystem.IsWindows())
        {
            var result = WindowsCredentialManager.WriteTarget(WindowsCredentialManager.DefaultTarget, bot);
            message = result.Error ??
                $"configured default bot: {bot} (Windows Credential Manager target {WindowsCredentialManager.DefaultTarget}).";
            return result.Error is null;
        }

        try
        {
            Directory.CreateDirectory(ConfigDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(ConfigDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var temporary = Path.Combine(ConfigDirectory, $".default.{Guid.NewGuid():N}.tmp");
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
                    stream.Write(Encoding.UTF8.GetBytes(bot + "\n"));
                }

                File.Move(temporary, DefaultPath, overwrite: true);
                File.SetUnixFileMode(DefaultPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }

            message = $"configured default bot: {bot} ({DefaultPath}).";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message = $"could not write {DefaultPath}: {ex.Message}";
            return false;
        }
    }

    internal static bool ClearConfiguredDefault(out string message)
    {
        if (OperatingSystem.IsWindows())
        {
            var result = WindowsCredentialManager.DeleteTarget(WindowsCredentialManager.DefaultTarget);
            if (result.Error is not null)
            {
                message = result.Error;
                return false;
            }

            message = result.Removed ? "removed configured default bot." : "no configured default bot.";
            return true;
        }

        if (!File.Exists(DefaultPath))
        {
            message = "no configured default bot.";
            return true;
        }

        try
        {
            File.Delete(DefaultPath);
            message = "removed configured default bot.";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            message = $"could not delete {DefaultPath}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Picks the bot to use when a command or tool call did not name one:
    /// GROKBOT_BOT, then the configured default, then the only configured bot,
    /// then machine-level environment variables with no bot name. A configured
    /// default that names a bot with no stored credentials is ignored with a
    /// note. Fails closed, listing names only, when nothing selects a bot.
    /// </summary>
    internal static BotSelection Select(string? explicitBot)
    {
        var configured = ConfiguredBots(out var listError);
        var storedDefault = ReadConfiguredDefault();

        // A listing failure is fatal only when the list is needed to choose.
        // An explicit bot or GROKBOT_BOT can still use its own credentials.
        var configuredDefault = listError is null && storedDefault is not null && configured.Contains(storedDefault)
            ? storedDefault
            : null;
        var note = storedDefault is not null && listError is null && configuredDefault is null
            ? $"configured default '{storedDefault}' is not configured; ignored"
            : null;
        var single = listError is null && configured.Count == 1 ? configured[0] : null;
        var machineDefault = configuredDefault ?? single;
        var noBotsKnown = listError is null && configured.Count == 0;

        if (explicitBot is not null)
        {
            var name = NormalizeBot(explicitBot);
            if (name is null)
            {
                return new(null, "none", false, false, BotNameError, note);
            }

            // With no usable list, try the store first; if it cannot provide
            // credentials, the machine-level variables are the same fallback
            // main had for env-only machines.
            var allowMachineEnv = listError is null &&
                (name == machineDefault || noBotsKnown);
            return new(name, "explicit --bot", allowMachineEnv,
                listError is not null, null, note);
        }

        // An empty or blank GROKBOT_BOT means unset, like the other variables.
        var envBot = Environment.GetEnvironmentVariable(EnvBotVariable);
        if (!string.IsNullOrWhiteSpace(envBot))
        {
            var name = NormalizeBot(envBot);
            if (name is null)
            {
                return new(null, "none", false, false,
                    $"{EnvBotVariable} is invalid: {BotNameError}", note);
            }

            var allowMachineEnv = listError is null &&
                (name == machineDefault || noBotsKnown);
            return new(name, EnvBotVariable, allowMachineEnv,
                listError is not null, null, note);
        }

        if (listError is not null)
        {
            // Nothing else selects a bot, so the list is needed now.
            if (MachineEnvironmentPresent())
            {
                return new(null,
                    $"environment variables {UrlVariableName} and {AuthVariableName} (no bot name)",
                    true, false, null, null);
            }

            return new(null, "none", false, false, listError, null);
        }

        if (configuredDefault is not null)
        {
            return new(configuredDefault, "configured default", true, false, null, note);
        }

        if (single is not null)
        {
            return new(single, "only configured bot", true, false, null, note);
        }

        if (MachineEnvironmentPresent())
        {
            return new(null,
                $"environment variables {UrlVariableName} and {AuthVariableName} (no bot name)",
                true, false, null, note);
        }

        var names = string.Join(", ", configured);
        var error = configured.Count == 0
            ? "no bot selected: no bots are configured. Run \"notify-bot set-key --bot <name>\" to add one."
            : $"no bot selected: {configured.Count} bots are configured ({names}). " +
              $"Pass bot / --bot <name>, set {EnvBotVariable}=<name>, or run \"notify-bot set-default <name>\".";
        return new(null, "none", false, false, error, note);
    }

    private static bool MachineEnvironmentPresent() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UrlVariableName)) ||
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AuthVariableName));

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

    internal static CredentialLookup Load(
        string? bot,
        bool allowMachineEnv,
        bool machineEnvOnStoreFailure = false)
    {
        if (bot is null)
        {
            var machineOnly = ReadEnvironment(UrlVariableName, AuthVariableName);
            return machineOnly.Credentials is not null || machineOnly.Error is not null
                ? machineOnly
                : new(null, "no bot selected.");
        }

        // A selected bot's own suffixed variables always come first.
        var suffixed = ReadEnvironment(UrlVariable(bot), AuthVariable(bot));
        if (suffixed.Credentials is not null || suffixed.Error is not null)
        {
            return suffixed;
        }

        // The unsuffixed machine variables are a fallback for the machine's
        // default bot, and for an env-only machine.
        if (allowMachineEnv)
        {
            var machine = ReadEnvironment(UrlVariableName, AuthVariableName);
            if (machine.Credentials is not null || machine.Error is not null)
            {
                return machine;
            }
        }

        var stored = OperatingSystem.IsWindows()
            ? LoadFromCredentialManager(bot)
            : LoadFromFile(bot);

        if (stored.Credentials is not null)
        {
            return stored;
        }

        // The bot list could not be read, so this bot may be an env-only
        // machine's name. Fall back after the store fails, and keep the store
        // error when there is no machine-level credential.
        if (machineEnvOnStoreFailure)
        {
            var machine = ReadEnvironment(UrlVariableName, AuthVariableName);
            if (machine.Credentials is not null)
            {
                return machine;
            }

            if (machine.Error is not null)
            {
                return machine;
            }
        }

        return stored;
    }

    private static CredentialLookup ReadEnvironment(string urlVariable, string authVariable)
    {
        var url = Environment.GetEnvironmentVariable(urlVariable);
        var auth = Environment.GetEnvironmentVariable(authVariable);

        if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(auth))
        {
            return new(null, null);
        }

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

    internal const string DefaultTarget = "grokbot-webhook-default";
    private const string BotTargetPrefix = "grokbot-webhook:";

    internal static (string? Value, string? Error) ReadTarget(string target)
    {
        if (!CredReadW(target, CredentialTypeGeneric, 0, out var pointer))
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

    internal static (bool Removed, string? Error) DeleteTarget(string target)
    {
        if (CredDeleteW(target, CredentialTypeGeneric, 0))
        {
            return (true, null);
        }

        var code = Marshal.GetLastPInvokeError();
        return code == ErrorNotFound
            ? (false, null)
            : (false, $"Windows Credential Manager delete failed with error {code}.");
    }

    internal static (string? Error, bool Written) WriteTarget(string target, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var targetPointer = Marshal.StringToCoTaskMemUni(target);
        var userName = Marshal.StringToCoTaskMemUni("grokbot");
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);

            var credential = new Credential
            {
                Type = CredentialTypeGeneric,
                TargetName = targetPointer,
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
            Marshal.FreeCoTaskMem(targetPointer);
            Marshal.FreeCoTaskMem(userName);
            Marshal.FreeHGlobal(blob);
        }
    }

    internal static (string? Json, string? Error) Read(string bot) => ReadTarget(Target(bot));

    internal static (bool Removed, string? Error) Delete(string bot) => DeleteTarget(Target(bot));

    internal static (string? Error, bool Written) Write(string bot, string json) => WriteTarget(Target(bot), json);

    /// <summary>
    /// Enumerates the stored bot names: every generic credential whose target
    /// starts with "grokbot-webhook:". The default-name entry has no colon and
    /// is never a bot. Returns names only.
    /// </summary>
    internal static (List<string> Bots, string? Error) ListBots()
    {
        if (!CredEnumerateW("grokbot-webhook:*", 0, out var count, out var pointer))
        {
            var code = Marshal.GetLastPInvokeError();
            return code == ErrorNotFound
                ? (new List<string>(), null)
                : (new List<string>(), $"Windows Credential Manager enumeration failed with error {code}.");
        }

        try
        {
            var bots = new List<string>();
            for (uint i = 0; i < count; i++)
            {
                var item = Marshal.ReadIntPtr(pointer, (int)(i * (uint)IntPtr.Size));
                var credential = Marshal.PtrToStructure<Credential>(item);
                var target = Marshal.PtrToStringUni(credential.TargetName) ?? string.Empty;
                if (target.StartsWith(BotTargetPrefix, StringComparison.Ordinal) &&
                    CredentialStore.NormalizeBot(target[BotTargetPrefix.Length..]) is { } name)
                {
                    bots.Add(name);
                }
            }

            return (bots, null);
        }
        finally
        {
            CredFree(pointer);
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

    [LibraryImport("advapi32.dll", EntryPoint = "CredEnumerateW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredEnumerateW(string filter, uint flags, out uint count, out IntPtr credentials);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(IntPtr buffer);
}

/// <summary>set-key, show-config and clear-key for storing credentials, plus
/// set-default and clear-default for the configured default bot.</summary>
internal static class NotifyBotCli
{
    internal static readonly HashSet<string> Subcommands =
        ["set-key", "show-config", "clear-key", "set-default", "clear-default"];

    internal static async Task<int> RunAsync(string[] args)
    {
        var command = args[0];
        string? bot = null;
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
            else if (command == "set-default" && bot is null &&
                     !args[i].StartsWith("--", StringComparison.Ordinal))
            {
                // set-default <name> is the short form of set-default --bot <name>.
                bot = args[i];
            }
            else
            {
                Console.Error.WriteLine($"Unknown option: {args[i]}");
                return 2;
            }
        }

        switch (command)
        {
            case "set-key":
            {
                var botName = bot is null ? PromptBotName() : Normalize(bot);
                if (botName is null)
                {
                    return 2;
                }

                if (RejectReservedBotName(botName))
                {
                    return 2;
                }

                var configured = CredentialStore.ConfiguredBots(out var listError);
                if (listError is not null)
                {
                    Console.Error.WriteLine($"warning: {listError}; the configured default will not be updated.");
                }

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

                // The first bot on a machine becomes its default. Adding a
                // second bot to a machine that had exactly one and no usable
                // default pins the previous only bot, so bare calls keep going
                // to it instead of becoming ambiguous.
                if (listError is null)
                {
                    var previousDefault = CredentialStore.ReadConfiguredDefault();
                    string? pin = null;
                    if (configured.Count == 0)
                    {
                        pin = botName;
                    }
                    else if (configured.Count == 1 && previousDefault != configured[0])
                    {
                        pin = configured[0];
                    }

                    if (pin is not null)
                    {
                        if (CredentialStore.WriteConfiguredDefault(pin, out var defaultMessage))
                        {
                            Console.WriteLine(defaultMessage);
                        }
                        else
                        {
                            Console.Error.WriteLine(defaultMessage);
                        }
                    }
                }

                return 0;
            }

            case "show-config":
            {
                var selection = CredentialStore.Select(bot);
                if (selection.Note is not null)
                {
                    Console.WriteLine($"note: {selection.Note}");
                }

                if (selection.Error is not null)
                {
                    Console.Error.WriteLine(selection.Error);
                    return 1;
                }

                var lookup = CredentialStore.Load(selection.Bot, selection.AllowMachineEnv, selection.MachineEnvOnStoreFailure);
                if (lookup.Credentials is null)
                {
                    Console.Error.WriteLine(lookup.Error);
                    return 1;
                }

                Console.WriteLine(selection.Bot is null
                    ? "bot: (none; machine-level environment variables)"
                    : $"bot: {selection.Bot}");
                Console.WriteLine($"selected by: {selection.Reason}");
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
                var selection = CredentialStore.Select(bot);
                if (selection.Error is not null)
                {
                    Console.Error.WriteLine(selection.Error);
                    return 1;
                }

                if (selection.Bot is null)
                {
                    Console.Error.WriteLine(
                        $"no stored bot to clear: credentials come from environment variables {CredentialStore.UrlVariableName} and {CredentialStore.AuthVariableName}.");
                    return 1;
                }

                if (!CredentialStore.Clear(selection.Bot, out var message))
                {
                    Console.Error.WriteLine(message);
                    return 1;
                }

                Console.WriteLine(message);
                return 0;
            }

            case "set-default":
            {
                if (bot is null)
                {
                    Console.Error.WriteLine("set-default needs a bot name: set-default <name> or set-default --bot <name>.");
                    return 2;
                }

                var botName = Normalize(bot);
                if (botName is null)
                {
                    return 2;
                }

                if (RejectReservedBotName(botName))
                {
                    return 2;
                }

                var configured = CredentialStore.ConfiguredBots(out var listError);
                if (listError is not null)
                {
                    Console.Error.WriteLine(listError);
                    return 1;
                }

                if (!configured.Contains(botName))
                {
                    Console.Error.WriteLine(
                        $"bot '{botName}' is not configured; run \"notify-bot set-key --bot {botName}\" first.");
                    return 1;
                }

                if (!CredentialStore.WriteConfiguredDefault(botName, out var message))
                {
                    Console.Error.WriteLine(message);
                    return 1;
                }

                Console.WriteLine(message);
                return 0;
            }

            case "clear-default":
            {
                if (bot is not null)
                {
                    Console.Error.WriteLine("clear-default takes no bot name.");
                    return 2;
                }

                if (!CredentialStore.ClearConfiguredDefault(out var message))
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

    private static bool RejectReservedBotName(string botName)
    {
        if (!CredentialStore.IsReservedBotName(botName))
        {
            return false;
        }

        Console.Error.WriteLine(
            $"bot name '{botName}' cannot be used: names starting with '.' and names ending in '.bak' are reserved.");
        return true;
    }

    private static string? Normalize(string bot)
    {
        var name = CredentialStore.NormalizeBot(bot);
        if (name is null)
        {
            Console.Error.WriteLine(CredentialStore.BotNameError);
        }

        return name;
    }

    private static string? PromptBotName()
    {
        // A redirected stdin is a test or script: there is no terminal to ask,
        // so require an explicit name instead of assuming one.
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("set-key with no --bot needs a bot name; pass --bot <name>.");
            return null;
        }

        Console.Write("Bot name: ");
        Console.Out.Flush();
        return Normalize(Console.ReadLine() ?? string.Empty);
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
