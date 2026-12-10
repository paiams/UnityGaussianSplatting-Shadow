// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    internal static partial class GSIndoorLightInference
    {
        static List<(Vector3 position, float luminance)> CollectReceivers(GSLuminanceGrid grid, List<Candidate> candidates)
        {
            const int maxReceivers = 30000;
            var voxels = grid.RadianceVoxels;
            var excluded = new HashSet<Vector3Int>();
            int radius = Mathf.CeilToInt(0.2f / grid.VoxelSize);
            foreach (var candidate in candidates)
            foreach (var cell in candidate.Core)
            {
                Vector3 origin = grid.Position(voxels[cell]);
                excluded.Add(cell);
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
                if (pair.Value.Luminance < 0.92f && !excluded.Contains(pair.Key))
                    ++count;

            int sampleCount = Mathf.Min(count, maxReceivers);
            var receivers = new List<(Vector3, float)>(sampleCount);
            if (sampleCount == 0)
                return receivers;
            int index = 0;
            foreach (var pair in voxels)
            {
                float luminance = pair.Value.Luminance;
                if (luminance >= 0.92f || excluded.Contains(pair.Key))
                    continue;
                // Take the middle of each equal-width stratum of the insertion-ordered voxels.
                if (index++ == (int)((2L * receivers.Count + 1) * count / (2L * sampleCount)))
                    receivers.Add((grid.Position(pair.Value), luminance));
                if (receivers.Count == sampleCount)
                    break;
            }
            return receivers;
        }

        static void Fit(GSLuminanceGrid grid, List<Candidate> candidates, List<(Vector3 position, float luminance)> receivers,
            int pointBudget, int spotBudget, GSExtractionSettings settings, GSInferenceResult result)
        {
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

            double mean = 0.0;
            foreach (var receiver in receivers)
                mean += receiver.luminance;
            mean /= receivers.Count;
            double totalVariance = 0.0;
            foreach (var receiver in receivers)
            {
                double centered = receiver.luminance - mean;
                totalVariance += centered * centered;
            }
            if (totalVariance <= 1e-12)
            {
                foreach (var candidate in candidates)
                    candidate.Report.rejectReason = "constantReceivers";
                return;
            }

            // Centering eliminates the free intercept. Unit-norm columns give comparable OMP scores.
            var columns = new float[count][];
            var norms = new double[count];
            var cross = new double[count];
            var blocked = new bool[count];
            for (int k = 0; k < count; ++k)
            {
                var report = candidates[k].Report;
                float epsilon = Mathf.Max(0.1f, report.e1 * 0.5f);
                float epsilonSquared = epsilon * epsilon;
                var column = columns[k] = new float[receivers.Count];
                double sum = 0;
                for (int j = 0; j < column.Length; ++j)
                {
                    float squaredDistance = (receivers[j].position - report.position).sqrMagnitude;
                    float feature = squaredDistance <= 16f ? 1f / (squaredDistance + epsilonSquared) : 0f;
                    column[j] = feature;
                    sum += feature;
                }
                double columnMean = sum / column.Length;
                double normSquared = 0;
                for (int j = 0; j < column.Length; ++j)
                {
                    double centered = column[j] - columnMean;
                    column[j] = (float)centered;
                    normSquared += centered * centered;
                }
                if (normSquared <= 1e-12)
                {
                    blocked[k] = true;
                    report.rejectReason = "constantFeature";
                    continue;
                }
                double norm = norms[k] = Math.Sqrt(normSquared);
                for (int j = 0; j < column.Length; ++j)
                {
                    column[j] = (float)(column[j] / norm);
                    cross[k] += column[j] * (receivers[j].luminance - mean);
                }
            }

            var selected = new List<int>(budget);
            var selectedRows = new double[budget][];
            var gram = new double[budget, budget];
            var rhs = new double[budget];
            var coefficients = Array.Empty<double>();
            double explained = 0;
            for (int slot = 0; slot < budget; ++slot)
            {
                int winner = -1;
                double best = 0;
                for (int k = 0; k < count; ++k)
                {
                    if (blocked[k])
                        continue;
                    double correlation = cross[k];
                    for (int s = 0; s < slot; ++s)
                        correlation -= selectedRows[s][k] * coefficients[s];
                    if (correlation > best)
                    {
                        best = correlation;
                        winner = k;
                    }
                }
                if (winner < 0)
                    break;

                var report = candidates[winner].Report;
                report.correlation = (float)Math.Min(1.0, best / Math.Sqrt(Math.Max(totalVariance - explained, 1e-12)));
                rhs[slot] = cross[winner];
                gram[slot, slot] = Dot(columns[winner], columns[winner]);
                for (int s = 0; s < slot; ++s)
                    gram[slot, s] = gram[s, slot] = selectedRows[s][winner];

                if (!SolveNnls(gram, rhs, slot + 1, out var trial))
                {
                    report.rejectReason = "degenerateFit";
                    break;
                }

                double trialExplained = 0;
                for (int s = 0; s < trial.Length; ++s)
                    trialExplained += trial[s] * rhs[s];
                report.rSquaredGain = (float)((trialExplained - explained) / totalVariance);
                if (report.rSquaredGain < 0.003f)
                {
                    report.rejectReason = "insufficientRSquaredGain";
                    break;
                }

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
                report.b = (float)(coefficients[s] / norms[k]);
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
