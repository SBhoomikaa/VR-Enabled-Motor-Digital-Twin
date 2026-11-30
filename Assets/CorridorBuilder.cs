using System.Collections.Generic;
using UnityEngine;

// Builds the plant: copies of the MotorUnit prefab placed along a straight corridor.
// Rooms sit wall to wall, sharing one side wall with the room next door.
// With "Both Sides" on, units face each other across the corridor:
//   motors 1, 3, 5, ... on one side, motors 2, 4, 6, ... directly across.
// Each unit gets its motor id here, so nothing has to be numbered by hand.
//
// Put this on an empty object (for example "Corridor"), with its Transform at 0,0,0.
// The corridor runs along this object's X axis.
// It runs before every other script, so the units are in place before they measure themselves.
[DefaultExecutionOrder(-100)]
public class CorridorBuilder : MonoBehaviour
{
    [Header("Units")]
    [Tooltip("The MotorUnit prefab from the Prefabs folder")]
    public GameObject unitPrefab;
    [Min(1)] public int motorCount = 4;
    [Tooltip("Units on both sides of the corridor, facing each other")]
    public bool bothSides = true;

    [Header("Corridor")]
    [Tooltip("Gap between the front walls on the two sides")]
    public float corridorWidth = 5f;
    public bool buildCorridorFloor = true;

    static readonly Color FloorColor = new Color(0.22f, 0.22f, 0.24f);

    // What was built, for the walking step later.
    public readonly List<MotorUnit> Units = new List<MotorUnit>();
    public float Spacing { get; private set; }    // distance between neighbouring rooms
    public int StopCount { get; private set; }    // number of door pairs along the corridor
    public float FloorY { get; private set; }     // floor height, in this object's space

    // For unit number i in Units (0-based): how far along the corridor, and which side.
    // Side 0 is the +Z side of the corridor, side 1 the -Z side.
    public int SlotOf(int i) => bothSides ? i / 2 : i;
    public int SideOf(int i) => bothSides ? i % 2 : 0;

    void Awake()
    {
        if (unitPrefab == null) { Debug.LogError("CorridorBuilder: assign the Unit Prefab."); return; }

        int perRow = bothSides ? (motorCount + 1) / 2 : motorCount;
        StopCount = perRow;
        float roomCenterX = 0f, frontOuterZ = 0f, floorY = 0f;
        const float t = FactoryEnvironment.WallThickness;

        for (int i = 0; i < motorCount; i++)
        {
            var go = Instantiate(unitPrefab, transform);
            go.name = "MotorUnit " + (i + 1);

            var env = go.GetComponentInChildren<FactoryEnvironment>(true);
            if (env == null)
            {
                Debug.LogError("CorridorBuilder: the prefab has no FactoryEnvironment inside it.");
                Destroy(go);
                return;
            }

            // Measure the first room (all rooms are the same size, being copies of one prefab).
            if (i == 0)
            {
                env.ComputeRoom();
                Spacing = env.RoomMaxX - env.RoomMinX + t;          // one shared wall between neighbours
                roomCenterX = (env.RoomMinX + env.RoomMaxX) * 0.5f;
                frontOuterZ = env.RoomFrontZ - t;                    // outside face of the front wall
                floorY = env.RoomFloorY;
                FloorY = floorY;
            }

            int side = SideOf(i);    // 0: the +Z side of the corridor, 1: the -Z side
            int slot = SlotOf(i);    // how far along the corridor
            float roomX = slot * Spacing;        // where this room's middle goes along the corridor

            if (side == 0)
            {
                // front wall (local -Z) faces the corridor as it is
                go.transform.localPosition = new Vector3(roomX - roomCenterX, 0f, corridorWidth * 0.5f - frontOuterZ);
                go.transform.localRotation = Quaternion.identity;
                env.skipWallMinX = slot > 0;     // the room before it already has that wall
            }
            else
            {
                // turned round, so its front wall faces the corridor from the other side
                go.transform.localPosition = new Vector3(roomX + roomCenterX, 0f, -corridorWidth * 0.5f + frontOuterZ);
                go.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
                env.skipWallMaxX = slot > 0;     // turned round, so its "max X" wall is the one towards the room before
            }

            var state = go.GetComponentInChildren<MotorState>(true);
            if (state != null) state.motorId = i + 1;

            // only one motor drives the camera; MotorSelection takes over from the first frame
            var hide = go.GetComponentInChildren<FaultVisualizer>(true);
            if (hide != null) hide.controlsCamera = (i == 0);

            var unit = go.GetComponent<MotorUnit>();
            if (unit != null) Units.Add(unit);
        }

        if (buildCorridorFloor)
        {
            float x0 = -Spacing * 0.5f, x1 = (perRow - 0.5f) * Spacing;
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.name = "CorridorFloor";
            floor.transform.SetParent(transform, false);
            floor.transform.localPosition = new Vector3((x0 + x1) * 0.5f, floorY - 0.05f, 0f);
            floor.transform.localScale = new Vector3(x1 - x0, 0.1f, corridorWidth);
            Destroy(floor.GetComponent<Collider>());
            Shader sh = Shader.Find("Universal Render Pipeline/Lit");
            if (sh == null) sh = Shader.Find("Standard");
            var m = new Material(sh) { color = FloorColor };
            m.SetFloat("_Smoothness", 0.4f);
            floor.GetComponent<Renderer>().sharedMaterial = m;
        }
    }
}