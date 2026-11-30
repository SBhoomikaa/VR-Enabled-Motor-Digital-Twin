using System.Collections.Generic;
using UnityEngine;

// The always-on list in the top-left corner: one row per motor.
// Each row shows the motor id, its fault and the model's confidence, and a colour strip
// in the same colour the fault has on the motor (from fault_map.json), or grey with no data.
// With more motors than fit, the list scrolls.
// Clicking a row goes into that motor's unit (camera, info panel, readout and sound move to it).
// Put this on Motor_state, next to Motor Selection.
public class MotorInspector : MonoBehaviour
{
    public bool show = true;
    [Range(0.15f, 0.5f)]
    [Tooltip("List width as a fraction of the screen width")]
    public float widthFraction = 0.2f;
    [Min(1)]
    [Tooltip("Rows shown at once; more motors than this and the list scrolls")]
    public int visibleRows = 3;

    // Where the list is on screen, so Hide can ignore clicks and drags on it.
    static Rect area;
    static bool visible;
    public static bool IsOver(Vector2 guiPosition) => visible && area.Contains(guiPosition);

    static readonly Color Grey = new Color(0.45f, 0.45f, 0.48f);

    // Colours used in the list instead of the fault_map.json colour.
    // V-U and F-B share the same lime there, so V-U gets red here to tell them apart.
    static readonly Dictionary<string, Color> ListColors = new Dictionary<string, Color>
    {
        { "V-U", new Color(1f, 0.18f, 0.18f) },   // #FF2E2E
    };

    // Each motor's Hide script, which knows the colour its current fault is painted in.
    static readonly Dictionary<MotorState, FaultVisualizer> hides = new Dictionary<MotorState, FaultVisualizer>();

    MotorModelRunner runner;
    GUIStyle rowStyle, headStyle, boxStyle;
    readonly List<MotorState> sorted = new List<MotorState>();
    Vector2 scroll;

    void Start()
    {
        runner = FindFirstObjectByType<MotorModelRunner>();
        // Each motor used to draw its own "no live data" tag in the same corner.
        // The list shows it per row now, so those tags are switched off.
        foreach (var s in MotorState.All) s.showTag = false;
    }

    void OnGUI()
    {
        visible = false;
        if (!show) return;

        int size = Mathf.Max(12, Mathf.RoundToInt(Screen.height * 0.02f));
        if (rowStyle == null)
        {
            rowStyle = new GUIStyle(GUI.skin.label) { richText = true, alignment = TextAnchor.MiddleLeft, wordWrap = false };
            headStyle = new GUIStyle(GUI.skin.label) { richText = true, alignment = TextAnchor.MiddleLeft };
            boxStyle = new GUIStyle(GUI.skin.box);
        }
        rowStyle.fontSize = size;
        headStyle.fontSize = size;

        sorted.Clear();
        sorted.AddRange(MotorState.All);
        sorted.Sort((a, b) => a.motorId.CompareTo(b.motorId));

        int healthy = 0, faulty = 0;
        foreach (var s in sorted)
        {
            if (!s.HasFault) continue;
            if (s.fault == "H-H") healthy++; else faulty++;
        }

        float margin = 10f;
        float headH = size * 1.9f;
        float rowH = size * 1.9f;
        float w = Mathf.Max(size * 12f, Screen.width * widthFraction);
        int shown = Mathf.Min(sorted.Count, visibleRows);
        area = new Rect(margin, margin, w, headH + rowH * shown + 6f);
        visible = true;

        GUI.Box(area, GUIContent.none, boxStyle);

        // Top line: how many are healthy or faulty, and how long the model took last time.
        string head = "<b>" + healthy + " healthy, " + faulty + " faulty</b>";
        if (runner != null && runner.windowsRun > 0)
        {
            head += "    round " + runner.lastRunMilliseconds.ToString("0") + " ms";
            if (runner.missedDeadlines > 0) head += "  <color=#ff8a80>" + runner.missedDeadlines + " late</color>";
        }
        GUI.Label(new Rect(area.x + 8f, area.y + 2f, w - 16f, headH), head, headStyle);

        // The rows sit inside a scroll area. It only gets a scroll bar when there are more rows than fit.
        bool scrolls = sorted.Count > visibleRows;
        float barW = scrolls ? GUI.skin.verticalScrollbar.fixedWidth + 4f : 0f;
        var outer = new Rect(area.x + 4f, area.y + headH, w - 8f, rowH * shown);
        var inner = new Rect(0f, 0f, outer.width - barW, rowH * sorted.Count);
        scroll = GUI.BeginScrollView(outer, scroll, inner, false, false);

        int selected = MotorSelection.Instance != null ? MotorSelection.Instance.selectedId : -1;
        float y = 0f;
        foreach (var s in sorted)
        {
            var row = new Rect(0f, y, inner.width, rowH - 3f);
            if (s.motorId == selected) Fill(row, new Color(1f, 1f, 1f, 0.15f));
            Fill(new Rect(row.x, row.y, size * 0.4f, row.height), ColorFor(s));

            var textRect = new Rect(row.x + size * 0.8f, row.y, row.width - size * 0.8f, row.height);
            if (GUI.Button(textRect, RowText(s), rowStyle))
            {
                if (PlantViewer.Instance != null) PlantViewer.Instance.Enter(s.motorId);   // go into that unit
                else if (MotorSelection.Instance != null) MotorSelection.Instance.Select(s.motorId);
            }

            y += rowH;
        }

        GUI.EndScrollView();
    }

    // The same colour the motor's faulty parts are painted in, or grey when there is no data.
    // The door panels use this too, so the list and the doors always agree.
    public static Color ColorFor(MotorState s)
    {
        if (!s.IsLive || !s.HasFault) return Grey;
        if (!hides.TryGetValue(s, out var hide) || hide == null)
        {
            var unit = s.GetComponentInParent<MotorUnit>();
            hide = unit != null ? unit.GetComponentInChildren<FaultVisualizer>(true) : null;
            hides[s] = hide;
        }
        if (hide == null || string.IsNullOrEmpty(hide.ShownCode)) return Grey;
        if (ListColors.TryGetValue(hide.ShownCode, out var own)) return own;
        var c = hide.FaultColor;
        c.a = 1f;
        return c;
    }

    static string RowText(MotorState s)
    {
        string fault = s.HasFault ? (s.fault == "H-H" ? "Healthy" : s.fault) : "--";
        if (s.HasFault && s.ModelActive) fault += " (" + Mathf.RoundToInt(s.confidence * 100f) + "%)";
        if (!s.IsLive) fault += "  <color=#ff8a80>no data</color>";
        return "<b>Motor " + s.motorId + "</b>    " + fault;
    }

    static void Fill(Rect r, Color c)
    {
        var old = GUI.color;
        GUI.color = c;
        GUI.DrawTexture(r, Texture2D.whiteTexture);
        GUI.color = old;
    }
}