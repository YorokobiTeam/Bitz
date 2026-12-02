using System;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>Optional interface for gateways that can automatically sign in before reward calls.</summary>
public interface IBitzAutoSignInGateway
{
    Task<bool> EnsureSignedInAsync();
    string LastConnectionError { get; }
}

/// <summary>
/// Dev-only interface for local demo servers that have no external SSV callback configured.
/// Never called unless a real rewarded ad finishes playing.
/// </summary>
public interface IBitzSimulatedRewardConfirmation
{
    bool AllowSimulatedConfirmation { get; }
    Task<BitzRewardReply> ConfirmAfterCompletedAdAsync(string attemptId, string receipt);
}

/// <summary>
/// Adapts the auto-connected <see cref="BitzLocalServerClient"/> to <see cref="IBitzRewardGateway"/>
/// so <see cref="BitzRewardedReviveProvider"/> runs the same prepare -> play ad -> confirm -> spend
/// flow against the local or hosted demo Bitz-Server.
/// </summary>
public sealed class BitzDemoRewardGateway : IBitzRewardGateway, IBitzAutoSignInGateway, IBitzSimulatedRewardConfirmation
{
    private readonly BitzLocalServerClient client;
    private bool loggedSimulatedNotice;

    public BitzDemoRewardGateway(BitzLocalServerClient serverClient)
    {
        client = serverClient ?? throw new ArgumentNullException(nameof(serverClient));
    }

    public string CurrentPlayerId => client != null ? client.PlayerId : null;
    public string LastConnectionError => client != null ? client.LastError : "Game server client is unavailable.";

    public bool AllowSimulatedConfirmation => client != null && client.AllowSimulatedConfirmation;

    public Task<bool> EnsureSignedInAsync()
    {
        if (client == null) return Task.FromResult(false);
        return client.EnsureSignedInAsync();
    }

    public async Task<BitzRewardReply> GetLivesAsync()
    {
        if (!await EnsureSignedInAsync()) return OfflineReply();
        var result = await client.GetStateAsync();
        if (result == null) return OfflineReply();
        if (result.success) return new BitzRewardReply { Code = "Ok", Lives = result.lives };
        return ErrorReply(result);
    }

    public async Task<BitzRewardReply> SpendLifeAsync(string requestId, string mapId)
    {
        if (!await EnsureSignedInAsync()) return OfflineReply();
        var result = await client.StartSongAsync(mapId, requestId);
        if (result == null) return OfflineReply();
        if (result.success) return new BitzRewardReply { Code = "Ok", Lives = result.lives };
        if (string.Equals(result.code, "no_lives", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(result.code, "insufficient_lives", StringComparison.OrdinalIgnoreCase))
            return new BitzRewardReply { Code = "NoLives", Lives = result.lives };
        return ErrorReply(result);
    }

    public async Task<BitzRewardReply> PrepareAsync(string requestId)
    {
        if (!await EnsureSignedInAsync()) return OfflineReply();
        var result = await client.PrepareSimulatedReviveAsync(requestId);
        if (result == null) return OfflineReply();
        if (!result.success || string.IsNullOrWhiteSpace(result.attemptId))
            return ErrorReply(result);
        if (string.Equals(result.code, "simulated_reward_granted", StringComparison.OrdinalIgnoreCase))
            return new BitzRewardReply { Code = "Completed", AttemptId = result.attemptId, Lives = result.lives, Message = result.message };

        var appId = !string.IsNullOrWhiteSpace(result.appId) ? result.appId : BitzAds.VerifiedAppId;
        var adUnitId = !string.IsNullOrWhiteSpace(result.adUnitId) ? result.adUnitId : BitzAds.ConfiguredRewardedAdUnitId;
        var customData = !string.IsNullOrWhiteSpace(result.customData) ? result.customData : result.attemptId;

        return new BitzRewardReply
        {
            Code = "Prepared",
            AttemptId = result.attemptId,
            CustomData = customData,
            AppId = appId,
            AdUnitId = adUnitId,
            Lives = result.lives
        };
    }

    // Read-only status probe: never grants a simulated reward on early close or failed playback.
    // The local /demo/* server has no asynchronous SSV callback, so if lives == 0 there is no
    // background grant to wait for; returning NotFound lets the provider clear stale awaiting state.
    public async Task<BitzRewardReply> GetStatusAsync(string attemptId)
    {
        if (!await EnsureSignedInAsync()) return OfflineReply();
        var state = await client.GetStateAsync();
        if (state == null || !state.success) return ErrorReply(state);
        if (state.lives > 0)
            return new BitzRewardReply { Code = "Granted", Lives = state.lives };
        return new BitzRewardReply { Code = "NotFound", Lives = state.lives };
    }

    public async Task<BitzRewardReply> SubmitReceiptAsync(string receipt)
    {
        // Demo HTTP server does not verify signed receipts asynchronously; simulated confirmation
        // only runs immediately after a completed ad via ConfirmAfterCompletedAdAsync.
        if (!await EnsureSignedInAsync()) return OfflineReply();
        var state = await client.GetStateAsync();
        if (state != null && state.success && state.lives > 0)
            return new BitzRewardReply { Code = "Granted", Lives = state.lives };
        return new BitzRewardReply
        {
            Code = "Rejected",
            Message = "Previous revive attempt did not finish. Tap Watch ad to revive to try again."
        };
    }

    public async Task<BitzRewardReply> ConfirmAfterCompletedAdAsync(string attemptId, string receipt)
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (!AllowSimulatedConfirmation)
            return new BitzRewardReply { Code = "Pending" };

        if (!loggedSimulatedNotice)
        {
            loggedSimulatedNotice = true;
            Debug.Log("BitzDemoRewardGateway: requesting dev-only simulated revive confirmation after completed rewarded ad.");
        }

        if (!await EnsureSignedInAsync()) return OfflineReply();
        var result = await client.GrantSimulatedReviveAsync(attemptId);
        if (result == null) return OfflineReply();
        if (result.success) return new BitzRewardReply { Code = "Granted", Lives = result.lives };
        return ErrorReply(result);
#else
        return await Task.FromResult(new BitzRewardReply { Code = "Pending" });
#endif
    }

    private static BitzRewardReply OfflineReply() => new BitzRewardReply { Code = "Unavailable" };

    private static BitzRewardReply ErrorReply(BitzLocalServerClient.Result result)
    {
        if (result == null) return OfflineReply();
        if (string.Equals(result.code, "unauthorized", StringComparison.OrdinalIgnoreCase))
            return new BitzRewardReply { Code = "Unauthorized", Message = result.message };
        if (string.Equals(result.code, "expired", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(result.code, "attempt_expired", StringComparison.OrdinalIgnoreCase))
            return new BitzRewardReply { Code = "Expired", AttemptExpired = true, Message = result.message };
        if (string.Equals(result.code, "conflict", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(result.code, "request_conflict", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(result.code, "revive_pending", StringComparison.OrdinalIgnoreCase))
            return new BitzRewardReply { Code = "Conflict", Message = result.message };
        if (string.Equals(result.code, "cooldown", StringComparison.OrdinalIgnoreCase))
            return new BitzRewardReply { Code = "Cooldown", Message = result.message };
        return new BitzRewardReply { Code = "Unavailable", Message = result.message };
    }
}
