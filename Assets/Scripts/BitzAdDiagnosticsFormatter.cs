using System;
using System.Text;
using UnityEngine;
using Yorokobi.mGAds.Api;

/// <summary>
/// Wraps the SDK's rich LoadAdError metadata (Stage, Code, IsRetryable, ServerErrorCode, DeveloperFixHint)
/// into:
/// 1) Player-safe UI messages on Production keys (with a subtle support Ref tag),
/// 2) Detailed sandbox dialog copy on Sandbox keys,
/// 3) Structured multi-line developer reports for Unity Console, logcat, and the hidden Demo Inspector.
/// </summary>
public static class BitzAdDiagnosticsFormatter
{
    public sealed class FormattedAdIssue
    {
        public string Format;
        public string StageLabel;
        public string CodeLabel;
        public long HttpStatus;
        public string ServerErrorCode;
        public bool IsRetryable;
        public string PlayerMessage;
        public string Headline;
        public string LikelyCause;
        public string FixHint;
        public string RawServerMessage;
        public string RequestId;
        public string AdUnitId;
        public string AppId;
        public string AccountDisplay;
        public string AdUserId;
        public string TimestampLocal;

        /// <summary>
        /// Returns player-safe copy on Production keys (with a subtle Early Access support ref),
        /// or detailed diagnostic copy when running on a Sandbox SDK key.
        /// </summary>
        public string ToPrettyDialogMessage()
        {
            var isSandbox = string.Equals(BitzAds.ActiveEnvironmentLabel, "Sandbox", StringComparison.OrdinalIgnoreCase);
            if (isSandbox)
            {
                var codeTag = HttpStatus > 0 ? $"{CodeLabel} · HTTP {HttpStatus}" : CodeLabel;
                var reqTag = !string.IsNullOrWhiteSpace(RequestId) ? $" (Req: {ShortId(RequestId)})" : "";
                return $"[Sandbox/{StageLabel}] {Headline} ({codeTag}).\n{LikelyCause}{reqTag}";
            }

            var safeText = string.IsNullOrWhiteSpace(PlayerMessage)
                ? "No ad is available right now. Please try again."
                : PlayerMessage;
            var refPart = !string.IsNullOrWhiteSpace(RequestId)
                ? $"{CodeLabel} · {ShortId(RequestId)}"
                : CodeLabel;
            return $"{safeText}\nRef: {refPart}";
        }

        public string ToStructuredLogBlock()
        {
            var sb = new StringBuilder(420);
            var httpTag = HttpStatus > 0 ? $" (HTTP {HttpStatus})" : "";
            var srvTag = !string.IsNullOrWhiteSpace(ServerErrorCode) ? $" serverCode={ServerErrorCode}" : "";
            sb.AppendLine($"[BitzAds][ERROR][{StageLabel}] {Format} failed — {CodeLabel}{httpTag}{srvTag} retryable={(IsRetryable ? "true" : "false")}");
            sb.AppendLine($"  Headline  : {Headline}");
            sb.AppendLine($"  Cause     : {LikelyCause}");
            sb.AppendLine($"  FixHint   : {FixHint}");
            if (!string.IsNullOrWhiteSpace(RawServerMessage))
                sb.AppendLine($"  ServerMsg : {RawServerMessage}");
            sb.AppendLine($"  RequestId : {(string.IsNullOrWhiteSpace(RequestId) ? "(none)" : RequestId)}");
            sb.AppendLine($"  AdUnitId  : {(string.IsNullOrWhiteSpace(AdUnitId) ? "(unconfigured)" : AdUnitId)}");
            sb.AppendLine($"  AppId     : {(string.IsNullOrWhiteSpace(AppId) ? "(unverified)" : AppId)}");
            sb.Append($"  Account   : {AccountDisplay} (userId={AdUserId})");
            return sb.ToString();
        }
    }

    public static FormattedAdIssue DescribeError(
        string format,
        LoadAdError error,
        string adUnitId = null,
        string appId = null)
    {
        var resolvedFmt = !string.IsNullOrWhiteSpace(format)
            ? format.Trim().ToUpperInvariant()
            : !string.IsNullOrWhiteSpace(error?.Format)
                ? error.Format.Trim().ToUpperInvariant()
                : "AD";

        var resolvedUnit = !string.IsNullOrWhiteSpace(adUnitId)
            ? adUnitId.Trim()
            : error?.AdUnitId ?? "";

        var code = error != null ? error.Code : AdErrorCode.InternalError;
        var stage = error != null ? error.Stage : AdErrorStage.Unknown;
        var http = error != null ? error.HttpStatusCode : 0L;
        var rawMsg = error?.Message ?? "";
        var reqId = error?.RequestId ?? "";
        var serverCode = error?.ServerErrorCode ?? "";
        var retryable = error != null && error.IsRetryable;
        var playerMsg = error != null ? error.DescribeForUser() : "Could not load the ad. Please try again.";
        var fixHint = error != null ? error.DeveloperFixHint() : "Inspect Unity Console or /admin/bidding-audit.";

        var codeLabel = code.ToString().ToUpperInvariant();
        string headline;
        string cause;

        switch (code)
        {
            case AdErrorCode.NoFill:
                codeLabel = "NO_FILL";
                headline = $"No eligible {resolvedFmt} ad available";
                cause = resolvedFmt == "REWARDED"
                    ? "No ACTIVE campaign currently has an approved REWARDED video matching geo, floor, budget, or frequency cap."
                    : $"No ACTIVE campaign matched this {resolvedFmt} slot (archived/paused, budget exhausted, below floor, targeting mismatch, or freq cap).";
                break;

            case AdErrorCode.PlacementForbidden:
                codeLabel = "PLACEMENT_FORBIDDEN";
                headline = $"{resolvedFmt} ad unit is forbidden for this App";
                cause = $"Ad Unit {ShortId(resolvedUnit)} does not belong to App {ShortId(appId ?? MGAdsSdk.VerifiedAppId)} or is archived/disabled.";
                break;

            case AdErrorCode.PlacementNotFound:
                codeLabel = "PLACEMENT_NOT_FOUND";
                headline = $"{resolvedFmt} ad unit or endpoint not found";
                cause = $"Ad Unit {ShortId(resolvedUnit)} was not found on the server (HTTP 404).";
                break;

            case AdErrorCode.FormatMismatch:
                codeLabel = "FORMAT_MISMATCH";
                headline = $"{resolvedFmt} slot returned the wrong creative format";
                cause = string.IsNullOrWhiteSpace(rawMsg)
                    ? $"Ad Unit {ShortId(resolvedUnit)} is mapped to a different format than {resolvedFmt}."
                    : rawMsg;
                break;

            case AdErrorCode.AssetDownloadFailed:
                codeLabel = "ASSET_DOWNLOAD_FAILED";
                headline = $"{resolvedFmt} creative media failed to download";
                cause = string.IsNullOrWhiteSpace(rawMsg) ? "CDN/storage asset download failed." : rawMsg;
                break;

            case AdErrorCode.AssetDecodeFailed:
                codeLabel = "ASSET_DECODE_FAILED";
                headline = $"{resolvedFmt} creative media could not be decoded";
                cause = string.IsNullOrWhiteSpace(rawMsg) ? "Creative media is corrupt, unsupported, or violates format rules." : rawMsg;
                break;

            case AdErrorCode.VerificationRejected:
            case AdErrorCode.Expired:
                codeLabel = code == AdErrorCode.Expired ? "EXPIRED" : "VERIFICATION_REJECTED";
                headline = $"{resolvedFmt} playback verification failed";
                cause = string.IsNullOrWhiteSpace(rawMsg)
                    ? "Proof-of-Playback rejected timing/hash or the ad session expired."
                    : rawMsg;
                break;

            case AdErrorCode.PlaybackAborted:
            case AdErrorCode.PlaybackFailed:
                codeLabel = code == AdErrorCode.PlaybackAborted ? "PLAYBACK_ABORTED" : "PLAYBACK_FAILED";
                headline = $"{resolvedFmt} playback was interrupted";
                cause = string.IsNullOrWhiteSpace(rawMsg) ? "Fullscreen ad overlay or VideoPlayer failed mid-playback." : rawMsg;
                break;

            case AdErrorCode.NotInitialized:
            case AdErrorCode.InvalidConfiguration:
            case AdErrorCode.Unauthenticated:
                headline = $"mGAds SDK setup/auth issue ({code})";
                cause = string.IsNullOrWhiteSpace(rawMsg) ? "SDK is not initialized or credentials/config are invalid." : rawMsg;
                break;

            case AdErrorCode.AlreadyShowing:
                codeLabel = "ALREADY_SHOWING";
                headline = "Another fullscreen ad is already active";
                cause = string.IsNullOrWhiteSpace(rawMsg) ? "Wait for the current fullscreen ad to finish." : rawMsg;
                break;

            case AdErrorCode.RateLimited:
                codeLabel = "RATE_LIMITED";
                headline = "Ad requests temporarily rate-limited";
                cause = "mGAds Gateway returned HTTP 429.";
                break;

            case AdErrorCode.NetworkError:
            case AdErrorCode.Timeout:
                codeLabel = code == AdErrorCode.Timeout ? "TIMEOUT" : "NETWORK_ERROR";
                headline = $"Could not reach mGAds server for {resolvedFmt}";
                cause = string.IsNullOrWhiteSpace(rawMsg) ? "Device offline or request timed out." : rawMsg;
                break;

            case AdErrorCode.ServerError:
                codeLabel = "SERVER_ERROR";
                headline = $"mGAds server error while serving {resolvedFmt}";
                cause = string.IsNullOrWhiteSpace(rawMsg) ? $"Backend returned HTTP {http}." : rawMsg;
                break;

            default:
                headline = $"Could not load {resolvedFmt} ad";
                cause = string.IsNullOrWhiteSpace(rawMsg) ? "Unexpected SDK failure during ad load." : rawMsg;
                break;
        }

        return new FormattedAdIssue
        {
            Format = resolvedFmt,
            StageLabel = stage.ToString(),
            CodeLabel = codeLabel,
            HttpStatus = http,
            ServerErrorCode = serverCode,
            IsRetryable = retryable,
            PlayerMessage = playerMsg,
            Headline = headline,
            LikelyCause = cause,
            FixHint = fixHint,
            RawServerMessage = rawMsg,
            RequestId = reqId,
            AdUnitId = resolvedUnit,
            AppId = appId ?? MGAdsSdk.VerifiedAppId ?? "",
            AccountDisplay = BitzDemoAccount.ActiveDisplayName,
            AdUserId = BitzDemoAccount.ActiveAdUserId,
            TimestampLocal = DateTime.Now.ToString("HH:mm:ss")
        };
    }

    public static void LogStructuredError(FormattedAdIssue issue)
    {
        if (issue == null) return;
        Debug.LogWarning(issue.ToStructuredLogBlock());
    }

    public static void LogStructuredSuccess(string format, string summary, string requestId = null, string campaignId = null, string adUnitId = null)
    {
        var fmt = string.IsNullOrWhiteSpace(format) ? "AD" : format.Trim().ToUpperInvariant();
        Debug.Log(
            $"[BitzAds][OK] {fmt} served | {summary} | req={ShortId(requestId)} camp={ShortId(campaignId)} unit={ShortId(adUnitId)} account={BitzDemoAccount.ActiveDisplayName} ({BitzDemoAccount.ActiveAdUserId})");
    }

    private static string ShortId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "none";
        var trimmed = value.Trim();
        return trimmed.Length <= 8 ? trimmed : trimmed.Substring(0, 8);
    }
}
