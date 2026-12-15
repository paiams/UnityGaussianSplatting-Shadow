// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using GaussianSplatting.Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace GaussianSplatting.Editor
{
    [Serializable]
    public class GSExtractionSettings
    {
        [Range(64, 512)] public int cubemapResolution = 128;
        [Range(64, 512)] public int reflectionResolution = 256;
        [Range(2, 4)] public int samplePointCount = 4;
        public float verticalSampleOffset = 1.2f;
        public bool useCustomBounds;
        public Bounds playableBounds;
        public bool useCustomSamplePoints;
        public List<Vector3> customSamplePoints = new();
        public int maxPointLights = 2;
        public int maxSpotLights = 4;
        public bool allowDirectionalLight = true;
        public float intensityMultiplier = 1f;
        public float shadowStrength = 0.85f;
        public GaussianSplatShadowRenderer.ShadowLightRole lightRole = GaussianSplatShadowRenderer.ShadowLightRole.ShadowCatcher;
        public GaussianSplatShadowRenderer.ShadowLightBakeMode bakeMode = GaussianSplatShadowRenderer.ShadowLightBakeMode.FullBidirectionalQtsm;
        public bool bakeReflectionProbes = true;
        public bool applyAmbientLighting;
        public bool bakeLightProbeGroup;
        public string outputAssetFolder = "Assets/GaussianSplatLighting";
    }

    /// <summary>Linear radiance and alpha coverage sampled from one world-space probe.</summary>
    public sealed class GSProbeCubemapData
    {
        public Vector3 WorldPosition;
        public int Resolution;

        /// <summary>Six Unity cubemap faces, each indexed from the bottom left as y * Resolution + x in SetPixels order.</summary>
        public Color[][] Faces;

        public float MeanCoverage;
        public float UpwardCoverage;

        /// <summary>World direction through the center of a texel in the face's SetPixels layout.</summary>
        public static Vector3 GetFaceDirection(CubemapFace face, int x, int y, int resolution)
        {
            var (forward, right, up) = GetFaceBasis(face);
            float u = 2f * (x + 0.5f) / resolution - 1f;
            float v = 2f * (y + 0.5f) / resolution - 1f;
            return (forward + u * right + v * up).normalized;
        }

        /// <summary>Solid angle in steradians subtended by one cubemap texel.</summary>
        public static float GetTexelSolidAngle(int x, int y, int resolution)
        {
            double step = 2.0 / resolution;
            double u = x * step - 1.0;
            double v = y * step - 1.0;
            static double Area(double a, double b) => Math.Atan2(a * b, Math.Sqrt(1.0 + a * a + b * b));
            return (float)(Area(u + step, v + step) - Area(u, v + step) - Area(u + step, v) + Area(u, v));
        }

        internal static (Vector3 forward, Vector3 right, Vector3 up) GetFaceBasis(CubemapFace face) => face switch
        {
            CubemapFace.PositiveX => (Vector3.right, Vector3.back, Vector3.down),
            CubemapFace.NegativeX => (Vector3.left, Vector3.forward, Vector3.down),
            CubemapFace.PositiveY => (Vector3.up, Vector3.right, Vector3.forward),
            CubemapFace.NegativeY => (Vector3.down, Vector3.right, Vector3.back),
            CubemapFace.PositiveZ => (Vector3.forward, Vector3.right, Vector3.down),
            CubemapFace.NegativeZ => (Vector3.back, Vector3.left, Vector3.down),
            _ => throw new ArgumentOutOfRangeException(nameof(face))
        };
    }

    /// <summary>A bright SH0 sample with opacity, scale radius, and higher-order SH magnitude.</summary>
    public struct GSEmissiveSplatPoint
    {
        public Vector3 WorldPosition;
        public Color LinearColor;
        public float Luminance;
        public float Opacity;
        public float Radius;
        public float ShAcRange;

        internal float DcDominance
        {
            get
            {
                if (!(ShAcRange > 0f))
                    return 1f;
                // ShAcRange is a per-channel peak, so compare it with the channel peak of the DC color.
                float dc = Mathf.Max(Luminance, LinearColor.maxColorComponent);
                return dc > 0f ? Mathf.Clamp01(dc / (dc + 1.5f * ShAcRange)) : 0f;
            }
        }
    }

    internal sealed partial class GSLuminanceGrid
    {
        const float MaxCellIndex = 1.0e6f;
        readonly Vector3 m_Origin;
        readonly Bounds m_Bounds;
        readonly Dictionary<Vector3Int, Vector2> m_Voxels = new();
        internal readonly float VoxelSize;

        internal GSLuminanceGrid(Bounds playable)
        {
            m_Origin = playable.center;
            VoxelSize = Mathf.Clamp(playable.extents.magnitude * 0.05f, 0.25f, 0.5f);
            // Splats far outside the playable area cannot influence local contrast, so they are never stored.
            var bounds = playable;
            bounds.Expand(2f * Mathf.Max(playable.extents.magnitude, 4f * VoxelSize));
            m_Bounds = bounds;
        }

        internal bool TryKey(Vector3 position, out Vector3Int key)
        {
            key = default;
            if (!float.IsFinite(position.x) || !float.IsFinite(position.y) || !float.IsFinite(position.z) ||
                !m_Bounds.Contains(position))
                return false;
            Vector3 scaled = (position - m_Origin) / VoxelSize;
            if (!(Mathf.Abs(scaled.x) < MaxCellIndex && Mathf.Abs(scaled.y) < MaxCellIndex && Mathf.Abs(scaled.z) < MaxCellIndex))
                return false;
            key = Vector3Int.FloorToInt(scaled);
            return true;
        }

        internal void Accumulate(Vector3 position, float luminance, float opacity)
        {
            if (!(float.IsFinite(luminance) && luminance >= 0f && float.IsFinite(opacity) && opacity > 0f) ||
                !TryKey(position, out var key))
                return;
            opacity = Mathf.Min(opacity, 1f);
            m_Voxels.TryGetValue(key, out Vector2 sums);
            m_Voxels[key] = sums + new Vector2(luminance * opacity, opacity);
        }

        internal float ShellContrast(HashSet<Vector3Int> core, float luminance, out float peak)
        {
            var occupied = new HashSet<Vector3Int>();
            float sum = 0f;
            peak = 0f;
            foreach (var cell in core)
            for (int z = -2; z <= 2; ++z)
            for (int y = -2; y <= 2; ++y)
            for (int x = -2; x <= 2; ++x)
            {
                var key = cell + new Vector3Int(x, y, z);
                if (core.Contains(key) || !m_Voxels.TryGetValue(key, out Vector2 sums) || !occupied.Add(key))
                    continue;
                if (!(sums.y > 0f))
                    continue;
                float sample = sums.x / sums.y;
                sum += sample;
                peak = Mathf.Max(peak, sample);
            }
            return occupied.Count > 0 ? luminance / Mathf.Max(0.00001f, sum / occupied.Count) : 0f;
        }
    }

    public sealed class GSCaptureBundle
    {
        public GSProbeCubemapData[] Probes;
        public GSEmissiveSplatPoint[] EmissiveSplats;
        internal GSLuminanceGrid LuminanceGrid;
        internal GSLuminanceGrid RadianceGrid;
        public Bounds SceneBounds;
        public Bounds PlayableBounds;
        public int SourceRevisionHash;
    }

    [Serializable]
    public class GSExtractedLight
    {
        public LightType Type;
        public Vector3 Position;
        public Vector3 Direction;
        public Color LinearColor;
        public float RelativeIntensity;
        public float Range;
        public float SpotAngle;
        public float Confidence;
        public bool ClippedSource;
        public bool Accepted;
        public string Label;
        public GaussianSplatShadowRenderer.ShadowLightRole Role;
        public GaussianSplatShadowRenderer.ShadowLightBakeMode BakeMode;
        public float ShadowStrength;
    }

    public sealed class GSInferenceResult
    {
        public List<GSExtractedLight> Lights = new();
        public bool IsOutdoor;
        public float OutdoorConfidence;
        public SphericalHarmonicsL2 AmbientSH;
        public List<string> Warnings = new();
        internal GSIndoorLightInference.Diagnostics IndoorDiagnostics;
    }
}
