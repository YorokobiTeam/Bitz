using System;
using UnityEngine;

/// <summary>Optional diagnostics panel for Bitz-Server (hosted gRPC or local /demo/*). Hidden by default; toggle with F1 or a four-finger tap.</summary>
[RequireComponent(typeof(BitzLocalServerClient))]
public sealed class BitzLocalServerPanel : MonoBehaviour
{
    private BitzLocalServerClient client;
    private BitzMagicRewardGateway hostedGateway;
    private string hostedServerUrl;
    private bool hostedInitialFetched;
    private int? hostedLives;
    private string hostedMessage = "Connected via BitzRewardServerConfig.json (gRPC).";
    private string playerName;
    private string serverUrlInput;
    private string mapId;
    private string startRequestId;
    private string prepareRequestId;
    private string attemptId;
    private string message = "Auto-connecting to Bitz-Server...";
    private bool busy;

    private void Awake()
    {
        BitzMagicRewardGateway.TryGetHostedServerUrl(out hostedServerUrl);
        client = BitzLocalServerClient.Shared != null ? BitzLocalServerClient.Shared : GetComponent<BitzLocalServerClient>();
        playerName = !string.IsNullOrWhiteSpace(client.PlayerName)
            ? client.PlayerName
            : BitzLocalServerClient.GetOrCreatePersistentPlayerName();
        serverUrlInput = !string.IsNullOrWhiteSpace(BitzLocalServerClient.GetServerUrlOverride())
            ? BitzLocalServerClient.GetServerUrlOverride()
            : client.ActiveBaseUrl ?? "";
        mapId = Guid.NewGuid().ToString();
        startRequestId = Guid.NewGuid().ToString();
        prepareRequestId = Guid.NewGuid().ToString();
    }

    private void OnDestroy()
    {
        hostedGateway?.Dispose();
        hostedGateway = null;
    }

    private void OnGUI()
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (!BitzDebugOverlay.Visible) return;

        if (!string.IsNullOrEmpty(hostedServerUrl))
        {
            DrawHostedPanel();
            return;
        }

        if (client == null) client = BitzLocalServerClient.Shared ?? GetComponent<BitzLocalServerClient>();
        if (client == null) return;

        GUILayout.BeginArea(new Rect(12, 12, 420, 410), GUI.skin.box);
        var livesText = client.LastKnownLives.HasValue
            ? $" | Lives: {client.LastKnownLives.Value}/{client.LastKnownMaxLives ?? 0}"
            : "";
        GUILayout.Label($"Bitz-Server ({client.State}{livesText})");
        GUILayout.Label($"URL: {client.ActiveBaseUrl ?? "(unconfigured)"}");

        GUILayout.BeginHorizontal();
        serverUrlInput = GUILayout.TextField(serverUrlInput ?? "", 128);
        if (GUILayout.Button("Save URL", GUILayout.Width(80)))
        {
            BitzLocalServerClient.SetServerUrlOverride(serverUrlInput);
            message = "Updated server URL override and reconnecting.";
        }
        GUILayout.EndHorizontal();

        playerName = GUILayout.TextField(playerName ?? "", 32);
        GUI.enabled = !busy;
        if (GUILayout.Button("Connect / Reconnect"))
        {
            busy = true;
            client.SignIn(playerName, result =>
            {
                if (result.success) { attemptId = null; startRequestId = Guid.NewGuid().ToString(); prepareRequestId = Guid.NewGuid().ToString(); }
                ShowResult(result);
            });
        }
        GUI.enabled = !busy && client.IsSignedIn;
        if (GUILayout.Button("Refresh lives")) { busy = true; client.GetState(ShowResult); }
        if (GUILayout.Button("Simulate song start (spend 1 life)"))
        {
            busy = true;
            client.StartSong(mapId, startRequestId, result =>
            {
                if (result.success) startRequestId = Guid.NewGuid().ToString();
                ShowResult(result);
            });
        }
        if (GUILayout.Button("Prepare simulated revive"))
        {
            busy = true;
            client.PrepareSimulatedRevive(prepareRequestId, result =>
            {
                if (result.success) { attemptId = result.attemptId; prepareRequestId = Guid.NewGuid().ToString(); }
                ShowResult(result);
            });
        }
        GUI.enabled = !busy && client.IsSignedIn && !string.IsNullOrEmpty(attemptId);
        if (GUILayout.Button("Grant simulated revive (no ad)"))
        { busy = true; client.GrantSimulatedRevive(attemptId, ShowResult); }
        GUI.enabled = true;
        GUILayout.Label(string.IsNullOrEmpty(client.LastError) ? message : client.LastError);
        GUILayout.EndArea();
#endif
    }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
    private void DrawHostedPanel()
    {
        if (hostedGateway == null) hostedGateway = BitzMagicRewardGateway.CreateIfConfigured();
        if (!hostedInitialFetched && hostedGateway != null && !busy)
        {
            hostedInitialFetched = true;
            RefreshHostedLivesAsync();
        }

        GUILayout.BeginArea(new Rect(12, 12, 420, 410), GUI.skin.box);
        var healthLabel = BitzAds.IsGameServerOnline ? "Online" : "Offline";
        var livesText = hostedLives.HasValue ? $" | Lives: {hostedLives.Value}" : "";
        GUILayout.Label($"Bitz-Server Hosted ({healthLabel}{livesText})");
        GUILayout.Label($"URL: {hostedServerUrl}");
        GUILayout.Label("Mode: Production gRPC + S2S (/mgads/reward)");
        var pid = hostedGateway?.CurrentPlayerId;
        var pidShort = !string.IsNullOrEmpty(pid) && pid.Length >= 8 ? pid.Substring(0, 8) + "..." : "(none)";
        GUILayout.Label($"Player ID: {pidShort} (DeviceHash)");

        GUILayout.Space(6);
        GUI.enabled = !busy && hostedGateway != null;
        if (GUILayout.Button("Refresh lives (gRPC)")) RefreshHostedLivesAsync();
        if (GUILayout.Button("Spend 1 life (test gRPC)")) SpendHostedLifeAsync();
        if (GUILayout.Button("Clear local pending revive state"))
        {
            BitzRewardedReviveProvider.ClearLocalPendingState(hostedGateway.CurrentPlayerId);
            hostedMessage = "Cleared local pending revive keys. Next death starts fresh.";
        }
        GUI.enabled = true;

        GUILayout.Space(6);
        GUILayout.Label("Config source: Resources/BitzRewardServerConfig.json");
        GUILayout.Label(hostedMessage);
        GUILayout.EndArea();
    }

    private async void RefreshHostedLivesAsync()
    {
        if (busy || hostedGateway == null) return;
        busy = true;
        hostedMessage = "Querying GetLivesAsync via gRPC...";
        try
        {
            var reply = await hostedGateway.GetLivesAsync();
            if (this == null) return;
            if (reply?.Code == "Ok" && reply.Lives.HasValue)
            {
                hostedLives = reply.Lives.Value;
                hostedMessage = $"GetLivesAsync OK -> Lives: {reply.Lives.Value}";
            }
            else
            {
                hostedMessage = $"GetLivesAsync -> {reply?.Code ?? "null"}: {reply?.Message ?? hostedGateway.LastConnectionError}";
            }
        }
        catch (Exception e)
        {
            if (this != null) hostedMessage = "GetLivesAsync error: " + e.Message;
        }
        finally { busy = false; }
    }

    private async void SpendHostedLifeAsync()
    {
        if (busy || hostedGateway == null) return;
        busy = true;
        hostedMessage = "Calling StartAsync (spend 1 life) via gRPC...";
        try
        {
            var reply = await hostedGateway.SpendLifeAsync(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
            if (this == null) return;
            if (reply?.Lives.HasValue == true) hostedLives = reply.Lives.Value;
            hostedMessage = $"StartAsync -> {reply?.Code ?? "null"} (Lives: {reply?.Lives?.ToString() ?? "?"})";
        }
        catch (Exception e)
        {
            if (this != null) hostedMessage = "StartAsync error: " + e.Message;
        }
        finally { busy = false; }
    }
#endif

    private void ShowResult(BitzLocalServerClient.Result result)
    {
        busy = false;
        message = result.success ? $"{result.message} Lives: {result.lives}/{result.maxLives}." : $"{result.code}: {result.message}";
    }
}
