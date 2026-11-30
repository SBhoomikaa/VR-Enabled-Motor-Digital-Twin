using UnityEngine;

// Sits on the top object of one motor unit. Lets any script inside the unit
// find that unit's own MotorState (which lives on the State child).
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

    // The state for whichever unit this script sits inside.
    // Scripts that are not inside a unit yet still get the old shared one.
    public static MotorState StateFor(Component c)
    {
        var unit = c.GetComponentInParent<MotorUnit>(true);
        if (unit != null && unit.State != null) return unit.State;
        return MotorState.Instance;
    }
}