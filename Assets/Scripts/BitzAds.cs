using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;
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
    private const string ConsentKey = "bitz.sandboxAdsChoice.v1";
    private const string MainMenuSceneName = "MainMenu";
    private const int BannerRefreshSeconds = 30;
    private const float HostedHealthProbeIntervalSeconds = 15f;

    private bool initializing;
    private bool preloadWhenReady;
    private bool bannerRequested;
    private bool gameServerOnline;
    private string hostedHealthUrl;
    private Coroutine hostedHealthRoutine;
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
    public static string ActiveEnvironmentLabel => MGAdsSdk.ActiveEnvironmentLabel;
    public static AdFailureReason LastRewardedFailure => instance == null ? AdFailureReason.NotConfigured : instance.lastRewardedFailure;
    public static bool HasAdvertisingChoice => PlayerPrefs.HasKey(ConsentKey);
    public static bool AdvertisingAllowed => PlayerPrefs.GetInt(ConsentKey, 0) == 1;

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

    public static void SetAdvertisingAllowed(bool allowed)
    {
        PlayerPrefs.SetInt(ConsentKey, allowed ? 1 : 0);
        PlayerPrefs.Save();
        if (instance == null) return;
        if (allowed)
        {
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
        else
        {
            instance.preloadWhenReady = false;
            instance.bannerRequested = false;
            instance.diagnosticStatus = "Advertising is disabled.";
            instance.bannerDiagnosticStatus = "Advertising is disabled.";
            MGAdsSdk.ResetManagedAds();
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
            if (uri.Scheme != Uri.UriSchemeHttps) return null;
            return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + "/healthz";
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
            else MGAdsSdk.HideBanner();
        }
        else
        {
            MGAdsSdk.HideBanner();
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

    public static void HideBanner()
    {
        if (instance == null) return;
        instance.bannerRequested = false;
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
        bannerDiagnosticStatus = $"Loading banner (auto-refresh {BannerRefreshSeconds}s).";
        MGAdsSdk.ShowBanner(
            anchor: BannerAnchor.Bottom,
            heightDp: 90f,
            autoRefresh: true,
            refreshIntervalSeconds: BannerRefreshSeconds,
            onLoaded: _ => bannerDiagnosticStatus = $"Banner showing (auto-refresh {BannerRefreshSeconds}s).",
            onFailed: err => bannerDiagnosticStatus = err == null ? "Banner load failed." : $"Banner failed: {err.Code} (HTTP {err.HttpStatusCode}).",
            onClicked: () => bannerDiagnosticStatus = "Banner clicked.");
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
        if (instance == this)
        {
            MGAdsSdk.ResetManagedAds();
            instance = null;
        }
    }
}
