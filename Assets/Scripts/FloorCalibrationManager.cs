using System;
using System.Collections.Generic;
using System.Text;
using TMPro;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Calibration scene controller. Shows a grid of dots on the floor (through a top-down projector
/// camera). The person stands still on each lit dot in turn; the tracked position of their feet is
/// recorded automatically. When all dots are done, a mapping from ZED coordinates to the floor is
/// fitted and saved, and a dot follows the person to prove it works.
/// </summary>
public class FloorCalibrationManager : MonoBehaviour
{
    [Header("References")]
    public Camera projectorCamera;          // the camera whose view is projected onto the floor
    public TMP_Text statusText;             // live progress / accuracy text

    [Header("Projected floor area (meters)")]
    public float areaWidth = 5.7404f;       // x: length of the projected area
    public float areaDepth = 3.2258f;       // z: depth of the projected area

    [Header("Dot grid")]
    public int columns = 5;
    public int rows = 4;
    public float edgeMargin = 0.35f;        // keeps the outer dots away from the edge of the projection
    public float dotDiameter = 0.2f;

    [Header("Automatic capture")]
    public float holdSeconds = 2f;          // how long the person must stand still on a dot
    public float stillRadius = 0.08f;       // movement allowed while "standing still" (meters)
    public float minMoveBetweenDots = 0.4f; // must walk this far from the last dot before the next capture starts
    public float glitchGraceSeconds = 0.6f; // tracking glitches shorter than this don't restart the hold timer

    [Header("Tracking")]
    public string playerTag = "Player";
    public string dotLayerName = "Calibration"; // optional layer, so the projector camera shows only the dots

    public enum TrackedPoint { Feet, Hips }
    public TrackedPoint trackedPoint = TrackedPoint.Feet;  // Hips is steadier if the foot joints are very jittery
    public float filterSmoothTime = 0.12f;                 // smoothing of the tracked position in seconds (0 = none)

    [Header("After calibration")]
    public bool saveOnComplete = true;
    public float followerDiameter = 0.25f;
    public float followSmoothTime = 0.25f;
    public float followMaxSpeed = 4f;       // meters per second: the dot can't leap faster than this

    [Header("Colors")]
    public Color pendingColor = new Color(0.45f, 0.45f, 0.45f);
    public Color currentColor = Color.yellow;
    public Color doneColor = new Color(0.1f, 0.8f, 0.2f);
    public Color followerColor = Color.cyan;

    class Dot
    {
        public Vector2 floorPos;     // where the dot is on the floor (meters from area center)
        public Vector2 tracked;      // the tracked position recorded on it
        public bool done;
        public float stability = -1f; // how steady the person stood (RMS, meters)
        public float error = -1f;     // distance between where the fit puts it and where it really is
        public Transform tf;
        public Material mat;
    }

    readonly List<Dot> dots = new List<Dot>();
    Transform followerTf;
    Material followerMat;
    Vector3 followerVel;

    int current;
    int doneCount;
    bool complete;
    bool needsMove;
    Vector2 lastRecorded;

    // Capture attempt
    bool attemptActive;
    Vector2 attemptAnchor;
    float attemptTime;
    readonly List<Vector2> samples = new List<Vector2>();
    float outlierTime;

    // Position filter: median of the last 5 readings (removes spikes), then smoothing
    readonly Vector2[] medBuf = new Vector2[5];
    readonly float[] tmpA = new float[5];
    int medIdx, medCount;
    Vector2 smoothedPos, smoothedVel;
    bool smoothInit;
    float lostTime;

    // Fit
    FloorCalibrationData data;
    bool fitOk;
    string savedMessage = "";

    // Tracking
    GameObject cachedPlayer;
    readonly List<Transform> feet = new List<Transform>();
    string footSource = "no tracked person";
    float nextFeetScan;
    bool haveNow;
    Vector2 trackedNow;

    // ---------------------------------------------------------------- setup

    void Start()
    {
        SetupCamera();
        BuildDots();
        BuildFollower();
        RefreshText();
    }

    void SetupCamera()
    {
        if (projectorCamera == null)
        {
            Debug.LogWarning("FloorCalibrationManager: assign the Projector Camera.");
            return;
        }

        projectorCamera.orthographic = true;
        projectorCamera.orthographicSize = areaDepth * 0.5f;
        projectorCamera.transform.position = new Vector3(0f, 10f, 0f);
        projectorCamera.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        projectorCamera.nearClipPlane = 0.1f;
        projectorCamera.farClipPlane = 50f;
        projectorCamera.clearFlags = CameraClearFlags.SolidColor;
        projectorCamera.backgroundColor = Color.black;

        int layer = LayerMask.NameToLayer(dotLayerName);
        if (layer >= 0) projectorCamera.cullingMask = 1 << layer;
    }

    void BuildDots()
    {
        int layer = LayerMask.NameToLayer(dotLayerName);
        float x0 = -areaWidth * 0.5f + edgeMargin;
        float x1 = areaWidth * 0.5f - edgeMargin;
        float z0 = -areaDepth * 0.5f + edgeMargin;
        float z1 = areaDepth * 0.5f - edgeMargin;

        // Row by row, snaking back and forth so there is never a long walk between dots.
        for (int r = 0; r < rows; r++)
        {
            for (int k = 0; k < columns; k++)
            {
                int c = (r % 2 == 0) ? k : (columns - 1 - k);
                float fx = columns > 1 ? (float)c / (columns - 1) : 0.5f;
                float fz = rows > 1 ? (float)r / (rows - 1) : 0.5f;
                Vector2 pos = new Vector2(Mathf.Lerp(x0, x1, fx), Mathf.Lerp(z0, z1, fz));

                Dot d = new Dot();
                d.floorPos = pos;
                d.mat = new Material(Shader.Find("Sprites/Default"));
                d.tf = MakeDisc("Dot " + (dots.Count + 1), pos, dotDiameter, d.mat, layer);
                dots.Add(d);
            }
        }
    }

    void BuildFollower()
    {
        int layer = LayerMask.NameToLayer(dotLayerName);
        followerMat = new Material(Shader.Find("Sprites/Default"));
        followerMat.color = followerColor;
        followerTf = MakeDisc("Follower Dot", Vector2.zero, followerDiameter, followerMat, layer);
        followerTf.position = new Vector3(0f, 0.01f, 0f);
        followerTf.gameObject.SetActive(false);
    }

    Transform MakeDisc(string objName, Vector2 floorPos, float diameter, Material mat, int layer)
    {
        GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        go.name = objName;
        Destroy(go.GetComponent<Collider>());
        go.transform.SetParent(transform, false);
        go.transform.position = new Vector3(floorPos.x, 0f, floorPos.y);
        go.transform.localScale = new Vector3(diameter, 0.0025f, diameter);
        go.GetComponent<Renderer>().sharedMaterial = mat;
        if (layer >= 0) go.layer = layer;
        return go.transform;
    }

    // ---------------------------------------------------------------- per frame

    void Update()
    {
        HandleKeys();

        Vector2 raw;
        haveNow = TryGetFoot(out raw);
        if (haveNow)
        {
            trackedNow = Filter(raw);
            lostTime = 0f;
        }
        else
        {
            lostTime += Time.deltaTime;
            if (lostTime > 1f) ResetFilter();   // person gone for a while: start fresh when they return
        }

        if (!complete) UpdateCapture();
        else UpdateFollower();

        AnimateDots();
        RefreshText();
    }

    void UpdateCapture()
    {
        if (current >= dots.Count)
        {
            ResetAttempt();
            return;
        }

        // A brief tracking dropout pauses the hold instead of restarting it.
        if (!haveNow)
        {
            outlierTime += Time.deltaTime;
            if (outlierTime > glitchGraceSeconds) ResetAttempt();
            return;
        }

        // After a dot is recorded, wait until the person has walked away from it.
        if (needsMove)
        {
            if (Vector2.Distance(trackedNow, lastRecorded) >= minMoveBetweenDots) needsMove = false;
            else
            {
                ResetAttempt();
                return;
            }
        }

        if (!attemptActive) StartAttempt(trackedNow);

        if (Vector2.Distance(trackedNow, attemptAnchor) <= stillRadius)
        {
            // Standing still: the hold timer runs and the reference point follows slowly.
            outlierTime = 0f;
            attemptTime += Time.deltaTime;
            samples.Add(trackedNow);
            attemptAnchor = Vector2.Lerp(attemptAnchor, trackedNow, 0.1f);
        }
        else
        {
            // Moved or glitched: the timer pauses. Only a longer disturbance restarts the hold.
            outlierTime += Time.deltaTime;
            if (outlierTime > glitchGraceSeconds) StartAttempt(trackedNow);
            return;
        }

        if (attemptTime >= holdSeconds) RecordCurrent();
    }

    void RecordCurrent()
    {
        Vector2 mean = Vector2.zero;
        foreach (Vector2 s in samples) mean += s;
        mean /= samples.Count;

        float sq = 0f;
        foreach (Vector2 s in samples) sq += (s - mean).sqrMagnitude;

        Dot d = dots[current];
        d.tracked = mean;
        d.stability = Mathf.Sqrt(sq / samples.Count);
        d.done = true;

        lastRecorded = mean;
        needsMove = true;
        current++;
        ResetAttempt();
        Refit();

        if (current >= dots.Count) Complete();
    }

    void ResetAttempt()
    {
        attemptActive = false;
        attemptTime = 0f;
        outlierTime = 0f;
        samples.Clear();
    }

    void StartAttempt(Vector2 pos)
    {
        attemptActive = true;
        attemptAnchor = pos;
        attemptTime = 0f;
        outlierTime = 0f;
        samples.Clear();
    }

    // ---------------------------------------------------------------- position filter

    Vector2 Filter(Vector2 raw)
    {
        // Median of the last 5 readings throws out sudden one-off jumps.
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

    // ---------------------------------------------------------------- fitting

    void Refit()
    {
        var tr = new List<Vector2>();
        var fl = new List<Vector2>();
        var idx = new List<int>();

        foreach (Dot d in dots) d.error = -1f;

        for (int i = 0; i < dots.Count; i++)
        {
            if (!dots[i].done) continue;
            tr.Add(dots[i].tracked);
            fl.Add(dots[i].floorPos);
            idx.Add(i);
        }

        doneCount = tr.Count;
        fitOk = false;
        if (tr.Count < 4) return;

        double[] h;
        bool hom;
        if (!FloorCalibrationSolver.Fit(tr, fl, out h, out hom)) return;

        data = new FloorCalibrationData();
        data.h = h;
        data.usedHomography = hom;
        data.areaWidth = areaWidth;
        data.areaDepth = areaDepth;
        data.pointCount = tr.Count;

        float sum = 0f, max = 0f;
        for (int k = 0; k < tr.Count; k++)
        {
            float e = Vector2.Distance(data.Map(tr[k]), fl[k]);
            dots[idx[k]].error = e;
            sum += e;
            max = Mathf.Max(max, e);
        }
        data.meanErrorMeters = sum / tr.Count;
        data.maxErrorMeters = max;
        data.savedAt = DateTime.Now.ToString("s");
        fitOk = true;
    }

    void Complete()
    {
        complete = true;
        if (fitOk && saveOnComplete)
        {
            try
            {
                data.Save();
                savedMessage = "Saved: " + FloorCalibrationData.FilePath;
            }
            catch (Exception e)
            {
                savedMessage = "Could not save: " + e.Message;
            }
        }
    }

    // ---------------------------------------------------------------- after calibration

    void UpdateFollower()
    {
        if (!fitOk || !haveNow)
        {
            followerTf.gameObject.SetActive(false);
            return;
        }

        Vector2 f = data.Map(trackedNow);
        f.x = Mathf.Clamp(f.x, -areaWidth * 0.5f, areaWidth * 0.5f);
        f.y = Mathf.Clamp(f.y, -areaDepth * 0.5f, areaDepth * 0.5f);
        Vector3 target = new Vector3(f.x, 0.01f, f.y);

        if (!followerTf.gameObject.activeSelf)
        {
            followerTf.gameObject.SetActive(true);
            followerTf.position = target;
            followerVel = Vector3.zero;
        }
        followerTf.position = Vector3.SmoothDamp(followerTf.position, target, ref followerVel, followSmoothTime, followMaxSpeed);
    }

    // ---------------------------------------------------------------- visuals

    void AnimateDots()
    {
        for (int i = 0; i < dots.Count; i++)
        {
            Dot d = dots[i];
            Color c;
            float s = 1f;

            if (d.done)
            {
                c = doneColor;
            }
            else if (!complete && i == current)
            {
                float k = attemptActive ? Mathf.Clamp01(attemptTime / holdSeconds) : 0f;
                c = Color.Lerp(currentColor, Color.white, k);
                s = 1f + 0.15f * Mathf.Sin(Time.time * 6f);
            }
            else
            {
                c = pendingColor;
            }

            d.mat.color = c;
            d.tf.localScale = new Vector3(dotDiameter * s, 0.0025f, dotDiameter * s);
        }
    }

    void RefreshText()
    {
        if (statusText == null) return;

        var sb = new StringBuilder();
        sb.AppendLine(complete ? "FLOOR CALIBRATION - COMPLETE" : "FLOOR CALIBRATION");

        float frac = dots.Count > 0 ? (float)doneCount / dots.Count : 0f;
        sb.AppendLine("Progress: " + doneCount + "/" + dots.Count + " (" + (frac * 100f).ToString("0") + "%)  [" + Bar(frac) + "]");

        if (!complete)
        {
            if (!haveNow) sb.AppendLine("Waiting for a tracked person...");
            else if (needsMove) sb.AppendLine("Dot " + (current + 1) + ": walk to the lit dot");
            else sb.AppendLine("Dot " + (current + 1) + ": stand still on it  " + attemptTime.ToString("0.0") + " / " + holdSeconds.ToString("0.0") + " s");
        }

        sb.AppendLine("Tracking: " + footSource);

        if (fitOk)
        {
            string kind = data.usedHomography ? "perspective (homography)" : "affine";
            sb.AppendLine("Fit: " + kind + " from " + data.pointCount + " dots");
            sb.AppendLine("Mean error: " + (data.meanErrorMeters * 100f).ToString("0.0") + " cm   Max error: " + (data.maxErrorMeters * 100f).ToString("0.0") + " cm   (" + Rating(data.meanErrorMeters) + ")");

            int worst = -1;
            float worstErr = 0f;
            for (int i = 0; i < dots.Count; i++)
            {
                if (dots[i].error > worstErr)
                {
                    worstErr = dots[i].error;
                    worst = i;
                }
            }
            if (worst >= 0) sb.AppendLine("Worst dot: #" + (worst + 1) + " (" + (worstErr * 100f).ToString("0.0") + " cm off)");
        }
        else
        {
            sb.AppendLine("Fit: needs 4+ dots spread across the floor");
        }

        int last = LastDoneIndex();
        if (last >= 0)
        {
            Dot d = dots[last];
            string err = d.error >= 0f ? ", fit error " + (d.error * 100f).ToString("0.0") + " cm" : "";
            sb.AppendLine("Last dot (#" + (last + 1) + "): steadiness +/-" + (d.stability * 100f).ToString("0.0") + " cm" + err);
        }

        if (complete)
        {
            if (savedMessage.Length > 0) sb.AppendLine(savedMessage);
            if (fitOk && haveNow)
            {
                Vector2 f = data.Map(trackedNow);
                sb.AppendLine("You are at floor (" + f.x.ToString("0.00") + ", " + f.y.ToString("0.00") + ") m");
            }
        }

        if (projectorCamera != null)
        {
            float want = areaWidth / areaDepth;
            if (Mathf.Abs(projectorCamera.aspect - want) > 0.03f)
                sb.AppendLine("WARNING: screen aspect " + projectorCamera.aspect.ToString("0.00") + " should be " + want.ToString("0.00") + " to match the floor");
        }

        sb.AppendLine("Keys: R redo last dot | C clear all | F finish early (6+ dots)");
        statusText.text = sb.ToString();
    }

    static string Bar(float f)
    {
        const int len = 20;
        int n = Mathf.RoundToInt(Mathf.Clamp01(f) * len);
        return new string('#', n) + new string('-', len - n);
    }

    static string Rating(float meanErrorMeters)
    {
        float cm = meanErrorMeters * 100f;
        if (cm < 3f) return "excellent";
        if (cm < 6f) return "good";
        if (cm < 10f) return "fair";
        return "poor - consider redoing";
    }

    int LastDoneIndex()
    {
        for (int i = dots.Count - 1; i >= 0; i--)
            if (dots[i].done) return i;
        return -1;
    }

    // ---------------------------------------------------------------- keys

    void HandleKeys()
    {
        if (RedoPressed()) RedoLast();
        if (ClearPressed()) ClearAll();
        if (FinishPressed() && !complete && doneCount >= 6 && fitOk) Complete();
    }

    void RedoLast()
    {
        if (complete)
        {
            complete = false;
            savedMessage = "";
            current = dots.Count;
            followerTf.gameObject.SetActive(false);
        }
        if (current <= 0) return;

        current--;
        dots[current].done = false;
        dots[current].stability = -1f;
        needsMove = false;     // the person is probably still standing on it
        ResetAttempt();
        Refit();
    }

    void ClearAll()
    {
        foreach (Dot d in dots)
        {
            d.done = false;
            d.stability = -1f;
            d.error = -1f;
        }
        current = 0;
        complete = false;
        needsMove = false;
        savedMessage = "";
        followerTf.gameObject.SetActive(false);
        ResetAttempt();
        Refit();
    }

    bool RedoPressed()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.R);
#endif
    }

    bool ClearPressed()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null && Keyboard.current.cKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.C);
#endif
    }

    bool FinishPressed()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null && Keyboard.current.fKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.F);
#endif
    }

    // ---------------------------------------------------------------- tracked feet

    // The tracked point is the midpoint of both feet on the floor (x, z). If there are no foot
    // joints it falls back to the Player object's own position; the Tracking line says which.
    bool TryGetFoot(out Vector2 xz)
    {
        xz = Vector2.zero;

        if (cachedPlayer != null && !cachedPlayer.activeInHierarchy) cachedPlayer = null;

        if (cachedPlayer == null)
        {
            GameObject p = null;
            try { p = GameObject.FindWithTag(playerTag); }
            catch (UnityException) { /* tag does not exist in this project */ }

            if (p == null)
            {
                footSource = "no tracked person";
                feet.Clear();
                return false;
            }

            cachedPlayer = p;
            FindFeet(p);
            nextFeetScan = Time.time + 1f;
        }

        // The skeleton may be built a moment after the avatar appears, so look again briefly.
        if (feet.Count == 0 && Time.time >= nextFeetScan)
        {
            FindFeet(cachedPlayer);
            nextFeetScan = Time.time + 1f;
        }

        Vector3 sum = Vector3.zero;
        int n = 0;
        foreach (Transform t in feet)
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

    void FindFeet(GameObject player)
    {
        feet.Clear();

        // Optional: track the hips instead of the feet (steadier when the foot joints jitter a lot).
        if (trackedPoint == TrackedPoint.Hips)
        {
            Animator hipAnim = player.GetComponentInChildren<Animator>();
            if (hipAnim != null && hipAnim.isHuman)
            {
                Transform hips = hipAnim.GetBoneTransform(HumanBodyBones.Hips);
                if (hips != null)
                {
                    feet.Add(hips);
                    footSource = "hip bone";
                    return;
                }
            }

            foreach (Transform t in player.GetComponentsInChildren<Transform>())
            {
                string n = t.name.ToLowerInvariant();
                if (n.Contains("pelvis") || n.Contains("hip")) feet.Add(t);
            }
            if (feet.Count > 0)
            {
                footSource = "joints named hip/pelvis (" + feet.Count + ")";
                return;
            }
        }

        // 1) Humanoid avatar: use the real foot bones.
        Animator anim = player.GetComponentInChildren<Animator>();
        if (anim != null && anim.isHuman)
        {
            Transform l = anim.GetBoneTransform(HumanBodyBones.LeftFoot);
            Transform r = anim.GetBoneTransform(HumanBodyBones.RightFoot);
            if (l != null) feet.Add(l);
            if (r != null) feet.Add(r);
            if (feet.Count > 0)
            {
                footSource = "foot bones (" + feet.Count + ")";
                return;
            }
        }

        // 2) Otherwise look for joints with "foot" (then "ankle") in their name.
        Transform[] all = player.GetComponentsInChildren<Transform>();
        foreach (Transform t in all)
            if (t.name.ToLowerInvariant().Contains("foot")) feet.Add(t);

        if (feet.Count == 0)
        {
            foreach (Transform t in all)
                if (t.name.ToLowerInvariant().Contains("ankle")) feet.Add(t);
        }

        if (feet.Count > 0) footSource = "joints named foot/ankle (" + feet.Count + ")";
        else footSource = "Player root (no foot joints found)";
    }
}