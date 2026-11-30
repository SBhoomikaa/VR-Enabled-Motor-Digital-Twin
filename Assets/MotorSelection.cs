using UnityEngine;

// The one place that decides which motor is "selected".
// The selected motor gets: the camera and hide menu (Hide's Controls Camera),
// the info panel (FaultCallout), the corner readout (MotorScene) and the sound.
// Every other motor still spins, shakes, colours its faults and gets model results.
// Put this on Motor_state.
public class MotorSelection : MonoBehaviour
{
    public static MotorSelection Instance { get; private set; }

    [Tooltip("Motor selected when Play starts")]
    public int startMotorId = 1;

    [Tooltip("The selected motor. Type another number here in Play mode to switch (handy for testing)")]
    public int selectedId;

    [Tooltip("On: the selected motor's Hide drives the camera (orbit mode). PlantViewer turns this off while walking.")]
    public bool cameraFollowsSelection = true;

    // The selected motor's state (null before anything is selected)
    public MotorState Selected { get; private set; }

    int appliedId = -1;

    void Awake()
    {
        Instance = this;
        selectedId = startMotorId;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    void Update()
    {
        // Runs after every Start, so this also wins over whatever the other scripts picked at Start.
        // Numbers with no motor (like the 0 you get while typing) are ignored.
        if (selectedId != appliedId && MotorState.Find(selectedId) != null) Select(selectedId);
    }

    public void Select(int id)
    {
        var state = MotorState.Find(id);
        if (state == null)
        {
            Debug.LogWarning("MotorSelection: there is no motor with id " + id);
            return;
        }

        var unit = state.GetComponentInParent<MotorUnit>();
        var chosen = unit != null ? unit.GetComponentInChildren<FaultVisualizer>(true) : null;

        // Camera and hide menu: on for the chosen motor (only in orbit mode), off for every other one.
        foreach (var v in FindObjectsByType<FaultVisualizer>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            v.controlsCamera = cameraFollowsSelection && v == chosen;

        // Info panel and corner readout follow the chosen motor.
        var callout = FindFirstObjectByType<FaultCallout>();
        if (callout != null && chosen != null) callout.SetMotor(chosen);

        var scene = MotorScene.Instance;
        if (scene != null && chosen != null) scene.motor = chosen.transform;

        // Sound: only the chosen motor's audio messages get played.
        var feed = FindFirstObjectByType<MotorFeedClient>();
        if (feed != null) feed.soundMotorId = id;

        Selected = state;
        selectedId = appliedId = id;
    }
}