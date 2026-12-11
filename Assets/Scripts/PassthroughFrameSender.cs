using System;
using System.Net;
using System.Net.Sockets;
using Meta.XR;
using UnityEngine;

[DisallowMultipleComponent]
public sealed class PassthroughFrameSender : MonoBehaviour
{
    [Header("Source")]
    [Tooltip("The PassthroughCameraAccess component from the sample scene.")]
    public PassthroughCameraAccess cameraAccess;
    public PassthroughCameraAccess rightCameraAccess;
    public bool stereo = true;
    private RenderTexture rtL, rtR;

    //[Header("Target")]
    //public QuestHandDataReceiver handReceiver;      // provides LastSenderIp (old Quest)
    //public string targetHostOverride = "";
    //public int targetPort = 5057;

    [Header("Encoding")]
    public int sendWidth = 640;
    public int sendHeight = 480;
    [Range(10, 95)] public int jpegQuality = 50;
    public float sendRateHz = 15f;
    public int chunkPayloadBytes = 1200;
    public bool logStatus = true;

    [Header("Target")]
    public QuestQuestApp app;                 // replaces handReceiver
    public string targetHostOverride = "";    // still useful for debugging
    public int targetPort = 5091;             // fallback only

    private float lastSendTime = -10f;
    public bool IsSharing => Time.unscaledTime - lastSendTime < 1f;

    private const int HeaderSize = 10;
    private RenderTexture rt;
    private Texture2D readTex;
    private UdpClient udp;
    private IPEndPoint endPoint;
    private string endPointHost;
    private byte[] packetBuffer;
    private uint frameId;
    private float nextSendTime;
    private float nextLogTime;
    private bool loggedIntrinsics;

    //private void OnEnable()
    //{
    //    udp = new UdpClient();
    //    udp.Client.SendBufferSize = 4 * 1024 * 1024;
    //    packetBuffer = new byte[HeaderSize + Mathf.Clamp(chunkPayloadBytes, 200, 1400)];
    //    //if (cameraAccess == null) cameraAccess = FindObjectOfType<PassthroughCameraAccess>();
    //}

    private void OnEnable()
    {
        udp = new UdpClient();
        udp.Client.SendBufferSize = 4 * 1024 * 1024;
        packetBuffer = new byte[HeaderSize + Mathf.Clamp(chunkPayloadBytes, 200, 1400)];
        if (app == null) app = FindObjectOfType<QuestQuestApp>();
    }

    private void OnDisable()
    {
        if (udp != null) { udp.Close(); udp = null; }
        if (rt != null) { rt.Release(); Destroy(rt); rt = null; }
        if (readTex != null) { Destroy(readTex); readTex = null; }
        if (rtL != null) { rtL.Release(); Destroy(rtL); rtL = null; }
        if (rtR != null) { rtR.Release(); Destroy(rtR); rtR = null; }
    }

    private void Update()
    {
        if (cameraAccess == null || !cameraAccess.IsPlaying) return;
        if (app == null || !app.RoleStarted) return;

        if (Time.unscaledTime < nextSendTime) return;
        if (!cameraAccess.IsUpdatedThisFrame) return;
        if (stereo && (rightCameraAccess == null || !rightCameraAccess.IsUpdatedThisFrame)) return; // null-safe now


        var relay = app.Relay;                       // null on local Wi-Fi
        if (relay != null) { if (!relay.IsPaired) return; }
        else if (!ResolveEndPoint()) return;


        //if (!ResolveEndPoint()) return;

        //if (Time.unscaledTime >= nextLogTime && logStatus)
        //{
        //    nextLogTime = Time.unscaledTime + 3f;
        //    Debug.Log("PassthroughFrameSender diag: access=" + (cameraAccess != null) +
        //              ", playing=" + (cameraAccess != null && cameraAccess.IsPlaying) +
        //              ", lastSenderIp='" + (handReceiver != null ? handReceiver.LastSenderIp : "n/a") + "'" +
        //              ", frames=" + frameId);
        //}

        //if (cameraAccess == null || !cameraAccess.IsPlaying) return;

        //if (Time.unscaledTime < nextSendTime) return;
        //if (!cameraAccess.IsUpdatedThisFrame) return;
        //if (!rightCameraAccess.IsUpdatedThisFrame) return;
        //if (!ResolveEndPoint()) return;

        Texture srcL = cameraAccess.GetTexture();
        if (srcL == null) return;

        Texture srcR = null;
        if (stereo)
        {
            if (rightCameraAccess == null || !rightCameraAccess.IsPlaying) return;
            srcR = rightCameraAccess.GetTexture();
            if (srcR == null) return;
        }

        nextSendTime = Time.unscaledTime + 1f / Mathf.Max(1f, sendRateHz);

        int outW = stereo ? sendWidth * 2 : sendWidth;
        if (rt == null || rt.width != outW)
        {
            if (rt != null) { rt.Release(); Destroy(rt); }
            if (readTex != null) Destroy(readTex);
            rt = new RenderTexture(outW, sendHeight, 0, RenderTextureFormat.ARGB32);
            readTex = new Texture2D(outW, sendHeight, TextureFormat.RGB24, false);
            if (stereo)
            {
                rtL = new RenderTexture(sendWidth, sendHeight, 0, RenderTextureFormat.ARGB32);
                rtR = new RenderTexture(sendWidth, sendHeight, 0, RenderTextureFormat.ARGB32);
            }
        }

        if (stereo)
        {
            Graphics.Blit(srcL, rtL);
            Graphics.Blit(srcR, rtR);
            Graphics.CopyTexture(rtL, 0, 0, 0, 0, sendWidth, sendHeight, rt, 0, 0, 0, 0);
            Graphics.CopyTexture(rtR, 0, 0, 0, 0, sendWidth, sendHeight, rt, 0, 0, sendWidth, 0);
        }
        else
        {
            Graphics.Blit(srcL, rt);
        }

        RenderTexture prev = RenderTexture.active;
        RenderTexture.active = rt;
        readTex.ReadPixels(new Rect(0, 0, outW, sendHeight), 0, 0, false);
        RenderTexture.active = prev;

        byte[] jpg = readTex.EncodeToJPG(jpegQuality);
        if (relay != null) { relay.SendVideo(jpg); lastSendTime = Time.unscaledTime; }
        else SendFrame(jpg);
        //SendFrame(jpg);
    }

    //private bool ResolveEndPoint()
    //{
    //    string host = !string.IsNullOrWhiteSpace(targetHostOverride)
    //        ? targetHostOverride.Trim()
    //        : (handReceiver != null ? handReceiver.LastSenderIp : "");

    //    if (string.IsNullOrEmpty(host)) return false;
    //    if (endPoint != null && host == endPointHost) return true;

    //    IPAddress address;
    //    if (!IPAddress.TryParse(host, out address)) return false;
    //    endPoint = new IPEndPoint(address, targetPort);
    //    endPointHost = host;
    //    if (logStatus) Debug.Log("PassthroughFrameSender target is " + endPoint);
    //    return true;
    //}

    private bool ResolveEndPoint()
    {
        string host; int port;
        if (!string.IsNullOrWhiteSpace(targetHostOverride))
        {
            host = targetHostOverride.Trim(); port = targetPort;
        }
        else
        {
            host = app.PeerHost;
            port = app.PeerHeadsetViewPort > 0 ? app.PeerHeadsetViewPort : targetPort;
            if (!app.PeerSupportsHeadsetView) host = null;
        }

        if (string.IsNullOrEmpty(host)) { endPoint = null; endPointHost = null; return false; }
        if (endPoint != null && host == endPointHost && endPoint.Port == port) return true;

        if (!IPAddress.TryParse(host, out IPAddress address)) return false;
        endPoint = new IPEndPoint(address, port);
        endPointHost = host;
        if (logStatus) Debug.Log("PassthroughFrameSender target is " + endPoint);
        return true;
    }

    private void SendFrame(byte[] jpg)
    {
        int payload = packetBuffer.Length - HeaderSize;
        int count = (jpg.Length + payload - 1) / payload;
        if (count > 512) return;

        frameId++;
        for (int i = 0; i < count; i++)
        {
            int offset = i * payload;
            int len = Mathf.Min(payload, jpg.Length - offset);

            packetBuffer[0] = (byte)'P';
            packetBuffer[1] = (byte)'C';
            packetBuffer[2] = (byte)(frameId);
            packetBuffer[3] = (byte)(frameId >> 8);
            packetBuffer[4] = (byte)(frameId >> 16);
            packetBuffer[5] = (byte)(frameId >> 24);
            packetBuffer[6] = (byte)i;
            packetBuffer[7] = (byte)(i >> 8);
            packetBuffer[8] = (byte)count;
            packetBuffer[9] = (byte)(count >> 8);
            Buffer.BlockCopy(jpg, offset, packetBuffer, HeaderSize, len);

            try { udp.Send(packetBuffer, HeaderSize + len, endPoint); }
            catch (Exception e)
            {
                if (logStatus) Debug.LogWarning("PassthroughFrameSender send failed: " + e.Message);
                endPoint = null;
                return;
            }
        }
        lastSendTime = Time.unscaledTime;
    }
}