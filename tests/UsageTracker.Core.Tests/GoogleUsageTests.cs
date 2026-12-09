using System.Globalization;
using System.Net;
using System.Text;
using UsageTracker.Core.Google;

namespace UsageTracker.Core.Tests;

public sealed class GoogleUsageTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wut-google-tests-" + Guid.NewGuid());

    public GoogleUsageTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private CredentialLocation Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return new CredentialLocation(path, name);
    }

    private CredentialLocation Missing(string name) => new(Path.Combine(_dir, name), name);

    private static string JwtWithClaims(string payloadJson)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("""{"alg":"none"}""")}.{B64(payloadJson)}.sig";
    }

    [Fact]
    public void Antigravity_parses_agy_cli_json_with_multiple_pools()
    {
        const string json = """
            {
              "command": {
                "name": "usage",
                "data": {
                  "paidTier": { "name": "Google AI Pro" },
                  "groups": [
                    {
                      "display_name": "Gemini Models",
                      "buckets": [
                        { "bucket_id": "gemini-5h", "window": "5h", "remaining_fraction": 0.58, "reset_time": "2026-12-09T14:30:00Z", "description": "Refreshes in 2h 30m" },
                        { "bucket_id": "gemini-weekly", "window": "weekly", "remaining_fraction": 0.71, "reset_time": "2026-12-13T18:00:00Z", "description": "Weekly limit" }
                      ]
                    },
                    {
                      "display_name": "Claude and GPT models",
                      "buckets": [
                        { "bucket_id": "3p-5h", "window": "5h", "remaining_fraction": 0.88, "reset_time": "2026-12-09T15:00:00Z", "description": "Refreshes in 3h" },
                        { "bucket_id": "3p-weekly", "window": "weekly", "remaining_fraction": 0.40, "reset_time": "2026-12-14T00:00:00Z", "description": "Weekly limit" }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var ok = AntigravityUsageParser.TryParse(json, Now, out var reading, out var error);

        Assert.True(ok, error);
        Assert.Equal("AI Pro", reading.PlanLabel);
        // Most constrained 5h is Gemini (42% used vs 12% used); most constrained weekly is Claude & GPT (60% used vs 29% used).
        Assert.Equal(42, reading.Session!.UsedPercent, precision: 4);
        Assert.Equal(60, reading.Weekly!.UsedPercent, precision: 4);
        Assert.NotNull(reading.Pools);
        Assert.Equal(2, reading.Pools!.Count);
        Assert.Equal("Gemini Models", reading.Pools[0].Name);
        Assert.Equal("Claude & GPT", reading.Pools[1].Name);
        Assert.Equal(42, reading.Pools[0].Session!.UsedPercent, precision: 4);
        Assert.Equal(29, reading.Pools[0].Weekly!.UsedPercent, precision: 4);
        Assert.Equal(12, reading.Pools[1].Session!.UsedPercent, precision: 4);
        Assert.Equal(60, reading.Pools[1].Weekly!.UsedPercent, precision: 4);
    }

    [Fact]
    public void Antigravity_drops_synthetic_rolling_reset_for_untouched_buckets()
    {
        var rolling5h = Now.AddHours(5).AddSeconds(2).ToString("O");
        var rolling7d = Now.AddDays(7).AddSeconds(1).ToString("O");
        var json = $$"""
            {
              "groups": [
                {
                  "displayName": "Gemini Models",
                  "buckets": [
                    { "bucketId": "gemini-5h", "window": "5h", "remainingFraction": 1.0, "resetTime": "{{rolling5h}}" },
                    { "bucketId": "gemini-weekly", "window": "weekly", "remainingFraction": 1.0, "resetTime": "{{rolling7d}}" }
                  ]
                }
              ]
            }
            """;

        var ok = AntigravityUsageParser.TryParse(json, Now, out var reading, out var error);

        Assert.True(ok, error);
        Assert.Equal(0, reading.Session!.UsedPercent, precision: 4);
        Assert.Null(reading.Session.ResetsAt);
        Assert.Equal(0, reading.Weekly!.UsedPercent, precision: 4);
        Assert.Null(reading.Weekly.ResetsAt);
    }

    [Fact]
    public void Antigravity_parses_flat_buckets_and_starter_weekly_only()
    {
        const string json = """
            {
              "buckets": [
                { "bucketId": "gemini-weekly", "displayName": "Weekly Limit Remaining", "remainingFraction": 0.65, "resetTime": "2026-12-14T12:00:00Z", "description": "Weekly" }
              ]
            }
            """;

        var ok = AntigravityUsageParser.TryParse(json, Now, out var reading, out var error);

        Assert.True(ok, error);
        Assert.Null(reading.Session);
        Assert.Equal(35, reading.Weekly!.UsedPercent, precision: 4);
        Assert.Equal("Antigravity", reading.PlanLabel);
    }

    [Fact]
    public void Antigravity_rejects_unrecognized_shape()
    {
        Assert.False(AntigravityUsageParser.TryParse("""{"status":"ok"}""", Now, out _, out _));
        Assert.False(AntigravityUsageParser.TryParse("not json", Now, out _, out _));
    }

    [Fact]
    public void Gemini_parses_pro_and_flash_buckets_picking_lowest_remaining()
    {
        const string json = """
            {
              "buckets": [
                { "modelId": "gemini-2.5-pro", "remainingFraction": 0.80, "resetTime": "2026-12-10T08:00:00Z" },
                { "modelId": "gemini-3-pro", "remainingFraction": 0.45, "resetTime": "2026-12-10T06:00:00Z" },
                { "modelId": "gemini-2.5-flash", "remainingFraction": 0.90, "resetTime": "2026-12-10T08:00:00Z" },
                { "modelId": "gemini-2.5-flash-lite", "remainingFraction": 0.99, "resetTime": "2026-12-10T08:00:00Z" }
              ]
            }
            """;

        var ok = GeminiUsageParser.TryParseQuota(json, "Workspace", out var reading, out var error);

        Assert.True(ok, error);
        Assert.Equal("Workspace", reading.PlanLabel);
        Assert.Equal("Pro", reading.SessionLabel);
        Assert.Equal("Flash", reading.WeeklyLabel);
        Assert.Equal(55, reading.Session!.UsedPercent, precision: 4);
        Assert.Equal(10, reading.Weekly!.UsedPercent, precision: 4);
        Assert.Equal(Pace.DailyLength, reading.SessionLength);
    }

    [Fact]
    public void Gemini_loadCodeAssist_detects_consumer_deprecation_but_preserves_workspace()
    {
        const string deprecatedJson = """
            {
              "ineligibleTiers": [
                { "reasonCode": "UNSUPPORTED_CLIENT", "reasonMessage": "Use Antigravity instead." }
              ]
            }
            """;

        var consumer = GeminiUsageParser.ParseCodeAssistInfo(deprecatedJson, hostedDomain: null);
        Assert.True(consumer.ConsumerTierDeprecated);

        var workspace = GeminiUsageParser.ParseCodeAssistInfo(deprecatedJson, hostedDomain: "acme.com");
        Assert.False(workspace.ConsumerTierDeprecated);
        Assert.Equal("Workspace", workspace.PlanLabel);
    }

    [Fact]
    public void Parses_gemini_oauth_creds_and_settings()
    {
        var idToken = JwtWithClaims("""{"email":"a@acme.com","hd":"acme.com"}""");
        var json = $$"""{"access_token":"ya29.abc","expiry_date":{{Now.AddHours(1).ToUnixTimeMilliseconds()}},"id_token":"{{idToken}}"}""";

        var creds = CredentialFiles.ParseGemini(json, "Windows");
        Assert.NotNull(creds);
        Assert.Equal("ya29.abc", creds!.AccessToken);
        Assert.Equal("acme.com", creds.HostedDomain);
        Assert.False(creds.IsExpired(Now));
        Assert.True(creds.IsExpired(Now.AddHours(2)));

        Assert.Equal("Gemini API key", CredentialFiles.ParseGeminiUnsupportedAuthType("""{"security":{"auth":{"selectedType":"gemini-api-key"}}}"""));
        Assert.Equal("Vertex AI", CredentialFiles.ParseGeminiUnsupportedAuthType("""{"selectedAuthType":"USE_VERTEX_AI"}"""));
        Assert.Null(CredentialFiles.ParseGeminiUnsupportedAuthType("""{"security":{"auth":{"selectedType":"oauth-personal"}}}"""));
    }

    [Fact]
    public async Task Auto_detect_prefers_antigravity_cli_without_touching_gemini_files()
    {
        var probedGemini = false;
        IEnumerable<CredentialLocation> GeminiLocations()
        {
            probedGemini = true;
            yield return Missing("oauth_creds.json");
        }

        const string agyJson = """
            {
              "command": {
                "data": {
                  "groups": [
                    { "displayName": "Gemini Models", "buckets": [{ "bucketId": "gemini-5h", "window": "5h", "remaining_fraction": 0.70 }] }
                  ]
                }
              }
            }
            """;

        var handler = new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var provider = new GoogleUsageProvider(
            new HttpClient(handler),
            _ => Task.FromResult(new AntigravityCliResult(AntigravityCliOutcome.Ok, Output: agyJson)),
            GeminiLocations,
            clock: () => Now);

        var result = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Ok, result.Status);
        Assert.Equal(30, result.Reading!.Session!.UsedPercent, precision: 4);
        Assert.False(probedGemini);
        Assert.Empty(handler.Uris);
    }

    [Fact]
    public async Task Auto_detect_falls_back_to_gemini_cli_when_agy_is_missing()
    {
        var creds = Write("oauth_creds.json", $$"""{"access_token":"ya29.good","expiry_date":{{Now.AddHours(2).ToUnixTimeMilliseconds()}}}""");
        var handler = new RoutingHandler(req =>
        {
            if (req.RequestUri == GoogleUsageProvider.LoadCodeAssistUri)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"cloudaicompanionProject":"proj-123","currentTier":{"id":"standard-tier"}}"""),
                };
            }

            if (req.RequestUri == GoogleUsageProvider.RetrieveUserQuotaUri)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"buckets":[{"modelId":"gemini-2.5-pro","remainingFraction":0.6},{"modelId":"gemini-2.5-flash","remainingFraction":0.85}]}"""),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var provider = new GoogleUsageProvider(
            new HttpClient(handler),
            _ => Task.FromResult(new AntigravityCliResult(AntigravityCliOutcome.NotInstalled)),
            () => new[] { creds },
            clock: () => Now);

        var result = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Ok, result.Status);
        Assert.Equal("Code Assist", result.Reading!.PlanLabel);
        Assert.Equal(40, result.Reading.Session!.UsedPercent, precision: 4);
        Assert.Equal(15, result.Reading.Weekly!.UsedPercent, precision: 4);
        Assert.Equal(2, handler.Uris.Count);
    }

    [Fact]
    public async Task Auto_detect_reports_consumer_deprecation_clearly()
    {
        var creds = Write("oauth_creds.json", $$"""{"access_token":"ya29.consumer","expiry_date":{{Now.AddHours(2).ToUnixTimeMilliseconds()}}}""");
        var handler = new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ineligibleTiers":[{"reasonCode":"UNSUPPORTED_CLIENT"}]}"""),
        });

        var provider = new GoogleUsageProvider(
            new HttpClient(handler),
            _ => Task.FromResult(new AntigravityCliResult(AntigravityCliOutcome.NotInstalled)),
            () => new[] { creds },
            clock: () => Now);

        var result = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Unsupported, result.Status);
        Assert.Contains("agy", result.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Auto_detect_returns_not_signed_in_when_neither_source_exists()
    {
        var handler = new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var provider = new GoogleUsageProvider(
            new HttpClient(handler),
            _ => Task.FromResult(new AntigravityCliResult(AntigravityCliOutcome.NotInstalled)),
            () => new[] { Missing("oauth_creds.json") },
            () => new[] { Missing("settings.json") },
            clock: () => Now);

        var result = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.NotSignedIn, result.Status);
        Assert.Empty(handler.Uris);
    }

    [Fact]
    public void Format_helpers_handle_short_reset_and_pace_delta()
    {
        var culture = CultureInfo.GetCultureInfo("en-US");
        Assert.Equal("resets in 2h 15m", Format.ShortReset(Now.AddHours(2).AddMinutes(15), Now, TimeZoneInfo.Utc, culture));
        Assert.Equal("+17% fast", Format.PaceDelta(new UsageWindow(73, Now.AddHours(2)), 0.56));
        Assert.Equal("-18% spare", Format.PaceDelta(new UsageWindow(12, Now.AddHours(3)), 0.30));
        Assert.Equal("on pace", Format.PaceDelta(new UsageWindow(50, Now.AddHours(2.5)), 0.50));
    }

    private sealed class RoutingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public List<Uri?> Uris { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri);
            return Task.FromResult(_responder(request));
        }
    }
}
