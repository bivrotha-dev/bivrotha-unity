using System.Collections.Generic;
using Bivrotha.Unity;
using UnityEngine;

// Add next to a BivrothaBehaviour. Nothing leaves the device until consent is granted.
public class BivrothaSample : MonoBehaviour
{
    async void Start()
    {
        await BivrothaBehaviour.Track("level_start", new Dictionary<string, object> { ["level"] = 1 });
        // Call this from your consent dialog (pass Denied if the player declines).
        await BivrothaBehaviour.SetConsent(ConsentStatus.Granted);
    }
}
