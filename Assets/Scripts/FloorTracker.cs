using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Game-scene helper. Finds the tracked person (the object tagged "Player"), takes the point on
/// their body (feet or hips), filters out jitter, and converts it to a floor position using the
/// saved floor calibration. Other scripts read FloorPosition from here.
/// </summary>
[DefaultExecutionOrder(-100)]
public class FloorTracker : MonoBehaviour
{
    public enum Point { Feet, Hips }

    [Header("Tracking")]
    public string playerTag = "Player";
    public Point trackedPoint = Point.Feet;       // use the same choice as in the calibration scene
    public float filterSmoothTime = 0.12f;        // smoothing in seconds (0 = none)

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

    GameObject cachedPlayer;
    readonly List<Transform> points = new List<Transform>();
    float nextScan;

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
        if (!calibrationLoaded)
            Debug.LogWarning("FloorTracker: no saved floor calibration found at " + FloorCalibrationData.FilePath +
                             ". Scripts will fall back to the raw tracking.");
    }

    void Update()
    {
        Vector2 raw;
        HasPlayer = TryGetPoint(out raw);

        if (HasPlayer)
        {
            Vector2 filtered = Filter(raw);
            FloorPosition = IsCalibrated ? data.Map(filtered) : filtered;
            liveFloorPosition = FloorPosition;
            lostTime = 0f;
        }
        else
        {
            lostTime += Time.deltaTime;
            if (lostTime > 1f) ResetFilter();   // person gone a while: start fresh when they return
        }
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

    // ---------------------------------------------------------------- finding the tracked point

    bool TryGetPoint(out Vector2 xz)
    {
        xz = Vector2.zero;

        if (cachedPlayer != null && !cachedPlayer.activeInHierarchy) cachedPlayer = null;

        if (cachedPlayer == null)
        {
            GameObject p = null;
            try { p = GameObject.FindWithTag(playerTag); }
            catch (UnityException) { /* the tag does not exist in this project */ }

            if (p == null)
            {
                trackingSource = "no tracked person";
                points.Clear();
                return false;
            }

            cachedPlayer = p;
            FindPoints(p);
            nextScan = Time.time + 1f;
        }

        // The skeleton may be built a moment after the avatar appears, so look again briefly.
        if (points.Count == 0 && Time.time >= nextScan)
        {
            FindPoints(cachedPlayer);
            nextScan = Time.time + 1f;
        }

        Vector3 sum = Vector3.zero;
        int n = 0;
        foreach (Transform t in points)
        {
            if (t == null) continue;
            sum += t.position;
            n++;
        }
        if (n == 0)
        {
            sum = cachedPlayer.transform.position;
            n = 1;
        }

        sum /= n;
        xz = new Vector2(sum.x, sum.z);
        return true;
    }

    void FindPoints(GameObject player)
    {
        points.Clear();
        Animator anim = player.GetComponentInChildren<Animator>();
        Transform[] all = player.GetComponentsInChildren<Transform>();

        if (trackedPoint == Point.Hips)
        {
            if (anim != null && anim.isHuman)
            {
                Transform hips = anim.GetBoneTransform(HumanBodyBones.Hips);
                if (hips != null)
                {
                    points.Add(hips);
                    trackingSource = "hip bone";
                    return;
                }
            }

            foreach (Transform t in all)
            {
                string n = t.name.ToLowerInvariant();
                if (n.Contains("pelvis") || n.Contains("hip")) points.Add(t);
            }
            if (points.Count > 0)
            {
                trackingSource = "joints named hip/pelvis (" + points.Count + ")";
                return;
            }
        }

        // Feet (also the fallback if no hip joints were found)
        if (anim != null && anim.isHuman)
        {
            Transform l = anim.GetBoneTransform(HumanBodyBones.LeftFoot);
            Transform r = anim.GetBoneTransform(HumanBodyBones.RightFoot);
            if (l != null) points.Add(l);
            if (r != null) points.Add(r);
            if (points.Count > 0)
            {
                trackingSource = "foot bones (" + points.Count + ")";
                return;
            }
        }

        foreach (Transform t in all)
            if (t.name.ToLowerInvariant().Contains("foot")) points.Add(t);

        if (points.Count == 0)
        {
            foreach (Transform t in all)
                if (t.name.ToLowerInvariant().Contains("ankle")) points.Add(t);
        }

        if (points.Count > 0) trackingSource = "joints named foot/ankle (" + points.Count + ")";
        else trackingSource = "Player root (no foot joints found)";
    }
}