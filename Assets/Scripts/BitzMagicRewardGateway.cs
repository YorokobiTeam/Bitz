using System;
using System.Text;
using System.Threading.Tasks;
using Bitz_Server;
using Cysharp.Net.Http;
using Grpc.Net.Client;
using MagicOnion.Client;
using UnityEngine;
using UnityEngine.Networking;

[MagicOnionClientGeneration(typeof(IBitzRewardGameV1))]
public partial class BitzRewardClientGeneration { }

/// <summary>
/// Production TCP/HTTPS gateway to Bitz-Server (MagicOnion HTTP/2 for lives & rewarded revives,
/// plus automatic no-login guest session bootstrap via <c>POST /guest/session</c>).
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

    [Serializable]
    private sealed class GuestSessionReply
    {
        public string playerId;
        public string accessToken;
    }

    private readonly GrpcChannel channel;
    private readonly IBitzRewardGameV1 client;
    private readonly string httpOrigin;
    private readonly string guestPrefsPrefix;

    private string guestPlayerId;
    private string guestAccessToken;
    private Task<bool> signInInFlight;

    public string LastConnectionError { get; private set; }

    private BitzMagicRewardGateway(GrpcChannel channel, string httpOrigin)
    {
        this.channel = channel;
        this.httpOrigin = httpOrigin.TrimEnd('/');
        client = MagicOnionClient.Create<IBitzRewardGameV1>(channel);
        guestPrefsPrefix = "bitz.guest.v1." + this.httpOrigin + ".";
        guestPlayerId = PlayerPrefs.GetString(guestPrefsPrefix + "playerId", "");
        guestAccessToken = PlayerPrefs.GetString(guestPrefsPrefix + "token", "");
    }

    public static BitzMagicRewardGateway CreateIfConfigured()
    {
        var asset = Resources.Load<TextAsset>("BitzRewardServerConfig");
        if (asset == null) return null;
        try
        {
            var config = JsonUtility.FromJson<Config>(asset.text);
            if (config == null || !TryParseHttpsOrigin(config.serverUrl, out var uri)) return null;

            var httpOrigin = uri.GetLeftPart(UriPartial.Authority);
            if (!string.IsNullOrWhiteSpace(config.httpUrl))
            {
                if (!TryParseHttpsOrigin(config.httpUrl, out var httpUri)) return null;
                httpOrigin = httpUri.GetLeftPart(UriPartial.Authority);
            }

            var handler = new YetAnotherHttpHandler();
            if (!string.IsNullOrWhiteSpace(config.rootCertificateResource))
            {
                var certificate = Resources.Load<TextAsset>(config.rootCertificateResource);
                if (certificate == null) { handler.Dispose(); return null; }
                handler.RootCertificates = certificate.text;
            }
            return new BitzMagicRewardGateway(
                GrpcChannel.ForAddress(uri, new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = true }),
                httpOrigin);
        }
        catch (Exception) { return null; }
    }

    public string CurrentPlayerId
    {
        get
        {
            var supaId = TryGetSupabaseUserId();
            if (!string.IsNullOrWhiteSpace(supaId)) return supaId;
            return string.IsNullOrWhiteSpace(guestPlayerId) ? null : guestPlayerId;
        }
    }

    private string AccessToken
    {
        get
        {
            var supaToken = TryGetSupabaseAccessToken();
            if (!string.IsNullOrWhiteSpace(supaToken)) return supaToken;
            return guestAccessToken ?? "";
        }
    }

    public Task<bool> EnsureSignedInAsync()
    {
        if (!string.IsNullOrWhiteSpace(CurrentPlayerId) && !string.IsNullOrWhiteSpace(AccessToken))
            return Task.FromResult(true);
        if (signInInFlight != null && !signInInFlight.IsCompleted)
            return signInInFlight;
        signInInFlight = AcquireGuestSessionAsync();
        return signInInFlight;
    }

    public async Task<BitzRewardReply> GetLivesAsync()
    {
        if (!await EnsureSignedInAsync()) return UnavailableReply();
        try
        {
            var response = await client.WithDeadline(DateTime.UtcNow.AddSeconds(12))
                .GetLivesAsync(new RewardGameRequest { AccessToken = AccessToken });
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
                .StartAsync(new RewardGameRequest { AccessToken = AccessToken, RequestId = requestId, MapId = mapId });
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
                .PrepareAsync(new RewardGameRequest { AccessToken = AccessToken, RequestId = requestId });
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
                .GetRewardStatusAsync(new RewardGameRequest { AccessToken = AccessToken, AttemptId = attemptId });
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
                .SubmitReceiptAsync(new RewardGameRequest { AccessToken = AccessToken, Receipt = receipt });
            return HandleReply(response);
        }
        catch (Exception e) { return NetworkFailureReply(e); }
    }

    private async Task<bool> AcquireGuestSessionAsync()
    {
        LastConnectionError = null;
        try
        {
            using var req = new UnityWebRequest(httpOrigin + "/guest/session", UnityWebRequest.kHttpVerbPOST);
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes("{}"));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.timeout = 10;

            var op = req.SendWebRequest();
            var completion = new TaskCompletionSource<bool>();
            op.completed += _ => completion.TrySetResult(true);
            await completion.Task;

            if (req.result != UnityWebRequest.Result.Success)
            {
                LastConnectionError = $"Could not reach reward server (HTTP {req.responseCode}).";
                return false;
            }

            var reply = JsonUtility.FromJson<GuestSessionReply>(req.downloadHandler.text);
            if (reply == null || string.IsNullOrWhiteSpace(reply.playerId) || string.IsNullOrWhiteSpace(reply.accessToken))
            {
                LastConnectionError = "Reward server returned an invalid guest session.";
                return false;
            }

            guestPlayerId = reply.playerId.Trim();
            guestAccessToken = reply.accessToken.Trim();
            PlayerPrefs.SetString(guestPrefsPrefix + "playerId", guestPlayerId);
            PlayerPrefs.SetString(guestPrefsPrefix + "token", guestAccessToken);
            PlayerPrefs.Save();
            return true;
        }
        catch (Exception e)
        {
            LastConnectionError = "Guest session error: " + e.Message;
            return false;
        }
    }

    private BitzRewardReply HandleReply(RewardGameReply result)
    {
        if (result == null) return UnavailableReply();
        if (string.Equals(result.Code, "Unauthorized", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(TryGetSupabaseAccessToken()))
        {
            // Clear stale/rotated guest token so the next call transparently acquires a fresh one.
            guestPlayerId = "";
            guestAccessToken = "";
            PlayerPrefs.DeleteKey(guestPrefsPrefix + "playerId");
            PlayerPrefs.DeleteKey(guestPrefsPrefix + "token");
            PlayerPrefs.Save();
        }
        return Convert(result);
    }

    private BitzRewardReply NetworkFailureReply(Exception e)
    {
        LastConnectionError = "Reward server unreachable: " + e.Message;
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

    private static string TryGetSupabaseUserId()
    {
        try { return SupabaseProvider.GetInstance()?.Auth?.CurrentSession?.User?.Id; }
        catch (Exception) { return null; }
    }

    private static string TryGetSupabaseAccessToken()
    {
        try { return SupabaseProvider.GetInstance()?.Auth?.CurrentSession?.AccessToken; }
        catch (Exception) { return null; }
    }

    private static BitzRewardReply Convert(RewardGameReply result) => new BitzRewardReply
    {
        Code = result.Code,
        AttemptId = result.AttemptId,
        CustomData = result.CustomData,
        AppId = result.AppId,
        AdUnitId = result.AdUnitId,
        AttemptExpired = result.AttemptExpired,
        Lives = result.Lives
    };

    public void Dispose() => channel.Dispose();
}
