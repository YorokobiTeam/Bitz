using System;
using UnityEngine;
using UnityEngine.Video;

/// <summary>
/// Mobile-scaled, touch-friendly 3-Tab Demo Inspector for live capstone defense.
/// Hidden by default (game UI stays clean); toggle via F1, 3 quick taps in top-right corner,
/// 4-finger tap, or BitzDebugOverlay.Toggle(). Never grants rewards locally.
/// </summary>
public sealed class BitzAdsDiagnostics : MonoBehaviour
{
    private const float VirtualReferenceHeight = 900f;
    private const float SabotageSpeedMultiplier = 5f;
    private const float SabotageCheckIntervalSeconds = 0.25f;
    private const float ArmedSabotageStartPlayheadSeconds = 0.25f;
    private const float ArmedSabotageTimeoutSeconds = 45f;

    private enum PopSabotageMode { None, ArmedSpeed5x, ActiveSpeed5x }

    private int activeTab;
    private Vector2 scrollPos;
    private string customAccountInput = "";
    private string copiedNote = "";
    private float copiedNoteUntil;
    private string lastChaosNote = "";
    private PopSabotageMode popSabotageMode;
    private float popSabotageArmedUntil;
    private VideoPlayer sabotagePlayer;
    private float lastSabotageCheckRealTime;
    private double lastSabotageCheckVideoTime;
    private bool sabotageUsingTimeHop;

    private BitzMagicRewardGateway hostedGateway;
    private string hostedServerUrl;
    private bool hostedInitialFetched;
    private int? hostedLives;
    private bool serverBusy;
    private string hostedMessage = "Ready.";

    private bool stylesReady;
    private GUIStyle boxStyle;
    private GUIStyle cardStyle;
    private GUIStyle headerStyle;
    private GUIStyle subHeaderStyle;
    private GUIStyle labelStyle;
    private GUIStyle monoStyle;
    private GUIStyle buttonStyle;
    private GUIStyle activeTabStyle;
    private GUIStyle textFieldStyle;
    private GUIStyle errorBoxStyle;
    private GUIStyle passBoxStyle;
    private Texture2D darkBgTex;
    private Texture2D cardBgTex;
    private Texture2D tabActiveTex;
    private Texture2D errorBgTex;
    private Texture2D passBgTex;

    private static readonly string[] TabTitles = { "1. Allocation", "2. Clicks & Billing", "3. Server & PoP" };

    private void Awake()
    {
        BitzMagicRewardGateway.TryGetHostedServerUrl(out hostedServerUrl);
    }

    private void OnEnable()
    {
        BitzDemoAccount.AccountChanged += HandleAccountChanged;
    }

    private void OnDisable()
    {
        BitzDemoAccount.AccountChanged -= HandleAccountChanged;
    }

    private void OnDestroy()
    {
        hostedGateway?.Dispose();
        hostedGateway = null;
        if (darkBgTex != null) Destroy(darkBgTex);
        if (cardBgTex != null) Destroy(cardBgTex);
        if (tabActiveTex != null) Destroy(tabActiveTex);
        if (errorBgTex != null) Destroy(errorBgTex);
        if (passBgTex != null) Destroy(passBgTex);
    }

    private void Update()
    {
        if (popSabotageMode == PopSabotageMode.None) return;

        if (popSabotageMode == PopSabotageMode.ArmedSpeed5x)
        {
            if (Time.unscaledTime > popSabotageArmedUntil)
            {
                popSabotageMode = PopSabotageMode.None;
                lastChaosNote = "Auto 5x timed out waiting for Rewarded video playback to start.";
                return;
            }

            var candidate = FindActiveAdVideoPlayer();
            // Wait until PoP /start has succeeded and VideoPlayer is actively advancing past 0.25s.
            if (candidate != null && candidate.isPrepared && candidate.isPlaying && candidate.time >= ArmedSabotageStartPlayheadSeconds)
            {
                EngageSpeed5xOnPlayer(candidate, autoTriggered: true);
            }
            return;
        }

        if (popSabotageMode == PopSabotageMode.ActiveSpeed5x)
        {
            if (sabotagePlayer == null || !sabotagePlayer.gameObject.activeInHierarchy)
            {
                popSabotageMode = PopSabotageMode.None;
                sabotagePlayer = null;
                return;
            }

            if (sabotagePlayer.canSetPlaybackSpeed && sabotagePlayer.playbackSpeed < SabotageSpeedMultiplier - 0.1f)
            {
                sabotagePlayer.playbackSpeed = SabotageSpeedMultiplier;
            }

            var now = Time.unscaledTime;
            if (!sabotagePlayer.isPlaying || now - lastSabotageCheckRealTime < SabotageCheckIntervalSeconds) return;

            var deltaReal = now - lastSabotageCheckRealTime;
            var currentTime = sabotagePlayer.time;
            var deltaVideo = currentTime - lastSabotageCheckVideoTime;

            // Windows Media Foundation / mobile decoders often clamp or ignore playbackSpeed=5x on fMP4
            // when audio is routed to an AudioSource. Fall back to discrete 5x time-hops so the PoP
            // playhead crosses chunk boundaries early and sends a real early challenge to the backend.
            if (deltaVideo < deltaReal * 2.5d && sabotagePlayer.canSetTime)
            {
                sabotageUsingTimeHop = true;
                var maxTarget = sabotagePlayer.length > 0.25
                    ? sabotagePlayer.length - 0.15
                    : currentTime + deltaReal * SabotageSpeedMultiplier;
                var nextTime = Math.Min(currentTime + deltaReal * SabotageSpeedMultiplier, maxTarget);
                sabotagePlayer.time = nextTime;
                currentTime = nextTime;
            }

            lastSabotageCheckRealTime = now;
            lastSabotageCheckVideoTime = currentTime;

            var modeTag = sabotageUsingTimeHop ? "time-hop 5x fallback" : $"native playbackSpeed={sabotagePlayer.playbackSpeed:0.0}x";
            var lenText = sabotagePlayer.length > 0 ? $"{sabotagePlayer.length:0.1}s" : "?";
            lastChaosNote = $"5x sabotage running ({modeTag}) · playhead {currentTime:0.1}s / {lenText} — awaiting PoP HTTP 409 EARLY_ANSWER...";
        }
    }

    private void HandleAccountChanged(string _)
    {
        hostedLives = null;
        hostedInitialFetched = false;
        hostedMessage = $"Switched to {BitzDemoAccount.ActiveDisplayName}. Refreshing lives...";
        if (hostedGateway != null && !serverBusy)
        {
            hostedInitialFetched = true;
            RefreshHostedLivesAsync();
        }
    }

    private void OnGUI()
    {
        if (!BitzDebugOverlay.Visible) return;

        EnsureStyles();
        // Draw above the SDK fullscreen overlay (-10000) so PoP anti-cheat tests can run mid-playback.
        GUI.depth = -10001;

        var scale = Mathf.Max(0.5f, Screen.height / VirtualReferenceHeight);
        var virtualWidth = Screen.width / scale;
        var virtualHeight = Screen.height / scale;
        var panelWidth = Mathf.Clamp(virtualWidth * 0.72f, 520f, 820f);
        if (panelWidth > virtualWidth - 24f) panelWidth = Mathf.Max(300f, virtualWidth - 24f);
        var panelHeight = Mathf.Min(virtualHeight - 24f, 840f);
        var panelRect = new Rect((virtualWidth - panelWidth) * 0.5f, 12f, panelWidth, panelHeight);

        var prevMatrix = GUI.matrix;
        GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
        try
        {
            GUILayout.BeginArea(panelRect, boxStyle);
            DrawHeader();
            DrawTabBar();

            scrollPos = GUILayout.BeginScrollView(scrollPos, GUILayout.ExpandHeight(true));
            switch (activeTab)
            {
                case 0: DrawAllocationTab(); break;
                case 1: DrawClicksTab(); break;
                case 2: DrawServerTab(); break;
            }
            GUILayout.EndScrollView();

            if (!string.IsNullOrEmpty(copiedNote) && Time.unscaledTime < copiedNoteUntil)
            {
                GUILayout.Label(copiedNote, monoStyle);
            }

            GUILayout.EndArea();
        }
        finally
        {
            GUI.matrix = prevMatrix;
        }
    }

    private void DrawHeader()
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label($"mGAds Demo Inspector  |  {BitzDemoAccount.ActiveDisplayName}  ({BitzAds.ActiveEnvironmentLabel})", headerStyle);
        if (GUILayout.Button("Close", buttonStyle, GUILayout.Width(96), GUILayout.Height(40)))
        {
            BitzDebugOverlay.SetVisible(false);
        }
        GUILayout.EndHorizontal();
        GUILayout.Space(4);
    }

    private void DrawTabBar()
    {
        GUILayout.BeginHorizontal();
        for (var i = 0; i < TabTitles.Length; i++)
        {
            var style = activeTab == i ? activeTabStyle : buttonStyle;
            if (GUILayout.Button(TabTitles[i], style, GUILayout.Height(42)))
            {
                activeTab = i;
                scrollPos = Vector2.zero;
            }
        }
        GUILayout.EndHorizontal();
        GUILayout.Space(4);
        GUILayout.Label(
            $"Slot Health  |  Banner: {BitzDemoTelemetryStore.GetFormatHealth("BANNER")}   |   Interstitial: {BitzDemoTelemetryStore.GetFormatHealth("INTERSTITIAL")}   |   Rewarded: {BitzDemoTelemetryStore.GetFormatHealth("REWARDED")}",
            monoStyle);
        GUILayout.Space(6);
    }

    private void DrawAllocationTab()
    {
        // Active Account & Quick Switcher
        GUILayout.BeginVertical(cardStyle);
        GUILayout.Label("Player Identity (Sent as AdRequest.UserId)", subHeaderStyle);
        GUILayout.Label($"Account: {BitzDemoAccount.ActiveDisplayName}   |   UserId: {BitzDemoAccount.ActiveAdUserId}", monoStyle);
        GUILayout.Label($"App Bundle: {Application.identifier}   |   OS: {SystemInfo.operatingSystemFamily}", labelStyle);

        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Minh_Rhythm", buttonStyle, GUILayout.Height(40))) BitzDemoAccount.SwitchAccount(BitzDemoAccount.AccountMinh);
        if (GUILayout.Button("Lan_Casual", buttonStyle, GUILayout.Height(40))) BitzDemoAccount.SwitchAccount(BitzDemoAccount.AccountLan);
        if (GUILayout.Button("New Guest +1", buttonStyle, GUILayout.Height(40))) BitzDemoAccount.SwitchToNewGuest();
        if (GUILayout.Button("This Device", buttonStyle, GUILayout.Height(40))) BitzDemoAccount.SwitchAccount(BitzDemoAccount.AccountDevice);
        GUILayout.EndHorizontal();

        GUILayout.BeginHorizontal();
        customAccountInput = GUILayout.TextField(customAccountInput ?? "", 24, textFieldStyle, GUILayout.Height(38));
        if (GUILayout.Button("Use Name", buttonStyle, GUILayout.Width(130), GUILayout.Height(38)) && !string.IsNullOrWhiteSpace(customAccountInput))
        {
            BitzDemoAccount.SwitchAccount(customAccountInput);
            customAccountInput = "";
        }
        GUILayout.EndHorizontal();
        GUILayout.EndVertical();

        GUILayout.Space(8);

        // Banner refresh actions
        GUILayout.BeginHorizontal();
        GUI.enabled = BitzAds.HasBannerAdUnit && BitzAds.IsReady && BitzAds.IsGameServerOnline;
        if (GUILayout.Button("Refresh Banner Now (Step Fatigue)", buttonStyle, GUILayout.Height(44)))
            BitzAds.RefreshBannerNow();
        GUI.enabled = true;
        var nextRefresh = BitzAds.BannerNextRefreshSecondsRemaining;
        var countdown = nextRefresh >= 0f ? $"Next auto: {nextRefresh:0.0}s" : "Idle";
        GUILayout.Label(countdown, monoStyle, GUILayout.Width(155));
        GUILayout.EndHorizontal();

        GUILayout.Space(8);

        // Detailed NO_FILL / Error Diagnostic Card
        var lastIssue = BitzDemoTelemetryStore.LastIssue;
        if (lastIssue != null)
        {
            GUILayout.BeginVertical(errorBoxStyle);
            var httpTag = lastIssue.HttpStatus > 0 ? $" · HTTP {lastIssue.HttpStatus}" : "";
            var srvTag = !string.IsNullOrEmpty(lastIssue.ServerErrorCode) ? $" · {lastIssue.ServerErrorCode}" : "";
            GUILayout.Label($"[{lastIssue.Format} / {lastIssue.StageLabel}] {lastIssue.Headline} ({lastIssue.CodeLabel}{httpTag}{srvTag})", subHeaderStyle);
            GUILayout.Label($"Cause: {lastIssue.LikelyCause}  (Retryable: {(lastIssue.IsRetryable ? "Yes" : "No")})", labelStyle);
            GUILayout.Label("Fix: " + lastIssue.FixHint, labelStyle);
            if (!string.IsNullOrEmpty(lastIssue.RawServerMessage))
                GUILayout.Label("ServerMsg: " + lastIssue.RawServerMessage, monoStyle);
            GUILayout.Label($"AdUnit: {ShortOrFull(lastIssue.AdUnitId)}   |   ReqID: {(string.IsNullOrEmpty(lastIssue.RequestId) ? "(none)" : lastIssue.RequestId)}", monoStyle);
            GUILayout.BeginHorizontal();
            if (!string.IsNullOrEmpty(lastIssue.RequestId) && GUILayout.Button("Copy Req ID", buttonStyle, GUILayout.Height(36)))
                CopyToClipboard(lastIssue.RequestId, "Copied Request ID for /admin/bidding-audit.");
            if (GUILayout.Button("Copy Full Debug Report", buttonStyle, GUILayout.Height(36)))
                CopyToClipboard(lastIssue.ToStructuredLogBlock(), "Copied full structured debug report!");
            GUILayout.EndHorizontal();
            GUILayout.EndVertical();
            GUILayout.Space(8);
        }

        // Last Served Ad Decision Card (Banner, Interstitial, OR Rewarded!)
        var snap = BitzDemoTelemetryStore.LastDecision;
        GUILayout.BeginVertical(cardStyle);
        GUILayout.Label("Last Served Auction Decision (Banner / Interstitial / Rewarded)", subHeaderStyle);
        if (snap == null)
        {
            GUILayout.Label("No ad loaded yet in this session.", labelStyle);
            GUILayout.Label("Banner status: " + BitzAds.BannerDiagnosticStatus, labelStyle);
        }
        else
        {
            GUILayout.Label($"Title: {snap.Title}  [{snap.Format}]  @ {snap.TimestampLocal}", labelStyle);
            var bidText = string.IsNullOrEmpty(snap.BidModel) ? "N/A" : snap.BidModel;
            var pctrText = snap.HasPCtr
                ? $"{snap.PCtr * 100.0:0.00}%{(snap.PCtrFallback ? " (fallback)" : " (CADET v2)")}"
                : (snap.PCtrFallback ? "fallback (bid-only)" : "N/A");
            var fatigueText = snap.HasFatigue ? $"x{snap.FatigueDiscount:0.000}" : "N/A";
            var pacingText = snap.HasPacing ? $"x{snap.PacingMultiplier:0.00}" : "N/A";

            GUILayout.Label($"Bid Model: {bidText}   |   Native eCPM: {snap.NativeBidEcpm:0.##} VND", monoStyle);
            GUILayout.Label($"pCTR: {pctrText}   |   Fatigue 24h: {fatigueText}   |   Pacing: {pacingText}", monoStyle);
            GUILayout.Label($"Campaign ID: {ShortOrFull(snap.CampaignId)}   |   Creative ID: {ShortOrFull(snap.CreativeId)}", monoStyle);

            GUILayout.BeginHorizontal();
            GUILayout.Label($"Request ID: {snap.RequestId}", monoStyle);
            GUI.enabled = !string.IsNullOrEmpty(snap.RequestId);
            if (GUILayout.Button("Copy Request ID", buttonStyle, GUILayout.Width(175), GUILayout.Height(40)))
                CopyToClipboard(snap.RequestId, "Copied Request ID for /admin/bidding-audit!");
            GUI.enabled = true;
            GUILayout.EndHorizontal();

            if (snap.Reasons != null && snap.Reasons.Length > 0)
            {
                GUILayout.Space(4);
                GUILayout.Label("Auction Explainability Reasons:", subHeaderStyle);
                for (var i = 0; i < snap.Reasons.Length; i++)
                {
                    GUILayout.Label("  • " + snap.Reasons[i], labelStyle);
                }
            }
        }
        GUILayout.EndVertical();
    }

    private void DrawClicksTab()
    {
        // Counters bar
        GUILayout.BeginVertical(cardStyle);
        GUILayout.BeginHorizontal();
        GUILayout.Label(
            $"Loaded: {BitzDemoTelemetryStore.TotalAdsLoaded}   |   Clicks: {BitzDemoTelemetryStore.TotalClicks}   |   No-Fill: {BitzDemoTelemetryStore.TotalNoFills}   |   Rewards: {BitzDemoTelemetryStore.TotalRewardsEarned}",
            monoStyle);
        if (GUILayout.Button("Clear", buttonStyle, GUILayout.Width(86), GUILayout.Height(36)))
            BitzDemoTelemetryStore.Clear();
        GUILayout.EndHorizontal();
        GUILayout.Label("SDK: " + BitzAds.DiagnosticStatus, labelStyle);
        GUILayout.EndVertical();

        GUILayout.Space(8);

        // Quick ad triggers
        GUILayout.BeginHorizontal();
        GUI.enabled = BitzAds.HasBannerAdUnit;
        if (GUILayout.Button("Show Banner", buttonStyle, GUILayout.Height(42))) BitzAds.ShowBanner();
        if (GUILayout.Button("Hide Banner", buttonStyle, GUILayout.Height(42))) BitzAds.HideBanner();
        GUI.enabled = BitzAds.AdvertisingAllowed && !BitzAds.IsShowing;
        if (GUILayout.Button("Load Interstitial", buttonStyle, GUILayout.Height(42))) BitzAds.PreloadInterstitial();
        GUI.enabled = BitzAds.HasInterstitial && !BitzAds.IsShowing;
        if (GUILayout.Button("Show Interstitial", buttonStyle, GUILayout.Height(42))) BitzAds.ShowInterstitialThen(null);
        GUILayout.EndHorizontal();

        GUI.enabled = BitzAds.AdvertisingAllowed && BitzAds.IsReady && !BitzAds.IsShowing;
        if (GUILayout.Button("Test Rewarded Ad (No Revive)", buttonStyle, GUILayout.Height(42)))
            BitzAds.ShowSandboxRewardedTest(result => Debug.Log("[BitzAds] Sandbox rewarded test ended: " + result));
        GUI.enabled = true;

        GUILayout.Space(8);

        // Chronological Event Feed
        GUILayout.Label("Live Event & Click Billing Feed (Newest First)", subHeaderStyle);
        var feed = BitzDemoTelemetryStore.Events;
        if (feed.Count == 0)
        {
            GUILayout.Label("No ad events recorded yet. Load or tap an ad to inspect.", labelStyle);
            return;
        }

        for (var i = 0; i < feed.Count; i++)
        {
            var ev = feed[i];
            GUILayout.BeginVertical(cardStyle);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"[{ev.TimestampLocal}] [{ev.Format}]  {ev.Badge}", subHeaderStyle);
            if (!string.IsNullOrEmpty(ev.RequestId))
            {
                if (GUILayout.Button("Copy ReqID", buttonStyle, GUILayout.Width(120), GUILayout.Height(32)))
                    CopyToClipboard(ev.RequestId, "Copied Request ID: " + ShortOrFull(ev.RequestId));
            }
            GUILayout.EndHorizontal();
            GUILayout.Label(ev.Summary, labelStyle);
            if (!string.IsNullOrEmpty(ev.RequestId))
                GUILayout.Label("req=" + ev.RequestId, monoStyle);
            GUILayout.EndVertical();
            GUILayout.Space(4);
        }
    }

    private void DrawServerTab()
    {
        if (!string.IsNullOrEmpty(hostedServerUrl))
        {
            if (hostedGateway == null) hostedGateway = BitzMagicRewardGateway.CreateIfConfigured();
            if (!hostedInitialFetched && hostedGateway != null && !serverBusy)
            {
                hostedInitialFetched = true;
                RefreshHostedLivesAsync();
            }

            GUILayout.BeginVertical(cardStyle);
            var health = BitzAds.IsGameServerOnline ? "Online" : "Offline";
            var livesLabel = hostedLives.HasValue ? hostedLives.Value.ToString() : "?";
            GUILayout.Label($"Bitz-Server Hosted ({health})   |   Lives: {livesLabel}", subHeaderStyle);
            GUILayout.Label($"URL: {hostedServerUrl}", monoStyle);
            GUILayout.Label($"Account: {BitzDemoAccount.ActiveDisplayName}   |   Player ID: {ShortOrFull(BitzDemoAccount.ActivePlayerId)}", monoStyle);

            GUILayout.Space(4);
            GUI.enabled = !serverBusy && hostedGateway != null;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Refresh Lives", buttonStyle, GUILayout.Height(42))) RefreshHostedLivesAsync();
            if (GUILayout.Button("Spend 1 Life", buttonStyle, GUILayout.Height(42))) SpendHostedLifeAsync();
            GUILayout.EndHorizontal();

            if (GUILayout.Button("Drain Lives -> 0 (Prep Revive Demo)", activeTabStyle, GUILayout.Height(46)))
                DrainHostedLivesAsync();

            if (GUILayout.Button("Clear Local Pending Revive State", buttonStyle, GUILayout.Height(40)))
            {
                BitzRewardedReviveProvider.ClearLocalPendingState(BitzDemoAccount.ActivePlayerId);
                hostedMessage = "Cleared local pending revive keys for " + BitzDemoAccount.ActiveDisplayName + ".";
            }
            GUI.enabled = true;

            GUILayout.Label(hostedMessage, labelStyle);
            GUILayout.EndVertical();
        }
        else
        {
            GUILayout.BeginVertical(cardStyle);
            GUILayout.Label("Hosted Bitz-Server not configured (using local dev panel).", labelStyle);
            GUILayout.EndVertical();
        }

        GUILayout.Space(8);

        // Gameplay Revive Demo Trigger
        GUILayout.BeginVertical(cardStyle);
        GUILayout.Label("Gameplay Revive Shortcut (Use Inside a Song)", subHeaderStyle);
        var activeHealth = BitzHealth.ActiveInstance;
        GUI.enabled = activeHealth != null && !activeHealth.IsDead;
        if (GUILayout.Button("Trigger OUT OF HP Now (Test Real S2S Revive)", buttonStyle, GUILayout.Height(46)))
        {
            BitzDebugOverlay.SetVisible(false);
            activeHealth.TriggerDemoDeath();
        }
        GUI.enabled = true;
        if (activeHealth == null)
            GUILayout.Label("Start any song in BitzPlayer to enable Trigger OUT OF HP.", labelStyle);
        GUILayout.EndVertical();

        GUILayout.Space(8);

        // PoP Anti-Cheat Tests
        GUILayout.BeginVertical(cardStyle);
        GUILayout.Label("Proof-of-Playback (PoP) Anti-Cheat Tests", subHeaderStyle);

        var activePlayer = FindActiveAdVideoPlayer();
        var hasVideoPlayer = activePlayer != null;
        if (hasVideoPlayer)
        {
            var lenText = activePlayer.length > 0 ? $"{activePlayer.length:0.1}s" : "?";
            var stateLabel = activePlayer.isPlaying ? "PLAYING" : activePlayer.isPrepared ? "PREPARED" : "PREPARING";
            GUILayout.Label(
                $"VideoPlayer [{stateLabel}]  {activePlayer.time:0.1}s / {lenText}  |  speed={activePlayer.playbackSpeed:0.0}x  |  canSpeed={activePlayer.canSetPlaybackSpeed}  canSeek={activePlayer.canSetTime}",
                monoStyle);
        }
        else if (BitzAds.IsLoadingRewarded)
        {
            GUILayout.Label("Downloading Rewarded PoP video chunks & preparing VideoPlayer...", monoStyle);
        }
        else if (BitzAds.IsShowing)
        {
            GUILayout.Label("Static fullscreen ad showing (no VideoPlayer). PoP only runs on Rewarded video.", labelStyle);
        }
        else
        {
            GUILayout.Label("No Rewarded video active. Use a launcher below to test real backend PoP verification.", labelStyle);
        }

        GUILayout.Space(4);
        var canLaunchRewarded = BitzAds.AdvertisingAllowed && BitzAds.IsReady && BitzAds.IsGameServerOnline && !BitzAds.IsShowing && !BitzAds.IsLoadingRewarded;
        GUI.enabled = canLaunchRewarded;
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Launch Rewarded (Normal)", buttonStyle, GUILayout.Height(42)))
            LaunchRewardedForPopTest(autoSabotage5x: false);
        if (GUILayout.Button("Launch Rewarded + Auto 5x Speed", activeTabStyle, GUILayout.Height(42)))
            LaunchRewardedForPopTest(autoSabotage5x: true);
        GUILayout.EndHorizontal();

        GUILayout.Space(4);
        GUI.enabled = hasVideoPlayer;
        GUILayout.BeginHorizontal();
        var speedBtnLabel = popSabotageMode == PopSabotageMode.ActiveSpeed5x ? "Speed 5x ACTIVE (Re-apply)" : "Sabotage: Speed 5x";
        if (GUILayout.Button(speedBtnLabel, popSabotageMode == PopSabotageMode.ActiveSpeed5x ? activeTabStyle : buttonStyle, GUILayout.Height(42)))
            TriggerSpeedUp();
        if (GUILayout.Button("Sabotage: Seek End", buttonStyle, GUILayout.Height(42)))
            TriggerSeekToEnd();
        GUILayout.EndHorizontal();

        GUI.enabled = hasVideoPlayer || BitzAds.IsShowing;
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Sabotage: Destroy View", buttonStyle, GUILayout.Height(42))) TriggerDestroyOverlay();
        if (GUILayout.Button("Sabotage: Disable View", buttonStyle, GUILayout.Height(42))) TriggerDisableOverlay();
        GUILayout.EndHorizontal();
        GUI.enabled = true;

        if (!string.IsNullOrEmpty(lastChaosNote))
        {
            GUILayout.Space(4);
            GUILayout.Label(lastChaosNote, labelStyle);
        }

        var popOutcome = BitzDemoTelemetryStore.LastPopOutcome;
        if (popOutcome != null)
        {
            GUILayout.Space(6);
            GUILayout.BeginVertical(popOutcome.Verified ? passBoxStyle : errorBoxStyle);
            var httpPart = popOutcome.HttpStatus > 0 ? $" (HTTP {popOutcome.HttpStatus})" : "";
            GUILayout.Label($"[{popOutcome.TimestampLocal}] {popOutcome.Badge}{httpPart}", subHeaderStyle);
            GUILayout.Label(popOutcome.Summary, labelStyle);
            if (!string.IsNullOrEmpty(popOutcome.ServerMessage))
                GUILayout.Label("Server: " + popOutcome.ServerMessage, monoStyle);
            if (!string.IsNullOrEmpty(popOutcome.RequestId))
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("ReqID: " + popOutcome.RequestId, monoStyle);
                if (GUILayout.Button("Copy Req ID", buttonStyle, GUILayout.Width(130), GUILayout.Height(34)))
                    CopyToClipboard(popOutcome.RequestId, "Copied PoP Request ID!");
                GUILayout.EndHorizontal();
            }
            GUILayout.EndVertical();
        }
        GUILayout.EndVertical();
    }

    private async void RefreshHostedLivesAsync()
    {
        if (serverBusy || hostedGateway == null) return;
        serverBusy = true;
        hostedMessage = "Querying GetLivesAsync via gRPC...";
        try
        {
            var reply = await hostedGateway.GetLivesAsync();
            if (this == null) return;
            if (reply?.Code == "Ok" && reply.Lives.HasValue)
            {
                hostedLives = reply.Lives.Value;
                hostedMessage = $"GetLivesAsync OK -> Lives: {reply.Lives.Value}";
            }
            else
            {
                hostedMessage = $"GetLivesAsync -> {reply?.Code ?? "null"}: {reply?.Message ?? hostedGateway.LastConnectionError}";
            }
        }
        catch (Exception e)
        {
            if (this != null) hostedMessage = "GetLivesAsync error: " + e.Message;
        }
        finally { serverBusy = false; }
    }

    private async void SpendHostedLifeAsync()
    {
        if (serverBusy || hostedGateway == null) return;
        serverBusy = true;
        hostedMessage = "Calling StartAsync (spend 1 life)...";
        try
        {
            var reply = await hostedGateway.SpendLifeAsync(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
            if (this == null) return;
            if (reply?.Lives.HasValue == true) hostedLives = reply.Lives.Value;
            hostedMessage = $"StartAsync -> {reply?.Code ?? "null"} (Lives: {reply?.Lives?.ToString() ?? "?"})";
        }
        catch (Exception e)
        {
            if (this != null) hostedMessage = "StartAsync error: " + e.Message;
        }
        finally { serverBusy = false; }
    }

    private async void DrainHostedLivesAsync()
    {
        if (serverBusy || hostedGateway == null) return;
        serverBusy = true;
        hostedMessage = "Draining server lives down to 0...";
        try
        {
            var reply = await hostedGateway.DrainLivesToZeroAsync();
            if (this == null) return;
            if (reply?.Lives.HasValue == true) hostedLives = reply.Lives.Value;
            BitzRewardedReviveProvider.ClearLocalPendingState(BitzDemoAccount.ActivePlayerId);
            hostedMessage = $"Ready for Rewarded Revive -> Lives: {hostedLives?.ToString() ?? "?"} ({reply?.Code})";
        }
        catch (Exception e)
        {
            if (this != null) hostedMessage = "DrainLives error: " + e.Message;
        }
        finally { serverBusy = false; }
    }

    private void LaunchRewardedForPopTest(bool autoSabotage5x)
    {
        if (autoSabotage5x)
        {
            popSabotageMode = PopSabotageMode.ArmedSpeed5x;
            popSabotageArmedUntil = Time.unscaledTime + ArmedSabotageTimeoutSeconds;
            sabotagePlayer = null;
            sabotageUsingTimeHop = false;
            lastChaosNote = "Loading Rewarded video — will engage 5x speed right after PoP /start begins playback...";
            BitzDemoTelemetryStore.RecordServerOrReward("POP", "AUTO 5X ARMED", lastChaosNote);
        }
        else
        {
            popSabotageMode = PopSabotageMode.None;
            sabotagePlayer = null;
            sabotageUsingTimeHop = false;
            lastChaosNote = "Loading Rewarded video for normal PoP verification (watch to end or press F1 mid-video to sabotage).";
        }

        BitzAds.ShowSandboxRewardedTest(result =>
        {
            if (this == null) return;
            popSabotageMode = PopSabotageMode.None;
            sabotagePlayer = null;
            var outcome = BitzDemoTelemetryStore.LastPopOutcome;
            if (result == BitzAds.RewardedDisplayResult.VerificationPending)
            {
                lastChaosNote = "PoP test finished — backend ACCEPTED playback and issued a signed reward receipt.";
            }
            else if (result == BitzAds.RewardedDisplayResult.Closed)
            {
                lastChaosNote = "Rewarded ad closed early by user (no reward granted).";
            }
            else if (outcome != null && !outcome.Verified)
            {
                lastChaosNote = $"PoP test finished ({result}) — {outcome.Badge} (HTTP {outcome.HttpStatus}): {outcome.ServerMessage}";
            }
            else
            {
                lastChaosNote = $"Rewarded test ended: {result}.";
            }
            Debug.Log("[PoP Test] " + lastChaosNote);
        });
    }

    private void TriggerSpeedUp()
    {
        var player = FindActiveAdVideoPlayer();
        if (player == null)
        {
            lastChaosNote = BitzAds.IsShowing
                ? "Active fullscreen ad has no VideoPlayer (static image Interstitial). Launch a Rewarded video to test PoP."
                : "No active Rewarded VideoPlayer found. Click 'Launch Rewarded + Auto 5x Speed' above.";
            return;
        }
        EngageSpeed5xOnPlayer(player, autoTriggered: false);
    }

    private void EngageSpeed5xOnPlayer(VideoPlayer player, bool autoTriggered)
    {
        sabotagePlayer = player;
        popSabotageMode = PopSabotageMode.ActiveSpeed5x;
        sabotageUsingTimeHop = false;
        lastSabotageCheckRealTime = Time.unscaledTime;
        lastSabotageCheckVideoTime = player.time;

        var nativeSupported = player.canSetPlaybackSpeed;
        if (nativeSupported)
        {
            player.playbackSpeed = SabotageSpeedMultiplier;
        }
        else if (player.canSetTime)
        {
            sabotageUsingTimeHop = true;
            var maxTarget = player.length > 0.25 ? player.length - 0.15 : player.time + 2.5;
            var hopped = Math.Min(player.time + 2.2, maxTarget);
            player.time = hopped;
            lastSabotageCheckVideoTime = hopped;
        }

        var prefix = autoTriggered ? "Auto-engaged" : "Engaged";
        var method = nativeSupported
            ? $"playbackSpeed={SabotageSpeedMultiplier:0}x (with time-hop fallback if decoder clamps)"
            : player.canSetTime
                ? "time-hop 5x fallback (decoder canSetPlaybackSpeed=false)"
                : "decoder reports canSetPlaybackSpeed=false & canSetTime=false";
        lastChaosNote = $"{prefix} 5x speed: {method}. Expect backend HTTP 409 EARLY_ANSWER.";
        BitzDemoTelemetryStore.RecordServerOrReward("POP", "SABOTAGE 5X", lastChaosNote);
        Debug.LogWarning("[PoP Chaos] " + lastChaosNote);
    }

    private void TriggerSeekToEnd()
    {
        var player = FindActiveAdVideoPlayer();
        if (player == null)
        {
            lastChaosNote = BitzAds.IsShowing
                ? "Active fullscreen ad has no VideoPlayer (static image Interstitial). Launch a Rewarded video to test PoP."
                : "No active Rewarded VideoPlayer found.";
            return;
        }
        if (!player.canSetTime)
        {
            lastChaosNote = "VideoPlayer.canSetTime is false on this platform/stream; try Speed 5x or Destroy View.";
            return;
        }
        var target = player.length > 0.2 ? player.length - 0.15 : 15.0;
        player.time = target;
        lastChaosNote = $"Jumped VideoPlayer.time -> {target:0.1}s (expect backend HTTP 409 EARLY_ANSWER).";
        BitzDemoTelemetryStore.RecordServerOrReward("POP", "SABOTAGE SEEK", lastChaosNote);
        Debug.LogWarning("[PoP Chaos] " + lastChaosNote);
    }

    private void TriggerDestroyOverlay()
    {
        var overlay = FindActiveAdOverlayObject();
        if (overlay == null) { lastChaosNote = "No active ad overlay found."; return; }
        popSabotageMode = PopSabotageMode.None;
        sabotagePlayer = null;
        Destroy(overlay);
        lastChaosNote = "Destroyed active mGAdsFullScreenVideo (clean abort, no reward).";
        BitzDemoTelemetryStore.RecordServerOrReward("POP", "SABOTAGE DESTROY", lastChaosNote);
        Debug.LogWarning("[PoP Chaos] " + lastChaosNote);
    }

    private void TriggerDisableOverlay()
    {
        var overlay = FindActiveAdOverlayObject();
        if (overlay == null) { lastChaosNote = "No active ad overlay found."; return; }
        popSabotageMode = PopSabotageMode.None;
        sabotagePlayer = null;
        overlay.SetActive(false);
        lastChaosNote = "Deactivated active mGAdsFullScreenVideo (clean abort, no reward).";
        BitzDemoTelemetryStore.RecordServerOrReward("POP", "SABOTAGE DISABLE", lastChaosNote);
        Debug.LogWarning("[PoP Chaos] " + lastChaosNote);
    }

    // Never rely on GameObject.Find("mGAdsFullScreenVideo"): a preloaded static interstitial shares
    // that exact name with no VideoPlayer and would shadow an active Rewarded video.
    private static VideoPlayer FindActiveAdVideoPlayer()
    {
        var players = FindObjectsByType<VideoPlayer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
        VideoPlayer prepared = null;
        VideoPlayer fallback = null;
        for (var i = 0; i < players.Length; i++)
        {
            var p = players[i];
            if (p == null || !string.Equals(p.gameObject.name, "mGAdsFullScreenVideo", StringComparison.Ordinal))
                continue;
            if (p.isPlaying) return p;
            if (p.isPrepared && prepared == null) prepared = p;
            else if (fallback == null) fallback = p;
        }
        return prepared ?? fallback;
    }

    private static GameObject FindActiveAdOverlayObject()
    {
        var player = FindActiveAdVideoPlayer();
        if (player != null) return player.gameObject;
        return GameObject.Find("mGAdsFullScreenVideo");
    }

    private void CopyToClipboard(string value, string feedback)
    {
        if (string.IsNullOrEmpty(value)) return;
        GUIUtility.systemCopyBuffer = value;
        copiedNote = feedback;
        copiedNoteUntil = Time.unscaledTime + 3.5f;
    }

    private static string ShortOrFull(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "none";
        var trimmed = value.Trim();
        return trimmed.Length <= 12 ? trimmed : trimmed.Substring(0, 12) + "...";
    }

    private void EnsureStyles()
    {
        if (stylesReady) return;
        stylesReady = true;

        darkBgTex = MakeSolidTex(new Color(0.07f, 0.08f, 0.12f, 0.95f));
        cardBgTex = MakeSolidTex(new Color(0.13f, 0.15f, 0.22f, 0.96f));
        tabActiveTex = MakeSolidTex(new Color(0.20f, 0.48f, 0.85f, 1f));
        errorBgTex = MakeSolidTex(new Color(0.36f, 0.11f, 0.14f, 0.95f));
        passBgTex = MakeSolidTex(new Color(0.10f, 0.30f, 0.19f, 0.95f));

        boxStyle = new GUIStyle(GUI.skin.box)
        {
            padding = new RectOffset(14, 14, 12, 12)
        };
        boxStyle.normal.background = darkBgTex;

        cardStyle = new GUIStyle(GUI.skin.box)
        {
            padding = new RectOffset(12, 12, 10, 10),
            margin = new RectOffset(0, 0, 2, 2)
        };
        cardStyle.normal.background = cardBgTex;

        errorBoxStyle = new GUIStyle(cardStyle);
        errorBoxStyle.normal.background = errorBgTex;

        passBoxStyle = new GUIStyle(cardStyle);
        passBoxStyle.normal.background = passBgTex;

        headerStyle = new GUIStyle(GUI.skin.label)
        {
            fontSize = 21,
            fontStyle = FontStyle.Bold,
            wordWrap = true
        };
        headerStyle.normal.textColor = Color.white;

        subHeaderStyle = new GUIStyle(GUI.skin.label)
        {
            fontSize = 18,
            fontStyle = FontStyle.Bold,
            wordWrap = true
        };
        subHeaderStyle.normal.textColor = new Color(0.75f, 0.88f, 1f);

        labelStyle = new GUIStyle(GUI.skin.label)
        {
            fontSize = 16,
            wordWrap = true
        };
        labelStyle.normal.textColor = new Color(0.92f, 0.94f, 0.98f);

        monoStyle = new GUIStyle(GUI.skin.label)
        {
            fontSize = 15,
            wordWrap = true
        };
        monoStyle.normal.textColor = new Color(0.65f, 0.95f, 0.78f);

        buttonStyle = new GUIStyle(GUI.skin.button)
        {
            fontSize = 16,
            fontStyle = FontStyle.Bold,
            wordWrap = true
        };

        activeTabStyle = new GUIStyle(buttonStyle);
        activeTabStyle.normal.background = tabActiveTex;
        activeTabStyle.hover.background = tabActiveTex;
        activeTabStyle.normal.textColor = Color.white;

        textFieldStyle = new GUIStyle(GUI.skin.textField)
        {
            fontSize = 16,
            alignment = TextAnchor.MiddleLeft
        };
    }

    private static Texture2D MakeSolidTex(Color color)
    {
        var tex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        tex.SetPixel(0, 0, color);
        tex.Apply();
        return tex;
    }
}
