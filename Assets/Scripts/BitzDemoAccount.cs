using System;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

/// <summary>
/// Manages the active Bitz player account used consistently across both mGAds SDK requests
/// (AdRequest.UserId / ssv_user_id) and Bitz-Server gRPC calls (DeviceHash -> deterministic PlayerId).
/// Switching accounts requires no extra server login API because Bitz-Server derives PlayerId from DeviceHash.
/// </summary>
public static class BitzDemoAccount
{
    public const string AccountMinh = "Minh_Rhythm";
    public const string AccountLan = "Lan_Casual";
    public const string AccountGuestPrefix = "Guest";
    public const string AccountDevice = "Device_Default";

    public static readonly string[] PresetAccounts =
    {
        AccountMinh,
        AccountLan,
        AccountGuestPrefix,
        AccountDevice
    };

    private const string ActiveAccountPrefsKey = "bitz.demoAccount.active.v1";
    private const string SavedAccountsPrefsKey = "bitz.demoAccount.savedList.v1";
    private const string GuestCounterPrefsKey = "bitz.demoAccount.guestSeq.v1";
    private const string LegacyDeviceHashPrefsKey = "bitz.deviceHash.v1";

    private static bool initialized;
    private static string activeAccountName;
    private static string activeDeviceHash;
    private static string activePlayerId;
    private static string activeAdUserId;
    private static readonly System.Collections.Generic.List<string> savedAccounts = new System.Collections.Generic.List<string>();

    public static event Action<string> AccountChanged;

    /// <summary>Ordered list of accounts shown in the MainMenu Account Switcher dropdown.</summary>
    public static System.Collections.Generic.IReadOnlyList<string> SavedAccounts
    {
        get { EnsureInitialized(); return savedAccounts; }
    }

    public static string FormatDisplayName(string accountName)
    {
        if (string.IsNullOrWhiteSpace(accountName)) return "This Device";
        if (string.Equals(accountName, AccountDevice, StringComparison.OrdinalIgnoreCase))
            return "This Device";
        if (accountName.StartsWith(AccountGuestPrefix + "_", StringComparison.OrdinalIgnoreCase))
            return "Guest #" + accountName.Substring(AccountGuestPrefix.Length + 1);
        return accountName;
    }

    public static string ActiveAccountName
    {
        get { EnsureInitialized(); return activeAccountName; }
    }

    public static string ActiveDisplayName
    {
        get
        {
            EnsureInitialized();
            if (string.Equals(activeAccountName, AccountDevice, StringComparison.OrdinalIgnoreCase))
                return "This Device";
            if (activeAccountName.StartsWith(AccountGuestPrefix + "_", StringComparison.OrdinalIgnoreCase))
                return "Guest #" + activeAccountName.Substring(AccountGuestPrefix.Length + 1);
            return activeAccountName;
        }
    }

    /// <summary>Pseudonymous per-account user ID passed in AdRequest.UserId for CADET v2, fatigue, and frequency cap.</summary>
    public static string ActiveAdUserId
    {
        get { EnsureInitialized(); return activeAdUserId; }
    }

    /// <summary>64-char lowercase hex SHA-256 credential sent to Bitz-Server DeviceIdentityVerifier.</summary>
    public static string ActiveDeviceHash
    {
        get { EnsureInitialized(); return activeDeviceHash; }
    }

    /// <summary>RFC 4122 UUIDv5 matching Bitz-Server DeviceIdentityVerifier ("bitz-device-v1:" + DeviceHash).</summary>
    public static string ActivePlayerId
    {
        get { EnsureInitialized(); return activePlayerId; }
    }

    public static int GuestSequence => Mathf.Max(1, PlayerPrefs.GetInt(GuestCounterPrefsKey, 1));

    public static void SwitchAccount(string accountName)
    {
        EnsureInitialized();
        var normalized = NormalizeAccountName(accountName);
        if (string.Equals(normalized, AccountGuestPrefix, StringComparison.OrdinalIgnoreCase))
        {
            normalized = AccountGuestPrefix + "_" + GuestSequence;
        }

        if (string.Equals(activeAccountName, normalized, StringComparison.Ordinal))
            return;

        EnsureSavedAccount(normalized);
        ApplyAccount(normalized, save: true);
        Debug.Log($"[BitzAccount] Switched account -> {activeAccountName} (adUserId={activeAdUserId}, playerId={ShortId(activePlayerId)})");
        BitzDemoTelemetryStore.RecordServerOrReward("Account", "SWITCH", $"Account: {ActiveDisplayName} ({activeAdUserId})");
        AccountChanged?.Invoke(activeAccountName);
    }

    /// <summary>Adds a custom player profile to the saved list (if new) and switches to it.</summary>
    public static bool AddAndSwitchAccount(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return false;
        var normalized = NormalizeAccountName(rawName);
        if (string.Equals(normalized, AccountDevice, StringComparison.OrdinalIgnoreCase)) return false;
        EnsureInitialized();
        EnsureSavedAccount(normalized);
        SwitchAccount(normalized);
        return true;
    }

    /// <summary>Creates and switches to a brand-new cold-start Guest account (fresh fatigue, fresh lives, zero cooldown).</summary>
    public static void SwitchToNewGuest()
    {
        EnsureInitialized();
        var next = GuestSequence + 1;
        PlayerPrefs.SetInt(GuestCounterPrefsKey, next);
        PlayerPrefs.Save();
        var name = AccountGuestPrefix + "_" + next;
        EnsureSavedAccount(name);
        ApplyAccount(name, save: true);
        Debug.Log($"[BitzAccount] Created fresh guest -> {activeAccountName} (adUserId={activeAdUserId}, playerId={ShortId(activePlayerId)})");
        BitzDemoTelemetryStore.RecordServerOrReward("Account", "NEW GUEST", $"Cold-start {ActiveDisplayName} ({activeAdUserId})");
        AccountChanged?.Invoke(activeAccountName);
    }

    /// <summary>Mirrors Bitz-Server DeviceIdentityVerifier UUIDv5 derivation.</summary>
    public static string DerivePlayerUuid(string hash)
    {
        byte[] digest;
        using (var sha = SHA256.Create())
        {
            digest = sha.ComputeHash(Encoding.ASCII.GetBytes("bitz-device-v1:" + hash));
        }
        var b = new byte[16];
        Array.Copy(digest, 0, b, 0, 16);
        b[6] = (byte)((b[6] & 0x0F) | 0x50);
        b[8] = (byte)((b[8] & 0x3F) | 0x80);
        return $"{b[0]:x2}{b[1]:x2}{b[2]:x2}{b[3]:x2}-{b[4]:x2}{b[5]:x2}-{b[6]:x2}{b[7]:x2}-{b[8]:x2}{b[9]:x2}-{b[10]:x2}{b[11]:x2}{b[12]:x2}{b[13]:x2}{b[14]:x2}{b[15]:x2}";
    }

    private static void EnsureInitialized()
    {
        if (initialized) return;
        initialized = true;
        LoadSavedAccounts();
        var saved = PlayerPrefs.GetString(ActiveAccountPrefsKey, "").Trim();
        var initial = string.IsNullOrEmpty(saved) ? AccountMinh : NormalizeAccountName(saved);
        EnsureSavedAccount(initial);
        ApplyAccount(initial, save: false);
    }

    private static void LoadSavedAccounts()
    {
        savedAccounts.Clear();
        var raw = PlayerPrefs.GetString(SavedAccountsPrefsKey, "").Trim();
        if (!string.IsNullOrEmpty(raw))
        {
            var parts = raw.Split('|');
            for (var i = 0; i < parts.Length; i++)
            {
                var item = NormalizeAccountName(parts[i]);
                if (!string.IsNullOrEmpty(item) && !ContainsAccount(item))
                    savedAccounts.Add(item);
            }
        }
        // Always ensure core demo presets exist in order.
        EnsureSavedAccount(AccountMinh, persist: false);
        EnsureSavedAccount(AccountLan, persist: false);
        EnsureSavedAccount(AccountGuestPrefix + "_1", persist: false);
    }

    private static void EnsureSavedAccount(string accountName, bool persist = true)
    {
        if (string.IsNullOrWhiteSpace(accountName)) return;
        if (ContainsAccount(accountName)) return;
        savedAccounts.Add(accountName);
        if (persist)
        {
            PlayerPrefs.SetString(SavedAccountsPrefsKey, string.Join("|", savedAccounts));
            PlayerPrefs.Save();
        }
    }

    private static bool ContainsAccount(string accountName)
    {
        for (var i = 0; i < savedAccounts.Count; i++)
        {
            if (string.Equals(savedAccounts[i], accountName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void ApplyAccount(string accountName, bool save)
    {
        activeAccountName = accountName;
        if (string.Equals(accountName, AccountDevice, StringComparison.OrdinalIgnoreCase))
        {
            activeDeviceHash = LoadOrCreateLegacyDeviceHash();
            activePlayerId = DerivePlayerUuid(activeDeviceHash);
            activeAdUserId = "bitz-dev-" + ShortId(activePlayerId);
        }
        else
        {
            var slug = ToSlug(accountName);
            activeDeviceHash = ComputeSha256Hex("bitz-account-v1:" + slug);
            activePlayerId = DerivePlayerUuid(activeDeviceHash);
            activeAdUserId = "bitz-acc-" + slug;
        }

        if (save)
        {
            PlayerPrefs.SetString(ActiveAccountPrefsKey, activeAccountName);
            PlayerPrefs.Save();
        }
    }

    private static string NormalizeAccountName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return AccountDevice;
        var trimmed = raw.Trim();
        if (trimmed.Length > 32) trimmed = trimmed.Substring(0, 32);
        var sb = new StringBuilder(trimmed.Length);
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                sb.Append(c);
            else if (c == ' ')
                sb.Append('_');
        }
        return sb.Length == 0 ? AccountDevice : sb.ToString();
    }

    private static string ToSlug(string value)
    {
        return value.Trim().ToLowerInvariant();
    }

    private static string LoadOrCreateLegacyDeviceHash()
    {
        var existing = PlayerPrefs.GetString(LegacyDeviceHashPrefsKey, "").Trim();
        if (IsValidDeviceHash(existing)) return existing;

        var entropy = new byte[32];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(entropy);
        }
        string rawDevice = "";
        try { rawDevice = SystemInfo.deviceUniqueIdentifier ?? ""; }
        catch (Exception) { rawDevice = ""; }

        var hash = ComputeSha256Hex("bitz-client-v1:" + rawDevice + ":" + Convert.ToBase64String(entropy));
        PlayerPrefs.SetString(LegacyDeviceHashPrefsKey, hash);
        PlayerPrefs.Save();
        return hash;
    }

    private static bool IsValidDeviceHash(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 32 || value.Length > 128) return false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-' || c == '_';
            if (!ok) return false;
        }
        return true;
    }

    private static string ComputeSha256Hex(string input)
    {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
        var sb = new StringBuilder(bytes.Length * 2);
        for (var i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }

    private static string ShortId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "none";
        return value.Length <= 8 ? value : value.Substring(0, 8);
    }
}
