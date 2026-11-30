using UnityEngine;
using UnityEngine.UI;

// Plant-room around ONE motor + pump assembly, built at runtime. Each motor unit has its own.
// Put this on an empty child of MotorUnit (Transform reset to 0), so it is part of the prefab.
// Assign Motor and the 3 marker transforms from the SAME unit.
//
// The room is built in the unit's own space, so a unit can be moved or turned (for example
// 180 degrees for the other side of the corridor) and its room moves and turns with it.
//
// Walls: back, both sides, and a front wall with a doorway and a sliding door facing the corridor.
// The door stays closed unless something opens it (the walking step will, later).
// CorridorBuilder can tell a room to skip one side wall, so two rooms side by side share one wall.
[DefaultExecutionOrder(200)]   // run after MotorScene has built its floor
public class FactoryEnvironment : MonoBehaviour
{
    [Header("Setup")]
    public Transform motor;            // induction_motor root of this unit
    public Material skybox;            // optional HDRI (set once for the whole scene)
    public float floorGap = 0.15f;
    [Tooltip("Rotate the assembly around Y at start. Try 0/90/180/270 until the fan faces the side wall.")]
    public float motorYaw = 0f;

    [Header("Markers (empty GameObjects placed on the model)")]
    public Transform topPipeEnd;       // centre of the open end of the model's top horizontal pipe
    public Transform inletPipeEnd;     // centre of the open end of the model's inlet pipe
    public Transform motorTerminal;    // motor terminal box -> wires end here; also decides the fan-side wall
    public float topPipeRadius = 0.14f;
    public float inletPipeRadius = 0.12f;

    [Header("Room")]
    public bool sideWallOnRight = true;  // wall the motor FAN faces (auto-set if motorTerminal is assigned)
    public float wallHeight = 6f;
    public float sideGap = 3f;           // assembly -> fan-side wall
    public float farGap = 3.5f;          // assembly -> opposite wall
    public float backGap = 2.5f;
    public float frontGap = 4f;          // assembly -> front wall (the corridor side)
    public float blockSize = 0.8f;

    [Header("Front wall and door")]
    public bool frontWall = true;
    public float doorWidth = 2.5f;
    public float doorHeight = 4f;
    [Tooltip("Hide the front wall and door while this unit is selected (only if the orbit camera gets blocked)")]
    public bool hideFrontWhenSelected = false;
    [Tooltip("Tick to open the door. The walking step will open it when the viewer comes near.")]
    public bool doorOpen;

    // Set by CorridorBuilder: skip the side wall at this end, because the room next door already has it.
    [HideInInspector] public bool skipWallMinX, skipWallMaxX;

    public const float WallThickness = 0.2f;
    public float doorSeconds = 0.6f;
    [Tooltip("A thin dark line on the corridor side between neighbouring rooms")]
    public bool separatorLines = true;
    public float separatorWidth = 0.12f;

    [Header("Details")]
    public bool wallPipes = true;
    public bool controlBox = true;
    public bool floorStripes = true;
    public float stripeMargin = 1.2f;

    static readonly Color FloorColor  = new Color(0.17f, 0.17f, 0.19f);
    static readonly Color Yellow      = new Color(0.95f, 0.74f, 0.05f);
    static readonly Color BlockCream  = new Color(0.82f, 0.80f, 0.72f);
    static readonly Color BlockMortar = new Color(0.62f, 0.60f, 0.54f);
    static readonly Color Baseboard   = new Color(0.14f, 0.15f, 0.17f);
    static readonly Color PipeWhite   = new Color(0.90f, 0.91f, 0.92f);
    static readonly Color PipeModel   = new Color(0.42f, 0.52f, 0.62f);  // blue-grey, matches model pipes
    static readonly Color FlangeBlue  = new Color(0.12f, 0.35f, 0.70f);
    static readonly Color BracketDark = new Color(0.20f, 0.21f, 0.23f);
    static readonly Color BoxBeige    = new Color(0.62f, 0.61f, 0.55f);
    static readonly Color ScreenDark  = new Color(0.08f, 0.12f, 0.18f);
    static readonly Color ConduitGrey = new Color(0.55f, 0.57f, 0.60f);
    static readonly Color DoorSteel   = new Color(0.30f, 0.36f, 0.42f);
    static readonly Color SeparatorColor = new Color(0.06f, 0.06f, 0.07f);

    // every position below is in this object's own space (the unit's space)
    float xMin, xMax, zBack, zFront, groundY, sign, centerX;

    Texture2D blocks;
    MotorUnit unit;
    GameObject frontGroup;
    Transform door;
    Vector3 doorClosed, doorOpenPos;
    float doorT;   // 0 closed, 1 open

    // Room size in this unit's own space, worked out without building anything.
    // CorridorBuilder calls this to know how far apart to place the units.
    public float RoomMinX => xMin;
    public float RoomMaxX => xMax;
    public float RoomFrontZ => zFront;
    public float RoomFloorY => floorY;
    bool computed;
    Bounds motorBox;
    float sideX, floorY;

    public void ComputeRoom()
    {
        if (computed || motor == null) return;
        computed = true;

        if (motorYaw != 0f)
            motor.RotateAround(WorldBounds(motor).center, Vector3.up, motorYaw);

        Bounds b = LocalBounds(motor);
        motorBox = b;
        centerX = b.center.x;
        if (motorTerminal) sideWallOnRight = Local(motorTerminal.position).x > centerX;  // fan-side wall = motor's side

        floorY = b.min.y - floorGap;
        sign = sideWallOnRight ? 1f : -1f;
        sideX = sideWallOnRight ? b.max.x + sideGap : b.min.x - sideGap;
        float farX  = sideWallOnRight ? b.min.x - farGap  : b.max.x + farGap;
        xMin = Mathf.Min(sideX, farX);
        xMax = Mathf.Max(sideX, farX);
        zBack = b.max.z + backGap;
        zFront = b.min.z - frontGap;
    }

    void Start()
    {
        if (motor == null) { Debug.LogError("FactoryEnvironment: assign the Motor field."); return; }
        unit = GetComponentInParent<MotorUnit>();
        ComputeRoom();
        Bounds b = motorBox;

        // stand on MotorScene's big floor if it is higher than this room's own floor
        groundY = floorY;
        var scene = MotorScene.Instance;
        if (scene != null)
        {
            float sceneFloor = transform.InverseTransformPoint(new Vector3(0f, scene.FloorTopY, 0f)).y;
            if (sceneFloor > floorY) groundY = sceneFloor;
        }

        // the sky is one setting for the whole scene, so only the first room sets it
        if (skybox && RenderSettings.skybox != skybox) { RenderSettings.skybox = skybox; DynamicGI.UpdateEnvironment(); }

        blocks = MakeBlockTexture();

        // floor fits the room
        Make(PrimitiveType.Cube, "Floor",
             new Vector3((xMin + xMax) * 0.5f, floorY - 0.05f, (zBack + zFront) * 0.5f),
             new Vector3(xMax - xMin, 0.1f, zBack - zFront), FloorColor, 0f, 0.55f);

        if (floorStripes) BuildStripes(b);
        BuildWalls();
        if (frontWall) BuildFront();
        if (wallPipes) BuildPipes();
        if (controlBox) BuildControlBox(b, sideX);
    }

    void Update()
    {
        bool selected = unit != null && MotorSelection.Instance != null
                        && MotorSelection.Instance.Selected != null
                        && MotorSelection.Instance.Selected.GetComponentInParent<MotorUnit>() == unit;

        if (frontGroup != null)
        {
            bool show = !(hideFrontWhenSelected && selected);
            if (frontGroup.activeSelf != show) frontGroup.SetActive(show);
        }

        UpdateNumberPanel();

        if (door != null)
        {
            float step = doorSeconds > 0.001f ? Time.deltaTime / doorSeconds : 1f;
            doorT = Mathf.MoveTowards(doorT, doorOpen ? 1f : 0f, step);
            door.localPosition = Vector3.Lerp(doorClosed, doorOpenPos, Mathf.SmoothStep(0f, 1f, doorT));
        }
    }

    // ---------- floor lines ----------
    void BuildStripes(Bounds b)
    {
        float m = stripeMargin, w = 0.1f, th = 0.008f;
        float x0 = b.min.x - m, x1 = b.max.x + m, z0 = b.min.z - m, z1 = b.max.z + m;
        float y = groundY + th * 0.5f, cx = (x0 + x1) * 0.5f, cz = (z0 + z1) * 0.5f;
        float lx = x1 - x0 + w, lz = z1 - z0 + w;
        Make(PrimitiveType.Cube, "StripeFront", new Vector3(cx, y, z0), new Vector3(lx, th, w), Yellow, 0f, 0.3f);
        Make(PrimitiveType.Cube, "StripeBack",  new Vector3(cx, y, z1), new Vector3(lx, th, w), Yellow, 0f, 0.3f);
        Make(PrimitiveType.Cube, "StripeLeft",  new Vector3(x0, y, cz), new Vector3(w, th, lz), Yellow, 0f, 0.3f);
        Make(PrimitiveType.Cube, "StripeRight", new Vector3(x1, y, cz), new Vector3(w, th, lz), Yellow, 0f, 0.3f);
    }

    // ---------- walls: back + both sides ----------
    void BuildWalls()
    {
        const float t = WallThickness, bh = 0.15f;
        float wy = groundY + wallHeight * 0.5f;
        float width = xMax - xMin, depth = zBack - zFront, zc = (zBack + zFront) * 0.5f;
        float left = OuterLeft, right = OuterRight;

        BlockWall("WallBack", new Vector3((left + right) * 0.5f, wy, zBack + t * 0.5f),
                  new Vector3(right - left, wallHeight, t), right - left, transform);

        if (!skipWallMinX)
            BlockWall("WallSide", new Vector3(xMin - t * 0.5f, wy, zc), new Vector3(t, wallHeight, depth), depth, transform);
        if (!skipWallMaxX)
            BlockWall("WallSide", new Vector3(xMax + t * 0.5f, wy, zc), new Vector3(t, wallHeight, depth), depth, transform);

        Make(PrimitiveType.Cube, "BaseboardBack", new Vector3((xMin + xMax) * 0.5f, groundY + bh * 0.5f, zBack - 0.015f),
             new Vector3(width, bh, 0.03f), Baseboard, 0f, 0.3f);
        Make(PrimitiveType.Cube, "BaseboardL", new Vector3(xMin + 0.015f, groundY + bh * 0.5f, zc),
             new Vector3(0.03f, bh, depth), Baseboard, 0f, 0.3f);
        Make(PrimitiveType.Cube, "BaseboardR", new Vector3(xMax - 0.015f, groundY + bh * 0.5f, zc),
             new Vector3(0.03f, bh, depth), Baseboard, 0f, 0.3f);
    }

    // ---------- front wall with a doorway, and a sliding door on the corridor side ----------
    void BuildFront()
    {
        const float t = WallThickness;
        frontGroup = new GameObject("Front");
        frontGroup.transform.SetParent(transform, false);
        var fg = frontGroup.transform;

        float z = zFront - t * 0.5f;
        float left = OuterLeft, right = OuterRight;
        float dw = Mathf.Min(doorWidth, (xMax - xMin) * 0.8f);
        float dh = Mathf.Min(doorHeight, wallHeight * 0.9f);
        float dx = Mathf.Clamp(centerX, left + dw * 0.5f + 0.3f, right - dw * 0.5f - 0.3f);   // doorway in front of the motor
        float d0 = dx - dw * 0.5f, d1 = dx + dw * 0.5f;

        // left and right of the doorway, then the piece above it
        BlockWall("WallFrontL", new Vector3((left + d0) * 0.5f, groundY + wallHeight * 0.5f, z),
                  new Vector3(d0 - left, wallHeight, t), d0 - left, fg);
        BlockWall("WallFrontR", new Vector3((d1 + right) * 0.5f, groundY + wallHeight * 0.5f, z),
                  new Vector3(right - d1, wallHeight, t), right - d1, fg);
        float aboveH = wallHeight - dh;
        if (aboveH > 0.01f)
            BlockWall("WallFrontTop", new Vector3(dx, groundY + dh + aboveH * 0.5f, z),
                      new Vector3(dw, aboveH, t), dw, fg);

        // a thin dark line on the corridor side where this room meets the next one.
        // Only drawn at the side walls this room builds itself, so a shared wall gets exactly one line.
        if (separatorLines)
        {
            float sw = Mathf.Min(separatorWidth, t);
            float sz = z - t * 0.5f - 0.006f;   // just in front of the wall's corridor face
            if (!skipWallMinX)
                Make(PrimitiveType.Cube, "SeparatorL", new Vector3(xMin - t * 0.5f, groundY + wallHeight * 0.5f, sz),
                     new Vector3(sw, wallHeight, 0.01f), SeparatorColor, 0f, 0.2f, fg);
            if (!skipWallMaxX)
                Make(PrimitiveType.Cube, "SeparatorR", new Vector3(xMax + t * 0.5f, groundY + wallHeight * 0.5f, sz),
                     new Vector3(sw, wallHeight, 0.01f), SeparatorColor, 0f, 0.2f, fg);
        }

        // dark frame round the doorway
        float f = 0.08f;
        Make(PrimitiveType.Cube, "DoorFrameL", new Vector3(d0 - f * 0.5f, groundY + dh * 0.5f, z - t * 0.5f - 0.01f),
             new Vector3(f, dh, 0.04f), Baseboard, 0.3f, 0.4f, fg);
        Make(PrimitiveType.Cube, "DoorFrameR", new Vector3(d1 + f * 0.5f, groundY + dh * 0.5f, z - t * 0.5f - 0.01f),
             new Vector3(f, dh, 0.04f), Baseboard, 0.3f, 0.4f, fg);
        Make(PrimitiveType.Cube, "DoorFrameTop", new Vector3(dx, groundY + dh + f * 0.5f, z - t * 0.5f - 0.01f),
             new Vector3(dw + 2f * f, f, 0.04f), Baseboard, 0.3f, 0.4f, fg);

        // the door: a steel panel just outside the wall that slides sideways over the wall to open.
        // "Door" is an empty that moves; the slab and the number panel hang from it.
        float doorZ = z - t * 0.5f - 0.07f;
        var doorRoot = new GameObject("Door");
        doorRoot.transform.SetParent(fg, false);
        doorRoot.transform.localPosition = new Vector3(dx, groundY + dh * 0.5f, doorZ);
        door = doorRoot.transform;
        doorClosed = door.localPosition;
        float slide = (dx + dw <= right) ? dw : -dw;   // slide towards the side with more wall
        doorOpenPos = doorClosed + new Vector3(slide, 0f, 0f);

        var slab = Make(PrimitiveType.Cube, "DoorSlab", Vector3.zero, new Vector3(dw, dh, 0.06f),
                        DoorSteel, 0.4f, 0.45f, door);
        slab.AddComponent<BoxCollider>();              // so a click on the door can be detected

        // handle and a yellow warning band, so it reads as a door
        var handle = Make(PrimitiveType.Cube, "DoorHandle", Vector3.zero, Vector3.one, BracketDark, 0.6f, 0.5f, slab.transform);
        handle.transform.localPosition = new Vector3(-0.4f * Mathf.Sign(slide), -0.05f, -0.8f);
        handle.transform.localScale = new Vector3(0.03f, 0.12f, 0.8f);
        var band = Make(PrimitiveType.Cube, "DoorBand", Vector3.zero, Vector3.one, Yellow, 0f, 0.3f, slab.transform);
        band.transform.localPosition = new Vector3(0f, -0.38f, -0.55f);
        band.transform.localScale = new Vector3(1f, 0.04f, 0.2f);

        BuildNumberPanel(dw, dh);
    }

    // ---------- the big number on the door ----------
    // A square sign on the door with just the motor number, in its fault colour.
    const float PanelPixels = 400f;
    Text panelNumber;
    Image panelBack;
    Image[] panelEdges;

    void BuildNumberPanel(float dw, float dh)
    {
        float size = Mathf.Min(dw * 0.75f, dh * 0.45f);   // metres

        var go = new GameObject("NumberPanel", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        go.transform.SetParent(door, false);
        go.transform.localPosition = new Vector3(0f, dh * 0.18f, -0.04f);   // upper part of the door, just in front of it
        go.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
        go.GetComponent<CanvasScaler>().dynamicPixelsPerUnit = 2f;
        var rt = (RectTransform)go.transform;
        rt.sizeDelta = new Vector2(PanelPixels, PanelPixels);
        rt.localScale = Vector3.one * (size / PanelPixels);

        panelBack = UiImage(go.transform, "Back", new Color(0.05f, 0.06f, 0.08f, 0.92f));
        Stretch(panelBack.rectTransform, 0f);

        panelEdges = new Image[4];
        const float e = 14f;
        for (int i = 0; i < 4; i++) panelEdges[i] = UiImage(go.transform, "Edge" + i, Color.white);
        Edge(panelEdges[0], new Vector2(0, 1), new Vector2(1, 1), new Vector2(0f, e));   // top
        Edge(panelEdges[1], new Vector2(0, 0), new Vector2(1, 0), new Vector2(0f, e));   // bottom
        Edge(panelEdges[2], new Vector2(0, 0), new Vector2(0, 1), new Vector2(e, 0f));   // left
        Edge(panelEdges[3], new Vector2(1, 0), new Vector2(1, 1), new Vector2(e, 0f));   // right

        var tgo = new GameObject("Number", typeof(RectTransform), typeof(Text));
        tgo.transform.SetParent(go.transform, false);
        Stretch((RectTransform)tgo.transform, 20f);
        panelNumber = tgo.GetComponent<Text>();
        panelNumber.font = PanelFont();
        panelNumber.alignment = TextAnchor.MiddleCenter;
        panelNumber.fontStyle = FontStyle.Bold;
        panelNumber.resizeTextForBestFit = true;
        panelNumber.resizeTextMinSize = 10;
        panelNumber.resizeTextMaxSize = 300;
        panelNumber.raycastTarget = false;

        var state = unit != null ? unit.State : null;
        panelNumber.text = state != null ? state.motorId.ToString() : "?";
    }

    void UpdateNumberPanel()
    {
        if (panelNumber == null) return;
        var state = unit != null ? unit.State : null;
        if (state == null) return;

        string id = state.motorId.ToString();
        if (panelNumber.text != id) panelNumber.text = id;

        Color c = MotorInspector.ColorFor(state);
        panelNumber.color = c;
        foreach (var e in panelEdges) e.color = c;
        // a little lighter while the viewer stands facing this door
        panelBack.color = highlighted ? new Color(0.18f, 0.20f, 0.24f, 0.95f) : new Color(0.05f, 0.06f, 0.08f, 0.92f);
    }

    [HideInInspector] public bool highlighted;   // set by PlantViewer while the viewer faces this door

    // Where the viewer should look at this door from: the middle of the door, in the world.
    public Vector3 DoorWorldPosition => door != null ? door.parent.TransformPoint(doorClosed) : transform.position;

    static Image UiImage(Transform parent, string name, Color c)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(parent, false);
        var img = go.GetComponent<Image>();
        img.color = c;
        img.raycastTarget = false;
        return img;
    }

    static void Stretch(RectTransform rt, float inset)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.offsetMin = new Vector2(inset, inset);
        rt.offsetMax = new Vector2(-inset, -inset);
    }

    static void Edge(Image img, Vector2 min, Vector2 max, Vector2 size)
    {
        var rt = img.rectTransform;
        rt.anchorMin = min;
        rt.anchorMax = max;
        rt.pivot = new Vector2(Mathf.Clamp01((min.x + max.x) * 0.5f), Mathf.Clamp01((min.y + max.y) * 0.5f));
        rt.anchoredPosition = Vector2.zero;
        rt.sizeDelta = size;
    }

    static Font PanelFont()
    {
        Font f = null;
        try { f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); } catch { }
        if (f == null) { try { f = Resources.GetBuiltinResource<Font>("Arial.ttf"); } catch { } }
        if (f == null) f = Font.CreateDynamicFontFromOSFont("Arial", 64);
        return f;
    }

    // ---------- pipes ----------
    void BuildPipes()
    {
        float r = 0.14f;
        float pipeY = groundY + wallHeight * 0.82f;
        float pipeZ = zBack - 0.28f;

        // decorative main pipe along the back wall
        Pipe("PipeMain", new Vector3(xMin, pipeY, pipeZ), new Vector3(xMax, pipeY, pipeZ), r, PipeWhite, 0.1f, 0.5f);
        float fx = Mathf.Lerp(xMin, xMax, 0.3f);
        Pipe("PipeFlange", new Vector3(fx - 0.02f, pipeY, pipeZ), new Vector3(fx + 0.02f, pipeY, pipeZ), r + 0.07f, FlangeBlue, 0.3f, 0.5f);
        for (float x = xMin + 0.5f; x < xMax; x += 2f)
            Make(PrimitiveType.Cube, "PipeBracket", new Vector3(x, pipeY, zBack - 0.07f),
                 new Vector3(0.1f, 0.42f, 0.14f), BracketDark, 0.5f, 0.4f);

        // thin grey conduit lower on the back wall
        Pipe("PipeSmall", new Vector3(xMin, groundY + wallHeight * 0.5f, zBack - 0.08f),
             new Vector3(xMax, groundY + wallHeight * 0.5f, zBack - 0.08f), 0.05f, ConduitGrey, 0.8f, 0.5f);

        // extend the model's own open pipe ends into the nearest side wall
        if (topPipeEnd)   ExtendToWall("TopPipeExt", Local(topPipeEnd.position), topPipeRadius);
        if (inletPipeEnd) ExtendToWall("InletPipeExt", Local(inletPipeEnd.position), inletPipeRadius);
    }

    void ExtendToWall(string name, Vector3 p, float radius)
    {
        float wallX = p.x > centerX ? xMax : xMin;
        Pipe(name, p, new Vector3(wallX, p.y, p.z), radius, PipeModel, 0.3f, 0.5f);
    }

    // ---------- control box + wires to motor ----------
    void BuildControlBox(Bounds b, float sideX)
    {
        float depth = 0.22f;
        float boxY = groundY + 1.8f, boxZ = Mathf.Max(zBack - 1.8f, (zBack + zFront) * 0.5f);
        float boxX = sideX - sign * depth * 0.5f;
        float faceX = sideX - sign * (depth + 0.005f);

        Make(PrimitiveType.Cube, "ControlBox", new Vector3(boxX, boxY, boxZ), new Vector3(depth, 0.9f, 0.7f), BoxBeige, 0.2f, 0.4f);
        Make(PrimitiveType.Cube, "ControlScreen", new Vector3(faceX, boxY + 0.22f, boxZ), new Vector3(0.012f, 0.2f, 0.28f), ScreenDark, 0f, 0.9f);
        Make(PrimitiveType.Cube, "LightGreen", new Vector3(faceX, boxY - 0.05f, boxZ - 0.15f), new Vector3(0.012f, 0.05f, 0.05f), new Color(0.2f, 0.8f, 0.3f), 0f, 0.8f);
        Make(PrimitiveType.Cube, "LightRed", new Vector3(faceX, boxY - 0.05f, boxZ + 0.15f), new Vector3(0.012f, 0.05f, 0.05f), new Color(0.85f, 0.2f, 0.2f), 0f, 0.8f);

        // conduit up to the top of the wall
        Pipe("ConduitUp", new Vector3(boxX, boxY + 0.45f, boxZ), new Vector3(boxX, groundY + wallHeight, boxZ), 0.025f, ConduitGrey, 0.8f, 0.5f);

        // two drooping flexible wires: box bottom -> motor terminal
        Vector3 term = motorTerminal ? Local(motorTerminal.position)
            : new Vector3(b.center.x + sign * b.size.x * 0.15f, b.max.y, b.center.z);
        foreach (float dz in new[] { -0.2f, 0.2f })
        {
            Vector3 p0 = new Vector3(boxX, boxY - 0.45f, boxZ + dz);
            Vector3 p3 = term + new Vector3(0f, 0f, dz * 0.25f);
            Vector3 p1 = p0 + new Vector3(0f, -(boxY - groundY) * 0.7f, 0f);
            Vector3 p2 = p3 + new Vector3(sign * 0.8f, 0.3f, 0f);
            Wire("Wire", p0, p1, p2, p3);
        }
    }

    void Wire(string name, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
    {
        var go = new GameObject(name);
        go.transform.SetParent(transform, false);
        var lr = go.AddComponent<LineRenderer>();
        lr.useWorldSpace = false;                      // points are in the unit's space, so they move with it
        const int n = 28;
        lr.positionCount = n + 1;
        for (int i = 0; i <= n; i++)
        {
            float t = i / (float)n, u = 1f - t;
            lr.SetPosition(i, u * u * u * p0 + 3f * u * u * t * p1 + 3f * u * t * t * p2 + t * t * t * p3);
        }
        lr.startWidth = lr.endWidth = 0.045f;
        lr.numCapVertices = 4;
        lr.numCornerVertices = 4;
        Shader sh = Shader.Find("Universal Render Pipeline/Unlit");
        if (sh == null) sh = Shader.Find("Sprites/Default");
        lr.sharedMaterial = new Material(sh) { color = ConduitGrey };
        lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
    }

    // ---------- helpers ----------
    // Where the back and front walls end. A skipped side wall belongs to the room next door,
    // so this room's back and front walls stop at its inner face instead of overlapping it.
    float OuterLeft => skipWallMinX ? xMin : xMin - WallThickness;
    float OuterRight => skipWallMaxX ? xMax : xMax + WallThickness;

    Vector3 Local(Vector3 world) => transform.InverseTransformPoint(world);

    void BlockWall(string name, Vector3 pos, Vector3 size, float length, Transform parent)
    {
        Make(PrimitiveType.Cube, name, pos, size, Color.white, 0f, 0.1f, parent, blocks,
             new Vector2(length / blockSize, size.y / blockSize));
    }

    GameObject Pipe(string name, Vector3 a, Vector3 b, float radius, Color col, float met, float sm)
    {
        var go = Make(PrimitiveType.Cylinder, name, (a + b) * 0.5f,
                      new Vector3(radius * 2f, (b - a).magnitude * 0.5f, radius * 2f), col, met, sm);
        go.transform.localRotation = Quaternion.FromToRotation(Vector3.up, b - a);
        return go;
    }

    Texture2D MakeBlockTexture()
    {
        const int W = 256, H = 256, cols = 2, rows = 4, mortar = 3;
        int bw = W / cols, bh = H / rows;
        var rng = new System.Random(7);
        float[] shade = new float[cols * rows];
        for (int i = 0; i < shade.Length; i++) shade[i] = 0.96f + (float)rng.NextDouble() * 0.08f;

        var px = new Color32[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                bool isMortar = (x % bw) < mortar || (y % bh) < mortar;
                float k = isMortar ? 1f : shade[(y / bh) * cols + (x / bw)];
                k *= 1f + ((float)rng.NextDouble() - 0.5f) * 0.03f;
                Color c = isMortar ? BlockMortar : BlockCream;
                px[y * W + x] = new Color(c.r * k, c.g * k, c.b * k, 1f);
            }

        var tex = new Texture2D(W, H, TextureFormat.RGBA32, true);
        tex.SetPixels32(px);
        tex.wrapMode = TextureWrapMode.Repeat;
        tex.filterMode = FilterMode.Bilinear;
        tex.anisoLevel = 4;
        tex.Apply(true);
        return tex;
    }

    // pos and scale are in the parent's space (this object's space unless a parent is given)
    GameObject Make(PrimitiveType type, string name, Vector3 pos, Vector3 scale, Color color,
                    float metallic, float smooth, Transform parent = null, Texture tex = null, Vector2 tiling = default)
    {
        var go = GameObject.CreatePrimitive(type);
        go.name = name;
        go.transform.SetParent(parent != null ? parent : transform, false);
        go.transform.localPosition = pos;
        go.transform.localScale = scale;
        Destroy(go.GetComponent<Collider>());

        Shader sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh) { color = color };
        m.SetFloat("_Metallic", metallic);
        m.SetFloat("_Smoothness", smooth);
        m.SetFloat("_Glossiness", smooth);
        if (tex != null)
        {
            m.mainTexture = tex;
            m.mainTextureScale = tiling == default ? Vector2.one : tiling;
        }
        go.GetComponent<Renderer>().sharedMaterial = m;
        return go;
    }

    static Bounds WorldBounds(Transform root)
    {
        var rs = root.GetComponentsInChildren<Renderer>();
        Bounds b = rs[0].bounds;
        foreach (var r in rs) b.Encapsulate(r.bounds);
        return b;
    }

    // The motor's box in this object's own space (from the corners of each part's world box).
    Bounds LocalBounds(Transform root)
    {
        var rs = root.GetComponentsInChildren<Renderer>();
        bool first = true;
        Bounds lb = default;
        foreach (var r in rs)
        {
            Bounds wb = r.bounds;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = wb.center + Vector3.Scale(wb.extents, new Vector3(
                    (i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                Vector3 p = Local(corner);
                if (first) { lb = new Bounds(p, Vector3.zero); first = false; }
                else lb.Encapsulate(p);
            }
        }
        return lb;
    }
}