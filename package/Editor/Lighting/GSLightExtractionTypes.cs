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

    /// <summary>A bright SH0 sample, with source opacity and an estimated world-space scale radius.</summary>
    public struct GSEmissiveSplatPoint
    {
        public Vector3 WorldPosition;
        public Color LinearColor;
        public float Luminance;
        public float Opacity;
        public float Radius;
    }

    public sealed class GSCaptureBundle
    {
        public GSProbeCubemapData[] Probes;
        public GSEmissiveSplatPoint[] EmissiveSplats;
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
    }
}
