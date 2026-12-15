using System;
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

    private readonly GrpcChannel channel;
    private readonly IBitzRewardGameV1 client;

    public string ServerUrl { get; }
    public string LastConnectionError { get; private set; }

    private BitzMagicRewardGateway(GrpcChannel channel, string serverUrl)
    {
        this.channel = channel;
        ServerUrl = serverUrl;
        client = MagicOnionClient.Create<IBitzRewardGameV1>(channel);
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

    public string CurrentPlayerId => BitzDemoAccount.ActivePlayerId;

    public Task<bool> EnsureSignedInAsync() => Task.FromResult(!string.IsNullOrEmpty(BitzDemoAccount.ActiveDeviceHash));

    public async Task<BitzRewardReply> GetLivesAsync()
    {
        if (!await EnsureSignedInAsync()) return UnavailableReply();
        try
        {
            var response = await client.WithDeadline(DateTime.UtcNow.AddSeconds(12))
                .GetLivesAsync(new RewardGameRequest { DeviceHash = BitzDemoAccount.ActiveDeviceHash });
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
                .StartAsync(new RewardGameRequest { DeviceHash = BitzDemoAccount.ActiveDeviceHash, RequestId = requestId, MapId = mapId });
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
                .PrepareAsync(new RewardGameRequest { DeviceHash = BitzDemoAccount.ActiveDeviceHash, RequestId = requestId });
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
                .GetRewardStatusAsync(new RewardGameRequest { DeviceHash = BitzDemoAccount.ActiveDeviceHash, AttemptId = attemptId });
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
                .SubmitReceiptAsync(new RewardGameRequest { DeviceHash = BitzDemoAccount.ActiveDeviceHash, Receipt = receipt });
            return HandleReply(response);
        }
        catch (Exception e) { return NetworkFailureReply(e); }
    }

    /// <summary>
    /// Demo helper: drains remaining server lives down to 0 via standard StartAsync calls so the
    /// Rewarded S2S revive flow can be triggered immediately without needing custom server endpoints.
    /// </summary>
    public async Task<BitzRewardReply> DrainLivesToZeroAsync()
    {
        var current = await GetLivesAsync();
        if (current == null || current.Code != "Ok" || !current.Lives.HasValue)
            return current ?? UnavailableReply();

        var remaining = current.Lives.Value;
        var spent = 0;
        var last = current;
        while (remaining > 0 && spent < 10)
        {
            last = await SpendLifeAsync(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
            if (last == null) return UnavailableReply();
            if (last.Code == "NoLives")
            {
                last.Lives = 0;
                break;
            }
            if (last.Code != "Ok") break;
            spent++;
            remaining = last.Lives ?? (remaining - 1);
        }

        BitzDemoTelemetryStore.RecordServerOrReward(
            "SERVER",
            "DRAIN LIVES",
            $"Spent {spent} life(s) for {BitzDemoAccount.ActiveDisplayName} -> Lives={last.Lives?.ToString() ?? "?"}");
        return last;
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
