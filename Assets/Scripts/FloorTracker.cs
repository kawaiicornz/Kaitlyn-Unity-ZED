using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Game-scene helper. Finds the tracked person (the object tagged "Player"), takes the point on
/// their body (feet or hips), filters out jitter, and converts it to a floor position using the
/// saved floor calibration. Other scripts read FloorPosition from here.
/// </summary>
[DefaultExecutionOrder(100)] // after the ZED plugin writes this frame's pelvis
public class FloorTracker : MonoBehaviour
{
    public enum Point { Feet, Hips }

    [Header("Tracking")]
    public string playerTag = "Player";
    public Point trackedPoint = Point.Hips;       // pelvis. Keep this the same as the calibration scene.
    public float filterSmoothTime = 0.12f;        // smoothing in seconds (0 = none)
    [Tooltip("Turns the floor position 180 degrees around the ZED camera. Does not move the rig or the avatar. Leave the ZED object's own rotation at 0.")]
    public bool faceOpposite = true;

    [Header("Calibration")]
    public bool useCalibration = true;            // turn off to ignore the saved file

    [Header("Live values (read only, for checking)")]
    public bool calibrationLoaded;
    public Vector2 liveFloorPosition;             // where the person is on the floor, in meters
    public string trackingSource = "no tracked person";

    /// <summary>True when a saved calibration was found and is being used.</summary>
    public bool IsCalibrated { get { return useCalibration && calibrationLoaded; } }

    /// <summary>True while a person is being tracked.</summary>
    public bool HasPlayer { get; private set; }

    /// <summary>The person's position on the floor (calibrated if available, otherwise raw ZED x, z).</summary>
    public Vector2 FloorPosition { get; private set; }

    FloorCalibrationData data;

    // Filter: median of the last 5 readings, then smoothing
    readonly Vector2[] medBuf = new Vector2[5];
    readonly float[] tmpA = new float[5];
    int medIdx, medCount;
    Vector2 smoothedPos, smoothedVel;
    bool smoothInit;
    float lostTime;

    void Awake()
    {
        calibrationLoaded = FloorCalibrationData.TryLoad(out data);
        if (calibrationLoaded && data.meanErrorMeters > 0.15f)
        {
            Debug.LogWarning("FloorTracker: saved calibration is off by " + (data.meanErrorMeters * 100f).ToString("0") +
                             " cm, so it will not be used. Run the calibration scene again.");
            calibrationLoaded = false;
            data = null;
        }
        else if (!calibrationLoaded)
            Debug.LogWarning("FloorTracker: no saved floor calibration found at " + FloorCalibrationData.FilePath +
                             ". Scripts will fall back to the raw tracking.");
    }

    // After the ZED plugin's OnAnimatorIK, which is when the pelvis target for this frame exists.
    void LateUpdate()
    {
        Vector3 world;
        HasPlayer = FloorBodyPoint.TryReadZedPelvis(out world, out trackingSource);

        if (!HasPlayer)
        {
            lostTime += Time.deltaTime;
            if (lostTime > 1f) ResetFilter();
            return;
        }

        if (faceOpposite)
        {
            Vector3 turned = FloorFacing.TurnAround(world, FloorFacing.Pivot());
            turned.y = world.y;
            world = turned;
        }

        Vector2 filtered = Filter(new Vector2(world.x, world.z));
        FloorPosition = IsCalibrated ? data.Map(filtered) : filtered;
        liveFloorPosition = FloorPosition;
        lostTime = 0f;
    }

    // ---------------------------------------------------------------- filter

    Vector2 Filter(Vector2 raw)
    {
        medBuf[medIdx] = raw;
        medIdx = (medIdx + 1) % medBuf.Length;
        medCount = Mathf.Min(medCount + 1, medBuf.Length);

        Vector2 med = new Vector2(Median(0), Median(1));
        if (filterSmoothTime <= 0f) return med;

        if (!smoothInit)
        {
            smoothedPos = med;
            smoothedVel = Vector2.zero;
            smoothInit = true;
        }
        smoothedPos = Vector2.SmoothDamp(smoothedPos, med, ref smoothedVel, filterSmoothTime);
        return smoothedPos;
    }

    float Median(int axis)
    {
        for (int i = 0; i < medCount; i++) tmpA[i] = axis == 0 ? medBuf[i].x : medBuf[i].y;
        Array.Sort(tmpA, 0, medCount);
        return tmpA[medCount / 2];
    }

    void ResetFilter()
    {
        medIdx = 0;
        medCount = 0;
        smoothInit = false;
    }
}