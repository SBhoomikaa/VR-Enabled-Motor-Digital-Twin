using UnityEngine;
using UnityEngine.InputSystem;   // this project uses the new Input System

// The two camera modes.
//
// Walking (in the corridor):
//   W / Up arrow      next pair of doors
//   S / Down arrow    previous pair of doors
//   A / Left arrow    turn to the door on the left   (press again the other way, or Esc, to face down the corridor)
//   D / Right arrow   turn to the door on the right
//   Enter, E, or a click on a door   go into that unit
//   No mouse look: the mouse stays free for the list and the doors.
//
// Orbit (inside a unit):
//   The selected motor's Hide drives the camera as before (orbit, pan, zoom, fault framing).
//   Esc or the "Back to corridor" button returns to the same spot, facing that door.
//
// Only one mode drives the camera at a time, so they never fight.
// Put this on Motor_state (or any always-on object). Assign the Corridor object.
[DefaultExecutionOrder(50)]
public class PlantViewer : MonoBehaviour
{
    public static PlantViewer Instance { get; private set; }

    [Header("Setup")]
    public CorridorBuilder corridor;
    public Camera cam;

    [Header("Walking")]
    [Tooltip("Camera height above the floor")]
    public float eyeHeight = 1.7f;
    [Tooltip("Seconds to glide to the next pair of doors")]
    public float moveSeconds = 0.45f;
    [Tooltip("Seconds for a 90 degree turn (0 = snap)")]
    public float turnSeconds = 0.2f;
    [Tooltip("How far back from a door the camera stands when facing it (0 = middle of the corridor)")]
    public float standBack = 0f;

    [Header("Drawing")]
    [Tooltip("Only draw the inside of the unit you are in. Outside, only the front walls, doors and numbers are drawn. Untick to draw everything (to compare frame rates).")]
    public bool drawOnlyInside = true;

    public bool InOrbit { get; private set; }

    // GUI area of the back button, so Hide ignores clicks on it
    static Rect backRect;
    static bool backVisible;
    public static bool IsOverUI(Vector2 guiPosition) => backVisible && backRect.Contains(guiPosition);

    int stop;          // which pair of doors we stand at
    int facing;        // 0 down the corridor, +1 the left side, -1 the right side
    Vector3 targetPos;
    float targetYaw;
    float yaw;         // current turn, in degrees, in the corridor's own frame
    GUIStyle hintStyle, buttonStyle;
    int enteredId = -1;          // the unit we are inside (orbit mode), -1 in the corridor
    bool drawingReady;
    bool lastDrawOnlyInside;

    void Awake()
    {
        Instance = this;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    void Start()
    {
        if (cam == null) cam = Camera.main;
        if (corridor == null) corridor = FindFirstObjectByType<CorridorBuilder>();
        if (corridor == null) { Debug.LogError("PlantViewer: no CorridorBuilder found."); enabled = false; return; }

        SetOrbit(false);
        stop = 0;
        facing = 0;
        Aim();
        yaw = targetYaw;
        cam.transform.SetPositionAndRotation(targetPos, CorridorRotation(yaw));
    }

    void Update()
    {
        // the rooms build themselves in their own Start, so wait for the first frame before sorting what to draw
        if (!drawingReady || lastDrawOnlyInside != drawOnlyInside)
        {
            drawingReady = true;
            lastDrawOnlyInside = drawOnlyInside;
            ApplyDrawing();
        }

        var kb = Keyboard.current;
        var mouse = Mouse.current;

        if (InOrbit)
        {
            if (kb != null && kb.escapeKey.wasPressedThisFrame) Exit();
            return;
        }

        bool fwd = kb != null && (kb.wKey.wasPressedThisFrame || kb.upArrowKey.wasPressedThisFrame);
        bool back = kb != null && (kb.sKey.wasPressedThisFrame || kb.downArrowKey.wasPressedThisFrame);
        bool left = kb != null && (kb.aKey.wasPressedThisFrame || kb.leftArrowKey.wasPressedThisFrame);
        bool right = kb != null && (kb.dKey.wasPressedThisFrame || kb.rightArrowKey.wasPressedThisFrame);
        bool esc = kb != null && kb.escapeKey.wasPressedThisFrame;
        bool enter = kb != null && (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame || kb.eKey.wasPressedThisFrame);

        if (fwd || back)
        {
            facing = 0;
            stop = Mathf.Clamp(stop + (fwd ? 1 : -1), 0, Mathf.Max(0, corridor.StopCount - 1));
        }
        else if (left)  facing = facing == -1 ? 0 : (UnitAt(stop, +1) != null ? +1 : facing);
        else if (right) facing = facing == +1 ? 0 : (UnitAt(stop, -1) != null ? -1 : facing);
        else if (esc) facing = 0;

        var faced = facing != 0 ? UnitAt(stop, facing) : null;

        if (faced != null && enter)
        {
            Enter(faced.State.motorId);
            return;
        }

        // a click on any door goes into that unit
        if (mouse != null && mouse.leftButton.wasPressedThisFrame && !OverAnyList(mouse))
        {
            var ray = cam.ScreenPointToRay(mouse.position.ReadValue());
            if (Physics.Raycast(ray, out var hit, 200f))
            {
                var env = hit.collider.GetComponentInParent<FactoryEnvironment>();
                var unit = env != null ? env.GetComponentInParent<MotorUnit>() : null;
                if (unit != null && hit.collider.name == "DoorSlab" && unit.State != null)
                {
                    Enter(unit.State.motorId);
                    return;
                }
            }
        }

        // the motor you face becomes the selected one (readout and sound), but the camera stays yours
        if (faced != null && faced.State != null && MotorSelection.Instance != null
            && MotorSelection.Instance.selectedId != faced.State.motorId)
            MotorSelection.Instance.Select(faced.State.motorId);

        // light up the faced door's number panel
        foreach (var u in corridor.Units)
        {
            var env = u.GetComponentInChildren<FactoryEnvironment>(true);
            if (env != null) env.highlighted = (u == faced);
        }

        Aim();
        Glide();
    }

    // ---------- entering and leaving a unit ----------

    public void Enter(int motorId)
    {
        int index = corridor.Units.FindIndex(u => u.State != null && u.State.motorId == motorId);
        if (index >= 0)
        {
            // remember where this unit's door is, so "back" returns there facing it
            stop = corridor.SlotOf(index);
            facing = corridor.SideOf(index) == 0 ? +1 : -1;
        }

        foreach (var u in corridor.Units)
        {
            var env = u.GetComponentInChildren<FactoryEnvironment>(true);
            if (env != null) env.highlighted = false;
        }

        SetOrbit(true);
        enteredId = motorId;
        ApplyDrawing();
        if (MotorSelection.Instance != null) MotorSelection.Instance.Select(motorId);
    }

    public void Exit()
    {
        SetOrbit(false);
        enteredId = -1;
        ApplyDrawing();
        if (MotorSelection.Instance != null) MotorSelection.Instance.Select(MotorSelection.Instance.selectedId);
        // keep the camera where it is and glide from there back to the door
        yaw = CorridorYawOf(cam.transform.rotation);
        Aim();
    }

    void SetOrbit(bool on)
    {
        InOrbit = on;
        if (MotorSelection.Instance != null) MotorSelection.Instance.cameraFollowsSelection = on;
        var callout = FindFirstObjectByType<FaultCallout>();
        if (callout != null) callout.showCallout = on;   // the floating info panel only makes sense inside
    }

    // Inside a unit: draw that unit's inside only. In the corridor: draw no insides (the doors are shut anyway).
    void ApplyDrawing()
    {
        if (corridor == null) return;
        foreach (var u in corridor.Units)
        {
            bool inside = u.State != null && u.State.motorId == enteredId;
            u.SetInsideDrawn(!drawOnlyInside || inside);
        }
    }

    // ---------- walking ----------

    MotorUnit UnitAt(int slot, int side)
    {
        if (corridor == null) return null;
        int sideIndex = side == +1 ? 0 : 1;   // the builder's side 0 is the +Z side, which is on the left
        for (int i = 0; i < corridor.Units.Count; i++)
            if (corridor.SlotOf(i) == slot && corridor.SideOf(i) == sideIndex) return corridor.Units[i];
        return null;
    }

    // Works out where the camera should be and which way it should look.
    void Aim()
    {
        var t = corridor.transform;
        float floorY = corridor.FloorY + eyeHeight;
        float x = stop * corridor.Spacing;

        var faced = facing != 0 ? UnitAt(stop, facing) : null;
        if (faced != null)
        {
            var env = faced.GetComponentInChildren<FactoryEnvironment>(true);
            if (env != null) x = t.InverseTransformPoint(env.DoorWorldPosition).x;   // line up with the door
        }

        float z = facing * standBack * -1f;   // step back from the door, towards the other side
        targetPos = t.TransformPoint(new Vector3(x, floorY, z));
        targetYaw = facing == 0 ? 90f : (facing == +1 ? 0f : 180f);   // 90 = down the corridor (+X)
    }

    void Glide()
    {
        float kMove = moveSeconds > 0.001f ? 1f - Mathf.Exp(-Time.deltaTime * 4f / moveSeconds) : 1f;
        float kTurn = turnSeconds > 0.001f ? 1f - Mathf.Exp(-Time.deltaTime * 4f / turnSeconds) : 1f;
        yaw = Mathf.LerpAngle(yaw, targetYaw, kTurn);
        cam.transform.SetPositionAndRotation(
            Vector3.Lerp(cam.transform.position, targetPos, kMove),
            Quaternion.Slerp(cam.transform.rotation, CorridorRotation(yaw), kTurn));
    }

    Quaternion CorridorRotation(float y) => corridor.transform.rotation * Quaternion.Euler(0f, y, 0f);

    float CorridorYawOf(Quaternion world)
    {
        var local = Quaternion.Inverse(corridor.transform.rotation) * world;
        return local.eulerAngles.y;
    }

    static bool OverAnyList(Mouse mouse)
    {
        Vector2 p = mouse.position.ReadValue();
        var gui = new Vector2(p.x, Screen.height - p.y);   // GUI counts from the top, the mouse from the bottom
        return MotorInspector.IsOver(gui) || IsOverUI(gui);
    }

    // ---------- on-screen help and the back button ----------

    void OnGUI()
    {
        int size = Mathf.Max(12, Mathf.RoundToInt(Screen.height * 0.022f));
        if (hintStyle == null)
        {
            hintStyle = new GUIStyle(GUI.skin.box) { alignment = TextAnchor.MiddleCenter, richText = true };
            buttonStyle = new GUIStyle(GUI.skin.button);
        }
        hintStyle.fontSize = size;
        buttonStyle.fontSize = size;

        backVisible = false;
        if (InOrbit)
        {
            float w = size * 11f, h = size * 2.2f;
            backRect = new Rect((Screen.width - w) * 0.5f, 10f, w, h);
            backVisible = true;
            if (GUI.Button(backRect, "Back to corridor (Esc)", buttonStyle)) Exit();
        }
        else
        {
            string text = facing == 0
                ? "W / S  move     A / D  face a door"
                : "Enter or click the door  go in     " + (facing == +1 ? "D" : "A") + " / Esc  face the corridor";
            float w = size * 26f, h = size * 2f;
            GUI.Box(new Rect((Screen.width - w) * 0.5f, Screen.height - h - 10f, w, h), text, hintStyle);
        }
    }
}