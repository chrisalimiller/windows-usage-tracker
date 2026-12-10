using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using UsageTracker.Core.Claude;
using UsageTracker.Core.Codex;
using UsageTracker.Core.Google;

namespace UsageTracker.Core;

/// <summary>Where Core writes log lines. The app points these at its log file.</summary>
public static class CoreLog
{
    public static Action<string>? Info { get; set; }
    public static Action<string>? Verbose { get; set; }
}

public interface IUsageProvider
{
    ProviderKind Kind { get; }

    Task<FetchResult> FetchAsync(CancellationToken cancellationToken);
}

/// <summary>Shared HTTP handling for the two undocumented usage endpoints.</summary>
public abstract class UsageProviderBase : IUsageProvider
{
    protected UsageProviderBase(HttpClient http, Func<DateTimeOffset>? clock)
    {
        Http = http;
        Clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    protected HttpClient Http { get; }
    protected Func<DateTimeOffset> Clock { get; }

    public abstract ProviderKind Kind { get; }

    public abstract Task<FetchResult> FetchAsync(CancellationToken cancellationToken);

    /// <summary>Sends the request and maps transport and HTTP failures to a status.</summary>
    protected async Task<(string? Body, FetchResult? Failure)> SendAsync(HttpRequestMessage request, string refreshHint, CancellationToken cancellationToken)
    {
        var name = Kind.ToString();
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            CoreLog.Verbose?.Invoke($"{name}: {request.Method} {request.RequestUri?.Host}{request.RequestUri?.AbsolutePath} -> HTTP {code}");

            if (response.IsSuccessStatusCode)
            {
                return (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), null);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return (null, FetchResult.Failure(ProviderStatus.Unauthorized, $"{name} rejected the sign-in (HTTP {code}). {refreshHint}"));
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var retry = RetryAfter(response.Headers.RetryAfter, Clock());
                var when = retry is { } r ? $" Trying again in {Format.Duration(r)}." : string.Empty;
                return (null, FetchResult.Failure(ProviderStatus.RateLimited, $"{name} usage endpoint is rate limiting requests.{when}", retry));
            }

            if (code >= 500)
            {
                return (null, FetchResult.Failure(ProviderStatus.NetworkError, $"{name} usage endpoint had a server error (HTTP {code})."));
            }

            return (null, FetchResult.Failure(ProviderStatus.BadResponse, $"{name} usage endpoint answered HTTP {code}; it may have changed."));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, FetchResult.Failure(ProviderStatus.NetworkError, $"{name} usage request timed out."));
        }
        catch (HttpRequestException ex)
        {
            CoreLog.Verbose?.Invoke($"{name}: request failed: {ex.Message}");
            return (null, FetchResult.Failure(ProviderStatus.NetworkError, $"Couldn't reach the {name} usage endpoint."));
        }
    }

    internal static TimeSpan? RetryAfter(RetryConditionHeaderValue? header, DateTimeOffset now)
    {
        if (header is null) return null;
        if (header.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (header.Date is { } date)
        {
            var wait = date - now;
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    protected static void AddCommonHeaders(HttpRequestMessage request, string token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }
}

/// <summary>Reads Claude plan usage with the Claude Code OAuth sign-in.</summary>
public sealed class ClaudeUsageProvider : UsageProviderBase
{
    public static readonly Uri UsageUri = new("https://api.anthropic.com/api/oauth/usage");
    private const string RefreshHint = "Run Claude Code once to refresh your sign-in.";

    private readonly Func<IEnumerable<CredentialLocation>> _locations;

    /// <param name="locations">
    /// Candidate credential files in preference order. Enumerated lazily, so expensive
    /// locations (WSL) are only probed when the earlier ones are missing or expired.
    /// </param>
    public ClaudeUsageProvider(HttpClient http, Func<IEnumerable<CredentialLocation>> locations, Func<DateTimeOffset>? clock = null)
        : base(http, clock)
    {
        _locations = locations;
    }

    public override ProviderKind Kind => ProviderKind.Claude;

    public override async Task<FetchResult> FetchAsync(CancellationToken cancellationToken)
    {
        var now = Clock();
        var credentials = FindCredentials(now, out var sawExpired);
        if (credentials is null)
        {
            return sawExpired
                ? FetchResult.Failure(ProviderStatus.TokenExpired, "Your Claude Code sign-in has expired. " + RefreshHint)
                : FetchResult.Failure(ProviderStatus.NotSignedIn, "No Claude Code sign-in found. Sign in with `claude` on Windows or WSL.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, UsageUri);
        AddCommonHeaders(request, credentials.AccessToken);
        request.Headers.TryAddWithoutValidation("anthropic-beta", "oauth-2025-04-20");

        var (body, failure) = await SendAsync(request, RefreshHint, cancellationToken).ConfigureAwait(false);
        if (failure is not null) return failure;

        if (!ClaudeUsageParser.TryParse(body!, PlanLabel(credentials.SubscriptionType), out var reading, out var error))
        {
            CoreLog.Info?.Invoke(error ?? "Claude usage response could not be parsed");
            return FetchResult.Failure(ProviderStatus.BadResponse, "Claude usage response changed shape; an update may be needed.");
        }

        return FetchResult.Success(reading);
    }

    private ClaudeCredentials? FindCredentials(DateTimeOffset now, out bool sawExpired)
    {
        sawExpired = false;
        foreach (var location in _locations())
        {
            var text = CredentialFiles.ReadShared(location.Path);
            if (text is null) continue;
            var parsed = CredentialFiles.ParseClaude(text, location.Label);
            if (parsed is null)
            {
                CoreLog.Verbose?.Invoke($"Claude: credentials at {location.Label} have no OAuth token");
                continue;
            }

            if (parsed.IsExpired(now))
            {
                CoreLog.Verbose?.Invoke($"Claude: credentials at {location.Label} expired {parsed.ExpiresAt:u}");
                sawExpired = true;
                continue;
            }

            CoreLog.Verbose?.Invoke($"Claude: using credentials from {location.Label}");
            return parsed;
        }

        return null;
    }

    private static string? PlanLabel(string? subscriptionType)
    {
        if (string.IsNullOrWhiteSpace(subscriptionType)) return null;
        var s = subscriptionType.Trim();
        return char.ToUpperInvariant(s[0]) + s[1..];
    }
}

/// <summary>Reads Codex plan usage with the Codex CLI's ChatGPT sign-in.</summary>
public sealed class CodexUsageProvider : UsageProviderBase
{
    public static readonly Uri UsageUri = new("https://chatgpt.com/backend-api/wham/usage");
    private const string RefreshHint = "Run Codex once to refresh your sign-in.";

    private readonly Func<IEnumerable<CredentialLocation>> _locations;

    public CodexUsageProvider(HttpClient http, Func<IEnumerable<CredentialLocation>> locations, Func<DateTimeOffset>? clock = null)
        : base(http, clock)
    {
        _locations = locations;
    }

    public override ProviderKind Kind => ProviderKind.Codex;

    public override async Task<FetchResult> FetchAsync(CancellationToken cancellationToken)
    {
        var now = Clock();
        CodexCredentials? credentials = null;
        var sawExpired = false;
        var sawApiKey = false;
        foreach (var location in _locations())
        {
            var text = CredentialFiles.ReadShared(location.Path);
            if (text is null) continue;
            var parsed = CredentialFiles.ParseCodex(text, location.Label, out var apiKeyOnly);
            sawApiKey |= apiKeyOnly;
            if (parsed is null) continue;
            if (parsed.IsExpired(now))
            {
                CoreLog.Verbose?.Invoke($"Codex: credentials at {location.Label} expired {parsed.ExpiresAt:u}");
                sawExpired = true;
                continue;
            }

            CoreLog.Verbose?.Invoke($"Codex: using credentials from {location.Label}");
            credentials = parsed;
            break;
        }

        if (credentials is null)
        {
            if (sawExpired) return FetchResult.Failure(ProviderStatus.TokenExpired, "Your Codex sign-in has expired. " + RefreshHint);
            if (sawApiKey) return FetchResult.Failure(ProviderStatus.Unsupported, "Codex is signed in with an API key, which has no plan limits to show.");
            return FetchResult.Failure(ProviderStatus.NotSignedIn, "No Codex sign-in found. Run `codex login` with your ChatGPT account.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, UsageUri);
        AddCommonHeaders(request, credentials.AccessToken);
        // The Codex CLI identifies itself this way; chatgpt.com may refuse unfamiliar clients.
        request.Headers.TryAddWithoutValidation("User-Agent", "codex-cli");
        if (credentials.AccountId is { } account)
        {
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", account);
        }

        var (body, failure) = await SendAsync(request, RefreshHint, cancellationToken).ConfigureAwait(false);
        if (failure is not null) return failure;

        if (!CodexUsageParser.TryParse(body!, Clock(), out var reading, out var error))
        {
            CoreLog.Info?.Invoke(error ?? "Codex usage response could not be parsed");
            return FetchResult.Failure(ProviderStatus.BadResponse, "Codex usage response changed shape; an update may be needed.");
        }

        return FetchResult.Success(reading);
    }
}

/// <summary>Outcome of probing the official Antigravity CLI (<c>agy -p /usage --output-format json</c>).</summary>
public enum AntigravityCliOutcome
{
    NotInstalled,
    Ok,
    NotSignedIn,
    Timeout,
    Failed,
}

/// <summary>Result of a single <c>agy -p /usage --output-format json</c> invocation.</summary>
public sealed record AntigravityCliResult(AntigravityCliOutcome Outcome, string? Output = null, string? Error = null);

/// <summary>
/// Reads Google AI plan usage by auto-detecting the signed-in account source:
/// <list type="number">
/// <item>Official Antigravity CLI (<c>agy -p /usage --output-format json</c>) for Google AI Pro / Ultra / Starter plans (never touches Antigravity OAuth tokens directly).</item>
/// <item>Gemini CLI read-only OAuth credentials (<c>~/.gemini/oauth_creds.json</c>) for Gemini Code Assist Standard/Enterprise and Workspace accounts.</item>
/// </list>
/// </summary>
public sealed class GoogleUsageProvider : UsageProviderBase
{
    public static readonly Uri LoadCodeAssistUri = new("https://cloudcode-pa.googleapis.com/v1internal:loadCodeAssist");
    public static readonly Uri RetrieveUserQuotaUri = new("https://cloudcode-pa.googleapis.com/v1internal:retrieveUserQuota");

    private const string GeminiRefreshHint = "Run Gemini CLI once to refresh your sign-in, or sign in with `agy`.";

    private readonly Func<CancellationToken, Task<AntigravityCliResult>>? _runAntigravityCli;
    private readonly Func<IEnumerable<CredentialLocation>> _geminiLocations;
    private readonly Func<IEnumerable<CredentialLocation>>? _geminiSettingsLocations;
    private readonly Func<string?> _cloudProject;

    public GoogleUsageProvider(
        HttpClient http,
        Func<CancellationToken, Task<AntigravityCliResult>>? runAntigravityCli,
        Func<IEnumerable<CredentialLocation>> geminiLocations,
        Func<IEnumerable<CredentialLocation>>? geminiSettingsLocations = null,
        Func<string?>? cloudProject = null,
        Func<DateTimeOffset>? clock = null)
        : base(http, clock)
    {
        _runAntigravityCli = runAntigravityCli;
        _geminiLocations = geminiLocations;
        _geminiSettingsLocations = geminiSettingsLocations;
        _cloudProject = cloudProject ?? (() => Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT"));
    }

    public override ProviderKind Kind => ProviderKind.Google;

    public override async Task<FetchResult> FetchAsync(CancellationToken cancellationToken)
    {
        FetchResult? antigravityError = null;
        var sawAgyNotSignedIn = false;

        // 1. Prefer official Antigravity CLI (`agy`) for Google AI Pro / Ultra / Starter accounts.
        if (_runAntigravityCli is not null)
        {
            var cli = await _runAntigravityCli(cancellationToken).ConfigureAwait(false);
            switch (cli.Outcome)
            {
                case AntigravityCliOutcome.Ok when !string.IsNullOrWhiteSpace(cli.Output):
                    if (AntigravityUsageParser.TryParse(cli.Output, Clock(), out var agyReading, out var parseError))
                    {
                        CoreLog.Verbose?.Invoke("Google: using Antigravity CLI (`agy`)");
                        return FetchResult.Success(agyReading);
                    }

                    CoreLog.Info?.Invoke(parseError ?? "Antigravity usage output could not be parsed");
                    antigravityError = FetchResult.Failure(ProviderStatus.BadResponse, "Antigravity (`agy`) usage output changed shape; an update may be needed.");
                    break;

                case AntigravityCliOutcome.NotSignedIn:
                    CoreLog.Verbose?.Invoke("Google: Antigravity CLI is installed but not signed in; checking Gemini CLI");
                    sawAgyNotSignedIn = true;
                    break;

                case AntigravityCliOutcome.Timeout:
                    CoreLog.Verbose?.Invoke("Google: Antigravity CLI timed out; checking Gemini CLI");
                    antigravityError = FetchResult.Failure(ProviderStatus.NetworkError, "Antigravity CLI (`agy`) usage check timed out.");
                    break;

                case AntigravityCliOutcome.Failed:
                    CoreLog.Verbose?.Invoke($"Google: Antigravity CLI failed ({cli.Error ?? "unknown"}); checking Gemini CLI");
                    antigravityError = FetchResult.Failure(ProviderStatus.NetworkError, cli.Error ?? "Couldn't read usage from Antigravity CLI (`agy`).");
                    break;

                case AntigravityCliOutcome.NotInstalled:
                    CoreLog.Verbose?.Invoke("Google: Antigravity CLI (`agy`) not found; checking Gemini CLI");
                    break;
            }
        }

        // 2. Fallback: Gemini CLI OAuth credentials (Code Assist Standard/Enterprise & Workspace).
        var geminiResult = await FetchGeminiCliAsync(cancellationToken).ConfigureAwait(false);
        if (geminiResult.Status == ProviderStatus.Ok) return geminiResult;

        // If Antigravity had an active error (timeout/bad response) and Gemini CLI isn't signed in, surface Antigravity's error.
        if (antigravityError is not null && geminiResult.Status == ProviderStatus.NotSignedIn)
        {
            return antigravityError;
        }

        if (geminiResult.Status != ProviderStatus.NotSignedIn)
        {
            return geminiResult;
        }

        if (sawAgyNotSignedIn)
        {
            return FetchResult.Failure(ProviderStatus.NotSignedIn, "Antigravity CLI (`agy`) is not signed in. Run `agy` once to sign in with Google.");
        }

        return FetchResult.Failure(ProviderStatus.NotSignedIn, "No Google AI sign-in found. Sign in with `agy` (Antigravity) or `gemini` (Code Assist / Workspace).");
    }

    private async Task<FetchResult> FetchGeminiCliAsync(CancellationToken cancellationToken)
    {
        var now = Clock();
        var credentials = FindGeminiCredentials(now, out var sawExpired);
        if (credentials is null)
        {
            if (sawExpired)
            {
                return FetchResult.Failure(ProviderStatus.TokenExpired, "Your Gemini CLI sign-in has expired. " + GeminiRefreshHint);
            }

            if (FindUnsupportedGeminiAuthMode() is { } mode)
            {
                return FetchResult.Failure(ProviderStatus.Unsupported, $"Gemini CLI is signed in with {mode}, which has no plan limits to show.");
            }

            return FetchResult.Failure(ProviderStatus.NotSignedIn, "No Gemini CLI sign-in found.");
        }

        // Step A: loadCodeAssist discovers the project ID, plan label, and consumer-tier migration signal.
        CodeAssistInfo? info = null;
        using (var loadReq = new HttpRequestMessage(HttpMethod.Post, LoadCodeAssistUri))
        {
            AddCommonHeaders(loadReq, credentials.AccessToken);
            loadReq.Content = new StringContent("""{"metadata":{"ideType":"GEMINI_CLI","pluginType":"GEMINI"}}""", Encoding.UTF8, "application/json");
            var (loadBody, loadFailure) = await SendAsync(loadReq, GeminiRefreshHint, cancellationToken).ConfigureAwait(false);
            if (loadFailure is not null)
            {
                // Auth or rate-limit errors fail immediately; other errors fall through to retrieveUserQuota.
                if (loadFailure.Status is ProviderStatus.Unauthorized or ProviderStatus.RateLimited or ProviderStatus.NetworkError)
                {
                    return loadFailure;
                }
            }
            else if (!string.IsNullOrWhiteSpace(loadBody))
            {
                info = GeminiUsageParser.ParseCodeAssistInfo(loadBody, credentials.HostedDomain);
                if (info.ConsumerTierDeprecated)
                {
                    return FetchResult.Failure(
                        ProviderStatus.Unsupported,
                        "Google retired Gemini CLI OAuth for personal/AI Pro/Ultra accounts. Install and sign in with Antigravity (`agy`) instead.");
                }
            }
        }

        // Step B: retrieveUserQuota fetches per-model remaining fractions and reset times.
        var projectId = info?.ProjectId;
        if (string.IsNullOrWhiteSpace(projectId))
        {
            var envProject = _cloudProject();
            if (!string.IsNullOrWhiteSpace(envProject)) projectId = envProject.Trim();
        }

        var quotaBodyJson = string.IsNullOrWhiteSpace(projectId)
            ? "{}"
            : JsonSerializer.Serialize(new { project = projectId });

        using var quotaReq = new HttpRequestMessage(HttpMethod.Post, RetrieveUserQuotaUri);
        AddCommonHeaders(quotaReq, credentials.AccessToken);
        quotaReq.Content = new StringContent(quotaBodyJson, Encoding.UTF8, "application/json");

        var (body, failure) = await SendAsync(quotaReq, GeminiRefreshHint, cancellationToken).ConfigureAwait(false);
        if (failure is not null) return failure;

        if (!GeminiUsageParser.TryParseQuota(body!, info?.PlanLabel, out var reading, out var error))
        {
            CoreLog.Info?.Invoke(error ?? "Gemini usage response could not be parsed");
            return FetchResult.Failure(ProviderStatus.BadResponse, "Gemini usage response changed shape; an update may be needed.");
        }

        CoreLog.Verbose?.Invoke($"Google: using Gemini CLI credentials from {credentials.SourceLabel}");
        return FetchResult.Success(reading);
    }

    private GeminiCredentials? FindGeminiCredentials(DateTimeOffset now, out bool sawExpired)
    {
        sawExpired = false;
        foreach (var location in _geminiLocations())
        {
            var text = CredentialFiles.ReadShared(location.Path);
            if (text is null) continue;
            var parsed = CredentialFiles.ParseGemini(text, location.Label);
            if (parsed is null)
            {
                CoreLog.Verbose?.Invoke($"Google: credentials at {location.Label} have no OAuth token");
                continue;
            }

            if (parsed.IsExpired(now))
            {
                CoreLog.Verbose?.Invoke($"Google: Gemini credentials at {location.Label} expired {parsed.ExpiresAt:u}");
                sawExpired = true;
                continue;
            }

            CoreLog.Verbose?.Invoke($"Google: found Gemini credentials at {location.Label}");
            return parsed;
        }

        return null;
    }

    private string? FindUnsupportedGeminiAuthMode()
    {
        if (_geminiSettingsLocations is null) return null;
        foreach (var location in _geminiSettingsLocations())
        {
            var text = CredentialFiles.ReadShared(location.Path);
            if (text is null) continue;
            if (CredentialFiles.ParseGeminiUnsupportedAuthType(text) is { } mode) return mode;
        }

        return null;
    }
}
