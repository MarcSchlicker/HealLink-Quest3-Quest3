using System;
using System.Collections.Generic;
using System.Text;
using Meta.XR;
using UnityEngine;
using UnityEngine.XR.Hands;

[Serializable]
public class TraineeStroke { public Vector3[] points; }

[Serializable]
public class TraineeStrokePacket
{
    public string packetType;
    public TraineeStroke[] strokes;
}

/// <summary>
/// Trainee: pinch to draw. Strokes stay anchored in the trainee's world and are
/// re-sent every tick relative to the passthrough camera, so the mentor's copy
/// follows the video when the trainee moves their head.
/// </summary>
public sealed class TraineeStrokeDrawer : MonoBehaviour
{
    public const string PacketType = "traineeStrokes";

    public bool useLeftHand = false;
    [Tooltip("Off: draw at the fingertips. On: project from your eye, through the pinch, onto real surfaces.")]
    public bool snapToSurface = false;
    public float pressDistance = 0.02f;
    [Tooltip("The pen only moves while the fingers are closer than this.")]
    public float moveDistance = 0.03f;
    public float releaseDistance = 0.045f;
    [Tooltip("The fingers must stay open this long before the stroke ends.")]
    public float releaseDelay = 0.15f;
    [Tooltip("Higher is steadier but lags more.")]
    public float smoothingTime = 0.08f;
    public float pointSpacing = 0.012f;
    public float lifetimeSeconds = 10f;
    public float lineWidth = 0.008f;
    public Color color = Color.yellow;
    public float sendRateHz = 20f;
    public int maxPointsPerPacket = 200;

    private sealed class Stroke
    {
        public LineRenderer line;
        public readonly List<Vector3> points = new List<Vector3>();
        public float lastTouched;
    }

    private readonly List<Stroke> strokes = new List<Stroke>();
    private Stroke active;
    private Vector3 smoothed;
    private float lastHeld;
    private Func<byte[], bool> send;
    private QuestHandDataReceiver calibration;
    private EnvironmentRaycastManager raycaster;
    private Transform eye;
    private Material material;
    private float nextSend;

    public void Configure(Func<byte[], bool> sendPacket, QuestHandDataReceiver receiver, Transform head)
    {
        send = sendPacket;
        calibration = receiver;
        eye = head;
    }

    private void Update()
    {
        if (eye == null) return;

        Draw();

        for (int i = strokes.Count - 1; i >= 0; i--)
        {
            Stroke s = strokes[i];
            if (s == active || Time.unscaledTime - s.lastTouched < lifetimeSeconds) continue;
            Destroy(s.line.gameObject);
            strokes.RemoveAt(i);
        }

        if (Time.unscaledTime < nextSend) return;
        nextSend = Time.unscaledTime + 1f / Mathf.Max(1f, sendRateHz);
        SendSnapshot();
    }

    private void Draw()
    {
        float limit = active != null ? releaseDistance : pressDistance;
        if (!QuestHands.IsPinching(useLeftHand, limit))
        {
            // Ignore short flickers in finger tracking.
            if (active != null && Time.unscaledTime - lastHeld > releaseDelay) active = null;
            return;
        }
        lastHeld = Time.unscaledTime;

        // Fingers opening: freeze the pen so letting go leaves no tail.
        if (active != null && !QuestHands.IsPinching(useLeftHand, moveDistance)) return;

        if (!TryGetPenPoint(out Vector3 point)) return;

        float blend = 1f - Mathf.Exp(-Time.unscaledDeltaTime / Mathf.Max(0.001f, smoothingTime));
        smoothed = active == null ? point : Vector3.Lerp(smoothed, point, blend);
        point = smoothed;

        if (active == null)
        {
            active = new Stroke { line = CreateLine() };
            strokes.Add(active);
        }

        active.lastTouched = Time.unscaledTime;
        List<Vector3> p = active.points;
        if (p.Count > 0 && Vector3.Distance(p[p.Count - 1], point) < pointSpacing) return;

        p.Add(point);
        active.line.positionCount = Mathf.Max(2, p.Count);
        for (int i = 0; i < active.line.positionCount; i++)
            active.line.SetPosition(i, p[Mathf.Min(i, p.Count - 1)]);
    }

    private bool TryGetPenPoint(out Vector3 point)
    {
        point = Vector3.zero;
        if (!QuestHands.TryGetJoint(useLeftHand, XRHandJointID.IndexTip, out Pose index) ||
            !QuestHands.TryGetJoint(useLeftHand, XRHandJointID.ThumbTip, out Pose thumb))
            return false;

        Vector3 local = (index.position + thumb.position) * 0.5f;
        point = eye.parent != null ? eye.parent.TransformPoint(local) : local;
        if (!snapToSurface) return true;

        if (raycaster == null) raycaster = FindObjectOfType<EnvironmentRaycastManager>();
        Vector3 dir = (point - eye.position).normalized;
        // Start past the hand so the depth ray does not hit your own fingers.
        Ray ray = new Ray(point + dir * 0.1f, dir);
        if (raycaster == null || !raycaster.Raycast(ray, out EnvironmentRaycastHit hit, 5f)) return false;

        point = hit.point - dir * 0.01f;
        return true;
    }

    private void SendSnapshot()
    {
        if (send == null) return;

        // Same camera pose the receiver uses for mentor strokes, so both directions match.
        Transform cam = calibration != null && calibration.captureCamera != null ? calibration.captureCamera : eye;
        Vector3 offset = calibration != null ? calibration.captureCameraLocalOffset : Vector3.zero;
        Vector3 origin = cam.TransformPoint(offset);
        Quaternion toCamera = Quaternion.Inverse(cam.rotation);

        var result = new List<TraineeStroke>();
        int budget = maxPointsPerPacket;
        for (int i = strokes.Count - 1; i >= 0 && budget > 0; i--)   // newest first
        {
            List<Vector3> source = strokes[i].points;
            int count = Mathf.Min(budget, source.Count);
            var points = new Vector3[count];
            for (int j = 0; j < count; j++)
            {
                int k = count == 1 ? 0 : Mathf.RoundToInt(j * (source.Count - 1f) / (count - 1));
                points[j] = toCamera * (source[k] - origin);
            }
            result.Add(new TraineeStroke { points = points });
            budget -= count;
        }

        // An empty list is sent too, so the mentor clears expired strokes.
        var packet = new TraineeStrokePacket { packetType = PacketType, strokes = result.ToArray() };
        send(Encoding.UTF8.GetBytes(JsonUtility.ToJson(packet)));
    }

    private LineRenderer CreateLine()
    {
        if (material == null) material = new Material(Shader.Find("HealLink/Unlit"));
        material.color = color;

        var line = new GameObject("Trainee stroke").AddComponent<LineRenderer>();
        line.useWorldSpace = true;
        line.sharedMaterial = material;
        line.startColor = line.endColor = color;
        line.startWidth = line.endWidth = lineWidth;
        line.numCapVertices = 4;
        line.numCornerVertices = 4;
        return line;
    }

    private void OnDestroy()
    {
        foreach (Stroke s in strokes)
            if (s.line != null) Destroy(s.line.gameObject);
        if (material != null) Destroy(material);
    }
}