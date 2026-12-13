using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Bitz_Server;
using Cysharp.Net.Http;
using Grpc.Net.Client;
using MagicOnion.Client;
using UnityEngine;

[MagicOnionClientGeneration(typeof(IBitzRewardGameV1))]
public partial class BitzRewardClientGeneration { }

/// <summary>
/// Production HTTPS/gRPC gateway to Bitz-Server (MagicOnion HTTP/2 for lives & rewarded revives,
/// using persistent high-entropy device-hash identity matching Bitz-Server DeviceIdentityVerifier).
/// </summary>
public sealed class BitzMagicRewardGateway : IBitzRewardGateway, IBitzAutoSignInGateway, IDisposable
{
    [Serializable]
    private sealed class Config
    {
        public string serverUrl;
        public string httpUrl;
        public string rootCertificateResource;
    }

    private const string DeviceHashPrefsKey = "bitz.deviceHash.v1";

    private readonly GrpcChannel channel;
    private readonly IBitzRewardGameV1 client;
    private readonly string deviceHash;
    private readonly string playerId;

    public string ServerUrl { get; }
    public string LastConnectionError { get; private set; }

    private BitzMagicRewardGateway(GrpcChannel channel, string serverUrl)
    {
        this.channel = channel;
        ServerUrl = serverUrl;
        client = MagicOnionClient.Create<IBitzRewardGameV1>(channel);
        deviceHash = LoadOrCreateDeviceHash();
        playerId = DerivePlayerUuid(deviceHash);
    }

    public static bool TryGetHostedServerUrl(out string url)
    {
        url = null;
        var asset = Resources.Load<TextAsset>("BitzRewardServerConfig");
        if (asset == null) return false;
        try
        {
            var config = JsonUtility.FromJson<Config>(asset.text);
            if (config == null || !TryParseHttpsOrigin(config.serverUrl, out var uri)) return false;
            if (uri.IsLoopback) return false;
            url = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            return true;
        }
        catch (Exception) { return false; }
    }

    public static BitzMagicRewardGateway CreateIfConfigured()
    {
        var asset = Resources.Load<TextAsset>("BitzRewardServerConfig");
        if (asset == null) return null;
        try
        {
            var config = JsonUtility.FromJson<Config>(asset.text);
            if (config == null || !TryParseHttpsOrigin(config.serverUrl, out var uri)) return null;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            // Local dev runs Bitz-Server in demo HTTP mode (localhost:5030) rather than the legacy HTTPS localhost:5032 port.
            if (uri.IsLoopback && BitzLocalServerClient.Shared != null) return null;
#endif
            var handler = new YetAnotherHttpHandler();
            if (!string.IsNullOrWhiteSpace(config.rootCertificateResource))
            {
                var certificate = Resources.Load<TextAsset>(config.rootCertificateResource);
                if (certificate == null) { handler.Dispose(); return null; }
                handler.RootCertificates = certificate.text;
            }
            return new BitzMagicRewardGateway(
                GrpcChannel.ForAddress(uri, new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true }),
                uri.GetLeftPart(UriPartial.Authority).TrimEnd('/'));
        }
        catch (Exception) { return null; }
    }

    public string CurrentPlayerId => playerId;

    public Task<bool> EnsureSignedInAsync() => Task.FromResult(!string.IsNullOrEmpty(deviceHash));

    public async Task<BitzRewardReply> GetLivesAsync()
    {
        if (!await EnsureSignedInAsync()) return UnavailableReply();
        try
        {
            var response = await client.WithDeadline(DateTime.UtcNow.AddSeconds(12))
                .GetLivesAsync(new RewardGameRequest { DeviceHash = deviceHash });
            return HandleReply(response);
        }
        catch (Exception e) { return NetworkFailureReply(e); }
    }

    public async Task<BitzRewardReply> SpendLifeAsync(string requestId, string mapId)
    {
        if (!await EnsureSignedInAsync()) return UnavailableReply();
        try
        {
            var response = await client.WithDeadline(DateTime.UtcNow.AddSeconds(12))
                .StartAsync(new RewardGameRequest { DeviceHash = deviceHash, RequestId = requestId, MapId = mapId });
            return HandleReply(response);
        }
        catch (Exception e) { return NetworkFailureReply(e); }
    }

    public async Task<BitzRewardReply> PrepareAsync(string requestId)
    {
        if (!await EnsureSignedInAsync()) return UnavailableReply();
        try
        {
            var response = await client.WithDeadline(DateTime.UtcNow.AddSeconds(12))
                .PrepareAsync(new RewardGameRequest { DeviceHash = deviceHash, RequestId = requestId });
            return HandleReply(response);
        }
        catch (Exception e) { return NetworkFailureReply(e); }
    }

    public async Task<BitzRewardReply> GetStatusAsync(string attemptId)
    {
        if (!await EnsureSignedInAsync()) return UnavailableReply();
        try
        {
            var response = await client.WithDeadline(DateTime.UtcNow.AddSeconds(12))
                .GetRewardStatusAsync(new RewardGameRequest { DeviceHash = deviceHash, AttemptId = attemptId });
            return HandleReply(response);
        }
        catch (Exception e) { return NetworkFailureReply(e); }
    }

    public async Task<BitzRewardReply> SubmitReceiptAsync(string receipt)
    {
        if (!await EnsureSignedInAsync()) return UnavailableReply();
        try
        {
            var response = await client.WithDeadline(DateTime.UtcNow.AddSeconds(12))
                .SubmitReceiptAsync(new RewardGameRequest { DeviceHash = deviceHash, Receipt = receipt });
            return HandleReply(response);
        }
        catch (Exception e) { return NetworkFailureReply(e); }
    }

    private static string LoadOrCreateDeviceHash()
    {
        var existing = PlayerPrefs.GetString(DeviceHashPrefsKey, "").Trim();
        if (IsValidDeviceHash(existing)) return existing;

        // Generate a high-entropy 64-char SHA-256 hex digest (never send raw deviceUniqueIdentifier).
        var entropy = new byte[32];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(entropy);
        }
        string rawDevice = "";
        try { rawDevice = SystemInfo.deviceUniqueIdentifier ?? ""; }
        catch (Exception) { rawDevice = ""; }

        var payload = Encoding.UTF8.GetBytes("bitz-client-v1:" + rawDevice + ":" + Convert.ToBase64String(entropy));
        string hash;
        using (var sha = SHA256.Create())
        {
            hash = ToLowerHex(sha.ComputeHash(payload));
        }

        PlayerPrefs.SetString(DeviceHashPrefsKey, hash);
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

    // Mirrors Bitz-Server DeviceIdentityVerifier UUIDv5 derivation so local PlayerPrefs keys match server player IDs
    // without ever storing the raw deviceHash credential inside attempt keys.
    private static string DerivePlayerUuid(string hash)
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
        // Format RFC 4122 big-endian UUID bytes directly.
        return $"{b[0]:x2}{b[1]:x2}{b[2]:x2}{b[3]:x2}-{b[4]:x2}{b[5]:x2}-{b[6]:x2}{b[7]:x2}-{b[8]:x2}{b[9]:x2}-{b[10]:x2}{b[11]:x2}{b[12]:x2}{b[13]:x2}{b[14]:x2}{b[15]:x2}";
    }

    private static string ToLowerHex(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        for (var i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }

    private BitzRewardReply HandleReply(RewardGameReply result)
    {
        if (result == null) return UnavailableReply();
        return ConvertReply(result);
    }

    private BitzRewardReply NetworkFailureReply(Exception e)
    {
        LastConnectionError = "Reward server unreachable: " + e.Message;
        Debug.LogWarning("[BitzReward] gRPC call failed: " + e.GetType().Name + " - " + e.Message);
        return UnavailableReply();
    }

    private BitzRewardReply UnavailableReply() => new BitzRewardReply
    {
        Code = "Unavailable",
        Message = string.IsNullOrWhiteSpace(LastConnectionError) ? "Reward server is unavailable." : LastConnectionError
    };

    private static bool TryParseHttpsOrigin(string raw, out Uri uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps &&
               string.IsNullOrEmpty(uri.UserInfo) &&
               uri.AbsolutePath == "/" &&
               string.IsNullOrEmpty(uri.Query) &&
               string.IsNullOrEmpty(uri.Fragment);
    }

    private static BitzRewardReply ConvertReply(RewardGameReply result)
    {
        var code = result.Code;
        if (string.IsNullOrWhiteSpace(code) || string.Equals(code, "unavailable", StringComparison.OrdinalIgnoreCase))
            code = "Unavailable";
        else if (string.Equals(code, "InvalidReceipt", StringComparison.OrdinalIgnoreCase))
            code = "Rejected";
        return new BitzRewardReply
        {
            Code = code,
            AttemptId = result.AttemptId,
            CustomData = result.CustomData,
            AppId = result.AppId,
            AdUnitId = result.AdUnitId,
            AttemptExpired = result.AttemptExpired,
            Lives = result.Lives
        };
    }

    public void Dispose() => channel.Dispose();
}
