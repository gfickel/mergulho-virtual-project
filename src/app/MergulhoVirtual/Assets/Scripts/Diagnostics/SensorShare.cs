using System.Collections.Generic;
using UnityEngine.InputSystem;

/// <summary>
/// Reference-counted enable/disable for Input System sensor devices that more
/// than one component reads — today the Android game-rotation-vector, shared by
/// <see cref="ArRotationHealthLog"/> (which holds it for good) and the
/// diagnostics recorder's AR sampler (which holds it only on the AR route).
///
/// The rule it enforces: a sensor is switched off only by the last holder, and
/// only if it was this class that switched it on. A device somebody else
/// enabled directly (<c>InputSystem.EnableDevice</c>, as
/// <see cref="StillnessDetector"/> does for the gyroscope) is never disabled
/// from here.
///
/// Main thread only, like the Input System itself.
/// </summary>
internal static class SensorShare
{
    static readonly Dictionary<InputDevice, int> Holders = new Dictionary<InputDevice, int>();
    static readonly HashSet<InputDevice> EnabledHere = new HashSet<InputDevice>();

    public static void Acquire(InputDevice device)
    {
        if (device == null) return;
        Holders.TryGetValue(device, out int count);
        Holders[device] = count + 1;

        if (!device.enabled)
        {
            InputSystem.EnableDevice(device);
            EnabledHere.Add(device);
        }
    }

    public static void Release(InputDevice device)
    {
        if (device == null) return;
        if (!Holders.TryGetValue(device, out int count)) return;

        if (count > 1)
        {
            Holders[device] = count - 1;
            return;
        }

        Holders.Remove(device);
        if (EnabledHere.Remove(device) && device.added && device.enabled)
            InputSystem.DisableDevice(device);
    }

    /// <summary>How many holders a device has. For tests.</summary>
    internal static int HolderCount(InputDevice device)
    {
        if (device == null) return 0;
        Holders.TryGetValue(device, out int count);
        return count;
    }
}
