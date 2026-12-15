// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using GaussianSplatting.Runtime;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    // shortcut: a single, roughly level storey near a known foot position. Author multi-level floors by hand.
    public static class GaussianSplatFloor
    {
        const float Cell = 0.2f;

        // The pose lies on the top face. Size is measured along its local X/Z axes.
        public static Pose Estimate(GaussianSplatRenderer scan, Vector3 feet, float height, float radius, out Vector2 size)
        {
            if (!scan || scan.isLoading || !scan.HasValidRenderSetup)
                throw new InvalidOperationException("Wait for the scan to finish loading.");
            var samples = new Dictionary<Vector2Int, List<float>>();
            var blockers = new HashSet<Vector3Int>();
            var support = new List<float>();
            scan.EditorReadSplats(scan.EditorSourceRevision, 0.25f, (world, _, _, _) =>
            {
                var d = world - feet;
                if (!(Mathf.Abs(d.x) < 16 && Mathf.Abs(d.z) < 16)) return;
                if (d.y > 0.3f && d.y < height && d.x * d.x + d.z * d.z < radius * radius * 0.64f)
                    blockers.Add(Vector3Int.RoundToInt(d / 0.08f));
                if (!(Mathf.Abs(d.y) <= 0.45f)) return;
                if (Mathf.Abs(d.y) <= 0.24f && d.x * d.x + d.z * d.z < radius * radius)
                    support.Add(world.y);
                var key = Vector2Int.RoundToInt(new Vector2(d.x, d.z) / Cell);
                if (!samples.TryGetValue(key, out var bin)) samples.Add(key, bin = new List<float>());
                bin.Add(world.y);
            });
            if (blockers.Count >= 6)
                throw new InvalidOperationException("The start appears obstructed. Move the walker to clear space.");
            // Center the sampling band on the scan, independent of the walker's initial height.
            if (support.Count < 12) throw new InvalidOperationException("No clear floor under the walker. Place its feet within 20 cm of the floor.");
            support.Sort();
            float seed = Mathf.Round(support[support.Count / 2] * 100) * 0.01f;
            // Use one vote per patch so a textured rug cannot outweigh a smooth floor.
            var patches = new Dictionary<Vector2Int, float>();
            foreach (var pair in samples)
            {
                var values = pair.Value;
                values.RemoveAll(v => Mathf.Abs(v - seed) > 0.2f);
                if (values.Count < 3) continue;
                values.Sort();
                patches.Add(pair.Key, values[values.Count / 2]);
            }
            return Fit(patches, feet, out size);
        }

        static Pose Fit(Dictionary<Vector2Int, float> patches, Vector3 feet, out Vector2 size)
        {
            var local = patches.Where(p => p.Key.sqrMagnitude <= 8).Select(p => p.Value).OrderBy(v => v).ToArray();
            if (local.Length < 9) throw new InvalidOperationException("Too little floor near the walker. Place its feet within 20 cm of the floor.");
            float start = local[local.Length / 2];
            if (Mathf.Abs(start - feet.y) > 0.2f || local.Count(v => Mathf.Abs(v - start) < 0.04f) * 3 < local.Length * 2)
                throw new InvalidOperationException("No consistent floor at the start. Check the scan scale and alignment.");

            // Traverse only connected floor patches, allowing a single missing sample.
            var connected = new List<Vector3>();
            void Add(Vector2Int key, float from)
            {
                if (!patches.TryGetValue(key, out float h) || Mathf.Abs(h - from) > 0.045f ||
                    Mathf.Abs(h - start) > 0.04f + 0.025f * Cell * key.magnitude) return;
                patches.Remove(key);
                connected.Add(new Vector3(key.x * Cell, h, key.y * Cell));
            }
            for (int x = -1; x <= 1; ++x)
                for (int z = -1; z <= 1; ++z) Add(new Vector2Int(x, z), start);
            for (int i = 0; i < connected.Count; ++i)
            {
                var p = connected[i];
                var cell = Vector2Int.RoundToInt(new Vector2(p.x, p.z) / Cell);
                for (int x = -2; x <= 2; ++x)
                    for (int z = -2; z <= 2; ++z)
                        if (Mathf.Abs(x) + Mathf.Abs(z) <= 2) Add(cell + new Vector2Int(x, z), p.y);
            }
            if (connected.Count < 32) throw new InvalidOperationException("The connected floor is too small. Use a manual collider.");

            // Least squares for y = ax + bz + c, anchored to the local surface at the feet.
            Vector3 mean = Vector3.zero;
            foreach (var p in connected) mean += p;
            mean /= connected.Count;
            float xx = 0, zz = 0, xz = 0, xy = 0, zy = 0;
            foreach (var p in connected)
            {
                var d = p - mean;
                xx += d.x * d.x;
                zz += d.z * d.z;
                xz += d.x * d.z;
                xy += d.x * d.y;
                zy += d.z * d.y;
            }
            float det = xx * zz - xz * xz;
            if (det <= 0.0001f) throw new InvalidOperationException("The scan does not support a plane.");
            float a = (xy * zz - zy * xz) / det, b = (zy * xx - xy * xz) / det;
            if (a * a + b * b > 0.05f * 0.05f ||
                connected.Count(p => Mathf.Abs(p.y - a * p.x - b * p.z - start) < 0.06f) < connected.Count * 0.8f)
                throw new InvalidOperationException("Floor heights vary too much. Use a manual surface.");

            var rotation = Quaternion.FromToRotation(Vector3.up, new Vector3(-a, 1, -b));
            var inverse = Quaternion.Inverse(rotation);
            var localBounds = new Bounds(Vector3.zero, Vector3.zero);
            foreach (var p in connected)
                localBounds.Encapsulate(inverse * (p - start * Vector3.up));
            size = new Vector2(localBounds.size.x, localBounds.size.z) + Vector2.one * 0.8f;
            var offset = localBounds.center;
            offset.y = 0;
            feet.y = start;
            return new Pose(feet + rotation * offset, rotation);
        }

        public static void CheckFit()
        {
            var patches = new Dictionary<Vector2Int, float>();
            for (int x = -8; x <= 8; ++x)
                for (int z = -6; z <= 6; ++z)
                    if (x != 3) patches[new Vector2Int(x, z)] = 0.08f + 0.004f * x;
            patches[new Vector2Int(60, 0)] = 0.08f;
            var pose = Fit(patches, Vector3.zero, out var size);
            var plane = new Plane(pose.rotation * Vector3.up, pose.position);
            if (Mathf.Abs(plane.GetDistanceToPoint(new Vector3(1, 0.1f, 0))) > 0.001f ||
                Mathf.Abs(size.x - 4) > 0.002f || Mathf.Abs(size.y - 3.2f) > 0.002f)
                throw new InvalidOperationException("Floor tilt, missing strip or disconnected island check failed.");
            try { Fit(patches, Vector3.zero, out _); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Missing floor was accepted.");
        }
    }
}