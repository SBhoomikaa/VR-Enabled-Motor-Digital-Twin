using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;
using Unity.InferenceEngine;
using Debug = UnityEngine.Debug;

// Runs the fault model for every motor and gives each motor its own answer.
//
// Windows arrive from the feed client with a motor id. Each motor has one slot that keeps only
// its newest window (older ones are dropped, so nothing piles up).
// Every 0.25 s a ROUND starts: it takes the newest window from every motor and runs the model:
//   One By One : a separate model call per motor (the baseline; works with any model file)
//   Batched    : one call with all windows stacked as [N, 4, 21000] -> [N, 8]
//                (needs the model exported with a flexible batch size)
// The model's work is spread over several frames (a few milliseconds per frame), so drawing
// never freezes. Set Frame Budget Ms to 0 to run each round in one go instead (to measure the
// model's own time, or to see the stutter for comparison).
//
// Every round is timed against the 0.25 s deadline and written to Measurements/model_rounds.csv.
//
// Input:  [N, 4, 21000]  channels: Accel 1, Accel 2, Accel 3, Microphone (raw values, nothing removed)
// Output: [N, 8]         chances in this order: H-H, R-U, R-M, B-R, K-A, S-W, V-U, F-B
// Put this on Motor_state and drag the .onnx file into Model Asset.
public class MotorModelRunner : MonoBehaviour
{
    public enum Mode { OneByOne, Batched }

    [Header("Model")]
    public ModelAsset modelAsset;
    public BackendType backend = BackendType.CPU;

    [Header("How to run")]
    public Mode mode = Mode.Batched;
    [Tooltip("Seconds between rounds; also the deadline a round must finish within")]
    public float roundSeconds = 0.25f;
    [Tooltip("Most milliseconds of model work per frame. 0 = run each round in one go (blocks the frame).")]
    public float frameBudgetMs = 4f;

    [Header("Steadiness")]
    [Tooltip("A new fault must win this many rounds in a row before a motor changes. 1 = change at once.")]
    [Min(1)] public int windowsInARow = 2;

    [Header("Measurements")]
    public bool logToCsv = true;
    [Tooltip("File inside the project folder (next to Assets)")]
    public string csvFile = "Measurements/model_rounds.csv";

    [Header("Info (read only)")]
    [Tooltip("Time of the last round, from start to the last answer written")]
    public float lastRunMilliseconds;
    [Tooltip("Main-thread time the last round took away from drawing")]
    public float lastMainThreadMilliseconds;
    public int lastRoundMotors;
    public int lastRoundFrames;
    public int windowsRun;          // rounds finished
    public int missedDeadlines;     // rounds that took longer than roundSeconds

    public const int Channels = 4;
    public const int Samples = 21000;
    const int WindowSize = Channels * Samples;
    static readonly string[] Labels = { "H-H", "R-U", "R-M", "B-R", "K-A", "S-W", "V-U", "F-B" };

    Worker worker;
    bool busy;
    float nextRoundAt;
    float roundStartedAt;

    // newest window per motor, and whether it has been used yet
    readonly Dictionary<int, float[]> slots = new Dictionary<int, float[]>();
    readonly HashSet<int> fresh = new HashSet<int>();

    // per-motor steadiness
    class Steady { public string last, candidate; public int count; }
    readonly Dictionary<int, Steady> steady = new Dictionary<int, Steady>();

    // reused input buffers, one per batch size, so no big arrays are made every round
    readonly Dictionary<int, float[]> batchBuffers = new Dictionary<int, float[]>();
    readonly List<int> roundIds = new List<int>();
    StreamWriter csv;

    void Start()
    {
        if (modelAsset == null)
        {
            Debug.LogWarning("MotorModelRunner: no model asset set");
            return;
        }
        var model = ModelLoader.Load(modelAsset);
        worker = new Worker(model, backend);
    }

    void OnDestroy()
    {
        if (worker != null) worker.Dispose();
        if (csv != null) { csv.Flush(); csv.Dispose(); }
    }

    // Called by MotorFeedClient on the main thread: the newest window for one motor.
    public void Push(int motorId, float[] window)
    {
        if (window == null || window.Length != WindowSize) return;
        slots[motorId] = window;      // replaces an older window that was never used
        fresh.Add(motorId);
    }

    void Update()
    {
        // A round that never finishes means the model threw an error part way (see the Console).
        // The usual cause is Batched mode with a model that only takes one window at a time.
        if (busy && Time.realtimeSinceStartup - roundStartedAt > 5f)
        {
            StopAllCoroutines();
            busy = false;
            if (mode == Mode.Batched)
            {
                Debug.LogWarning("MotorModelRunner: a batched round never finished. Is this the flexible-batch model? Switching to One By One.");
                mode = Mode.OneByOne;
            }
        }

        if (worker == null || busy || Time.time < nextRoundAt || fresh.Count == 0) return;

        // only motors that let the model choose their fault
        roundIds.Clear();
        foreach (int id in fresh)
        {
            var st = MotorState.Find(id);
            if (st != null && st.modelControlsFault) roundIds.Add(id);
        }
        fresh.Clear();
        if (roundIds.Count == 0) return;
        roundIds.Sort();

        nextRoundAt = Time.time + roundSeconds;
        StartCoroutine(RunRound(new List<int>(roundIds)));
    }

    IEnumerator RunRound(List<int> ids)
    {
        busy = true;
        roundStartedAt = Time.realtimeSinceStartup;
        var wall = Stopwatch.StartNew();
        var main = new Stopwatch();        // only counts time spent on the main thread
        int frames = 1;
        int startFrame = Time.frameCount;
        int n = ids.Count;
        var results = new float[n][];

        if (mode == Mode.Batched)
        {
            // stack every motor's window one after another: [N, 4, 21000]
            main.Start();
            if (!batchBuffers.TryGetValue(n, out var buf))
            {
                buf = new float[n * WindowSize];
                batchBuffers[n] = buf;
            }
            for (int i = 0; i < n; i++)
                System.Array.Copy(slots[ids[i]], 0, buf, i * WindowSize, WindowSize);
            var input = new Tensor<float>(new TensorShape(n, Channels, Samples), buf);
            main.Stop();

            float[] probs = null;
            yield return Run(input, main, p => probs = p);
            input.Dispose();

            if (probs != null && probs.Length == n * Labels.Length)
            {
                for (int i = 0; i < n; i++)
                {
                    results[i] = new float[Labels.Length];
                    System.Array.Copy(probs, i * Labels.Length, results[i], 0, Labels.Length);
                }
            }
            else
            {
                Debug.LogWarning("MotorModelRunner: batched call gave " + (probs == null ? 0 : probs.Length)
                    + " values, expected " + n * Labels.Length
                    + ". Is this the flexible-batch model? Switching to One By One.");
                mode = Mode.OneByOne;
            }
        }
        else
        {
            // the baseline: one call per motor, one after another
            for (int i = 0; i < n; i++)
            {
                main.Start();
                var input = new Tensor<float>(new TensorShape(1, Channels, Samples), slots[ids[i]]);
                main.Stop();

                float[] probs = null;
                yield return Run(input, main, p => probs = p);
                input.Dispose();
                if (probs != null && probs.Length == Labels.Length) results[i] = probs;
            }
        }

        // hand each motor its own answer
        main.Start();
        for (int i = 0; i < n; i++)
            if (results[i] != null) Deliver(ids[i], results[i]);
        main.Stop();

        wall.Stop();
        frames = Time.frameCount - startFrame + 1;
        float roundMs = (float)wall.Elapsed.TotalMilliseconds;
        bool late = roundMs > roundSeconds * 1000f;

        lastRunMilliseconds = roundMs;
        lastMainThreadMilliseconds = (float)main.Elapsed.TotalMilliseconds;
        lastRoundMotors = n;
        lastRoundFrames = frames;
        windowsRun++;
        if (late) missedDeadlines++;
        Log(n, roundMs, lastMainThreadMilliseconds, frames, late);

        busy = false;
    }

    // Runs one input through the model. With a frame budget, the layers are run a few at a time
    // and the rest waits for the next frame; the answer is read back without blocking.
    IEnumerator Run(Tensor<float> input, Stopwatch main, System.Action<float[]> done)
    {
        if (frameBudgetMs <= 0f)
        {
            // all in one go: simple, but the frame waits for the whole model
            main.Start();
            worker.Schedule(input);
            var outAll = worker.PeekOutput() as Tensor<float>;
            var probsAll = outAll.DownloadToArray();
            main.Stop();
            done(probsAll);
            yield break;
        }

        var slice = Stopwatch.StartNew();
        main.Start();
        var steps = worker.ScheduleIterable(input);
        bool more = true;
        while (more)
        {
            more = steps.MoveNext();
            if (more && slice.Elapsed.TotalMilliseconds >= frameBudgetMs)
            {
                main.Stop();
                yield return null;          // let Unity draw a frame, carry on next frame
                slice.Restart();
                main.Start();
            }
        }

        var output = worker.PeekOutput() as Tensor<float>;
        output.ReadbackRequest();           // ask for the answer without waiting for it
        main.Stop();

        while (!output.IsReadbackRequestDone())
            yield return null;

        main.Start();
        var probs = output.DownloadToArray();   // ready now, so this does not wait
        main.Stop();
        done(probs);
    }

    void Deliver(int motorId, float[] probs)
    {
        var state = MotorState.Find(motorId);
        if (state == null || !state.modelControlsFault) return;

        int best = 0;
        for (int i = 1; i < probs.Length; i++) if (probs[i] > probs[best]) best = i;
        string code = Labels[best];
        float sure = probs[best];

        if (!steady.TryGetValue(motorId, out var s)) { s = new Steady(); steady[motorId] = s; }

        if (code == s.last)
        {
            s.candidate = null;
            s.count = 0;
            state.SetPrediction(code, sure);
        }
        else
        {
            if (code == s.candidate) s.count++;
            else { s.candidate = code; s.count = 1; }

            if (s.count >= windowsInARow)
            {
                s.candidate = null;
                s.count = 0;
                s.last = code;
                state.SetPrediction(code, sure);
            }
        }
    }

    void Log(int motors, float roundMs, float mainMs, int frames, bool late)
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
                if (isNew) csv.WriteLine("time_s,mode,motors,round_ms,main_thread_ms,frames,frame_budget_ms,late");
                Debug.Log("MotorModelRunner: logging rounds to " + path);
            }
            csv.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0:0.000},{1},{2},{3:0.00},{4:0.00},{5},{6:0.0},{7}",
                Time.realtimeSinceStartup, mode, motors, roundMs, mainMs, frames, frameBudgetMs, late ? 1 : 0));
            if (windowsRun % 20 == 0) csv.Flush();
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("MotorModelRunner: could not write the csv (" + e.Message + ")");
            logToCsv = false;
        }
    }
}