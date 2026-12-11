using UnityEngine;

public class RemoteView : MonoBehaviour
{
    public Transform head;                       // CenterEyeAnchor
    public PassthroughFrameReceiver receiver;    // provides stereo frames + depth lookup
    public float distance = 10f;                 // arbitrary; only angular size matters
    public Vector2 sensorRes = new Vector2(1728, 1728);
    public Vector2 focal = new Vector2(1173.17f, 1173.17f);
    public Vector2 sentRes = new Vector2(1280, 1280);
    public float fillScale = 1f;                 // keep at 1 so angles match the real camera
    public float pitchDownDegrees = 3f;          // positive = lower

    [Header("Stereo")]
    [Tooltip("Distance between the trainee's two stereo cameras in metres (the real baseline).")]
    public float cameraBaseline = 0.063f;
    [Tooltip("Optional: assign LeftEyeAnchor and RightEyeAnchor to measure the wearer's real IPD.")]
    public Transform leftEye;
    public Transform rightEye;
    public float defaultUserIpd = 0.063f;

    [Tooltip("Real tilt of the trainee's passthrough camera vs. the head (positive = looks down). Used only for stroke direction.")]
    public float cameraPitchDownDegrees = 3f;

    /// <summary>Wearer's IPD in metres. Also fed to the stereo shader so the quad has zero parallax.</summary>
    public float UserIpd { get; private set; }

    /// <summary>
    /// Factor that turns a metric range seen by the trainee's cameras into the range at which a real
    /// 3D object has the same disparity for the wearer's eyes: userIpd / (baseline * fillScale).
    /// </summary>
    public float PerceivedScale
    {
        get { return UserIpd / (Mathf.Max(0.001f, cameraBaseline) * Mathf.Max(0.01f, fillScale)); }
    }

    private void Awake()
    {
        UserIpd = defaultUserIpd;
    }

    private void LateUpdate()
    {
        if (leftEye != null && rightEye != null)
        {
            float measured = Vector3.Distance(leftEye.position, rightEye.position);
            if (measured > 0.04f && measured < 0.09f) UserIpd = measured;
        }
        else
        {
            UserIpd = defaultUserIpd;
        }

        if (receiver != null) receiver.SetIpd(UserIpd);

        float s = sentRes.x / sensorRes.x;
        float w = distance * sentRes.x / (focal.x * s);
        float h = distance * sentRes.y / (focal.y * s);
        w *= fillScale;
        h *= fillScale;
        transform.localScale = new Vector3(w, h, 1f);

        Quaternion rot = head.rotation * Quaternion.Euler(pitchDownDegrees, 0f, 0f);
        transform.SetPositionAndRotation(head.position + rot * Vector3.forward * distance, rot);
    }
}