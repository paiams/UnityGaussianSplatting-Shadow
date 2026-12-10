// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace GaussianSplatting.Editor
{
    public static class GSLightInference
    {
        const float MinCoverage = 0.05f;
        const float ParallelAngle = 2f;
        const int MaxPeaksPerProbe = 16;
        const float SphereArea = 4f * Mathf.PI;

        sealed class CubemapGrid
        {
            public readonly Vector3[] Directions;
            public readonly float[] Areas;

            public CubemapGrid(int resolution)
            {
                int faceSize = resolution * resolution;
                Directions = new Vector3[6 * faceSize];
                Areas = new float[faceSize];
                for (int i = 0; i < faceSize; ++i)
                {
                    int x = i % resolution, y = i / resolution;
                    Areas[i] = GSProbeCubemapData.GetTexelSolidAngle(x, y, resolution);
                    for (int f = 0; f < 6; ++f)
                        Directions[f * faceSize + i] = GSProbeCubemapData.GetFaceDirection((CubemapFace)f, x, y, resolution);
                }
            }
        }

        sealed class Probe
        {
            public GSProbeCubemapData Data;
            public CubemapGrid Grid;
            public List<Peak> Peaks = new();
            public float Mean, SkyContrast, Coverage, UpwardCoverage;
        }

        sealed class Peak
        {
            public Probe Probe;
            public Vector3 Bearing, Color;
            public float Angle, Energy, Brightness;
            public bool Clipped;
        }

        sealed class SplatCluster
        {
            public Vector3 Position, Color, Spread;
            public float Score, Brightness, Radius, DcDominance, ShellContrast, ShellPeak, LateralSpread, EmitterQuality;
            public int Count;
            public List<Peak> Sightings;
            public float Footprint => Spread.magnitude + Radius;
        }

        sealed class Source
        {
            public List<Peak> Peaks;
            public SplatCluster Cluster;
            public Vector3 Position, Bearing;
            public float Score, Confidence;
            public bool BeyondScene;
        }

        public static GSInferenceResult Infer(GSCaptureBundle capture, GSExtractionSettings settings)
        {
            var result = new GSInferenceResult();
            if (capture == null)
                return result;
            settings ??= new GSExtractionSettings();
            var grids = new Dictionary<int, CubemapGrid>();
            var probes = new List<Probe>();
            foreach (var data in capture.Probes ?? Array.Empty<GSProbeCubemapData>())
            {
                if (!ValidProbe(data))
                    continue;
                var probe = AnalyzeProbe(data, GetGrid(grids, data.Resolution));
                if (probe.Coverage > 0f)
                    probes.Add(probe);
            }

            Bounds playable = capture.PlayableBounds.size.sqrMagnitude > 0f ? capture.PlayableBounds : capture.SceneBounds;
            float scale = Mathf.Max(0.5f, playable.extents.magnitude);
            float minBaseline = Mathf.Max(0.04f, scale * 0.015f);
            float voxelSize = Mathf.Max(0.04f, scale * 0.035f);
            var clusters = ClusterSplats(capture.EmissiveSplats, playable.center, voxelSize, capture.LuminanceGrid, out var support);
            Bounds localBounds = capture.SceneBounds.size.sqrMagnitude > 0f ? capture.SceneBounds : playable;
            localBounds.Expand(Mathf.Max(0.25f, scale * 0.2f));

            float baseline = 0f, upward = 0f, outdoor = 0f, sceneLuminance = 0f;
            for (int i = 0; i < probes.Count; ++i)
            {
                Probe probe = probes[i];
                upward += probe.UpwardCoverage;
                sceneLuminance += probe.Mean;
                float opening = Mathf.InverseLerp(0.03f, 0.4f, probe.Coverage - probe.UpwardCoverage);
                float enclosure = Mathf.InverseLerp(0.75f, 1f, Mathf.Min(probe.Coverage, probe.UpwardCoverage));
                outdoor += 0.12f + 0.65f * probe.SkyContrast + 0.28f * opening - 0.17f * enclosure;
                for (int j = 0; j < i; ++j)
                    baseline = Mathf.Max(baseline, Vector3.Distance(probe.Data.WorldPosition, probes[j].Data.WorldPosition));
            }
            int probeCount = Mathf.Max(1, probes.Count);
            upward /= probeCount;
            sceneLuminance /= probeCount;
            outdoor /= probeCount;
            if (upward < 0.25f)
                result.Warnings.Add("Upward coverage is below 25%. Missing sky or ceiling data can make the lighting estimate incomplete.");
            var directional = FindDirectional(probes, clusters, localBounds, voxelSize, minBaseline);
            if (directional != null && directional.Peaks.Count >= 2)
                outdoor += (directional.BeyondScene ? 0.75f : 0.38f) * directional.Confidence;
            if (outdoor >= 0.5f && capture.RadianceGrid?.RadianceVoxels.Count > 0 && HasCeiling(capture.RadianceGrid, probes))
                outdoor *= 0.25f;
            result.OutdoorConfidence = Mathf.Clamp01(outdoor);
            result.IsOutdoor = result.OutdoorConfidence >= 0.5f;
            int pointBudget = Mathf.Clamp(settings.maxPointLights, 0, 16);
            int spotBudget = Mathf.Clamp(settings.maxSpotLights, 0, 16);
            if (!result.IsOutdoor && capture.RadianceGrid?.RadianceVoxels.Count > 0)
            {
                GSIndoorLightInference.Infer(capture.RadianceGrid, pointBudget, spotBudget, settings, result);
                result.AmbientSH = ProjectAmbientSH(capture.Probes, result.Lights, grids);
                return result;
            }
            if (baseline < minBaseline)
                result.Warnings.Add("The sampled probes are too close together for reliable triangulation.");
            if (result.IsOutdoor)
                clusters.RemoveAll(c => c.Footprint > 2.5f * voxelSize);

            var usedPeaks = new HashSet<Peak>();
            var usedClusters = new HashSet<SplatCluster>();
            float strongest = sceneLuminance;
            foreach (var probe in probes)
                foreach (var peak in probe.Peaks)
                    strongest = Mathf.Max(strongest, peak.Brightness);
            foreach (var cluster in clusters)
                strongest = Mathf.Max(strongest, cluster.Brightness);

            if (result.IsOutdoor && settings.allowDirectionalLight && directional != null)
            {
                result.Lights.Add(BuildLight(directional, LightType.Directional, scale, strongest, settings));
                usedPeaks.UnionWith(directional.Peaks);
            }

            foreach (var cluster in clusters)
            {
                cluster.Sightings = MatchPeaks(probes, cluster.Position, null, usedPeaks);
                cluster.EmitterQuality = result.IsOutdoor ? 1f : EmitterQuality(cluster, voxelSize, capture.LuminanceGrid, probes.Count);
            }
            var locals = FindLocalSources(probes, usedPeaks, clusters, localBounds, minBaseline, voxelSize,
                playable.center, result.IsOutdoor ? null : support);
            foreach (var cluster in clusters)
            {
                bool chromaticEmitter = !result.IsOutdoor && cluster.ShellContrast >= 1.45f &&
                    Mathf.Min(cluster.Color.x, Mathf.Min(cluster.Color.y, cluster.Color.z)) <= 0.35f &&
                    cluster.Brightness >= Mathf.Max(0.07f, sceneLuminance * 0.75f);
                if (cluster.Count < 3 || cluster.EmitterQuality <= 0f ||
                    (!chromaticEmitter && cluster.Brightness < Mathf.Max(0.25f, sceneLuminance * 1.6f)))
                    continue;
                var sightings = cluster.Sightings;
                locals.Add(new Source
                {
                    Peaks = sightings, Cluster = cluster, Position = cluster.Position,
                    Score = 1.6f + 0.8f * Mathf.Clamp01(cluster.Score / 3f) + 0.65f * sightings.Count,
                    Confidence = 0.68f + 0.16f * Mathf.Clamp01(cluster.Score / 3f) + 0.08f * Mathf.Min(2, sightings.Count)
                });
            }

            foreach (var source in locals)
            {
                if (source.Cluster == null)
                    continue;
                source.Score *= source.Cluster.EmitterQuality;
                source.Confidence *= source.Cluster.EmitterQuality;
            }
            locals.Sort((a, b) => b.Score.CompareTo(a.Score));
            var placedSources = new List<Source>();
            float minSourceSeparation = Mathf.Max(0.45f, 2f * voxelSize);
            foreach (var source in locals)
            {
                if (pointBudget == 0 && spotBudget == 0)
                    break;
                if (source.Cluster != null && usedClusters.Contains(source.Cluster))
                    continue;
                if ((result.IsOutdoor || source.Cluster == null) && source.Peaks.Exists(usedPeaks.Contains))
                    continue;
                if (placedSources.Exists(p => Suppresses(p, source, minSourceSeparation, !result.IsOutdoor)))
                    continue;
                bool spot = IsCeilingFixture(source.Cluster, playable, probes);
                if (spot ? spotBudget == 0 : pointBudget == 0)
                    continue;
                if (spot)
                    --spotBudget;
                else
                    --pointBudget;
                if (!result.IsOutdoor && source.Cluster != null)
                    source.Peaks = source.Peaks.FindAll(p => !usedPeaks.Contains(p));
                result.Lights.Add(BuildLight(source, spot ? LightType.Spot : LightType.Point, scale, strongest, settings));
                placedSources.Add(source);
                usedPeaks.UnionWith(source.Peaks);
                if (source.Cluster != null)
                    usedClusters.Add(source.Cluster);
            }

            if (!result.IsOutdoor && result.Lights.Count > 1)
            {
                float energyScale = 1f / Mathf.Sqrt(result.Lights.Count);
                foreach (var light in result.Lights)
                    light.RelativeIntensity *= energyScale;
            }

            if (probes.Exists(p => p.Peaks.Exists(peak => !usedPeaks.Contains(peak))))
                result.Warnings.Add("Some bright regions had ambiguous source geometry or exceeded the light budget.");
            if (result.Lights.Exists(l => l.ClippedSource))
                result.Warnings.Add("LDR clipping limits direct-light intensity estimates. Unclipped halo samples supply source tint where available.");
            result.AmbientSH = ProjectAmbientSH(capture.Probes, result.Lights, grids);
            return result;
        }

        static bool HasCeiling(GSLuminanceGrid grid, List<Probe> probes)
        {
            if (probes.Count < 2)
                return false;
            var visibility = new GSLuminanceGrid.Visibility(grid);
            int enclosed = 0;
            foreach (var probe in probes)
            {
                Vector3 p = probe.Data.WorldPosition;
                if (probe.UpwardCoverage < 0.75f || !grid.Domain.Contains(p) ||
                    !visibility.Blocked(p, p + 5f * Vector3.up, grid.VoxelSize, 0f))
                    continue;
                int roofHits = 0;
                foreach (var direction in new[] { Vector3.left, Vector3.right, Vector3.forward, Vector3.back })
                    if (visibility.Blocked(p, p + 5f * (Vector3.up + direction), grid.VoxelSize, 0f))
                        ++roofHits;
                if (roofHits >= 3)
                    ++enclosed;
            }
            return enclosed >= 2 && enclosed * 2 >= probes.Count;
        }

        static Probe AnalyzeProbe(GSProbeCubemapData data, CubemapGrid grid)
        {
            var probe = new Probe { Data = data, Grid = grid };
            var luminances = new float[grid.Directions.Length];
            double weight = 0, sum = 0, sumSquares = 0, upperWeight = 0, upperSum = 0;
            float max = 0f;
            int faceSize = grid.Areas.Length;
            for (int f = 0; f < 6; ++f)
            for (int i = 0; i < faceSize; ++i)
            {
                Color sample = data.Faces[f][i];
                if (!(sample.a > MinCoverage))
                    continue;
                int index = f * faceSize + i;
                float lum = Luminance(Rgb(sample));
                float area = grid.Areas[i] * Mathf.Clamp01(sample.a);
                float up = grid.Directions[index].y;
                double upperArea = area * (up > 0f ? 1f : up < 0f ? 0f : 0.5f);
                luminances[index] = lum;
                weight += area;
                sum += area * lum;
                sumSquares += area * lum * lum;
                upperWeight += upperArea;
                upperSum += upperArea * lum;
                max = Mathf.Max(max, lum);
            }
            if (weight == 0)
                return probe;

            probe.Mean = (float)(sum / weight);
            probe.Coverage = Coverage(data.MeanCoverage, weight / SphereArea);
            probe.UpwardCoverage = Coverage(data.UpwardCoverage, 2 * upperWeight / SphereArea);
            float upperMean = upperWeight > 0 ? (float)(upperSum / upperWeight) : 0f;
            float lowerMean = weight - upperWeight > 0 ? (float)((sum - upperSum) / (weight - upperWeight)) : 0f;
            float contrast = (upperMean - lowerMean) / Mathf.Max(0.00001f, upperMean + lowerMean);
            probe.SkyContrast = Mathf.InverseLerp(0.15f, 0.62f, contrast) * Mathf.InverseLerp(0.025f, 0.3f, probe.UpwardCoverage);
            float deviation = Mathf.Sqrt(Mathf.Max(0f, (float)(sumSquares / weight) - probe.Mean * probe.Mean));
            float threshold = Mathf.Max(0.00001f, probe.Mean * 1.4f, probe.Mean + 1.35f * deviation, max * 0.035f);
            FindPeaks(probe, luminances, threshold);
            return probe;
        }

        static void FindPeaks(Probe probe, float[] luminances, float threshold)
        {
            int resolution = probe.Data.Resolution;
            int faceSize = probe.Grid.Areas.Length;
            var directions = probe.Grid.Directions;
            var pending = new Queue<int>();
            float neighborDot = Mathf.Cos(Mathf.Min(Mathf.PI, 3f / resolution));
            for (int seed = 0; seed < luminances.Length; ++seed)
            {
                if (luminances[seed] <= threshold)
                    continue;
                Vector3 direction = Vector3.zero, color = Vector3.zero;
                float energy = 0f, brightness = 0f;
                bool clipped = false;
                Visit(seed);
                while (pending.Count > 0)
                {
                    int index = pending.Dequeue();
                    int face = index / faceSize, pixel = index % faceSize;
                    int x = pixel % resolution, y = pixel / resolution;
                    Color sample = probe.Data.Faces[face][pixel];
                    Vector3 rgb = Rgb(sample);
                    float lum = Luminance(rgb);
                    float weight = (lum - probe.Mean) * Mathf.Clamp01(sample.a) * probe.Grid.Areas[pixel];
                    energy += weight;
                    brightness = Mathf.Max(brightness, lum);
                    direction += weight * directions[index];
                    color += weight * Chromaticity(rgb);
                    clipped |= IsClipped(rgb);
                    for (int dy = -1; dy <= 1; ++dy)
                    for (int dx = -1; dx <= 1; ++dx)
                    {
                        if (dx == 0 && dy == 0)
                            continue;
                        int u = x + dx, v = y + dy;
                        int neighbor = (uint)u < resolution && (uint)v < resolution
                            ? face * faceSize + v * resolution + u
                            : DirectionTexel(GSProbeCubemapData.GetFaceDirection((CubemapFace)face, u, v, resolution), resolution);
                        if (luminances[neighbor] > threshold && Vector3.Dot(directions[index], directions[neighbor]) >= neighborDot)
                            Visit(neighbor);
                    }
                }

                // Resultant length estimates angular spread without an axis tied to a cubemap face.
                float angle = 2f * Mathf.Sqrt(Mathf.Max(0f, 2f * (1f - direction.magnitude / energy))) * Mathf.Rad2Deg;
                if (angle > 25f || direction.sqrMagnitude == 0f)
                    continue;
                probe.Peaks.Add(new Peak
                {
                    Probe = probe, Bearing = direction.normalized, Color = Chromaticity(color),
                    Angle = Mathf.Max(angle, 57.3f / resolution), Energy = energy, Brightness = brightness, Clipped = clipped
                });
            }

            probe.Peaks.Sort((a, b) => b.Energy.CompareTo(a.Energy));
            if (probe.Peaks.Count > MaxPeaksPerProbe)
                probe.Peaks.RemoveRange(MaxPeaksPerProbe, probe.Peaks.Count - MaxPeaksPerProbe);
            foreach (var peak in probe.Peaks)
                if (peak.Clipped)
                    RecoverHaloColor(peak);

            void Visit(int index)
            {
                luminances[index] = 0f;
                pending.Enqueue(index);
            }
        }

        static int DirectionTexel(Vector3 direction, int resolution)
        {
            Vector3 abs = new(Mathf.Abs(direction.x), Mathf.Abs(direction.y), Mathf.Abs(direction.z));
            CubemapFace face = abs.x >= abs.y && abs.x >= abs.z
                ? (direction.x >= 0 ? CubemapFace.PositiveX : CubemapFace.NegativeX)
                : abs.y >= abs.z
                    ? (direction.y >= 0 ? CubemapFace.PositiveY : CubemapFace.NegativeY)
                    : (direction.z >= 0 ? CubemapFace.PositiveZ : CubemapFace.NegativeZ);
            var (forward, right, up) = GSProbeCubemapData.GetFaceBasis(face);
            float depth = Vector3.Dot(direction, forward);
            int x = Mathf.Clamp((int)((Vector3.Dot(direction, right) / depth + 1f) * 0.5f * resolution), 0, resolution - 1);
            int y = Mathf.Clamp((int)((Vector3.Dot(direction, up) / depth + 1f) * 0.5f * resolution), 0, resolution - 1);
            return ((int)face * resolution + y) * resolution + x;
        }

        static void RecoverHaloColor(Peak peak)
        {
            Probe probe = peak.Probe;
            int faceSize = probe.Grid.Areas.Length;
            float outer = CosDegrees(Mathf.Clamp(peak.Angle * 2.1f, 5f, 32f));
            float inner = CosDegrees(peak.Angle * 0.3f);
            float floor = Mathf.Max(probe.Mean * 1.25f, peak.Brightness * 0.08f);
            Vector3 color = Vector3.zero;
            for (int f = 0; f < 6; ++f)
            for (int i = 0; i < faceSize; ++i)
            {
                float dot = Vector3.Dot(peak.Bearing, probe.Grid.Directions[f * faceSize + i]);
                if (dot < outer || dot > inner)
                    continue;
                Color sample = probe.Data.Faces[f][i];
                if (!(sample.a > MinCoverage))
                    continue;
                Vector3 rgb = Rgb(sample);
                float excess = Luminance(rgb) - floor;
                if (excess > 0f && !IsClipped(rgb))
                    color += Chromaticity(rgb) * (excess * excess * probe.Grid.Areas[i] * Mathf.Clamp01(sample.a));
            }
            if (color.sqrMagnitude > 0f)
                peak.Color = Chromaticity(color);
        }

        static Source FindDirectional(List<Probe> probes, List<SplatCluster> clusters, Bounds localBounds,
            float voxelSize, float minBaseline)
        {
            Source best = null;
            foreach (var probe in probes)
            foreach (var seed in probe.Peaks)
            {
                if (seed.Bearing.y < -0.05f || seed.Angle > 16f)
                    continue;
                var matches = new List<Peak>();
                Vector3 bearing = Vector3.zero;
                float energy = 0f;
                float transverseBaseline = 0f;
                foreach (var other in probes)
                {
                    Peak match = BestPeak(other, seed.Bearing, seed, null, ParallelAngle);
                    if (match == null)
                        continue;
                    foreach (var previous in matches)
                    {
                        Vector3 baseline = previous.Probe.Data.WorldPosition - other.Data.WorldPosition;
                        transverseBaseline = Mathf.Max(transverseBaseline, Vector3.Cross(baseline, seed.Bearing).magnitude);
                    }
                    matches.Add(match);
                    bearing += match.Bearing;
                    energy += match.Energy;
                }
                bool hasBaseline = transverseBaseline >= minBaseline;
                if (!hasBaseline && (probes.Count != 1 || seed.Bearing.y < 0.15f || seed != probe.Peaks[0] ||
                    (probe.Peaks.Count > 1 && seed.Energy < 2f * probe.Peaks[1].Energy)))
                    continue;

                // A compact emitter on the sampled rays can look parallel with a short baseline.
                if (clusters.Exists(c => c.Count >= 3 && c.Footprint <= 2.5f * voxelSize && matches.TrueForAll(p =>
                {
                    Vector3 delta = c.Position - p.Probe.Data.WorldPosition;
                    return Vector3.Dot(delta, p.Bearing) > 0f && Vector3.Cross(delta, p.Bearing).magnitude <=
                        Mathf.Max(voxelSize, delta.magnitude * 0.035f);
                })))
                    continue;

                Vector3 average = bearing.normalized;
                Vector3 directionExtents = new(Mathf.Abs(average.x), Mathf.Abs(average.y), Mathf.Abs(average.z));
                float farDepth = 0f;
                foreach (var match in matches)
                    farDepth = Mathf.Max(farDepth, Vector3.Dot(average, localBounds.center - match.Probe.Data.WorldPosition) +
                        Vector3.Dot(directionExtents, localBounds.extents));
                // A source within the bounds would show resolvable parallax across this baseline.
                bool beyondScene = average.y >= 0.15f &&
                    transverseBaseline > Mathf.Max(minBaseline, farDepth * Mathf.Tan((ParallelAngle + 0.7f) * Mathf.Deg2Rad));
                var candidate = new Source
                {
                    Peaks = matches, Bearing = average, BeyondScene = beyondScene,
                    Score = energy / matches.Count * Mathf.Sqrt(matches.Count) * (beyondScene ? 1.25f : 1f),
                    Confidence = hasBaseline ? Mathf.Min(0.96f, 0.7f + 0.06f * matches.Count) : 0.68f
                };
                if (best == null || candidate.Score > best.Score)
                    best = candidate;
            }
            return best;
        }

        static List<Source> FindLocalSources(List<Probe> probes, HashSet<Peak> used, List<SplatCluster> clusters,
            Bounds bounds, float minBaseline, float voxelSize, Vector3 origin, Dictionary<Vector3Int, SplatCluster> support)
        {
            var sources = new List<Source>();
            for (int i = 0; i < probes.Count; ++i)
            for (int j = i + 1; j < probes.Count; ++j)
            {
                if (Vector3.Distance(probes[i].Data.WorldPosition, probes[j].Data.WorldPosition) < minBaseline)
                    continue;
                foreach (var first in probes[i].Peaks)
                foreach (var second in probes[j].Peaks)
                {
                    if (used.Contains(first) || used.Contains(second) || !Compatible(first, second) ||
                        Vector3.Dot(first.Bearing, second.Bearing) > CosDegrees(1.7f))
                        continue;
                    var pair = new List<Peak> { first, second };
                    if (!FitRays(pair, out Vector3 position) ||
                        RayError(first, position) > RayTolerance(first) || RayError(second, position) > RayTolerance(second))
                        continue;

                    if (!bounds.Contains(position) && NearbyCluster(clusters, position, 3f * voxelSize) == null)
                        continue;
                    var matches = MatchPeaks(probes, position, first, used);
                    if (matches.Count < 2 || !FitRays(matches, out position))
                        continue;
                    // Refit only forward inliers after estimating a position from the seed pair.
                    Vector3 estimate = position;
                    matches.RemoveAll(p => RayError(p, estimate) > RayTolerance(p));
                    if (matches.Count < 2 || !FitRays(matches, out position))
                        continue;
                    float error = 0f;
                    foreach (var match in matches)
                        error += RayError(match, position) / RayTolerance(match);
                    error /= matches.Count;
                    if (error >= 1f)
                        continue;

                    SplatCluster cluster = null;
                    support?.TryGetValue(Vector3Int.FloorToInt((position - origin) / voxelSize), out cluster);
                    cluster ??= NearbyCluster(clusters, position, 3f * voxelSize);
                    if (cluster == null && (!bounds.Contains(position) || (clusters.Count > 0 && matches.Count < 3)))
                        continue;
                    if (cluster != null)
                    {
                        if (cluster.EmitterQuality <= 0f)
                            continue;
                        position = Vector3.Lerp(position, cluster.Position, 0.85f);
                    }

                    sources.Add(new Source
                    {
                        Peaks = matches, Cluster = cluster, Position = position,
                        Score = 1.1f * matches.Count + 0.8f - error + (cluster != null ? 2.0f : 0f),
                        Confidence = Mathf.Clamp01(0.54f + 0.08f * matches.Count - 0.13f * error + (cluster != null ? 0.18f : 0f))
                    });
                }
            }
            return sources;
        }

        static List<Peak> MatchPeaks(List<Probe> probes, Vector3 position, Peak seed, HashSet<Peak> used)
        {
            var matches = new List<Peak>();
            foreach (var probe in probes)
            {
                Vector3 bearing = (position - probe.Data.WorldPosition).normalized;
                var match = BestPeak(probe, bearing, seed, used, 0f);
                if (match != null)
                    matches.Add(match);
            }
            return matches;
        }

        static Peak BestPeak(Probe probe, Vector3 bearing, Peak seed, HashSet<Peak> used, float fixedAngle)
        {
            Peak best = null;
            float bestError = float.PositiveInfinity;
            foreach (var peak in probe.Peaks)
            {
                if (used != null && used.Contains(peak) || seed != null && !Compatible(seed, peak))
                    continue;
                float error = Vector3.Angle(bearing, peak.Bearing) / (fixedAngle > 0f ? fixedAngle : RayTolerance(peak));
                if (bearing.sqrMagnitude == 0f || error > 1f)
                    continue;
                if (seed != null)
                    error += 0.25f * (seed.Color - peak.Color).magnitude;
                if (error < bestError)
                {
                    best = peak;
                    bestError = error;
                }
            }
            return best;
        }

        static bool Compatible(Peak a, Peak b) =>
            (a.Color - b.Color).sqrMagnitude <= (a.Clipped || b.Clipped ? 0.25f : 0.13f) &&
            Mathf.Max(a.Angle, b.Angle) <= 4f * Mathf.Min(a.Angle, b.Angle);

        static float RayTolerance(Peak peak) => Mathf.Clamp(0.7f + peak.Angle * 0.23f, 1.35f, 4f);

        static float RayError(Peak peak, Vector3 position)
        {
            Vector3 delta = position - peak.Probe.Data.WorldPosition;
            return Vector3.Dot(peak.Bearing, delta) > 0f ? Vector3.Angle(peak.Bearing, delta) : float.PositiveInfinity;
        }

        static bool FitRays(List<Peak> peaks, out Vector3 position)
        {
            Vector3 origin = peaks[0].Probe.Data.WorldPosition;
            Vector3 x = Vector3.zero, y = Vector3.zero, z = Vector3.zero, rhs = Vector3.zero;
            foreach (var peak in peaks)
            {
                Vector3 d = peak.Bearing;
                Vector3 offset = peak.Probe.Data.WorldPosition - origin;
                x += Vector3.right - d.x * d;
                y += Vector3.up - d.y * d;
                z += Vector3.forward - d.z * d;
                rhs += offset - Vector3.Dot(d, offset) * d;
            }

            // Solve the summed perpendicular projection matrices in probe-relative coordinates.
            Vector3 yz = Vector3.Cross(y, z);
            float determinant = Vector3.Dot(x, yz);
            int count = peaks.Count;
            position = origin;
            if (determinant <= 0.00015f * count * count * count)
                return false;
            position += new Vector3(Vector3.Dot(rhs, yz), Vector3.Dot(rhs, Vector3.Cross(z, x)),
                Vector3.Dot(rhs, Vector3.Cross(x, y))) / determinant;
            return Finite(position);
        }

        static SplatCluster NearbyCluster(List<SplatCluster> clusters, Vector3 position, float maxDistance)
        {
            SplatCluster nearest = null;
            float bestDistance = maxDistance * maxDistance;
            foreach (var cluster in clusters)
            {
                float distance = (cluster.Position - position).sqrMagnitude;
                if (distance < bestDistance)
                {
                    nearest = cluster;
                    bestDistance = distance;
                }
            }
            return nearest;
        }

        static List<SplatCluster> ClusterSplats(GSEmissiveSplatPoint[] splats, Vector3 origin, float voxelSize,
            GSLuminanceGrid luminanceGrid, out Dictionary<Vector3Int, SplatCluster> support)
        {
            var clusters = new List<SplatCluster>();
            support = new Dictionary<Vector3Int, SplatCluster>();
            if (splats == null || splats.Length == 0)
                return clusters;

            var voxels = new Dictionary<Vector3Int, List<GSEmissiveSplatPoint>>();
            foreach (var splat in splats)
            {
                if (!Finite(splat.WorldPosition) || !(Positive(splat.Luminance) > 0f) || !(splat.Opacity > MinCoverage))
                    continue;
                Vector3Int key = Vector3Int.FloorToInt((splat.WorldPosition - origin) / voxelSize);
                if (!voxels.TryGetValue(key, out var voxel))
                    voxels.Add(key, voxel = new List<GSEmissiveSplatPoint>());
                voxel.Add(splat);
            }

            var pending = new Queue<Vector3Int>();
            var core = new HashSet<Vector3Int>();
            foreach (var seed in voxels.Keys)
            {
                if (support.ContainsKey(seed))
                    continue;
                var cluster = new SplatCluster();
                support.Add(seed, cluster);
                Vector3 anchor = voxels[seed][0].WorldPosition;
                Vector3 center = Vector3.zero, square = Vector3.zero, cross = Vector3.zero, color = Vector3.zero;
                float energy = 0f, opacity = 0f, radius = 0f, dominance = 0f;
                int count = 0;
                core.Clear();
                pending.Enqueue(seed);
                while (pending.Count > 0)
                {
                    Vector3Int key = pending.Dequeue();
                    foreach (var splat in voxels[key])
                    {
                        Vector3 offset = splat.WorldPosition - anchor;
                        float alpha = Mathf.Clamp01(splat.Opacity);
                        float weight = alpha * splat.Luminance;
                        center += offset * weight;
                        square += Vector3.Scale(offset, offset) * weight;
                        cross += new Vector3(offset.x * offset.y, offset.y * offset.z, offset.z * offset.x) * weight;
                        color += Chromaticity(Rgb(splat.LinearColor)) * weight;
                        radius += Positive(splat.Radius) * weight;
                        dominance += splat.DcDominance * weight;
                        opacity += alpha;
                        energy += weight;
                        if (luminanceGrid != null && luminanceGrid.TryKey(splat.WorldPosition, out var coreKey))
                            core.Add(coreKey);
                        ++count;
                    }
                    for (int z = -1; z <= 1; ++z)
                    for (int y = -1; y <= 1; ++y)
                    for (int x = -1; x <= 1; ++x)
                    {
                        var neighbor = key + new Vector3Int(x, y, z);
                        if (voxels.ContainsKey(neighbor) && support.TryAdd(neighbor, cluster))
                            pending.Enqueue(neighbor);
                    }
                }

                center /= energy;
                radius /= energy;
                Vector3 variance = Vector3.Max(Vector3.zero, square / energy - Vector3.Scale(center, center));
                Vector3 covariance = cross / energy - new Vector3(center.x * center.y, center.y * center.z, center.z * center.x);
                // The covariance's second invariant vanishes for a line, even when the tube crosses voxel axes.
                float lateralVariance = variance.x * variance.y + variance.y * variance.z + variance.z * variance.x - covariance.sqrMagnitude;
                cluster.LateralSpread = Mathf.Sqrt(Mathf.Max(0f, lateralVariance) /
                    Mathf.Max(0.00001f, variance.x + variance.y + variance.z));
                cluster.Position = anchor + center;
                cluster.Color = Chromaticity(color);
                cluster.Spread = new Vector3(Mathf.Sqrt(variance.x), Mathf.Sqrt(variance.y), Mathf.Sqrt(variance.z));
                cluster.Radius = radius;
                cluster.Count = count;
                cluster.Score = energy / (1f + cluster.Footprint / voxelSize);
                cluster.Brightness = energy / opacity;
                cluster.DcDominance = dominance / energy;
                if (luminanceGrid != null && core.Count > 0)
                    cluster.ShellContrast = luminanceGrid.ShellContrast(core, cluster.Brightness, out cluster.ShellPeak);
                clusters.Add(cluster);
            }
            return clusters;
        }

        static float EmitterQuality(SplatCluster cluster, float voxelSize, GSLuminanceGrid grid, int probeCount)
        {
            float contextSize = grid?.VoxelSize ?? voxelSize;
            bool broad = cluster.LateralSpread + cluster.Radius > Mathf.Max(voxelSize, 0.5f * contextSize);
            float maxFootprint = Mathf.Max(2.5f * voxelSize, (broad ? 1f : 2f) * contextSize);
            float minContrast = broad ? 1.45f : 1.25f;
            if (cluster.DcDominance < 0.45f || cluster.Footprint > maxFootprint ||
                (cluster.ShellContrast > 0f && cluster.ShellContrast < minContrast) ||
                (broad && cluster.Brightness < 1.15f * cluster.ShellPeak))
                return 0f;

            float stability = 1f;
            // View directions with little angular separation provide weak evidence of isotropy.
            for (int i = 0; i < cluster.Sightings.Count; ++i)
            for (int j = 0; j < i; ++j)
            {
                Peak a = cluster.Sightings[i], b = cluster.Sightings[j];
                float angle = Vector3.Angle(a.Bearing, b.Bearing);
                float ratio = Mathf.Min(a.Brightness, b.Brightness) / Mathf.Max(a.Brightness, b.Brightness);
                stability = Mathf.Min(stability, Mathf.Lerp(1f, ratio, Mathf.InverseLerp(3f, 25f, angle)));
            }
            if (stability < 0.35f)
                return 0f;
            if (cluster.Sightings.Count <= 1 && probeCount > 1)
                stability *= 0.85f;

            float contrast = cluster.ShellContrast > 0f ? Mathf.InverseLerp(1f, 1.65f, cluster.ShellContrast) : 0.6f;
            return Mathf.Lerp(0.5f, 1f, cluster.DcDominance) * Mathf.Lerp(0.65f, 1f, contrast) * stability;
        }

        static bool Suppresses(Source placed, Source candidate, float minSeparation, bool useFootprint)
        {
            float separation = minSeparation;
            if (useFootprint && placed.Cluster != null && candidate.Cluster != null)
                separation = Mathf.Clamp(placed.Cluster.Footprint + candidate.Cluster.Footprint, minSeparation, 2f * minSeparation);
            return (placed.Position - candidate.Position).sqrMagnitude < separation * separation;
        }

        static bool IsCeilingFixture(SplatCluster cluster, Bounds playable, List<Probe> probes)
        {
            if (cluster == null || cluster.Count < 3 || playable.extents.y <= 0f ||
                cluster.Position.y < playable.center.y + 0.43f * playable.extents.y)
                return false;
            float horizontalSpread = Mathf.Sqrt(cluster.Spread.x * cluster.Spread.x + cluster.Spread.z * cluster.Spread.z);
            if (cluster.Spread.y + 0.35f * cluster.Radius >= 0.43f * horizontalSpread)
                return false;
            return probes.Count == 0 || probes.Exists(p => p.Data.WorldPosition.y + cluster.Radius < cluster.Position.y);
        }

        static GSExtractedLight BuildLight(Source source, LightType type, float scale, float strongest, GSExtractionSettings settings)
        {
            Vector3 tint = Vector3.zero;
            float brightness = 0f, weight = 0f;
            bool clipped = false;
            foreach (var peak in source.Peaks)
            {
                tint += peak.Color * peak.Energy;
                brightness += peak.Brightness * peak.Energy;
                weight += peak.Energy;
                clipped |= peak.Clipped;
            }
            if (weight > 0f)
                brightness /= weight;
            else if (source.Cluster != null)
            {
                tint = source.Cluster.Color;
                brightness = source.Cluster.Brightness;
            }
            if (tint.sqrMagnitude == 0f)
                tint = Vector3.one;
            tint = Chromaticity(tint);
            float relative = Mathf.Sqrt(Mathf.Clamp01(brightness / Mathf.Max(strongest, 0.00001f)));
            float intensity = Mathf.Min(3f, Mathf.Lerp(0.5f, 2.65f, relative) * (clipped ? 1.12f : 1f));
            return new GSExtractedLight
            {
                Type = type, Position = source.Position,
                Direction = type == LightType.Directional ? -source.Bearing : Vector3.down,
                LinearColor = new Color(tint.x, tint.y, tint.z, 1f),
                RelativeIntensity = intensity,
                Range = type == LightType.Directional ? 0f : Mathf.Max(1f, 0.8f * scale),
                SpotAngle = type == LightType.Spot ? 60f : 0f,
                Confidence = source.Confidence, ClippedSource = clipped, Accepted = true,
                Label = type == LightType.Directional ? "Directional light" : type == LightType.Spot ? "Ceiling spot" : "Point light",
                Role = settings.lightRole, BakeMode = settings.bakeMode, ShadowStrength = settings.shadowStrength
            };
        }

        public static SphericalHarmonicsL2 ProjectAmbientSH(GSProbeCubemapData[] probes, IReadOnlyList<GSExtractedLight> acceptedDirectLights) =>
            ProjectAmbientSH(probes, acceptedDirectLights, new Dictionary<int, CubemapGrid>());

        static SphericalHarmonicsL2 ProjectAmbientSH(GSProbeCubemapData[] probes, IReadOnlyList<GSExtractedLight> lights,
            Dictionary<int, CubemapGrid> grids)
        {
            var sh = new SphericalHarmonicsL2();
            if (probes == null)
                return sh;

            int coveredProbes = 0;
            foreach (var data in probes)
            {
                if (!ValidProbe(data))
                    continue;
                CubemapGrid grid = GetGrid(grids, data.Resolution);
                int faceSize = grid.Areas.Length;
                var masks = new List<(Vector3 bearing, float outer, float inverseWidth)>();
                if (lights != null)
                    foreach (var light in lights)
                    {
                        if (light == null || !light.Accepted)
                            continue;
                        Vector3 bearing = light.Type == LightType.Directional ? -light.Direction : light.Position - data.WorldPosition;
                        if (!Finite(bearing) || bearing.sqrMagnitude < 0.000001f)
                            continue;
                        float width = light.Type == LightType.Directional ? 9f :
                            Mathf.Clamp(3f * Positive(light.Range) / bearing.magnitude, 8f, 16f);
                        float outer = CosDegrees(width * 1.9f);
                        masks.Add((bearing.normalized, outer, 1f / (CosDegrees(width) - outer)));
                    }

                bool covered = false;
                for (int f = 0; f < 6; ++f)
                for (int i = 0; i < faceSize; ++i)
                {
                    Color sample = data.Faces[f][i];
                    if (!(sample.a > MinCoverage))
                        continue;
                    covered = true;
                    Vector3 rgb = Rgb(sample);
                    if (rgb == Vector3.zero)
                        continue;
                    Vector3 direction = grid.Directions[f * faceSize + i];
                    float weight = grid.Areas[i] * Mathf.Clamp01(sample.a);
                    foreach (var mask in masks)
                    {
                        float t = Mathf.Clamp01((Vector3.Dot(direction, mask.bearing) - mask.outer) * mask.inverseWidth);
                        weight *= 1f - t * t * (3f - 2f * t);
                    }
                    if (weight > 0f)
                        sh.AddDirectionalLight(direction, new Color(rgb.x, rgb.y, rgb.z), weight);
                }
                if (covered)
                    ++coveredProbes;
            }
            if (coveredProbes == 0)
                return sh;

            var unitLight = new SphericalHarmonicsL2();
            unitLight.AddDirectionalLight(Vector3.forward, Color.white, 1f);
            var response = new Color[3];
            unitLight.Evaluate(new[] { Vector3.forward, Vector3.back, Vector3.right }, response);
            float axial = (response[0].r + response[1].r) * 0.5f;
            float linear = (response[0].r - response[1].r) * 0.5f;
            float quadratic = (axial - response[2].r) * (2f / 3f);
            float constant = axial - quadratic;
            float normalization = 1f / (SphereArea * coveredProbes);

            // The L2 kernel 0.75 * (1 + dot)^2 has unit mean and cannot ring below zero.
            for (int channel = 0; channel < 3; ++channel)
            {
                sh[channel, 0] *= normalization / constant;
                for (int coefficient = 1; coefficient <= 3; ++coefficient)
                    sh[channel, coefficient] *= normalization * 1.5f / linear;
                for (int coefficient = 4; coefficient <= 8; ++coefficient)
                    sh[channel, coefficient] *= normalization * 0.5f / quadratic;
            }
            return sh;
        }

        static bool ValidProbe(GSProbeCubemapData data)
        {
            if (data == null || data.Resolution <= 0 || data.Resolution > 512 || data.Faces?.Length != 6 ||
                !Finite(data.WorldPosition))
                return false;
            foreach (var face in data.Faces)
                if (face?.Length != data.Resolution * data.Resolution)
                    return false;
            return true;
        }

        static CubemapGrid GetGrid(Dictionary<int, CubemapGrid> grids, int resolution)
        {
            if (!grids.TryGetValue(resolution, out var grid))
                grids.Add(resolution, grid = new CubemapGrid(resolution));
            return grid;
        }

        static float Coverage(float reported, double measured) => Mathf.Clamp01(reported > 0f ? reported : (float)measured);
        static float CosDegrees(float angle) => Mathf.Cos(angle * Mathf.Deg2Rad);
        static bool Finite(float x) => !float.IsNaN(x) && !float.IsInfinity(x);
        static bool Finite(Vector3 p) => Finite(p.x) && Finite(p.y) && Finite(p.z);
        static float Positive(float x) => Finite(x) ? Mathf.Max(0f, x) : 0f;
        static Vector3 Rgb(Color color) => new(Positive(color.r), Positive(color.g), Positive(color.b));
        static float Luminance(Vector3 rgb) => 0.2126f * rgb.x + 0.7152f * rgb.y + 0.0722f * rgb.z;
        static bool IsClipped(Vector3 rgb) => Mathf.Max(rgb.x, Mathf.Max(rgb.y, rgb.z)) >= 0.95f;
        static Vector3 Chromaticity(Vector3 rgb)
        {
            float max = Mathf.Max(rgb.x, Mathf.Max(rgb.y, rgb.z));
            return max > 0f ? rgb / max : Vector3.zero;
        }
    }
}
