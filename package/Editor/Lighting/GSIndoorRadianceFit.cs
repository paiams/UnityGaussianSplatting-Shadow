// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    internal static partial class GSIndoorLightInference
    {
        struct ReceiverBin
        {
            public Moments Positions;
            public double LogLuminance;
        }

        readonly struct Receiver
        {
            public readonly Vector3 Position;
            public readonly float LogLuminance;
            public readonly int Group, Axis;

            public Receiver(Vector3 position, float logLuminance, int group, int axis)
            {
                Position = position;
                LogLuminance = logLuminance;
                Group = group;
                Axis = axis;
            }
        }

        static List<Receiver> CollectReceivers(GSLuminanceGrid grid, List<Candidate> candidates, out int groups, out int sampleCount)
        {
            const int maxReceivers = 30000;
            var voxels = grid.RadianceVoxels;
            var excluded = new HashSet<Vector3Int>();
            int radius = Mathf.CeilToInt(0.2f / grid.VoxelSize);
            foreach (var candidate in candidates)
            {
                excluded.UnionWith(candidate.Core);
                Vector3 origin = candidate.Report.position;
                if (!grid.TryKey(origin, out var cell))
                    continue;
                for (int z = -radius; z <= radius; ++z)
                for (int y = -radius; y <= radius; ++y)
                for (int x = -radius; x <= radius; ++x)
                {
                    var key = cell + new Vector3Int(x, y, z);
                    if (!excluded.Contains(key) && voxels.TryGetValue(key, out var neighbor) &&
                        (grid.Position(neighbor) - origin).sqrMagnitude <= 0.2f * 0.2f)
                        excluded.Add(key);
                }
            }
            int count = 0;
            foreach (var pair in voxels)
                if (pair.Value.Luminance < 0.98f && !excluded.Contains(pair.Key))
                    ++count;

            sampleCount = Mathf.Min(count, maxReceivers);
            int width = Mathf.Max(2, Mathf.RoundToInt(0.5f / grid.VoxelSize));
            var bins = new Dictionary<(Vector3Int cell, int material), ReceiverBin>();
            int index = 0, sampled = 0;
            foreach (var pair in voxels)
            {
                float luminance = pair.Value.Luminance;
                if (luminance >= 0.98f || excluded.Contains(pair.Key))
                    continue;
                if (index++ != (int)((2L * sampled + 1) * count / (2L * sampleCount)))
                    continue;
                Vector3 color = Vector3.Max(Vector3.zero, pair.Value.ColorSum);
                float peak = Mathf.Max(color.x, Mathf.Max(color.y, color.z));
                // Chroma survives multiplicative shading. Keep strongly dyed surfaces in separate bins.
                var rgb = peak > 0f && pair.Value.Chroma >= 0.18f * pair.Value.Weight
                    ? Vector3Int.RoundToInt(3f * color / peak) : Vector3Int.one * 3;
                int material = rgb.x + 4 * rgb.y + 16 * rgb.z;
                Vector3Int coarse = Vector3Int.FloorToInt((Vector3)pair.Key / width);
                var key = (coarse, material);
                bins.TryGetValue(key, out var bin);
                bin.Positions.Add(grid.Position(pair.Value) - grid.Domain.center, 1.0);
                bin.LogLuminance += Math.Log(Math.Max(0.015f, luminance));
                bins[key] = bin;
                if (++sampled == sampleCount)
                    break;
            }

            // Average log luminance over half-metre patches to suppress fine albedo texture.
            // Give each local surface and chroma an independent log-albedo intercept.
            var groupIds = new Dictionary<(int axis, Vector3Int region, int material), int>();
            var receivers = new List<Receiver>(bins.Count);
            foreach (var pair in bins)
            {
                var bin = pair.Value;
                if (bin.Positions.Weight < 2)
                    continue;
                var spread = bin.Positions.Covariance();
                int axis = spread.Xx < spread.Yy ? (spread.Xx < spread.Zz ? 0 : 2) : (spread.Yy < spread.Zz ? 1 : 2);
                double min = Math.Min(spread.Xx, Math.Min(spread.Yy, spread.Zz));
                double max = Math.Max(spread.Xx, Math.Max(spread.Yy, spread.Zz));
                bool planar = min < 0.25 * max;
                int normalAxis = planar ? axis : 3;
                var region = Vector3Int.FloorToInt(((Vector3)pair.Key.cell + 3f * Vector3.one) / 6f);
                if (planar)
                    region[axis] = pair.Key.cell[axis];
                var key = (normalAxis, region, pair.Key.material);
                if (!groupIds.TryGetValue(key, out int group))
                    groupIds.Add(key, group = groupIds.Count);
                receivers.Add(new Receiver(grid.Domain.center + bin.Positions.Mean,
                    (float)(bin.LogLuminance / bin.Positions.Weight), group, normalAxis));
            }
            groups = groupIds.Count;
            return receivers;
        }

        static void Fit(GSLuminanceGrid grid, List<Candidate> candidates, List<Receiver> receivers, int groups,
            int pointBudget, int spotBudget, GSExtractionSettings settings, GSInferenceResult result)
        {
            const double minRelativeGain = 0.08;
            int count = candidates.Count;
            if (count == 0)
                return;
            foreach (var candidate in candidates)
                candidate.Report.rejectReason = "notSelected";
            int budget = pointBudget + spotBudget;
            if (budget == 0 || receivers.Count < 2)
            {
                foreach (var candidate in candidates)
                    candidate.Report.rejectReason = budget == 0 ? "lightBudget" : "insufficientReceivers";
                return;
            }

            var groupCounts = new int[groups];
            var groupSums = new double[groups];
            double meanLog = 0;
            foreach (var receiver in receivers)
            {
                ++groupCounts[receiver.Group];
                groupSums[receiver.Group] += receiver.LogLuminance;
                meanLog += receiver.LogLuminance;
            }
            float intensityScale = (float)Math.Exp(meanLog / receivers.Count);
            var signal = new float[receivers.Count];
            double totalVariance = 0.0;
            for (int j = 0; j < receivers.Count; ++j)
            {
                var receiver = receivers[j];
                double centered = receiver.LogLuminance - groupSums[receiver.Group] / groupCounts[receiver.Group];
                signal[j] = (float)centered;
                totalVariance += centered * centered;
            }
            if (totalVariance <= 1e-12)
            {
                foreach (var candidate in candidates)
                    candidate.Report.rejectReason = "constantReceivers";
                return;
            }

            // Project the transport columns off the same albedo intercepts as the signal before OMP.
            var visibility = new GSLuminanceGrid.Visibility(grid);
            var columns = new float[count][];
            var norms = new double[count];
            var cross = new double[count];
            var blocked = new bool[count];
            for (int k = 0; k < count; ++k)
            {
                var report = candidates[k].Report;
                float epsilon = Mathf.Max(0.25f, report.e1 * 0.5f);
                float epsilonSquared = epsilon * epsilon;
                // Keep the glowing housing and the receiver's own splats out of the occlusion test.
                float sourceClearance = Mathf.Max(0.30f, 0.5f * report.e1 + grid.VoxelSize);
                var column = columns[k] = new float[receivers.Count];
                Array.Clear(groupSums, 0, groups);
                for (int j = 0; j < column.Length; ++j)
                {
                    var receiver = receivers[j];
                    Vector3 delta = receiver.Position - report.position;
                    float squaredDistance = delta.sqrMagnitude;
                    if (squaredDistance >= 16f)
                        continue;
                    ++report.receiversInRange;
                    if (visibility.Blocked(report.position, receiver.Position, sourceClearance, grid.VoxelSize * 1.5f))
                        continue;
                    ++report.visibleReceivers;
                    float cosine = receiver.Axis < 3 && squaredDistance > 0f
                        ? Mathf.Abs(delta[receiver.Axis]) / Mathf.Sqrt(squaredDistance) : 0.5f;
                    float transport = Mathf.Clamp01((16f - squaredDistance) / 4f) * cosine / (squaredDistance + epsilonSquared);
                    // An additive light produces diminishing contrast in log luminance near its core.
                    float feature = Mathf.Log(1f + transport);
                    column[j] = feature;
                    groupSums[receiver.Group] += feature;
                }
                double normSquared = 0;
                for (int j = 0; j < column.Length; ++j)
                {
                    int group = receivers[j].Group;
                    double centered = column[j] - groupSums[group] / groupCounts[group];
                    column[j] = (float)centered;
                    normSquared += centered * centered;
                }
                if (normSquared <= 1e-12)
                {
                    blocked[k] = true;
                    report.rejectReason = report.receiversInRange == 0 ? "noReceiversInRange" :
                        report.visibleReceivers == 0 ? "occluded" : "constantFeature";
                    continue;
                }
                double norm = norms[k] = Math.Sqrt(normSquared);
                for (int j = 0; j < column.Length; ++j)
                {
                    column[j] = (float)(column[j] / norm);
                    cross[k] += column[j] * signal[j];
                }
                report.correlation = (float)(cross[k] / Math.Sqrt(totalVariance));
            }

            var selected = new List<int>(budget);
            var selectedRows = new double[budget][];
            var gram = new double[budget, budget];
            var rhs = new double[budget];
            var coefficients = Array.Empty<double>();
            double explained = 0, firstGain = 0;
            while (selected.Count < budget)
            {
                int slot = selected.Count;
                int winner = -1;
                double best = 0;
                for (int k = 0; k < count; ++k)
                {
                    if (blocked[k])
                        continue;
                    double correlation = cross[k];
                    for (int s = 0; s < slot; ++s)
                        correlation -= selectedRows[s][k] * coefficients[s];
                    var candidate = candidates[k].Report;
                    candidate.residualCorrelation = (float)(correlation / Math.Sqrt(Math.Max(totalVariance - explained, 1e-12)));
                    // Weight the positive correlation by the squared fixture prior before converting to R².
                    double weightedCorrelation = Math.Max(0, correlation) * candidate.fixturePrior * candidate.fixturePrior;
                    double score = weightedCorrelation * weightedCorrelation / totalVariance;
                    candidate.selectionScore = (float)score;
                    if (score > best)
                    {
                        best = score;
                        winner = k;
                    }
                }
                if (winner < 0)
                    break;

                var report = candidates[winner].Report;
                rhs[slot] = cross[winner];
                gram[slot, slot] = Dot(columns[winner], columns[winner]);
                for (int s = 0; s < slot; ++s)
                    gram[slot, s] = gram[s, slot] = selectedRows[s][winner];

                if (!SolveNnls(gram, rhs, slot + 1, out var trial))
                {
                    report.rejectReason = "degenerateFit";
                    blocked[winner] = true;
                    continue;
                }

                double trialExplained = 0;
                for (int s = 0; s < trial.Length; ++s)
                    trialExplained += trial[s] * rhs[s];
                double gain = (trialExplained - explained) / totalVariance;
                report.rSquaredGain = (float)gain;
                if (gain <= 1e-8 || gain < minRelativeGain * firstGain)
                {
                    report.rejectReason = "insufficientRSquaredGain";
                    blocked[winner] = true;
                    continue;
                }

                if (slot == 0)
                    firstGain = gain;
                report.rejectReason = null;
                report.ompRank = slot + 1;
                explained = trialExplained;
                coefficients = trial;
                selected.Add(winner);
                blocked[winner] = true;
                var row = selectedRows[slot] = new double[count];
                for (int k = 0; k < count; ++k)
                {
                    if (blocked[k])
                        continue;
                    if ((candidates[k].Report.position - report.position).sqrMagnitude < 0.5f * 0.5f)
                    {
                        blocked[k] = true;
                        candidates[k].Report.rejectReason = "nearSelected";
                    }
                    else
                        row[k] = Dot(columns[k], columns[winner]);
                }
            }

            double positiveShares = 0;
            for (int s = 0; s < selected.Count; ++s)
                positiveShares += Math.Max(0, coefficients[s] * rhs[s]);
            for (int s = 0; s < selected.Count; ++s)
            {
                int k = selected[s];
                var candidate = candidates[k];
                var report = candidate.Report;
                // Convert fractional log-shading amplitude back to an approximate linear intensity.
                report.b = (float)(coefficients[s] / norms[k]) * intensityScale;
                if (report.b <= 0f)
                {
                    report.rejectReason = "zeroCoefficient";
                    continue;
                }

                bool spot = candidate.Ceiling ? spotBudget > 0 : pointBudget == 0;
                if (spot) --spotBudget;
                else --pointBudget;
                LightType type = spot ? LightType.Spot : LightType.Point;
                float intensity = Mathf.Clamp(report.b / 0.35f, 0.05f, 8f);
                float maximumRange = Mathf.Max(1.5f, 0.75f * grid.Domain.size.magnitude);
                float range = Mathf.Clamp(Mathf.Sqrt(intensity / 0.004f), 1.5f, maximumRange);
                Color tint = new(candidate.Color.x, candidate.Color.y, candidate.Color.z);
                float peak = tint.maxColorComponent;
                if (peak > 0f)
                    tint = new Color(tint.r / peak, tint.g / peak, tint.b / peak);
                result.Lights.Add(new GSExtractedLight
                {
                    Type = type, Position = report.position, Direction = Vector3.down,
                    LinearColor = tint, RelativeIntensity = intensity, Range = range, SpotAngle = spot ? 110f : 0f,
                    Confidence = positiveShares > 0 ? (float)(Math.Max(0, coefficients[s] * rhs[s]) / positiveShares) : 0f,
                    ClippedSource = candidate.Clipped, Accepted = true, Label = spot ? "Ceiling spot" : "Point light",
                    Role = settings.lightRole, BakeMode = settings.bakeMode, ShadowStrength = settings.shadowStrength
                });
                report.finalType = type.ToString();
                // GSLightRig applies the multiplier before converting the value for the active pipeline.
                float multiplier = float.IsFinite(settings.intensityMultiplier) ? Mathf.Max(0f, settings.intensityMultiplier) : 0f;
                report.intensity = intensity * multiplier;
            }
        }

        static double Dot(float[] a, float[] b)
        {
            double dot = 0;
            for (int i = 0; i < a.Length; ++i)
                dot += (double)a[i] * b[i];
            return dot;
        }

        // Lawson–Hanson active set on the centered, normalized normal equations.
        static bool SolveNnls(double[,] gram, double[] rhs, int n, out double[] x)
        {
            const double tolerance = 1e-10;
            x = new double[n];
            var passive = new bool[n];
            var indices = new int[n];
            var factor = new double[n, n];
            var z = new double[n];
            for (int iteration = 0; iteration < n * n + n; ++iteration)
            {
                int enter = -1;
                double best = tolerance;
                for (int i = 0; i < n; ++i)
                {
                    if (passive[i])
                        continue;
                    double gradient = rhs[i];
                    for (int j = 0; j < n; ++j)
                        gradient -= gram[i, j] * x[j];
                    if (gradient > best)
                    {
                        best = gradient;
                        enter = i;
                    }
                }
                if (enter < 0)
                    return true;
                passive[enter] = true;

                while (true)
                {
                    int size = 0;
                    for (int i = 0; i < n; ++i)
                        if (passive[i])
                            indices[size++] = i;
                    if (!SolvePassive(gram, rhs, indices, size, factor, z))
                        return false;

                    double step = 1;
                    for (int i = 0; i < size; ++i)
                    {
                        int k = indices[i];
                        if (z[i] <= 0)
                            step = Math.Min(step, x[k] > 0 ? x[k] / (x[k] - z[i]) : 0);
                    }
                    for (int i = 0; i < size; ++i)
                    {
                        int k = indices[i];
                        x[k] += step * (z[i] - x[k]);
                        if (step < 1 && x[k] <= tolerance)
                        {
                            passive[k] = false;
                            x[k] = 0;
                        }
                    }
                    if (step >= 1)
                        break;
                }
            }
            return false;
        }

        static bool SolvePassive(double[,] gram, double[] rhs, int[] indices, int size, double[,] factor, double[] z)
        {
            for (int i = 0; i < size; ++i)
            {
                for (int j = 0; j <= i; ++j)
                {
                    double value = gram[indices[i], indices[j]];
                    for (int k = 0; k < j; ++k)
                        value -= factor[i, k] * factor[j, k];
                    if (i == j && value <= 1e-12)
                        return false;
                    factor[i, j] = i == j ? Math.Sqrt(value) : value / factor[j, j];
                }

                double sum = rhs[indices[i]];
                for (int j = 0; j < i; ++j)
                    sum -= factor[i, j] * z[j];
                z[i] = sum / factor[i, i];
            }
            for (int i = size - 1; i >= 0; --i)
            {
                for (int j = i + 1; j < size; ++j)
                    z[i] -= factor[j, i] * z[j];
                z[i] /= factor[i, i];
            }
            return true;
        }
    }
}
