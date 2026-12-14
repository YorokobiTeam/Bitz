using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Toggles the hidden Demo Inspector HUD.
/// Open/close via F1 (desktop), 4-finger tap (touch), 3 quick taps in the top-left corner (over the Bitz logo,
/// clear of the top-right Account Switcher stripe), or by calling BitzDebugOverlay.Toggle() from UI.
/// </summary>
public sealed class BitzDebugOverlay : MonoBehaviour
{
    private const float CornerTapWindowSeconds = 1.5f;
    private const int CornerTapThreshold = 3;

    private int cornerTapCount;
    private float firstCornerTapTime;

    public static bool Visible { get; private set; }

    public static void Toggle() => Visible = !Visible;
    public static void SetVisible(bool visible) => Visible = visible;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Create()
    {
        var go = new GameObject("Bitz Debug Overlay");
        DontDestroyOnLoad(go);
        go.AddComponent<BitzDebugOverlay>();
    }

    private void Update()
    {
        var kb = Keyboard.current;
        if (kb != null && kb.f1Key.wasPressedThisFrame)
        {
            Toggle();
            return;
        }

        // Discreet 3-tap hotspot in top-left 15% corner (over Bitz logo; clear of top-right Account Switcher).
        var pointer = Pointer.current;
        if (pointer != null && pointer.press.wasPressedThisFrame)
        {
            var pos = pointer.position.ReadValue();
            if (pos.x <= Screen.width * 0.15f && pos.y >= Screen.height * 0.85f)
            {
                var now = Time.unscaledTime;
                if (cornerTapCount == 0 || now - firstCornerTapTime > CornerTapWindowSeconds)
                {
                    cornerTapCount = 1;
                    firstCornerTapTime = now;
                }
                else
                {
                    cornerTapCount++;
                    if (cornerTapCount >= CornerTapThreshold)
                    {
                        cornerTapCount = 0;
                        Toggle();
                        return;
                    }
                }
            }
            else
            {
                cornerTapCount = 0;
            }
        }

        var ts = Touchscreen.current;
        if (ts == null) return;
        int down = 0;
        bool began = false;
        foreach (var t in ts.touches)
        {
            if (t.press.isPressed) down++;
            if (t.press.wasPressedThisFrame) began = true;
        }
        if (down >= 4 && began) Toggle();
    }
}
