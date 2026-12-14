using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;


public class MainMenuController : MonoBehaviour
{
    [SerializeField]
    VisualTreeAsset mapCard;
    [SerializeField]
    StyleSheet mapCardStylesheet;

    private VisualElement menuPanelRoot;
    private VisualElement rightPanelRoot;
    private List<VisualElement> buttons = new();
    private List<VisualElement> maps = new();
    private VisualElement logo;
    private VisualElement root;

    private Label recentPlaysTitle;
    private UIDocument ui;

    private int leftPanelCurrentIndex = 0;
    private int rightPanelCurrentIndex = 0;
    private bool isLeft = true;
    private Button openFileButton;
    private bool importingMap;
    private List<MapMetadataObject> mapMetadataObjects;

    // Account Switcher stripe UI
    private VisualElement accountBackdrop;
    private Button accountStripeHeader;
    private Label accountActiveName;
    private Label accountLivesBadge;
    private Label accountChevron;
    private VisualElement accountMeterFill;
    private VisualElement accountDropdown;
    private ScrollView accountOptionList;
    private VisualElement addAccountRow;
    private TextField newAccountInput;
    private Button confirmAddAccountBtn;
    private Button addAccountToggleBtn;
    private Button newGuestBtn;
    private bool accountDropdownOpen;
    private BitzMagicRewardGateway accountLivesGateway;
    private int accountLivesRequestId;


    public AudioImporter audioImporter;
    [SerializeField] AudioClip navigateSfx;

    private float bounceHeight = 20f;
    private float[] spectrum = new float[64];

    [SerializeField]
    SoundManager sound;

    public Texture2D defaultBackground;
    public AudioClip defaultMusic;

    public async void Start()
    {
        ui = GetComponent<UIDocument>();

        menuPanelRoot = ui.rootVisualElement.Q<VisualElement>("MenuPanel");

        menuPanelRoot = ui.rootVisualElement.Q<VisualElement>("MenuPanel");
        rightPanelRoot = ui.rootVisualElement.Q<VisualElement>("MapList");
        recentPlaysTitle = ui.rootVisualElement.Q<Label>("RecentPlaysTitle");
        root = ui.rootVisualElement.Q<VisualElement>("Root");
        logo = ui.rootVisualElement.Q<VisualElement>("VisualElement");

        menuPanelRoot.Children().FirstOrDefault().Focus();

        ui.rootVisualElement.Q<Button>("Exit").clicked += () =>
        {
            Application.Quit();
        };


        buttons.AddRange(menuPanelRoot.Children());

        this.openFileButton = menuPanelRoot.Q<Button>("OpenMap");
        openFileButton.clicked += OpenFileButton_clicked;

        InitializeAccountSwitcher();

        ui.rootVisualElement.RegisterCallback<NavigationMoveEvent>(HandleNavigation);
        this.audioImporter = FileUtils.EnsurePlatformAudioImporter(this, this.audioImporter);
        await FileUtils.EnsureBundledMapsInstalledAsync(this.audioImporter);
        await ReloadMaps();
        RelinkClasses();
        if (defaultBackground != null)
        {
            root.style.backgroundImage = defaultBackground;
        }
        if (this.mapMetadataObjects.Count > 0)
        {
            sound.PlayMusic(await FileUtils.LoadAudio(Path.Join(Constants.APPLICATION_DATA,
                mapMetadataObjects[rightPanelCurrentIndex].mapData.identifier,
                mapMetadataObjects[rightPanelCurrentIndex].mapData.musicFileName),
                audioImporter));
        }
        else
        {
            sound.PlayMusic(defaultMusic);
        }

    }
    [SerializeField]
    GameData gameData;
    [SerializeField]
    UnityEngine.UI.Image sceneTransitioner;
    [SerializeField, Range(0.5f, 10f)]
    float sceneTransitionTime;
    public void PlayMap(MapMetadataObject map)
    {
        var basePath = Path.Combine(Constants.APPLICATION_DATA, map.mapData.identifier);
        gameData.beatMapFileDir = Path.Join(basePath, Constants.FILENAME_MAP);
        gameData.musicFileDir = Path.Join(basePath, map.mapData.musicFileName);
        gameData.albumCoverImageDir = Path.Join(basePath, map.mapData.albumCoverFileName);
        gameData.backgroundImageDir = Path.Join(basePath, map.mapData.backgroundFileName);
        LeanTween.move(sceneTransitioner.rectTransform, Vector3.zero, sceneTransitionTime).setEaseOutExpo().setOnComplete(() =>
        {
            SceneManager.LoadScene("BitzPlayer");
        });

    }

    public async Task ReloadMaps()
    {
        maps.Clear();
        rightPanelRoot.Clear();
        this.mapMetadataObjects = await FileUtils.LoadAllMaps(Constants.APPLICATION_DATA, this.audioImporter);

        foreach (var obj in mapMetadataObjects)
        {
            Debug.Log("boo");
            var ve = mapCard.Instantiate().Q<VisualElement>("Root");
            ve.styleSheets.Add(mapCardStylesheet);
            ve.style.flexGrow = 0;
            ve.dataSource = obj;
            ve.name = "MapCard";
            ve.RegisterCallback<PointerDownEvent>((callback) =>
            {
                PlayMap(obj);
            });
            rightPanelRoot.Add(ve);
        }
        maps.AddRange(rightPanelRoot.Children());

    }

    private async void OpenFileButton_clicked()
    {
        if (importingMap) return;
        importingMap = true;
        openFileButton.SetEnabled(false);
        try
        {
            if (await FileUtils.AddNewBitzmap(audioImporter, null))
            {
                await ReloadMaps();
                RelinkClasses();
            }
        }
        catch (Exception ex)
        {
            Debug.LogException(ex);
        }
        finally
        {
            importingMap = false;
            openFileButton.SetEnabled(true);
        }
    }
    [SerializeField, Range(0, 5f)]
    float backgroundFadeTime = 0.5f;

    private async void HandleNavigation(NavigationMoveEvent e)
    {
        if (accountDropdownOpen) return;
        bool shouldPlaySound = false;

        switch (e.direction)
        {
            case NavigationMoveEvent.Direction.Up:
                if (isLeft)
                {
                    leftPanelCurrentIndex = WrapIndex(--leftPanelCurrentIndex, 0, buttons.Count - 1);
                    shouldPlaySound = true;
                }
                else
                {
                    rightPanelCurrentIndex = WrapIndex(--rightPanelCurrentIndex, 0, maps.Count - 2);

                }

                break;
            case NavigationMoveEvent.Direction.Down:
                if (isLeft)
                {
                    leftPanelCurrentIndex = WrapIndex(++leftPanelCurrentIndex, 0, buttons.Count - 1);
                    shouldPlaySound = true;
                }
                else
                {
                    rightPanelCurrentIndex = WrapIndex(++rightPanelCurrentIndex, 0, maps.Count - 1);
                }
                break;
            case NavigationMoveEvent.Direction.Left:
            case NavigationMoveEvent.Direction.Right:
                isLeft = !isLeft;
                shouldPlaySound = true;

                break;
        }
        ;

        if (shouldPlaySound == true)
        {
            sound.PlaySfx(navigateSfx);
        }


        if (isLeft) buttons[leftPanelCurrentIndex].Focus();
        else
        {
            maps[rightPanelCurrentIndex].Focus();
            sound.PlayMusic(await FileUtils.LoadAudio(Path.Join(Constants.APPLICATION_DATA, mapMetadataObjects[rightPanelCurrentIndex].mapData.identifier, mapMetadataObjects[rightPanelCurrentIndex].mapData.musicFileName), audioImporter));
        }
        RelinkClasses();


    }

    private void RelinkClasses(InteractionSrc interactionSrc = InteractionSrc.None)
    {
        if (interactionSrc == InteractionSrc.None || interactionSrc == InteractionSrc.Left)
        {
            for (int i = 0; i < buttons.Count; i++)
            {
                buttons[i].ClearClassList();
                buttons[i].AddToClassList("main-menu-button");
                if (isLeft)
                {
                    buttons[i].AddToClassList("menu-dist-" + (isLeft ? Math.Abs(i - leftPanelCurrentIndex) : 2));
                }
            }
        }
        if (interactionSrc == InteractionSrc.None || interactionSrc == InteractionSrc.Right)
        {
            for (int i = 0; i < maps.Count; i++)
            {
                maps[i].ClearClassList();
                maps[i].AddToClassList("enlarge-card-" + Math.Abs(i - rightPanelCurrentIndex));
            }
        }

        if (!isLeft)
        {
            recentPlaysTitle.AddToClassList("recent-plays-title-selected");

        }
        else
        {
            recentPlaysTitle.RemoveFromClassList("recent-plays-title-selected");
        }
    }


    private int WrapIndex(int indx, int min, int max)
    {
        int range = max - min + 1;
        return ((indx - min) % range + range) % range + min;
    }




    private void OnDestroy()
    {
        BitzDemoAccount.AccountChanged -= HandleAccountChanged;
        accountLivesGateway?.Dispose();
        accountLivesGateway = null;
    }

    private void InitializeAccountSwitcher()
    {
        if (ui == null || ui.rootVisualElement == null) return;
        var docRoot = ui.rootVisualElement;

        accountBackdrop = docRoot.Q<VisualElement>("AccountBackdrop");
        accountStripeHeader = docRoot.Q<Button>("AccountStripeHeader");
        accountActiveName = docRoot.Q<Label>("AccountActiveName");
        accountLivesBadge = docRoot.Q<Label>("AccountLivesBadge");
        accountChevron = docRoot.Q<Label>("AccountChevron");
        accountMeterFill = docRoot.Q<VisualElement>("AccountStripeMeterFill");
        accountDropdown = docRoot.Q<VisualElement>("AccountDropdown");
        accountOptionList = docRoot.Q<ScrollView>("AccountOptionList");
        addAccountRow = docRoot.Q<VisualElement>("AddAccountRow");
        newAccountInput = docRoot.Q<TextField>("NewAccountInput");
        confirmAddAccountBtn = docRoot.Q<Button>("ConfirmAddAccountBtn");
        addAccountToggleBtn = docRoot.Q<Button>("AddAccountToggleBtn");
        newGuestBtn = docRoot.Q<Button>("NewGuestBtn");

        if (accountStripeHeader == null) return;

        accountStripeHeader.clicked += ToggleAccountDropdown;
        if (accountBackdrop != null)
        {
            accountBackdrop.RegisterCallback<PointerDownEvent>(_ => SetAccountDropdownOpen(false));
        }
        if (addAccountToggleBtn != null)
        {
            addAccountToggleBtn.clicked += ToggleAddAccountRow;
        }
        if (confirmAddAccountBtn != null)
        {
            confirmAddAccountBtn.clicked += SubmitNewAccount;
        }
        if (newAccountInput != null)
        {
            newAccountInput.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter)
                {
                    SubmitNewAccount();
                    evt.StopPropagation();
                }
                else if (evt.keyCode == KeyCode.Escape)
                {
                    SetAccountDropdownOpen(false);
                    evt.StopPropagation();
                }
            });
        }
        if (newGuestBtn != null)
        {
            newGuestBtn.clicked += () =>
            {
                PlayUiSfx();
                BitzDemoAccount.SwitchToNewGuest();
                SetAccountDropdownOpen(false);
            };
        }

        BitzDemoAccount.AccountChanged += HandleAccountChanged;
        accountLivesGateway = BitzMagicRewardGateway.CreateIfConfigured();

        RefreshAccountHeaderAndList();
        RefreshAccountLivesAsync();
    }

    private void HandleAccountChanged(string _)
    {
        if (this == null) return;
        RefreshAccountHeaderAndList();
        RefreshAccountLivesAsync();
    }

    private void ToggleAccountDropdown()
    {
        PlayUiSfx();
        SetAccountDropdownOpen(!accountDropdownOpen);
    }

    private void SetAccountDropdownOpen(bool open)
    {
        accountDropdownOpen = open;
        if (accountDropdown != null)
        {
            if (open)
            {
                RefreshAccountHeaderAndList();
                accountDropdown.RemoveFromClassList("account-dropdown-closed");
            }
            else
            {
                accountDropdown.AddToClassList("account-dropdown-closed");
                addAccountRow?.AddToClassList("account-hidden");
            }
        }
        if (accountBackdrop != null)
        {
            if (open) accountBackdrop.RemoveFromClassList("account-hidden");
            else accountBackdrop.AddToClassList("account-hidden");
        }
        if (accountChevron != null)
        {
            accountChevron.text = open ? "^" : "v";
        }
    }

    private void ToggleAddAccountRow()
    {
        if (addAccountRow == null) return;
        PlayUiSfx();
        var isHidden = addAccountRow.ClassListContains("account-hidden");
        if (isHidden)
        {
            addAccountRow.RemoveFromClassList("account-hidden");
            if (newAccountInput != null)
            {
                newAccountInput.value = "";
                newAccountInput.Focus();
            }
        }
        else
        {
            addAccountRow.AddToClassList("account-hidden");
        }
    }

    private void SubmitNewAccount()
    {
        if (newAccountInput == null) return;
        var raw = newAccountInput.value;
        if (string.IsNullOrWhiteSpace(raw)) return;
        PlayUiSfx();
        if (BitzDemoAccount.AddAndSwitchAccount(raw))
        {
            newAccountInput.value = "";
            addAccountRow?.AddToClassList("account-hidden");
            SetAccountDropdownOpen(false);
        }
    }

    private void RefreshAccountHeaderAndList()
    {
        if (accountActiveName != null)
            accountActiveName.text = BitzDemoAccount.ActiveDisplayName;

        if (accountOptionList == null) return;
        accountOptionList.Clear();

        var active = BitzDemoAccount.ActiveAccountName;
        var accounts = BitzDemoAccount.SavedAccounts;
        for (var i = 0; i < accounts.Count; i++)
        {
            var accountId = accounts[i];
            var isCurrent = string.Equals(accountId, active, StringComparison.OrdinalIgnoreCase);

            var row = new Button
            {
                focusable = false
            };
            row.AddToClassList("account-option-row");
            if (isCurrent) row.AddToClassList("account-option-row-active");

            var nameLabel = new Label(BitzDemoAccount.FormatDisplayName(accountId));
            nameLabel.AddToClassList("account-option-name");

            var tagLabel = new Label(isCurrent ? "ACTIVE" : "SWITCH");
            tagLabel.AddToClassList("account-option-tag");
            if (isCurrent) tagLabel.AddToClassList("account-option-tag-active");

            row.Add(nameLabel);
            row.Add(tagLabel);

            row.clicked += () =>
            {
                PlayUiSfx();
                BitzDemoAccount.SwitchAccount(accountId);
                SetAccountDropdownOpen(false);
            };
            accountOptionList.Add(row);
        }
    }

    private async void RefreshAccountLivesAsync()
    {
        if (accountLivesBadge == null) return;
        var reqId = ++accountLivesRequestId;
        accountLivesBadge.text = "LIVES ...";

        if (accountLivesGateway == null)
        {
            accountLivesGateway = BitzMagicRewardGateway.CreateIfConfigured();
        }
        if (accountLivesGateway == null)
        {
            accountLivesBadge.text = "LIVES --";
            SetMeterFill(1f);
            return;
        }

        try
        {
            var reply = await accountLivesGateway.GetLivesAsync();
            if (this == null || reqId != accountLivesRequestId) return;
            if (reply?.Code == "Ok" && reply.Lives.HasValue)
            {
                var lives = reply.Lives.Value;
                accountLivesBadge.text = $"LIVES {lives}";
                SetMeterFill(Mathf.Clamp01(lives / 3f));
            }
            else
            {
                accountLivesBadge.text = "LIVES --";
                SetMeterFill(0.15f);
            }
        }
        catch (Exception)
        {
            if (this == null || reqId != accountLivesRequestId) return;
            accountLivesBadge.text = "LIVES --";
            SetMeterFill(0.15f);
        }
    }

    private void SetMeterFill(float ratio)
    {
        if (accountMeterFill == null) return;
        accountMeterFill.style.width = Length.Percent(Mathf.Clamp01(ratio) * 100f);
    }

    private void PlayUiSfx()
    {
        if (sound != null && navigateSfx != null)
        {
            sound.PlaySfx(navigateSfx);
        }
    }

    enum InteractionSrc
    {
        Left,
        Right,
        None
    }
}
