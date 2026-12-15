using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

[DefaultExecutionOrder(100)]
[DisallowMultipleComponent]
[AddComponentMenu("MedXR/Quest Hand Data Sender")]
public sealed class QuestHandDataSender : MonoBehaviour
{
    [Header("Transport (wired by QuestQuestApp)")]
    public bool sendOnEnable = true;
    public float sendRateHz = 20f;
    [Tooltip("Delay before sending starts so Quest rendering and Meta systems can finish startup first.")]
    public float networkStartDelaySeconds = 1f;
    /// <summary>Set by QuestQuestApp. Returns false when the link is not ready.</summary>
    public Func<byte[], bool> externalSend;

    [Header("Pose space")]
    public bool sendCameraRelativePoses = true;
    public bool autoFindReferenceCamera = true;
    public string referenceCameraName = "CenterEyeAnchor";
    public Transform referenceCamera;
    public float positionScale = 1f;

    [Header("Meta hand sources")]
    public bool autoFindHands = true;
    public string leftHandAnchorName = "LeftHandAnchor";
    public string rightHandAnchorName = "RightHandAnchor";
    public OVRHand leftHand;
    public OVRHand rightHand;
    public OVRSkeleton leftSkeleton;
    public OVRSkeleton rightSkeleton;

    [Header("Tracking")]
    public bool requireHighConfidence = false;
    public bool sendUntrackedFrames = true;

    [Header("Left pinch stroke")]
    public bool enableLeftPinchStroke = true;
    public bool useMetaHandTrackingBlockPinch = true;
    [Tooltip("Optional world-space point used for drawing instead of the Meta hand pinch point.")]
    public Transform strokePointOverride;
    public float strokePointSpacing = 0.01f;
    public float questStrokeLifetimeSeconds = 10f;
    public float strokeLineWidth = 0.01f;
    public float previewMinimumVisibleLength = 0.015f;
    public Color strokeColor = Color.red;
    public bool showQuestStrokePreview = true;

    [Header("Quest pinch depth hand preview")]
    public bool showLeftHandAtDepthWhilePinching = true;
    public float pinchDepthHandSmoothingTime = 0.04f;
    public float pinchDepthHandMaximumSpeed = 1.5f;

    [Header("Stroke via remote view")]
    public bool projectStrokeOntoRemoteView = true;
    public RemoteView remoteView;
    [Tooltip("Set to match PassthroughFrameReceiver.flipVertical on the mentor.")]
    public bool remoteViewFlipVertical = false;
    public bool rejectOutsideRemoteView = true;
    public bool scalePreviewWidthWithDistance = true;

    [Header("Stereo depth for strokes")]
    public float strokeMinRange = 0.3f;
    public float strokeMaxRange = 8f;
    [Range(0.05f, 1f)] public float strokeDepthSmoothing = 0.3f;
    public float strokeDepthHoldSeconds = 0.3f;

    [Header("Stroke depth outlier rejection")]
    public float strokeDepthMaxJumpFraction = 0.2f;
    public int strokeDepthOutliersToAccept = 3;
    public float strokeDepthMaxStep = 0.05f;

    [Header("Depth fallback (blank walls, stroke start)")]
    public bool useDepthFallback = true;
    public bool probeNeighborhoodForDepth = true;
    public float probeRadiusUV = 0.08f;
    public float probeIntervalSeconds = 0.25f;
    public float probeCacheSeconds = 1f;
    public float fallbackMemorySeconds = 30f;
    public float defaultStrokeRange = 1.5f;

    [Header("Logitech MX Ink stylus")]
    public bool useStylusForStroke = true;
    public StylusHandler stylusHandler;               // auto-found if empty
    [Tooltip("Hide/ignore pinch drawing while the stylus is active.")]
    public bool stylusDisablesPinch = true;
    [Range(0f, 1f)] public float stylusPressThreshold = 0.05f;
    [Range(0f, 1f)] public float stylusReleaseThreshold = 0.02f;   // hysteresis, avoids flicker at stroke end
    public Vector3 stylusTipLocalOffset = Vector3.zero;            // tune if the line starts off the nib

    private bool stylusTipDown;
    private bool currentSourceIsStylus;
    private bool strokeSourceWasStylus;
    private float lastQuestStrokePointTime;

    [Header("Debug")]
    public bool logPackets = false;

    public enum StylusDepthMode { Stereo, ReachMapped, ReachPhysical }

    [Header("Stylus depth")]
    public StylusDepthMode stylusDepthMode = StylusDepthMode.ReachMapped;
    public float reachNear = 0.25f;   // head-to-tip distance (m) that maps to strokeMinRange
    public float reachFar = 0.70f;    // head-to-tip distance (m) that maps to strokeMaxRange
    public bool showPreviewForStylus = false;

    // ---------------------------------------------------------------- state

    private float lastGoodRange;
    private float lastGoodRangeTime = -999f;
    private bool usingFallbackDepth;
    private float probeRange;
    private float probeTime = -999f;
    private float nextProbeTime;
    private readonly float[] probeHits = new float[16];
    private int consecutiveDepthOutliers;

    private float lastRangeMetric;
    private Vector3 lastRayDirection = Vector3.forward;
    private PoseData lastSentPose;
    private PoseData queuedPoint;
    private Vector3 queuedRayDirection;
    private float queuedRange;
    private bool hasSmoothedStrokeRange;
    private float smoothedStrokeRange;
    private float lastValidStrokeRangeTime;
    private readonly float[] rangeHistory = new float[5];
    private int rangeHistoryCount;

    private readonly HandFramePacket packet = new HandFramePacket();
    private readonly List<HandFrame> frameBuffer = new List<HandFrame>(2);
    private readonly List<JointPose> jointBuffer = new List<JointPose>(32);
    private readonly List<StrokeEvent> strokeEventQueue = new List<StrokeEvent>(16);
    private readonly List<Vector3> currentQuestStrokePoints = new List<Vector3>(64);

    private float nextSendTime;
    private float nextFindTime;
    private float nextReferenceFindTime;
    private bool isSending;
    private Coroutine startSenderCoroutine;
    private bool warnedAboutMissingHands;
    private bool warnedAboutMissingLeftPinchSource;
    private bool warnedAboutMissingStrokePoint;
    private bool currentStrokePointSkippedForDepth;
    private bool leftPinchWasActive;
    private bool hasCurrentPinchDepthPoint;
    private Vector3 currentPinchDepthPoint;
    private string activeStrokeId;
    private int nextStrokeId = 1;
    private LineRenderer activeQuestStrokeLine;
    private Material questStrokeMaterial;

    private GameObject leftDepthPreviewRoot;
    private GameObject leftDepthPreviewClone;
    private readonly List<TransformPair> leftDepthPreviewTransformPairs = new List<TransformPair>(64);
    private readonly List<RendererState> originalLeftRendererStates = new List<RendererState>(8);
    private readonly List<Renderer> leftDepthPreviewRenderers = new List<Renderer>(8);
    private bool leftDepthPreviewVisible;
    private bool hasSmoothedLeftDepthPreviewOffset;
    private Vector3 smoothedLeftDepthPreviewOffset;
    private Vector3 leftDepthPreviewOffsetVelocity;

    // ---------------------------------------------------------------- lifecycle

    private void OnEnable()
    {
        if (sendOnEnable) StartSenderDelayed();
    }

    private void Start()
    {
        if (autoFindHands) FindHandSources();
        if (autoFindReferenceCamera) FindReferenceCamera();
        if (useStylusForStroke && stylusHandler == null) stylusHandler = FindObjectOfType<StylusHandler>();
    }

    private void OnDisable()
    {
        HideLeftDepthHandPreview();
        StopSender();
    }

    private void OnDestroy()
    {
        DestroyLeftDepthHandPreview();
        StopSender();

        if (questStrokeMaterial != null)
        {
            Destroy(questStrokeMaterial);
            questStrokeMaterial = null;
        }
    }

    private void Update()
    {
        if (!isSending) return;

        if (autoFindHands && Time.unscaledTime >= nextFindTime)
        {
            nextFindTime = Time.unscaledTime + 1f;
            if (!HasBothSkeletons()) FindHandSources();
        }

        if (autoFindReferenceCamera && referenceCamera == null && Time.unscaledTime >= nextReferenceFindTime)
        {
            nextReferenceFindTime = Time.unscaledTime + 1f;
            FindReferenceCamera();
        }

        UpdateLeftPinchStroke();
        //UpdateQuestStrokePreviewLifetime();

        float interval = sendRateHz > 0f ? 1f / sendRateHz : 0f;
        if (interval > 0f && Time.unscaledTime < nextSendTime) return;

        nextSendTime = Time.unscaledTime + interval;
        SendCurrentFrame();
    }

    private void LateUpdate()
    {
        UpdateLeftDepthHandPreview();
    }

    private bool TryGetStylusReachRange(out float range)
    {
        range = 0f;
        if (referenceCamera == null || stylusHandler == null) return false;

        float dist = Vector3.Distance(referenceCamera.position, GetStylusTipWorld());
        if (!IsFinite(dist)) return false;

        if (stylusDepthMode == StylusDepthMode.ReachPhysical)
        {
            float scale = remoteView != null ? Mathf.Max(0.01f, remoteView.PerceivedScale) : 1f;
            range = dist / scale;
        }
        else
        {
            float t = Mathf.InverseLerp(reachNear, reachFar, dist);
            range = strokeMinRange * Mathf.Pow(strokeMaxRange / strokeMinRange, t);
        }

        range = Mathf.Clamp(range, strokeMinRange, strokeMaxRange);
        return true;
    }

    public void StartSender()
    {
        startSenderCoroutine = null;
        if (isSending) return;

        isSending = true;
        warnedAboutMissingHands = false;
        warnedAboutMissingLeftPinchSource = false;
        warnedAboutMissingStrokePoint = false;
    }

    private bool IsStylusActive()
    {
        if (!useStylusForStroke || stylusHandler == null) return false;
        var s = stylusHandler.CurrentState;
        return s.isActive && s.positionIsTracked && !s.docked;
    }

    private bool IsStylusDrawing()
    {
        if (!IsStylusActive()) { stylusTipDown = false; return false; }

        var s = stylusHandler.CurrentState;
        // tip_value = pressure against a surface, cluster_middle_value = pressure for drawing in the air.
        float pressure = Mathf.Max(s.tip_value, s.cluster_middle_value);
        stylusTipDown = stylusTipDown ? pressure > stylusReleaseThreshold
                                      : pressure > stylusPressThreshold;
        return stylusTipDown;
    }

    private Vector3 GetStylusTipWorld()
    {
        return stylusHandler.transform.TransformPoint(stylusTipLocalOffset);
    }

    private void StartSenderDelayed()
    {
        if (startSenderCoroutine != null) StopCoroutine(startSenderCoroutine);
        startSenderCoroutine = StartCoroutine(StartSenderAfterDelay());
    }

    private IEnumerator StartSenderAfterDelay()
    {
        float delay = Mathf.Max(0f, networkStartDelaySeconds);
        if (delay > 0f) yield return new WaitForSeconds(delay);
        StartSender();
    }

    public void StopSender()
    {
        if (startSenderCoroutine != null)
        {
            StopCoroutine(startSenderCoroutine);
            startSenderCoroutine = null;
        }

        FinishActiveStrokePreview();
        leftPinchWasActive = false;
        activeStrokeId = null;
        currentQuestStrokePoints.Clear();
        strokeEventQueue.Clear();
        isSending = false;
    }

    // ---------------------------------------------------------------- sending

    private void SendCurrentFrame()
    {
        if (externalSend == null) return;

        BuildPacket();
        bool hasHands = packet.hands != null && packet.hands.Length > 0;
        bool hasStrokes = packet.strokeEvents != null && packet.strokeEvents.Length > 0;
        if (!hasHands && !hasStrokes)
        {
            if (!warnedAboutMissingHands)
            {
                warnedAboutMissingHands = true;
                Debug.LogWarning("QuestHandDataSender found no Meta hand sources or stroke events to send.");
            }
            return;
        }

        if (SendPacket())
        {
            strokeEventQueue.Clear();
        }
        else if (strokeEventQueue.Count > 200)
        {
            // Link not ready for a long time: don't let the queue grow into an oversized packet.
            strokeEventQueue.Clear();
        }
    }

    private bool SendPacket()
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(packet));
            if (logPackets) Debug.Log("QuestHandDataSender packet: " + bytes.Length + " bytes");
            return externalSend != null && externalSend(bytes);
        }
        catch (Exception e)
        {
            Debug.LogWarning("QuestHandDataSender send failed: " + e.Message);
            return false;
        }
    }

    private void BuildPacket()
    {
        frameBuffer.Clear();
        packet.packetType = "questFrame";
        packet.poseSpace = sendCameraRelativePoses && referenceCamera != null ? "CameraLocal" : "World";

        AddHandFrame("Left", leftHand, leftSkeleton);
        AddHandFrame("Right", rightHand, rightSkeleton);

        packet.hands = frameBuffer.ToArray();
        packet.strokeEvents = strokeEventQueue.Count > 0 ? strokeEventQueue.ToArray() : null;
    }

    private bool HandHoldsStylus(bool isLeft)
    {
        if (!useStylusForStroke || stylusHandler == null) return false;

        var s = stylusHandler.CurrentState;
        if (!s.isActive) return false;

        return isLeft ? !s.isOnRightHand : s.isOnRightHand;
    }

    private void UpdateQuestStrokePreviewLifetime()
    {
        return;
        //if (string.IsNullOrEmpty(activeStrokeId))
        //    return;

        //float lifetime = Mathf.Max(0.1f, questStrokeLifetimeSeconds);

        //if (Time.unscaledTime - lastQuestStrokePointTime < lifetime)
        //    return;

        //// Remove the local preview immediately.
        //if (activeQuestStrokeLine != null)
        //{
        //    GameObject strokeObject = activeQuestStrokeLine.gameObject;
        //    activeQuestStrokeLine = null;

        //    if (strokeObject != null)
        //        Destroy(strokeObject);
        //}

        //// End the stale stroke so a new one can begin.
        //EndActiveLeftPinchStroke();
    }

    private void AddHandFrame(string handedness, OVRHand hand, OVRSkeleton skeleton)
    {
        bool isLeft = handedness == "Left";
        bool isTracked = IsHandTracked(hand, skeleton) && !HandHoldsStylus(isLeft);
        if (!isTracked && !sendUntrackedFrames) return;

        HandFrame frame = new HandFrame();
        frame.handedness = handedness;
        frame.isTracked = isTracked;
        frame.wrist = PoseData.Invalid;
        frame.joints = new JointPose[0];

        if (isTracked && skeleton != null && skeleton.Bones != null)
        {
            jointBuffer.Clear();
            for (int i = 0; i < skeleton.Bones.Count; i++)
            {
                OVRBone bone = skeleton.Bones[i];
                if (bone == null || bone.Transform == null) continue;

                PoseData pose = PoseData.FromTransform(
                    bone.Transform,
                    sendCameraRelativePoses ? referenceCamera : null,
                    positionScale);

                if (IsWristBone(bone.Id) && !frame.wrist.isValid) frame.wrist = pose;

                JointPose joint = new JointPose();
                joint.name = bone.Id.ToString();
                joint.pose = pose;
                jointBuffer.Add(joint);
            }

            frame.joints = jointBuffer.ToArray();
        }

        frameBuffer.Add(frame);
    }

    // ---------------------------------------------------------------- left pinch stroke

    private float GetPreviewWidth()
    {
        if (!scalePreviewWidthWithDistance || !projectStrokeOntoRemoteView || remoteView == null)
            return strokeLineWidth;

        return strokeLineWidth * Mathf.Max(0.01f, remoteView.PerceivedScale);
    }

    private void UpdateLeftPinchStroke()
    {
        // --- Decide which input is drawing this frame (stylus has priority) ---
        bool stylusDown = IsStylusDrawing();
        bool pinchAllowed = enableLeftPinchStroke && !(stylusDisablesPinch && IsStylusActive());
        bool pinchDown = !stylusDown && pinchAllowed && IsLeftPinchActive();
        currentSourceIsStylus = stylusDown;

        // Input source switched mid-stroke: close the old stroke and reset depth
        // filtering so the new source doesn't inherit the old source's smoothed range.
        if (leftPinchWasActive && strokeSourceWasStylus != stylusDown)
        {
            EndActiveLeftPinchStroke();
            hasSmoothedStrokeRange = false;
            rangeHistoryCount = 0;
            consecutiveDepthOutliers = 0;
            usingFallbackDepth = false;
        }

        // --- Nothing is drawing: reset state and finish any active stroke ---
        if (!stylusDown && !pinchDown)
        {
            hasCurrentPinchDepthPoint = false;
            hasSmoothedStrokeRange = false;
            rangeHistoryCount = 0;
            consecutiveDepthOutliers = 0;
            usingFallbackDepth = false;
            EndActiveLeftPinchStroke();
            return;
        }

        strokeSourceWasStylus = stylusDown;

        // --- Resolve the 3D point for the current source ---
        Vector3 strokePoint;
        currentStrokePointSkippedForDepth = false;
        if (!TryGetCurrentStrokeWorldPoint(out strokePoint))
        {
            hasCurrentPinchDepthPoint = false;
            if (!currentStrokePointSkippedForDepth) WarnAboutMissingStrokePoint();
            return;
        }

        hasCurrentPinchDepthPoint = true;
        currentPinchDepthPoint = strokePoint;

        // --- Begin or continue the stroke ---
        if (!leftPinchWasActive) BeginLeftPinchStroke(strokePoint);
        else AppendLeftPinchStrokePoint(strokePoint);

        leftPinchWasActive = true;
    }

    private bool IsLeftPinchActive()
    {
        if (!useMetaHandTrackingBlockPinch) return false;

        if ((leftHand == null || leftSkeleton == null) && autoFindHands) FindHandSources();

        if (leftHand == null)
        {
            WarnAboutMissingLeftPinchSource();
            return false;
        }

        if (!leftHand.IsTracked || !leftHand.IsDataValid) return false;
        if (requireHighConfidence && !leftHand.IsDataHighConfidence) return false;

        warnedAboutMissingLeftPinchSource = false;
        return leftHand.GetFingerIsPinching(OVRHand.HandFinger.Index);
    }

    private bool TryGetCurrentStrokeWorldPoint(out Vector3 worldPoint)
    {
        if (strokePointOverride != null)
            return TryResolveStrokePoint(strokePointOverride.position, out worldPoint);

        if (currentSourceIsStylus)
            return TryResolveStrokePoint(GetStylusTipWorld(), out worldPoint);

        Vector3 thumbTip, indexTip;
        if (TryGetFingerTipPositions(leftSkeleton, out thumbTip, out indexTip))
            return TryResolveStrokePoint((thumbTip + indexTip) * 0.5f, out worldPoint);

        if (leftHand != null && leftHand.IsPointerPoseValid)
        {
            Transform pointerPose = leftHand.PointerPose;
            if (pointerPose != null)
                return TryResolveStrokePoint(pointerPose.position, out worldPoint);
        }

        worldPoint = Vector3.zero;
        return false;
    }

    private bool TryResolveStrokePoint(Vector3 sourcePoint, out Vector3 worldPoint)
    {
        if (projectStrokeOntoRemoteView)
        {
            if (TryProjectOntoRemoteView(sourcePoint, out worldPoint)) return true;

            currentStrokePointSkippedForDepth = true;   // suppresses the "missing point" warning
            worldPoint = Vector3.zero;
            return false;
        }

        worldPoint = sourcePoint;
        if (!IsFinite(worldPoint)) return false;
        lastRangeMetric = 0f;
        lastSentPose = PoseData.FromPosition(
            sourcePoint,
            sendCameraRelativePoses ? referenceCamera : null,
            positionScale);
        return true;
    }

    private bool TryProjectOntoRemoteView(Vector3 sourcePoint, out Vector3 perceivedPoint)
    {
        perceivedPoint = Vector3.zero;

        if (remoteView == null) remoteView = FindObjectOfType<RemoteView>();
        if (remoteView == null) return false;

        if (referenceCamera == null && autoFindReferenceCamera) FindReferenceCamera();
        if (referenceCamera == null) return false;

        Transform quad = remoteView.transform;
        Vector3 origin = referenceCamera.position;
        Vector3 dir = sourcePoint - origin;
        if (dir.sqrMagnitude < 1e-6f) return false;
        dir.Normalize();

        Plane plane = new Plane(quad.forward, quad.position);
        Ray ray = new Ray(origin, dir);
        if (!plane.Raycast(ray, out float enter) || enter <= 0f) return false;
        Vector3 billboardPoint = ray.GetPoint(enter);
        if (!IsFinite(billboardPoint)) return false;

        // Unity Quad spans -0.5..0.5 in local x/y
        Vector3 local = quad.InverseTransformPoint(billboardPoint);
        float u = local.x + 0.5f;
        float v = local.y + 0.5f;
        if (rejectOutsideRemoteView && (u < 0f || u > 1f || v < 0f || v > 1f)) return false;
        u = Mathf.Clamp01(u);
        v = Mathf.Clamp01(v);
        if (remoteViewFlipVertical) v = 1f - v;      // v is now the TEXTURE v

        // uv -> ray in the trainee's camera frame (pinhole model)
        Vector2 sentRes = remoteView.sentRes;
        Vector2 sensorRes = remoteView.sensorRes;
        float fx = remoteView.focal.x * (sentRes.x / sensorRes.x);
        float fy = remoteView.focal.y * (sentRes.y / sensorRes.y);
        Vector3 cameraDir = new Vector3(
            (u - 0.5f) * sentRes.x / fx,
            (v - 0.5f) * sentRes.y / fy,
            1f).normalized;
        if (!IsFinite(cameraDir)) return false;

        float range;
        if (!TryGetStrokeRange(u, v, cameraDir, out range)) return false;

        Vector3 headDir = Quaternion.Euler(remoteView.cameraPitchDownDegrees, 0f, 0f) * cameraDir;
        lastRayDirection = headDir;
        lastRangeMetric = range;
        lastSentPose = new PoseData
        {
            isValid = true,
            position = headDir * range * positionScale,
            rotation = Quaternion.identity
        };

        //lastRayDirection = cameraDir;
        //lastRangeMetric = range;
        //lastSentPose = new PoseData
        //{
        //    isValid = true,
        //    position = cameraDir * range * positionScale,
        //    rotation = Quaternion.identity
        //};

        perceivedPoint = origin + dir * (range * remoteView.PerceivedScale);
        return IsFinite(perceivedPoint);
    }

    // ---------------------------------------------------------------- stroke depth

    private float FilterRange(float measured)
    {
        for (int i = Mathf.Min(rangeHistoryCount, 4); i > 0; i--)
            rangeHistory[i] = rangeHistory[i - 1];
        rangeHistory[0] = measured;
        rangeHistoryCount = Mathf.Min(rangeHistoryCount + 1, 5);

        float[] tmp = new float[rangeHistoryCount];
        Array.Copy(rangeHistory, tmp, rangeHistoryCount);
        Array.Sort(tmp);
        return tmp[rangeHistoryCount / 2];
    }

    private bool TryMeasureRange(float u, float vTex, float dirZ, out float measured)
    {
        measured = 0f;
        PassthroughFrameReceiver rx = remoteView.receiver;
        float dPx, halfWidthPx;
        if (rx == null || !rx.TryGetDisparityPx(u, vTex, out dPx, out halfWidthPx)) return false;

        float fxHalf = remoteView.focal.x * (halfWidthPx / remoteView.sensorRes.x);
        float z = fxHalf * remoteView.cameraBaseline / dPx;
        measured = z / Mathf.Max(0.2f, dirZ);
        return IsFinite(measured) && measured >= strokeMinRange && measured <= strokeMaxRange;
    }

    private bool TryProbeNeighborhood(float u, float vTex, float dirZ, out float range)
    {
        float now = Time.unscaledTime;
        range = probeRange;

        if (now - probeTime <= probeCacheSeconds) return true;
        if (now < nextProbeTime) return false;
        nextProbeTime = now + Mathf.Max(0.05f, probeIntervalSeconds);

        int count = 0;
        for (int ring = 1; ring <= 2; ring++)
        {
            float r = probeRadiusUV * ring;
            for (int k = 0; k < 8; k++)
            {
                float a = k * Mathf.PI * 0.25f;
                float pu = u + Mathf.Cos(a) * r;
                float pv = vTex + Mathf.Sin(a) * r;
                if (pu < 0f || pu > 1f || pv < 0f || pv > 1f) continue;

                float m;
                if (TryMeasureRange(pu, pv, dirZ, out m)) probeHits[count++] = m;
            }
        }

        if (count < 2) return false;

        float[] tmp = new float[count];
        Array.Copy(probeHits, tmp, count);
        Array.Sort(tmp);
        probeRange = tmp[count / 2];
        probeTime = now;
        range = probeRange;
        return true;
    }

    private bool TryGetStrokeRange(float u, float vTex, Vector3 cameraDir, out float range)
    {
        range = 0f;
        float now = Time.unscaledTime;
        float measured;

        if (currentSourceIsStylus && stylusDepthMode != StylusDepthMode.Stereo && TryGetStylusReachRange(out float reach))
        {
            smoothedStrokeRange = hasSmoothedStrokeRange
                ? Mathf.Lerp(smoothedStrokeRange, reach, strokeDepthSmoothing)
                : reach;
            hasSmoothedStrokeRange = true;
            usingFallbackDepth = false;
            lastGoodRange = smoothedStrokeRange;
            lastGoodRangeTime = now;
            range = smoothedStrokeRange;
            return true;
        }

        bool ok = TryMeasureRange(u, vTex, cameraDir.z, out measured);

        if (ok)
        {
            if (usingFallbackDepth)
            {
                usingFallbackDepth = false;
                rangeHistoryCount = 0;
                consecutiveDepthOutliers = 0;
            }
            else if (hasSmoothedStrokeRange &&
                     Mathf.Abs(measured - smoothedStrokeRange) > strokeDepthMaxJumpFraction * smoothedStrokeRange)
            {
                consecutiveDepthOutliers++;
                if (consecutiveDepthOutliers < strokeDepthOutliersToAccept)
                {
                    ok = false;
                }
                else
                {
                    rangeHistoryCount = 0;
                    hasSmoothedStrokeRange = false;
                    consecutiveDepthOutliers = 0;
                }
            }
            else
            {
                consecutiveDepthOutliers = 0;
            }
        }

        if (ok)
        {
            float filtered = FilterRange(measured);
            float target = hasSmoothedStrokeRange
                ? Mathf.Lerp(smoothedStrokeRange, filtered, strokeDepthSmoothing)
                : filtered;

            if (hasSmoothedStrokeRange)
                target = smoothedStrokeRange + Mathf.Clamp(target - smoothedStrokeRange,
                                                           -strokeDepthMaxStep, strokeDepthMaxStep);

            smoothedStrokeRange = target;
            hasSmoothedStrokeRange = true;
            lastValidStrokeRangeTime = now;
            lastGoodRange = smoothedStrokeRange;
            lastGoodRangeTime = now;
            range = smoothedStrokeRange;
            return true;
        }

        if (hasSmoothedStrokeRange && !usingFallbackDepth &&
            now - lastValidStrokeRangeTime <= strokeDepthHoldSeconds)
        {
            range = smoothedStrokeRange;
            return true;
        }

        if (!useDepthFallback) return false;

        float fallback;
        if (!(probeNeighborhoodForDepth && TryProbeNeighborhood(u, vTex, cameraDir.z, out fallback)))
        {
            fallback = (now - lastGoodRangeTime <= fallbackMemorySeconds)
                ? lastGoodRange
                : Mathf.Clamp(defaultStrokeRange, strokeMinRange, strokeMaxRange);
        }

        float next = hasSmoothedStrokeRange
            ? smoothedStrokeRange + Mathf.Clamp(fallback - smoothedStrokeRange,
                                                -strokeDepthMaxStep, strokeDepthMaxStep)
            : fallback;

        smoothedStrokeRange = next;
        hasSmoothedStrokeRange = true;
        usingFallbackDepth = true;
        range = smoothedStrokeRange;
        return true;
    }

    // ---------------------------------------------------------------- stroke begin/append/end

    private Vector3 ToPreviewSpace(Vector3 worldPoint)
    {
        return referenceCamera != null ? referenceCamera.InverseTransformPoint(worldPoint) : worldPoint;
    }

    private void BeginLeftPinchStroke(Vector3 worldPoint)
    {
        activeStrokeId = "quest-left-pinch-" + nextStrokeId;
        nextStrokeId++;
        currentQuestStrokePoints.Clear();
        currentQuestStrokePoints.Add(ToPreviewSpace(worldPoint));
        lastQuestStrokePointTime = Time.unscaledTime;
        QueueStrokeEvent("begin");

        if (showQuestStrokePreview && (!currentSourceIsStylus || showPreviewForStylus))
            CreateQuestStrokePreview();
    }

    private void AppendLeftPinchStrokePoint(Vector3 worldPoint)
    {
        if (string.IsNullOrEmpty(activeStrokeId))
        {
            BeginLeftPinchStroke(worldPoint);
            return;
        }

        Vector3 previewPoint = ToPreviewSpace(worldPoint);
        if (currentQuestStrokePoints.Count > 0)
        {
            Vector3 previousPoint = currentQuestStrokePoints[currentQuestStrokePoints.Count - 1];
            if (Vector3.Distance(previousPoint, previewPoint) < strokePointSpacing) return;
        }

        currentQuestStrokePoints.Add(previewPoint);
        lastQuestStrokePointTime = Time.unscaledTime;
        QueueStrokeEvent("point");
        UpdateQuestStrokePreview();
    }

    private void EndActiveLeftPinchStroke()
    {
        if (!leftPinchWasActive && string.IsNullOrEmpty(activeStrokeId)) return;

        if (!string.IsNullOrEmpty(activeStrokeId) && currentQuestStrokePoints.Count > 0)
            QueueStrokeEvent("end");

        FinishActiveStrokePreview();
        leftPinchWasActive = false;
        hasCurrentPinchDepthPoint = false;
        activeStrokeId = null;
        currentQuestStrokePoints.Clear();
    }

    private void QueueStrokeEvent(string action)
    {
        if (string.IsNullOrEmpty(activeStrokeId)) return;

        // "end" repeats the last point that was actually sent
        if (action != "end")
        {
            queuedPoint = lastSentPose;
            queuedRayDirection = lastRayDirection;
            queuedRange = lastRangeMetric;
        }

        StrokeEvent strokeEvent = new StrokeEvent();
        strokeEvent.id = activeStrokeId;
        strokeEvent.action = action;
        strokeEvent.point = queuedPoint;
        strokeEvent.width = strokeLineWidth;
        strokeEvent.color = strokeColor;
        strokeEvent.timestamp = Time.unscaledTime;
        strokeEvent.hasRay = projectStrokeOntoRemoteView;
        strokeEvent.rayDirection = queuedRayDirection;
        strokeEvent.depth = queuedRange;
        strokeEvent.freeDepth = strokeSourceWasStylus && stylusDepthMode != StylusDepthMode.Stereo;
        strokeEventQueue.Add(strokeEvent);
    }

    private void WarnAboutMissingLeftPinchSource()
    {
        if (warnedAboutMissingLeftPinchSource) return;
        warnedAboutMissingLeftPinchSource = true;
        Debug.LogWarning("QuestHandDataSender could not find the left OVRHand from the Meta Hand Tracking Building Block.");
    }

    private void WarnAboutMissingStrokePoint()
    {
        if (warnedAboutMissingStrokePoint) return;
        warnedAboutMissingStrokePoint = true;
        Debug.LogWarning("QuestHandDataSender received a pinch but could not read a hand pinch point.");
    }

    // ---------------------------------------------------------------- local stroke preview

    private void CreateQuestStrokePreview()
    {
        FinishActiveStrokePreview();

        GameObject strokeObject = new GameObject("Quest_LeftPinchStrokePreview");
        if (referenceCamera != null)
            strokeObject.transform.SetParent(referenceCamera, false);   // head-locked, like the video

        activeQuestStrokeLine = strokeObject.AddComponent<LineRenderer>();
        activeQuestStrokeLine.useWorldSpace = referenceCamera == null;
        activeQuestStrokeLine.alignment = LineAlignment.View;
        activeQuestStrokeLine.textureMode = LineTextureMode.Stretch;
        activeQuestStrokeLine.numCapVertices = 4;
        activeQuestStrokeLine.numCornerVertices = 4;
        activeQuestStrokeLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        activeQuestStrokeLine.receiveShadows = false;
        activeQuestStrokeLine.startWidth = strokeLineWidth;
        activeQuestStrokeLine.endWidth = strokeLineWidth;
        activeQuestStrokeLine.startColor = strokeColor;
        activeQuestStrokeLine.endColor = strokeColor;
        Material strokeMaterial = GetQuestStrokeMaterial();
        if (strokeMaterial != null) activeQuestStrokeLine.material = strokeMaterial;

        UpdateQuestStrokePreview();
    }

    private void UpdateQuestStrokePreview()
    {
        if (!showQuestStrokePreview || activeQuestStrokeLine == null) return;

        float previewWidth = GetPreviewWidth();
        activeQuestStrokeLine.startWidth = previewWidth;
        activeQuestStrokeLine.endWidth = previewWidth;
        activeQuestStrokeLine.startColor = strokeColor;
        activeQuestStrokeLine.endColor = strokeColor;

        if (currentQuestStrokePoints.Count == 1)
        {
            Vector3 firstPoint = currentQuestStrokePoints[0];
            activeQuestStrokeLine.positionCount = 2;
            activeQuestStrokeLine.SetPosition(0, firstPoint);
            activeQuestStrokeLine.SetPosition(1,
                firstPoint + GetPreviewFallbackDirection() * previewMinimumVisibleLength * (previewWidth / strokeLineWidth));
            return;
        }

        activeQuestStrokeLine.positionCount = currentQuestStrokePoints.Count;
        for (int i = 0; i < currentQuestStrokePoints.Count; i++)
            activeQuestStrokeLine.SetPosition(i, currentQuestStrokePoints[i]);
    }

    private Vector3 GetPreviewFallbackDirection()
    {
        if (referenceCamera != null) return Vector3.right;   // preview is parented to the camera

        Camera mainCamera = Camera.main;
        return mainCamera != null ? mainCamera.transform.right.normalized : Vector3.right;
    }

    private Material GetQuestStrokeMaterial()
    {
        if (questStrokeMaterial != null)
        {
            questStrokeMaterial.color = strokeColor;
            ConfigureQuestStrokeMaterial(questStrokeMaterial);
            return questStrokeMaterial;
        }

        Shader shader = Shader.Find("Hidden/Internal-Colored");
        if (shader == null) shader = Shader.Find("Sprites/Default");
        if (shader == null) shader = Shader.Find("Unlit/Color");
        if (shader == null) shader = Shader.Find("Universal Render Pipeline/Unlit");
        if (shader == null) shader = Shader.Find("Standard");
        if (shader == null) return null;

        questStrokeMaterial = new Material(shader);
        questStrokeMaterial.color = strokeColor;
        ConfigureQuestStrokeMaterial(questStrokeMaterial);
        return questStrokeMaterial;
    }

    private void ConfigureQuestStrokeMaterial(Material material)
    {
        if (material == null) return;

        material.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        material.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        material.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
        material.SetInt("_ZWrite", 0);
        material.SetInt("_ZTest", (int)UnityEngine.Rendering.CompareFunction.Always);
        material.renderQueue = 5000;
    }

    private void FinishActiveStrokePreview()
    {
        //if (activeQuestStrokeLine == null) return;

        //GameObject strokeObject = activeQuestStrokeLine.gameObject;
        //activeQuestStrokeLine = null;
        //if (strokeObject != null) Destroy(strokeObject, questStrokeLifetimeSeconds);
        activeQuestStrokeLine = null;
    }

    // ---------------------------------------------------------------- left hand at depth preview

    private void UpdateLeftDepthHandPreview()
    {
        if (!showLeftHandAtDepthWhilePinching || currentSourceIsStylus || !hasCurrentPinchDepthPoint ||
            leftSkeleton == null ||
            !TryGetFingerTipPositions(leftSkeleton, out Vector3 thumbTip, out Vector3 indexTip))
        {
            HideLeftDepthHandPreview();
            return;
        }



        EnsureLeftDepthHandPreview();
        if (leftDepthPreviewRoot == null || leftDepthPreviewClone == null) return;

        Vector3 pinchMidpoint = (thumbTip + indexTip) * 0.5f;
        Vector3 targetOffset = currentPinchDepthPoint - pinchMidpoint;
        if (!IsFinite(targetOffset))
        {
            HideLeftDepthHandPreview();
            return;
        }

        if (!hasSmoothedLeftDepthPreviewOffset)
        {
            hasSmoothedLeftDepthPreviewOffset = true;
            smoothedLeftDepthPreviewOffset = Vector3.zero;
            leftDepthPreviewOffsetVelocity = Vector3.zero;
        }

        smoothedLeftDepthPreviewOffset = Vector3.SmoothDamp(
            smoothedLeftDepthPreviewOffset,
            targetOffset,
            ref leftDepthPreviewOffsetVelocity,
            Mathf.Max(0.001f, pinchDepthHandSmoothingTime),
            Mathf.Max(0.01f, pinchDepthHandMaximumSpeed),
            Mathf.Max(0.0001f, Time.unscaledDeltaTime));

        Transform sourceRoot = leftSkeleton.transform;
        leftDepthPreviewRoot.transform.SetPositionAndRotation(
            sourceRoot.position + smoothedLeftDepthPreviewOffset,
            sourceRoot.rotation);
        leftDepthPreviewRoot.transform.localScale = sourceRoot.lossyScale;
        leftDepthPreviewClone.transform.localPosition = Vector3.zero;
        leftDepthPreviewClone.transform.localRotation = Quaternion.identity;
        leftDepthPreviewClone.transform.localScale = Vector3.one;

        for (int i = 0; i < leftDepthPreviewTransformPairs.Count; i++)
        {
            TransformPair pair = leftDepthPreviewTransformPairs[i];
            if (pair.source == null || pair.preview == null) continue;

            pair.preview.localPosition = pair.source.localPosition;
            pair.preview.localRotation = pair.source.localRotation;
            pair.preview.localScale = pair.source.localScale;
        }

        SetLeftDepthHandPreviewVisible(true);
    }

    private void EnsureLeftDepthHandPreview()
    {
        if (leftDepthPreviewRoot != null || leftSkeleton == null) return;

        Transform sourceRoot = leftSkeleton.transform;
        leftDepthPreviewRoot = new GameObject("QuestLeftHandDepthPreviewRoot");
        leftDepthPreviewRoot.SetActive(false);
        leftDepthPreviewRoot.transform.SetPositionAndRotation(sourceRoot.position, sourceRoot.rotation);
        leftDepthPreviewRoot.transform.localScale = sourceRoot.lossyScale;

        leftDepthPreviewClone = Instantiate(sourceRoot.gameObject, leftDepthPreviewRoot.transform, false);
        leftDepthPreviewClone.name = "QuestLeftHandDepthPreviewVisual";
        leftDepthPreviewClone.transform.localPosition = Vector3.zero;
        leftDepthPreviewClone.transform.localRotation = Quaternion.identity;
        leftDepthPreviewClone.transform.localScale = Vector3.one;

        MonoBehaviour[] clonedBehaviours = leftDepthPreviewClone.GetComponentsInChildren<MonoBehaviour>(true);
        for (int i = 0; i < clonedBehaviours.Length; i++) clonedBehaviours[i].enabled = false;

        Collider[] clonedColliders = leftDepthPreviewClone.GetComponentsInChildren<Collider>(true);
        for (int i = 0; i < clonedColliders.Length; i++) clonedColliders[i].enabled = false;

        leftDepthPreviewTransformPairs.Clear();
        BuildLeftDepthPreviewTransformPairs(sourceRoot, leftDepthPreviewClone.transform);

        originalLeftRendererStates.Clear();
        Renderer[] sourceRenderers = sourceRoot.GetComponentsInChildren<Renderer>(true);
        for (int i = 0; i < sourceRenderers.Length; i++)
        {
            originalLeftRendererStates.Add(new RendererState
            {
                renderer = sourceRenderers[i],
                enabled = sourceRenderers[i].enabled
            });
        }

        leftDepthPreviewRenderers.Clear();
        leftDepthPreviewRenderers.AddRange(leftDepthPreviewClone.GetComponentsInChildren<Renderer>(true));
        for (int i = 0; i < leftDepthPreviewRenderers.Count; i++)
        {
            if (leftDepthPreviewRenderers[i] != null) leftDepthPreviewRenderers[i].enabled = false;
        }

        leftDepthPreviewVisible = false;
        leftDepthPreviewRoot.SetActive(true);
    }

    private void BuildLeftDepthPreviewTransformPairs(Transform source, Transform preview)
    {
        int childCount = Mathf.Min(source.childCount, preview.childCount);
        for (int i = 0; i < childCount; i++)
        {
            Transform sourceChild = source.GetChild(i);
            Transform previewChild = preview.GetChild(i);
            leftDepthPreviewTransformPairs.Add(new TransformPair { source = sourceChild, preview = previewChild });
            BuildLeftDepthPreviewTransformPairs(sourceChild, previewChild);
        }
    }

    private void SetLeftDepthHandPreviewVisible(bool visible)
    {
        if (leftDepthPreviewVisible == visible) return;

        leftDepthPreviewVisible = visible;
        for (int i = 0; i < originalLeftRendererStates.Count; i++)
        {
            RendererState state = originalLeftRendererStates[i];
            if (state.renderer == null) continue;

            if (visible)
            {
                state.enabled = state.renderer.enabled;
                state.renderer.enabled = false;
            }
            else
            {
                state.renderer.enabled = state.enabled;
            }
        }

        for (int i = 0; i < leftDepthPreviewRenderers.Count; i++)
        {
            Renderer renderer = leftDepthPreviewRenderers[i];
            if (renderer != null)
            {
                bool sourceWasVisible = i >= originalLeftRendererStates.Count || originalLeftRendererStates[i].enabled;
                renderer.enabled = visible && sourceWasVisible;
            }
        }
    }

    private void HideLeftDepthHandPreview()
    {
        SetLeftDepthHandPreviewVisible(false);
        hasSmoothedLeftDepthPreviewOffset = false;
        smoothedLeftDepthPreviewOffset = Vector3.zero;
        leftDepthPreviewOffsetVelocity = Vector3.zero;
    }

    private void DestroyLeftDepthHandPreview()
    {
        HideLeftDepthHandPreview();
        if (leftDepthPreviewRoot != null) Destroy(leftDepthPreviewRoot);

        leftDepthPreviewRoot = null;
        leftDepthPreviewClone = null;
        leftDepthPreviewTransformPairs.Clear();
        originalLeftRendererStates.Clear();
        leftDepthPreviewRenderers.Clear();
    }

    // ---------------------------------------------------------------- hand / skeleton helpers

    private bool TryGetFingerTipPositions(OVRSkeleton skeleton, out Vector3 thumbTip, out Vector3 indexTip)
    {
        thumbTip = Vector3.zero;
        indexTip = Vector3.zero;
        if (skeleton == null || skeleton.Bones == null) return false;

        bool foundThumb = false;
        bool foundIndex = false;
        for (int i = 0; i < skeleton.Bones.Count; i++)
        {
            OVRBone bone = skeleton.Bones[i];
            if (bone == null || bone.Transform == null) continue;

            string boneName = bone.Id.ToString().ToLowerInvariant();
            if (!IsTipBoneName(boneName)) continue;

            if (!foundThumb && boneName.Contains("thumb"))
            {
                thumbTip = bone.Transform.position;
                foundThumb = true;
            }
            else if (!foundIndex && (boneName.Contains("index") || boneName.Contains("pointer")))
            {
                indexTip = bone.Transform.position;
                foundIndex = true;
            }

            if (foundThumb && foundIndex) return true;
        }

        return false;
    }

    private static bool IsTipBoneName(string boneName)
    {
        return !string.IsNullOrEmpty(boneName) && (boneName.Contains("tip") || boneName.Contains("end"));
    }

    private bool IsHandTracked(OVRHand hand, OVRSkeleton skeleton)
    {
        if (skeleton == null || !skeleton.IsInitialized || !skeleton.IsDataValid ||
            skeleton.Bones == null || skeleton.Bones.Count == 0)
            return false;

        if (requireHighConfidence && !skeleton.IsDataHighConfidence) return false;
        if (hand == null) return true;
        if (!hand.IsTracked || !hand.IsDataValid) return false;

        return !requireHighConfidence || hand.IsDataHighConfidence;
    }

    private void FindHandSources()
    {
        if (leftSkeleton == null) leftSkeleton = FindSkeleton(true);
        if (rightSkeleton == null) rightSkeleton = FindSkeleton(false);
        if (leftHand == null) leftHand = FindHandForSkeleton(leftSkeleton, true);
        if (rightHand == null) rightHand = FindHandForSkeleton(rightSkeleton, false);
    }

    private void FindReferenceCamera()
    {
        Camera mainCamera = Camera.main;
        if (mainCamera != null)
        {
            referenceCamera = mainCamera.transform;
            return;
        }

        if (!string.IsNullOrEmpty(referenceCameraName))
        {
            GameObject namedCamera = GameObject.Find(referenceCameraName);
            if (namedCamera != null)
            {
                referenceCamera = namedCamera.transform;
                return;
            }
        }

        Camera camera = FindObjectOfType<Camera>();
        if (camera != null) referenceCamera = camera.transform;
    }

    private OVRSkeleton FindSkeleton(bool left)
    {
        string anchorName = left ? leftHandAnchorName : rightHandAnchorName;
        GameObject anchor = string.IsNullOrEmpty(anchorName) ? null : GameObject.Find(anchorName);
        if (anchor != null)
        {
            OVRSkeleton skeleton = anchor.GetComponentInChildren<OVRSkeleton>(true);
            if (skeleton != null) return skeleton;
        }

        OVRSkeleton[] skeletons = Resources.FindObjectsOfTypeAll<OVRSkeleton>();
        for (int i = 0; i < skeletons.Length; i++)
        {
            OVRSkeleton skeleton = skeletons[i];
            if (skeleton == null || !IsLoadedSceneObject(skeleton.gameObject)) continue;

            OVRSkeleton.SkeletonType type = skeleton.GetSkeletonType();
            if (left && (type == OVRSkeleton.SkeletonType.HandLeft || type == OVRSkeleton.SkeletonType.XRHandLeft))
                return skeleton;
            if (!left && (type == OVRSkeleton.SkeletonType.HandRight || type == OVRSkeleton.SkeletonType.XRHandRight))
                return skeleton;
        }

        return null;
    }

    private OVRHand FindHandForSkeleton(OVRSkeleton skeleton, bool left)
    {
        if (skeleton != null)
        {
            OVRHand hand = skeleton.GetComponent<OVRHand>();
            if (hand != null) return hand;

            hand = skeleton.GetComponentInParent<OVRHand>();
            if (hand != null) return hand;

            hand = skeleton.GetComponentInChildren<OVRHand>(true);
            if (hand != null) return hand;
        }

        string anchorName = left ? leftHandAnchorName : rightHandAnchorName;
        GameObject anchor = string.IsNullOrEmpty(anchorName) ? null : GameObject.Find(anchorName);
        return anchor != null ? anchor.GetComponentInChildren<OVRHand>(true) : null;
    }

    private bool HasBothSkeletons() { return leftSkeleton != null && rightSkeleton != null; }

    private static bool IsLoadedSceneObject(GameObject go) { return go != null && go.scene.IsValid(); }

    private static bool IsFinite(float value) { return !float.IsNaN(value) && !float.IsInfinity(value); }

    private static bool IsFinite(Vector3 v) { return IsFinite(v.x) && IsFinite(v.y) && IsFinite(v.z); }

    private static bool IsWristBone(OVRSkeleton.BoneId id)
    {
        return id == OVRSkeleton.BoneId.Hand_WristRoot ||
               id == OVRSkeleton.BoneId.XRHand_Wrist ||
               id == OVRSkeleton.BoneId.XRHand_Palm;
    }

    private void OnValidate()
    {
        sendRateHz = Mathf.Max(0f, sendRateHz);
        networkStartDelaySeconds = Mathf.Max(0f, networkStartDelaySeconds);
        positionScale = Mathf.Max(0.01f, positionScale);
        strokePointSpacing = Mathf.Max(0.001f, strokePointSpacing);
        questStrokeLifetimeSeconds = Mathf.Max(0f, questStrokeLifetimeSeconds);
        strokeLineWidth = Mathf.Max(0.0001f, strokeLineWidth);
        previewMinimumVisibleLength = Mathf.Max(0.0001f, previewMinimumVisibleLength);
        pinchDepthHandSmoothingTime = Mathf.Max(0.001f, pinchDepthHandSmoothingTime);
        pinchDepthHandMaximumSpeed = Mathf.Max(0.01f, pinchDepthHandMaximumSpeed);
    }

    // ---------------------------------------------------------------- types

    private sealed class TransformPair
    {
        public Transform source;
        public Transform preview;
    }

    private sealed class RendererState
    {
        public Renderer renderer;
        public bool enabled;
    }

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
        public PoseData point;      // metric 3D point in the trainee camera frame: cameraRay * depth
        public float width;
        public Color color;
        public float timestamp;
        public bool hasRay;
        public Vector3 rayDirection;
        public float depth;         // metric range along rayDirection (metres), 0 if unknown
        public bool freeDepth;   // true = sender's depth is authoritative (air drawing), clamp to surfaces only
    }

    [Serializable]
    private struct PoseData
    {
        public bool isValid;
        public Vector3 position;
        public Quaternion rotation;

        public static readonly PoseData Invalid = new PoseData
        {
            isValid = false,
            position = Vector3.zero,
            rotation = Quaternion.identity
        };

        public static PoseData FromTransform(Transform source, Transform reference, float scale)
        {
            if (source == null) return Invalid;

            if (reference == null)
            {
                return new PoseData
                {
                    isValid = true,
                    position = source.position * scale,
                    rotation = source.rotation
                };
            }

            return new PoseData
            {
                isValid = true,
                position = reference.InverseTransformPoint(source.position) * scale,
                rotation = Quaternion.Inverse(reference.rotation) * source.rotation
            };
        }

        public static PoseData FromPosition(Vector3 worldPosition, Transform reference, float scale)
        {
            return new PoseData
            {
                isValid = true,
                position = reference == null
                    ? worldPosition * scale
                    : reference.InverseTransformPoint(worldPosition) * scale,
                rotation = Quaternion.identity
            };
        }
    }
}