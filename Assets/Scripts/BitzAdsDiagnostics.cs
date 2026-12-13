using UnityEngine;
using UnityEngine.Video;

/// <summary>Optional local diagnostics panel. Hidden by default; toggle with F1 or a four-finger tap. It never grants a reward.</summary>
public sealed class BitzAdsDiagnostics : MonoBehaviour
{
#if UNITY_EDITOR || DEVELOPMENT_BUILD
    private string lastChaosNote = "";
#endif

    private void OnGUI()
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (!BitzDebugOverlay.Visible) return;
        // Draw above the SDK fullscreen overlay (-10000) so dev chaos tests can be triggered mid-playback.
        GUI.depth = -10001;
        GUILayout.BeginArea(new Rect(12, 434, 430, 410), GUI.skin.box);
        GUILayout.Label($"mGAds diagnostics ({BitzAds.ActiveEnvironmentLabel})");
        GUILayout.Label("SDK: " + BitzAds.DiagnosticStatus);
        var nextRefresh = BitzAds.BannerNextRefreshSecondsRemaining;
        var refreshNote = nextRefresh >= 0f ? $" (next in {nextRefresh:0.0}s / {BitzAds.BannerRefreshIntervalSeconds:0}s)" : "";
        GUILayout.Label("Banner: " + BitzAds.BannerDiagnosticStatus + refreshNote);
        GUI.enabled = BitzAds.HasBannerAdUnit;
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Show banner")) BitzAds.ShowBanner();
        if (GUILayout.Button("Refresh banner")) BitzAds.RefreshBannerNow();
        if (GUILayout.Button("Hide banner")) BitzAds.HideBanner();
        GUILayout.EndHorizontal();
        GUI.enabled = BitzAds.AdvertisingAllowed && !BitzAds.IsShowing;
        if (GUILayout.Button("Load interstitial")) BitzAds.PreloadInterstitial();
        GUI.enabled = BitzAds.HasInterstitial && !BitzAds.IsShowing;
        if (GUILayout.Button("Show loaded interstitial")) BitzAds.ShowInterstitialThen(null);
        GUI.enabled = BitzAds.AdvertisingAllowed && BitzAds.IsReady && !BitzAds.IsShowing;
        if (GUILayout.Button("Test rewarded ad (no revive)"))
            BitzAds.ShowSandboxRewardedTest(result => Debug.Log("Sandbox rewarded test ended: " + result));

        GUILayout.Space(6);
        GUILayout.Label("PoP unhappy-case tests (use while ad is playing):");
        GUI.enabled = BitzAds.IsShowing;
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Sabotage: Speed 5x")) TriggerSpeedUp();
        if (GUILayout.Button("Sabotage: Seek end")) TriggerSeekToEnd();
        GUILayout.EndHorizontal();
        GUILayout.BeginHorizontal();
        if (GUILayout.Button("Sabotage: Destroy view")) TriggerDestroyOverlay();
        if (GUILayout.Button("Sabotage: Disable view")) TriggerDisableOverlay();
        GUILayout.EndHorizontal();
        GUI.enabled = true;
        if (!string.IsNullOrEmpty(lastChaosNote)) GUILayout.Label(lastChaosNote);
        GUILayout.EndArea();
#endif
    }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    private void TriggerSpeedUp()
    {
        var overlay = GameObject.Find("mGAdsFullScreenVideo");
        var player = overlay != null ? overlay.GetComponent<VideoPlayer>() : null;
        if (player == null) { lastChaosNote = "No active VideoPlayer found."; return; }
        player.playbackSpeed = 5f;
        lastChaosNote = "Set VideoPlayer.playbackSpeed = 5x (PoP should reject EARLY_ANSWER).";
        Debug.LogWarning("[PoP Chaos] " + lastChaosNote);
    }

    private void TriggerSeekToEnd()
    {
        var overlay = GameObject.Find("mGAdsFullScreenVideo");
        var player = overlay != null ? overlay.GetComponent<VideoPlayer>() : null;
        if (player == null) { lastChaosNote = "No active VideoPlayer found."; return; }
        player.time = player.length > 0.2 ? player.length - 0.1 : 15.0;
        lastChaosNote = "Jumped VideoPlayer.time to end (PoP should reject EARLY_ANSWER).";
        Debug.LogWarning("[PoP Chaos] " + lastChaosNote);
    }

    private void TriggerDestroyOverlay()
    {
        var overlay = GameObject.Find("mGAdsFullScreenVideo");
        if (overlay == null) { lastChaosNote = "No active ad overlay found."; return; }
        Destroy(overlay);
        lastChaosNote = "Destroyed mGAdsFullScreenVideo (must abort cleanly, no reward, no lock).";
        Debug.LogWarning("[PoP Chaos] " + lastChaosNote);
    }

    private void TriggerDisableOverlay()
    {
        var overlay = GameObject.Find("mGAdsFullScreenVideo");
        if (overlay == null) { lastChaosNote = "No active ad overlay found."; return; }
        overlay.SetActive(false);
        lastChaosNote = "Deactivated mGAdsFullScreenVideo (must abort cleanly, no reward, no lock).";
        Debug.LogWarning("[PoP Chaos] " + lastChaosNote);
    }
#endif
}
