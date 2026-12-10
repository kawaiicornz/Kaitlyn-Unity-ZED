using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

/// <summary>
/// The saved result of a floor calibration. It converts a tracked position (ZED world x, z)
/// into a position on the projected floor (meters from the center of the projected area).
/// The calibration scene writes this to a file; the game scene can load it with TryLoad().
/// </summary>
[Serializable]
public class FloorCalibrationData
{
    public double[] h = new double[9];   // 3x3 matrix, row-major: tracked (x, z) -> floor (u, v)
    public bool usedHomography;          // old files only; new fits stay on similarity or affine
    public string model;                 // "similarity" or "affine"
    public float areaWidth;              // projected floor area, meters (x)
    public float areaDepth;              // projected floor area, meters (z)
    public int pointCount;               // how many dots the fit used
    public float meanErrorMeters;        // average error of the fit over the calibration dots
    public float maxErrorMeters;         // worst error over the calibration dots
    public string savedAt;

    public static string FilePath
    {
        get { return Path.Combine(Application.persistentDataPath, "FloorCalibration.json"); }
    }

    /// <summary>Converts a tracked (x, z) position into floor coordinates (x, z in meters, area center = 0,0).</summary>
    public Vector2 Map(Vector2 tracked)
    {
        double x = tracked.x;
        double z = tracked.y;
        double w = h[6] * x + h[7] * z + h[8];
        if (Math.Abs(w) < 1e-9) w = 1e-9;
        double u = (h[0] * x + h[1] * z + h[2]) / w;
        double v = (h[3] * x + h[4] * z + h[5]) / w;
        return new Vector2((float)u, (float)v);
    }

    public void Save()
    {
        File.WriteAllText(FilePath, JsonUtility.ToJson(this, true));
    }

    public static bool TryLoad(out FloorCalibrationData data)
    {
        data = null;
        try
        {
            if (!File.Exists(FilePath)) return false;
            data = JsonUtility.FromJson<FloorCalibrationData>(File.ReadAllText(FilePath));
            return data != null && data.h != null && data.h.Length == 9;
        }
        catch (Exception e)
        {
            Debug.LogWarning("Could not load floor calibration: " + e.Message);
            data = null;
            return false;
        }
    }
}

/// <summary>Least-squares fitting of the tracked -> floor mapping.</summary>
public static class FloorCalibrationSolver
{
    /// <summary>
    /// Fits a mapping from tracked (x, z) points to floor (u, v) points.
    /// Both spaces are metric floor planes, so the fit is a similarity (rotation, uniform scale,
    /// offset). An affine fit is used only when it is clearly more accurate.
    /// </summary>
    public static bool Fit(IList<Vector2> tracked, IList<Vector2> floor, out double[] h, out string model)
    {
        h = null;
        model = "";
        int n = tracked.Count;
        if (n < 2) return false;

        double[] similarity;
        bool haveSimilarity = FitSimilarity(tracked, floor, out similarity);
        double[] affine = null;
        bool haveAffine = n >= 3 && FitAffine(tracked, floor, out affine);

        float similarityError = haveSimilarity ? MeanError(similarity, tracked, floor) : float.MaxValue;
        float affineError = haveAffine ? MeanError(affine, tracked, floor) : float.MaxValue;

        // Affine can absorb shear, but its extra freedom also absorbs jitter. Take it only when
        // the error drop is real.
        if (haveAffine && affineError + 0.005f < similarityError * 0.85f)
        {
            h = affine;
            model = "affine";
            return true;
        }
        if (haveSimilarity)
        {
            h = similarity;
            model = "similarity";
            return true;
        }
        if (haveAffine)
        {
            h = affine;
            model = "affine";
            return true;
        }
        return false;
    }

    // Rotation, one scale, and an offset. Closed form, so a noisy dot cannot fold the floor.
    static bool FitSimilarity(IList<Vector2> tracked, IList<Vector2> floor, out double[] h)
    {
        h = null;
        int n = tracked.Count;
        double mx = 0, mz = 0, mu = 0, mv = 0;
        for (int i = 0; i < n; i++)
        {
            mx += tracked[i].x;
            mz += tracked[i].y;
            mu += floor[i].x;
            mv += floor[i].y;
        }
        mx /= n;
        mz /= n;
        mu /= n;
        mv /= n;

        double denom = 0, aNum = 0, bNum = 0;
        for (int i = 0; i < n; i++)
        {
            double x = tracked[i].x - mx;
            double z = tracked[i].y - mz;
            double u = floor[i].x - mu;
            double v = floor[i].y - mv;
            denom += x * x + z * z;
            aNum += x * u + z * v;
            bNum += x * v - z * u;
        }
        if (denom < 1e-8) return false;

        double a = aNum / denom;
        double b = bNum / denom;
        double tx = mu - a * mx + b * mz;
        double tz = mv - b * mx - a * mz;
        h = new double[] { a, -b, tx, b, a, tz, 0, 0, 1 };
        return true;
    }

    // Rotation, non-uniform scale, shear, and offset.
    static bool FitAffine(IList<Vector2> tracked, IList<Vector2> floor, out double[] h)
    {
        h = null;
        int n = tracked.Count;
        double[,] N = new double[3, 3];
        double[] rU = new double[3];
        double[] rV = new double[3];
        for (int i = 0; i < n; i++)
        {
            double[] row = { tracked[i].x, tracked[i].y, 1 };
            for (int a = 0; a < 3; a++)
            {
                for (int b = 0; b < 3; b++) N[a, b] += row[a] * row[b];
                rU[a] += row[a] * floor[i].x;
                rV[a] += row[a] * floor[i].y;
            }
        }

        double[] su, sv;
        if (!Solve((double[,])N.Clone(), rU, 3, out su)) return false;
        if (!Solve((double[,])N.Clone(), rV, 3, out sv)) return false;
        h = new double[] { su[0], su[1], su[2], sv[0], sv[1], sv[2], 0, 0, 1 };
        return true;
    }

    static float MeanError(double[] h, IList<Vector2> tracked, IList<Vector2> floor)
    {
        var data = new FloorCalibrationData();
        data.h = h;
        float sum = 0f;
        for (int i = 0; i < tracked.Count; i++)
            sum += Vector2.Distance(data.Map(tracked[i]), floor[i]);
        return sum / tracked.Count;
    }

    static void Accumulate(double[,] N, double[] r, double[] row, double rhs)
    {
        int n = row.Length;
        for (int a = 0; a < n; a++)
        {
            for (int b = 0; b < n; b++) N[a, b] += row[a] * row[b];
            r[a] += row[a] * rhs;
        }
    }

    // Gaussian elimination with partial pivoting. Modifies m and r.
    static bool Solve(double[,] m, double[] r, int n, out double[] x)
    {
        x = new double[n];
        for (int c = 0; c < n; c++)
        {
            int piv = c;
            double best = Math.Abs(m[c, c]);
            for (int i = c + 1; i < n; i++)
            {
                if (Math.Abs(m[i, c]) > best)
                {
                    best = Math.Abs(m[i, c]);
                    piv = i;
                }
            }
            if (best < 1e-12) return false;

            if (piv != c)
            {
                for (int j = 0; j < n; j++)
                {
                    double t = m[c, j];
                    m[c, j] = m[piv, j];
                    m[piv, j] = t;
                }
                double tr = r[c];
                r[c] = r[piv];
                r[piv] = tr;
            }

            for (int i = c + 1; i < n; i++)
            {
                double f = m[i, c] / m[c, c];
                for (int j = c; j < n; j++) m[i, j] -= f * m[c, j];
                r[i] -= f * r[c];
            }
        }

        for (int i = n - 1; i >= 0; i--)
        {
            double s = r[i];
            for (int j = i + 1; j < n; j++) s -= m[i, j] * x[j];
            x[i] = s / m[i, i];
        }
        return true;
    }
}

/// <summary>
/// Finds the pelvis, or the two feet, on a ZED avatar. The Player tag is often on a bone rather
/// than the object that owns the Animator, so the search starts from the Animator when there is one.
/// On a Mixamo rig the pelvis bone is named Hips.
/// </summary>
public static class FloorBodyPoint
{
    /// <summary>
    /// Among every active object with the tag, uses the one that actually has the requested joint.
    /// A test sphere tagged Player is ignored while the ZED rig is in the scene.
    /// </summary>
    /// <summary>
    /// The pelvis position the ZED plugin is actually using to place the avatar.
    /// The hip bone's transform is often still at its rest pose while this value moves.
    /// </summary>
    public static bool TryReadZedPelvis(out Vector3 world, out string source)
    {
        world = Vector3.zero;
        source = "no pelvis joint found";

        sl.ZEDSkeletonAnimator[] bodies = UnityEngine.Object.FindObjectsByType<sl.ZEDSkeletonAnimator>(
            FindObjectsInactive.Exclude);

        foreach (sl.ZEDSkeletonAnimator body in bodies)
        {
            if (body == null || body.Skhandler == null) continue;
            world = body.Skhandler.TargetBodyPositionWithHipOffset;
            source = "pelvis: " + body.name;
            return true;
        }

        return false;
    }

    public static bool TryFindTagged(string playerTag, bool pelvis, List<Transform> into, out string source, out GameObject body)
    {
        into.Clear();
        body = null;
        source = "no tracked person";

        GameObject[] tagged;
        try { tagged = GameObject.FindGameObjectsWithTag(playerTag); }
        catch (UnityException) { return false; }

        bool sawAny = false;
        foreach (GameObject go in tagged)
        {
            if (go == null || !go.activeInHierarchy) continue;
            sawAny = true;

            var found = new List<Transform>();
            Find(go, pelvis, found, out string foundSource);
            if (found.Count == 0) continue;

            body = go;
            source = foundSource;
            into.AddRange(found);
            return true;
        }

        if (sawAny) source = pelvis ? "no pelvis joint found" : "no foot joints found";
        return false;
    }

    public static void Find(GameObject player, bool pelvis, List<Transform> into, out string source)
    {
        into.Clear();
        source = "Player root (no pelvis joint found)";
        if (player == null)
        {
            source = "no tracked person";
            return;
        }

        Animator anim = player.GetComponentInParent<Animator>();
        if (anim == null) anim = player.GetComponentInChildren<Animator>();
        Transform root = anim != null ? anim.transform : player.transform;

        if (pelvis)
        {
            if (TakePelvis(anim, root, into))
                source = "pelvis: " + into[0].name;
            else
                source = "no pelvis joint found";
            return;
        }

        if (TakeFeet(anim, root, into))
        {
            source = into.Count >= 2
                ? "feet: " + into[0].name + " + " + into[1].name
                : "foot: " + into[0].name;
        }
    }

    static bool TakePelvis(Animator anim, Transform root, List<Transform> into)
    {
        if (anim != null && anim.isHuman)
        {
            Transform hip = anim.GetBoneTransform(HumanBodyBones.Hips);
            if (hip != null)
            {
                into.Add(hip);
                return true;
            }
        }

        Transform named = Best(root, "pelvis") ?? Best(root, "hips");
        if (named == null) return false;
        into.Add(named);
        return true;
    }

    static bool TakeFeet(Animator anim, Transform root, List<Transform> into)
    {
        if (anim != null && anim.isHuman)
        {
            Transform left = anim.GetBoneTransform(HumanBodyBones.LeftFoot);
            Transform right = anim.GetBoneTransform(HumanBodyBones.RightFoot);
            if (left != null) into.Add(left);
            if (right != null) into.Add(right);
            if (into.Count > 0) return true;
        }

        Transform leftFoot = Best(root, "leftfoot");
        Transform rightFoot = Best(root, "rightfoot");
        if (leftFoot != null) into.Add(leftFoot);
        if (rightFoot != null) into.Add(rightFoot);
        if (into.Count > 0) return true;

        Transform leftAnkle = Best(root, "leftankle");
        Transform rightAnkle = Best(root, "rightankle");
        if (leftAnkle != null) into.Add(leftAnkle);
        if (rightAnkle != null) into.Add(rightAnkle);
        return into.Count > 0;
    }

    // Shortest matching name, so the bone wins over a longer child such as a toe or an IK target.
    static Transform Best(Transform root, string token)
    {
        Transform best = null;
        foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
        {
            string n = Simplify(t.name);
            if (n.Contains("toe") || n.Contains("ik")) continue;
            if (n != token && !n.EndsWith(token)) continue;
            if (best == null || t.name.Length < best.name.Length) best = t;
        }
        return best;
    }

    static string Simplify(string boneName)
    {
        string n = boneName.ToLowerInvariant();
        int colon = n.LastIndexOf(':');
        if (colon >= 0 && colon < n.Length - 1) n = n.Substring(colon + 1);
        return n.Replace("_", "").Replace(" ", "");
    }
}

/// <summary>
/// Turns a tracked position 180 degrees around the ZED camera.
/// The ZED plugin owns the camera object's rotation, so this is the safe way to face the rig the other way.
/// </summary>
public static class FloorFacing
{
    public static Vector3 Pivot()
    {
        sl.ZEDManager zed = UnityEngine.Object.FindAnyObjectByType<sl.ZEDManager>();
        return zed != null ? zed.transform.position : Vector3.zero;
    }

    public static Vector3 TurnAround(Vector3 worldPos, Vector3 pivot)
    {
        Vector3 offset = worldPos - pivot;
        offset.x = -offset.x;
        offset.z = -offset.z;
        return pivot + offset;
    }
}