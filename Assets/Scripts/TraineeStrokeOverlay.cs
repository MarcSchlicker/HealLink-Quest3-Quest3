using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Mentor: projects the trainee's strokes onto the RemoteView video.
/// This is the inverse of QuestHandDataSender.TryProjectOntoRemoteView.
/// </summary>
[DefaultExecutionOrder(200)]
public sealed class TraineeStrokeOverlay : MonoBehaviour
{
    [Tooltip("Raise if the lines move before the video when the trainee turns their head.")]
    public float videoDelaySeconds = 0.1f;
    public float timeoutSeconds = 0.5f;
    public float lineWidth = 0.008f;
    public Color color = Color.yellow;

    private readonly Queue<(float time, TraineeStrokePacket packet)> pending =
        new Queue<(float, TraineeStrokePacket)>();
    private readonly List<LineRenderer> lines = new List<LineRenderer>();
    private readonly List<Vector3> run = new List<Vector3>();
    private TraineeStrokePacket current;
    private float currentTime;
    private int used;
    private QuestHandDataSender calibration;
    private RemoteView view;
    private Material material;

    public void Configure(QuestHandDataSender sender) => calibration = sender;

    public void OnPacket(string json)
    {
        TraineeStrokePacket packet;
        try { packet = JsonUtility.FromJson<TraineeStrokePacket>(json); }
        catch (ArgumentException) { return; }
        if (packet == null || packet.packetType != TraineeStrokeDrawer.PacketType) return;
        pending.Enqueue((Time.unscaledTime, packet));
    }

    private void LateUpdate()
    {
        float now = Time.unscaledTime;
        while (pending.Count > 0 && now - pending.Peek().time >= videoDelaySeconds)
        {
            current = pending.Dequeue().packet;
            currentTime = now;
        }

        if (view == null) view = FindObjectOfType<RemoteView>();
        Camera head = Camera.main;
        used = 0;

        if (current?.strokes != null && view != null && head != null && now - currentTime <= timeoutSeconds)
        {
            foreach (TraineeStroke stroke in current.strokes)
            {
                if (stroke?.points == null) continue;
                run.Clear();
                foreach (Vector3 point in stroke.points)
                {
                    if (TryProject(point, head.transform.position, out Vector3 world)) run.Add(world);
                    else Flush();   // break the line where it leaves the image
                }
                Flush();
            }
        }

        for (int i = used; i < lines.Count; i++) lines[i].enabled = false;
    }

    private bool TryProject(Vector3 point, Vector3 eye, out Vector3 world)
    {
        world = Vector3.zero;
        Vector3 cam = Quaternion.Inverse(Quaternion.Euler(view.cameraPitchDownDegrees, 0f, 0f)) * point;
        if (cam.z < 0.05f) return false;

        Vector2 sent = view.sentRes;
        Vector2 sensor = view.sensorRes;
        if (sent.x <= 0f || sent.y <= 0f || sensor.x <= 0f || sensor.y <= 0f) return false;

        float fx = view.focal.x * (sent.x / sensor.x);
        float fy = view.focal.y * (sent.y / sensor.y);
        float u = cam.x / cam.z * fx / sent.x + 0.5f;
        float v = cam.y / cam.z * fy / sent.y + 0.5f;
        if (u < 0f || u > 1f || v < 0f || v > 1f) return false;
        if (calibration != null && calibration.remoteViewFlipVertical) v = 1f - v;

        Vector3 onQuad = view.transform.TransformPoint(new Vector3(u - 0.5f, v - 0.5f, 0f));
        world = eye + (onQuad - eye).normalized * (point.magnitude * view.PerceivedScale);
        return true;
    }

    private void Flush()
    {
        if (run.Count == 0) return;
        if (used == lines.Count) lines.Add(CreateLine());

        LineRenderer line = lines[used++];
        line.enabled = true;
        line.startWidth = line.endWidth = lineWidth * Mathf.Max(0.01f, view.PerceivedScale);
        line.positionCount = Mathf.Max(2, run.Count);
        for (int i = 0; i < line.positionCount; i++)
            line.SetPosition(i, run[Mathf.Min(i, run.Count - 1)]);
        run.Clear();
    }

    private LineRenderer CreateLine()
    {
        if (material == null)
        {
            // Draw on top, so the video quad never hides the line.
            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null) shader = Shader.Find("HealLink/Unlit");
            material = new Material(shader) { color = color, renderQueue = 5000 };
            material.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            material.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            material.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            material.SetInt("_ZWrite", 0);
            material.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
        }

        var line = new GameObject("Trainee stroke overlay").AddComponent<LineRenderer>();
        line.transform.SetParent(transform, false);
        line.useWorldSpace = true;
        line.sharedMaterial = material;
        line.startColor = line.endColor = color;
        line.numCapVertices = 4;
        line.numCornerVertices = 4;
        return line;
    }

    private void OnDestroy()
    {
        if (material != null) Destroy(material);
    }
}