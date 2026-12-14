using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using Meta.XR;

/// <summary>
/// Meta Quest receiver: applies hand and stroke packets sent by another Quest.
/// </summary>
[DisallowMultipleComponent]
public sealed class QuestHandDataReceiver : MonoBehaviour
{
    [Header("Network")]
    public int listenPort = 5055;
    public bool startReceiverOnEnable = true;

    [Header("WebRTC audio")]
    public bool useWebRtcAudio = true;
    public int webRtcLocalSignalingPort = 5076;
    public int webRtcRemoteSignalingPort = 5077;
    public float webRtcStartupDelaySeconds = 0.75f;
    public bool logWebRtcAudioStatus = true;

    [Header("Remote hand display")]
    [Tooltip("Draw spheres and lines for each remote joint (no rig needed).")]
    public bool showJointVisual = true;
    public float jointSphereDiameter = 0.012f;
    public float jointLineWidth = 0.006f;

    [Header("Optional hand rigs (leave empty to use joint visual only)")]
    public Transform leftHandRoot;
    public Transform rightHandRoot;
    public string leftHandRigName = "";
    public string rightHandRigName = "";
    public bool driveRigBones = true;
    public bool hideRigWhenNotTracked = true;

    [Header("Pose space")]
    [Tooltip("Packets with poseSpace=CameraLocal are placed relative to this camera.")]
    public bool autoFindTargetCamera = true;
    public Transform targetCamera;
    [Tooltip("Packets with poseSpace=Anchor are placed relative to this transform (shared spatial anchor / colocation origin).")]
    public Transform sharedAnchor;
    [Tooltip("Used when poseSpace is World/empty. True = raw world coords, false = relative to this object.")]
    public bool applyWorldPose = true;
    public float remotePositionScale = 1f;
    public Vector3 remotePositionOffset = Vector3.zero;
    public Vector3 remoteRotationOffsetEuler = Vector3.zero;

    [Header("Remote hand look")]
    public Material handMaterialAsset;
    public Color remoteHandColor = new Color(0.12f, 0.72f, 1f, 1f);
    [Range(0.02f, 1f)] public float remoteHandAlpha = 0.45f;
    [Range(0.05f, 1.5f)] public float remoteHandBrightness = 0.8f;

    [Header("Remote drawing")]
    public bool receiveRemoteStrokes = true;
    public Transform remoteStrokeRoot;
    public Material strokeMaterialAsset;
    public Color fallbackStrokeColor = Color.red;
    public float fallbackStrokeWidth = 0.01f;
    public bool useSenderStrokeStyle = true;
    public float remoteStrokeLifetimeSeconds = 10f;

    [Header("Packet queue")]
    public int maxQueuedPackets = 120;
    public int maxPacketsProcessedPerFrame = 30;

    [Tooltip("Air strokes are pushed this far in front of real surfaces so they never end up behind them.")]
    public float surfaceClearance = 0.02f;
    public float minAirDistance = 0.2f;

    public string LastSenderIp { get; private set; } = "";
    public float SecondsSinceLastPacket =>
        hasPacket ? Time.realtimeSinceStartup - lastPacketTime : float.PositiveInfinity;

    [Header("Depth projection of remote strokes")]
    public bool projectStrokesOntoDepth = true;
    public EnvironmentRaycastManager raycastManager;
    [Tooltip("Pose of the passthrough camera that produced the streamed image. Falls back to the target camera (head).")]
    public Transform captureCamera;
    public Vector3 captureCameraLocalOffset = Vector3.zero;
    public float maxRayDistance = 6f;
    public float fallbackDistance = 2f;

    private float lastHitDistance = -1f;

    private string pendingSenderIp;
    private volatile bool pendingPacket;
    private bool hasPacket;
    private float lastPacketTime;

    private readonly object packetLock = new object();
    private readonly Queue<string> packetQueue = new Queue<string>(64);
    private readonly Dictionary<string, Transform> leftBones = new Dictionary<string, Transform>();
    private readonly Dictionary<string, Transform> rightBones = new Dictionary<string, Transform>();
    private readonly Dictionary<string, JointWorldPose> leftWorldJoints = new Dictionary<string, JointWorldPose>(32);
    private readonly Dictionary<string, JointWorldPose> rightWorldJoints = new Dictionary<string, JointWorldPose>(32);
    private readonly Dictionary<string, RemoteStroke> remoteStrokes = new Dictionary<string, RemoteStroke>(32);
    private readonly Dictionary<string, string> activeRemoteStrokeKeys = new Dictionary<string, string>(8);
    private readonly HashSet<string> completedRemoteStrokeSources = new HashSet<string>();
    private readonly HandRigRetargeter leftRigRetargeter = new HandRigRetargeter();
    private readonly HandRigRetargeter rightRigRetargeter = new HandRigRetargeter();
    private readonly HandJointVisual leftJointVisual = new HandJointVisual("RemoteQuestLeftHand");
    private readonly HandJointVisual rightJointVisual = new HandJointVisual("RemoteQuestRightHand");

    private UdpClient udpClient;
    private Thread receiveThread;
    private volatile bool running;
    private Material remoteHandMaterial;
    private Material remoteStrokeMaterial;
    private Transform createdStrokeRoot;
    private int anonymousStrokeId = 1;

    //private WebRtcAudioPeer webRtcAudioPeer;

    [Header("External transport (QuestQuestApp)")]
    public bool useExternalTransport = true;
    public float handTimeoutSeconds = 0.5f;
    private bool handsShown;

    public void EnqueueExternalPacket(string json)
    {
        if (string.IsNullOrEmpty(json)) return;
        lock (packetLock)
        {
            int limit = maxQueuedPackets > 0 ? maxQueuedPackets : 1;
            while (packetQueue.Count >= limit) packetQueue.Dequeue();
            packetQueue.Enqueue(json);
        }
        lastPacketTime = Time.realtimeSinceStartup;
        hasPacket = true;
    }

    private void HideAllHands()
    {
        leftJointVisual.SetActive(false);
        rightJointVisual.SetActive(false);
        if (hideRigWhenNotTracked)
        {
            if (leftHandRoot != null) leftHandRoot.gameObject.SetActive(false);
            if (rightHandRoot != null) rightHandRoot.gameObject.SetActive(false);
        }
        handsShown = false;
    }

    // methods
    //private void StartWebRtcAudio()
    //{
    //    #if UNITY_ANDROID && !UNITY_EDITOR
    //    if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Microphone))
    //        UnityEngine.Android.Permission.RequestUserPermission(UnityEngine.Android.Permission.Microphone);
    //    #endif
    //    if (!useWebRtcAudio) return;

    //    if (webRtcAudioPeer == null)
    //    {
    //        webRtcAudioPeer = GetComponent<WebRtcAudioPeer>();
    //        if (webRtcAudioPeer == null)
    //            webRtcAudioPeer = gameObject.AddComponent<WebRtcAudioPeer>();
    //    }

    //    webRtcAudioPeer.startupDelaySeconds = Mathf.Max(0f, webRtcStartupDelaySeconds);
    //    webRtcAudioPeer.logStatus = logWebRtcAudioStatus;
    //    webRtcAudioPeer.ConfigureAndStart(
    //        false,
    //        "",
    //        Mathf.Clamp(webRtcLocalSignalingPort, 1, 65535),
    //        Mathf.Clamp(webRtcRemoteSignalingPort, 1, 65535)
    //    );
    //}

    //private void StopWebRtcAudio()
    //{
    //    if (webRtcAudioPeer != null)
    //        webRtcAudioPeer.StopPeer();
    //}

    // ---------------------------------------------------------------- lifecycle

    private void OnEnable()
    {

        //StartWebRtcAudio();

        if (!string.IsNullOrEmpty(leftHandRigName) && leftHandRoot == null)
            leftHandRoot = FindTransformByName(leftHandRigName);
        if (!string.IsNullOrEmpty(rightHandRigName) && rightHandRoot == null)
            rightHandRoot = FindTransformByName(rightHandRigName);

        RebuildBoneMaps();
        ApplyRemoteHandStyle();
        ResolveTargetCamera();

        if (startReceiverOnEnable && !useExternalTransport)
            StartReceiver();
    }

    private void OnDisable()
    {
        StopReceiver();
    }

    private void OnDestroy()
    {
        leftJointVisual.Destroy();
        rightJointVisual.Destroy();
        DestroyRemoteStrokes();

        if (remoteHandMaterial != null) { Destroy(remoteHandMaterial); remoteHandMaterial = null; }
        if (remoteStrokeMaterial != null) { Destroy(remoteStrokeMaterial); remoteStrokeMaterial = null; }
    }

    private void Update()
    {
        if (pendingPacket)
        {
            pendingPacket = false;
            LastSenderIp = pendingSenderIp;
            lastPacketTime = Time.realtimeSinceStartup;
            hasPacket = true;
        }

        int processed = 0;
        int limit = Mathf.Max(1, maxPacketsProcessedPerFrame);
        string json;
        while (processed < limit && TryDequeuePacket(out json))
        {
            ProcessPacket(json);
            processed++;
        }
        if (handsShown && SecondsSinceLastPacket > handTimeoutSeconds) HideAllHands();
        CleanupExpiredRemoteStrokes();
    }

    /// <summary>Call after changing colour / alpha / brightness at runtime.</summary>
    public void RefreshStyle()
    {
        ApplyRemoteHandStyle();
    }

    private void CleanupExpiredRemoteStrokes()
    {
        float lifetime = Mathf.Max(0.1f, remoteStrokeLifetimeSeconds);
        float now = Time.unscaledTime;

        List<string> expired = new List<string>();

        foreach (var pair in remoteStrokes)
        {
            RemoteStroke stroke = pair.Value;

            if (stroke == null ||
                now - stroke.LastTouched >= lifetime)
            {
                expired.Add(pair.Key);
            }
        }

        foreach (string key in expired)
        {
            RemoteStroke stroke = remoteStrokes[key];

            if (stroke != null)
            {
                stroke.Destroy();

                activeRemoteStrokeKeys.Remove(stroke.SourceId);
                completedRemoteStrokeSources.Remove(stroke.SourceId);
            }

            remoteStrokes.Remove(key);
        }
    }

    // ---------------------------------------------------------------- audio

    //private void StartWebRtcAudio()
    //{
    //    if (!useWebRtcAudio) return;

    //    if (webRtcAudioPeer == null)
    //    {
    //        webRtcAudioPeer = GetComponent<WebRtcAudioPeer>();
    //        if (webRtcAudioPeer == null)
    //            webRtcAudioPeer = gameObject.AddComponent<WebRtcAudioPeer>();
    //    }

    //    webRtcAudioPeer.startupDelaySeconds = Mathf.Max(0f, webRtcStartupDelaySeconds);
    //    webRtcAudioPeer.logStatus = logWebRtcAudioStatus;
    //    webRtcAudioPeer.ConfigureAndStart(
    //        false,
    //        "",
    //        Mathf.Clamp(webRtcLocalSignalingPort, 1, 65535),
    //        Mathf.Clamp(webRtcRemoteSignalingPort, 1, 65535));
    //}

    //private void StopWebRtcAudio()
    //{
    //    if (webRtcAudioPeer != null)
    //        webRtcAudioPeer.StopPeer();
    //}

    // ---------------------------------------------------------------- networking

    public void StartReceiver()
    {
        if (running) return;

        try
        {
            ClearQueuedPackets();
            udpClient = new UdpClient(listenPort);
            running = true;
            receiveThread = new Thread(ReceiveLoop) { IsBackground = true };
            receiveThread.Start();
        }
        catch (Exception e)
        {
            running = false;
            Debug.LogError("QuestHandDataReceiver could not listen on UDP port " + listenPort + ": " + e.Message);
        }
    }

    public void StopReceiver()
    {
        running = false;

        if (udpClient != null)
        {
            udpClient.Close();
            udpClient = null;
        }

        receiveThread = null;
        ClearQueuedPackets();
    }

    private void ClearQueuedPackets()
    {
        lock (packetLock) { packetQueue.Clear(); }
    }

    private bool TryDequeuePacket(out string json)
    {
        lock (packetLock)
        {
            if (packetQueue.Count > 0)
            {
                json = packetQueue.Dequeue();
                return true;
            }
        }

        json = null;
        return false;
    }

    private void ReceiveLoop()
    {
        IPEndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (running)
        {
            try
            {
                byte[] bytes = udpClient.Receive(ref any);
                pendingSenderIp = any.Address.ToString();
                pendingPacket = true;
                string json = Encoding.UTF8.GetString(bytes);
                lock (packetLock)
                {
                    int limit = maxQueuedPackets > 0 ? maxQueuedPackets : 1;
                    while (packetQueue.Count >= limit) packetQueue.Dequeue();
                    packetQueue.Enqueue(json);
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            catch (Exception e)
            {
                Debug.LogWarning("QuestHandDataReceiver receive error: " + e.Message);
            }
        }
    }

    // ---------------------------------------------------------------- packet handling

    private void ProcessPacket(string json)
    {
        if (string.IsNullOrEmpty(json)) return;

        HandFramePacket packet;
        try { packet = JsonUtility.FromJson<HandFramePacket>(json); }
        catch (Exception e)
        {
            Debug.LogWarning("QuestHandDataReceiver could not parse packet: " + e.Message);
            return;
        }

        if (packet == null) return;

        Transform space;
        if (!TryResolvePoseSpace(packet.poseSpace, out space)) return;

        if (packet.hands != null)
        {
            for (int i = 0; i < packet.hands.Length; i++)
                ApplyHand(packet.hands[i], space);
        }

        ApplyStrokeEvents(packet.strokeEvents, space);
    }

    /// <summary>
    /// Returns false when the packet needs a space we don't have yet (e.g. no camera).
    /// space == null means "world / this object" handling.
    /// </summary>
    private bool TryResolvePoseSpace(string poseSpace, out Transform space)
    {
        space = null;

        if (string.Equals(poseSpace, "CameraLocal", StringComparison.OrdinalIgnoreCase))
        {
            space = ResolveTargetCamera();
            return space != null;
        }

        if (string.Equals(poseSpace, "Anchor", StringComparison.OrdinalIgnoreCase))
        {
            space = sharedAnchor;
            return space != null;
        }

        return true;
    }

    private Transform ResolveTargetCamera()
    {
        if (targetCamera != null) return targetCamera;
        if (!autoFindTargetCamera) return null;

        Camera main = Camera.main;
        if (main != null)
        {
            targetCamera = main.transform;
            return targetCamera;
        }

        Camera[] cams = Camera.allCameras;
        for (int i = 0; i < cams.Length; i++)
        {
            if (cams[i] != null && cams[i].enabled)
            {
                targetCamera = cams[i].transform;
                return targetCamera;
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- hands

    private static string NormalizeXrHandBoneByIndex(int index)
    {
        switch (index)
        {
            case 0: return "palm";
            case 1: return "wrist";
            case 2: return "thumb_1";   // metacarpal
            case 3: return "thumb_2";   // proximal
            case 4: return "thumb_3";   // distal
            case 5: return "thumb_end";
            case 6: return "pointer_metacarpal";
            case 7: return "pointer_1";
            case 8: return "pointer_2";
            case 9: return "pointer_3";
            case 10: return "pointer_end";
            case 11: return "middle_metacarpal";
            case 12: return "middle_1";
            case 13: return "middle_2";
            case 14: return "middle_3";
            case 15: return "middle_end";
            case 16: return "ring_metacarpal";
            case 17: return "ring_1";
            case 18: return "ring_2";
            case 19: return "ring_3";
            case 20: return "ring_end";
            case 21: return "pinky_metacarpal";
            case 22: return "pinky_1";
            case 23: return "pinky_2";
            case 24: return "pinky_3";
            case 25: return "pinky_end";
            default: return null;
        }
    }

    private bool loggedNames;
    private void ApplyHand(HandFrame hand, Transform space)
    {
        if (hand == null) return;

        bool isLeft = string.Equals(hand.handedness, "Left", StringComparison.OrdinalIgnoreCase);
        Transform root = isLeft ? leftHandRoot : rightHandRoot;
        Dictionary<string, Transform> bones = isLeft ? leftBones : rightBones;
        Dictionary<string, JointWorldPose> worldJoints = isLeft ? leftWorldJoints : rightWorldJoints;
        HandJointVisual visual = isLeft ? leftJointVisual : rightJointVisual;
        HandRigRetargeter retargeter = isLeft ? leftRigRetargeter : rightRigRetargeter;

        worldJoints.Clear();

        if (hideRigWhenNotTracked && root != null)
            root.gameObject.SetActive(hand.isTracked);

        if (!hand.isTracked)
        {
            visual.SetActive(false);
            return;
        }

        handsShown = true;

        AddWorldJoint(worldJoints, "wrist", hand.wrist, space);

        if (hand.joints != null)
        {
            for (int i = 0; i < hand.joints.Length; i++)
            {
                JointPose joint = hand.joints[i];
                string key = hand.joints.Length == 26
                    ? NormalizeXrHandBoneByIndex(i)
                    : NormalizeIncomingJointName(joint.name);
                AddWorldJoint(worldJoints, key, joint.pose, space);
            }
        }

        if (isLeft) loggedNames = true;

        if (worldJoints.Count == 0)
        {
            visual.SetActive(false);
            return;
        }

        if (showJointVisual)
        {
            visual.Update(transform, worldJoints, GetOrCreateRemoteHandMaterial(),
                ResolveRemoteHandColor(), jointSphereDiameter, jointLineWidth);
        }
        else
        {
            visual.SetActive(false);
        }

        if (root == null) return;

        if (!driveRigBones || !retargeter.ApplyRoot(root, worldJoints))
        {
            JointWorldPose wristPose;
            if (worldJoints.TryGetValue("wrist", out wristPose))
                root.SetPositionAndRotation(wristPose.position, wristPose.rotation);
        }

        if (driveRigBones)
            retargeter.Apply(bones, worldJoints);


    }

    private void AddWorldJoint(Dictionary<string, JointWorldPose> joints, string key, PoseData pose, Transform space)
    {
        if (string.IsNullOrEmpty(key) || !pose.isValid) return;

        JointWorldPose world;
        if (TryGetWorldPose(pose, space, out world))
            joints[key] = world;
    }

    private bool TryGetWorldPose(PoseData pose, Transform space, out JointWorldPose world)
    {
        world = new JointWorldPose { position = Vector3.zero, rotation = Quaternion.identity };
        if (!pose.isValid) return false;

        if (space != null)
        {
            Vector3 localPos = pose.position * remotePositionScale + remotePositionOffset;
            Quaternion localRot = Quaternion.Euler(remoteRotationOffsetEuler) * pose.rotation;
            world.position = space.TransformPoint(localPos);
            world.rotation = space.rotation * localRot;
            return true;
        }

        if (applyWorldPose)
        {
            world.position = pose.position;
            world.rotation = pose.rotation;
            return true;
        }

        world.position = transform.TransformPoint(pose.position);
        world.rotation = transform.rotation * pose.rotation;
        return true;
    }

    private bool TryGetWorldPosition(PoseData pose, Transform space, out Vector3 position)
    {
        JointWorldPose world;
        if (TryGetWorldPose(pose, space, out world))
        {
            position = world.position;
            return true;
        }

        position = Vector3.zero;
        return false;
    }

    // ---------------------------------------------------------------- strokes

    private void ApplyStrokeEvents(StrokeEvent[] events, Transform space)
    {
        if (!receiveRemoteStrokes || events == null) return;

        for (int i = 0; i < events.Length; i++)
        {
            StrokeEvent e = events[i];
            if (e == null || !e.point.isValid) continue;

            Vector3 worldPoint;
            if (projectStrokesOntoDepth && e.hasRay)
            {
                if (!TryProjectRayOntoDepth(e.rayDirection, e.depth, e.freeDepth, out worldPoint)) continue;
            }
            else if (!TryGetWorldPosition(e.point, space, out worldPoint))
            {
                continue;
            }

            string sourceId = GetStrokeSourceId(e);
            string action = string.IsNullOrEmpty(e.action) ? "point" : e.action.Trim().ToLowerInvariant();

            if (action == "begin")
            {
                BeginRemoteStroke(sourceId, e, worldPoint);
            }
            else if (action == "end")
            {
                AppendRemoteStroke(sourceId, e, worldPoint);
                FinishRemoteStroke(sourceId);
            }
            else
            {
                AppendRemoteStroke(sourceId, e, worldPoint);
            }
        }
    }

    private void BeginRemoteStroke(string sourceId, StrokeEvent e, Vector3 worldPoint)
    {
        if (string.IsNullOrEmpty(sourceId)) return;

        completedRemoteStrokeSources.Remove(sourceId);
        string key = CreateUniqueStrokeKey(sourceId);
        RemoteStroke stroke = CreateRemoteStroke(key, e, sourceId);
        remoteStrokes[key] = stroke;
        activeRemoteStrokeKeys[sourceId] = key;
        stroke.Append(worldPoint);
    }

    private bool loggedCam;

    private bool TryProjectRayOntoDepth(Vector3 cameraLocalDir, float senderDepth, bool freeDepth, out Vector3 worldPoint)
    {
        worldPoint = Vector3.zero;

        Transform cam = captureCamera != null ? captureCamera : ResolveTargetCamera();
        if (cam == null) return false;

        Vector3 origin = cam.TransformPoint(captureCameraLocalOffset);
        Vector3 dir = (cam.rotation * cameraLocalDir).normalized;
        Ray ray = new Ray(origin, dir);

        if (raycastManager == null) raycastManager = FindObjectOfType<EnvironmentRaycastManager>();

        float surfaceDist = -1f;
        if (raycastManager != null && raycastManager.Raycast(ray, out EnvironmentRaycastHit hit, maxRayDistance))
        {
            surfaceDist = Vector3.Distance(origin, hit.point);
            lastHitDistance = surfaceDist;
        }

        // Air drawing: use the mentor's depth, but never go behind a surface.
        if (freeDepth && senderDepth > 0f)
        {
            float d = senderDepth;
            if (surfaceDist > 0f)
                d = Mathf.Min(d, Mathf.Max(minAirDistance, surfaceDist - surfaceClearance));
            worldPoint = ray.GetPoint(d);
            return true;
        }

        // Pinch / stereo strokes: snap to the surface as before.
        if (surfaceDist > 0f)
        {
            worldPoint = ray.GetPoint(surfaceDist);
            return true;
        }

        float fd = lastHitDistance > 0f ? lastHitDistance : fallbackDistance;
        worldPoint = ray.GetPoint(fd);

        if (!loggedCam)
        {
            loggedCam = true;
            Vector3 f = cam.forward;
            Debug.Log($"[Ray] cam={cam.name} pitchDown={-Mathf.Asin(f.y) * Mathf.Rad2Deg:F2} offset={captureCameraLocalOffset}");
        }

        return true;
    }

    //old working with no air depth
    //private bool TryProjectRayOntoDepth(Vector3 cameraLocalDir, out Vector3 worldPoint)
    //{
    //    worldPoint = Vector3.zero;

    //    Transform cam = captureCamera != null ? captureCamera : ResolveTargetCamera();
    //    if (cam == null) return false;

    //    Vector3 origin = cam.TransformPoint(captureCameraLocalOffset);
    //    Vector3 dir = (cam.rotation * cameraLocalDir).normalized;
    //    Ray ray = new Ray(origin, dir);

    //    if (raycastManager == null) raycastManager = FindObjectOfType<EnvironmentRaycastManager>();

    //    if (raycastManager != null && raycastManager.Raycast(ray, out EnvironmentRaycastHit hit, maxRayDistance))
    //    {
    //        worldPoint = hit.point;
    //        lastHitDistance = Vector3.Distance(origin, hit.point);
    //        return true;
    //    }

    //    // No depth here (outside the headset's depth frustum, too far, etc.)
    //    float d = lastHitDistance > 0f ? lastHitDistance : fallbackDistance;
    //    worldPoint = ray.GetPoint(d);
    //    return true;
    //}

    private void AppendRemoteStroke(string sourceId, StrokeEvent e, Vector3 worldPoint)
    {
        RemoteStroke stroke = GetOrCreateActiveRemoteStroke(sourceId, e);
        if (stroke != null) stroke.Append(worldPoint);
    }

    private void FinishRemoteStroke(string sourceId)
    {
        if (string.IsNullOrEmpty(sourceId)) return;

        string key;
        RemoteStroke stroke;
        if (activeRemoteStrokeKeys.TryGetValue(sourceId, out key) &&
            remoteStrokes.TryGetValue(key, out stroke) && stroke != null)
        {
            stroke.Complete();
        }

        activeRemoteStrokeKeys.Remove(sourceId);
        completedRemoteStrokeSources.Add(sourceId);
    }

    private RemoteStroke GetOrCreateActiveRemoteStroke(string sourceId, StrokeEvent e)
    {
        if (string.IsNullOrEmpty(sourceId) || completedRemoteStrokeSources.Contains(sourceId))
            return null;

        string key;
        RemoteStroke stroke;
        if (activeRemoteStrokeKeys.TryGetValue(sourceId, out key) &&
            remoteStrokes.TryGetValue(key, out stroke) && stroke != null && !stroke.IsComplete)
        {
            return stroke;
        }

        if (remoteStrokes.TryGetValue(sourceId, out stroke) && stroke != null)
        {
            if (stroke.IsComplete) return null;
            activeRemoteStrokeKeys[sourceId] = sourceId;
            return stroke;
        }

        key = CreateUniqueStrokeKey(sourceId);
        stroke = CreateRemoteStroke(key, e, sourceId);
        remoteStrokes[key] = stroke;
        activeRemoteStrokeKeys[sourceId] = key;
        return stroke;
    }

    private RemoteStroke CreateRemoteStroke(string key, StrokeEvent e, string sourceId)
    {
        GameObject go = new GameObject("RemoteQuestStroke_" + key);
        Transform parent = GetRemoteStrokeRoot();
        if (parent != null) go.transform.SetParent(parent, false);

        LineRenderer line = go.AddComponent<LineRenderer>();
        line.useWorldSpace = true;
        line.alignment = LineAlignment.View;
        line.textureMode = LineTextureMode.Stretch;
        line.numCapVertices = 6;
        line.numCornerVertices = 6;
        line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        line.receiveShadows = false;
        line.sharedMaterial = GetOrCreateRemoteStrokeMaterial();

        Color color = (useSenderStrokeStyle && e != null && e.color.a > 0.001f) ? e.color : fallbackStrokeColor;
        float width = (useSenderStrokeStyle && e != null && e.width > 0.0001f) ? e.width : fallbackStrokeWidth;
        return new RemoteStroke(go, line, color, width, sourceId);
    }

    private Transform GetRemoteStrokeRoot()
    {
        if (remoteStrokeRoot != null) return remoteStrokeRoot;

        if (createdStrokeRoot == null)
        {
            GameObject root = new GameObject("RemoteQuestPersistentStrokes");
            root.transform.SetParent(transform, false);
            createdStrokeRoot = root.transform;
        }

        return createdStrokeRoot;
    }

    private string CreateUniqueStrokeKey(string sourceId)
    {
        string baseKey = !string.IsNullOrEmpty(sourceId) ? sourceId : "remote-stroke-" + anonymousStrokeId++;
        string key = baseKey;
        int suffix = 2;
        while (remoteStrokes.ContainsKey(key))
        {
            key = baseKey + "-" + suffix;
            suffix++;
        }

        return key;
    }

    private string GetStrokeSourceId(StrokeEvent e)
    {
        if (e != null && !string.IsNullOrEmpty(e.id)) return e.id;
        return "anonymous-stroke-" + anonymousStrokeId++;
    }

    private Material GetOrCreateRemoteStrokeMaterial()
    {
        if (remoteStrokeMaterial != null) return remoteStrokeMaterial;

        if (strokeMaterialAsset != null)
        {
            remoteStrokeMaterial = new Material(strokeMaterialAsset);
            return remoteStrokeMaterial;
        }

        Shader shader = FindUnlitShader();
        if (shader == null) return null;

        remoteStrokeMaterial = new Material(shader);
        if (remoteStrokeMaterial.HasProperty("_Color")) remoteStrokeMaterial.SetColor("_Color", Color.white);
        if (remoteStrokeMaterial.HasProperty("_BaseColor")) remoteStrokeMaterial.SetColor("_BaseColor", Color.white);
        return remoteStrokeMaterial;
    }

    private void DestroyRemoteStrokes()
    {
        foreach (RemoteStroke stroke in remoteStrokes.Values)
        {
            if (stroke != null) stroke.Destroy();
        }

        remoteStrokes.Clear();
        activeRemoteStrokeKeys.Clear();
        completedRemoteStrokeSources.Clear();

        if (createdStrokeRoot != null)
        {
            Destroy(createdStrokeRoot.gameObject);
            createdStrokeRoot = null;
        }
    }

    // ---------------------------------------------------------------- materials

    private void ApplyRemoteHandStyle()
    {
        Material material = GetOrCreateRemoteHandMaterial();
        if (material == null) return;

        ApplyMaterialToHand(leftHandRoot, material);
        ApplyMaterialToHand(rightHandRoot, material);
    }

    private Material GetOrCreateRemoteHandMaterial()
    {
        if (remoteHandMaterial == null)
        {
            if (handMaterialAsset != null)
            {
                remoteHandMaterial = new Material(handMaterialAsset);
            }
            else
            {
                Shader shader = FindUnlitShader();
                if (shader != null) remoteHandMaterial = new Material(shader);
            }
        }

        if (remoteHandMaterial != null)
            ConfigureTransparentMaterial(remoteHandMaterial, ResolveRemoteHandColor());

        return remoteHandMaterial;
    }

    private Color ResolveRemoteHandColor()
    {
        float b = Mathf.Max(0f, remoteHandBrightness);
        return new Color(
            Mathf.Clamp01(remoteHandColor.r * b),
            Mathf.Clamp01(remoteHandColor.g * b),
            Mathf.Clamp01(remoteHandColor.b * b),
            Mathf.Clamp01(remoteHandColor.a * remoteHandAlpha));
    }

    private static Shader FindUnlitShader()
    {
        // NOTE: Shader.Find only works in builds if the shader is included
        // (Project Settings > Graphics > Always Included Shaders) or referenced by a material.
        string[] names =
        {
            "Sprites/Default",
            "Unlit/Color",
            "Universal Render Pipeline/Unlit",
            "Standard"
        };

        for (int i = 0; i < names.Length; i++)
        {
            Shader s = Shader.Find(names[i]);
            if (s != null) return s;
        }

        return null;
    }

    private static void ApplyMaterialToHand(Transform root, Material material)
    {
        if (root == null || material == null) return;

        Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] == null) continue;
            renderers[i].sharedMaterial = material;
            renderers[i].shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderers[i].receiveShadows = false;
        }
    }

    private static void ConfigureTransparentMaterial(Material material, Color color)
    {
        material.SetOverrideTag("RenderType", "Transparent");

        if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
        if (material.HasProperty("_Color")) material.SetColor("_Color", color);
        if (material.HasProperty("_TintColor")) material.SetColor("_TintColor", color);
        if (material.HasProperty("_Mode")) material.SetFloat("_Mode", 3f);
        if (material.HasProperty("_Surface")) material.SetFloat("_Surface", 1f);
        if (material.HasProperty("_SrcBlend")) material.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        if (material.HasProperty("_DstBlend")) material.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        if (material.HasProperty("_ZWrite")) material.SetInt("_ZWrite", 0);

        material.DisableKeyword("_ALPHATEST_ON");
        material.EnableKeyword("_ALPHABLEND_ON");
        material.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        material.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
    }

    // ---------------------------------------------------------------- bone maps / names

    private void RebuildBoneMaps()
    {
        leftBones.Clear();
        rightBones.Clear();
        BuildBoneMap(leftHandRoot, true, leftBones);
        BuildBoneMap(rightHandRoot, false, rightBones);
        leftRigRetargeter.Rebuild(leftHandRoot, leftBones);
        rightRigRetargeter.Rebuild(rightHandRoot, rightBones);
    }

    private static void BuildBoneMap(Transform root, bool isLeft, Dictionary<string, Transform> map)
    {
        if (root == null) return;

        Transform[] all = root.GetComponentsInChildren<Transform>(true);
        for (int i = 0; i < all.Length; i++)
        {
            string key = NormalizeTargetBoneName(all[i].name, isLeft);
            if (!string.IsNullOrEmpty(key) && !map.ContainsKey(key))
                map.Add(key, all[i]);
        }
    }

    private static Transform FindTransformByName(string targetName)
    {
        Transform[] all = Resources.FindObjectsOfTypeAll<Transform>();
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i] != null && all[i].name == targetName)
                return all[i];
        }

        return null;
    }

    /// <summary>Names of bones in YOUR rig (MRTK-style: Thumb_1, Index_2, Pinky_End, Wrist...).</summary>
    private static string NormalizeTargetBoneName(string source, bool isLeft)
    {
        if (string.IsNullOrEmpty(source)) return null;

        string value = source.ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
        value = StripPrefix(value, isLeft ? "l_" : "r_");
        value = StripPrefix(value, isLeft ? "left_" : "right_");

        if (value.Contains("wrist")) return "wrist";

        string finger = ReadFingerName(value);
        if (finger == null) return null;

        if (value.Contains("end") || value.Contains("tip")) return finger + "_end";
        if (value.EndsWith("1", StringComparison.Ordinal)) return finger + "_1";
        if (value.EndsWith("2", StringComparison.Ordinal)) return finger + "_2";
        if (value.EndsWith("3", StringComparison.Ordinal)) return finger + "_3";
        return null;
    }

    /// <summary>Joint names coming from the sender (OVRSkeleton.BoneId.ToString() or XRHand style).</summary>
    private static string NormalizeIncomingJointName(string source)
    {
        if (string.IsNullOrEmpty(source)) return null;

        string value = source.ToLowerInvariant()
            .Replace("ovrskeleton.boneid.", string.Empty)
            .Replace("ovrplugin.boneid.", string.Empty)
            .Replace("-", "_")
            .Replace(" ", "_");

        if (value.Contains("body_") || value.Contains("fullbody_") || value.Contains("forearm"))
            return null;

        if (value.Contains("wrist")) return "wrist";
        if (value.Contains("palm")) return "palm";

        string finger = ReadFingerName(value);
        if (finger == null) return null;

        if (value.Contains("tip") || value.Contains("end")) return finger + "_end";

        if (finger == "thumb")
        {
            if (value.Contains("thumb0")) return "thumb_metacarpal";
            if (value.Contains("metacarpal") || value.Contains("thumb1")) return "thumb_1";
            if (value.Contains("proximal") || value.Contains("thumb2")) return "thumb_2";
            if (value.Contains("distal") || value.Contains("thumb3")) return "thumb_3";
        }

        if (value.Contains("metacarpal") || value.Contains("pinky0") || value.Contains("little0"))
            return finger + "_metacarpal";

        if (value.Contains("proximal") || value.EndsWith("1", StringComparison.Ordinal))
            return finger + "_1";

        if (value.Contains("intermediate") || value.EndsWith("2", StringComparison.Ordinal))
            return finger + "_2";

        if (value.Contains("distal") || value.EndsWith("3", StringComparison.Ordinal))
            return finger + "_3";

        return null;
    }

    private static string StripPrefix(string value, string prefix)
    {
        if (!string.IsNullOrEmpty(value) && !string.IsNullOrEmpty(prefix) &&
            value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return value.Substring(prefix.Length);
        }

        return value;
    }

    private static string ReadFingerName(string value)
    {
        if (value.Contains("thumb")) return "thumb";
        if (value.Contains("index") || value.Contains("pointer")) return "pointer";
        if (value.Contains("middle")) return "middle";
        if (value.Contains("ring")) return "ring";
        if (value.Contains("pinky") || value.Contains("little")) return "pinky";
        return null;
    }

    // ---------------------------------------------------------------- types

    private struct JointWorldPose
    {
        public Vector3 position;
        public Quaternion rotation;
    }

    private sealed class RemoteStroke
    {
        private readonly GameObject gameObject;
        private readonly LineRenderer line;
        private readonly List<Vector3> points = new List<Vector3>(64);
        private readonly Color color;
        private readonly float width;
        public string SourceId { get; private set; }
        public float LastTouched { get; private set; }

        public bool IsComplete { get; private set; }

        public RemoteStroke( GameObject gameObject, LineRenderer line, Color color, float width, string sourceId)
        {
            this.gameObject = gameObject;
            this.line = line;
            this.color = color;
            this.width = Mathf.Max(0.0001f, width);

            SourceId = sourceId;
            LastTouched = Time.unscaledTime;

            if (line != null)
            {
                line.startColor = color;
                line.endColor = color;
                line.startWidth = this.width;
                line.endWidth = this.width;
            }
        }

        public void Append(Vector3 p)
        {
            if (IsComplete) return;

            LastTouched = Time.unscaledTime;

            if (points.Count > 0 &&
                Vector3.Distance(points[points.Count - 1], p) < 0.0001f)
                return;

            points.Add(p);
            UpdateLine();
        }

        public void Complete()
        {
            IsComplete = true;
            LastTouched = Time.unscaledTime;
            UpdateLine();
        }

        public void Destroy()
        {
            if (gameObject != null) UnityEngine.Object.Destroy(gameObject);
        }

        private void UpdateLine()
        {
            if (line == null || points.Count == 0) return;

            if (points.Count == 1)
            {
                line.positionCount = 2;
                line.SetPosition(0, points[0]);
                line.SetPosition(1, points[0]);
                return;
            }

            line.positionCount = points.Count;
            for (int i = 0; i < points.Count; i++) line.SetPosition(i, points[i]);
        }
    }

    // Maps remote joint poses onto an existing hand rig (optional).
    private sealed class HandRigRetargeter
    {
        private static readonly string[] RetargetOrder =
        {
            "thumb_1", "thumb_2", "thumb_3",
            "pointer_1", "pointer_2", "pointer_3",
            "middle_1", "middle_2", "middle_3",
            "ring_1", "ring_2", "ring_3",
            "pinky_1", "pinky_2", "pinky_3"
        };

        private static readonly string[] PalmFingers = { "pointer", "middle", "ring", "pinky" };

        private readonly Dictionary<string, BoneBinding> bindings = new Dictionary<string, BoneBinding>(20);
        private readonly Dictionary<string, Vector3> scratch = new Dictionary<string, Vector3>(32);
        private Transform boundRoot;
        private Vector3 bindOriginInRootSpace;
        private Quaternion bindRootRotation = Quaternion.identity;
        private Quaternion bindHandFrameRotation = Quaternion.identity;
        private bool hasRootBinding;

        public void Rebuild(Transform root, Dictionary<string, Transform> bones)
        {
            bindings.Clear();
            boundRoot = root;
            hasRootBinding = false;

            if (root == null || bones == null) return;

            scratch.Clear();
            foreach (KeyValuePair<string, Transform> kv in bones)
            {
                if (kv.Value != null) scratch[kv.Key] = kv.Value.position;
            }

            Vector3 origin;
            Quaternion frame;
            if (TryBuildHandFrame(scratch, out origin, out frame))
            {
                bindOriginInRootSpace = root.InverseTransformPoint(origin);
                bindRootRotation = root.rotation;
                bindHandFrameRotation = frame;
                hasRootBinding = true;
            }

            for (int i = 0; i < RetargetOrder.Length; i++)
            {
                string key = RetargetOrder[i];
                string childKey = GetChildKey(key);

                Transform bone, child;
                if (!bones.TryGetValue(key, out bone) || !bones.TryGetValue(childKey, out child) ||
                    bone == null || child == null)
                {
                    continue;
                }

                Vector3 dir = child.position - bone.position;
                if (dir.sqrMagnitude < 0.000001f) continue;

                bindings[key] = new BoneBinding
                {
                    bone = bone,
                    childKey = childKey,
                    bindLocalRotation = bone.localRotation,
                    bindDirectionInBoneSpace = bone.InverseTransformDirection(dir).normalized
                };
            }
            Debug.Log("Retarget bindings: " + bindings.Count + " (expected 15)");
        }

        public bool ApplyRoot(Transform root, Dictionary<string, JointWorldPose> joints)
        {
            if (root == null || joints == null || joints.Count == 0 || !hasRootBinding || boundRoot != root)
                return false;

            scratch.Clear();
            foreach (KeyValuePair<string, JointWorldPose> kv in joints)
                scratch[kv.Key] = kv.Value.position;

            Vector3 targetOrigin;
            Quaternion targetFrame;
            if (!TryBuildHandFrame(scratch, out targetOrigin, out targetFrame))
                return false;

            Quaternion rootRotation = targetFrame * Quaternion.Inverse(bindHandFrameRotation) * bindRootRotation;
            Vector3 rootPosition = targetOrigin - (rootRotation * bindOriginInRootSpace);
            root.SetPositionAndRotation(rootPosition, rootRotation);
            return true;
        }

        public void Apply(Dictionary<string, Transform> bones, Dictionary<string, JointWorldPose> joints)
        {
            if (joints == null || joints.Count == 0) return;
            if (bindings.Count == 0) Rebuild(boundRoot, bones);

            for (int i = 0; i < RetargetOrder.Length; i++)
            {
                BoneBinding binding;
                if (!bindings.TryGetValue(RetargetOrder[i], out binding) || binding.bone == null) continue;

                JointWorldPose start, end;
                if (!joints.TryGetValue(RetargetOrder[i], out start) ||
                    !joints.TryGetValue(binding.childKey, out end))
                {
                    continue;
                }

                Vector3 desired = end.position - start.position;
                if (desired.sqrMagnitude < 0.000001f) continue;

                Quaternion parentRot = binding.bone.parent != null ? binding.bone.parent.rotation : Quaternion.identity;
                Quaternion bindWorldRot = parentRot * binding.bindLocalRotation;
                Vector3 bindWorldDir = bindWorldRot * binding.bindDirectionInBoneSpace;
                if (bindWorldDir.sqrMagnitude < 0.000001f) continue;

                Quaternion correction = Quaternion.FromToRotation(bindWorldDir, desired.normalized);
                binding.bone.rotation = correction * bindWorldRot;
            }
        }

        private static string GetChildKey(string key)
        {
            if (key.EndsWith("_1", StringComparison.Ordinal)) return key.Substring(0, key.Length - 1) + "2";
            if (key.EndsWith("_2", StringComparison.Ordinal)) return key.Substring(0, key.Length - 1) + "3";
            return key.Substring(0, key.Length - 1) + "end";
        }

        private static bool TryBuildHandFrame(Dictionary<string, Vector3> p, out Vector3 origin, out Quaternion rotation)
        {
            rotation = Quaternion.identity;

            if (!p.TryGetValue("wrist", out origin) && !p.TryGetValue("palm", out origin))
                return false;

            Vector3 sum = Vector3.zero;
            int count = 0;
            for (int i = 0; i < PalmFingers.Length; i++)
            {
                Vector3 pos;
                if (TryGetFingerBase(p, PalmFingers[i], out pos)) { sum += pos; count++; }
            }

            if (count == 0) return false;
            Vector3 fingerCenter = sum / count;

            Vector3 a, b, across;
            if (TryGetFingerBase(p, "pointer", out a) && TryGetFingerBase(p, "pinky", out b)) across = a - b;
            else if (TryGetFingerBase(p, "pointer", out a) && TryGetFingerBase(p, "ring", out b)) across = a - b;
            else if (TryGetFingerBase(p, "middle", out a) && TryGetFingerBase(p, "pinky", out b)) across = a - b;
            else return false;

            Vector3 forward = fingerCenter - origin;
            if (forward.sqrMagnitude < 0.000001f || across.sqrMagnitude < 0.000001f) return false;

            forward.Normalize();
            across -= Vector3.Project(across, forward);
            if (across.sqrMagnitude < 0.000001f) return false;

            across.Normalize();
            Vector3 up = Vector3.Cross(across, forward);
            if (up.sqrMagnitude < 0.000001f) return false;

            rotation = Quaternion.LookRotation(forward, up.normalized);
            return true;
        }

        private static bool TryGetFingerBase(Dictionary<string, Vector3> p, string finger, out Vector3 pos)
        {
            return p.TryGetValue(finger + "_1", out pos) || p.TryGetValue(finger + "_metacarpal", out pos);
        }

        private struct BoneBinding
        {
            public Transform bone;
            public string childKey;
            public Quaternion bindLocalRotation;
            public Vector3 bindDirectionInBoneSpace;
        }
    }

    // Spheres + lines drawn for each remote joint.
    private sealed class HandJointVisual
    {
        private readonly string name;
        private readonly Dictionary<string, Transform> joints = new Dictionary<string, Transform>(32);
        private readonly List<LineRenderer> lines = new List<LineRenderer>(32);
        private GameObject root;

        public HandJointVisual(string name) { this.name = name; }

        public void Update(Transform parent, Dictionary<string, JointWorldPose> poses, Material material,
            Color color, float sphereDiameter, float lineWidth)
        {
            EnsureRoot(parent);

            if (poses == null || poses.Count == 0) { SetActive(false); return; }

            root.SetActive(true);
            HideJoints();
            UpdateJoints(poses, material, sphereDiameter);

            int li = 0;
            li = DrawSegment(poses, li, "wrist", "palm", material, color, lineWidth);
            li = DrawFinger(poses, li, "thumb", material, color, lineWidth);
            li = DrawFinger(poses, li, "pointer", material, color, lineWidth);
            li = DrawFinger(poses, li, "middle", material, color, lineWidth);
            li = DrawFinger(poses, li, "ring", material, color, lineWidth);
            li = DrawFinger(poses, li, "pinky", material, color, lineWidth);
            HideLinesFrom(li);
        }

        public void SetActive(bool active)
        {
            if (root != null) root.SetActive(active);
        }

        public void Destroy()
        {
            if (root != null) { UnityEngine.Object.Destroy(root); root = null; }
            joints.Clear();
            lines.Clear();
        }

        private void EnsureRoot(Transform parent)
        {
            if (root != null) return;
            root = new GameObject(name);
            if (parent != null) root.transform.SetParent(parent, false);
        }

        private void HideJoints()
        {
            foreach (Transform j in joints.Values)
            {
                if (j != null) j.gameObject.SetActive(false);
            }
        }

        private void UpdateJoints(Dictionary<string, JointWorldPose> poses, Material material, float diameter)
        {
            foreach (KeyValuePair<string, JointWorldPose> pair in poses)
            {
                Transform j = GetJoint(pair.Key, material);
                j.position = pair.Value.position;
                j.rotation = pair.Value.rotation;
                j.localScale = Vector3.one * Mathf.Max(0.001f, diameter);
                j.gameObject.SetActive(true);
            }
        }

        private Transform GetJoint(string key, Material material)
        {
            Transform j;
            if (joints.TryGetValue(key, out j) && j != null)
            {
                ApplyMaterial(j.gameObject, material);
                return j;
            }

            GameObject sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = key;
            sphere.transform.SetParent(root.transform, false);

            Collider c = sphere.GetComponent<Collider>();
            if (c != null) UnityEngine.Object.Destroy(c);

            ApplyMaterial(sphere, material);
            joints[key] = sphere.transform;
            return sphere.transform;
        }

        private int DrawFinger(Dictionary<string, JointWorldPose> poses, int li, string finger,
            Material mat, Color color, float width)
        {
            string start = poses.ContainsKey("palm") ? "palm" : "wrist";
            string first = finger + "_1";
            string meta = finger + "_metacarpal";

            if (poses.ContainsKey(meta))
            {
                li = DrawSegment(poses, li, start, meta, mat, color, width);
                li = DrawSegment(poses, li, meta, first, mat, color, width);
            }
            else
            {
                li = DrawSegment(poses, li, start, first, mat, color, width);
            }

            li = DrawSegment(poses, li, first, finger + "_2", mat, color, width);
            li = DrawSegment(poses, li, finger + "_2", finger + "_3", mat, color, width);
            li = DrawSegment(poses, li, finger + "_3", finger + "_end", mat, color, width);
            return li;
        }

        private int DrawSegment(Dictionary<string, JointWorldPose> poses, int li, string a, string b,
            Material mat, Color color, float width)
        {
            JointWorldPose pa, pb;
            if (!poses.TryGetValue(a, out pa) || !poses.TryGetValue(b, out pb)) return li;

            LineRenderer line = GetLine(li, mat);
            line.sharedMaterial = mat;
            line.startColor = color;
            line.endColor = color;
            line.startWidth = Mathf.Max(0.001f, width);
            line.endWidth = Mathf.Max(0.001f, width);
            line.SetPosition(0, pa.position);
            line.SetPosition(1, pb.position);
            line.gameObject.SetActive(true);
            return li + 1;
        }

        private LineRenderer GetLine(int index, Material material)
        {
            while (lines.Count <= index)
            {
                GameObject go = new GameObject("JointLink");
                go.transform.SetParent(root.transform, false);

                LineRenderer line = go.AddComponent<LineRenderer>();
                line.useWorldSpace = true;
                line.positionCount = 2;
                line.numCapVertices = 4;
                line.numCornerVertices = 4;
                line.alignment = LineAlignment.View;
                line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                line.receiveShadows = false;
                line.sharedMaterial = material;
                lines.Add(line);
            }

            return lines[index];
        }

        private void HideLinesFrom(int first)
        {
            for (int i = first; i < lines.Count; i++)
            {
                if (lines[i] != null) lines[i].gameObject.SetActive(false);
            }
        }

        private static void ApplyMaterial(GameObject go, Material material)
        {
            Renderer r = go.GetComponent<Renderer>();
            if (r == null || material == null) return;
            r.sharedMaterial = material;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
        }
    }

    // ---------------------------------------------------------------- packet DTOs

    [Serializable]
    private sealed class HandFramePacket
    {
        public string packetType;
        public string poseSpace;
        public HandFrame[] hands;
        public StrokeEvent[] strokeEvents;
    }

    [Serializable]
    private sealed class HandFrame
    {
        public string handedness;
        public bool isTracked;
        public PoseData wrist;
        public JointPose[] joints;
    }

    [Serializable]
    private struct JointPose
    {
        public string name;
        public PoseData pose;
    }

    [Serializable]
    private sealed class StrokeEvent
    {
        public string id;
        public string action;
        public PoseData point;
        public float width;
        public Color color;
        public float timestamp;
        public bool hasRay;
        public Vector3 rayDirection;
        public float depth;
        public bool freeDepth;
    }

    [Serializable]
    private struct PoseData
    {
        public bool isValid;
        public Vector3 position;
        public Quaternion rotation;
    }
}