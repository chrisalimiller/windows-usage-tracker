using System.Text.Json;

namespace UsageTracker.Core.Google;

/// <summary>
/// Parses Antigravity quota payloads from <c>agy -p /usage --output-format json</c>
/// (<c>command.data.groups[].buckets[]</c>) as well as direct <c>RetrieveUserQuotaSummary</c>
/// responses (<c>groups[].buckets[]</c> or flat <c>buckets[]</c>).
/// </summary>
public static class AntigravityUsageParser
{
    private static readonly TimeSpan RollingResetTolerance = TimeSpan.FromSeconds(65);
    private static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    public static bool TryParse(string json, DateTimeOffset now, out UsageReading reading, out string? error)
    {
        reading = new UsageReading(null, null);
        error = null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = "Antigravity usage output is not JSON: " + ex.Message;
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Antigravity usage output is not a JSON object";
                return false;
            }

            // `agy -p /usage --output-format json` wraps the summary under command.data (or data).
            var payload = root.Child("command")?.Child("data")
                ?? root.Child("data")
                ?? root;

            var plan = ReadPlanLabel(root) ?? ReadPlanLabel(payload) ?? "Antigravity";
            var pools = new List<QuotaPool>();

            if (payload.Child("groups") is { ValueKind: JsonValueKind.Array } groups)
            {
                foreach (var group in groups.EnumerateArray())
                {
                    if (group.ValueKind != JsonValueKind.Object) continue;
                    var groupName = group.Child("displayName").String()
                        ?? group.Child("display_name").String()
                        ?? group.Child("name").String();
                    if (group.Child("buckets") is not { ValueKind: JsonValueKind.Array } groupBuckets) continue;

                    var (session, weekly) = ParseBucketList(groupBuckets, now, out var inferredName);
                    if (session is null && weekly is null) continue;
                    var name = NormalizePoolName(groupName ?? inferredName ?? "Models");
                    pools.Add(new QuotaPool(name, session, weekly));
                }
            }
            else if (payload.Child("buckets") is { ValueKind: JsonValueKind.Array } flatBuckets)
            {
                // Flat buckets array: partition by bucketId prefix (gemini-* vs 3p-* vs other).
                var byGroup = new Dictionary<string, (UsageWindow? Session, UsageWindow? Weekly)>(StringComparer.OrdinalIgnoreCase);
                foreach (var bucket in flatBuckets.EnumerateArray())
                {
                    if (bucket.ValueKind != JsonValueKind.Object) continue;
                    if (!TryParseBucket(bucket, now, out var isWeekly, out var window, out var bucketId)) continue;
                    var groupName = GroupNameFromBucketId(bucketId);
                    byGroup.TryGetValue(groupName, out var existing);
                    existing = isWeekly
                        ? (existing.Session, PickMostConstrained(existing.Weekly, window))
                        : (PickMostConstrained(existing.Session, window), existing.Weekly);
                    byGroup[groupName] = existing;
                }

                foreach (var kv in byGroup)
                {
                    if (kv.Value.Session is not null || kv.Value.Weekly is not null)
                    {
                        pools.Add(new QuotaPool(kv.Key, kv.Value.Session, kv.Value.Weekly));
                    }
                }
            }
            else
            {
                error = "Antigravity usage response has neither groups nor buckets: " + Json.DescribeShape(json);
                return false;
            }

            if (pools.Count == 0)
            {
                error = "Antigravity usage response had no usable quota buckets: " + Json.DescribeShape(json);
                return false;
            }

            // Order Gemini pool first so ties prefer Gemini (matching Antigravity UI).
            pools.Sort((a, b) => PoolOrder(a.Name).CompareTo(PoolOrder(b.Name)));

            UsageWindow? primarySession = null;
            UsageWindow? primaryWeekly = null;
            foreach (var pool in pools)
            {
                primarySession = PickMostConstrained(primarySession, pool.Session);
                primaryWeekly = PickMostConstrained(primaryWeekly, pool.Weekly);
            }

            reading = new UsageReading(
                Session: primarySession,
                Weekly: primaryWeekly,
                PlanLabel: plan,
                Pools: pools.Count > 1 ? pools : null);
            return true;
        }
    }

    private static (UsageWindow? Session, UsageWindow? Weekly) ParseBucketList(JsonElement buckets, DateTimeOffset now, out string? inferredName)
    {
        UsageWindow? session = null;
        UsageWindow? weekly = null;
        inferredName = null;

        foreach (var bucket in buckets.EnumerateArray())
        {
            if (bucket.ValueKind != JsonValueKind.Object) continue;
            if (!TryParseBucket(bucket, now, out var isWeekly, out var window, out var bucketId)) continue;
            inferredName ??= GroupNameFromBucketId(bucketId);
            if (isWeekly)
            {
                weekly ??= window;
            }
            else
            {
                session ??= window;
            }
        }

        return (session, weekly);
    }

    private static bool TryParseBucket(JsonElement bucket, DateTimeOffset now, out bool isWeekly, out UsageWindow window, out string? bucketId)
    {
        isWeekly = false;
        window = default!;
        bucketId = bucket.Child("bucketId").String() ?? bucket.Child("bucket_id").String() ?? bucket.Child("id").String();

        var windowKind = bucket.Child("window").String()
            ?? bucket.Child("cadence").String()
            ?? bucketId
            ?? bucket.Child("displayName").String()
            ?? bucket.Child("display_name").String();

        if (!TryClassifyWindow(windowKind, out isWeekly)) return false;

        double? usedPercent = null;
        var remaining = bucket.Child("remainingFraction").Number()
            ?? bucket.Child("remaining_fraction").Number()
            ?? bucket.Child("remaining")?.Child("remainingFraction").Number()
            ?? bucket.Child("remaining")?.Child("remaining_fraction").Number();

        if (remaining is { } rem)
        {
            var frac = rem > 1.0 && rem <= 100.0 ? rem / 100.0 : rem;
            usedPercent = Math.Clamp((1.0 - Math.Clamp(frac, 0.0, 1.0)) * 100.0, 0.0, 100.0);
        }
        else if ((bucket.Child("usedPercent").Number() ?? bucket.Child("used_percent").Number()) is { } used)
        {
            usedPercent = Math.Clamp(used, 0.0, 100.0);
        }

        if (usedPercent is null) return false;

        var resetsAt = ReadResetTime(bucket);
        var span = isWeekly ? Pace.WeeklyLength : Pace.SessionLength;
        var description = bucket.Child("description").String();

        // Untouched buckets often report remainingFraction=1, no description, and a rolling
        // resetTime = now + windowSpan. Drop that synthetic countdown so 0% used stays clean.
        if (resetsAt is { } r)
        {
            var until = r - now;
            if (until > span + MaxClockSkew)
            {
                resetsAt = null;
            }
            else if (usedPercent.Value <= 0.0001
                && string.IsNullOrWhiteSpace(description)
                && Math.Abs((until - span).TotalSeconds) <= RollingResetTolerance.TotalSeconds)
            {
                resetsAt = null;
            }
        }

        window = new UsageWindow(usedPercent.Value, resetsAt);
        return true;
    }

    private static DateTimeOffset? ReadResetTime(JsonElement bucket)
    {
        var el = bucket.Child("resetTime") ?? bucket.Child("reset_time") ?? bucket.Child("resetsAt") ?? bucket.Child("resets_at");
        if (el is null) return null;
        if (el.IsoDate() is { } iso) return iso;
        if (el.Integer() is { } unix and > 0)
        {
            return unix > 100_000_000_000 && unix < 253_402_300_799_000
                ? DateTimeOffset.FromUnixTimeMilliseconds(unix)
                : unix < 253_402_300_799
                    ? DateTimeOffset.FromUnixTimeSeconds(unix)
                    : null;
        }

        return null;
    }

    private static bool TryClassifyWindow(string? text, out bool isWeekly)
    {
        isWeekly = false;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.ToLowerInvariant();
        if (s.Contains("week") || s.Contains("7d"))
        {
            isWeekly = true;
            return true;
        }

        if (s.Contains("5h") || s.Contains("five") || s.Contains("5-hour") || s.Contains("5 hour") || s.Contains("session"))
        {
            isWeekly = false;
            return true;
        }

        return false;
    }

    private static string GroupNameFromBucketId(string? bucketId)
    {
        if (string.IsNullOrWhiteSpace(bucketId)) return "Models";
        var s = bucketId.ToLowerInvariant();
        if (s.StartsWith("3p")) return "Claude & GPT";
        if (s.Contains("argon")) return "Gemini Argon";
        if (s.Contains("gemini")) return "Gemini Models";
        return "Models";
    }

    private static string NormalizePoolName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Contains("claude", StringComparison.OrdinalIgnoreCase) && trimmed.Contains("gpt", StringComparison.OrdinalIgnoreCase))
        {
            return "Claude & GPT";
        }

        return trimmed;
    }

    private static int PoolOrder(string name)
    {
        if (name.Equals("Gemini Models", StringComparison.OrdinalIgnoreCase)) return 0;
        if (name.Contains("gemini", StringComparison.OrdinalIgnoreCase)) return 1;
        if (name.Contains("claude", StringComparison.OrdinalIgnoreCase) || name.Contains("gpt", StringComparison.OrdinalIgnoreCase)) return 2;
        return 3;
    }

    private static UsageWindow? PickMostConstrained(UsageWindow? a, UsageWindow? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return b.UsedPercent > a.UsedPercent ? b : a;
    }

    private static string? ReadPlanLabel(JsonElement obj)
    {
        var plan = obj.Child("paidTier")?.Child("name").String()
            ?? obj.Child("paid_tier")?.Child("name").String()
            ?? obj.Child("plan").String()
            ?? obj.Child("planName").String()
            ?? obj.Child("plan_name").String()
            ?? obj.Child("tier").String();
        if (string.IsNullOrWhiteSpace(plan)) return null;
        return ShortenGooglePlan(plan);
    }

    internal static string ShortenGooglePlan(string plan)
    {
        var s = plan.Trim();
        if (s.StartsWith("Google ", StringComparison.OrdinalIgnoreCase) && s.Length > 7)
        {
            s = s[7..].Trim();
        }

        return s;
    }
}

/// <summary>Result of parsing <c>v1internal:loadCodeAssist</c> metadata for Gemini CLI.</summary>
public sealed record CodeAssistInfo(string? ProjectId, string? PlanLabel, bool ConsumerTierDeprecated);

/// <summary>
/// Parses responses from Google Cloud Code Assist endpoints used by Gemini CLI
/// (<c>v1internal:loadCodeAssist</c> and <c>v1internal:retrieveUserQuota</c>).
/// </summary>
public static class GeminiUsageParser
{
    public static CodeAssistInfo ParseCodeAssistInfo(string json, string? hostedDomain)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new CodeAssistInfo(null, null, false);

            var project = root.Child("cloudaicompanionProject").String();
            var paidName = root.Child("paidTier")?.Child("name").String();
            var currentId = root.Child("currentTier")?.Child("id").String();
            var currentName = root.Child("currentTier")?.Child("name").String();

            var hasUnsupportedClient = false;
            if (root.Child("ineligibleTiers") is { ValueKind: JsonValueKind.Array } ineligible)
            {
                foreach (var tier in ineligible.EnumerateArray())
                {
                    var reason = tier.Child("reasonCode").String();
                    if (string.Equals(reason, "UNSUPPORTED_CLIENT", StringComparison.OrdinalIgnoreCase))
                    {
                        hasUnsupportedClient = true;
                        break;
                    }
                }
            }

            // Consumer Gemini CLI OAuth shutdown (June 2026) surfaces as no currentTier +
            // UNSUPPORTED_CLIENT, excluding Workspace (hd claim) and explicit paidTier accounts.
            var consumerDeprecated = hasUnsupportedClient
                && string.IsNullOrWhiteSpace(currentId)
                && string.IsNullOrWhiteSpace(paidName)
                && string.IsNullOrWhiteSpace(hostedDomain);

            string? plan = null;
            if (!string.IsNullOrWhiteSpace(paidName))
            {
                plan = AntigravityUsageParser.ShortenGooglePlan(paidName);
            }
            else if (string.Equals(currentId, "standard-tier", StringComparison.OrdinalIgnoreCase))
            {
                plan = "Code Assist";
            }
            else if (string.Equals(currentId, "free-tier", StringComparison.OrdinalIgnoreCase))
            {
                plan = !string.IsNullOrWhiteSpace(hostedDomain) ? "Workspace" : "Free";
            }
            else if (!string.IsNullOrWhiteSpace(currentName))
            {
                plan = AntigravityUsageParser.ShortenGooglePlan(currentName);
            }
            else if (!string.IsNullOrWhiteSpace(hostedDomain))
            {
                plan = "Workspace";
            }

            return new CodeAssistInfo(
                string.IsNullOrWhiteSpace(project) ? null : project.Trim(),
                plan,
                consumerDeprecated);
        }
        catch (JsonException)
        {
            return new CodeAssistInfo(null, null, false);
        }
    }

    public static bool TryParseQuota(string json, string? planLabel, out UsageReading reading, out string? error)
    {
        reading = new UsageReading(null, null, planLabel);
        error = null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = "Gemini usage response is not JSON: " + ex.Message;
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Gemini usage response is not a JSON object";
                return false;
            }

            if (root.Child("buckets") is not { ValueKind: JsonValueKind.Array } buckets)
            {
                error = "Gemini usage response has no buckets: " + Json.DescribeShape(json);
                return false;
            }

            UsageWindow? pro = null;
            UsageWindow? flash = null;
            UsageWindow? flashLite = null;
            UsageWindow? fallback = null;

            foreach (var bucket in buckets.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object) continue;
                var rem = bucket.Child("remainingFraction").Number() ?? bucket.Child("remaining_fraction").Number();
                if (rem is null) continue;

                var frac = rem.Value > 1.0 && rem.Value <= 100.0 ? rem.Value / 100.0 : rem.Value;
                var used = Math.Clamp((1.0 - Math.Clamp(frac, 0.0, 1.0)) * 100.0, 0.0, 100.0);
                var resetsAt = (bucket.Child("resetTime") ?? bucket.Child("reset_time")).IsoDate();
                var window = new UsageWindow(used, resetsAt);
                var modelId = (bucket.Child("modelId").String() ?? bucket.Child("model_id").String() ?? string.Empty).ToLowerInvariant();

                if (modelId.Contains("flash") && modelId.Contains("lite"))
                {
                    flashLite = PickHigherUsed(flashLite, window);
                }
                else if (modelId.Contains("flash"))
                {
                    flash = PickHigherUsed(flash, window);
                }
                else if (modelId.Contains("pro"))
                {
                    pro = PickHigherUsed(pro, window);
                }
                else
                {
                    fallback = PickHigherUsed(fallback, window);
                }
            }

            var session = pro ?? fallback ?? flashLite;
            var sessionLabel = pro is not null ? "Pro" : (fallback is not null ? "Daily" : (flashLite is not null ? "Flash Lite" : "Pro"));
            var weekly = flash ?? (pro is not null ? flashLite : null);
            var weeklyLabel = flash is not null ? "Flash" : (weekly is not null ? "Flash Lite" : "Flash");

            if (session is null && weekly is null)
            {
                error = "Gemini usage response had no readable model buckets: " + Json.DescribeShape(json);
                return false;
            }

            reading = new UsageReading(
                Session: session,
                Weekly: weekly,
                PlanLabel: planLabel ?? "Gemini CLI",
                SessionLabel: sessionLabel,
                WeeklyLabel: weeklyLabel,
                SessionLength: Pace.DailyLength,
                WeeklyLength: Pace.DailyLength);
            return true;
        }
    }

    private static UsageWindow PickHigherUsed(UsageWindow? existing, UsageWindow candidate) =>
        existing is null || candidate.UsedPercent > existing.UsedPercent ? candidate : existing;
}
