using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using Yorokobi.mGAds.Api;

// Thin Bitz-specific ad adapter: scene banner rules, player consent toggle, game-server online gate, and revive UI bindings.
// Config loading, key/env validation, banner overlay + auto-refresh, expiry, and playback safety live in com.yorokobi.mgads-sdk.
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
    private const float BannerMinHeightPercentOf2K = 0.15f;     // Wide strips (728x90, 320x50): 15% of 2K (216px tall @ 2K)
    private const float BannerMaxHeightPercentOf2K = 0.24f;     // Compact/box banners (300x250, 320x100): up to 24% of 2K (346px tall @ 2K)
    private const float BannerPreferredWidthPercent = 0.40f;    // Scales compact banners up cleanly toward 40% screen width
    private const float BannerMaxWidthPercentOfScreen = 0.60f;  // Cap at 60% of canvas width while preserving exact aspect ratio
    private const float BannerBottomMarginPercentOf2K = 0.018f; // ~26px bottom margin @ 2K
    private const float DefaultBannerAspect = 320f / 50f;
    private const float HostedHealthProbeIntervalSeconds = 15f;

    private bool initializing;
    private bool preloadWhenReady;
    private bool bannerRequested;
    private bool bannerRefreshInFlight;
    private bool gameServerOnline;
    private string hostedHealthUrl;
    private Coroutine hostedHealthRoutine;
    private Coroutine bannerRefreshRoutine;
    private BannerAdView activeBanner;
    private AdResponse currentBannerAd;
    private float nextBannerRefreshTime;
    private int lastScreenWidth;
    private int lastScreenHeight;
    private BitzLocalServerClient subscribedLocalClient;
    private string currentSceneName;
    private string diagnosticStatus = "Waiting for game server connection.";
    private string bannerDiagnosticStatus = "Waiting for game server connection.";
    private AdFailureReason lastRewardedFailure = AdFailureReason.None;
    private LoadAdError lastRewardedError;

    public static bool IsShowing => MGAdsSdk.IsShowingFullScreenAd;
    public static bool IsReady => MGAdsSdk.IsInitialized;
    public static bool IsInitializing => instance != null && instance.initializing;
    public static bool IsGameServerOnline => instance != null && instance.gameServerOnline;
    public static bool HasInterstitial => IsGameServerOnline && MGAdsSdk.HasReadyInterstitial;
    public static bool HasBannerLoaded => IsGameServerOnline && MGAdsSdk.IsBannerLoaded;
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

    public static AdFailureReason CheckRewardedAvailability()
    {
        if (instance == null) return AdFailureReason.NotConfigured;
        if (!AdvertisingAllowed) return AdFailureReason.AdvertisingNotAllowed;
        if (MGAdsSdk.IsShowingFullScreenAd || MGAdsSdk.IsLoadingRewarded) return AdFailureReason.Busy;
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
                return "Ads are disabled. Enable ads in Main Menu -> Ad Privacy.";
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
            yield return new WaitForSecondsRealtime(HostedHealthProbeIntervalSeconds);
        }
    }

    private IEnumerator ProbeHostedHealthOnce()
    {
        using var req = UnityWebRequest.Get(hostedHealthUrl);
        req.timeout = 3;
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
            ClearBannerTracking();
            MGAdsSdk.ResetManagedAds();
            diagnosticStatus = "Game server is offline; ads paused.";
            bannerDiagnosticStatus = "Game server is offline; banner hidden.";
            return;
        }

        if (!changed || !AdvertisingAllowed) return;

        if (!MGAdsSdk.IsInitialized)
        {
            if (IsMainMenuActive()) bannerRequested = true;
            Initialize();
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
            else
            {
                ClearBannerTracking();
                MGAdsSdk.HideBanner();
            }
        }
        else
        {
            ClearBannerTracking();
            MGAdsSdk.HideBanner();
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
            ClearBannerTracking();
            MGAdsSdk.ResetManagedAds();
            diagnosticStatus = "Game server is offline; ads paused.";
            bannerDiagnosticStatus = "Game server is offline; banner hidden.";
            return;
        }
        var ok = status != null && status.IsSuccess;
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
            instance.ClearBannerTracking();
            MGAdsSdk.HideBanner();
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
        instance.ClearBannerTracking();
        instance.bannerDiagnosticStatus = "Banner hidden.";
        MGAdsSdk.HideBanner();
    }

    private void ShowBannerInternal()
    {
        if (!AdvertisingAllowed || !gameServerOnline || !MGAdsSdk.IsInitialized) return;
        if (!HasBannerAdUnit)
        {
            bannerDiagnosticStatus = "Banner ad unit is missing.";
            return;
        }

        // Reuse the active overlay so rotating creatives does not destroy/flicker the banner container.
        if (activeBanner != null)
        {
            RequestNextBanner("reload");
            return;
        }

        bannerRefreshInFlight = true;
        nextBannerRefreshTime = 0f;
        bannerDiagnosticStatus = $"Loading banner (rotates every {BannerRefreshSeconds:0}s).";
        activeBanner = MGAdsSdk.ShowBanner(
            anchor: BannerAnchor.Bottom,
            heightDp: BannerReferenceHeight * BannerMinHeightPercentOf2K,
            autoRefresh: false,
            refreshIntervalSeconds: 30,
            onLoaded: HandleBannerLoaded,
            onFailed: HandleBannerFailed,
            onClicked: HandleBannerClicked);

        if (activeBanner == null)
        {
            bannerRefreshInFlight = false;
            return;
        }

        ApplyBannerResponsiveLayout(activeBanner, currentBannerAd, out _, out _);
        StartBannerRefreshLoop();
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
        nextBannerRefreshTime = 0f;
        bannerDiagnosticStatus = $"Refreshing banner ({trigger})...";
        try
        {
            activeBanner.Load(adUnitId, new AdRequest());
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
        currentBannerAd = response;
        nextBannerRefreshTime = Time.unscaledTime + BannerRefreshSeconds;

        ApplyBannerResponsiveLayout(activeBanner, response, out var renderedSize, out var nativeSize);

        var title = string.IsNullOrWhiteSpace(response?.Title) ? "Banner" : response.Title.Trim();
        var creativeShort = ShortId(response?.CreativeId ?? response?.AdId);
        var campaignShort = ShortId(response?.CampaignId);
        var nativeLabel = nativeSize.x > 0f && nativeSize.y > 0f
            ? $"{Mathf.RoundToInt(nativeSize.x)}x{Mathf.RoundToInt(nativeSize.y)}"
            : "unknown";
        var renderLabel = $"{Mathf.RoundToInt(renderedSize.x)}x{Mathf.RoundToInt(renderedSize.y)}";

        bannerDiagnosticStatus = $"Showing \"{title}\" ({nativeLabel} -> {renderLabel} @ 2K, rotates every {BannerRefreshSeconds:0}s).";
        Debug.Log($"[BitzAds] Banner loaded: \"{title}\" creative={creativeShort} campaign={campaignShort} native={nativeLabel} render={renderLabel}@2K nextRefresh={BannerRefreshSeconds:0}s");

        if (bannerRefreshRoutine == null && activeBanner != null)
        {
            StartBannerRefreshLoop();
        }
    }

    private void HandleBannerFailed(LoadAdError error)
    {
        if (this == null) return;
        bannerRefreshInFlight = false;
        var retryDelay = currentBannerAd == null ? BannerInitialRetrySeconds : BannerRefreshSeconds;
        if (activeBanner != null)
        {
            nextBannerRefreshTime = Time.unscaledTime + retryDelay;
        }
        bannerDiagnosticStatus = error == null
            ? $"Banner load failed (retry in {retryDelay:0}s)."
            : $"Banner failed: {error.Code} (HTTP {error.HttpStatusCode}; retry in {retryDelay:0}s).";
        Debug.LogWarning($"[BitzAds] Banner failed: {error?.Code} (HTTP {error?.HttpStatusCode}) {error?.Message} — retry in {retryDelay:0}s");
    }

    private void HandleBannerClicked()
    {
        if (this == null) return;
        bannerDiagnosticStatus = "Banner clicked.";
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

    private void ClearBannerTracking()
    {
        StopBannerRefreshLoop();
        activeBanner = null;
        currentBannerAd = null;
        bannerRefreshInFlight = false;
        nextBannerRefreshTime = 0f;
    }

    private IEnumerator BannerRefreshLoop()
    {
        while (this != null && activeBanner != null)
        {
            // Wait while the initial or previous request finishes so every loaded banner gets the full display interval.
            while (this != null && activeBanner != null && (bannerRefreshInFlight || nextBannerRefreshTime <= 0f))
            {
                yield return null;
            }

            while (this != null && activeBanner != null && Time.unscaledTime < nextBannerRefreshTime)
            {
                yield return null;
            }

            if (this == null || activeBanner == null) yield break;

            // If unfocused or covered by a fullscreen ad when due, pause until visible again instead of skipping a whole cycle.
            while (this != null && activeBanner != null &&
                   (!Application.isFocused || MGAdsSdk.IsShowingFullScreenAd || !IsMainMenuActive() || !gameServerOnline || !AdvertisingAllowed))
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
            // Match height = 1080 reference units across all aspect ratios (16:9, 20:9 phones, 720p, 1440p, Editor).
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

        // Scale compact banners (300x250, 320x100) up toward preferredWidth while clamping height to [15%, 28%] of 2K (2560x1440),
        // and wide strips (728x90, 320x50) to at least 15% of 2K, capped at 70% canvas width with exact aspect ratio.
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

        // Custom anchor stops BannerAdView's default ApplySize from capping scale at 1x native pixels.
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
        instance.diagnosticStatus = "Loading interstitial ad.";
        MGAdsSdk.PreloadInterstitial((ready, error) =>
        {
            if (instance == null) return;
            instance.diagnosticStatus = ready
                ? "Interstitial ad is ready."
                : error == null ? "Interstitial unavailable." : $"Interstitial load failed: {error.Code} (HTTP {error.HttpStatusCode}).";
        });
    }

    public static void ShowInterstitialThen(Action continueAction)
    {
        if (instance == null || !AdvertisingAllowed || !instance.gameServerOnline)
        {
            continueAction?.Invoke();
            return;
        }
        MGAdsSdk.ShowInterstitial(
            onFinished: () =>
            {
                if (instance != null) instance.diagnosticStatus = "Interstitial closed.";
                continueAction?.Invoke();
            },
            onOpened: () => { if (instance != null) instance.diagnosticStatus = "Interstitial is showing."; },
            onFailed: err => Debug.LogWarning($"mGAds interstitial playback failed: {err}"));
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
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (instance == null) { finished?.Invoke(RewardedDisplayResult.Unavailable); return; }
        instance.RunRewarded(VerifiedAppId, ConfiguredRewardedAdUnitId, null, (result, _) => finished?.Invoke(result), true, null);
#else
        finished?.Invoke(RewardedDisplayResult.Unavailable);
#endif
    }

    private void RunRewarded(
        string appId, string adUnitId, string customData,
        Action<RewardedDisplayResult, string> finished, bool diagnosticOnly, Action<string> receiptAvailable)
    {
        lastRewardedFailure = AdFailureReason.None;
        lastRewardedError = null;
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
        if (!diagnosticOnly && string.IsNullOrWhiteSpace(customData))
        {
            lastRewardedFailure = AdFailureReason.NotConfigured;
            diagnosticStatus = "Rewarded attempt data is missing.";
            finished?.Invoke(RewardedDisplayResult.Unavailable, null);
            return;
        }

        string earnedReceipt = null;
        diagnosticStatus = "Loading rewarded ad.";
        MGAdsSdk.ShowRewarded(
            customData: customData,
            onEarned: reward =>
            {
                earnedReceipt = reward?.Receipt;
                if (!string.IsNullOrEmpty(earnedReceipt)) receiptAvailable?.Invoke(earnedReceipt);
            },
            onFinished: (earned, error) =>
            {
                if (this == null) return;
                if (earned)
                {
                    diagnosticStatus = "Rewarded playback completed; server verification is required.";
                    finished?.Invoke(RewardedDisplayResult.VerificationPending, earnedReceipt);
                }
                else if (error != null)
                {
                    lastRewardedError = error;
                    lastRewardedFailure = MapError(error);
                    diagnosticStatus = $"Rewarded failed: {error.Code} (HTTP {error.HttpStatusCode}) {error.Message}";
                    finished?.Invoke(RewardedDisplayResult.Unavailable, null);
                }
                else
                {
                    diagnosticStatus = "Rewarded ad closed without a verified game reward.";
                    finished?.Invoke(RewardedDisplayResult.Closed, null);
                }
            },
            onOpened: () => { if (this != null) diagnosticStatus = "Rewarded ad is showing."; },
            appIdOverride: appId,
            adUnitIdOverride: adUnitId);
    }

    private static AdFailureReason MapError(LoadAdError error)
    {
        if (error == null) return AdFailureReason.LoadFailed;
        if (error.Code == AdErrorCode.NoFill) return AdFailureReason.NoFill;
        if (error.Code == AdErrorCode.FormatMismatch) return AdFailureReason.FormatMismatch;
        if (error.Code == AdErrorCode.NetworkError || error.Code == AdErrorCode.Timeout) return AdFailureReason.NetworkError;
        if (error.Code == AdErrorCode.PlaybackAborted) return AdFailureReason.PlaybackAborted;
        if (error.IsVerificationRejected) return AdFailureReason.VerificationRejected;
        return AdFailureReason.LoadFailed;
    }

    private void OnDestroy()
    {
        SceneManager.sceneLoaded -= HandleSceneLoaded;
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
        ClearBannerTracking();
        if (instance == this)
        {
            MGAdsSdk.ResetManagedAds();
            instance = null;
        }
    }
}
