using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Yorokobi.mGAds.Api;

// Bitz-specific ad adapter: scene banner rules, direct public SDK requests with active player UserId,
// all-format click & telemetry hooks, game-server online gate, and revive UI bindings.
public sealed class BitzAds : MonoBehaviour
{
    public enum RewardedDisplayResult { Unavailable, Closed, VerificationPending }

    public enum AdFailureReason
    {
        None,
        AdvertisingNotAllowed,
        SdkNotReady,
        NotConfigured,
        Busy,
        NoFill,
        FormatMismatch,
        NetworkError,
        VerificationRejected,
        PlaybackAborted,
        LoadFailed
    }

    [Serializable]
    private sealed class RewardServerConfigStub
    {
        public string serverUrl;
        public string httpUrl;
    }

    private static BitzAds instance;
    private const string MainMenuSceneName = "MainMenu";
    private const float BannerRefreshSeconds = 15f;
    private const float BannerInitialRetrySeconds = 3f;
    private const float BannerReferenceWidth = 2560f;
    private const float BannerReferenceHeight = 1440f;
    private const float BannerMinHeightPercentOf2K = 0.15f;
    private const float BannerMaxHeightPercentOf2K = 0.24f;
    private const float BannerPreferredWidthPercent = 0.40f;
    private const float BannerMaxWidthPercentOfScreen = 0.60f;
    private const float BannerBottomMarginPercentOf2K = 0.018f;
    private const float DefaultBannerAspect = 320f / 50f;
    private const float HostedHealthProbeIntervalSeconds = 15f;
    private const float HostedHealthOfflineRetrySeconds = 2f;
    private const float BannerInFlightTimeoutSeconds = 10f;

    private bool initializing;
    private bool preloadWhenReady;
    private bool bannerRequested;
    private bool bannerRefreshInFlight;
    private float bannerRefreshStartedAt;
    private bool bannerLoaded;
    private bool gameServerOnline;
    private string hostedHealthUrl;
    private Coroutine hostedHealthRoutine;
    private Coroutine bannerRefreshRoutine;

    private BannerAdView activeBanner;
    private AdResponse currentBannerAd;
    private float nextBannerRefreshTime;
    private int lastScreenWidth;
    private int lastScreenHeight;

    private InterstitialAd readyInterstitial;
    private InterstitialAd activeInterstitial;
    private Action activeInterstitialContinue;
    private bool interstitialLoading;
    private int interstitialGeneration;

    private RewardedAd activeRewarded;
    private Action activeRewardedCancel;
    private bool rewardedLoading;
    private int rewardedGeneration;

    private bool isShowingFullScreenAd;

    private BitzLocalServerClient subscribedLocalClient;
    private string currentSceneName;
    private string diagnosticStatus = "Waiting for game server connection.";
    private string bannerDiagnosticStatus = "Waiting for game server connection.";
    private AdFailureReason lastRewardedFailure = AdFailureReason.None;
    private LoadAdError lastRewardedError;
    private BitzAdDiagnosticsFormatter.FormattedAdIssue lastRewardedIssue;

    public static bool IsShowing => (instance != null && instance.isShowingFullScreenAd) || MGAdsSdk.IsShowingFullScreenAd;
    public static bool IsLoadingRewarded => (instance != null && instance.rewardedLoading) || MGAdsSdk.IsLoadingRewarded;
    public static bool IsReady => MGAdsSdk.IsInitialized;
    public static bool IsInitializing => instance != null && instance.initializing;
    public static bool IsGameServerOnline => instance != null && instance.gameServerOnline;
    public static bool HasInterstitial => IsGameServerOnline && instance != null && instance.readyInterstitial != null && instance.readyInterstitial.CanShowAd();
    public static bool HasBannerLoaded => IsGameServerOnline && instance != null && instance.bannerLoaded;
    public static bool HasBannerAdUnit => !string.IsNullOrWhiteSpace(MGAdsSdk.LoadedSettings?.BannerAdUnitId);
    public static bool HasInterstitialAdUnit => !string.IsNullOrWhiteSpace(MGAdsSdk.LoadedSettings?.InterstitialAdUnitId);
    public static bool HasRewardedAdUnit => !string.IsNullOrWhiteSpace(MGAdsSdk.LoadedSettings?.RewardedAdUnitId);
    public static string DiagnosticStatus => instance == null ? "Advertising service is unavailable." : instance.diagnosticStatus;
    public static string BannerDiagnosticStatus => instance == null ? "Advertising service is unavailable." : instance.bannerDiagnosticStatus;
    public static float BannerRefreshIntervalSeconds => BannerRefreshSeconds;
    public static float BannerNextRefreshSecondsRemaining =>
        instance == null || instance.activeBanner == null || instance.nextBannerRefreshTime <= 0f
            ? -1f
            : Mathf.Max(0f, instance.nextBannerRefreshTime - Time.unscaledTime);
    public static string ActiveEnvironmentLabel => MGAdsSdk.ActiveEnvironmentLabel;
    public static AdFailureReason LastRewardedFailure => instance == null ? AdFailureReason.NotConfigured : instance.lastRewardedFailure;
    public static bool HasAdvertisingChoice => true;
    public static bool AdvertisingAllowed => true;

    internal static string VerifiedAppId => MGAdsSdk.VerifiedAppId;
    internal static string ConfiguredRewardedAdUnitId => MGAdsSdk.LoadedSettings?.RewardedAdUnitId;

    private static AdRequest BuildAdRequest(string appIdOverride = null, string ssvUserId = null, string ssvCustomData = null)
    {
        return new AdRequest
        {
            AppId = !string.IsNullOrWhiteSpace(appIdOverride) ? appIdOverride.Trim() : MGAdsSdk.VerifiedAppId,
            UserId = BitzDemoAccount.ActiveAdUserId,
            RewardVerificationUserId = ssvUserId,
            RewardVerificationCustomData = ssvCustomData
        };
    }

    public static AdFailureReason CheckRewardedAvailability()
    {
        if (instance == null) return AdFailureReason.NotConfigured;
        if (!AdvertisingAllowed) return AdFailureReason.AdvertisingNotAllowed;
        if (IsShowing || instance.rewardedLoading) return AdFailureReason.Busy;
        if (!MGAdsSdk.IsInitialized)
        {
            if (!instance.initializing)
            {
                instance.Initialize();
                if (!instance.initializing && !string.IsNullOrEmpty(MGAdsSdk.LastConfigError))
                    return AdFailureReason.NotConfigured;
            }
            return AdFailureReason.SdkNotReady;
        }
        if (string.IsNullOrWhiteSpace(VerifiedAppId) || !HasRewardedAdUnit)
            return AdFailureReason.NotConfigured;
        return AdFailureReason.None;
    }

    public static string DescribeFailure(AdFailureReason reason)
    {
        switch (reason)
        {
            case AdFailureReason.AdvertisingNotAllowed:
                return "Ads are disabled.";
            case AdFailureReason.SdkNotReady:
                if (instance != null && !instance.initializing && !string.IsNullOrEmpty(MGAdsSdk.LastConfigError))
                    return MGAdsSdk.LastConfigError;
                return "Ads are still initializing. Please try again in a moment.";
            case AdFailureReason.NotConfigured:
                return !string.IsNullOrEmpty(MGAdsSdk.LastConfigError)
                    ? MGAdsSdk.LastConfigError
                    : "Ads are not configured in MGAdsConfig.json.";
            case AdFailureReason.Busy:
                return "An ad is already loading or showing.";
            default:
                if (instance?.lastRewardedIssue != null)
                    return instance.lastRewardedIssue.ToPrettyDialogMessage();
                return instance?.lastRewardedError != null
                    ? instance.lastRewardedError.DescribeForUser()
                    : "Revive is unavailable. Please try again later.";
        }
    }

    // Ads are always enabled in Bitz (no opt-out); retained for compatibility.
    public static void SetAdvertisingAllowed(bool allowed)
    {
        if (instance == null) return;
        if (!instance.gameServerOnline)
        {
            instance.diagnosticStatus = "Game server is offline; ads paused.";
            instance.bannerDiagnosticStatus = "Game server is offline; banner hidden.";
            return;
        }
        if (MGAdsSdk.IsInitialized)
        {
            instance.diagnosticStatus = $"Advertising initialized ({ActiveEnvironmentLabel}).";
            if (instance.IsMainMenuActive()) instance.ShowBannerInternal();
        }
        else
        {
            if (instance.IsMainMenuActive()) instance.bannerRequested = true;
            instance.Initialize();
        }
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void StartService()
    {
        var go = new GameObject("Bitz mGAds");
        DontDestroyOnLoad(go);
        instance = go.AddComponent<BitzAds>();
        instance.currentSceneName = SceneManager.GetActiveScene().name;
        SceneManager.sceneLoaded += instance.HandleSceneLoaded;
    }

    private void Start()
    {
        BitzDemoAccount.AccountChanged += HandleAccountChanged;

        hostedHealthUrl = ResolveHostedHealthUrl();
        if (!string.IsNullOrEmpty(hostedHealthUrl))
        {
            hostedHealthRoutine = StartCoroutine(MonitorHostedServerHealth());
            return;
        }

        subscribedLocalClient = BitzLocalServerClient.Shared;
        if (subscribedLocalClient != null)
        {
            subscribedLocalClient.StateChanged += HandleLocalServerStateChanged;
            HandleLocalServerStateChanged(subscribedLocalClient.State);
        }
        else
        {
            SetGameServerOnline(false);
        }
    }

    private void HandleAccountChanged(string newAccountName)
    {
        if (this == null) return;

        // Discard any preloaded interstitial belonging to the previous player account.
        interstitialGeneration++;
        interstitialLoading = false;
        if (readyInterstitial != null)
        {
            readyInterstitial.Destroy();
            readyInterstitial = null;
        }

        if (gameServerOnline && MGAdsSdk.IsInitialized && IsMainMenuActive() && HasBannerAdUnit)
        {
            bannerRefreshInFlight = false;
            RequestNextBanner("account-switch");
        }
    }

    private static string ResolveHostedHealthUrl()
    {
        var asset = Resources.Load<TextAsset>("BitzRewardServerConfig");
        if (asset == null) return null;
        try
        {
            var cfg = JsonUtility.FromJson<RewardServerConfigStub>(asset.text);
            var raw = !string.IsNullOrWhiteSpace(cfg?.httpUrl) ? cfg.httpUrl : cfg?.serverUrl;
            if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback) return null;
            return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + "/health";
        }
        catch (Exception) { return null; }
    }

    private IEnumerator MonitorHostedServerHealth()
    {
        while (this != null)
        {
            yield return ProbeHostedHealthOnce();
            // Retry quickly (every 2s) when offline/starting up; check every 15s once online.
            var delay = gameServerOnline ? HostedHealthProbeIntervalSeconds : HostedHealthOfflineRetrySeconds;
            yield return new WaitForSecondsRealtime(delay);
        }
    }

    private IEnumerator ProbeHostedHealthOnce()
    {
        using var req = UnityWebRequest.Get(hostedHealthUrl);
        req.timeout = 5;
        yield return req.SendWebRequest();
        var online = req.result == UnityWebRequest.Result.Success && req.responseCode >= 200 && req.responseCode < 300;
        SetGameServerOnline(online);
    }

    private void HandleLocalServerStateChanged(BitzLocalServerClient.ConnectionState state)
    {
        SetGameServerOnline(state == BitzLocalServerClient.ConnectionState.Connected);
    }

    private void SetGameServerOnline(bool online)
    {
        var changed = gameServerOnline != online;
        gameServerOnline = online;

        if (!online)
        {
            ResetAllAdsInternal();
            diagnosticStatus = "Game server is offline; ads paused.";
            bannerDiagnosticStatus = "Game server is offline; banner hidden.";
            return;
        }

        if (!AdvertisingAllowed) return;

        if (!MGAdsSdk.IsInitialized)
        {
            if (IsMainMenuActive()) bannerRequested = true;
            if (!initializing) Initialize();
            return;
        }

        if (!changed)
        {
            // Safety net: if we're online and initialized on MainMenu with no banner yet, kick off the 3s initial load.
            if (IsMainMenuActive() && activeBanner == null && HasBannerAdUnit) ShowBannerInternal();
            return;
        }

        diagnosticStatus = $"Advertising initialized ({ActiveEnvironmentLabel}).";
        if (IsMainMenuActive()) ShowBannerInternal();
        if (preloadWhenReady)
        {
            preloadWhenReady = false;
            PreloadInterstitial();
        }
    }

    private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        currentSceneName = scene.name;
        if (IsMainMenuActive())
        {
            if (gameServerOnline) ShowBanner();
            else DestroyBannerOverlay();
        }
        else
        {
            DestroyBannerOverlay();
        }
    }

    private void Update()
    {
        if (activeBanner != null && (Screen.width != lastScreenWidth || Screen.height != lastScreenHeight))
        {
            ApplyBannerResponsiveLayout(activeBanner, currentBannerAd, out _, out _);
        }
    }

    private bool IsMainMenuActive() =>
        string.Equals(currentSceneName, MainMenuSceneName, StringComparison.OrdinalIgnoreCase);

    private void Initialize()
    {
        if (!AdvertisingAllowed || !gameServerOnline || MGAdsSdk.IsInitialized || initializing) return;
        initializing = true;
        diagnosticStatus = "Initializing ads.";
        MGAdsSdk.InitializeFromConfig(HandleInitialized);
    }

    private void HandleInitialized(InitializationStatus status)
    {
        if (this == null) return;
        initializing = false;
        if (!gameServerOnline)
        {
            ResetAllAdsInternal();
            diagnosticStatus = "Game server is offline; ads paused.";
            bannerDiagnosticStatus = "Game server is offline; banner hidden.";
            return;
        }
        var ok = status != null && status.IsSuccess;
        if (!ok)
        {
            Debug.LogWarning(
                $"[BitzAds][ERROR] SDK Initialization failed — {status?.ErrorCode} (HTTP {status?.HttpStatus})\n" +
                $"  ConfigErr : {(string.IsNullOrEmpty(MGAdsSdk.LastConfigError) ? "(none)" : MGAdsSdk.LastConfigError)}\n" +
                $"  Env       : {ActiveEnvironmentLabel}\n" +
                $"  NextCheck : Verify sdkKey & baseUrl in Resources/MGAdsConfig.json.");
        }
        diagnosticStatus = !AdvertisingAllowed
            ? "Advertising is disabled."
            : ok
                ? $"Advertising initialized ({ActiveEnvironmentLabel})."
                : !string.IsNullOrEmpty(MGAdsSdk.LastConfigError)
                    ? MGAdsSdk.LastConfigError
                    : $"Initialization failed: {status?.ErrorCode} (HTTP {status?.HttpStatus}).";

        var shouldPreload = preloadWhenReady;
        preloadWhenReady = false;
        if (ok && shouldPreload && AdvertisingAllowed) PreloadInterstitial();

        var shouldLoadBanner = bannerRequested || IsMainMenuActive();
        bannerRequested = false;
        if (ok && shouldLoadBanner && AdvertisingAllowed && HasBannerAdUnit) ShowBannerInternal();
    }

    public static void ShowBanner()
    {
        if (instance == null || !AdvertisingAllowed) return;
        if (!instance.gameServerOnline)
        {
            instance.bannerRequested = true;
            instance.bannerDiagnosticStatus = "Game server is offline; banner hidden.";
            instance.DestroyBannerOverlay();
            return;
        }
        if (!MGAdsSdk.IsInitialized)
        {
            instance.bannerRequested = true;
            instance.Initialize();
            return;
        }
        instance.ShowBannerInternal();
    }

    public static void RefreshBannerNow()
    {
        if (instance == null || !AdvertisingAllowed || !instance.gameServerOnline || !MGAdsSdk.IsInitialized) return;
        instance.RequestNextBanner("manual");
    }

    public static void HideBanner()
    {
        if (instance == null) return;
        instance.bannerRequested = false;
        instance.bannerDiagnosticStatus = "Banner hidden.";
        instance.DestroyBannerOverlay();
    }

    private void ShowBannerInternal()
    {
        if (!AdvertisingAllowed || !gameServerOnline || !MGAdsSdk.IsInitialized) return;
        if (!HasBannerAdUnit)
        {
            bannerDiagnosticStatus = "Banner ad unit is missing.";
            return;
        }

        if (activeBanner != null)
        {
            RequestNextBanner("reload");
            return;
        }

        var adUnitId = MGAdsSdk.LoadedSettings?.BannerAdUnitId;
        if (string.IsNullOrWhiteSpace(adUnitId)) return;

        bannerRefreshInFlight = true;
        bannerRefreshStartedAt = Time.unscaledTime;
        bannerLoaded = false;
        nextBannerRefreshTime = 0f;
        bannerDiagnosticStatus = $"Loading banner for {BitzDemoAccount.ActiveDisplayName}...";

        activeBanner = BannerAdView.CreateOverlay(
            anchor: BannerAnchor.Bottom,
            heightDp: BannerReferenceHeight * BannerMinHeightPercentOf2K,
            autoRefresh: false,
            refreshIntervalSeconds: 30);

        if (activeBanner == null)
        {
            bannerRefreshInFlight = false;
            return;
        }

        activeBanner.OnAdLoaded += HandleBannerLoaded;
        activeBanner.OnAdFailedToLoad += HandleBannerFailed;
        activeBanner.OnAdClicked += HandleBannerClicked;

        ApplyBannerResponsiveLayout(activeBanner, currentBannerAd, out _, out _);
        StartBannerRefreshLoop();

        try
        {
            activeBanner.Load(adUnitId, BuildAdRequest());
        }
        catch (Exception ex)
        {
            bannerRefreshInFlight = false;
            nextBannerRefreshTime = Time.unscaledTime + BannerInitialRetrySeconds;
            bannerDiagnosticStatus = $"Banner load failed: {ex.Message}";
            Debug.LogWarning($"[BitzAds] Banner load failed: {ex.Message}");
        }
    }

    private void RequestNextBanner(string trigger)
    {
        if (!AdvertisingAllowed || !gameServerOnline || !MGAdsSdk.IsInitialized || !HasBannerAdUnit) return;
        if (activeBanner == null)
        {
            ShowBannerInternal();
            return;
        }
        if (bannerRefreshInFlight) return;

        var adUnitId = MGAdsSdk.LoadedSettings?.BannerAdUnitId;
        if (string.IsNullOrWhiteSpace(adUnitId)) return;

        bannerRefreshInFlight = true;
        bannerRefreshStartedAt = Time.unscaledTime;
        nextBannerRefreshTime = 0f;
        bannerDiagnosticStatus = $"Refreshing banner ({trigger} / {BitzDemoAccount.ActiveDisplayName})...";
        try
        {
            activeBanner.Load(adUnitId, BuildAdRequest());
        }
        catch (Exception ex)
        {
            bannerRefreshInFlight = false;
            nextBannerRefreshTime = Time.unscaledTime + BannerRefreshSeconds;
            bannerDiagnosticStatus = $"Banner refresh failed: {ex.Message}";
            Debug.LogWarning($"[BitzAds] Banner refresh failed ({trigger}): {ex.Message}");
        }
    }

    private void HandleBannerLoaded(AdResponse response)
    {
        if (this == null) return;
        bannerRefreshInFlight = false;
        bannerLoaded = true;
        currentBannerAd = response;
        nextBannerRefreshTime = Time.unscaledTime + BannerRefreshSeconds;

        BitzDemoTelemetryStore.RecordBannerLoaded(response);
        ApplyBannerResponsiveLayout(activeBanner, response, out var renderedSize, out var nativeSize);

        var title = string.IsNullOrWhiteSpace(response?.Title) ? "Banner" : response.Title.Trim();
        var creativeShort = ShortId(response?.CreativeId ?? response?.AdId);
        var campaignShort = ShortId(response?.CampaignId);
        var nativeLabel = nativeSize.x > 0f && nativeSize.y > 0f
            ? $"{Mathf.RoundToInt(nativeSize.x)}x{Mathf.RoundToInt(nativeSize.y)}"
            : "unknown";
        var renderLabel = $"{Mathf.RoundToInt(renderedSize.x)}x{Mathf.RoundToInt(renderedSize.y)}";

        bannerDiagnosticStatus = $"Showing \"{title}\" ({nativeLabel} -> {renderLabel} @ 2K, rotates every {BannerRefreshSeconds:0}s).";
        BitzAdDiagnosticsFormatter.LogStructuredSuccess(
            "BANNER",
            $"\"{title}\" {nativeLabel}->{renderLabel}@2K",
            response?.RequestId,
            response?.CampaignId,
            MGAdsSdk.LoadedSettings?.BannerAdUnitId);

        if (bannerRefreshRoutine == null && activeBanner != null)
        {
            StartBannerRefreshLoop();
        }
    }

    private void HandleBannerFailed(LoadAdError error)
    {
        if (this == null) return;
        bannerRefreshInFlight = false;
        var issue = BitzDemoTelemetryStore.RecordError(
            "BANNER",
            error,
            MGAdsSdk.LoadedSettings?.BannerAdUnitId,
            VerifiedAppId);

        var retryDelay = currentBannerAd == null ? BannerInitialRetrySeconds : BannerRefreshSeconds;
        if (activeBanner != null)
        {
            nextBannerRefreshTime = Time.unscaledTime + retryDelay;
        }
        bannerDiagnosticStatus = $"{issue.Headline} ({issue.CodeLabel} HTTP {issue.HttpStatus}; retry in {retryDelay:0}s).";
    }

    private void HandleBannerClicked()
    {
        if (this == null) return;
        var snap = BitzDemoTelemetryStore.LastBannerDecision;
        BitzDemoTelemetryStore.RecordClick(
            "BANNER",
            currentBannerAd?.InstanceId ?? snap?.InstanceId,
            currentBannerAd?.RequestId ?? snap?.RequestId,
            snap?.BidModel);
        bannerDiagnosticStatus = $"Banner clicked ({BitzDemoAccount.ActiveDisplayName}).";
        Debug.Log($"[BitzAds] Banner clicked: req={ShortId(currentBannerAd?.RequestId)} inst={ShortId(currentBannerAd?.InstanceId)}");
    }

    private void StartBannerRefreshLoop()
    {
        StopBannerRefreshLoop();
        if (activeBanner == null) return;
        bannerRefreshRoutine = StartCoroutine(BannerRefreshLoop());
    }

    private void StopBannerRefreshLoop()
    {
        if (bannerRefreshRoutine == null) return;
        StopCoroutine(bannerRefreshRoutine);
        bannerRefreshRoutine = null;
    }

    private void DestroyBannerOverlay()
    {
        StopBannerRefreshLoop();
        if (activeBanner != null)
        {
            activeBanner.OnAdLoaded -= HandleBannerLoaded;
            activeBanner.OnAdFailedToLoad -= HandleBannerFailed;
            activeBanner.OnAdClicked -= HandleBannerClicked;
            var view = activeBanner;
            activeBanner = null;
            view.DestroyOverlay();
        }
        bannerLoaded = false;
        currentBannerAd = null;
        bannerRefreshInFlight = false;
        nextBannerRefreshTime = 0f;
    }

    private IEnumerator BannerRefreshLoop()
    {
        while (this != null && activeBanner != null)
        {
            while (this != null && activeBanner != null && (bannerRefreshInFlight || nextBannerRefreshTime <= 0f))
            {
                if (bannerRefreshInFlight && Time.unscaledTime - bannerRefreshStartedAt > BannerInFlightTimeoutSeconds)
                {
                    bannerRefreshInFlight = false;
                    var retry = currentBannerAd == null ? BannerInitialRetrySeconds : BannerRefreshSeconds;
                    nextBannerRefreshTime = Time.unscaledTime + retry;
                    bannerDiagnosticStatus = $"Banner request timed out; retrying in {retry:0}s.";
                    break;
                }
                if (!bannerRefreshInFlight && nextBannerRefreshTime <= 0f)
                {
                    nextBannerRefreshTime = Time.unscaledTime + (currentBannerAd == null ? BannerInitialRetrySeconds : BannerRefreshSeconds);
                    break;
                }
                yield return null;
            }

            while (this != null && activeBanner != null && Time.unscaledTime < nextBannerRefreshTime)
            {
                yield return null;
            }

            if (this == null || activeBanner == null) yield break;

            while (this != null && activeBanner != null &&
                   (!Application.isFocused || IsShowing || !IsMainMenuActive() || !gameServerOnline || !AdvertisingAllowed))
            {
                yield return null;
            }

            if (this == null || activeBanner == null) yield break;
            RequestNextBanner("auto");
        }
    }

    private void ApplyBannerResponsiveLayout(BannerAdView banner, AdResponse response, out Vector2 renderedSize, out Vector2 nativeSize)
    {
        renderedSize = Vector2.zero;
        nativeSize = Vector2.zero;
        if (banner == null) return;

        var scaler = banner.GetComponentInParent<CanvasScaler>();
        if (scaler != null)
        {
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(BannerReferenceWidth, BannerReferenceHeight);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 1f;
        }

        var image = banner.GetComponent<RawImage>();
        var texture = image != null ? image.texture : null;
        var useTextureSize = texture != null && texture.width > 0 && texture.height > 0;
#if UNITY_EDITOR
        if (MGAdsSdk.IsMockMode) useTextureSize = false;
#endif
        if (useTextureSize)
        {
            texture.wrapMode = TextureWrapMode.Clamp;
            nativeSize = new Vector2(texture.width, texture.height);
        }
        else if (response != null && response.Width > 0 && response.Height > 0)
        {
            nativeSize = new Vector2(response.Width, response.Height);
        }

        var aspect = nativeSize.x > 0f && nativeSize.y > 0f
            ? nativeSize.x / nativeSize.y
            : DefaultBannerAspect;

        var screenAspect = (float)Mathf.Max(1, Screen.width) / Mathf.Max(1, Screen.height);
        var canvasWidth = BannerReferenceHeight * screenAspect;
        var minHeight = Mathf.Max(1f, BannerReferenceHeight * BannerMinHeightPercentOf2K);
        var maxHeight = Mathf.Max(minHeight, BannerReferenceHeight * BannerMaxHeightPercentOf2K);
        var preferredWidth = Mathf.Max(1f, canvasWidth * BannerPreferredWidthPercent);
        var maxWidth = Mathf.Max(1f, canvasWidth * BannerMaxWidthPercentOfScreen);

        var targetHeight = Mathf.Clamp(preferredWidth / aspect, minHeight, maxHeight);
        var targetWidth = targetHeight * aspect;
        if (targetWidth > maxWidth)
        {
            var scale = maxWidth / targetWidth;
            targetWidth *= scale;
            targetHeight *= scale;
        }

        renderedSize = new Vector2(Mathf.Max(1f, targetWidth), Mathf.Max(1f, targetHeight));
        var rect = banner.GetComponent<RectTransform>();
        if (rect == null) return;

        banner.SetCustomAnchors(new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0.5f, 0f));
        banner.HeightDp = renderedSize.y;
        rect.anchoredPosition = new Vector2(0f, BannerReferenceHeight * BannerBottomMarginPercentOf2K);
        rect.sizeDelta = renderedSize;

        lastScreenWidth = Screen.width;
        lastScreenHeight = Screen.height;
    }

    private static string ShortId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "none";
        var trimmed = value.Trim();
        return trimmed.Length <= 8 ? trimmed : trimmed.Substring(0, 8);
    }

    public static void PreloadInterstitial()
    {
        if (instance == null || !AdvertisingAllowed) return;
        if (!instance.gameServerOnline)
        {
            instance.preloadWhenReady = true;
            instance.diagnosticStatus = "Game server is offline; ads paused.";
            return;
        }
        if (!MGAdsSdk.IsInitialized)
        {
            instance.preloadWhenReady = true;
            instance.Initialize();
            return;
        }
        instance.PreloadInterstitialInternal();
    }

    private void PreloadInterstitialInternal()
    {
        if (readyInterstitial != null && readyInterstitial.CanShowAd())
        {
            diagnosticStatus = "Interstitial ad is ready.";
            return;
        }
        if (readyInterstitial != null)
        {
            readyInterstitial.Destroy();
            readyInterstitial = null;
        }
        if (interstitialLoading || rewardedLoading || isShowingFullScreenAd) return;

        var adUnitId = MGAdsSdk.LoadedSettings?.InterstitialAdUnitId;
        if (string.IsNullOrWhiteSpace(adUnitId))
        {
            diagnosticStatus = "Interstitial ad unit is not configured.";
            return;
        }

        interstitialLoading = true;
        var generation = ++interstitialGeneration;
        diagnosticStatus = $"Loading interstitial ({BitzDemoAccount.ActiveDisplayName})...";

        try
        {
            InterstitialAd.Load(adUnitId, BuildAdRequest(), (ad, error) =>
            {
                if (this == null || generation != interstitialGeneration || !interstitialLoading)
                {
                    ad?.Destroy();
                    return;
                }
                interstitialLoading = false;
                if (error != null || ad == null)
                {
                    var err = error ?? new LoadAdError(AdErrorCode.NoFill, "Interstitial load returned no ad.");
                    var issue = BitzDemoTelemetryStore.RecordError("INTERSTITIAL", err, adUnitId, VerifiedAppId);
                    diagnosticStatus = $"{issue.Headline} ({issue.CodeLabel} HTTP {issue.HttpStatus}).";
                    return;
                }
                readyInterstitial = ad;
                var interSnap = ad.Response != null
                    ? BitzDemoTelemetryStore.RecordAdLoaded("INTERSTITIAL", ad.Response)
                    : null;
                if (interSnap == null)
                    BitzDemoTelemetryStore.RecordFullScreenLoaded("INTERSTITIAL", $"Interstitial ready for {BitzDemoAccount.ActiveDisplayName}.");
                BitzAdDiagnosticsFormatter.LogStructuredSuccess(
                    "INTERSTITIAL",
                    interSnap != null ? $"\"{interSnap.Title}\" ({interSnap.BidModel})" : "Preloaded & ready",
                    ad.Response?.RequestId,
                    ad.Response?.CampaignId,
                    adUnitId);
                diagnosticStatus = "Interstitial ad is ready.";
            });
        }
        catch (Exception ex)
        {
            interstitialLoading = false;
            diagnosticStatus = $"Interstitial load error: {ex.Message}";
            Debug.LogWarning($"[BitzAds] Interstitial load failed: {ex.Message}");
        }
    }

    public static void ShowInterstitialThen(Action continueAction)
    {
        if (instance == null || !AdvertisingAllowed || !instance.gameServerOnline)
        {
            continueAction?.Invoke();
            return;
        }
        instance.ShowInterstitialInternal(continueAction);
    }

    private void ShowInterstitialInternal(Action continueAction)
    {
        if (isShowingFullScreenAd || rewardedLoading || readyInterstitial == null)
        {
            continueAction?.Invoke();
            return;
        }

        var ad = readyInterstitial;
        readyInterstitial = null;
        if (!ad.CanShowAd())
        {
            ad.Destroy();
            continueAction?.Invoke();
            return;
        }

        isShowingFullScreenAd = true;
        activeInterstitial = ad;
        activeInterstitialContinue = continueAction;

        ad.OnAdFullScreenContentOpened += () =>
        {
            if (this != null) diagnosticStatus = "Interstitial is showing.";
        };
        ad.OnAdClicked += () =>
        {
            var snap = BitzDemoTelemetryStore.LastInterstitialDecision;
            BitzDemoTelemetryStore.RecordClick(
                "INTERSTITIAL",
                ad.Response?.InstanceId ?? snap?.InstanceId,
                ad.Response?.RequestId ?? snap?.RequestId,
                snap?.BidModel);
            if (this != null) diagnosticStatus = "Interstitial clicked.";
            Debug.Log($"[BitzAds] Interstitial clicked ({BitzDemoAccount.ActiveAdUserId}) req={ShortId(ad.Response?.RequestId)}");
        };
        ad.OnAdFullScreenContentClosed += () => FinishInterstitial(ad);
        ad.OnAdFullScreenContentFailed += err =>
        {
            if (err != null)
                BitzDemoTelemetryStore.RecordError("INTERSTITIAL", err, ad.AdUnitId, VerifiedAppId);
            FinishInterstitial(ad);
        };

        try
        {
            ad.Show();
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[BitzAds] Interstitial Show failed: {ex.Message}");
            FinishInterstitial(ad);
        }
    }

    private void FinishInterstitial(InterstitialAd ad)
    {
        if (activeInterstitial != ad) return;
        activeInterstitial = null;
        isShowingFullScreenAd = false;
        diagnosticStatus = "Interstitial closed.";
        var next = activeInterstitialContinue;
        activeInterstitialContinue = null;
        ad?.Destroy();
        next?.Invoke();
    }

    public static void ShowRewarded(string appId, string adUnitId, string customData, Action<RewardedDisplayResult> finished)
    {
        ShowRewardedWithReceipt(appId, adUnitId, customData, (result, _) => finished?.Invoke(result));
    }

    public static void ShowRewardedWithReceipt(
        string appId, string adUnitId, string customData,
        Action<RewardedDisplayResult, string> finished, Action<string> receiptAvailable = null)
    {
        if (instance == null) { finished?.Invoke(RewardedDisplayResult.Unavailable, null); return; }
        instance.RunRewarded(appId, adUnitId, customData, finished, false, receiptAvailable);
    }

    public static void ShowSandboxRewardedTest(Action<RewardedDisplayResult> finished)
    {
        if (instance == null) { finished?.Invoke(RewardedDisplayResult.Unavailable); return; }
        instance.RunRewarded(VerifiedAppId, ConfiguredRewardedAdUnitId, null, (result, _) => finished?.Invoke(result), true, null);
    }

    private void RunRewarded(
        string appId, string adUnitId, string customData,
        Action<RewardedDisplayResult, string> finished, bool diagnosticOnly, Action<string> receiptAvailable)
    {
        lastRewardedFailure = AdFailureReason.None;
        lastRewardedError = null;
        lastRewardedIssue = null;
        if (!AdvertisingAllowed)
        {
            lastRewardedFailure = AdFailureReason.AdvertisingNotAllowed;
            diagnosticStatus = DescribeFailure(lastRewardedFailure);
            finished?.Invoke(RewardedDisplayResult.Unavailable, null);
            return;
        }
        if (!MGAdsSdk.IsInitialized)
        {
            if (!initializing) Initialize();
            lastRewardedFailure = !initializing && !string.IsNullOrEmpty(MGAdsSdk.LastConfigError)
                ? AdFailureReason.NotConfigured
                : AdFailureReason.SdkNotReady;
            diagnosticStatus = DescribeFailure(lastRewardedFailure);
            finished?.Invoke(RewardedDisplayResult.Unavailable, null);
            return;
        }
        if (isShowingFullScreenAd || rewardedLoading)
        {
            lastRewardedFailure = AdFailureReason.Busy;
            diagnosticStatus = DescribeFailure(lastRewardedFailure);
            finished?.Invoke(RewardedDisplayResult.Unavailable, null);
            return;
        }
        if (!diagnosticOnly && string.IsNullOrWhiteSpace(customData))
        {
            lastRewardedFailure = AdFailureReason.NotConfigured;
            diagnosticStatus = "Rewarded attempt data is missing.";
            finished?.Invoke(RewardedDisplayResult.Unavailable, null);
            return;
        }

        var resolvedUnitId = !string.IsNullOrWhiteSpace(adUnitId) ? adUnitId.Trim() : ConfiguredRewardedAdUnitId;
        if (string.IsNullOrWhiteSpace(resolvedUnitId))
        {
            lastRewardedFailure = AdFailureReason.NotConfigured;
            diagnosticStatus = "Rewarded ad unit is not configured.";
            finished?.Invoke(RewardedDisplayResult.Unavailable, null);
            return;
        }

        rewardedLoading = true;
        var generation = ++rewardedGeneration;
        var earned = false;
        string earnedReceipt = null;
        LoadAdError playError = null;
        var completed = false;

        void CompleteRewarded(RewardedAd adToDispose)
        {
            if (completed) return;
            completed = true;
            rewardedLoading = false;
            activeRewardedCancel = null;
            if (activeRewarded == adToDispose) activeRewarded = null;
            isShowingFullScreenAd = false;
            adToDispose?.Destroy();

            if (this == null) return;
            if (earned)
            {
                diagnosticStatus = "Rewarded playback completed; server verification is required.";
                finished?.Invoke(RewardedDisplayResult.VerificationPending, earnedReceipt);
            }
            else if (playError != null)
            {
                lastRewardedError = playError;
                lastRewardedFailure = MapError(playError);
                lastRewardedIssue = BitzDemoTelemetryStore.RecordError("REWARDED", playError, resolvedUnitId, appId ?? VerifiedAppId);
                diagnosticStatus = $"{lastRewardedIssue.Headline} ({lastRewardedIssue.CodeLabel} HTTP {lastRewardedIssue.HttpStatus}).";
                finished?.Invoke(RewardedDisplayResult.Unavailable, null);
            }
            else
            {
                diagnosticStatus = "Rewarded ad closed without a verified game reward.";
                finished?.Invoke(RewardedDisplayResult.Closed, null);
            }
        }

        activeRewardedCancel = () =>
        {
            playError = new LoadAdError(AdErrorCode.PlaybackAborted, "Rewarded ad cancelled because server went offline.");
            CompleteRewarded(activeRewarded);
        };

        diagnosticStatus = $"Loading rewarded ad ({BitzDemoAccount.ActiveDisplayName})...";
        var req = BuildAdRequest(appId, BitzDemoAccount.ActivePlayerId, customData);

        try
        {
            RewardedAd.Load(resolvedUnitId, req, (ad, error) =>
            {
                if (this == null || generation != rewardedGeneration || !rewardedLoading)
                {
                    ad?.Destroy();
                    return;
                }
                rewardedLoading = false;
                if (error != null || ad == null)
                {
                    playError = error ?? new LoadAdError(AdErrorCode.NoFill, "Rewarded ad is unavailable.");
                    CompleteRewarded(ad);
                    return;
                }

                activeRewarded = ad;
                isShowingFullScreenAd = true;
                var rewSnap = ad.Response != null
                    ? BitzDemoTelemetryStore.RecordAdLoaded("REWARDED", ad.Response)
                    : null;
                if (rewSnap == null)
                    BitzDemoTelemetryStore.RecordFullScreenLoaded("REWARDED", $"Rewarded video ready ({BitzDemoAccount.ActiveDisplayName}).");
                BitzAdDiagnosticsFormatter.LogStructuredSuccess(
                    "REWARDED",
                    rewSnap != null ? $"\"{rewSnap.Title}\" ({rewSnap.BidModel})" : "Loaded & showing",
                    ad.Response?.RequestId,
                    ad.Response?.CampaignId,
                    resolvedUnitId);

                ad.OnAdFullScreenContentOpened += () =>
                {
                    if (this != null) diagnosticStatus = "Rewarded ad is showing.";
                };
                ad.OnAdClicked += () =>
                {
                    var snap = BitzDemoTelemetryStore.LastRewardedDecision;
                    BitzDemoTelemetryStore.RecordClick(
                        "REWARDED",
                        ad.Response?.InstanceId ?? snap?.InstanceId,
                        ad.Response?.RequestId ?? snap?.RequestId,
                        snap?.BidModel);
                    if (this != null) diagnosticStatus = "Rewarded ad clicked mid-video.";
                    Debug.Log($"[BitzAds] Rewarded clicked ({BitzDemoAccount.ActiveAdUserId}) req={ShortId(ad.Response?.RequestId)}");
                };
                ad.OnUserEarnedReward += reward =>
                {
                    earned = true;
                    earnedReceipt = reward?.Receipt;
                    BitzDemoTelemetryStore.RecordRewardEarned(
                        string.IsNullOrEmpty(earnedReceipt)
                            ? "PoP verified (awaiting S2S /mgads/reward)."
                            : "PoP verified with signed receipt.",
                        ad.Response?.RequestId);
                    if (!string.IsNullOrEmpty(earnedReceipt)) receiptAvailable?.Invoke(earnedReceipt);
                };
                ad.OnAdFullScreenContentClosed += () => CompleteRewarded(ad);
                ad.OnAdFullScreenContentFailed += err =>
                {
                    playError = err ?? new LoadAdError(AdErrorCode.PlaybackAborted, "Rewarded playback failed.");
                    CompleteRewarded(ad);
                };

                try
                {
                    ad.Show(null);
                }
                catch (Exception ex)
                {
                    playError = new LoadAdError(AdErrorCode.InternalError, "Could not show rewarded ad: " + ex.Message);
                    CompleteRewarded(ad);
                }
            });
        }
        catch (Exception ex)
        {
            playError = new LoadAdError(AdErrorCode.InternalError, "Could not load rewarded ad: " + ex.Message);
            CompleteRewarded(null);
        }
    }

    private void ResetAllAdsInternal()
    {
        DestroyBannerOverlay();
        interstitialGeneration++;
        rewardedGeneration++;
        interstitialLoading = false;
        rewardedLoading = false;
        isShowingFullScreenAd = false;

        if (readyInterstitial != null)
        {
            readyInterstitial.Destroy();
            readyInterstitial = null;
        }
        if (activeInterstitial != null)
        {
            var ad = activeInterstitial;
            activeInterstitial = null;
            var next = activeInterstitialContinue;
            activeInterstitialContinue = null;
            ad.Destroy();
            next?.Invoke();
        }
        if (activeRewardedCancel != null)
        {
            var cancel = activeRewardedCancel;
            activeRewardedCancel = null;
            cancel.Invoke();
        }
        else if (activeRewarded != null)
        {
            activeRewarded.Destroy();
            activeRewarded = null;
        }
        MGAdsSdk.ResetManagedAds();
    }

    private static AdFailureReason MapError(LoadAdError error)
    {
        if (error == null) return AdFailureReason.LoadFailed;
        if (error.Code == AdErrorCode.NoFill) return AdFailureReason.NoFill;
        if (error.Code == AdErrorCode.FormatMismatch) return AdFailureReason.FormatMismatch;
        if (error.Code == AdErrorCode.AlreadyShowing) return AdFailureReason.Busy;
        if (error.Code == AdErrorCode.NotInitialized) return AdFailureReason.SdkNotReady;
        if (error.Code == AdErrorCode.InvalidConfiguration) return AdFailureReason.NotConfigured;
        if (error.Code == AdErrorCode.NetworkError || error.Code == AdErrorCode.Timeout || error.Code == AdErrorCode.AssetDownloadFailed)
            return AdFailureReason.NetworkError;
        if (error.Code == AdErrorCode.PlaybackAborted || error.Code == AdErrorCode.PlaybackFailed)
            return AdFailureReason.PlaybackAborted;
        if (error.IsVerificationRejected) return AdFailureReason.VerificationRejected;
        return AdFailureReason.LoadFailed;
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= HandleSceneLoaded;
        BitzDemoAccount.AccountChanged -= HandleAccountChanged;
        if (subscribedLocalClient != null)
        {
            subscribedLocalClient.StateChanged -= HandleLocalServerStateChanged;
            subscribedLocalClient = null;
        }
        if (hostedHealthRoutine != null)
        {
            StopCoroutine(hostedHealthRoutine);
            hostedHealthRoutine = null;
        }
        if (instance == this)
        {
            ResetAllAdsInternal();
            instance = null;
        }
        else
        {
            DestroyBannerOverlay();
        }
    }
}
