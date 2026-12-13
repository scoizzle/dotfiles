#!/usr/bin/env dotnet run
#:package ModelContextProtocol@2.4.1
#:package Microsoft.Extensions.Hosting@10.0.14
#:property TargetFramework=net11.0
// Only macOS and Linux are supported; Windows runs WSL, so the Unix file APIs
// are always called where they exist. Silence the platform analyzer so its
// warning never reaches stdout and corrupts the MCP stream.
#:property NoWarn=CA1416

// notify-bot: a stdio MCP (Model Context Protocol) server that wakes a Grok Bot
// assistant through its authenticated webhook, plus a small command line for
// storing those credentials securely. See README.md next to this file.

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

// Source-generated JSON metadata keeps the tool free of trimming warnings,
// which would otherwise print to stdout and corrupt the MCP stream on the
// first build.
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
        [Description("Optional bot name (default jarvis); credentials come from the environment, the OS credential store, or a 0600 config file.")] string? bot = null,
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
        if (!Uri.TryCreate(credentials.Url, UriKind.Absolute, out var webhook) ||
            (webhook.Scheme != Uri.UriSchemeHttp && webhook.Scheme != Uri.UriSchemeHttps))
        {
            return "notify_bot failed: the stored webhook URL is not an absolute http(s) URL.";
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

        using var client = new HttpClient { Timeout = Timeout };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, webhook)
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
                var detail = Truncate(body, 300);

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

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value.Trim() : value[..max].Trim() + "...";
}

internal sealed record BotCredentials(string Url, string Auth, string Source);

internal sealed record CredentialLookup(BotCredentials? Credentials, string? Error);

/// <summary>
/// Finds a bot's URL and Authorization value in this order: environment,
/// macOS Keychain, then a 0600 JSON file under the XDG config directory.
/// Nothing here writes to stdout, so it is safe inside the MCP server.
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

    internal static CredentialLookup Load(string bot)
    {
        var urlVariable = UrlVariable(bot);
        var authVariable = AuthVariable(bot);
        var url = Environment.GetEnvironmentVariable(urlVariable);
        var auth = Environment.GetEnvironmentVariable(authVariable);

        if (!string.IsNullOrWhiteSpace(url) || !string.IsNullOrWhiteSpace(auth))
        {
            return string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(auth)
                ? new(null, $"{urlVariable} and {authVariable} must both be set, or both be unset so stored credentials can be used.")
                : new(new BotCredentials(url, auth, $"environment variables {urlVariable} and {authVariable}"), null);
        }

        if (OperatingSystem.IsMacOS() && !UseFileStore())
        {
            var keychain = LoadFromKeychain(bot);
            if (keychain.Credentials is not null)
            {
                return keychain;
            }
        }

        if (OperatingSystem.IsWindows() && !UseFileStore())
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

    internal static bool UseFileStore() =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ForceFileVariable));

    internal static CredentialLookup LoadFromKeychain(string bot)
    {
        var result = RunSecurity(
            ["find-generic-password", "-s", ServiceName, "-a", bot, "-w"],
            null);
        if (result.ExitCode != 0)
        {
            // A missing item is normal; fall through to the file store.
            return new(null, $"no Keychain item for service {ServiceName}, account {bot}");
        }

        return Parse(result.StdOut.Trim(), $"macOS Keychain (service {ServiceName}, account {bot})");
    }

    internal static CredentialLookup LoadFromFile(string bot)
    {
        var path = ConfigPath(bot);
        if (!File.Exists(path))
        {
            return new(null,
                $"no credentials for bot '{bot}'. Run `dotnet run notify-bot.cs -- set-key --bot {bot}`, " +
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
                url.GetString() is { Length: > 0 } urlValue &&
                auth.GetString() is { Length: > 0 } authValue)
            {
                return new(new BotCredentials(urlValue, authValue, source), null);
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
            // Piping the value twice satisfies security's prompt and retype
            // prompt, so the secret never appears in the process arguments.
            var result = RunSecurity(
                ["add-generic-password", "-U", "-s", ServiceName, "-a", bot, "-w"],
                json + "\n" + json + "\n");
            if (result.ExitCode != 0)
            {
                message = $"could not write the macOS Keychain: {CleanSecurityError(result.StdErr)}";
                return false;
            }

            message = $"stored credentials for '{bot}' in the macOS Keychain (service {ServiceName}, account {bot}).";
            return true;
        }

        if (OperatingSystem.IsWindows() && !UseFileStore())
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
            var fileOptions = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            };
            using (var stream = new FileStream(path, fileOptions))
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                stream.Write(bytes);
            }

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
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
            var result = RunSecurity(
                ["delete-generic-password", "-s", ServiceName, "-a", bot],
                null);
            if (result.ExitCode == 0)
            {
                removed.Add($"macOS Keychain (service {ServiceName}, account {bot})");
            }
        }

        if (OperatingSystem.IsWindows() && !UseFileStore())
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

        message = removed.Count == 0
            ? $"no stored credentials for '{bot}'."
            : $"removed credentials for '{bot}' from {string.Join(" and ", removed)}.";
        return true;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunSecurity(string[] arguments, string? stdin)
    {
        try
        {
            var start = new ProcessStartInfo("/usr/bin/security")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start);
            if (process is null)
            {
                return (-1, string.Empty, "could not start /usr/bin/security");
            }

            if (stdin is not null)
            {
                process.StandardInput.Write(stdin);
            }

            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                return (-1, string.Empty, "security did not answer within 5s");
            }

            return (process.ExitCode, stdout, stderr);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return (-1, string.Empty, ex.Message);
        }
    }

    private static string CleanSecurityError(string stderr)
    {
        var line = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "unknown error";
        return line.Trim();
    }

    private static string Mode(UnixFileMode mode) =>
        "0" + Convert.ToString((int)mode & 0x1FF, 8).PadLeft(3, '0');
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
                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(auth))
                {
                    Console.Error.WriteLine("Both values are required; nothing was stored.");
                    return 1;
                }

                if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
                    (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                {
                    Console.Error.WriteLine("The webhook URL must be absolute and start with http:// or https://.");
                    return 1;
                }

                if (!CredentialStore.Save(botName, url, auth, out var message))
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
