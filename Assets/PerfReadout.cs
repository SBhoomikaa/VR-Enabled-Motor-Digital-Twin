using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Profiling;

// A small readout in the bottom-left corner: frame rate, frame time, the worst frame lately
// (that is where stutter shows), and memory. Once a second it can also write a line to
// Measurements/frames.csv, so drawing slowdowns can be told apart from feed or model slowdowns.
// Put this on Motor_state.
public class PerfReadout : MonoBehaviour
{
    public bool show = true;
    public bool logToCsv = true;
    [Tooltip("File inside the project folder (next to Assets)")]
    public string csvFile = "Measurements/frames.csv";

    [Tooltip("Frames slower than this count as a hitch (milliseconds). 33 ms = slower than 30 fps.")]
    public float hitchMs = 33f;

    readonly Queue<float> recent = new Queue<float>();   // frame times over the last 2 seconds
    float sum, secondTimer;
    int framesThisSecond, hitchesThisSecond;
    float fps, avgMs, worstMs, allocMb, monoMb;
    int hitches;
    GUIStyle style;
    StreamWriter csv;
    MotorModelRunner runner;

    void Start()
    {
        runner = FindFirstObjectByType<MotorModelRunner>();
    }

    void OnDestroy()
    {
        if (csv != null) { csv.Flush(); csv.Dispose(); }
    }

    void Update()
    {
        float ms = Time.unscaledDeltaTime * 1000f;
        recent.Enqueue(ms);
        sum += ms;
        while (sum > 2000f && recent.Count > 1) sum -= recent.Dequeue();

        framesThisSecond++;
        if (ms > hitchMs) { hitches++; hitchesThisSecond++; }

        secondTimer += Time.unscaledDeltaTime;
        if (secondTimer >= 1f)
        {
            fps = framesThisSecond / secondTimer;
            avgMs = secondTimer * 1000f / framesThisSecond;
            worstMs = 0f;
            foreach (var f in recent) worstMs = Mathf.Max(worstMs, f);
            allocMb = Profiler.GetTotalAllocatedMemoryLong() / (1024f * 1024f);
            monoMb = System.GC.GetTotalMemory(false) / (1024f * 1024f);
            Log();
            secondTimer = 0f;
            framesThisSecond = 0;
            hitchesThisSecond = 0;
        }
    }

    void Log()
    {
        if (!logToCsv) return;
        try
        {
            if (csv == null)
            {
                string path = Path.Combine(Path.GetDirectoryName(Application.dataPath), csvFile);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                bool isNew = !File.Exists(path);
                csv = new StreamWriter(path, true);
                if (isNew) csv.WriteLine("time_s,motors,fps,avg_frame_ms,worst_frame_ms_2s,hitches_this_s,allocated_mb,mono_mb,model_mode,frame_budget_ms");
                Debug.Log("PerfReadout: logging frames to " + path);
            }
            csv.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:0.0},{1},{2:0.0},{3:0.00},{4:0.00},{5},{6:0.0},{7:0.0},{8},{9:0.0}",
                Time.realtimeSinceStartup, MotorState.All.Count, fps, avgMs, worstMs, hitchesThisSecond,
                allocMb, monoMb, runner != null ? runner.mode.ToString() : "-", runner != null ? runner.frameBudgetMs : 0f));
            csv.Flush();
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("PerfReadout: could not write the csv (" + e.Message + ")");
            logToCsv = false;
        }
    }

    void OnGUI()
    {
        if (!show) return;
        int size = Mathf.Max(11, Mathf.RoundToInt(Screen.height * 0.018f));
        if (style == null) style = new GUIStyle(GUI.skin.box) { alignment = TextAnchor.UpperLeft, richText = true };
        style.fontSize = size;

        string worstColor = worstMs > hitchMs ? "#ff8a80" : "#ffffff";
        string text =
            "<b>" + fps.ToString("0") + " fps</b>   " + avgMs.ToString("0.0") + " ms/frame\n" +
            "worst (2 s): <color=" + worstColor + ">" + worstMs.ToString("0") + " ms</color>   hitches: " + hitches + "\n" +
            "memory: " + allocMb.ToString("0") + " MB  (scripts " + monoMb.ToString("0") + " MB)\n" +
            "motors: " + MotorState.All.Count;
        if (runner != null)
            text += "   model: " + runner.mode + (runner.frameBudgetMs > 0f ? ", " + runner.frameBudgetMs.ToString("0.#") + " ms/frame" : ", all at once");

        float w = size * 19f, h = size * 5.6f;
        GUI.Box(new Rect(10f, Screen.height - h - 10f, w, h), text, style);
    }
}