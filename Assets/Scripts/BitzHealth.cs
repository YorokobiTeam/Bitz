using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>Only return Confirmed after the game server reports that this player's revive was granted.</summary>
public interface IBitzReviveProvider
{
    void RequestRevive(Action<BitzReviveResult> completed);
}

public enum BitzReviveResult { Confirmed, Cancelled, Pending, Unavailable, Expired }
public enum BitzReviveOption { UseLife, WatchAd, CheckPending, StartNew, Unavailable }
public interface IBitzReviveOptions { void GetOption(Action<BitzReviveOption> completed); }
public interface IBitzReviveStatusSource
{
    string LastStatusMessage { get; }
    event Action<string> StatusChanged;
}

/// <summary>Gameplay HP is separate from the server's player lives.</summary>
public sealed class BitzHealth : MonoBehaviour
{
    [SerializeField, Min(1)] private int maxHealth = 5;
    [SerializeField, Min(1)] private int damagePerMiss = 1;
    public static BitzHealth ActiveInstance { get; private set; }
    public int Current { get; private set; }
    public int Maximum => maxHealth;
    public bool IsDead => Current <= 0;
    public event Action Died;
    public event Action Revived;

    private IBitzReviveProvider reviveProvider;
    private IBitzReviveStatusSource statusSource;
    private Image barFill;
    private Text hpText;
    private Text statusText;
    private GameObject deathPanel;
    private Button reviveButton;
    private Button restartButton;
    private Button backToMenuButton;
    private Text reviveButtonText;
    private Image cooldownBarBg;
    private Image cooldownBarFill;
    private bool reviveInProgress;
    private bool leavingToMenu;
    private bool optionLoading;
    private bool waitingForCooldown;
    private BitzReviveOption currentOption = BitzReviveOption.WatchAd;

    private void Awake()
    {
        ActiveInstance = this;
        maxHealth = Mathf.Max(1, maxHealth);
        damagePerMiss = Mathf.Max(1, damagePerMiss);
        Current = maxHealth;
        BuildUi();
        RefreshUi();
    }

    private void OnDestroy()
    {
        if (ActiveInstance == this) ActiveInstance = null;
        if (statusSource != null) statusSource.StatusChanged -= HandleProviderStatus;
        statusSource = null;
    }

    private void Update()
    {
        if (!IsDead || !waitingForCooldown || reviveInProgress || optionLoading) return;
        UpdateCooldownVisual();
    }

    /// <summary>Demo helper: immediately drains gameplay HP to 0 so the real OUT OF HP revive overlay appears.</summary>
    public void TriggerDemoDeath()
    {
        if (IsDead) return;
        Current = 0;
        RefreshUi();
        Died?.Invoke();
        RefreshOption();
    }

    public void SetReviveProvider(IBitzReviveProvider provider)
    {
        if (statusSource != null) statusSource.StatusChanged -= HandleProviderStatus;
        reviveProvider = provider;
        statusSource = provider as IBitzReviveStatusSource;
        if (statusSource != null) statusSource.StatusChanged += HandleProviderStatus;
        if (IsDead && provider != null) RefreshOption();
        RefreshUi();
    }

    private void HandleProviderStatus(string message)
    {
        if (this == null || statusText == null || !IsDead || string.IsNullOrEmpty(message)) return;
        statusText.text = message;
    }

    public void RegisterHit(HitResult hit)
    {
        if (IsDead || hit != HitResult.Missed) return;
        Current = Mathf.Max(0, Current - damagePerMiss);
        RefreshUi();
        if (IsDead) { Died?.Invoke(); RefreshOption(); }
    }

    public void RequestRevive()
    {
        if (!IsDead || reviveInProgress || reviveProvider == null) return;
        reviveInProgress = true;
        statusText.text = "Waiting for reward verification...";
        RefreshUi();
        try
        {
            reviveProvider.RequestRevive(result =>
            {
                if (this == null) return;
                reviveInProgress = false;
                if (!IsDead) return;
                if (result == BitzReviveResult.Confirmed)
                {
                    waitingForCooldown = false;
                    Current = maxHealth;
                    RefreshUi();
                    Revived?.Invoke();
                    return;
                }
                if (BitzRewardedReviveProvider.GetCooldownRemainingSeconds(BitzDemoAccount.ActivePlayerId) > 0.1f &&
                    currentOption == BitzReviveOption.WatchAd)
                {
                    waitingForCooldown = true;
                    UpdateCooldownVisual();
                    return;
                }
                var detail = statusSource?.LastStatusMessage;
                statusText.text = !string.IsNullOrEmpty(detail) ? detail :
                    result == BitzReviveResult.Pending ? "Verification is still pending. Check again shortly." :
                    result == BitzReviveResult.Cancelled ? "The ad was closed. Try again when ready." :
                    result == BitzReviveResult.Expired ? "This revive attempt expired. Try again." :
                    "Revive is unavailable. Please try again later.";
                if (result == BitzReviveResult.Pending) reviveButtonText.text = "Check revive status";
                else if (result == BitzReviveResult.Cancelled || result == BitzReviveResult.Expired ||
                         (result == BitzReviveResult.Unavailable && reviveButtonText.text == "Check revive status"))
                    RefreshOption();
                BitzAds.PreloadInterstitial();
                RefreshUi();
            });
        }
        catch (Exception)
        {
            reviveInProgress = false;
            statusText.text = "Revive is unavailable. Please try again later.";
            RefreshUi();
        }
    }

    private void RefreshOption()
    {
        if (!IsDead || reviveProvider == null || !(reviveProvider is IBitzReviveOptions options)) return;
        optionLoading = true; statusText.text = "Checking lives..."; RefreshUi();
        var expectedProvider = reviveProvider;
        try
        {
            options.GetOption(option =>
            {
                if (this == null || !IsDead || reviveProvider != expectedProvider) return;
                optionLoading = false;
                currentOption = option;
                waitingForCooldown = option == BitzReviveOption.WatchAd &&
                                     BitzRewardedReviveProvider.GetCooldownRemainingSeconds(BitzDemoAccount.ActivePlayerId) > 0.1f;
                if (waitingForCooldown)
                {
                    UpdateCooldownVisual();
                    return;
                }
                reviveButtonText.text = option == BitzReviveOption.UseLife ? "Use one life" : option == BitzReviveOption.CheckPending ? "Check revive status" : option == BitzReviveOption.StartNew ? "Start a new ad" : "Watch ad to revive";
                var detail = statusSource?.LastStatusMessage;
                statusText.text = !string.IsNullOrEmpty(detail) ? detail :
                    option == BitzReviveOption.UseLife ? "Use one life to continue." :
                    option == BitzReviveOption.CheckPending ? "Check the status of your revive." :
                    option == BitzReviveOption.StartNew ? "This attempt expired. Starting a new one may cancel a late reward." :
                    option == BitzReviveOption.WatchAd ? "Watch a rewarded ad to revive." : "Unable to check lives. Please try again.";
                RefreshUi();
            });
        }
        catch (Exception)
        {
            optionLoading = false;
            statusText.text = "Unable to check lives. Please try again.";
            RefreshUi();
        }
    }

    private void UpdateCooldownVisual()
    {
        var remaining = BitzRewardedReviveProvider.GetCooldownRemainingSeconds(BitzDemoAccount.ActivePlayerId);
        if (remaining <= 0.05f)
        {
            waitingForCooldown = false;
            if (cooldownBarBg != null) cooldownBarBg.gameObject.SetActive(false);
            if (reviveButtonText != null) reviveButtonText.text = "Watch ad to revive";
            if (statusText != null) statusText.text = "Watch a rewarded ad to revive.";
            RefreshUi();
            return;
        }

        var secs = Mathf.CeilToInt(remaining);
        var ratio = Mathf.Clamp01(remaining / BitzRewardedReviveProvider.ReviveCooldownSeconds);
        if (reviveButtonText != null) reviveButtonText.text = $"Watch ad in {secs}s";
        if (statusText != null) statusText.text = $"You just revived! Next ad revive ready in {secs}s...";
        if (cooldownBarBg != null && cooldownBarFill != null)
        {
            cooldownBarBg.gameObject.SetActive(true);
            cooldownBarFill.rectTransform.anchorMax = new Vector2(ratio, 1f);
        }
        RefreshUi();
    }

    private void RefreshUi()
    {
        if (barFill == null) return;
        var fraction = (float)Current / maxHealth;
        barFill.gameObject.SetActive(Current > 0);
        barFill.rectTransform.anchorMax = new Vector2(fraction, 1);
        barFill.color = Color.Lerp(new Color(0.94f, 0.23f, 0.25f), new Color(0.26f, 0.86f, 0.54f), fraction);
        hpText.text = $"HP {Current} / {maxHealth}";
        deathPanel.SetActive(IsDead);
        if (cooldownBarBg != null && !waitingForCooldown) cooldownBarBg.gameObject.SetActive(false);
        reviveButton.interactable = IsDead && !leavingToMenu && reviveProvider != null && !reviveInProgress && !optionLoading && !waitingForCooldown;
        if (restartButton != null) restartButton.interactable = IsDead && !leavingToMenu && !reviveInProgress && !BitzAds.IsShowing;
        if (backToMenuButton != null) backToMenuButton.interactable = IsDead && !leavingToMenu && !reviveInProgress && !BitzAds.IsShowing;
        if (IsDead && reviveProvider == null) statusText.text = "Ad revive is not connected yet.";
    }

    private void BuildUi()
    {
        var root = new GameObject("HP HUD", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
        root.transform.SetParent(transform, false);
        var canvas = root.GetComponent<Canvas>(); canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 100;
        var scaler = root.GetComponent<CanvasScaler>(); scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize; scaler.referenceResolution = new Vector2(1920, 1080);
        if (EventSystem.current == null) new GameObject("HP EventSystem", typeof(EventSystem), typeof(InputSystemUIInputModule)).transform.SetParent(root.transform, false);

        var background = MakeImage("HP background", root.transform, new Color(0.07f, 0.08f, 0.12f, 0.9f));
        SetRect(background.rectTransform, new Vector2(0, 1), new Vector2(0, 1), new Vector2(36, -34), new Vector2(340, 40), new Vector2(0, 1));
        barFill = MakeImage("HP fill", background.transform, Color.green);
        Stretch(barFill.rectTransform, 4);
        hpText = MakeText("HP text", background.transform, 22, TextAnchor.MiddleCenter);
        Stretch(hpText.rectTransform, 0);

        var veil = MakeImage("Death overlay", root.transform, new Color(0.02f, 0.02f, 0.05f, 0.8f));
        Stretch(veil.rectTransform, 0); deathPanel = veil.gameObject;
        var panel = MakeImage("Death panel", veil.transform, new Color(0.12f, 0.13f, 0.18f, 1));
        SetRect(panel.rectTransform, new Vector2(.5f, .5f), new Vector2(.5f, .5f), Vector2.zero, new Vector2(680, 470), new Vector2(.5f, .5f));
        var title = MakeText("Death title", panel.transform, 36, TextAnchor.MiddleCenter); title.text = "OUT OF HP";
        SetRect(title.rectTransform, new Vector2(.5f, 1), new Vector2(.5f, 1), new Vector2(0, -26), new Vector2(600, 52), new Vector2(.5f, 1));
        statusText = MakeText("Revive status", panel.transform, 19, TextAnchor.MiddleCenter);
        statusText.text = "Watch a rewarded ad to revive.";
        SetRect(statusText.rectTransform, new Vector2(.5f, .5f), new Vector2(.5f, .5f), new Vector2(0, 74), new Vector2(620, 120), new Vector2(.5f, .5f));
        reviveButton = MakeButton("Watch ad to revive", panel.transform, new Vector2(0, -34), RequestRevive);
        reviveButtonText = reviveButton.GetComponentInChildren<Text>();
        cooldownBarBg = MakeImage("Cooldown bar bg", reviveButton.transform, new Color(0.06f, 0.08f, 0.12f, 0.9f));
        cooldownBarBg.raycastTarget = false;
        SetRect(cooldownBarBg.rectTransform, new Vector2(0f, 0f), new Vector2(1f, 0f), Vector2.zero, new Vector2(0f, 7f), new Vector2(0.5f, 0f));
        cooldownBarFill = MakeImage("Cooldown bar fill", cooldownBarBg.transform, new Color(1f, 0.84f, 0f, 1f));
        cooldownBarFill.raycastTarget = false;
        Stretch(cooldownBarFill.rectTransform, 0f);
        cooldownBarBg.gameObject.SetActive(false);
        restartButton = MakeButton("Restart", panel.transform, new Vector2(0, -104), RestartSong);
        backToMenuButton = MakeButton("Back to menu", panel.transform, new Vector2(0, -174), ReturnToMenu);
    }

    private void RestartSong()
    {
        if (leavingToMenu || reviveInProgress || BitzAds.IsShowing) return;
        leavingToMenu = true;
        RefreshUi();
        Time.timeScale = 1f;
        BitzAds.ShowInterstitialThen(() => SceneManager.LoadScene("BitzPlayer"));
    }

    private void ReturnToMenu()
    {
        if (leavingToMenu || reviveInProgress || BitzAds.IsShowing) return;
        leavingToMenu = true;
        RefreshUi();
        Time.timeScale = 1f;
        BitzAds.ShowInterstitialThen(() => SceneManager.LoadScene("MainMenu"));
    }

    private static Image MakeImage(string name, Transform parent, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image)); go.transform.SetParent(parent, false);
        var image = go.GetComponent<Image>(); image.color = color; return image;
    }

    private static Text MakeText(string name, Transform parent, int size, TextAnchor alignment)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Text)); go.transform.SetParent(parent, false);
        var text = go.GetComponent<Text>(); text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); text.fontSize = size;
        text.alignment = alignment; text.color = Color.white; text.raycastTarget = false; return text;
    }

    private static Button MakeButton(string label, Transform parent, Vector2 position, UnityEngine.Events.UnityAction onClick)
    {
        var image = MakeImage(label, parent, new Color(.25f, .42f, .72f, 1));
        SetRect(image.rectTransform, new Vector2(.5f, .5f), new Vector2(.5f, .5f), position, new Vector2(330, 55), new Vector2(.5f, .5f));
        var button = image.gameObject.AddComponent<Button>(); button.targetGraphic = image; button.onClick.AddListener(onClick);
        var text = MakeText("Label", image.transform, 22, TextAnchor.MiddleCenter); text.text = label; Stretch(text.rectTransform, 0);
        return button;
    }

    private static void Stretch(RectTransform rect, float inset)
    {
        rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = new Vector2(inset, inset); rect.offsetMax = new Vector2(-inset, -inset);
    }

    private static void SetRect(RectTransform rect, Vector2 min, Vector2 max, Vector2 position, Vector2 size, Vector2 pivot)
    {
        rect.anchorMin = min; rect.anchorMax = max; rect.pivot = pivot; rect.anchoredPosition = position; rect.sizeDelta = size;
    }
}
