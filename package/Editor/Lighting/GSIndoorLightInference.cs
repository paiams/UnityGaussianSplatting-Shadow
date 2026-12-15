// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEngine;
using Voxel = GaussianSplatting.Editor.GSLuminanceGrid.RadianceVoxel;

namespace GaussianSplatting.Editor
{
    internal static partial class GSIndoorLightInference
    {
        [Serializable]
        internal sealed class Diagnostics
        {
            public string status;
            public Bounds domain;
            public float h, luminanceThreshold;
            public int seedCount, receiverVoxelCount, receiverCount;
            public bool gridCapped;
            public List<CandidateDiagnostics> candidates = new();
        }

        [Serializable]
        internal sealed class CandidateDiagnostics
        {
            public Vector3 position;
            public float luminance, dog, e1, e2, e3, linearity, planarity, chroma, dcDominance;
            public float contextPlanarity, contextThickness, contextOffset;
            public string rejectReason;
            public int ompRank, receiversInRange, visibleReceivers;
            public float b, correlation, residualCorrelation, rSquaredGain, fixturePrior, selectionScore;
            public string finalType;
            public float intensity;
        }

        sealed class Candidate
        {
            public CandidateDiagnostics Report;
            public HashSet<Vector3Int> Core;
            public Vector3 Color;
            public bool Ceiling, Clipped;
        }

        readonly struct Seed
        {
            public readonly Vector3Int Key;
            public readonly float Contrast, Score;

            public Seed(Vector3Int key, float contrast, float luminance)
            {
                Key = key;
                Contrast = contrast;
                Score = contrast * luminance;
            }
        }

        internal static void Infer(GSLuminanceGrid grid, int pointBudget, int spotBudget, GSExtractionSettings settings,
            GSInferenceResult result)
        {
            float threshold = grid.BrightnessThreshold();
            var report = new Diagnostics
            {
                status = "indoor",
                domain = grid.Domain, h = grid.VoxelSize, luminanceThreshold = threshold,
                gridCapped = grid.RadianceCapped
            };
            result.IndoorDiagnostics = report;
            if (grid.RadianceCapped)
                result.Warnings.Add("The indoor radiance grid reached its voxel limit. Some geometry was omitted.");

            var seeds = FindSeeds(grid, threshold, out report.seedCount);
            var candidates = MeasureCores(grid, seeds, threshold);
            foreach (var candidate in candidates)
                report.candidates.Add(candidate.Report);
            candidates.RemoveAll(candidate => candidate.Report.rejectReason != null);

            var receivers = CollectReceivers(grid, candidates, out int groups, out report.receiverVoxelCount);
            report.receiverCount = receivers.Count;
            Fit(grid, candidates, receivers, groups, pointBudget, spotBudget, settings, result);
        }

        static List<Seed> FindSeeds(GSLuminanceGrid grid, float threshold, out int seedCount)
        {
            var voxels = grid.RadianceVoxels;
            var contrast = new Dictionary<Vector3Int, float>();
            Vector3Int low = new(int.MaxValue, int.MaxValue, int.MaxValue);
            Vector3Int high = new(int.MinValue, int.MinValue, int.MinValue);
            foreach (var key in voxels.Keys)
            {
                low = Vector3Int.Min(low, key);
                high = Vector3Int.Max(high, key);
            }

            // Padding lets the common, bounded-room path sum neighborhoods with contiguous array reads.
            low -= Vector3Int.one * 3;
            var size = high - low + Vector3Int.one * 4;
            long volume = (long)size.x * size.y * size.z;
            Vector2[] dense = volume > 0 && volume <= 2000000 ? new Vector2[(int)volume] : null;
            int Index(Vector3Int key) => ((key.z - low.z) * size.y + key.y - low.y) * size.x + key.x - low.x;
            if (dense != null)
                foreach (var pair in voxels)
                    dense[Index(pair.Key)] = new Vector2(pair.Value.Light, pair.Value.Weight);
            var innerOffsets = new List<int>(27);
            var outerOffsets = new List<int>(316);
            if (dense != null)
                for (int z = -3; z <= 3; ++z)
                for (int y = -3; y <= 3; ++y)
                for (int x = -3; x <= 3; ++x)
                    (Math.Abs(x) <= 1 && Math.Abs(y) <= 1 && Math.Abs(z) <= 1 ? innerOffsets : outerOffsets)
                        .Add((z * size.y + y) * size.x + x);

            foreach (var pair in voxels)
            {
                if (pair.Value.Luminance < threshold)
                    continue;
                Vector2 inner = default, outer = default;
                if (dense != null)
                {
                    int center = Index(pair.Key);
                    foreach (int offset in innerOffsets)
                        inner += dense[center + offset];
                    foreach (int offset in outerOffsets)
                        outer += dense[center + offset];
                }
                else
                {
                    for (int z = -3; z <= 3; ++z)
                    for (int y = -3; y <= 3; ++y)
                    for (int x = -3; x <= 3; ++x)
                    {
                        if (!voxels.TryGetValue(pair.Key + new Vector3Int(x, y, z), out var voxel))
                            continue;
                        var sums = new Vector2(voxel.Light, voxel.Weight);
                        if (Math.Abs(x) <= 1 && Math.Abs(y) <= 1 && Math.Abs(z) <= 1)
                            inner += sums;
                        else
                            outer += sums;
                    }
                }
                if (outer.y <= 0f)
                    continue;
                float dog = inner.x / inner.y - outer.x / outer.y;
                if (dog >= 0.04f)
                    contrast.Add(pair.Key, dog);
            }

            var seeds = new List<Seed>();
            foreach (var pair in contrast)
            {
                bool maximum = true;
                for (int z = -2; z <= 2 && maximum; ++z)
                for (int y = -2; y <= 2 && maximum; ++y)
                for (int x = -2; x <= 2 && maximum; ++x)
                {
                    var neighbor = pair.Key + new Vector3Int(x, y, z);
                    if (contrast.TryGetValue(neighbor, out float dog) &&
                        (dog > pair.Value || (dog == pair.Value && CompareKeys(neighbor, pair.Key) < 0)))
                        maximum = false;
                }
                if (maximum)
                    seeds.Add(new Seed(pair.Key, pair.Value, voxels[pair.Key].Luminance));
            }
            seedCount = seeds.Count;
            seeds.Sort((a, b) => a.Score != b.Score ? b.Score.CompareTo(a.Score) : CompareKeys(a.Key, b.Key));
            if (seeds.Count > 128)
                seeds.RemoveRange(128, seeds.Count - 128);
            return seeds;
        }

        static int CompareKeys(Vector3Int a, Vector3Int b)
        {
            int z = a.z.CompareTo(b.z);
            if (z != 0) return z;
            int y = a.y.CompareTo(b.y);
            return y != 0 ? y : a.x.CompareTo(b.x);
        }

        static List<Candidate> MeasureCores(GSLuminanceGrid grid, List<Seed> seeds, float threshold)
        {
            var voxels = grid.RadianceVoxels;
            var cores = new List<Vector3Int>[seeds.Count];
            var owner = new Dictionary<Vector3Int, int>();
            var parents = new int[seeds.Count];
            int Root(int i)
            {
                while (parents[i] != i)
                {
                    parents[i] = parents[parents[i]];
                    i = parents[i];
                }
                return i;
            }

            for (int i = 0; i < seeds.Count; ++i)
            {
                parents[i] = i;
                var seed = seeds[i];
                var startVoxel = voxels[seed.Key];
                Vector3 center = grid.Position(startVoxel);
                float minimum = Mathf.Max(threshold, 0.8f * startVoxel.Luminance);
                var cells = cores[i] = new List<Vector3Int> { seed.Key };
                var seen = new HashSet<Vector3Int> { seed.Key };
                for (int j = 0; j < cells.Count; ++j)
                {
                    var key = cells[j];
                    if (owner.TryGetValue(key, out int previous))
                    {
                        int a = Root(i), b = Root(previous);
                        parents[Math.Max(a, b)] = Math.Min(a, b);
                    }
                    else
                        owner.Add(key, i);
                    for (int z = -1; z <= 1; ++z)
                    for (int y = -1; y <= 1; ++y)
                    for (int x = -1; x <= 1; ++x)
                    {
                        var neighbor = key + new Vector3Int(x, y, z);
                        if (voxels.TryGetValue(neighbor, out var next) && next.Luminance >= minimum &&
                            (grid.Position(next) - center).sqrMagnitude <= 0.75f * 0.75f && seen.Add(neighbor))
                            cells.Add(neighbor);
                    }
                }
            }

            var merged = new HashSet<Vector3Int>[seeds.Count];
            for (int i = 0; i < seeds.Count; ++i)
                (merged[Root(i)] ??= new HashSet<Vector3Int>()).UnionWith(cores[i]);

            var candidates = new List<Candidate>();
            for (int i = 0; i < seeds.Count; ++i)
            {
                var core = merged[i];
                if (core == null)
                    continue;
                Vector3 origin = grid.Position(voxels[seeds[i].Key]);
                Moments moments = default;
                float weight = 0f, chroma = 0f, dc = 0f, minChannel = 0f;
                Vector3 color = default;
                foreach (var key in core)
                {
                    Voxel voxel = voxels[key];
                    moments.Add(grid.Position(voxel) - origin, voxel.Light);
                    weight += voxel.Weight;
                    chroma += voxel.Chroma;
                    dc += voxel.LightDc;
                    minChannel += voxel.MinChannel;
                    color += voxel.ColorSum;
                }

                var covariance = moments.Covariance();
                Vector3 eigenvalues = covariance.Diagonalize(out _);
                var report = new CandidateDiagnostics
                {
                    position = origin + moments.Mean,
                    luminance = (float)(moments.Weight / weight), dog = seeds[i].Contrast,
                    e1 = 2f * Mathf.Sqrt(eigenvalues.x), e2 = 2f * Mathf.Sqrt(eigenvalues.y), e3 = 2f * Mathf.Sqrt(eigenvalues.z),
                    linearity = eigenvalues.x > 0f ? (eigenvalues.x - eigenvalues.y) / eigenvalues.x : 0f,
                    planarity = Planarity(eigenvalues),
                    chroma = chroma / weight, dcDominance = (float)(dc / moments.Weight)
                };
                var candidate = new Candidate
                {
                    Report = report, Core = core, Color = color,
                    Clipped = minChannel / weight >= 0.98f
                };
                candidates.Add(candidate);

                bool flatPatch = MeasureContext(grid, candidate, covariance);
                if (report.dcDominance < 0.45f)
                    report.rejectReason = "viewDependent";
                else if (report.e1 > 1.2f)
                    report.rejectReason = "oversize";
                else if (flatPatch)
                    report.rejectReason = "surfacePatch";
                else if (report.chroma < 0.3f && report.e1 > 0.45f && (report.planarity > 0.75f || report.linearity > 0.8f))
                    report.rejectReason = "planarOrLinear";
                // Prefer compact, high-contrast DC emitters. A small flat bulb core can still be valid.
                report.fixturePrior = Mathf.Clamp01(report.luminance) * Mathf.Clamp01(report.dog / 0.55f) *
                    report.dcDominance * (1f - Mathf.Clamp01(report.e1 / 1.2f)) * (1f - 0.25f * report.planarity);
            }
            return candidates;
        }

        static float Planarity(Vector3 eigenvalues) =>
            eigenvalues.x > 0f ? (eigenvalues.y - eigenvalues.z) / eigenvalues.x : 0f;

        static bool MeasureContext(GSLuminanceGrid grid, Candidate candidate, Covariance coreCovariance)
        {
            var report = candidate.Report;
            if (!grid.TryKey(report.position, out var center))
                return false;
            int radius = Mathf.CeilToInt(0.5f / grid.VoxelSize);
            Moments moments = default;
            float supportTolerance = Mathf.Max(0.055f, 0.65f * grid.VoxelSize);
            int quadrants = 0, supportSamples = 0;
            for (int z = -radius; z <= radius; ++z)
            for (int y = -radius; y <= radius; ++y)
            for (int x = -radius; x <= radius; ++x)
            {
                var key = center + new Vector3Int(x, y, z);
                if (candidate.Core.Contains(key) || !grid.RadianceVoxels.TryGetValue(key, out var voxel))
                    continue;
                Vector3 offset = grid.Position(voxel) - report.position;
                float distance = offset.sqrMagnitude;
                if (distance > 0.5f * 0.5f)
                    continue;
                moments.Add(offset, voxel.Weight);
                if (distance >= 0.20f * 0.20f && Mathf.Abs(offset.y) <= supportTolerance)
                {
                    quadrants |= 1 << ((offset.x >= 0f ? 1 : 0) + (offset.z >= 0f ? 2 : 0));
                    ++supportSamples;
                }
            }

            if (moments.Weight <= 0)
                return false;
            var eigenvalues = moments.Covariance().Diagonalize(out var normal);
            report.contextPlanarity = Planarity(eigenvalues);
            if (eigenvalues.y <= 0f)
                return false;
            report.contextThickness = 2f * Mathf.Sqrt(Mathf.Max(0f, (float)coreCovariance.Along(normal)));
            float offsetAlongNormal = Vector3.Dot(moments.Mean, normal);
            report.contextOffset = Mathf.Abs(offsetAlongNormal);
            candidate.Ceiling = report.contextPlanarity > 0.7f && Mathf.Abs(normal.y) > 0.85f &&
                offsetAlongNormal / normal.y > 0f && report.contextOffset <= 0.3f;
            // A broad horizontal slab can support the source even when nearby clutter spoils the plane fit.
            return (supportSamples >= 8 && quadrants == 15) ||
                   (report.contextPlanarity > 0.7f && report.contextThickness < grid.VoxelSize && report.contextOffset < supportTolerance);
        }

        struct Moments
        {
            public double Weight;
            double m_X, m_Y, m_Z;
            Covariance m_Second;
            public Vector3 Mean => new((float)(m_X / Weight), (float)(m_Y / Weight), (float)(m_Z / Weight));

            public void Add(Vector3 point, double weight)
            {
                double x = point.x, y = point.y, z = point.z;
                Weight += weight;
                m_X += weight * x;
                m_Y += weight * y;
                m_Z += weight * z;
                m_Second.Xx += weight * x * x;
                m_Second.Yy += weight * y * y;
                m_Second.Zz += weight * z * z;
                m_Second.Xy += weight * x * y;
                m_Second.Xz += weight * x * z;
                m_Second.Yz += weight * y * z;
            }

            public Covariance Covariance()
            {
                double x = m_X / Weight, y = m_Y / Weight, z = m_Z / Weight;
                return new Covariance
                {
                    Xx = m_Second.Xx / Weight - x * x, Yy = m_Second.Yy / Weight - y * y, Zz = m_Second.Zz / Weight - z * z,
                    Xy = m_Second.Xy / Weight - x * y, Xz = m_Second.Xz / Weight - x * z, Yz = m_Second.Yz / Weight - y * z
                };
            }
        }

        struct Covariance
        {
            public double Xx, Yy, Zz, Xy, Xz, Yz;

            public double Along(Vector3 n) => Xx * n.x * n.x + Yy * n.y * n.y + Zz * n.z * n.z +
                2.0 * (Xy * n.x * n.y + Xz * n.x * n.z + Yz * n.y * n.z);

            public Vector3 Diagonalize(out Vector3 normal)
            {
                var values = new[,] { { Xx, Xy, Xz }, { Xy, Yy, Yz }, { Xz, Yz, Zz } };
                var vectors = new[,] { { 1.0, 0.0, 0.0 }, { 0.0, 1.0, 0.0 }, { 0.0, 0.0, 1.0 } };
                for (int iteration = 0; iteration < 24; ++iteration)
                {
                    int p = 0, q = 1;
                    if (Math.Abs(values[0, 2]) > Math.Abs(values[p, q])) q = 2;
                    if (Math.Abs(values[1, 2]) > Math.Abs(values[p, q])) { p = 1; q = 2; }
                    double cross = values[p, q];
                    if (Math.Abs(cross) <= 1e-12)
                        break;
                    double angle = 0.5 * Math.Atan2(2.0 * cross, values[q, q] - values[p, p]);
                    double c = Math.Cos(angle), s = Math.Sin(angle);
                    values[p, p] -= Math.Tan(angle) * cross;
                    values[q, q] += Math.Tan(angle) * cross;
                    values[p, q] = values[q, p] = 0.0;
                    for (int k = 0; k < 3; ++k)
                    {
                        if (k != p && k != q)
                        {
                            double u = values[k, p], v = values[k, q];
                            values[k, p] = values[p, k] = c * u - s * v;
                            values[k, q] = values[q, k] = s * u + c * v;
                        }
                        double left = vectors[k, p], right = vectors[k, q];
                        vectors[k, p] = c * left - s * right;
                        vectors[k, q] = s * left + c * right;
                    }
                }

                var order = new[] { 0, 1, 2 };
                Array.Sort(order, (a, b) => values[b, b].CompareTo(values[a, a]));
                int last = order[2];
                normal = new Vector3((float)vectors[0, last], (float)vectors[1, last], (float)vectors[2, last]);
                return new Vector3((float)Math.Max(0, values[order[0], order[0]]),
                    (float)Math.Max(0, values[order[1], order[1]]), (float)Math.Max(0, values[last, last]));
            }
        }
    }
}
