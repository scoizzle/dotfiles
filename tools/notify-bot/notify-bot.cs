#!/usr/bin/env dotnet run
#:package ModelContextProtocol@2.4.1
#:package Microsoft.Extensions.Hosting@10.0.14
#:property TargetFramework=net11.0

// notify-bot: a stdio MCP (Model Context Protocol) server that wakes a Grok Bot
// assistant through its authenticated webhook. Configuration comes from the
// environment only; see README.md next to this file.

using System.ComponentModel;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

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
    private const string UrlVariable = "GROKBOT_WEBHOOK_URL";
    private const string AuthVariable = "GROKBOT_WEBHOOK_AUTH";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [McpServerTool(Name = "notify_bot")]
    [Description("Notify a Grok Bot assistant via its webhook that work finished, is blocked, failed, or has progress. " +
        "POSTs a short summary to the assistant's authenticated webhook.")]
    public static async Task<string> NotifyBot(
        [Description("Outcome: done, blocked, failed, or progress.")] NotifyStatus status,
        [Description("One or two sentences on what happened or what is needed.")] string summary,
        [Description("Optional URL with more detail, such as a pull request.")] string? link = null,
        [Description("Optional source label, such as the repo or thread name.")] string? source = null,
        [Description("Optional bot name; reads GROKBOT_WEBHOOK_URL_<NAME> and GROKBOT_WEBHOOK_AUTH_<NAME>.")] string? bot = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return "notify_bot failed: summary is required and must not be blank.";
        }

        var suffix = string.IsNullOrWhiteSpace(bot) ? string.Empty : "_" + bot.Trim().ToUpperInvariant();
        var urlVariable = UrlVariable + suffix;
        var authVariable = AuthVariable + suffix;

        var url = Environment.GetEnvironmentVariable(urlVariable);
        var auth = Environment.GetEnvironmentVariable(authVariable);

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(auth))
        {
            var missing = string.IsNullOrWhiteSpace(url) ? urlVariable : authVariable;
            return $"notify_bot failed: {missing} is not set. " +
                $"Set {UrlVariable} and {AuthVariable} in the MCP server's environment.";
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var webhook) ||
            (webhook.Scheme != Uri.UriSchemeHttp && webhook.Scheme != Uri.UriSchemeHttps))
        {
            return $"notify_bot failed: {urlVariable} is not an absolute http(s) URL.";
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
                request.Headers.TryAddWithoutValidation("Authorization", auth);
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
