using System.Collections.Generic;
using UnityEngine;

public class PassthroughInkDrawer : MonoBehaviour
{
    [SerializeField] VrStylusHandler stylus;   // the handler in the MX Ink prefab
    [SerializeField] Transform stylusTip;      // the prefab's tip transform
    [SerializeField] Material lineMaterial;
    [SerializeField] float width = 0.004f;
    [SerializeField] float minPointDistance = 0.002f;
    [SerializeField] float pressureThreshold = 0.05f;

    LineRenderer current;
    readonly List<Vector3> points = new();

    void Update()
    {
        var state = stylus.CurrentState;   // verify this name in VrStylusHandler.cs
        float pressure = Mathf.Max(state.tip_value, state.cluster_middle_value);

        if (pressure > pressureThreshold)
        {
            if (current == null) StartLine();
            Vector3 p = stylusTip.position;
            if (points.Count == 0 || Vector3.Distance(points[^1], p) > minPointDistance)
            {
                points.Add(p);
                current.positionCount = points.Count;
                current.SetPosition(points.Count - 1, p);
                current.widthMultiplier = Mathf.Lerp(width * 0.3f, width, pressure);
            }
        }
        else if (current != null)
        {
            current = null;
        }
    }

    void StartLine()
    {
        points.Clear();
        var go = new GameObject("Stroke");
        current = go.AddComponent<LineRenderer>();
        current.material = lineMaterial;
        current.useWorldSpace = true;
        current.numCapVertices = 4;
        current.numCornerVertices = 4;
        current.positionCount = 0;
    }
}