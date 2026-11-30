using System.Collections.Generic;
using UnityEngine;

// Sits on the top object of one motor unit. Lets any script inside the unit
// find that unit's own MotorState (which lives on the State child).
// It can also stop drawing everything inside the room while the viewer is outside.
public class MotorUnit : MonoBehaviour
{
    [Tooltip("This unit's state. Leave empty and it is found on the State child by itself.")]
    public MotorState state;

    public MotorState State
    {
        get
        {
            if (state == null) state = GetComponentInChildren<MotorState>(true);
            return state;
        }
    }

    // The state for whichever unit this script sits inside (null if it is not inside a unit).
    public static MotorState StateFor(Component c)
    {
        var unit = c.GetComponentInParent<MotorUnit>(true);
        if (unit != null && unit.State != null) return unit.State;
        return null;
    }

    // ---------- drawing only what can be seen ----------

    Renderer[] insideRenderers;
    public bool InsideDrawn { get; private set; } = true;

    // Draw or skip everything inside the room: the motor, the assembly, pipes, control box, floor.
    // The front wall, the door and its number panel are always drawn.
    // Only the drawing is skipped (forceRenderingOff): every script keeps running, so the rotor
    // keeps its speed, faults keep their colours and the model keeps getting this motor's data.
    public void SetInsideDrawn(bool drawn)
    {
        if (insideRenderers == null) CollectInside();
        foreach (var r in insideRenderers)
            if (r != null) r.forceRenderingOff = !drawn;
        InsideDrawn = drawn;
    }

    void CollectInside()
    {
        var list = new List<Renderer>();
        foreach (var r in GetComponentsInChildren<Renderer>(true))
            if (!InFront(r.transform)) list.Add(r);
        insideRenderers = list.ToArray();
    }

    bool InFront(Transform t)
    {
        for (; t != null && t != transform; t = t.parent)
            if (t.name == "Front") return true;
        return false;
    }
}