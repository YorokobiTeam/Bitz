using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;
using Yorokobi.mGAds.Api;

/// <summary>
/// Captures real-time ad auction explainability (parsed from AdResponse.RawJson),
/// per-instance click billing / deduplication annotations, NO_FILL errors, and reward events
/// for the hidden mobile Demo Inspector. Never modifies SDK transport or billing payloads.
/// </summary>
public static class BitzDemoTelemetryStore
{
    public sealed class AdDecisionSnapshot
    {
        public string TimestampLocal;
        public float LoadedUnscaledTime;
        public string Format;
        public string Title;
        public string RequestId;
        public string InstanceId;
        public string CampaignId;
        public string CreativeId;
        public string ClickThroughUrl;
        public string BidModel;
        public double NativeBidEcpm;
        public bool HasPCtr;
        public double PCtr;
        public bool PCtrFallback;
        public bool HasFatigue;
        public double FatigueDiscount;
        public bool HasPacing;
        public double PacingMultiplier;
        public string[] Reasons = Array.Empty<string>();
        public string AccountName;
        public string AdUserId;
    }

    public sealed class TelemetryEvent
    {
        public string TimestampLocal;
        public string Format;
        public string Kind;
        public string Badge;
        public string Summary;
        public string RequestId;
    }

    public sealed class PopOutcomeSnapshot
    {
        public string TimestampLocal;
        public bool Verified;
        public string Badge;
        public string Summary;
        public string ServerMessage;
        public long HttpStatus;
        public string RequestId;
    }

    private const int MaxEvents = 40;

    private static readonly List<TelemetryEvent> events = new List<TelemetryEvent>(MaxEvents);
    private static readonly Dictionary<string, int> clicksByInstance = new Dictionary<string, int>(StringComparer.Ordinal);
    private static readonly Dictionary<string, float> loadedTimeByInstance = new Dictionary<string, float>(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> formatHealth = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["BANNER"] = "Idle",
        ["INTERSTITIAL"] = "Idle",
        ["REWARDED"] = "Idle"
    };

    public static AdDecisionSnapshot LastBannerDecision { get; private set; }
    public static AdDecisionSnapshot LastInterstitialDecision { get; private set; }
    public static AdDecisionSnapshot LastRewardedDecision { get; private set; }
    public static AdDecisionSnapshot LastDecision { get; private set; }
    public static BitzAdDiagnosticsFormatter.FormattedAdIssue LastIssue { get; private set; }
    public static PopOutcomeSnapshot LastPopOutcome { get; private set; }
    public static string LastErrorSummary { get; private set; }
    public static string LastErrorRequestId { get; private set; }
    public static int TotalAdsLoaded { get; private set; }
    public static int TotalClicks { get; private set; }
    public static int TotalNoFills { get; private set; }
    public static int TotalRewardsEarned { get; private set; }
    public static IReadOnlyList<TelemetryEvent> Events => events;

    public static string GetFormatHealth(string format)
    {
        if (string.IsNullOrWhiteSpace(format)) return "Idle";
        return formatHealth.TryGetValue(format.Trim(), out var status) ? status : "Idle";
    }

    public static event Action Changed;

    public static AdDecisionSnapshot RecordBannerLoaded(AdResponse response)
    {
        return RecordAdLoaded("BANNER", response);
    }

    public static AdDecisionSnapshot RecordAdLoaded(string slotFormat, AdResponse response)
    {
        if (response == null) return null;

        var normalizedSlot = string.IsNullOrWhiteSpace(slotFormat)
            ? (string.IsNullOrWhiteSpace(response.Format) ? "AD" : response.Format.Trim().ToUpperInvariant())
            : slotFormat.Trim().ToUpperInvariant();

        var nowTime = Time.unscaledTime;
        var snap = new AdDecisionSnapshot
        {
            TimestampLocal = DateTime.Now.ToString("HH:mm:ss"),
            LoadedUnscaledTime = nowTime,
            Format = normalizedSlot,
            Title = string.IsNullOrWhiteSpace(response.Title) ? normalizedSlot : response.Title.Trim(),
            RequestId = response.RequestId ?? "",
            InstanceId = response.InstanceId ?? "",
            CampaignId = response.CampaignId ?? "",
            CreativeId = response.CreativeId ?? "",
            ClickThroughUrl = response.ClickThroughUrl ?? "",
            NativeBidEcpm = response.NativeBidECPM,
            AccountName = BitzDemoAccount.ActiveDisplayName,
            AdUserId = BitzDemoAccount.ActiveAdUserId
        };

        ParseExplainabilityJson(response.RawJson, snap);

        if (!string.IsNullOrEmpty(snap.InstanceId))
        {
            clicksByInstance[snap.InstanceId] = 0;
            loadedTimeByInstance[snap.InstanceId] = nowTime;
        }

        if (normalizedSlot == "BANNER") LastBannerDecision = snap;
        else if (normalizedSlot == "INTERSTITIAL") LastInterstitialDecision = snap;
        else if (normalizedSlot == "REWARDED") LastRewardedDecision = snap;

        LastDecision = snap;
        LastIssue = null;
        LastErrorSummary = null;
        LastErrorRequestId = null;
        TotalAdsLoaded++;
        formatHealth[normalizedSlot] = string.IsNullOrEmpty(snap.BidModel) ? "OK" : $"OK ({snap.BidModel})";

        var bidLabel = string.IsNullOrEmpty(snap.BidModel) ? "eCPM" : snap.BidModel;
        var pctrText = snap.HasPCtr ? $" pCTR={snap.PCtr * 100.0:0.00}%" : "";
        var fatigueText = snap.HasFatigue ? $" fatigue=x{snap.FatigueDiscount:0.000}" : "";
        var summary = $"\"{snap.Title}\" | {bidLabel} eCPM={snap.NativeBidEcpm:0.##} VND{pctrText}{fatigueText}";

        AddEvent(new TelemetryEvent
        {
            TimestampLocal = snap.TimestampLocal,
            Format = snap.Format,
            Kind = "Loaded",
            Badge = string.IsNullOrEmpty(snap.BidModel) ? "SERVED" : snap.BidModel + " SERVED",
            Summary = summary,
            RequestId = snap.RequestId
        });
        return snap;
    }

    public static void RecordFullScreenLoaded(string format, string note)
    {
        TotalAdsLoaded++;
        LastIssue = null;
        LastErrorSummary = null;
        LastErrorRequestId = null;
        if (!string.IsNullOrWhiteSpace(format))
            formatHealth[format.Trim().ToUpperInvariant()] = "READY";
        AddEvent(new TelemetryEvent
        {
            TimestampLocal = DateTime.Now.ToString("HH:mm:ss"),
            Format = format,
            Kind = "Loaded",
            Badge = "READY",
            Summary = note ?? $"{format} loaded for {BitzDemoAccount.ActiveDisplayName}",
            RequestId = ""
        });
    }

    public static void RecordClick(string format, string instanceId = null, string requestId = null, string bidModel = null)
    {
        TotalClicks++;
        var key = !string.IsNullOrEmpty(instanceId)
            ? instanceId
            : $"{format}:{DateTime.Now:HHmmss}";

        clicksByInstance.TryGetValue(key, out var priorClicks);
        var clickIndex = priorClicks + 1;
        clicksByInstance[key] = clickIndex;

        var elapsedMs = -1;
        if (!string.IsNullOrEmpty(instanceId) && loadedTimeByInstance.TryGetValue(instanceId, out var loadedAt))
        {
            elapsedMs = Mathf.RoundToInt((Time.unscaledTime - loadedAt) * 1000f);
        }

        string badge;
        string detail;
        var isBanner = string.Equals(format, "BANNER", StringComparison.OrdinalIgnoreCase);
        var isCpc = string.Equals(bidModel, "CPC", StringComparison.OrdinalIgnoreCase);

        if (clickIndex >= 2)
        {
            badge = $"CLICK #{clickIndex} (DEDUP 7D)";
            detail = "Same delivery clicked again -> deduplicated by 7d UUIDv5 (no extra charge).";
        }
        else if (isBanner && elapsedMs >= 0 && elapsedMs < 1000)
        {
            badge = "FAST <1S (QUARANTINE?)";
            detail = $"Clicked {elapsedMs}ms after load (<1000ms) -> likely QUARANTINED (SUB_SECOND_CLICK).";
        }
        else if (isCpc)
        {
            badge = "CLICK #1 (CPC BILLABLE)";
            detail = elapsedMs >= 0
                ? $"Signed HMAC click sent ({elapsedMs}ms after view) -> billable CPC event."
                : "Signed HMAC click sent -> billable CPC event.";
        }
        else
        {
            badge = "CLICK #1 (SIGNED HMAC)";
            detail = string.IsNullOrEmpty(bidModel)
                ? "Signed HMAC click sent to /api/v1/events/track (billable if CPC campaign)."
                : $"Signed HMAC click sent ({bidModel}: logged for CTR, billed on impression).";
        }

        AddEvent(new TelemetryEvent
        {
            TimestampLocal = DateTime.Now.ToString("HH:mm:ss"),
            Format = format,
            Kind = "Click",
            Badge = badge,
            Summary = detail,
            RequestId = requestId ?? ""
        });
    }

    public static BitzAdDiagnosticsFormatter.FormattedAdIssue RecordError(
        string format,
        LoadAdError error,
        string adUnitId = null,
        string appId = null)
    {
        var isNoFill = error != null && error.Code == AdErrorCode.NoFill;
        if (isNoFill) TotalNoFills++;

        var issue = BitzAdDiagnosticsFormatter.DescribeError(format, error, adUnitId, appId);
        BitzAdDiagnosticsFormatter.LogStructuredError(issue);

        LastIssue = issue;
        LastErrorSummary = issue.ToPrettyDialogMessage();
        LastErrorRequestId = issue.RequestId;

        var httpShort = issue.HttpStatus > 0 ? $" ({issue.HttpStatus})" : "";
        formatHealth[issue.Format] = issue.CodeLabel + httpShort;

        if (string.Equals(issue.Format, "REWARDED", StringComparison.OrdinalIgnoreCase))
        {
            var isPopReject = error != null &&
                (error.Code == AdErrorCode.VerificationRejected
                 || error.Code == AdErrorCode.Expired
                 || error.Stage == AdErrorStage.PlaybackVerification);
            LastPopOutcome = new PopOutcomeSnapshot
            {
                TimestampLocal = issue.TimestampLocal,
                Verified = false,
                Badge = isPopReject
                    ? $"BLOCKED BY BACKEND · {issue.CodeLabel}"
                    : $"FAILED · {issue.CodeLabel}",
                Summary = issue.Headline,
                ServerMessage = !string.IsNullOrWhiteSpace(issue.RawServerMessage) ? issue.RawServerMessage : issue.LikelyCause,
                HttpStatus = issue.HttpStatus,
                RequestId = issue.RequestId
            };
        }

        AddEvent(new TelemetryEvent
        {
            TimestampLocal = issue.TimestampLocal,
            Format = issue.Format,
            Kind = isNoFill ? "NoFill" : "Error",
            Badge = issue.HttpStatus > 0 ? $"{issue.CodeLabel} {issue.HttpStatus}" : issue.CodeLabel,
            Summary = $"{issue.Headline}. {issue.LikelyCause}",
            RequestId = issue.RequestId
        });
        return issue;
    }

    public static void RecordRewardEarned(string note, string requestId = null)
    {
        TotalRewardsEarned++;
        var now = DateTime.Now.ToString("HH:mm:ss");
        var resolvedReqId = !string.IsNullOrWhiteSpace(requestId)
            ? requestId.Trim()
            : LastRewardedDecision?.RequestId ?? "";
        var summary = note ?? "PoP verified; awaiting Bitz-Server S2S / receipt confirmation.";
        LastPopOutcome = new PopOutcomeSnapshot
        {
            TimestampLocal = now,
            Verified = true,
            Badge = "PASS · POP VERIFIED",
            Summary = summary,
            ServerMessage = "All PoP chunk challenges accepted on real-time schedule.",
            HttpStatus = 200,
            RequestId = resolvedReqId
        };
        AddEvent(new TelemetryEvent
        {
            TimestampLocal = now,
            Format = "REWARDED",
            Kind = "Reward",
            Badge = "POP VERIFIED",
            Summary = summary,
            RequestId = resolvedReqId
        });
    }

    public static void RecordServerOrReward(string format, string badge, string summary, string requestId = null)
    {
        AddEvent(new TelemetryEvent
        {
            TimestampLocal = DateTime.Now.ToString("HH:mm:ss"),
            Format = format ?? "SERVER",
            Kind = "Server",
            Badge = badge ?? "INFO",
            Summary = summary ?? "",
            RequestId = requestId ?? ""
        });
    }

    public static void Clear()
    {
        events.Clear();
        TotalAdsLoaded = 0;
        TotalClicks = 0;
        TotalNoFills = 0;
        TotalRewardsEarned = 0;
        LastIssue = null;
        LastPopOutcome = null;
        LastErrorSummary = null;
        LastErrorRequestId = null;
        formatHealth["BANNER"] = "Idle";
        formatHealth["INTERSTITIAL"] = "Idle";
        formatHealth["REWARDED"] = "Idle";
        Changed?.Invoke();
    }

    private static void AddEvent(TelemetryEvent entry)
    {
        events.Insert(0, entry);
        if (events.Count > MaxEvents)
            events.RemoveRange(MaxEvents, events.Count - MaxEvents);
        Changed?.Invoke();
    }

    private static void ParseExplainabilityJson(string rawJson, AdDecisionSnapshot snap)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return;
        try
        {
            var obj = JObject.Parse(rawJson);

            var bidModel = obj.Value<string>("bid_model");
            if (!string.IsNullOrWhiteSpace(bidModel)) snap.BidModel = bidModel.Trim().ToUpperInvariant();

            if (TryReadDouble(obj, "native_bid_ecpm", out var ecpm)) snap.NativeBidEcpm = ecpm;
            if (TryReadDouble(obj, "pctr", out var pctr)) { snap.HasPCtr = true; snap.PCtr = pctr; }
            if (obj["pctr_fallback"] != null && obj["pctr_fallback"].Type == JTokenType.Boolean)
                snap.PCtrFallback = obj.Value<bool>("pctr_fallback");
            if (TryReadDouble(obj, "fatigue_discount", out var fatigue)) { snap.HasFatigue = true; snap.FatigueDiscount = fatigue; }
            if (TryReadDouble(obj, "pacing_multiplier", out var pacing)) { snap.HasPacing = true; snap.PacingMultiplier = pacing; }

            if (string.IsNullOrEmpty(snap.RequestId)) snap.RequestId = obj.Value<string>("request_id") ?? "";
            if (string.IsNullOrEmpty(snap.InstanceId)) snap.InstanceId = obj.Value<string>("instance_id") ?? "";
            if (string.IsNullOrEmpty(snap.CampaignId)) snap.CampaignId = obj.Value<string>("campaign_id") ?? "";
            if (string.IsNullOrEmpty(snap.CreativeId)) snap.CreativeId = obj.Value<string>("creative_id") ?? "";

            if (obj["reasons"] is JArray arr && arr.Count > 0)
            {
                var list = new List<string>(arr.Count);
                for (var i = 0; i < arr.Count; i++)
                {
                    var text = arr[i]?.ToString();
                    if (!string.IsNullOrWhiteSpace(text)) list.Add(text.Trim());
                }
                snap.Reasons = list.ToArray();
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[BitzTelemetry] Failed to parse AdResponse.RawJson: " + ex.Message);
        }
    }

    private static bool TryReadDouble(JObject obj, string key, out double value)
    {
        value = 0;
        var tok = obj[key];
        if (tok == null || tok.Type == JTokenType.Null) return false;
        if (tok.Type == JTokenType.Float || tok.Type == JTokenType.Integer)
        {
            value = tok.Value<double>();
            return true;
        }
        return double.TryParse(tok.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }
}
