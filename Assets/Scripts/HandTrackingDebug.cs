
using UnityEngine;

public class HandTrackingDebug : MonoBehaviour
{
    private OVRHand hand;

    void Awake()
    {
        hand = GetComponent<OVRHand>();
    }

    void Update()
    {
        if (hand != null && Time.frameCount % 60 == 0)
        {
            Debug.Log(
                "Hand tracked: " + hand.IsTracked +
                " | Data valid: " + hand.IsDataValid
            );
        }
    }
}
