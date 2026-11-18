using CombatAssistant.Core;
using CombatAssistant.Presentation;
using UnityEngine;

namespace CombatAssistant.Valheim;

// UI language follows the game: Italian when Valheim is in Italian, English otherwise.
internal static class Ui
{
    private static float nextCheck = -1;
    public static bool Italian { get; private set; }

    public static void Refresh()
    {
        if (Time.unscaledTime < nextCheck) return;
        nextCheck = Time.unscaledTime + 2f;
        try { Italian = Localization.instance?.GetSelectedLanguage() == "Italian"; }
        catch (Exception) { Italian = false; }
    }

    public static string T(string italian, string english) => Italian ? italian : english;
}

// What the panel needs, computed by the plugin; the GUI only lays it out.
internal sealed record PanelData(OverlayView View, string Hint, IReadOnlyList<string> Details, string ToggleKey, string EditKey);

// Compact 3-line panel (status, features, hint). Edit mode (F9) adds keys, hotbar potions and calibration.
// Only characters present in Unity's default font are used.
internal sealed class OverlayGui
{
    private GUIStyle? box, title, label, small, right;
    private Texture2D? background;
    private static readonly Color Ink = new(0.93f, 0.89f, 0.80f), Muted = new(0.70f, 0.67f, 0.60f),
        Green = new(0.60f, 0.85f, 0.55f), Amber = new(0.95f, 0.75f, 0.40f), Gold = new(0.86f, 0.74f, 0.50f), Red = new(0.95f, 0.50f, 0.45f);

    private void EnsureStyles()
    {
        if (box is not null) return;
        background = new Texture2D(1, 1);
        background.SetPixel(0, 0, new Color(0.08f, 0.09f, 0.09f, 0.78f));
        background.Apply();
        box = new GUIStyle(GUI.skin.box) { padding = new RectOffset(10, 10, 6, 6) };
        box.normal.background = background;
        title = new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold };
        title.normal.textColor = Gold;
        label = new GUIStyle(GUI.skin.label) { fontSize = 12 };
        label.normal.textColor = Ink;
        small = new GUIStyle(GUI.skin.label) { fontSize = 11, wordWrap = true };
        small.normal.textColor = Muted;
        right = new GUIStyle(label) { alignment = TextAnchor.MiddleRight, fontStyle = FontStyle.Bold };
    }

    private static (string Text, Color Color) Service(OverlayView v) => v.Service switch
    {
        ServiceStatus.Active when v.DryRun => (Ui.T("PROVA", "TEST"), Amber),
        ServiceStatus.Active => ("ON", Green),
        ServiceStatus.Suspended => (Ui.T("PAUSA", "PAUSED"), Amber),
        ServiceStatus.Disabled => ("OFF", Muted),
        _ => (Ui.T("N/D", "N/A"), Red)
    };

    private static (string Text, Color Color) Feature(FeatureStatus s) => s switch
    {
        FeatureStatus.Disabled => ("OFF", Muted),
        FeatureStatus.Unavailable => ("--", Muted),
        FeatureStatus.Suspended => (Ui.T("pausa", "paused"), Amber),
        FeatureStatus.DryRun => (Ui.T("prova", "test"), Amber),
        _ => ("ON", Green)
    };

    private static string Potion(PotionView v) => v.Status switch
    {
        PotionStatus.NotDetected => Ui.T("nessuna", "none"),
        PotionStatus.Ready => $"{v.UsableCount} " + Ui.T("pronte", "ready"),
        PotionStatus.Cooldown => $"{v.DetectedCount} · cooldown",
        PotionStatus.Unavailable => $"{v.DetectedCount} · " + Ui.T("non ora", "not now"),
        _ => "?"
    };

    public void Draw(PanelData d)
    {
        var v = d.View;
        if (!v.Visible) return;
        EnsureStyles();
        float w = 270, lineH = 18;
        int lines = 3 + (v.Interactive ? 5 + d.Details.Count : 0);
        float h = 14 + lines * lineH + (v.Interactive ? 10 : 0);
        GUILayout.BeginArea(new Rect(Screen.width - w - 20, Screen.height * 0.30f, w, h), box);

        var (svc, svcColor) = Service(v);
        Row("Combat Assistant", title!, svc, svcColor);

        GUILayout.BeginHorizontal();
        Pair(Ui.T("Schivata", "Dodge"), Feature(v.Dodge));
        GUILayout.FlexibleSpace();
        Pair(Ui.T("Pozioni", "Potions"), Feature(v.Potions));
        GUILayout.EndHorizontal();

        GUILayout.Label(d.Hint, small);

        if (v.Interactive)
        {
            GUILayout.Space(6);
            string keys = $"F10 {Ui.T("schivata", "dodge")} · F11 {Ui.T("pozioni", "potions")} · "
                + $"F7 {Ui.T("prova", "test mode")} · {d.EditKey} {Ui.T("chiudi", "close")}";
            GUILayout.Label(keys, small);
            GUILayout.Label($"{d.ToggleKey}: on/off · {Ui.T("Alt tenuto: pausa", "hold Alt: pause")}", small);
            Row(Ui.T("Pozioni HP", "HP potions"), label!, Potion(v.Health), Ink);
            Row(Ui.T("Pozioni stamina", "Stamina potions"), label!, Potion(v.Stamina), Ink);
            GUILayout.Label(Ui.T("Calibrazione", "Calibration"), title);
            foreach (var line in d.Details) GUILayout.Label(line, small);
        }
        GUILayout.EndArea();
    }

    private void Row(string name, GUIStyle style, string value, Color color)
    {
        GUILayout.BeginHorizontal();
        GUILayout.Label(name, style);
        var prev = right!.normal.textColor;
        right.normal.textColor = color;
        GUILayout.Label(value, right);
        right.normal.textColor = prev;
        GUILayout.EndHorizontal();
    }

    private void Pair(string name, (string Text, Color Color) value)
    {
        GUILayout.Label(name, label);
        var prev = right!.normal.textColor;
        right.normal.textColor = value.Color;
        GUILayout.Label(value.Text, right, GUILayout.ExpandWidth(false));
        right.normal.textColor = prev;
    }

    public void Dispose() { if (background != null) UnityEngine.Object.Destroy(background); }
}
