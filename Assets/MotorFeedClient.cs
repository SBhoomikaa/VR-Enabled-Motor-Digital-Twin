using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

// Connects to the Python feed server and passes each message on.
//   "readings" -> MotorState of the motor named in the message (fault, speed, loaded, temperature)
//   "shake"    -> MotorShaker  (accelerometer values)
//   "audio"    -> MotorSoundPlayer (microphone sound)
//   window     -> MotorModelRunner (raw sensor window for the model, sent as binary with the motor id;
//                 the older base64 text form is still understood)
// Network work AND the heavy unpacking (reading the JSON, decoding the base64 windows and sound)
// happen on a background thread. The main thread only gets ready-made messages from a queue,
// so big model windows can no longer hold up drawing or the sound.
// (Unity only lets the main thread touch scene objects, so the last step stays there.)
// If the server is not running or drops, it keeps retrying.
public class MotorFeedClient : MonoBehaviour
{
    [Header("Server")]
    public string url = "ws://127.0.0.1:8765";
    [Tooltip("Seconds to wait before trying to connect again")]
    public float retrySeconds = 2f;

    [Header("Whose sound to play (MotorSelection sets this to the selected motor)")]
    public int soundMotorId = 1;

    [Header("Targets (found automatically if empty)")]
    public MotorSoundPlayer soundPlayer;
    public MotorModelRunner modelRunner;

    // One message, already unpacked on the background thread.
    class Msg
    {
        public int id;
        public string type;
        public JObject j;          // readings and shake (small)
        public float[] window;     // model window, already decoded
        public float[] audio;      // sound, already decoded (only for the motor being listened to)
        public int audioRate;
    }

    readonly ConcurrentQueue<Msg> inbox = new ConcurrentQueue<Msg>();
    CancellationTokenSource cts;
    volatile bool connected;
    volatile string lastError;
    bool wasConnected;

    void OnEnable()
    {
        cts = new CancellationTokenSource();
        var token = cts.Token;
        Task.Run(() => RunAsync(token));
    }

    void OnDisable()
    {
        if (cts != null) cts.Cancel();
    }

    void Start()
    {
        if (soundPlayer == null) soundPlayer = FindFirstObjectByType<MotorSoundPlayer>();
        if (modelRunner == null) modelRunner = FindFirstObjectByType<MotorModelRunner>();
    }

    async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using (var ws = new ClientWebSocket())
            {
                try
                {
                    await ws.ConnectAsync(new Uri(url), ct);
                    connected = true;
                    await ReceiveLoop(ws, ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception e) { lastError = e.Message; }
                finally { connected = false; }
            }

            try { await Task.Delay(TimeSpan.FromSeconds(retrySeconds), ct); }
            catch (OperationCanceledException) { }
        }
    }

    async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16384];
        var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                    return;
                }
                ms.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);

            var msg = r.MessageType == WebSocketMessageType.Binary
                ? UnpackWindow(ms.GetBuffer(), (int)ms.Length)                     // model window, raw bytes
                : Unpack(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));   // everything else, text
            if (msg != null) inbox.Enqueue(msg);
        }
    }

    void Update()
    {
        if (connected != wasConnected)
        {
            wasConnected = connected;
            if (connected) Debug.Log("MotorFeedClient: connected to " + url);
            else Debug.Log("MotorFeedClient: not connected, retrying every " + retrySeconds + " s"
                           + (string.IsNullOrEmpty(lastError) ? "" : " (" + lastError + ")"));
        }

        while (inbox.TryDequeue(out var msg))
            Apply(msg);
    }

    static bool IsNumber(JToken t)
    {
        return t != null && (t.Type == JTokenType.Float || t.Type == JTokenType.Integer);
    }

    // Runs on the BACKGROUND thread: reads the JSON and decodes the big parts.
    // It must not touch any scene object.
    Msg Unpack(string text)
    {
        JObject j;
        try { j = JObject.Parse(text); }
        catch (Exception) { Debug.LogWarning("MotorFeedClient: could not read a message"); return null; }

        try
        {
            var m = new Msg
            {
                // A message without an id belongs to motor 1, so the old one-motor server still works.
                id = IsNumber(j["motor"]) ? (int)j["motor"] : 1,
                type = (string)j["type"]
            };

            if (m.type == "window")
            {
                m.window = DecodeWindow((string)j["data"]);
                if (m.window == null) return null;
            }
            else if (m.type == "audio")
            {
                // only decode the sound we are going to play
                if (m.id == soundMotorId) m.audio = DecodeAudio(j, out m.audioRate);
            }
            else
            {
                m.j = j;   // readings and shake are small; the main thread reads them
            }
            return m;
        }
        catch (Exception e)
        {
            Debug.LogWarning("MotorFeedClient: bad message (" + e.Message + ")");
            return null;
        }
    }

    // A model window sent as raw bytes (background thread):
    //   "WIN1", motor id (4-byte int, little-endian), then 4 x 21000 float32, channel by channel.
    Msg UnpackWindow(byte[] bytes, int length)
    {
        const int header = 8;
        int expected = MotorModelRunner.Channels * MotorModelRunner.Samples;
        if (length < header || bytes[0] != 'W' || bytes[1] != 'I' || bytes[2] != 'N' || bytes[3] != '1')
        {
            Debug.LogWarning("MotorFeedClient: unknown binary message");
            return null;
        }
        int count = (length - header) / 4;
        if (count != expected)
        {
            Debug.LogWarning("MotorFeedClient: window has " + count + " values, expected " + expected);
            return null;
        }
        var window = new float[count];
        Buffer.BlockCopy(bytes, header, window, 0, count * 4);
        return new Msg { id = BitConverter.ToInt32(bytes, 4), type = "window", window = window };
    }

    // Runs on the MAIN thread: hands each message to the right motor.
    void Apply(Msg m)
    {
        var st = MotorState.Find(m.id);
        if (st == null) return;          // no motor with that id in the scene
        st.MarkAlive();                  // any message counts as live

        try
        {
            if (m.type == "shake") ApplyShake(m.j, st);
            else if (m.type == "audio")
            {
                if (soundPlayer != null && m.audio != null && m.id == soundMotorId)
                    soundPlayer.Push(m.audioRate, m.audio);
            }
            else if (m.type == "window")
            {
                if (modelRunner != null) modelRunner.Push(m.id, m.window);
            }
            else ApplyReadings(m.j, st);
        }
        catch (Exception e)
        {
            Debug.LogWarning("MotorFeedClient: bad message (" + e.Message + ")");
        }
    }

    void ApplyReadings(JObject j, MotorState state)
    {
        if (state == null) return;

        var fault = j["fault"];
        if (fault != null && fault.Type == JTokenType.String) state.SetFault((string)fault);

        var speed = j["speed_hz"];
        if (IsNumber(speed)) state.SetSpeed((float)speed);

        var loaded = j["loaded"];
        if (loaded != null && loaded.Type == JTokenType.Boolean) state.SetLoaded((bool)loaded);

        var temp = j["temperature_c"];
        if (IsNumber(temp)) state.SetTemperature((float)temp);

        if (fault != null && fault.Type == JTokenType.String && !state.modelControlsFault)
            state.SetFault((string)fault);
    }

    void ApplyShake(JObject j, MotorState state)
    {
        var unit = state.GetComponentInParent<MotorUnit>();
        var shaker = unit != null ? unit.GetComponentInChildren<MotorShaker>(true) : null;
        if (shaker == null) return;
        var x = j["x"]?.ToObject<float[]>();
        var y = j["y"]?.ToObject<float[]>();
        var z = j["z"]?.ToObject<float[]>();
        if (x == null || y == null || z == null) return;
        float rate = IsNumber(j["rate"]) ? (float)j["rate"] : 100f;
        shaker.Push(rate, x, y, z);
    }

    // 16-bit little-endian sound, turned into numbers between -1 and 1 (background thread)
    static float[] DecodeAudio(JObject j, out int rate)
    {
        rate = IsNumber(j["rate"]) ? (int)j["rate"] : 16000;
        string b64 = (string)j["pcm16"];
        if (string.IsNullOrEmpty(b64)) return null;

        byte[] bytes = Convert.FromBase64String(b64);
        int n = bytes.Length / 2;
        var samples = new float[n];
        for (int i = 0; i < n; i++)
        {
            short v = (short)(bytes[2 * i] | (bytes[2 * i + 1] << 8));
            samples[i] = v / 32768f;
        }
        return samples;
    }

    // One window of raw sensor values for the model (background thread):
    // {"type":"window","motor":3,"data":"<base64 of 4 x 21000 float32, little-endian, channel by channel>"}
    static float[] DecodeWindow(string b64)
    {
        if (string.IsNullOrEmpty(b64)) return null;
        byte[] bytes = Convert.FromBase64String(b64);
        int count = bytes.Length / 4;
        if (count != MotorModelRunner.Channels * MotorModelRunner.Samples)
        {
            Debug.LogWarning("MotorFeedClient: window has " + count + " values, expected "
                             + MotorModelRunner.Channels * MotorModelRunner.Samples);
            return null;
        }
        var window = new float[count];
        Buffer.BlockCopy(bytes, 0, window, 0, bytes.Length);
        return window;
    }
}