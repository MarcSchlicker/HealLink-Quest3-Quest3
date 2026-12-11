using UnityEngine;
using Meta.XR;

[DefaultExecutionOrder(-50)]
public sealed class PassthroughCameraPoseFollower : MonoBehaviour
{
    public PassthroughCameraAccess leftCamera;
    public PassthroughCameraAccess rightCamera;
    public bool useLeft = true;     // must match the eye your streamed image / intrinsics come from
    public Transform head;          // CenterEyeAnchor, only for the debug log
    public bool logOffsetOnce = true;

    private bool logged;

    private void Awake()
    {
        if (leftCamera == null || rightCamera == null)
        {
            var all = GetComponents<PassthroughCameraAccess>();
            if (all.Length == 0) all = FindObjectsOfType<PassthroughCameraAccess>();
            foreach (var c in all)
            {
                // Pick by the component's own eye setting; check the name in your SDK version.
                if (c.CameraPosition == PassthroughCameraAccess.CameraPositionType.Left && leftCamera == null) leftCamera = c;
                else if (c.CameraPosition == PassthroughCameraAccess.CameraPositionType.Right && rightCamera == null) rightCamera = c;
            }
        }
    }

    public bool useCyclopean = true;

    private void LateUpdate()
    {
        if (leftCamera == null || rightCamera == null) return;
        if (!leftCamera.IsPlaying || !rightCamera.IsPlaying) return;

        Pose l = leftCamera.GetCameraPose();
        Pose r = rightCamera.GetCameraPose();

        Vector3 pos;
        Quaternion rot;
        if (useCyclopean)
        {
            pos = 0.5f * (l.position + r.position);
            rot = Quaternion.Slerp(l.rotation, r.rotation, 0.5f);
        }
        else
        {
            Pose p = useLeft ? l : r;
            pos = p.position;
            rot = p.rotation;
        }

        transform.SetPositionAndRotation(pos, rot);

        if (logOffsetOnce && !logged && head != null)
        {
            logged = true;
            Vector3 localPos = head.InverseTransformPoint(pos);
            Vector3 localFwd = head.InverseTransformDirection(transform.forward);
            float pitchDown = -Mathf.Asin(localFwd.y) * Mathf.Rad2Deg;
            Debug.Log($"[CamPose] cyclopean offset from head = {localPos}, pitch down = {pitchDown:F2} deg");
            var k = leftCamera.Intrinsics;   // member names may differ by SDK version, check autocomplete
            Debug.Log($"[Intr] focal={k.FocalLength} principal={k.PrincipalPoint} sensor={k.SensorResolution}");
        }
    }
}