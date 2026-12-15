// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using GaussianSplatting.Runtime;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace GaussianSplatting.Editor
{
    public static class GSCubemapCapture
    {
        const int MaxEmissiveSplats = 8192;
        const float MinEmissiveOpacity = 0.25f;
        const float MinEmissiveLuminance = 0.5f;
        const float NearClip = 0.01f;
        const int MaxBoundsSamples = 8192;
        const float MaxPlayableSize = 24f;

        // The Scene view requests these bounds on repaint.
        static List<(GaussianSplatRenderer source, int revision, Matrix4x4 matrix)> s_LastBoundsSources;
        static List<Vector3> s_LastBoundsSamples;
        static Bounds s_LastPlayableBounds;

        public static Bounds ComputeDefaultPlayableBounds(IReadOnlyList<GaussianSplatRenderer> sources) =>
            ComputeDefaultPlayableBounds(sources, ComputeSceneBounds(sources));

        static Bounds ComputeDefaultPlayableBounds(IReadOnlyList<GaussianSplatRenderer> sources, Bounds sceneBounds)
        {
            sceneBounds = NonDegenerateBounds(sceneBounds);
            if (sceneBounds.size.x <= MaxPlayableSize && sceneBounds.size.y <= MaxPlayableSize && sceneBounds.size.z <= MaxPlayableSize)
                return sceneBounds;

            var samples = GetBoundsSamples(sources);
            if (s_LastPlayableBounds.size.sqrMagnitude > 0f)
                return s_LastPlayableBounds;
            if (s_LastBoundsSources.Count == 0)
                return sceneBounds;

            Bounds playable = new Bounds(s_LastBoundsSources[0].source.transform.position, Vector3.Min(sceneBounds.size, Vector3.one * 16f));
            if (samples.Count > 0)
            {
                var values = new float[samples.Count];
                int trim = Mathf.RoundToInt((values.Length - 1) * 0.15f);
                Vector3 center = default, size = default;
                for (int axis = 0; axis < 3; ++axis)
                {
                    for (int i = 0; i < values.Length; ++i)
                        values[i] = samples[i][axis];
                    Array.Sort(values);
                    float low = values[trim];
                    float high = values[values.Length - 1 - trim];
                    size[axis] = Mathf.Min(high - low, MaxPlayableSize);
                    center[axis] = high - low > MaxPlayableSize ? values[values.Length / 2] : 0.5f * low + 0.5f * high;
                }
                playable = new Bounds(center, size);
            }

            s_LastPlayableBounds = NonDegenerateBounds(playable);
            return s_LastPlayableBounds;
        }

        static List<Vector3> GetBoundsSamples(IReadOnlyList<GaussianSplatRenderer> sources)
        {
            var active = sources.Distinct().Where(source => source != null && source.isActiveAndEnabled && source.HasValidRenderSetup)
                .Select(source => (source, revision: source.EditorSourceRevision, matrix: source.transform.localToWorldMatrix)).ToList();
            if (s_LastBoundsSources != null && active.SequenceEqual(s_LastBoundsSources))
                return s_LastBoundsSamples;
            var samples = new List<Vector3>(MaxBoundsSamples);
            int remaining = MaxBoundsSamples;
            for (int i = 0; i < active.Count; ++i)
            {
                var (source, _, matrix) = active[i];
                int sampleCount = Mathf.Min(source.splatCount, remaining / (active.Count - i));
                remaining -= sampleCount;
                ReadBoundsSamples(source, matrix, sampleCount, samples);
            }
            s_LastBoundsSources = active;
            s_LastBoundsSamples = samples;
            s_LastPlayableBounds = default;
            return samples;
        }

        static GSLuminanceGrid CreateRadianceGrid(IReadOnlyList<GaussianSplatRenderer> sources)
        {
            var samples = GetBoundsSamples(sources);
            if (samples.Count == 0)
                return null;
            var values = new float[samples.Count];
            int trim = Mathf.FloorToInt((values.Length - 1) * 0.02f);
            Vector3 low = default, high = default;
            for (int axis = 0; axis < 3; ++axis)
            {
                for (int i = 0; i < values.Length; ++i)
                    values[i] = samples[i][axis];
                Array.Sort(values);
                low[axis] = values[trim] - 0.5f;
                high[axis] = values[values.Length - 1 - trim] + 0.5f;
            }
            Vector3 size = high - low;
            if (!IsFinite(size) || size.x <= 0f || size.y <= 0f || size.z <= 0f)
                return null;
            float cellSize = (float)Math.Pow((double)size.x * size.y * size.z / 400000.0, 1.0 / 3.0);
            return new GSLuminanceGrid(new Bounds(0.5f * low + 0.5f * high, size), Mathf.Clamp(cellSize, 0.08f, 0.2f));
        }

        static void ReadBoundsSamples(GaussianSplatRenderer source, Matrix4x4 localToWorld, int sampleCount, List<Vector3> samples)
        {
            var positions = source.GpuPosData;
            var geometry = source.GpuOtherData;
            int count = source.splatCount;
            if (sampleCount == 0 || positions == null || !positions.IsValid() || geometry == null || !geometry.IsValid())
                return;

            // Read a small window in each stratum to avoid a GPU readback per sampled splat.
            int windows = sampleCount == count ? 1 : Mathf.Min(16, sampleCount);
            int windowSize = sampleCount / windows;
            int wordsPerWindow = 3 * windowSize;
            var posWords = new uint[wordsPerWindow];
            var geometryWords = new uint[wordsPerWindow];
            int firstSample = samples.Count;
            try
            {
                for (int window = 0; window < windows; ++window)
                {
                    int start = (int)((long)window * count / windows);
                    int end = (int)((long)(window + 1) * count / windows);
                    int offset = 3 * (start + (end - start - windowSize) / 2);
                    positions.GetData(posWords, 0, offset, wordsPerWindow);
                    geometry.GetData(geometryWords, 0, offset, wordsPerWindow);
                    for (int word = 0; word < wordsPerWindow; word += 3)
                    {
                        // Match EditorReadSplats: float32 XYZ and half opacity in the high word of scaleZOpacity.
                        if (!(math.f16tof32(geometryWords[word + 2] >> 16) >= 0.25f))
                            continue;
                        var local = new Vector3(math.asfloat(posWords[word]), math.asfloat(posWords[word + 1]), math.asfloat(posWords[word + 2]));
                        var world = localToWorld.MultiplyPoint3x4(local);
                        if (IsFinite(world))
                            samples.Add(world);
                    }
                }
            }
            catch (Exception e) when (e is InvalidOperationException || e is UnityException)
            {
                samples.RemoveRange(firstSample, samples.Count - firstSample);
            }
        }

        static Bounds ComputeSceneBounds(IReadOnlyList<GaussianSplatRenderer> sources)
        {
            Bounds combined = default;
            bool found = false;
            foreach (var source in sources)
            {
                if (source == null || !source.isActiveAndEnabled || !source.HasValidRenderSetup)
                    continue;

                Bounds local = source.localBounds;
                Matrix4x4 matrix = source.transform.localToWorldMatrix;
                Vector3 center = matrix.MultiplyPoint3x4(local.center);
                Vector3 extent = Abs(matrix.MultiplyVector(Vector3.right * local.extents.x))
                    + Abs(matrix.MultiplyVector(Vector3.up * local.extents.y))
                    + Abs(matrix.MultiplyVector(Vector3.forward * local.extents.z));
                var world = new Bounds(center, 2f * extent);
                if (found)
                    combined.Encapsulate(world);
                else
                    combined = world;
                found = true;
            }
            return combined;
        }

        static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));

        static Bounds NonDegenerateBounds(Bounds bounds)
        {
            if (!IsFinite(bounds.min) || !IsFinite(bounds.max))
                throw new ArgumentException("Extraction bounds must be finite.");
            var size = bounds.size;
            return new Bounds(bounds.center, new Vector3(Mathf.Max(size.x, 0.1f), Mathf.Max(size.y, 0.1f), Mathf.Max(size.z, 0.1f)));
        }

        static bool IsFinite(Vector3 point) =>
            float.IsFinite(point.x) && float.IsFinite(point.y) && float.IsFinite(point.z);

        public static Vector3[] GenerateSamplePoints(Bounds playableBounds, GSExtractionSettings settings)
        {
            if (settings.useCustomSamplePoints)
            {
                var points = settings.customSamplePoints;
                if (points == null || points.Count < 2 || points.Count > 4 || points.Exists(p => !IsFinite(p)))
                    throw new ArgumentException("Provide two to four finite custom sample points.");
                return points.ToArray();
            }

            int count = Mathf.Clamp(settings.samplePointCount, 2, 4);
            Vector3 min = playableBounds.min;
            Vector3 size = playableBounds.size;
            float y = min.y + Mathf.Clamp(settings.verticalSampleOffset, 0f, size.y);
            if (!float.IsFinite(y))
                throw new ArgumentException("Sample height must be finite.");
            float left = min.x + 0.25f * size.x;
            float right = min.x + 0.75f * size.x;
            float bottom = min.z + 0.25f * size.z;
            float top = min.z + 0.75f * size.z;
            var samples = new Vector3[count];
            samples[0] = new Vector3(left, y, bottom);
            samples[1] = new Vector3(right, y, top);
            if (count >= 3) samples[2] = new Vector3(left, y, top);
            if (count == 4) samples[3] = new Vector3(right, y, bottom);
            return samples;
        }

        public static GSCaptureBundle Capture(IReadOnlyList<GaussianSplatRenderer> sources, GSExtractionSettings settings, out string error)
        {
            error = null;
            var previousTarget = RenderTexture.active;
            RenderTexture target = null;
            Texture2D readback = null;
            try
            {
                var selected = new List<GaussianSplatRenderer>();
                var revisions = new List<int>();
                var seen = new HashSet<GaussianSplatRenderer>();
                int splatCount = 0;
                int revisionHash = 17;
                foreach (var source in sources)
                {
                    if (source == null || !source.isActiveAndEnabled || !seen.Add(source))
                        continue;
                    if (source.isLoading || !source.HasValidRenderSetup)
                        throw new InvalidOperationException($"Gaussian splat source '{source.name}' is not ready for extraction.");
                    int revision = source.EditorSourceRevision;
                    selected.Add(source);
                    revisions.Add(revision);
                    splatCount = checked(splatCount + source.splatCount);
                    revisionHash = unchecked((revisionHash * 31 + source.GetInstanceID()) * 31 + revision);
                }
                if (selected.Count == 0)
                    throw new InvalidOperationException("Select at least one active Gaussian splat source.");

                var sceneBounds = ComputeSceneBounds(selected);
                var playableBounds = settings.useCustomBounds ? NonDegenerateBounds(settings.playableBounds)
                    : ComputeDefaultPlayableBounds(selected, sceneBounds);
                var points = GenerateSamplePoints(playableBounds, settings);
                int resolution = Mathf.Clamp(settings.cubemapResolution, 64, 512);
                var solidAngles = new float[resolution * resolution];
                for (int y = 0; y < resolution; ++y)
                for (int x = 0; x < resolution; ++x)
                    solidAngles[y * resolution + x] = GSProbeCubemapData.GetTexelSolidAngle(x, y, resolution);

                target = new RenderTexture(resolution, resolution, 0, GraphicsFormat.R16G16B16A16_SFloat)
                    { name = "GS Extraction Face", hideFlags = HideFlags.HideAndDontSave };
                if (!target.Create() || target.graphicsFormat != GraphicsFormat.R16G16B16A16_SFloat)
                    throw new InvalidOperationException("The graphics device could not create the half-float extraction target.");
                readback = new Texture2D(resolution, resolution, TextureFormat.RGBAHalf, false, true)
                    { name = "GS Extraction Readback", hideFlags = HideFlags.HideAndDontSave };

                var probes = new GSProbeCubemapData[points.Length];
                using (var buffers = new GaussianSplatRenderSystem.EditorCaptureBuffers(splatCount))
                {
                    for (int i = 0; i < points.Length; ++i)
                        probes[i] = CaptureProbe(points[i], resolution, sceneBounds, selected, revisions, solidAngles, buffers, target, readback);
                }

                var luminanceGrid = new GSLuminanceGrid(playableBounds);
                var radianceGrid = CreateRadianceGrid(selected);
                var emissive = ReadEmissiveSplats(selected, revisions, luminanceGrid, radianceGrid);
                CheckRevisions(selected, revisions);
                return new GSCaptureBundle
                {
                    Probes = probes,
                    EmissiveSplats = emissive,
                    LuminanceGrid = luminanceGrid,
                    RadianceGrid = radianceGrid,
                    SceneBounds = sceneBounds,
                    PlayableBounds = playableBounds,
                    SourceRevisionHash = revisionHash
                };
            }
            catch (Exception e)
            {
                error = e.Message;
                return null;
            }
            finally
            {
                RenderTexture.active = previousTarget;
                if (target != null)
                {
                    target.Release();
                    Object.DestroyImmediate(target);
                }
                Object.DestroyImmediate(readback);
            }
        }

        static void CheckRevisions(IReadOnlyList<GaussianSplatRenderer> sources, IReadOnlyList<int> revisions)
        {
            for (int i = 0; i < sources.Count; ++i)
            {
                var source = sources[i];
                if (source == null || !source.isActiveAndEnabled || source.EditorSourceRevision != revisions[i])
                    throw new InvalidOperationException("A Gaussian splat source changed during extraction.");
            }
        }

        static GSProbeCubemapData CaptureProbe(Vector3 point, int resolution, Bounds sceneBounds,
            IReadOnlyList<GaussianSplatRenderer> sources, IReadOnlyList<int> revisions, float[] solidAngles,
            GaussianSplatRenderSystem.EditorCaptureBuffers buffers, RenderTexture target, Texture2D readback)
        {
            float far = Mathf.Max(1f, (Vector3.Distance(point, sceneBounds.center) + sceneBounds.extents.magnitude) * 1.1f);
            var projection = Matrix4x4.Perspective(90f, 1f, NearClip, far);
            var faces = new Color[6][];
            double coverage = 0, upwardCoverage = 0;
            for (int f = 0; f < faces.Length; ++f)
            {
                CheckRevisions(sources, revisions);
                var (forward, right, up) = GSProbeCubemapData.GetFaceBasis((CubemapFace)f);
                var view = new Matrix4x4();
                view.SetRow(0, new Vector4(right.x, right.y, right.z, -Vector3.Dot(right, point)));
                view.SetRow(1, new Vector4(up.x, up.y, up.z, -Vector3.Dot(up, point)));
                view.SetRow(2, new Vector4(-forward.x, -forward.y, -forward.z, Vector3.Dot(forward, point)));
                view.m33 = 1f;
                GaussianSplatRenderSystem.CaptureEditorView(sources, buffers, target, view, projection, resolution, resolution);
                RenderTexture.active = target;
                readback.ReadPixels(new Rect(0, 0, resolution, resolution), 0, 0, false);
                var pixels = readback.GetPixels();
                faces[f] = pixels;

                for (int y = 0; y < resolution; ++y)
                {
                    float directionY = forward.y + up.y * (2f * (y + 0.5f) / resolution - 1f);
                    float upperWeight = directionY > 0f ? 1f : directionY < 0f ? 0f : 0.5f;
                    for (int x = 0; x < resolution; ++x)
                    {
                        int index = y * resolution + x;
                        Color pixel = pixels[index];
                        float alpha = pixel.a;
                        // The sorted draw accumulates premultiplied gamma-space RGB, as in GaussianComposite.
                        pixels[index] = alpha > 0.0001f
                            ? new Color(Mathf.GammaToLinearSpace(pixel.r / alpha), Mathf.GammaToLinearSpace(pixel.g / alpha),
                                Mathf.GammaToLinearSpace(pixel.b / alpha), alpha)
                            : new Color(0f, 0f, 0f, alpha);
                        double weightedAlpha = alpha * solidAngles[index];
                        coverage += weightedAlpha;
                        upwardCoverage += weightedAlpha * upperWeight;
                    }
                }
            }

            return new GSProbeCubemapData
            {
                WorldPosition = point,
                Resolution = resolution,
                Faces = faces,
                MeanCoverage = (float)(coverage / (4 * Math.PI)),
                UpwardCoverage = (float)(upwardCoverage / (2 * Math.PI))
            };
        }

        static GSEmissiveSplatPoint[] ReadEmissiveSplats(IReadOnlyList<GaussianSplatRenderer> sources, IReadOnlyList<int> revisions,
            GSLuminanceGrid luminanceGrid, GSLuminanceGrid radianceGrid)
        {
            var brightest = new List<GSEmissiveSplatPoint>(MaxEmissiveSplats * 2);
            float threshold = 0f;
            void Trim()
            {
                brightest.Sort((a, b) => CandidateScore(b).CompareTo(CandidateScore(a)));
                if (brightest.Count > MaxEmissiveSplats)
                    brightest.RemoveRange(MaxEmissiveSplats, brightest.Count - MaxEmissiveSplats);
                if (brightest.Count == MaxEmissiveSplats)
                    threshold = CandidateScore(brightest[MaxEmissiveSplats - 1]);
            }

            for (int i = 0; i < sources.Count; ++i)
            {
                CheckRevisions(sources, revisions);
                sources[i].EditorReadSplats(revisions[i], radianceGrid == null ? MinEmissiveOpacity : 0.1f,
                    (position, color, opacity, radius, shRange) =>
                {
                    float luminance = 0.2126f * color.r + 0.7152f * color.g + 0.0722f * color.b;
                    if (!float.IsFinite(luminance) || !math.all(math.isfinite((float3)position)))
                        return;
                    var splat = new GSEmissiveSplatPoint
                    {
                        WorldPosition = position, LinearColor = color, Luminance = luminance, Opacity = opacity, Radius = radius,
                        ShAcRange = shRange
                    };
                    radianceGrid?.AccumulateRadiance(splat);
                    if (opacity < MinEmissiveOpacity)
                        return;
                    luminanceGrid.Accumulate(position, luminance, opacity);
                    if (CandidateScore(splat) <= threshold)
                        return;
                    brightest.Add(splat);
                    if (brightest.Count == MaxEmissiveSplats * 2)
                        Trim();
                });
            }
            Trim();
            return brightest.ToArray();

            static float CandidateScore(GSEmissiveSplatPoint splat)
            {
                Color color = splat.LinearColor;
                float peak = color.maxColorComponent;
                float value = splat.Luminance > MinEmissiveLuminance ? splat.Luminance : 0f;
                if (peak >= 0.8f && Mathf.Min(color.r, Mathf.Min(color.g, color.b)) <= 0.35f * peak)
                    value = Mathf.Max(value, 0.5f * peak);
                return value * Mathf.Lerp(0.65f, 1f, splat.DcDominance);
            }
        }
    }
}
