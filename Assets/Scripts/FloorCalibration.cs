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
    public bool usedHomography;          // false = affine fit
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
    /// Fits a mapping from tracked (x, z) points to floor (u, v) points. Uses a full perspective
    /// (homography) fit when there are enough well-spread points, otherwise an affine fit.
    /// </summary>
    public static bool Fit(IList<Vector2> tracked, IList<Vector2> floor, out double[] h, out bool homography)
    {
        h = null;
        homography = false;
        int n = tracked.Count;
        if (n < 4) return false;

        // Homography: 8 unknowns, needs plenty of points spread over the floor.
        if (n >= 8)
        {
            double[,] N = new double[8, 8];
            double[] r = new double[8];
            for (int i = 0; i < n; i++)
            {
                double x = tracked[i].x, z = tracked[i].y;
                double u = floor[i].x, v = floor[i].y;
                Accumulate(N, r, new double[] { x, z, 1, 0, 0, 0, -u * x, -u * z }, u);
                Accumulate(N, r, new double[] { 0, 0, 0, x, z, 1, -v * x, -v * z }, v);
            }

            double[] s;
            if (Solve(N, r, 8, out s))
            {
                h = new double[] { s[0], s[1], s[2], s[3], s[4], s[5], s[6], s[7], 1.0 };
                homography = true;
                return true;
            }
        }

        // Affine: 6 unknowns (rotation, scale, shear, offset).
        {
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