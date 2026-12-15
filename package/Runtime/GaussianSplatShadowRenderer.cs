// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using UnityEngine;
using UnityEngine.Experimental.Rendering; // Required for TextureHandle in some Unity versions
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.Serialization;

namespace GaussianSplatting.Runtime
{
    [ExecuteAlways]
    public class GaussianSplatShadowRenderer : MonoBehaviour
    {
        public enum ShadowSoftnessQuality { Hard = 0, Medium = 1, High = 2 }

        public enum ShadowBackendMode { StochasticDepth = 0, QuantileTransmittance = 1 }
        public enum ShadowDebugViewMode { None = 0, Depth = 1, Normal = 2, DepthVariance = 3, RawShadow = 4, DenoisedShadow = 5 }

        public enum ShadowLightRole { DynamicLit = 0, ShadowCatcher = 1 }
        public enum LightDiscoveryMode { Manual = 0, AutoSceneLights = 1 }
        public enum ShadowLightBakeMode { FullBidirectionalQtsm = 0, MeshToSplatOnly = 1 }

        [System.Serializable]
        public struct ShadowLightEntry
        {
            public Light light;
            public ShadowLightRole role;
            public ShadowLightBakeMode bakeMode;
            [Range(0f, 1f)] public float shadowStrength;
            [Min(0f), Tooltip("ShadowCatcher: scales shadows against the extracted ambient brightness. 0 keeps each shadow independent as before.")]
            public float catcherAmbientLuminance;
            public bool enabled;
            [SerializeField, HideInInspector] bool m_Initialized;

            public ShadowLightEntry(Light light)
            {
                this.light = light;
                role = ShadowLightRole.DynamicLit;
                bakeMode = ShadowLightBakeMode.FullBidirectionalQtsm;
                shadowStrength = 1f;
                catcherAmbientLuminance = 0f;
                enabled = true;
                m_Initialized = true;
            }

            internal static float Luminance(float r, float g, float b) => 0.2126f * r + 0.7152f * g + 0.0722f * b;

            internal float CatcherWeight(Color linearLight, float intensity = 1f)
            {
                // Negative selects independent shadows; zero is a weighted light with no energy.
                if (!(catcherAmbientLuminance > 0f)) return -1f;
                return Mathf.Max(0f, Luminance(linearLight.r, linearLight.g, linearLight.b) * intensity) / Mathf.Max(catcherAmbientLuminance, 1e-5f);
            }

            internal void InitializeInspectorDefaults()
            {
                if (m_Initialized) return;
                // Unity initializes a new Inspector list element as a zeroed struct.
                if (!light && role == ShadowLightRole.DynamicLit && bakeMode == ShadowLightBakeMode.FullBidirectionalQtsm &&
                    shadowStrength == 0f && !enabled)
                    this = new ShadowLightEntry(null);
                m_Initialized = true;
            }
        }

        [Header("Multi-Light Shadows")]
        public LightDiscoveryMode lightDiscoveryMode = LightDiscoveryMode.Manual;
        public List<ShadowLightEntry> shadowLights = new List<ShadowLightEntry>();
        public ShadowLightRole autoDiscoveredLightRole = ShadowLightRole.ShadowCatcher;
        public ShadowLightBakeMode autoDiscoveredBakeMode = ShadowLightBakeMode.FullBidirectionalQtsm;
        [Range(0f, 1f)] public float autoDiscoveredShadowStrength = 0.85f;
        [Min(1f)] public float directionalShadowDistance = 40f;
        [Range(0.1f, 0.9f)] public float directionalCascadeSplitRatio = 0.35f;
        [Range(0f, 0.25f)] public float directionalCascadeOverlap = 0.10f;
        [Min(1f)] public float directionalCasterDepthPadding = 30f;
        [Range(1, 18)] public int maxDirtySlicesPerFrame = 6;

        [Header("Light Settings")]
        [Tooltip("Unity point light used for shadows. Takes precedence over the light transform below.")]
        public Light pointLight;
        [FormerlySerializedAs("pointLightPosition")]
        [Tooltip("Light transform used when no Unity point light is assigned.")]
        public Transform pointLightTransform;
        [Tooltip("Use the Unity light's color, color temperature, intensity and range.")]
        public bool syncUnityLightSettings = true;

        [Range(0.0f, 2.0f), Tooltip("Brightness multiplier for unshadowed areas.")]
        public float lightBrightness = 1.0f;
        [Range(0.0f, 1.0f), Tooltip("Brightness in fully shadowed areas.")]
        public float shadowBrightness = 0.2f;

        [Tooltip("Compute lighting in linear color space.")]
        public bool useLinearLighting = true;
        [Tooltip("Attenuate brightness with distance and cut off light at the light range.")]
        public bool enableDistanceAttenuation = false;
        [Min(0.1f), Tooltip("Range used for distance attenuation when not synchronizing with the Unity light.")]
        public float lightRange = 10.0f;
        [Min(0.01f), Tooltip("Distance used to soften the brightness spike near the light.")]
        public float attenuationSoftening = 1.0f;

        [Header("Soft Shadows (PCF)")]
        [Tooltip("Shadow filter sample count: Hard uses 1, Medium uses 9, High uses 17.")]
        public ShadowSoftnessQuality shadowSoftnessQuality = ShadowSoftnessQuality.Medium;
        [Range(0.0f, 4.0f), Tooltip("Shadow filter radius in cubemap texels.")]
        public float pcfFilterRadius = 1.5f;
        [Range(0.0f, 2.0f), Tooltip("World-space texel size multiplier added to the base depth bias.")]
        public float shadowDistanceBiasScale = 0.5f;

        [Header("Shadow Map Settings")]
        public int shadowCubemapResolution = 1024;
        public float lightNearPlane = 0.5f;
        public float lightFarPlane = 100.0f;
        public float shadowBias = 0.01f;

        [Range(0.0f, 1.0f)]
        [Tooltip("Skip splats below this alpha when rendering the shadow map.")]
        public float shadowAlphaCutoff = 0.10f;

        [Tooltip("Release transient GPU buffers after a few frames once the static shadow bake settles to save VRAM.")]
        public bool releaseTransientBuffersWhenStatic = false;

        [Header("Volumetric Caster & Floater Filter")]
        [Tooltip("Quantile Transmittance stores layered splat opacity. Stochastic Depth samples a depth cubemap.")]
        public ShadowBackendMode shadowBackendMode = ShadowBackendMode.QuantileTransmittance;
        [SerializeField, HideInInspector] private int m_ShadowSettingsVersion = 0;
        [Range(0.01f, 0.9f), Tooltip("Minimum opacity for casting shadows.")]
        public float shadowMinOpacity = 0.10f;
        [Range(0.1f, 1.0f), Tooltip("Opacity at which a surface is treated as solid.")]
        public float shadowSolidOpacity = 0.85f;
        [Range(0.0f, 1.5f), Tooltip("Fraction of caster thickness that pushes shadow depth back.")]
        public float shadowBackfaceBias = 0.85f;
        [Range(0.0f, 0.5f), Tooltip("Maximum distance to push shadow depth back.")]
        public float shadowMaxBackfacePush = 0.14f;
        [Min(0.0f), Tooltip("Exclude low-density splats larger than this. 0 disables the size filter.")]
        public float shadowMaxFloaterScale = 0.75f;
        [Range(0.0f, 1.0f), Tooltip("Upper opacity limit for excluding large splats.")]
        public float shadowMaxFloaterOpacity = 0.45f;

        [Range(0.0f, 0.9f), Tooltip("Minimum splat alpha included in the camera-side depth G-buffer accumulation. Prevents tiny floating splats from occluding shadows behind them.")]
        public float receiverDepthAlphaCutoff = 0.0f;
        [Range(0.5f, 4.0f), Tooltip("Exponent for the camera-side depth G-buffer accumulation weight. Higher values make depth stick more strongly to opaque surfaces.")]
        public float receiverDepthAlphaPower = 1.0f;

        [Header("Deferred Shadow & Denoiser")]
        [Range(0.0f, 4.0f), Tooltip("Depth bias based on surface slope.")]
        public float shadowNormalBias = 1.25f;
        [Range(0.0f, 4.0f), Tooltip("Bias based on depth variance.")]
        public float shadowVarianceBias = 2.0f;
        [Tooltip("Soften shadow edges with distance from the occluder (PCSS).")]
        public bool enablePCSS = false;
        [Min(0.001f), Tooltip("Light radius used for soft shadow PCSS.")]
        public float lightRadius = 0.15f;
        [Tooltip("Reduce shadow noise using depth and normals.")]
        public bool enableDenoiser = true;
        [Range(0.002f, 0.2f), Tooltip("Depth difference allowed by the denoiser.")]
        public float denoiserDepthSigma = 0.025f;
        [Range(1.0f, 64.0f), Tooltip("Filter sensitivity to normal-direction differences.")]
        public float denoiserNormalPower = 6.0f;
        [Tooltip("Compute shadows at half resolution.")]
        public bool halfResShadow = false;

        [Header("Composition & Tint")]
        [Tooltip("Tint color of shadowed areas.")]
        public Color shadowTintColor = new Color(0.85f, 0.90f, 1.0f, 1.0f);
        [Range(0.0f, 1.0f), Tooltip("How much brightness of already-baked shadows is preserved.")]
        public float bakedShadowPreserve = 0.25f;
        [Range(0.5f, 0.99f), Tooltip("Normalized light range where shadows start to fade out.")]
        public float shadowFarFadeStart = 0.85f;

        [Header("Unity Mesh Shadows")]
        [Tooltip("Draw meshes into the shadow cubemap.")]
        public bool enableMeshShadowCasting = true;
        [Tooltip("Layers of meshes that cast shadows.")]
        public LayerMask meshShadowCasterLayers = ~0;
        [Tooltip("Optional full-screen approximation that shows splat shadows on mesh surfaces. It may also darken ambient light and other lights. To apply only to direct light, use SampleGaussianSplatOnlyPointShadow in GaussianShadowCommon.hlsl.")]
        public bool enableMeshShadowReceiving = false;
        [Range(0.0f, 1.0f), Tooltip("Strength of shadows received by meshes.")]
        public float meshShadowStrength = 0.75f;

        [Header("Contact Shadows (QTSM ShadowCatcher)")]
        [Tooltip("Meshes near the floor such as feet or props. Processed before sole markers; both lists combine to a maximum of 4.")]
        public MeshRenderer[] contactShadowCasters = System.Array.Empty<MeshRenderer>();
        [Tooltip("Place an empty Transform at the center of a skinned mesh sole. X is width and Z is length. Combines with mesh entries to a maximum of 4.")]
        public Transform[] contactShadowSoles = System.Array.Empty<Transform>();
        [Tooltip("Collider layers used to detect ground contact. Exclude characters and props themselves.")]
        public LayerMask contactShadowLayers = ~0;
        [Range(0f, 1f)] public float contactShadowStrength = 0.95f;

        [Header("Shader Reference")]
        public Shader shadowCasterShader;
        [Tooltip("Shader used to compute and filter the shadow mask.")]
        public Shader deferredShadowShader;
        public Shader meshShadowCasterShader;

        public ComputeShader shadowUtilitiesOverride;
        public ComputeShader quantileShadowOverride;

        private Shader ResolveShadowCasterShader() => shadowCasterShader ? shadowCasterShader : GaussianSplatRenderingOptions.instance.shaderShadowCasterSplat;
        private Shader ResolveDeferredShadowShader() => deferredShadowShader ? deferredShadowShader : GaussianSplatRenderingOptions.instance.shaderDeferredShadow;
        private Shader ResolveMeshShadowCasterShader() => meshShadowCasterShader ? meshShadowCasterShader : GaussianSplatRenderingOptions.instance.shaderShadowCasterMesh;
        internal bool HasValidShadowCasterSetup => HasShadowCasterSetup(EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance);
        bool HasShadowCasterSetup(bool quantile) => quantile ? m_QuantileShadowCS != null : ResolveShadowCasterShader() && EnsureShadowCompute();
        internal bool HasValidDeferredShadowSetup => ResolveDeferredShadowShader() != null;

        [Header("Debugging")]
        [Tooltip("Shadow intermediate result displayed on screen.")]
        public ShadowDebugViewMode debugViewMode = ShadowDebugViewMode.None;
        [Tooltip("Force cubemap rendering every frame for debugging (costs performance).")]
        public bool forceCubemapRenderForDebug = false;
        [Tooltip("Show light position, near/far cubemap bounds and attenuation range gizmos in the Scene view.")]
        public bool showShadowGizmos = true;

        private RenderTexture m_ShadowCubemapRT; // URP 경로에서 재사용할 큐브맵 RT
        private RenderTexture m_SplatOnlyShadowCubemapRT;
        private Material m_MeshShadowCasterMaterial;
        private readonly List<Renderer> m_MeshCasterScratch = new();
        private readonly List<Material> m_MeshMaterialScratch = new();
        private readonly Dictionary<int, CasterHashCacheEntry> m_CasterHashCache = new();
        private int m_CasterHashFrame = -1;

        struct CasterHashCacheEntry
        {
            public Renderer Renderer;
            public int MeshId, MaterialHash, PoseHash;
            public bool UntrackedDynamic;
        }
        private readonly List<SkinnedMeshRenderer> m_DeadSkinnedCasters = new();
        private readonly Dictionary<SkinnedMeshRenderer, (Mesh Mesh, Transform[] Bones)> m_SkinnedBones = new();
        private int m_MeshCasterHash, m_PreviousMeshCasterHash, m_BakeVersion;
        private bool m_HasUntrackedDynamicMeshCasters;
        private MaterialPropertyBlock m_CasterMpbScratch;
        private bool m_ShadowMapValid;
        private Material m_DeferredShadowMaterial;
        private Material m_ShadowCasterMaterial;
        private bool m_LoggedMissingShadowCasterShader;
        readonly List<GaussianSplatRenderer> m_SplatRenderersScratch = new();
        readonly List<(int id, int count, GraphicsBuffer pos, GraphicsBuffer other, float scale, float opacity)> m_PreviousGeometry = new();
        readonly List<Matrix4x4> m_PreviousMatrices = new();
        int m_TotalSplats;
        string m_BufferError;
        const int kLightViewDataStride = 52;
        const int kSharedLightDataStride = 44;
        const int kIdleFramesBeforeRelease = 4;
        private bool m_SharedDataDirty = true;
        private bool m_LightDirty = true;
        private int m_IdleFramesSinceBake;
        private int m_LastShadowFrame;

        internal bool HasValidSplatSources
        {
            get
            {
                GaussianSplatRenderSystem.instance.GatherAllValidSplatRenderers(m_SplatRenderersScratch);
                return m_SplatRenderersScratch.Count > 0;
            }
        }

        bool CanAllocateShadowBuffers(bool quantile)
        {
            long total = 0;
            string error = null;
            var cs = quantile ? m_QuantileShadowCS : m_SplatUtilitiesCS;
            cs.GetKernelThreadGroupSizes(quantile ? m_QtsmSharedKernel : m_SharedKernel, out uint sharedGroupSize, out _, out _);
            cs.GetKernelThreadGroupSizes(quantile ? m_QtsmProjectAndCountKernel : m_ViewKernel, out uint viewGroupSize, out _, out _);
            foreach (var gs in m_SplatRenderersScratch)
            {
                total += gs.splatCount;
                if (gs.splatCount > 65535L * System.Math.Min(sharedGroupSize, viewGroupSize))
                    error = $"Cannot render shadows for '{gs.name}': splat count exceeds the compute dispatch limit.";
            }
            if (quantile && total > 65535L * kQtsmGroupSize)
                error = "QTSM projected splat count exceeds the compute dispatch limit.";
            if (total > int.MaxValue || total * (quantile ? kQtsmProjectedSplatStride : kLightViewDataStride) > SystemInfo.maxGraphicsBufferSize)
                error = $"Cannot render shadows for {total:N0} splats: the light view buffer exceeds the device limit.";
            if (error != null && error != m_BufferError)
                Debug.LogError(error, this);
            m_BufferError = error;
            if (error != null) return false;
            m_TotalSplats = (int)total;
            return true;
        }

        internal bool IsMultiLightActive => EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance &&
            (lightDiscoveryMode == LightDiscoveryMode.AutoSceneLights || (shadowLights != null && shadowLights.Count > 0));

        internal GraphicsFormat ShadowMaskFormat => IsMultiLightActive ? GraphicsFormat.R16G16B16A16_SFloat : GraphicsFormat.R16_SFloat;

        internal bool HasValidLightSource
        {
            get
            {
                if (!IsMultiLightActive) return HasValidLegacyLightSource;
                if (lightDiscoveryMode == LightDiscoveryMode.AutoSceneLights)
                {
                    foreach (var light in GetSceneLights())
                        if (IsSupportedLight(light) && light.shadows != LightShadows.None && light.intensity > 0f)
                            return true;
                }
                else
                {
                    foreach (var entry in shadowLights)
                        if (entry.enabled && IsSupportedLight(entry.light))
                            return true;
                }
                return false;
            }
        }

        private bool HasValidLegacyLightSource => pointLight != null
            ? (pointLight.isActiveAndEnabled && pointLight.type == LightType.Point)
            : pointLightTransform != null;
        private Transform EffectiveLightTransform => pointLight != null ? pointLight.transform : pointLightTransform;

        // 이전 상태 저장 변수들
        private Vector3 m_PreviousLightPosition;
        private int m_PreviousResolution;
        private ShadowBackendMode m_PreviousBackend;
        private float m_PreviousNear;
        private float m_PreviousFar;
        private float m_PreviousAlpha;
        int m_PreviousSplatCount;

        Vector4 FloaterParams => new Vector4(shadowMinOpacity, shadowMaxFloaterScale, shadowMaxFloaterOpacity, 0f);
        Vector4 CasterParams => new Vector4(shadowMinOpacity, shadowSolidOpacity, shadowBackfaceBias, shadowMaxBackfacePush);
        Vector4 m_PreviousFloaterParams, m_PreviousCasterParams;
        bool m_PreviousMeshCasting;
        LayerMask m_PreviousCasterLayers;

        // Shader Property IDs
        // 컴퓨트 셰이더 및 섀도우 캐스터 셰이더용 ID
        private static readonly int s_LightMVPMatrixID = Shader.PropertyToID("_LightMVPMatrix");
        private static readonly int s_LightObjectMaxScaleID = Shader.PropertyToID("_LightObjectMaxScale");
        private static readonly int s_LightIndirectArgsID = Shader.PropertyToID("_LightIndirectArgs");
        private static readonly int s_LightModelViewMatrixID = Shader.PropertyToID("_LightModelViewMatrix");
        private static readonly int s_LightProjMatrixID = Shader.PropertyToID("_LightProjMatrix");
        private static readonly int s_LightScreenParamsID_Shadow = Shader.PropertyToID("_LightScreenParams"); // 섀도우캐스터용
        private static readonly int s_LightSplatViewDataOutputID = Shader.PropertyToID("_LightSplatViewDataOutput");
        private static readonly int s_SharedLightDataInputID = Shader.PropertyToID("_SharedLightDataInput");
        private static readonly int s_SharedLightDataOutputID = Shader.PropertyToID("_SharedLightDataOutput");

        private static readonly int s_ShadowAlphaCutoffID = Shader.PropertyToID("_ShadowAlphaCutoff");

        // 주 스플랫 셰이더에 전달할 광원 파라미터 ID
        private static readonly int s_PointLightPositionID_Main = Shader.PropertyToID("_PointLightPosition");
        private static readonly int s_ShadowBiasID_Main = Shader.PropertyToID("_GSShadowBias");
        private static readonly int s_LightFarPlaneID_Main = Shader.PropertyToID("_LightFarPlaneGS");
        private static readonly int s_LightNearPlaneID_Main = Shader.PropertyToID("_LightNearPlaneGS");

        private static readonly int s_LightZBufferParamsID_Main = Shader.PropertyToID("_LightZBufferParams");

        private static readonly int s_LightBrightnessID_Main = Shader.PropertyToID("_LightBrightness");
        private static readonly int s_ShadowBrightnessID_Main = Shader.PropertyToID("_ShadowBrightness");
        private static readonly int s_ShadowPcfParamsID_Main = Shader.PropertyToID("_ShadowPcfParams");
        private static readonly int s_PointLightColorID_Main = Shader.PropertyToID("_PointLightColor");
        private static readonly int s_PointLightAttenParamsID_Main = Shader.PropertyToID("_PointLightAttenParams");

        private static readonly int s_ShadowFloaterParamsID = Shader.PropertyToID("_ShadowFloaterParams");
        private static readonly int s_ShadowMinOpacityID = Shader.PropertyToID("_ShadowMinOpacity");
        private static readonly int s_ShadowCasterParamsID = Shader.PropertyToID("_ShadowCasterParams");
        private static readonly int s_GSDepthFilterParamsID = Shader.PropertyToID("_GSDepthFilterParams");
        private static readonly int s_ShadowReceiverParamsID = Shader.PropertyToID("_ShadowReceiverParams");
        private static readonly int s_ShadowTintColorID = Shader.PropertyToID("_ShadowTintColor");
        private static readonly int s_GaussianDepthRTID = Shader.PropertyToID("_GaussianDepthRT");
        internal static readonly int CompositeViewportId = Shader.PropertyToID("_GSCompositeViewport");
        private static readonly int s_GSDepthRTScaleID = Shader.PropertyToID("_GSDepthRTScale");
        private static readonly int s_GSShadowMaskScaleID = Shader.PropertyToID("_GSShadowMaskScale");
        private static readonly int s_GSCameraInvProjID = Shader.PropertyToID("_GSCameraInvProj");
        private static readonly int s_GSCameraToWorldID = Shader.PropertyToID("_GSCameraToWorld");
        private static readonly int s_GSCameraInvVPID = Shader.PropertyToID("_GSCameraInvVP");
        private static readonly int s_GSSceneDepthInvProjID = Shader.PropertyToID("_GSSceneDepthInvProj");
        private static readonly int s_GSSceneDepthInvVPID = Shader.PropertyToID("_GSSceneDepthInvVP");
        private static readonly int s_CutoutMapID = Shader.PropertyToID("_GSCutoutMap");
        private static readonly int s_CutoutMapSTID = Shader.PropertyToID("_GSCutoutMap_ST");
        private static readonly int s_CutoutParamsID = Shader.PropertyToID("_GSCutoutParams");
        private static readonly (string Map, string ST)[] s_CutoutMaps =
        {
            ("_BaseMap", "_BaseMap_ST"), ("_BaseColorMap", "_BaseColorMap_ST"), ("_MainTex", "_MainTex_ST")
        };
        private static readonly int s_GSCameraPosID = Shader.PropertyToID("_GSCameraPos");
        static readonly int s_GSContactsID = Shader.PropertyToID("_GSContacts");
        static readonly int s_GSContactParamsID = Shader.PropertyToID("_GSContactParams");
        private static readonly int s_GSShadowDenoiseParamsID = Shader.PropertyToID("_GSShadowDenoiseParams");
        private static readonly int s_GSDebugViewModeID = Shader.PropertyToID("_GSDebugViewMode");
        private static readonly int s_GSShadowSourceRTID = Shader.PropertyToID("_GSShadowSourceRT");
        private static readonly int s_ShadowMaskRTID = Shader.PropertyToID("_ShadowMaskRT");

        private ComputeShader m_SplatUtilitiesCS;
        private GraphicsBuffer m_LightViewDataBuffer;
        private GraphicsBuffer m_SharedLightDataBuffer;
        private GraphicsBuffer m_LightIndirectArgsBuffer;
        private MaterialPropertyBlock m_ShadowMpb;
        int m_ResetKernel, m_ViewKernel, m_SharedKernel;

        // 프로파일러 마커
        internal static readonly ProfilerMarker s_ProfCalcSharedData = new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.CalcSharedData", MarkerFlags.SampleGPU);
        private static readonly ProfilerMarker[] s_ProfDrawFaceMarkers = new ProfilerMarker[6]
        {
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_PX", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_NX", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_PY", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_NY", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_PZ", MarkerFlags.SampleGPU),
            new ProfilerMarker(ProfilerCategory.Render, "GaussianShadow.DrawFace_NZ", MarkerFlags.SampleGPU)
        };

        bool EnsureShadowCompute()
        {
            var cs = shadowUtilitiesOverride ? shadowUtilitiesOverride : GaussianSplatRenderingOptions.instance.csShadowUtilities;
            if (!cs || !SystemInfo.supportsComputeShaders) return false;
            if (m_SplatUtilitiesCS == cs) return true;
            m_SplatUtilitiesCS = null;
            if (!TryFindSupportedKernel(cs, "CSResetLightIndirectArgs", out m_ResetKernel) ||
                !TryFindSupportedKernel(cs, "CSCalcLightViewData", out m_ViewKernel) ||
                !TryFindSupportedKernel(cs, "CSCalcSharedLightData", out m_SharedKernel))
                return false;
            m_SplatUtilitiesCS = cs;
            MarkShadowsDirty();
            return true;
        }

        static bool TryFindSupportedKernel(ComputeShader cs, string name, out int kernel)
        {
            kernel = cs.HasKernel(name) ? cs.FindKernel(name) : -1;
            return kernel >= 0 && cs.IsSupported(kernel);
        }

        void MigrateShadowSettings()
        {
            if (m_ShadowSettingsVersion < 2)
            {
                shadowBackendMode = ShadowBackendMode.QuantileTransmittance;
                if (Mathf.Approximately(receiverDepthAlphaCutoff, 0.18f) && Mathf.Approximately(receiverDepthAlphaPower, 1.5f))
                {
                    receiverDepthAlphaCutoff = 0f;
                    receiverDepthAlphaPower = 1f;
                }
                if (Mathf.Approximately(denoiserNormalPower, 16f)) denoiserNormalPower = 6f;
            }
            if (m_ShadowSettingsVersion < 3)
            {
                if (shadowBias == 0.005f) shadowBias = 0.01f;
                if (shadowBackfaceBias == 0.6f) shadowBackfaceBias = 0.85f;
                if (shadowMaxBackfacePush == 0.08f) shadowMaxBackfacePush = 0.14f;
                if (shadowVarianceBias == 1.5f) shadowVarianceBias = 2.0f;
                m_ShadowSettingsVersion = 3;
            }
        }

        void OnEnable()
        {
            MigrateShadowSettings();
            if (!pointLight && !pointLightTransform && TryGetComponent<Light>(out var light) && light.type == LightType.Point)
                pointLight = light;
            MarkShadowsDirty();
            GaussianSplatRenderSystem.instance.RegisterShadowRenderer(this);
        }

        void OnDisable()
        {
            GaussianSplatRenderSystem.instance.UnregisterShadowRenderer(this);
            CleanupResources();
        }

        public void MarkShadowsDirty()
        {
            m_SharedDataDirty = true;
            m_LightDirty = true;
            m_SkinnedBones.Clear();
        }

        void OnValidate()
        {
            MigrateShadowSettings();
            if (shadowCubemapResolution < 16) shadowCubemapResolution = 16;
            lightNearPlane = Mathf.Max(0.01f, lightNearPlane);
            if (lightFarPlane <= lightNearPlane) lightFarPlane = lightNearPlane + 0.1f;
            pcfFilterRadius = Mathf.Clamp(pcfFilterRadius, 0.0f, 4.0f);
            shadowDistanceBiasScale = Mathf.Clamp(shadowDistanceBiasScale, 0.0f, 2.0f);
            lightRange = Mathf.Max(0.1f, lightRange);
            attenuationSoftening = Mathf.Max(0.01f, attenuationSoftening);
            shadowMinOpacity = Mathf.Clamp(shadowMinOpacity, 0.01f, 0.9f);
            shadowAlphaCutoff = Mathf.Clamp(shadowAlphaCutoff, 0.004f, 0.99f);
            shadowSolidOpacity = Mathf.Clamp(shadowSolidOpacity, 0.1f, 1.0f);
            shadowBackfaceBias = Mathf.Clamp(shadowBackfaceBias, 0.0f, 1.5f);
            shadowMaxBackfacePush = Mathf.Clamp(shadowMaxBackfacePush, 0.0f, 0.5f);
            shadowMaxFloaterScale = Mathf.Max(0.0f, shadowMaxFloaterScale);
            shadowMaxFloaterOpacity = Mathf.Clamp(shadowMaxFloaterOpacity, 0.0f, 1.0f);
            shadowNormalBias = Mathf.Clamp(shadowNormalBias, 0.0f, 4.0f);
            shadowVarianceBias = Mathf.Clamp(shadowVarianceBias, 0.0f, 4.0f);
            lightRadius = Mathf.Max(0.001f, lightRadius);
            denoiserDepthSigma = Mathf.Clamp(denoiserDepthSigma, 0.002f, 0.2f);
            denoiserNormalPower = Mathf.Clamp(denoiserNormalPower, 1.0f, 64.0f);
            bakedShadowPreserve = Mathf.Clamp(bakedShadowPreserve, 0.0f, 1.0f);
            shadowFarFadeStart = Mathf.Clamp(shadowFarFadeStart, 0.5f, 0.99f);
            meshShadowStrength = Mathf.Clamp(meshShadowStrength, 0.0f, 1.0f);
            if (shadowLights != null)
            {
                for (int i = 0; i < shadowLights.Count; i++)
                {
                    var entry = shadowLights[i];
                    entry.InitializeInspectorDefaults();
                    shadowLights[i] = entry;
                }
            }
            if (pointLight != null && pointLight.type != LightType.Point)
                Debug.LogWarning($"[{nameof(GaussianSplatShadowRenderer)}] pointLight must be of type Point (current: {pointLight.type}).", this);
        }

        private float GetEffectiveNearPlane() => Mathf.Max(0.01f, lightNearPlane);

        private float GetEffectiveFarPlane()
        {
            float rawFar = pointLight != null && syncUnityLightSettings ? pointLight.range : lightFarPlane;
            return Mathf.Max(GetEffectiveNearPlane() + 0.01f, rawFar);
        }

        private float GetEffectiveAttenuationRange()
        {
            float rawRange = pointLight != null && syncUnityLightSettings ? pointLight.range : lightRange;
            return Mathf.Max(GetEffectiveNearPlane() + 0.01f, rawRange);
        }

        internal bool IsRenderNeeded()
        {
            // Multi-light dirtiness is evaluated with the reference camera during the bake.
            if (IsMultiLightActive) return HasValidLightSource && HasValidSplatSources;
            bool quantile = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance;
            if (!HasValidLightSource || !HasValidSplatSources || !HasShadowCasterSetup(quantile) || !CanAllocateShadowBuffers(quantile))
            {
                m_ShadowMapValid = false;
                return false;
            }
            m_LightDirty |= HasLightViewChanged();
            return m_LightDirty || !HasValidShadowMap || forceCubemapRenderForDebug ||
                (enableMeshShadowCasting && m_HasUntrackedDynamicMeshCasters);
        }

        public RenderTextureDescriptor GetShadowFaceDescriptor()
        {
            var desc = new RenderTextureDescriptor(shadowCubemapResolution, shadowCubemapResolution)
            {
                graphicsFormat = GraphicsFormat.None, // 컬러 버퍼 없음
                depthStencilFormat = GraphicsFormat.D32_SFloat, // 32비트 부동소수점 뎁스
                dimension = TextureDimension.Cube,
                autoGenerateMips = false,
                useMipMap = false,
                msaaSamples = 1,
                memoryless = RenderTextureMemoryless.None,
                shadowSamplingMode = ShadowSamplingMode.None // 개별 2D 뎁스 RT는 보통 이 설정
            };
            return desc;
        }

        void DispatchSharedDataKernel(CommandBuffer cmd, bool quantile)
        {
            cmd.BeginSample(s_ProfCalcSharedData);

            var cs = quantile ? m_QuantileShadowCS : m_SplatUtilitiesCS;
            int kernel = quantile ? m_QtsmSharedKernel : m_SharedKernel;
            cs.GetKernelThreadGroupSizes(kernel, out uint groupSize, out _, out _);
            cmd.SetComputeBufferParam(cs, kernel, s_SharedLightDataOutputID, m_SharedLightDataBuffer);
            cmd.SetComputeVectorParam(cs, s_ShadowFloaterParamsID, FloaterParams);
            int offset = 0;
            foreach (var gs in m_SplatRenderersScratch)
            {
                gs.SetShadowGeometryOnCS(cmd, cs, kernel);
                cmd.SetComputeIntParam(cs, GaussianSplatRenderer.Props.SplatOffset, offset);
                cmd.SetComputeFloatParam(cs, GaussianSplatRenderer.Props.SplatScale, gs.m_SplatScale);
                cmd.SetComputeFloatParam(cs, GaussianSplatRenderer.Props.SplatOpacityScale, gs.m_OpacityScale);
                cmd.DispatchCompute(cs, kernel, (gs.splatCount - 1) / (int)groupSize + 1, 1, 1);
                offset += gs.splatCount;
            }
            cmd.EndSample(s_ProfCalcSharedData);
        }

        // URP Feature가 호출: 큐브맵 6개 면에 깊이 렌더링 명령 기록
        internal Matrix4x4 GetLightViewMatrix(CubemapFace face) => GetLightViewMatrixForFace(face);

        internal Matrix4x4 GetLightProjectionMatrix() =>
            GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(90f, 1.0f, GetEffectiveNearPlane(), GetEffectiveFarPlane()), true);

        public void RenderShadowFacesURP(CommandBuffer cmd, RenderTexture shadowCubemap) =>
            RenderShadowFaces(cmd, shadowCubemap, drawMeshCasters: false);

        internal bool EnsureAndBakeShadowMap(CommandBuffer cmd, bool drawMeshCasters, bool restoreInvertCulling,
            System.Action beforeBake = null, System.Action afterBake = null, Camera referenceCamera = null)
        {
            if (IsMultiLightActive)
                return EnsureAndBakeMultiLight(cmd, drawMeshCasters, restoreInvertCulling, beforeBake, afterBake, referenceCamera);
            if (m_BakedMultiLight)
            {
                ReleaseQtsmResources();
                m_BakedMultiLight = false;
                m_ShadowMapValid = false;
                MarkShadowsDirty();
            }
            if (!IsRenderNeeded())
            {
                TickStaticBufferRelease();
                return HasValidShadowMap;
            }

            bool quantile = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance;
            if (quantile && m_ShadowCubemapRT)
            {
                CleanupShadowCubemap();
                CleanupTransientBuffers();
            }
            if (!quantile) ReleaseQtsmResources();
            var cubemap = quantile ? null : GetOrCreateShadowCubemap();
            if (!quantile && !cubemap) return false;
            beforeBake?.Invoke();
            try
            {
                RenderShadowFaces(cmd, cubemap, drawMeshCasters, restoreInvertCulling, quantile);
            }
            finally
            {
                afterBake?.Invoke();
            }
            return HasValidShadowMap;
        }

        // Single entry point for every render pipeline: bake (when dirty), then bind and publish the global shadow parameters.
        internal bool BakeBindAndApplyShadowMap(CommandBuffer cmd, bool drawMeshCasters, bool restoreInvertCulling,
            bool normalizePhysicalIntensity, System.Action beforeBake = null, System.Action afterBake = null, Camera referenceCamera = null)
        {
            bool valid = EnsureAndBakeShadowMap(cmd, drawMeshCasters, restoreInvertCulling, beforeBake, afterBake, referenceCamera);
            if (!valid)
                return false;
            BindShadowMaps(cmd);
            SetGlobalShadowParameters(cmd, normalizePhysicalIntensity);
            return true;
        }

        private void RenderShadowFaces(CommandBuffer cmd, RenderTexture shadowCubemap, bool drawMeshCasters,
            bool restoreInvertCulling = false, bool quantile = false)
        {
            if (IsMultiLightActive) return;
            bool wasValid = HasValidShadowMap;
            m_ShadowMapValid = false;
            if (!HasValidLegacyLightSource || !HasValidSplatSources || !HasShadowCasterSetup(quantile) || !CanAllocateShadowBuffers(quantile)) return;
            m_SharedDataDirty |= quantile != (m_PreviousBackend == ShadowBackendMode.QuantileTransmittance) || HasSharedDataChanged();
            EnsureGpuResourcesForCompute(quantile);
            if (m_SharedLightDataBuffer == null || !m_SharedLightDataBuffer.IsValid() ||
                (!quantile && (m_LightViewDataBuffer == null || !m_LightViewDataBuffer.IsValid() ||
                    m_LightIndirectArgsBuffer == null || !m_LightIndirectArgsBuffer.IsValid())))
            {
                Debug.LogError("Could not allocate shadow compute buffers.", this);
                return;
            }
            if (m_SharedDataDirty) DispatchSharedDataKernel(cmd, quantile);

            float far = GetEffectiveFarPlane();
            bool castMeshes = drawMeshCasters && enableMeshShadowCasting;
            if (castMeshes)
                CollectLightMeshCasters(EffectiveLightTransform.position, far, out m_MeshCasterHash);
            // An untracked caster can require a refresh even when all tracked inputs are unchanged.
            bool updateBakeVersion = !castMeshes || !m_HasUntrackedDynamicMeshCasters || !wasValid ||
                m_LightDirty || m_SharedDataDirty || forceCubemapRenderForDebug || m_MeshCasterHash != m_PreviousMeshCasterHash;
            bool hasMeshCasters = castMeshes && m_MeshCasterScratch.Count > 0;
            if (quantile)
            {
                if (!BakeQuantileFaces(cmd, hasMeshCasters)) return;
            }
            else if (!shadowCubemap || !BakeStochasticFaces(cmd, shadowCubemap, hasMeshCasters)) return;

            if (quantile ? m_QtsmHasMeshDepth : hasMeshCasters) DrawMeshFaces(cmd, shadowCubemap, quantile, restoreInvertCulling);
            m_SharedDataDirty = false;
            m_LightDirty = false;
            m_ShadowMapValid = quantile || (shadowCubemap == m_ShadowCubemapRT && EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth);
            if (updateBakeVersion)
                m_BakeVersion++;
            m_IdleFramesSinceBake = 0;
            m_LastShadowFrame = Time.renderedFrameCount;
            UpdatePreviousSettings(castMeshes);
        }

        const int kMaxShadowLights = 7;
        const int kMaxLightSlots = 8;
        const int kMaxProjSlices = 8;

        static readonly int s_GSMultiLightModeID = Shader.PropertyToID("_GSMultiLightMode");
        static readonly int s_GSMultiLightCountID = Shader.PropertyToID("_GSMultiLightCount");
        static readonly int s_GSLightPosTypeID = Shader.PropertyToID("_GSLightPosType");
        static readonly int s_GSLightDirSpotID = Shader.PropertyToID("_GSLightDirSpot");
        static readonly int s_GSLightColorStrengthID = Shader.PropertyToID("_GSLightColorStrength");
        static readonly int s_GSLightAttenParamsID = Shader.PropertyToID("_GSLightAttenParams");
        static readonly int s_GSLightSliceInfoID = Shader.PropertyToID("_GSLightSliceInfo");
        static readonly int s_GSLightNearFarBiasID = Shader.PropertyToID("_GSLightNearFarBias");
        static readonly int s_GSProjSliceViewID = Shader.PropertyToID("_GSProjSliceView");
        static readonly int s_GSProjSliceVPID = Shader.PropertyToID("_GSProjSliceVP");
        static readonly int s_GSProjSliceDepthRangeID = Shader.PropertyToID("_GSProjSliceDepthRange");
        static readonly int s_GSDirRefCamPosID = Shader.PropertyToID("_GSDirRefCamPos");
        static readonly int s_GSDirRefCamForwardID = Shader.PropertyToID("_GSDirRefCamForward");
        static readonly int s_QtsmLinearDepthEncodingID = Shader.PropertyToID("_QtsmLinearDepthEncoding");
        static readonly int s_QtsmBlockSumsID = Shader.PropertyToID("_QtsmBlockSums");
        static readonly int s_QtsmCountersID = Shader.PropertyToID("_QtsmCounters");
        static readonly int s_QtsmCrossingsOutID = Shader.PropertyToID("_QtsmCrossingsOut");
        static readonly int s_QtsmFaceIndexID = Shader.PropertyToID("_QtsmFaceIndex");
        static readonly int s_QtsmMaxFaceRefsID = Shader.PropertyToID("_QtsmMaxFaceRefs");
        static readonly int s_QtsmMaxProjectedSplatsID = Shader.PropertyToID("_QtsmMaxProjectedSplats");
        static readonly int s_QtsmMaxSplatsPerTileID = Shader.PropertyToID("_QtsmMaxSplatsPerTile");
        static readonly int s_QtsmMaxWideSplatsID = Shader.PropertyToID("_QtsmMaxWideSplats");
        static readonly int s_QtsmMetaOutID = Shader.PropertyToID("_QtsmMetaOut");
        static readonly int s_QtsmNumBlocksID = Shader.PropertyToID("_QtsmNumBlocks");
        static readonly int s_QtsmNumTilesID = Shader.PropertyToID("_QtsmNumTiles");
        static readonly int s_QtsmProjectedSplatsID = Shader.PropertyToID("_QtsmProjectedSplats");
        static readonly int s_QtsmTileCountsID = Shader.PropertyToID("_QtsmTileCounts");
        static readonly int s_QtsmTileCursorsID = Shader.PropertyToID("_QtsmTileCursors");
        static readonly int s_QtsmTileOffsetsID = Shader.PropertyToID("_QtsmTileOffsets");
        static readonly int s_QtsmTileSplatIdsID = Shader.PropertyToID("_QtsmTileSplatIds");
        static readonly int s_QtsmTilesXID = Shader.PropertyToID("_QtsmTilesX");
        static readonly int s_QtsmTilesYID = Shader.PropertyToID("_QtsmTilesY");
        static readonly int s_QtsmWideSplatIdsID = Shader.PropertyToID("_QtsmWideSplatIds");

        readonly Vector4[] m_LightPosType = new Vector4[kMaxLightSlots];
        readonly Vector4[] m_LightDirSpot = new Vector4[kMaxLightSlots];
        readonly Vector4[] m_LightColorStrength = new Vector4[kMaxLightSlots];
        readonly Vector4[] m_LightAttenParams = new Vector4[kMaxLightSlots];
        readonly Vector4[] m_LightSliceInfo = new Vector4[kMaxLightSlots];
        readonly Vector4[] m_LightNearFarBias = new Vector4[kMaxLightSlots];
        readonly Matrix4x4[] m_ProjSliceView = new Matrix4x4[kMaxProjSlices];
        readonly Matrix4x4[] m_ProjSliceVP = new Matrix4x4[kMaxProjSlices];
        readonly Vector4[] m_ProjSliceDepthRange = new Vector4[kMaxProjSlices];
        Camera[] m_ReferenceCameras = System.Array.Empty<Camera>();

        readonly struct ShadowProjection
        {
            public readonly Matrix4x4 View, RawProjection;
            public readonly float Near, Far, WorldTexelSize;
            public bool IsOrthographic => RawProjection.m33 == 1f;

            public ShadowProjection(Matrix4x4 view, Matrix4x4 rawProjection, float near, float far, float worldTexelSize = 0f)
            {
                View = view;
                RawProjection = rawProjection;
                Near = near;
                Far = far;
                WorldTexelSize = worldTexelSize;
            }

            public bool Matches(ShadowProjection other) => View.Equals(other.View) &&
                RawProjection.Equals(other.RawProjection) && Near == other.Near && Far == other.Far;
        }

        struct MultiLightFit
        {
            public Vector3 Position, Forward;
            public ShadowProjection First, Second;
            public Vector4 RefCameraPosition, RefCameraForward;
            public float CascadeOverlap;

            public bool Matches(in MultiLightFit other) =>
                Position.Equals(other.Position) && Forward.Equals(other.Forward) &&
                First.Matches(other.First) && Second.Matches(other.Second) &&
                RefCameraPosition.w == other.RefCameraPosition.w &&
                RefCameraForward.w == other.RefCameraForward.w && CascadeOverlap == other.CascadeOverlap;
        }

        struct MultiLightState
        {
            public ShadowLightEntry Entry;
            public LightType Type;
            public int LightId, QtsmBase, MeshBase, ProjBase, SliceCount;
            public int QtsmSlicesRemaining, MeshHash, PublishedVersion, DirectionalFitFrame;
            public bool MeshValid, QtsmPublished, QtsmDirty;
            public MultiLightFit PublishedFit, PendingFit, DesiredFit;

            public bool Published => QtsmBase >= 0 ? QtsmPublished : MeshValid;
            public bool StagingInProgress => QtsmPublished && QtsmSlicesRemaining > 0;

            public ShadowProjection GetSlice(int slice, in MultiLightFit fit)
            {
                if (Type == LightType.Point)
                    return new ShadowProjection(GetLightViewMatrixForFace((CubemapFace)slice, fit.Position), fit.First.RawProjection,
                        fit.First.Near, fit.First.Far);
                return slice == 0 ? fit.First : fit.Second;
            }
        }

        MultiLightState[] m_MultiLights = new MultiLightState[kMaxShadowLights];
        MultiLightState[] m_PreviousMultiLights = new MultiLightState[kMaxShadowLights];
        readonly List<RenderTexture> m_RetiredQtsmTextures = new();
        readonly List<ShadowLightEntry> m_AdmittedLights = new(kMaxShadowLights);
        readonly List<(Light Light, float DistanceSquared)> m_AutoLightCandidates = new();
        readonly Vector3[] m_CascadeCorners = new Vector3[16];
        readonly int[] m_MultiLightBakeOrder = new int[kMaxShadowLights];
        Light[] m_SceneLights;
        Renderer[] m_SceneMeshRenderers;
        int m_SceneLightFrame = -1, m_SceneMeshFrame = -1, m_AutoAdmissionFrame = -1;
        int m_StagingLightId, m_RetiredQtsmFrame = -1;
        int m_MultiLightCount, m_MultiResolution, m_MultiQtsmSlices, m_MultiMeshSlices;
        int m_MultiBakeFrame = -1, m_MultiBakedSlices, m_NextMultiLight;
        bool m_BakedMultiLight;
        uint m_QtsmProjectGroupSize;

        Light[] GetSceneLights()
        {
            int frame = Time.renderedFrameCount;
            if (m_SceneLights == null || m_SceneLightFrame != frame)
            {
                m_SceneLights = Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
                m_SceneLightFrame = frame;
            }
            return m_SceneLights;
        }

        static bool IsSupportedLight(Light light) =>
            light && light.isActiveAndEnabled && light.type is LightType.Point or LightType.Spot or LightType.Directional;

        void AdmitMultiLights(Camera camera)
        {
            int frame = Time.renderedFrameCount;
            if (lightDiscoveryMode == LightDiscoveryMode.AutoSceneLights && m_AutoAdmissionFrame == frame)
            {
                m_AdmittedLights.RemoveAll(static entry => !entry.light);
                return;
            }

            m_AdmittedLights.Clear();
            int points = 0, spots = 0, directionals = 0;
            if (lightDiscoveryMode == LightDiscoveryMode.Manual)
            {
                m_AutoAdmissionFrame = -1;
                foreach (var entry in shadowLights)
                    AdmitLight(entry, camera, ref points, ref spots, ref directionals);
                return;
            }

            Vector3 cameraPosition = camera ? camera.transform.position : transform.position;
            m_AutoLightCandidates.Clear();
            foreach (var light in GetSceneLights())
            {
                if (!IsSupportedLight(light) || light.shadows == LightShadows.None || light.intensity <= 0f) continue;
                float distance = light.type == LightType.Directional ? -1f : (light.transform.position - cameraPosition).sqrMagnitude;
                m_AutoLightCandidates.Add((light, distance));
            }
            m_AutoLightCandidates.Sort(static (a, b) =>
            {
                int byDistance = a.DistanceSquared.CompareTo(b.DistanceSquared);
                return byDistance != 0 ? byDistance : a.Light.GetInstanceID().CompareTo(b.Light.GetInstanceID());
            });
            foreach (var candidate in m_AutoLightCandidates)
            {
                var entry = new ShadowLightEntry(candidate.Light)
                {
                    role = autoDiscoveredLightRole,
                    bakeMode = autoDiscoveredBakeMode,
                    shadowStrength = autoDiscoveredShadowStrength
                };
                AdmitLight(entry, camera, ref points, ref spots, ref directionals);
                if (m_AdmittedLights.Count == kMaxShadowLights) break;
            }
            m_AdmittedLights.Sort(static (a, b) =>
            {
                int byType = ((int)a.light.type).CompareTo((int)b.light.type);
                return byType != 0 ? byType : a.light.GetInstanceID().CompareTo(b.light.GetInstanceID());
            });
            m_AutoAdmissionFrame = frame;
        }

        void AdmitLight(ShadowLightEntry entry, Camera camera, ref int points, ref int spots, ref int directionals)
        {
            if (!entry.enabled || !IsSupportedLight(entry.light)) return;
            foreach (var admitted in m_AdmittedLights)
                if (admitted.light == entry.light)
                    return;

            switch (entry.light.type)
            {
                case LightType.Point when points < 2: ++points; break;
                case LightType.Spot when spots < 4: ++spots; break;
                case LightType.Directional when directionals == 0 && camera: ++directionals; break;
                default: return;
            }
            m_AdmittedLights.Add(entry);
        }

        static int GetSliceCount(LightType type) => type == LightType.Point ? 6 : type == LightType.Directional ? 2 : 1;

        bool EnsureAndBakeMultiLight(CommandBuffer cmd, bool drawMeshCasters, bool restoreInvertCulling,
            System.Action beforeBake, System.Action afterBake, Camera referenceCamera)
        {
            int frame = Time.renderedFrameCount;
            if (m_RetiredQtsmFrame != frame) ReleaseRetiredQtsmTextures();

            referenceCamera = ResolvePrimaryReferenceCamera(referenceCamera);
            AdmitMultiLights(referenceCamera);
            if (m_AdmittedLights.Count == 0 || !HasValidSplatSources)
            {
                m_ShadowMapValid = false;
                return false;
            }

            bool enteringMultiLight = !m_BakedMultiLight;
            if (enteringMultiLight)
            {
                CleanupShadowCubemap();
                ReleaseQtsmResources();
                CleanupTransientBuffers();
                m_MultiLightCount = m_NextMultiLight = m_StagingLightId = 0;
                m_MultiBakeFrame = -1;
                m_BakedMultiLight = true;
            }
            m_ShadowMapValid = false;

            int qtsmSlices = 0, meshSlices = 0, stagingSlices = 0;
            bool castMeshes = drawMeshCasters && enableMeshShadowCasting && ResolveMeshShadowCasterShader();
            foreach (var entry in m_AdmittedLights)
            {
                int slices = GetSliceCount(entry.light.type);
                if (entry.bakeMode == ShadowLightBakeMode.FullBidirectionalQtsm)
                {
                    qtsmSlices += slices;
                    stagingSlices = Mathf.Max(stagingSlices, slices);
                }
                if (castMeshes) meshSlices += slices;
            }
            if (qtsmSlices > 0 && !CanAllocateShadowBuffers(true)) return false;
            if (qtsmSlices == 0 && m_MultiQtsmSlices > 0) CleanupTransientBuffers();

            int maxRes = qtsmSlices > 6 ? (m_QtsmFormat == GraphicsFormat.R32G32B32A32_SFloat ? 256 : 512) : 1024;
            if (qtsmSlices > 0 && m_TotalSplats > kQtsmLargeSceneSplatCount) maxRes = Mathf.Min(maxRes, 512);
            int res = (Mathf.Clamp(shadowCubemapResolution, 64, maxRes) + kQtsmTileSize - 1) / kQtsmTileSize * kQtsmTileSize;
            bool canCopySlices = (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) != 0;
            bool resetMesh = enteringMultiLight || meshSlices != m_MultiMeshSlices || res != m_MultiResolution ||
                (meshSlices > 0 && (!m_QtsmMeshDepthRT || !m_QtsmMeshDepthRT.IsCreated()));
            if (!EnsureMeshDepthTextures(res, meshSlices)) return false;

            var oldCrossings = m_QtsmCrossingsRT;
            var oldMeta = m_QtsmMetaRT;
            bool resetQtsm = enteringMultiLight || res != m_MultiResolution ||
                !oldCrossings || !oldCrossings.IsCreated() || !oldMeta || !oldMeta.IsCreated() ||
                oldCrossings.graphicsFormat != m_QtsmFormat;
            bool replaceQtsm = qtsmSlices > 0 &&
                (resetQtsm || qtsmSlices != m_MultiQtsmSlices || oldCrossings.volumeDepth != qtsmSlices + stagingSlices);
            if (replaceQtsm)
            {
                if (!AllocateMultiQtsmTextures(res, qtsmSlices + stagingSlices)) return false;
                resetQtsm |= !canCopySlices;
            }
            if (qtsmSlices == 0)
            {
                m_QtsmCrossingsRT = null;
                m_QtsmMetaRT = null;
            }
            if (replaceQtsm || qtsmSlices == 0)
            {
                // Recorded copies and earlier cameras may still read the old textures this frame.
                if (oldCrossings) m_RetiredQtsmTextures.Add(oldCrossings);
                if (oldMeta) m_RetiredQtsmTextures.Add(oldMeta);
                m_RetiredQtsmFrame = frame;
            }

            bool geometryChanged = qtsmSlices > 0 && HasSharedDataChanged();
            m_SharedDataDirty |= geometryChanged;
            bool splatsChanged = geometryChanged || (qtsmSlices > 0 && HaveSplatTransformsChanged());
            bool bakeChanged = m_LightDirty || splatsChanged ||
                !CasterParams.Equals(m_PreviousCasterParams) || shadowAlphaCutoff != m_PreviousAlpha;
            bool meshShaderChanged = castMeshes && (!m_MeshShadowCasterMaterial ||
                m_MeshShadowCasterMaterial.shader != ResolveMeshShadowCasterShader());

            (m_MultiLights, m_PreviousMultiLights) = (m_PreviousMultiLights, m_MultiLights);
            int directionalIndex = -1, previousCount = m_MultiLightCount;
            int previousStagingLightId = m_StagingLightId;
            m_StagingLightId = 0;
            m_MultiLightCount = m_AdmittedLights.Count;
            int projBase = 0;
            for (int i = 0; i < m_MultiLightCount; i++)
            {
                var entry = m_AdmittedLights[i];
                int lightId = entry.light.GetInstanceID();
                var type = entry.light.type;
                var previous = FindPreviousLight(lightId, type, previousCount);
                bool sameLight = previous.LightId == lightId;
                bool directional = type == LightType.Directional;
                bool reuseDirectionalFit = directional && sameLight && previous.DirectionalFitFrame == frame && res == m_MultiResolution;
                ref var state = ref m_MultiLights[i];
                state = previous;
                state.Entry = entry;
                state.LightId = lightId;
                state.Type = type;
                state.SliceCount = GetSliceCount(type);
                state.DesiredFit = reuseDirectionalFit ? previous.DesiredFit : BuildMultiLightFit(entry, referenceCamera, res);
                state.QtsmBase = sameLight ? previous.QtsmBase : -1;
                state.MeshBase = sameLight ? previous.MeshBase : -1;
                state.ProjBase = type == LightType.Point ? -1 : projBase;
                if (state.ProjBase >= 0) projBase += state.SliceCount;
                if (directional)
                {
                    directionalIndex = i;
                    state.DirectionalFitFrame = frame;
                }
            }
            Debug.Assert(projBase <= kMaxProjSlices);
            AssignMultiLightSlices(qtsmSlices, mesh: false);
            AssignMultiLightSlices(meshSlices, mesh: true);

            for (int i = 0; i < m_MultiLightCount; i++)
            {
                ref var state = ref m_MultiLights[i];
                var previous = FindPreviousLight(state.LightId, state.Type, previousCount);
                bool sameQtsm = !resetQtsm && state.QtsmBase >= 0 && previous.LightId == state.LightId &&
                    previous.QtsmBase == state.QtsmBase;
                if (!sameQtsm)
                {
                    state.QtsmPublished = false;
                    state.QtsmSlicesRemaining = 0;
                    state.QtsmDirty = state.QtsmBase >= 0;
                }
                else
                {
                    if (state.StagingInProgress)
                    {
                        Debug.Assert(previousStagingLightId == state.LightId);
                        m_StagingLightId = state.LightId;
                    }
                    if (replaceQtsm)
                    {
                        int completedSlices = state.QtsmSlicesRemaining > 0 ? state.SliceCount - state.QtsmSlicesRemaining : 0;
                        CopyMultiQtsmSlices(cmd, oldCrossings, oldMeta, state.QtsmBase, state.QtsmBase,
                            state.Published ? state.SliceCount : completedSlices);
                        if (state.StagingInProgress)
                            CopyMultiQtsmSlices(cmd, oldCrossings, oldMeta, m_MultiQtsmSlices, qtsmSlices, completedSlices);
                    }
                    // Changes during a bake schedule the next cycle without changing its current projection.
                    var targetFit = state.QtsmSlicesRemaining > 0 ? state.PendingFit : state.PublishedFit;
                    state.QtsmDirty |= bakeChanged || !targetFit.Matches(state.DesiredFit) ||
                        (forceCubemapRenderForDebug && state.QtsmSlicesRemaining == 0);
                }

                if (!state.QtsmPublished || (!state.QtsmDirty && state.QtsmSlicesRemaining == 0))
                {
                    state.MeshValid &= state.PublishedFit.Matches(state.DesiredFit);
                    state.PublishedFit = state.DesiredFit;
                }
                state.MeshValid &= state.MeshBase >= 0 && !resetMesh && !meshShaderChanged && previous.MeshBase == state.MeshBase;
            }

            m_MultiQtsmSlices = qtsmSlices;
            m_MultiMeshSlices = meshSlices;
            m_MultiResolution = res;

            int order = 0;
            if (directionalIndex >= 0) m_MultiLightBakeOrder[order++] = directionalIndex;
            for (int i = 0; i < m_MultiLightCount; i++)
                if (i != directionalIndex) m_MultiLightBakeOrder[order++] = i;

            if (m_MultiBakeFrame != frame)
            {
                m_MultiBakeFrame = frame;
                m_MultiBakedSlices = 0;
            }
            int frameBudget = maxDirtySlicesPerFrame <= 0 ? qtsmSlices : maxDirtySlicesPerFrame;
            int budget = Mathf.Max(0, frameBudget - m_MultiBakedSlices);
            int start = m_NextMultiLight % m_MultiLightCount;
            if (m_StagingLightId != 0)
            {
                for (int slot = 0; slot < m_MultiLightCount; slot++)
                    if (m_MultiLights[m_MultiLightBakeOrder[slot]].LightId == m_StagingLightId) start = slot;
            }
            bool qtsmPrepared = false, recorded = false;
            try
            {
                for (int visit = 0; visit < m_MultiLightCount && budget > 0; visit++)
                {
                    int slot = (start + visit) % m_MultiLightCount;
                    int index = m_MultiLightBakeOrder[slot];
                    ref var state = ref m_MultiLights[index];
                    bool continuing = state.QtsmSlicesRemaining > 0;
                    if (!continuing && !state.QtsmDirty) continue;

                    bool stage = state.StagingInProgress || (state.QtsmPublished && budget < state.SliceCount);
                    // Without slice copies a published light needs a full slice budget for an in-place refresh.
                    if (stage && (!canCopySlices || (m_StagingLightId != 0 && m_StagingLightId != state.LightId))) continue;
                    if (!qtsmPrepared)
                    {
                        EnsureGpuResourcesForCompute(true);
                        if (m_SharedLightDataBuffer == null || !m_SharedLightDataBuffer.IsValid()) return false;
                        beforeBake?.Invoke();
                        recorded = true;
                        if (m_SharedDataDirty) DispatchSharedDataKernel(cmd, true);
                        m_SharedDataDirty = false;
                        PrepareQtsmDispatch(cmd, res);
                        qtsmPrepared = true;
                    }

                    if (!continuing)
                    {
                        state.PendingFit = state.DesiredFit;
                        state.QtsmSlicesRemaining = state.SliceCount;
                        state.QtsmDirty = false;
                    }
                    if (stage) m_StagingLightId = state.LightId;
                    int destination = stage ? qtsmSlices : state.QtsmBase;
                    while (budget > 0 && state.QtsmSlicesRemaining > 0)
                    {
                        int slice = state.SliceCount - state.QtsmSlicesRemaining;
                        DispatchQtsmSlice(cmd, res, destination + slice, state.GetSlice(slice, state.PendingFit));
                        --state.QtsmSlicesRemaining;
                        --budget;
                        ++m_MultiBakedSlices;
                    }
                    if (state.QtsmSlicesRemaining == 0)
                    {
                        if (stage)
                        {
                            CopyMultiQtsmSlices(cmd, m_QtsmCrossingsRT, m_QtsmMetaRT, qtsmSlices, state.QtsmBase, state.SliceCount);
                            m_StagingLightId = 0;
                        }
                        state.MeshValid &= state.PublishedFit.Matches(state.PendingFit);
                        state.PublishedFit = state.PendingFit;
                        state.QtsmPublished = true;
                        state.PublishedVersion = ++m_BakeVersion;
                    }
                    m_NextMultiLight = state.QtsmSlicesRemaining > 0 ? slot : (slot + 1) % m_MultiLightCount;
                }

                if (castMeshes)
                {
                    var sceneRenderers = GetSceneMeshRenderers();
                    for (int i = 0; i < m_MultiLightCount; i++)
                    {
                        ref var state = ref m_MultiLights[i];
                        CollectLightMeshCasters(sceneRenderers, GetMultiLightBounds(state), out int meshHash);
                        bool trackedChange = !state.MeshValid || state.MeshHash != meshHash;
                        if (!trackedChange && !m_HasUntrackedDynamicMeshCasters && !forceCubemapRenderForDebug) continue;
                        if (!recorded)
                        {
                            beforeBake?.Invoke();
                            recorded = true;
                        }
                        DrawMultiLightMeshDepth(cmd, state, restoreInvertCulling);
                        state.MeshHash = meshHash;
                        state.MeshValid = true;
                        if (trackedChange) state.PublishedVersion = ++m_BakeVersion;
                    }
                }
            }
            finally
            {
                if (recorded) afterBake?.Invoke();
            }

            m_QtsmHasMeshDepth = meshSlices > 0;
            m_PreviousBackend = ShadowBackendMode.QuantileTransmittance;
            m_LightDirty = false;
            m_ShadowMapValid = true;
            if (qtsmSlices > 0) RememberSplatInputs();
            if (qtsmPrepared)
            {
                m_IdleFramesSinceBake = 0;
                m_LastShadowFrame = frame;
            }
            else if (!HasPendingQtsmSlices()) TickStaticBufferRelease();
            return true;
        }

        MultiLightState FindPreviousLight(int lightId, LightType type, int count)
        {
            for (int i = 0; i < count; i++)
                if (m_PreviousMultiLights[i].LightId == lightId && m_PreviousMultiLights[i].Type == type)
                    return m_PreviousMultiLights[i];
            return default;
        }

        void AssignMultiLightSlices(int totalSlices, bool mesh)
        {
            // Keep existing ranges when possible, including when manual light slots are reordered.
            int used = 0;
            for (int i = 0; i < m_MultiLightCount; i++)
            {
                ref var state = ref m_MultiLights[i];
                bool needsSlices = mesh ? totalSlices > 0 : state.Entry.bakeMode == ShadowLightBakeMode.FullBidirectionalQtsm;
                ref int sliceBase = ref (mesh ? ref state.MeshBase : ref state.QtsmBase);
                if (!needsSlices || sliceBase + state.SliceCount > totalSlices) sliceBase = -1;
                if (sliceBase >= 0) used |= ((1 << state.SliceCount) - 1) << sliceBase;
            }

            for (int i = 0; i < m_MultiLightCount; i++)
            {
                ref var state = ref m_MultiLights[i];
                bool needsSlices = mesh ? totalSlices > 0 : state.Entry.bakeMode == ShadowLightBakeMode.FullBidirectionalQtsm;
                ref int currentBase = ref (mesh ? ref state.MeshBase : ref state.QtsmBase);
                if (!needsSlices || currentBase >= 0) continue;
                int mask = (1 << state.SliceCount) - 1, sliceBase = 0;
                while (sliceBase + state.SliceCount <= totalSlices && (used & (mask << sliceBase)) != 0) ++sliceBase;
                if (sliceBase + state.SliceCount > totalSlices)
                {
                    // Fragmentation prevents using the retained layout.
                    PackMultiLightSlices(mesh);
                    return;
                }
                currentBase = sliceBase;
                used |= mask << sliceBase;
            }
        }

        void PackMultiLightSlices(bool mesh)
        {
            int sliceBase = 0;
            for (int i = 0; i < m_MultiLightCount; i++)
            {
                ref var state = ref m_MultiLights[i];
                if (!mesh && state.Entry.bakeMode != ShadowLightBakeMode.FullBidirectionalQtsm) continue;
                if (mesh) state.MeshBase = sliceBase;
                else state.QtsmBase = sliceBase;
                sliceBase += state.SliceCount;
            }
        }

        bool AllocateMultiQtsmTextures(int res, int slices)
        {
            var desc = new RenderTextureDescriptor(res, res, m_QtsmFormat, 0)
            {
                dimension = TextureDimension.Tex2DArray, volumeDepth = slices, enableRandomWrite = true, msaaSamples = 1
            };
            RenderTexture crossings = null, meta = null;
            if (!EnsureQtsmTexture(ref crossings, "GS_QtsmCrossings", desc) ||
                !EnsureQtsmTexture(ref meta, "GS_QtsmMeta", desc))
            {
                ReleaseTexture(ref crossings);
                ReleaseTexture(ref meta);
                return false;
            }
            m_QtsmCrossingsRT = crossings;
            m_QtsmMetaRT = meta;
            return true;
        }

        void CopyMultiQtsmSlices(CommandBuffer cmd, RenderTexture crossings, RenderTexture meta, int from, int to, int count)
        {
            for (int slice = 0; slice < count; slice++)
            {
                cmd.CopyTexture(crossings, from + slice, 0, m_QtsmCrossingsRT, to + slice, 0);
                cmd.CopyTexture(meta, from + slice, 0, m_QtsmMetaRT, to + slice, 0);
            }
        }

        void ReleaseRetiredQtsmTextures()
        {
            foreach (var retired in m_RetiredQtsmTextures)
            {
                var texture = retired;
                ReleaseTexture(ref texture);
            }
            m_RetiredQtsmTextures.Clear();
        }

        bool HasPendingQtsmSlices()
        {
            for (int i = 0; i < m_MultiLightCount; i++)
                if (m_MultiLights[i].QtsmSlicesRemaining > 0 || m_MultiLights[i].QtsmDirty) return true;
            return false;
        }

        bool HaveSplatTransformsChanged()
        {
            if (m_PreviousMatrices.Count != m_SplatRenderersScratch.Count) return true;
            for (int i = 0; i < m_PreviousMatrices.Count; i++)
                if (!m_PreviousMatrices[i].Equals(m_SplatRenderersScratch[i].transform.localToWorldMatrix))
                    return true;
            return false;
        }

        static Bounds GetMultiLightBounds(MultiLightState state)
        {
            if (state.Type == LightType.Directional)
            {
                Bounds bounds = GetCascadeBounds(state.PublishedFit.First);
                bounds.Encapsulate(GetCascadeBounds(state.PublishedFit.Second));
                return bounds;
            }
            return new Bounds(state.PublishedFit.Position, Vector3.one * (2f * state.PublishedFit.First.Far));
        }

        static Bounds GetCascadeBounds(ShadowProjection projection)
        {
            var localToWorld = projection.View.inverse;
            float radius = 1f / projection.RawProjection.m00;
            float depth = (projection.Far - projection.Near) * 0.5f;
            var extent = new Vector3(
                radius * (Mathf.Abs(localToWorld.m00) + Mathf.Abs(localToWorld.m01)) + depth * Mathf.Abs(localToWorld.m02),
                radius * (Mathf.Abs(localToWorld.m10) + Mathf.Abs(localToWorld.m11)) + depth * Mathf.Abs(localToWorld.m12),
                radius * (Mathf.Abs(localToWorld.m20) + Mathf.Abs(localToWorld.m21)) + depth * Mathf.Abs(localToWorld.m22));
            return new Bounds(localToWorld.MultiplyPoint3x4(new Vector3(0f, 0f, -projection.Near - depth)), extent * 2f);
        }

        void DrawMultiLightMeshDepth(CommandBuffer cmd, MultiLightState state, bool restoreInvertCulling)
        {
            if (!EnsureMeshCasterMaterial()) return;
            cmd.SetInvertCulling(state.Type == LightType.Point);
            cmd.SetGlobalInteger(s_QtsmLinearDepthEncodingID, state.Type == LightType.Directional ? 1 : 0);
            for (int slice = 0; slice < state.SliceCount; slice++)
            {
                var projection = state.GetSlice(slice, state.PublishedFit);
                cmd.SetGlobalFloat(s_LightNearPlaneID_Main, projection.Near);
                cmd.SetGlobalFloat(s_LightFarPlaneID_Main, projection.Far);
                DrawMeshSlice(cmd, null, state.MeshBase + slice, true, projection.View, projection.RawProjection);
            }
            cmd.SetInvertCulling(restoreInvertCulling);
        }

        MultiLightFit BuildMultiLightFit(ShadowLightEntry entry, Camera camera, int res)
        {
            var light = entry.light;
            var lightTransform = light.transform;
            var fit = new MultiLightFit
            {
                Position = light.type == LightType.Directional ? Vector3.zero : lightTransform.position,
                Forward = lightTransform.forward
            };
            if (light.type == LightType.Directional)
            {
                float near = camera.nearClipPlane;
                float far = Mathf.Max(near + 0.001f, Mathf.Min(camera.farClipPlane, Mathf.Max(1f, directionalShadowDistance)));
                float split = Mathf.Lerp(near, far, Mathf.Clamp(directionalCascadeSplitRatio, 0.1f, 0.9f));
                float overlap = Mathf.Clamp(directionalCascadeOverlap, 0f, 0.25f);
                fit.First = FitCascade(camera, lightTransform, near, split, res);
                fit.Second = FitCascade(camera, lightTransform, Mathf.Max(near, split * (1f - overlap)), far, res);
                var cameraToWorld = camera.cameraToWorldMatrix;
                Vector3 position = cameraToWorld.GetColumn(3);
                Vector3 forward = -((Vector3)cameraToWorld.GetColumn(2)).normalized;
                fit.RefCameraPosition = new Vector4(position.x, position.y, position.z, far);
                fit.RefCameraForward = new Vector4(forward.x, forward.y, forward.z, split);
                fit.CascadeOverlap = overlap;
            }
            else
            {
                float far = Mathf.Max(0.1f, light.range);
                float near = Mathf.Clamp(lightNearPlane, Mathf.Min(0.05f, far * 0.25f), far * 0.25f);
                float fov = light.type == LightType.Point ? 90f : Mathf.Clamp(light.spotAngle, 1f, 179f);
                var view = light.type == LightType.Point ? Matrix4x4.identity :
                    BuildLightView(fit.Position, lightTransform.right, lightTransform.up, fit.Forward);
                var projection = Matrix4x4.Perspective(fov, 1f, near, far);
                fit.First = new ShadowProjection(view, projection, near, far, 2f / (res * projection.m11));
            }
            return fit;
        }

        Camera ResolvePrimaryReferenceCamera(Camera camera)
        {
            var main = Camera.main;
            if (main && main.isActiveAndEnabled) return main;

            int count = Camera.allCamerasCount;
            if (count > m_ReferenceCameras.Length) System.Array.Resize(ref m_ReferenceCameras, count);
            int found = count > 0 ? Camera.GetAllCameras(m_ReferenceCameras) : 0;
            Camera primary = null;
            for (int i = 0; i < found; i++)
            {
                var candidate = m_ReferenceCameras[i];
                if (candidate.cameraType != CameraType.Game) continue;
                if (!primary || candidate.depth < primary.depth ||
                    (candidate.depth == primary.depth && candidate.GetInstanceID() < primary.GetInstanceID()))
                    primary = candidate;
            }
            if (primary) return primary;
            if (camera) return camera;
            return found > 0 ? m_ReferenceCameras[0] : null;
        }

        ShadowProjection FitCascade(Camera camera, Transform lightTransform, float near, float far, int res)
        {
            int cornerCount = 0;
            if (camera.stereoEnabled)
            {
                for (int eye = 0; eye < 2; eye++)
                {
                    var stereoEye = (Camera.StereoscopicEye)eye;
                    var eyeToCamera = camera.worldToCameraMatrix * camera.GetStereoViewMatrix(stereoEye).inverse;
                    AddCascadeCorners(camera.GetStereoNonJitteredProjectionMatrix(stereoEye).inverse, eyeToCamera, near, far, ref cornerCount);
                }
            }
            else
                AddCascadeCorners(camera.nonJitteredProjectionMatrix.inverse, Matrix4x4.identity, near, far, ref cornerCount);

            // Fit in camera space so rotating the camera does not change the sphere's radius.
            Vector3 center = Vector3.zero;
            for (int i = 0; i < cornerCount; i++) center += m_CascadeCorners[i];
            center /= cornerCount;
            float radiusSquared = 0f;
            for (int i = 0; i < cornerCount; i++)
                radiusSquared = Mathf.Max(radiusSquared, (m_CascadeCorners[i] - center).sqrMagnitude);
            float radius = Mathf.Max(0.0625f, Mathf.Ceil(Mathf.Sqrt(radiusSquared) * 16f * res / (res - 1.5f)) / 16f);
            float texel = 2f * radius / res;

            center = camera.cameraToWorldMatrix.MultiplyPoint3x4(center);
            Vector3 right = lightTransform.right, up = lightTransform.up, forward = lightTransform.forward;
            float x = Mathf.Round(Vector3.Dot(center, right) / texel) * texel;
            float y = Mathf.Round(Vector3.Dot(center, up) / texel) * texel;
            float z = Mathf.Round(Vector3.Dot(center, forward) / texel) * texel;
            const float clipNear = 0.5f;
            float padding = Mathf.Max(1f, directionalCasterDepthPadding);
            // Construct the translation in light space so sub-texel camera motion leaves the projection identical.
            var view = BuildLightView(Vector3.zero, right, up, forward);
            view.m03 = -x;
            view.m13 = -y;
            view.m23 = z - radius - padding - clipNear;
            float clipFar = clipNear + 2f * radius + padding;
            return new ShadowProjection(view, Matrix4x4.Ortho(-radius, radius, -radius, radius, clipNear, clipFar),
                clipNear, clipFar, texel);
        }

        void AddCascadeCorners(Matrix4x4 inverseProjection, Matrix4x4 eyeToCamera, float near, float far, ref int count)
        {
            for (int y = -1; y <= 1; y += 2)
            for (int x = -1; x <= 1; x += 2)
            {
                var a = inverseProjection.MultiplyPoint(new Vector3(x, y, -1f));
                // NDC z = 0 stays finite with an infinite far clip plane.
                var b = inverseProjection.MultiplyPoint(new Vector3(x, y, 0f));
                var line = (b - a) / (a.z - b.z);
                m_CascadeCorners[count++] = eyeToCamera.MultiplyPoint3x4(a + line * (near + a.z));
                m_CascadeCorners[count++] = eyeToCamera.MultiplyPoint3x4(a + line * (far + a.z));
            }
        }

        const int kQtsmProjectedSplatStride = 56;
        const int kQtsmTileSize = 8;
        const int kQtsmLargeSceneSplatCount = 2_500_000;
        const int kQtsmMaxWideSplats = 256;
        const int kQtsmMaxFaceRefs = 2097152;
        const int kQtsmGroupSize = 256;

        RenderTexture m_QtsmCrossingsRT, m_QtsmMetaRT, m_QtsmMeshDepthRT, m_QtsmMeshDepthFaceRT;
        bool m_QtsmHasMeshDepth, m_LoggedQtsmFallback;
        GraphicsFormat m_QtsmFormat;
        ComputeShader m_QuantileShadowCS, m_CheckedQtsmShader;
        bool m_CheckedQtsmSupport;
        int m_QtsmClearFaceKernel, m_QtsmProjectAndCountKernel, m_QtsmPrefixSumBlocksKernel, m_QtsmPrefixSumBlockTotalsKernel;
        int m_QtsmAddBlockOffsetsKernel, m_QtsmScatterTilesKernel, m_QtsmEvaluateFaceKernel, m_QtsmSharedKernel;
        GraphicsBuffer m_QtsmProjectedSplatsBuffer;
        GraphicsBuffer m_QtsmTileCountsBuffer;
        GraphicsBuffer m_QtsmTileOffsetsBuffer;
        GraphicsBuffer m_QtsmTileCursorsBuffer;
        GraphicsBuffer m_QtsmBlockSumsBuffer;
        GraphicsBuffer m_QtsmTileSplatIdsBuffer;
        GraphicsBuffer m_QtsmWideSplatIdsBuffer;
        GraphicsBuffer m_QtsmCountersBuffer;

        ShadowBackendMode EffectiveShadowBackendMode
        {
            get
            {
                if (shadowBackendMode != ShadowBackendMode.QuantileTransmittance) return ShadowBackendMode.StochasticDepth;
                if (EnsureQtsmCompute()) return ShadowBackendMode.QuantileTransmittance;
                if (!m_LoggedQtsmFallback)
                {
                    Debug.LogWarning("QTSM compute kernels or texture formats unavailable. Using Stochastic Depth.", this);
                    m_LoggedQtsmFallback = true;
                }
                return ShadowBackendMode.StochasticDepth;
            }
        }

        bool EnsureQtsmCompute()
        {
            var cs = quantileShadowOverride ? quantileShadowOverride : GaussianSplatRenderingOptions.instance.csQuantileShadow;
            if (m_CheckedQtsmSupport && m_CheckedQtsmShader == cs) return m_QuantileShadowCS != null;

            m_CheckedQtsmSupport = true;
            m_CheckedQtsmShader = cs;
            m_QuantileShadowCS = null;
            if (!cs || !SystemInfo.supportsComputeShaders || !SystemInfo.supports2DArrayTextures) return false;

            var usage = GraphicsFormatUsage.LoadStore | GraphicsFormatUsage.Sample;
            m_QtsmFormat = GraphicsFormat.R16G16B16A16_SFloat;
            if (!SystemInfo.IsFormatSupported(m_QtsmFormat, usage)) m_QtsmFormat = GraphicsFormat.R32G32B32A32_SFloat;
            if (!SystemInfo.IsFormatSupported(m_QtsmFormat, usage) ||
                !TryFindSupportedKernel(cs, "CSQtsmCalcSharedLightData", out m_QtsmSharedKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmClearFace", out m_QtsmClearFaceKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmProjectAndCount", out m_QtsmProjectAndCountKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmPrefixSumBlocks", out m_QtsmPrefixSumBlocksKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmPrefixSumBlockTotals", out m_QtsmPrefixSumBlockTotalsKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmAddBlockOffsets", out m_QtsmAddBlockOffsetsKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmScatterTiles", out m_QtsmScatterTilesKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmEvaluateFace", out m_QtsmEvaluateFaceKernel))
                return false;

            m_QuantileShadowCS = cs;
            MarkShadowsDirty();
            return true;
        }

        // Bound the per-pixel QTSM work in a six-face bake on large scenes.
        int EffectiveQtsmMaxSplatsPerTile => m_TotalSplats <= 1_000_000 ? 1024 :
            m_TotalSplats <= kQtsmLargeSceneSplatCount ? 512 : 256;

        int EffectiveResolution => EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth ? shadowCubemapResolution :
            (Mathf.Clamp(shadowCubemapResolution, 64,
                m_TotalSplats > kQtsmLargeSceneSplatCount || m_QtsmFormat == GraphicsFormat.R32G32B32A32_SFloat ? 512 : 1024) +
                kQtsmTileSize - 1) / kQtsmTileSize * kQtsmTileSize;

        private static void ReleaseTexture(ref RenderTexture rt)
        {
            if (!rt) return;
            rt.Release();
            DestroyResource(rt);
            rt = null;
        }

        static bool EnsureQtsmTexture(ref RenderTexture rt, string name, RenderTextureDescriptor desc)
        {
            if (rt && rt.IsCreated() && rt.width == desc.width && rt.graphicsFormat == desc.graphicsFormat &&
                rt.depthStencilFormat == desc.depthStencilFormat && rt.dimension == desc.dimension &&
                rt.volumeDepth == desc.volumeDepth) return true;
            ReleaseTexture(ref rt);
            rt = new RenderTexture(desc)
            {
                name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave
            };
            return rt.Create();
        }

        private void ReleaseQtsmResources()
        {
            ReleaseRetiredQtsmTextures();
            ReleaseTexture(ref m_QtsmCrossingsRT);
            ReleaseTexture(ref m_QtsmMetaRT);
            ReleaseTexture(ref m_QtsmMeshDepthRT);
            ReleaseTexture(ref m_QtsmMeshDepthFaceRT);
            m_QtsmHasMeshDepth = false;
            ReleaseQtsmBuffers();
        }

        private void ReleaseQtsmBuffers()
        {
            m_QtsmProjectedSplatsBuffer?.Dispose();
            m_QtsmProjectedSplatsBuffer = null;
            m_QtsmTileCountsBuffer?.Dispose();
            m_QtsmTileCountsBuffer = null;
            m_QtsmTileOffsetsBuffer?.Dispose();
            m_QtsmTileOffsetsBuffer = null;
            m_QtsmTileCursorsBuffer?.Dispose();
            m_QtsmTileCursorsBuffer = null;
            m_QtsmBlockSumsBuffer?.Dispose();
            m_QtsmBlockSumsBuffer = null;
            m_QtsmTileSplatIdsBuffer?.Dispose();
            m_QtsmTileSplatIdsBuffer = null;
            m_QtsmWideSplatIdsBuffer?.Dispose();
            m_QtsmWideSplatIdsBuffer = null;
            m_QtsmCountersBuffer?.Dispose();
            m_QtsmCountersBuffer = null;
        }

        static void EnsureQtsmBuffer(ref GraphicsBuffer buffer, int count, int stride = sizeof(uint))
        {
            if (buffer != null && buffer.IsValid() && buffer.count == count) return;
            buffer?.Dispose();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride);
        }

        private bool BakeQuantileFaces(CommandBuffer cmd, bool hasMeshCasters)
        {
            int res = EffectiveResolution;
            var desc = new RenderTextureDescriptor(res, res, m_QtsmFormat, 0)
            {
                dimension = TextureDimension.Tex2DArray, volumeDepth = 6, enableRandomWrite = true, msaaSamples = 1
            };
            if (!EnsureQtsmTexture(ref m_QtsmCrossingsRT, "GS_QtsmCrossings", desc) ||
                !EnsureQtsmTexture(ref m_QtsmMetaRT, "GS_QtsmMeta", desc)) return false;
            m_QtsmHasMeshDepth = hasMeshCasters && ResolveMeshShadowCasterShader();
            if (!EnsureMeshDepthTextures(res, m_QtsmHasMeshDepth ? 6 : 0)) return false;

            PrepareQtsmDispatch(cmd, res);
            float near = GetEffectiveNearPlane(), far = GetEffectiveFarPlane();
            var projection = Matrix4x4.Perspective(90f, 1f, near, far);
            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            for (int face = 0; face < 6; face++)
                DispatchQtsmSlice(cmd, res, face, new ShadowProjection(GetLightViewMatrix((CubemapFace)face), projection, near, far));
            return true;
        }

        private bool EnsureMeshDepthTextures(int res, int slices)
        {
            if (slices > 0)
            {
                var desc = new RenderTextureDescriptor(res, res, GraphicsFormat.R32_SFloat, 0)
                {
                    dimension = TextureDimension.Tex2DArray, volumeDepth = slices, msaaSamples = 1
                };
                const CopyTextureSupport copyFlags = CopyTextureSupport.Basic | CopyTextureSupport.DifferentTypes;
                bool copyFace = (SystemInfo.copyTextureSupport & copyFlags) == copyFlags;
                var depthFormat = SystemInfo.GetGraphicsFormat(DefaultFormat.DepthStencil);
                desc.depthStencilFormat = copyFace ? GraphicsFormat.None : depthFormat;
                if (!EnsureQtsmTexture(ref m_QtsmMeshDepthRT, "GS_QtsmMeshDepth", desc)) return false;
                if (copyFace)
                {
                    desc.dimension = TextureDimension.Tex2D;
                    desc.volumeDepth = 1;
                    desc.depthStencilFormat = depthFormat;
                    if (!EnsureQtsmTexture(ref m_QtsmMeshDepthFaceRT, "GS_QtsmMeshDepthFace", desc)) return false;
                }
                else ReleaseTexture(ref m_QtsmMeshDepthFaceRT);
            }
            else
            {
                ReleaseTexture(ref m_QtsmMeshDepthRT);
                ReleaseTexture(ref m_QtsmMeshDepthFaceRT);
            }

            return true;
        }

        private void PrepareQtsmDispatch(CommandBuffer cmd, int res)
        {
            int tiles = res / kQtsmTileSize;
            int numTiles = tiles * tiles;
            int blocks = (numTiles + kQtsmGroupSize - 1) / kQtsmGroupSize;
            EnsureQtsmBuffer(ref m_QtsmProjectedSplatsBuffer, m_TotalSplats, kQtsmProjectedSplatStride);
            EnsureQtsmBuffer(ref m_QtsmTileCountsBuffer, numTiles);
            EnsureQtsmBuffer(ref m_QtsmTileOffsetsBuffer, numTiles);
            EnsureQtsmBuffer(ref m_QtsmTileCursorsBuffer, numTiles);
            EnsureQtsmBuffer(ref m_QtsmBlockSumsBuffer, 256);
            EnsureQtsmBuffer(ref m_QtsmTileSplatIdsBuffer, kQtsmMaxFaceRefs);
            EnsureQtsmBuffer(ref m_QtsmWideSplatIdsBuffer, kQtsmMaxWideSplats);
            EnsureQtsmBuffer(ref m_QtsmCountersBuffer, 4);
            var cs = m_QuantileShadowCS;
            cs.GetKernelThreadGroupSizes(m_QtsmProjectAndCountKernel, out m_QtsmProjectGroupSize, out _, out _);
            cmd.SetComputeIntParam(cs, s_QtsmMaxProjectedSplatsID, m_TotalSplats);
            cmd.SetComputeIntParam(cs, s_QtsmTilesXID, tiles);
            cmd.SetComputeIntParam(cs, s_QtsmTilesYID, tiles);
            cmd.SetComputeIntParam(cs, s_QtsmNumTilesID, numTiles);
            cmd.SetComputeIntParam(cs, s_QtsmNumBlocksID, blocks);
            cmd.SetComputeIntParam(cs, s_QtsmMaxSplatsPerTileID, EffectiveQtsmMaxSplatsPerTile);
            cmd.SetComputeIntParam(cs, s_QtsmMaxFaceRefsID, kQtsmMaxFaceRefs);
            cmd.SetComputeIntParam(cs, s_QtsmMaxWideSplatsID, kQtsmMaxWideSplats);

            cmd.SetComputeVectorParam(cs, s_LightScreenParamsID_Shadow, new Vector4(res, res, 1f / res, 1f / res));
            cmd.SetComputeFloatParam(cs, s_ShadowAlphaCutoffID, shadowAlphaCutoff);
            cmd.SetComputeFloatParam(cs, s_ShadowMinOpacityID, shadowMinOpacity);
            cmd.SetComputeVectorParam(cs, s_ShadowCasterParamsID, CasterParams);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, s_SharedLightDataInputID, m_SharedLightDataBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmClearFaceKernel, s_QtsmTileCountsID, m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmClearFaceKernel, s_QtsmTileCursorsID, m_QtsmTileCursorsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmClearFaceKernel, s_QtsmCountersID, m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, s_QtsmProjectedSplatsID, m_QtsmProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, s_QtsmTileCountsID, m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, s_QtsmWideSplatIdsID, m_QtsmWideSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmProjectAndCountKernel, s_QtsmCountersID, m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlocksKernel, s_QtsmTileCountsID, m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlocksKernel, s_QtsmTileOffsetsID, m_QtsmTileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlocksKernel, s_QtsmBlockSumsID, m_QtsmBlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlockTotalsKernel, s_QtsmBlockSumsID, m_QtsmBlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmPrefixSumBlockTotalsKernel, s_QtsmCountersID, m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmAddBlockOffsetsKernel, s_QtsmTileCountsID, m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmAddBlockOffsetsKernel, s_QtsmTileOffsetsID, m_QtsmTileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmAddBlockOffsetsKernel, s_QtsmBlockSumsID, m_QtsmBlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmAddBlockOffsetsKernel, s_QtsmCountersID, m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, s_QtsmProjectedSplatsID, m_QtsmProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, s_QtsmTileOffsetsID, m_QtsmTileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, s_QtsmTileCursorsID, m_QtsmTileCursorsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, s_QtsmTileSplatIdsID, m_QtsmTileSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmScatterTilesKernel, s_QtsmCountersID, m_QtsmCountersBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, s_QtsmProjectedSplatsID, m_QtsmProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, s_QtsmTileCountsID, m_QtsmTileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, s_QtsmTileOffsetsID, m_QtsmTileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, s_QtsmTileSplatIdsID, m_QtsmTileSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, s_QtsmWideSplatIdsID, m_QtsmWideSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_QtsmEvaluateFaceKernel, s_QtsmCountersID, m_QtsmCountersBuffer);
            cmd.SetComputeTextureParam(cs, m_QtsmEvaluateFaceKernel, s_QtsmCrossingsOutID, m_QtsmCrossingsRT);
            cmd.SetComputeTextureParam(cs, m_QtsmEvaluateFaceKernel, s_QtsmMetaOutID, m_QtsmMetaRT);
        }

        private void DispatchQtsmSlice(CommandBuffer cmd, int res, int slice, ShadowProjection projection)
        {
            var cs = m_QuantileShadowCS;
            int tiles = res / kQtsmTileSize;
            int blocks = (tiles * tiles + kQtsmGroupSize - 1) / kQtsmGroupSize;
            cmd.SetComputeIntParam(cs, s_QtsmFaceIndexID, slice);
            cmd.SetComputeIntParam(cs, s_QtsmLinearDepthEncodingID, projection.IsOrthographic ? 1 : 0);
            cmd.SetComputeMatrixParam(cs, s_LightProjMatrixID, projection.RawProjection);
            cmd.SetComputeFloatParam(cs, s_LightNearPlaneID_Main, projection.Near);
            cmd.SetComputeFloatParam(cs, s_LightFarPlaneID_Main, projection.Far);
            cmd.DispatchCompute(cs, m_QtsmClearFaceKernel, blocks, 1, 1);
            int offset = 0;
            foreach (var gs in m_SplatRenderersScratch)
            {
                var mv = projection.View * gs.transform.localToWorldMatrix;
                cmd.SetComputeIntParam(cs, GaussianSplatRenderer.Props.SplatCount, gs.splatCount);
                cmd.SetComputeIntParam(cs, GaussianSplatRenderer.Props.SplatOffset, offset);
                cmd.SetComputeMatrixParam(cs, s_LightMVPMatrixID, projection.RawProjection * mv);
                cmd.SetComputeMatrixParam(cs, s_LightModelViewMatrixID, mv);
                cmd.DispatchCompute(cs, m_QtsmProjectAndCountKernel, (gs.splatCount - 1) / (int)m_QtsmProjectGroupSize + 1, 1, 1);
                offset += gs.splatCount;
            }
            cmd.DispatchCompute(cs, m_QtsmPrefixSumBlocksKernel, blocks, 1, 1);
            cmd.DispatchCompute(cs, m_QtsmPrefixSumBlockTotalsKernel, 1, 1, 1);
            cmd.DispatchCompute(cs, m_QtsmAddBlockOffsetsKernel, blocks, 1, 1);
            cmd.DispatchCompute(cs, m_QtsmScatterTilesKernel, (m_TotalSplats - 1) / kQtsmGroupSize + 1, 1, 1);
            cmd.DispatchCompute(cs, m_QtsmEvaluateFaceKernel, tiles, tiles, 1);
        }

        internal void BindShadowMaps(CommandBuffer cmd)
        {
            var system = GaussianSplatRenderSystem.instance;
            bool quantile = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance;
            var array = system.GetDummyShadowTex2DArray();
            var cube = system.GetDummyShadowCubemap();
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.ShadowCubemap, quantile ? (Texture)cube : m_ShadowCubemapRT);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.SplatOnlyShadowCubemap, quantile ? cube : GetSplatOnlyShadowCubemap(m_ShadowCubemapRT));
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmCrossingsArray, quantile && m_QtsmCrossingsRT ? (Texture)m_QtsmCrossingsRT : array);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmMetaArray, quantile && m_QtsmMetaRT ? (Texture)m_QtsmMetaRT : array);
            bool meshDepth = quantile && m_QtsmHasMeshDepth;
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmMeshDepthArray, meshDepth ? (Texture)m_QtsmMeshDepthRT : array);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.QtsmHasMeshDepth, meshDepth ? 1 : 0);
            system.SetActiveShadowCubemap(quantile ? null : m_ShadowCubemapRT);
        }

        private bool BakeStochasticFaces(CommandBuffer cmd, RenderTexture shadowCubemap, bool hasMeshCasters)
        {
            if (!EnsureShadowCasterMaterial()) return false;
            float near = GetEffectiveNearPlane();
            float far = GetEffectiveFarPlane();
            Matrix4x4 lightProjectionMatrix = GetLightProjectionMatrix();
            var quadIdxBuf = GaussianSplatRenderSystem.instance.GetOrCreateQuadIndexBuffer();
            var screenParams = new Vector4(shadowCubemapResolution, shadowCubemapResolution, 0, 0);

            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, m_ViewKernel, s_SharedLightDataInputID, m_SharedLightDataBuffer);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, m_ViewKernel, s_LightSplatViewDataOutputID, m_LightViewDataBuffer);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, m_ViewKernel, s_LightIndirectArgsID, m_LightIndirectArgsBuffer);
            cmd.SetComputeFloatParam(m_SplatUtilitiesCS, s_ShadowMinOpacityID, shadowMinOpacity);
            cmd.SetComputeFloatParam(m_SplatUtilitiesCS, s_ShadowAlphaCutoffID, shadowAlphaCutoff);
            cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightProjMatrixID, lightProjectionMatrix);
            cmd.SetComputeVectorParam(m_SplatUtilitiesCS, s_LightScreenParamsID_Shadow, screenParams);

            m_SplatUtilitiesCS.GetKernelThreadGroupSizes(m_ViewKernel, out uint gsX, out _, out _);
            m_ShadowMpb ??= new MaterialPropertyBlock();
            m_ShadowMpb.Clear();
            m_ShadowMpb.SetVector(s_LightScreenParamsID_Shadow, screenParams);
            m_ShadowMpb.SetBuffer(s_LightSplatViewDataOutputID, m_LightViewDataBuffer);
            m_ShadowMpb.SetVector(s_ShadowCasterParamsID, CasterParams);
            m_ShadowMpb.SetVector(s_LightZBufferParamsID_Main, ComputeZBufferParams(near, far));
            m_ShadowMpb.SetFloat(s_LightNearPlaneID_Main, near);
            m_ShadowMpb.SetFloat(s_LightFarPlaneID_Main, far);
            m_ShadowMpb.SetFloat(s_ShadowAlphaCutoffID, shadowAlphaCutoff);

            bool canCopyWholeCubemap = (SystemInfo.copyTextureSupport & CopyTextureSupport.Basic) != 0;
            if (hasMeshCasters)
            {
                if (!m_SplatOnlyShadowCubemapRT || !m_SplatOnlyShadowCubemapRT.IsCreated() ||
                    !m_SplatOnlyShadowCubemapRT.descriptor.Equals(shadowCubemap.descriptor))
                {
                    ReleaseSplatOnlyCubemap();
                    m_SplatOnlyShadowCubemapRT = new RenderTexture(shadowCubemap.descriptor)
                    {
                        filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                        name = "GS_SplatOnlyShadowCubemap", hideFlags = HideFlags.HideAndDontSave
                    };
                    if (!m_SplatOnlyShadowCubemapRT.Create())
                        return false;
                }
            }
            else
                ReleaseSplatOnlyCubemap();

            var faceViewport = new Rect(0, 0, shadowCubemap.width, shadowCubemap.height);
            void DrawSplatFace(RenderTexture target, CubemapFace face)
            {
                cmd.SetRenderTarget(target, 0, face);
                cmd.SetViewport(faceViewport);
                cmd.ClearRenderTarget(true, false, Color.clear, 1.0f);
                cmd.DrawProceduralIndirect(quadIdxBuf, Matrix4x4.identity, m_ShadowCasterMaterial, 0,
                    MeshTopology.Triangles, m_LightIndirectArgsBuffer, 0, m_ShadowMpb);
            }

            for (int i = 0; i < 6; ++i)
            {
                cmd.BeginSample(s_ProfDrawFaceMarkers[i]);
                cmd.SetComputeBufferParam(m_SplatUtilitiesCS, m_ResetKernel, s_LightIndirectArgsID, m_LightIndirectArgsBuffer);
                cmd.DispatchCompute(m_SplatUtilitiesCS, m_ResetKernel, 1, 1, 1);

                CubemapFace face = (CubemapFace)i;
                Matrix4x4 faceView = GetLightViewMatrix(face);
                int offset = 0;
                foreach (var gs in m_SplatRenderersScratch)
                {
                    var o2w = gs.transform.localToWorldMatrix;
                    var modelView = faceView * o2w;
                    float objectMaxScale = Mathf.Max(o2w.GetColumn(0).magnitude, Mathf.Max(o2w.GetColumn(1).magnitude, o2w.GetColumn(2).magnitude));
                    cmd.SetComputeFloatParam(m_SplatUtilitiesCS, s_LightObjectMaxScaleID, objectMaxScale);
                    cmd.SetComputeIntParam(m_SplatUtilitiesCS, GaussianSplatRenderer.Props.SplatCount, gs.splatCount);
                    cmd.SetComputeIntParam(m_SplatUtilitiesCS, GaussianSplatRenderer.Props.SplatOffset, offset);
                    cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightMVPMatrixID, lightProjectionMatrix * modelView);
                    cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightModelViewMatrixID, modelView);
                    cmd.DispatchCompute(m_SplatUtilitiesCS, m_ViewKernel, (gs.splatCount - 1) / (int)gsX + 1, 1, 1);
                    offset += gs.splatCount;
                }

                DrawSplatFace(shadowCubemap, face);
                if (hasMeshCasters && !canCopyWholeCubemap)
                    DrawSplatFace(m_SplatOnlyShadowCubemapRT, face);
                cmd.EndSample(s_ProfDrawFaceMarkers[i]);
            }

            if (hasMeshCasters && canCopyWholeCubemap)
                cmd.CopyTexture(shadowCubemap, m_SplatOnlyShadowCubemapRT);

            return true;
        }

        private void DrawMeshFaces(CommandBuffer cmd, RenderTexture shadowCubemap, bool quantile, bool restoreInvertCulling)
        {
            if (!EnsureMeshCasterMaterial()) return;
            var rawLightProj = Matrix4x4.Perspective(90f, 1f, GetEffectiveNearPlane(), GetEffectiveFarPlane());
            // Cubemap face views have the opposite handedness of a regular camera view.
            cmd.SetInvertCulling(true);
            cmd.SetGlobalInteger(s_QtsmLinearDepthEncodingID, 0);
            for (int i = 0; i < 6; ++i)
                DrawMeshSlice(cmd, shadowCubemap, i, quantile, GetLightViewMatrixForFace((CubemapFace)i), rawLightProj);
            cmd.SetInvertCulling(restoreInvertCulling);
        }

        private bool EnsureMeshCasterMaterial()
        {
            var meshShader = ResolveMeshShadowCasterShader();
            if (!meshShader) return false;
            if (!m_MeshShadowCasterMaterial || m_MeshShadowCasterMaterial.shader != meshShader)
            {
                DestroyResource(m_MeshShadowCasterMaterial);
                m_MeshShadowCasterMaterial = new Material(meshShader) { hideFlags = HideFlags.HideAndDontSave };
            }
            return true;
        }

        private void DrawMeshSlice(CommandBuffer cmd, RenderTexture shadowCubemap, int slice, bool quantile,
            Matrix4x4 view, Matrix4x4 projection)
        {
            int res = quantile ? m_QtsmMeshDepthRT.width : shadowCubemap.width;
            bool copyFace = quantile && m_QtsmMeshDepthFaceRT;
            int passOffset = quantile ? 4 : 0;
            if (copyFace) cmd.SetRenderTarget(m_QtsmMeshDepthFaceRT);
            else if (quantile) cmd.SetRenderTarget(m_QtsmMeshDepthRT, 0, CubemapFace.Unknown, slice);
            else cmd.SetRenderTarget(shadowCubemap, 0, (CubemapFace)slice);
            cmd.SetViewport(new Rect(0, 0, res, res));
            if (quantile) cmd.ClearRenderTarget(true, true, Color.clear, 1f);
            cmd.SetViewProjectionMatrices(view, projection);
            foreach (var caster in m_MeshCasterScratch)
            {
                if (!caster) continue;
                var mesh = GetCasterMesh(caster);
                if (!mesh) continue;
                caster.GetSharedMaterials(m_MeshMaterialScratch);
                for (int sub = 0, count = mesh.subMeshCount; sub < count; ++sub)
                {
                    var material = sub < m_MeshMaterialScratch.Count ? m_MeshMaterialScratch[sub] : null;
                    if (material && material.renderQueue >= (int)RenderQueue.Transparent)
                        continue;
                    bool twoSided = caster.shadowCastingMode == ShadowCastingMode.TwoSided || IsDoubleSided(material);
                    if (!IsAlphaClipped(material))
                    {
                        cmd.DrawRenderer(caster, m_MeshShadowCasterMaterial, sub, passOffset + (twoSided ? 1 : 0));
                        continue;
                    }

                    ResolveCutoutInputs(caster, sub, material, out var map, out var st, out var cutoutParams);
                    cmd.SetGlobalTexture(s_CutoutMapID, map ? map : Texture2D.whiteTexture);
                    cmd.SetGlobalVector(s_CutoutMapSTID, st);
                    cmd.SetGlobalVector(s_CutoutParamsID, cutoutParams);
                    cmd.DrawRenderer(caster, m_MeshShadowCasterMaterial, sub, passOffset + (twoSided ? 3 : 2));
                }
            }
            if (copyFace) cmd.CopyTexture(m_QtsmMeshDepthFaceRT, 0, 0, m_QtsmMeshDepthRT, slice, 0);
        }

        internal void TickStaticBufferRelease()
        {
            if (!releaseTransientBuffersWhenStatic || forceCubemapRenderForDebug || !HasValidShadowMap ||
                m_IdleFramesSinceBake >= kIdleFramesBeforeRelease || m_LastShadowFrame == Time.renderedFrameCount)
                return;

            m_LastShadowFrame = Time.renderedFrameCount;
            if (++m_IdleFramesSinceBake >= kIdleFramesBeforeRelease)
                CleanupTransientBuffers();
        }

        internal void SetGlobalShadowParameters(CommandBuffer cmd, bool normalizePhysicalIntensity = false)
        {
            bool multiLight = IsMultiLightActive;
            cmd.SetGlobalInteger(s_GSMultiLightModeID, multiLight ? 1 : 0);
            cmd.SetGlobalInteger(s_GSMultiLightCountID, multiLight ? m_MultiLightCount : 0);
            if (multiLight)
            {
                SetMultiLightParameters(cmd, normalizePhysicalIntensity);
                return;
            }
            if (!HasValidLegacyLightSource) return;
            int res = EffectiveResolution;
            float near = GetEffectiveNearPlane();
            float far = GetEffectiveFarPlane();

            cmd.SetGlobalVector(s_PointLightPositionID_Main, EffectiveLightTransform.position);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);

            cmd.SetGlobalFloat(s_LightBrightnessID_Main, lightBrightness);
            Color directLight = Color.white * lightBrightness;
            if (pointLight != null && syncUnityLightSettings)
            {
                // pointLight.color is sRGB (gamma), while CorrelatedColorTemperatureToRGB returns linear RGB.
                Color lightColor = useLinearLighting ? pointLight.color.linear : pointLight.color;
                if (pointLight.useColorTemperature)
                {
                    Color cctLinear = Mathf.CorrelatedColorTemperatureToRGB(pointLight.colorTemperature);
                    lightColor *= useLinearLighting ? cctLinear : cctLinear.gamma;
                }
                float intensity = normalizePhysicalIntensity && pointLight.intensity > 50f ? 1f : Mathf.Max(0f, pointLight.intensity);
                directLight = lightColor * (intensity * lightBrightness);
            }
            cmd.SetGlobalVector(s_PointLightColorID_Main,
                new Vector4(directLight.r, directLight.g, directLight.b, useLinearLighting ? 1.0f : 0.0f));

            float range = GetEffectiveAttenuationRange();
            float inverseRangeSquared = enableDistanceAttenuation ? 1.0f / (range * range) : 0.0f;
            float softeningSquared = Mathf.Max(1e-4f, attenuationSoftening * attenuationSoftening);
            cmd.SetGlobalVector(s_PointLightAttenParamsID_Main, new Vector4(inverseRangeSquared, softeningSquared, shadowFarFadeStart, 0.0f));

            SetCommonShadowParameters(cmd, EffectiveShadowBackendMode, res, false, false);
            cmd.SetGlobalVector(s_LightZBufferParamsID_Main, ComputeZBufferParams(near, far));
        }

        void SetMultiLightParameters(CommandBuffer cmd, bool normalizePhysicalIntensity)
        {
            System.Array.Clear(m_LightPosType, 0, kMaxLightSlots);
            System.Array.Clear(m_LightDirSpot, 0, kMaxLightSlots);
            System.Array.Clear(m_LightColorStrength, 0, kMaxLightSlots);
            System.Array.Clear(m_LightAttenParams, 0, kMaxLightSlots);
            System.Array.Clear(m_LightSliceInfo, 0, kMaxLightSlots);
            System.Array.Clear(m_LightNearFarBias, 0, kMaxLightSlots);
            System.Array.Clear(m_ProjSliceView, 0, kMaxProjSlices);
            System.Array.Clear(m_ProjSliceVP, 0, kMaxProjSlices);
            System.Array.Clear(m_ProjSliceDepthRange, 0, kMaxProjSlices);
            Vector4 cameraPosition = Vector4.zero, cameraForward = Vector4.zero;
            bool hasDynamicLit = false, hasShadowCatcher = false;
            float softeningSquared = Mathf.Max(1e-4f, attenuationSoftening * attenuationSoftening);
            for (int i = 0; i < m_MultiLightCount; i++)
            {
                ref var state = ref m_MultiLights[i];
                var light = state.Entry.light;
                if (!light) continue;
                ref readonly var fit = ref state.PublishedFit;
                var type = state.Type;
                bool directional = type == LightType.Directional;
                bool spot = type == LightType.Spot;
                var positionOrDirection = directional ? fit.Forward : fit.Position;
                m_LightPosType[i] = new Vector4(positionOrDirection.x, positionOrDirection.y, positionOrDirection.z,
                    directional ? 2f : spot ? 1f : 0f);
                m_LightDirSpot[i] = new Vector4(fit.Forward.x, fit.Forward.y, fit.Forward.z, state.ProjBase);

                var color = light.color.linear;
                if (light.useColorTemperature) color *= Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature);
                float intensity = Mathf.Max(0f, light.intensity);
                // Use the same units as the captured ambient. DynamicLit's HDRP remap has abrupt thresholds.
                float catcherWeight = state.Entry.CatcherWeight(color, intensity * lightBrightness);
                if (normalizePhysicalIntensity)
                {
                    if (directional && intensity > 20f) intensity = Mathf.Clamp(intensity / 100000f, 0.05f, 4f);
                    else if (!directional && intensity > 100f) intensity = 0.08f * Mathf.Sqrt(intensity);
                }
                color *= intensity * lightBrightness;
                m_LightColorStrength[i] = new Vector4(color.r, color.g, color.b,
                    state.Published ? Mathf.Clamp01(state.Entry.shadowStrength) : 0f);

                float near = fit.First.Near, far = fit.First.Far;
                m_LightNearFarBias[i] = new Vector4(near, far, shadowBias, lightRadius);
                m_LightSliceInfo[i] = new Vector4(state.Published ? state.QtsmBase : -1,
                    state.Published && state.MeshValid ? state.MeshBase : -1, catcherWeight, (int)state.Entry.role);
                hasShadowCatcher |= state.Entry.role == ShadowLightRole.ShadowCatcher;
                hasDynamicLit |= state.Entry.role == ShadowLightRole.DynamicLit;
                if (directional)
                {
                    cameraPosition = fit.RefCameraPosition;
                    cameraForward = fit.RefCameraForward;
                    m_LightAttenParams[i] = new Vector4(cameraForward.w, cameraPosition.w, shadowFarFadeStart, fit.CascadeOverlap);
                }
                else if (spot)
                {
                    float outerHalfAngle = Mathf.Atan(1f / fit.First.RawProjection.m11);
                    float innerHalfAngle = light.innerSpotAngle > 0f
                        ? Mathf.Min(outerHalfAngle, light.innerSpotAngle * 0.5f * Mathf.Deg2Rad) : outerHalfAngle * 0.75f;
                    m_LightAttenParams[i] = new Vector4(1f / (far * far), softeningSquared, Mathf.Cos(innerHalfAngle), Mathf.Cos(outerHalfAngle));
                }
                else
                    m_LightAttenParams[i] = new Vector4(1f / (far * far), softeningSquared, shadowFarFadeStart, far);

                if (state.ProjBase < 0) continue;
                for (int slice = 0; slice < state.SliceCount; slice++)
                {
                    var projection = state.GetSlice(slice, fit);
                    int index = state.ProjBase + slice;
                    m_ProjSliceView[index] = projection.View;
                    m_ProjSliceVP[index] = projection.RawProjection * projection.View;
                    m_ProjSliceDepthRange[index] = new Vector4(projection.Near, projection.Far, projection.WorldTexelSize,
                        directional ? 1f : 0f);
                }
            }
            cmd.SetGlobalVectorArray(s_GSLightPosTypeID, m_LightPosType);
            cmd.SetGlobalVectorArray(s_GSLightDirSpotID, m_LightDirSpot);
            cmd.SetGlobalVectorArray(s_GSLightColorStrengthID, m_LightColorStrength);
            cmd.SetGlobalVectorArray(s_GSLightAttenParamsID, m_LightAttenParams);
            cmd.SetGlobalVectorArray(s_GSLightSliceInfoID, m_LightSliceInfo);
            cmd.SetGlobalVectorArray(s_GSLightNearFarBiasID, m_LightNearFarBias);
            cmd.SetGlobalMatrixArray(s_GSProjSliceViewID, m_ProjSliceView);
            cmd.SetGlobalMatrixArray(s_GSProjSliceVPID, m_ProjSliceVP);
            cmd.SetGlobalVectorArray(s_GSProjSliceDepthRangeID, m_ProjSliceDepthRange);
            cmd.SetGlobalVector(s_GSDirRefCamPosID, cameraPosition);
            cmd.SetGlobalVector(s_GSDirRefCamForwardID, cameraForward);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.QtsmHasMeshDepth, m_MultiMeshSlices > 0 ? 1 : 0);
            SetContacts(cmd, hasShadowCatcher);
            SetCommonShadowParameters(cmd, ShadowBackendMode.QuantileTransmittance, Mathf.Max(1, m_MultiResolution), hasDynamicLit, hasShadowCatcher);
        }

        const int kMaxContacts = 4;
        readonly Vector4[] m_Contacts = new Vector4[3 * kMaxContacts];
        int m_ContactCount;

        void SetContacts(CommandBuffer cmd, bool hasCatcher)
        {
            m_ContactCount = hasCatcher ? CollectContacts() : 0;
            cmd.SetGlobalVector(s_GSContactParamsID, new Vector4(m_ContactCount, Mathf.Clamp01(contactShadowStrength), 0f, 0f));
            if (m_ContactCount > 0) cmd.SetGlobalVectorArray(s_GSContactsID, m_Contacts);
        }

        internal int CollectContacts()
        {
            int count = 0;
#if ENABLE_PHYSICS
            if (!enableMeshShadowCasting || !(contactShadowStrength > 0f))
                return 0;
            for (int i = 0; contactShadowCasters != null && i < contactShadowCasters.Length; i++)
            {
                var caster = contactShadowCasters[i];
                if (!caster || !caster.enabled || !caster.gameObject.activeInHierarchy ||
                    caster.shadowCastingMode == ShadowCastingMode.Off ||
                    (meshShadowCasterLayers.value & (1 << caster.gameObject.layer)) == 0 ||
                    System.Array.IndexOf(contactShadowCasters, caster, 0, i) >= 0)
                    continue;

                var tr = caster.transform;
                var ext = caster.localBounds.extents;
                var right = tr.TransformVector(ext.x, 0f, 0f);
                var forward = tr.TransformVector(0f, 0f, ext.z);
                if (right.sqrMagnitude > forward.sqrMagnitude) (right, forward) = (forward, right);
                float width = right.magnitude;
                var bounds = caster.bounds;
                if (width < 1e-4f || !caster.gameObject.scene.GetPhysicsScene().Raycast(bounds.center, Vector3.down,
                    out var hit, bounds.extents.y + 3f * width, contactShadowLayers, QueryTriggerInteraction.Ignore))
                    continue;

                // Use the support plane rather than mean splat depth, which can fall behind a dark floor.
                var normal = hit.normal;
                float height = Mathf.Abs(Vector3.Dot(tr.TransformVector(0f, ext.y, 0f), normal)) +
                    Mathf.Abs(Vector3.Dot(right, normal)) + Mathf.Abs(Vector3.Dot(forward, normal));
                // A rolling sphere's support does not change when its local bounding box rotates.
                if (caster.TryGetComponent<SphereCollider>(out var sphere) && sphere.enabled && !sphere.isTrigger)
                {
                    height = width;
                    forward = Vector3.zero;
                }
                StoreContact(count++, hit, bounds.center, forward, width, height);
                if (count == kMaxContacts) return count;
            }
            for (int i = 0; contactShadowSoles != null && i < contactShadowSoles.Length; i++)
            {
                var sole = contactShadowSoles[i];
                if (!sole || !sole.gameObject.activeInHierarchy ||
                    (meshShadowCasterLayers.value & (1 << sole.gameObject.layer)) == 0 ||
                    System.Array.IndexOf(contactShadowSoles, sole, 0, i) >= 0)
                    continue;

                float width = sole.TransformVector(0.5f, 0f, 0f).magnitude;
                var forward = sole.TransformVector(0f, 0f, 0.5f);
                // Start above the sole so a small animation undershoot still finds the floor.
                if (width < 1e-4f || forward.sqrMagnitude < 1e-8f ||
                    !sole.gameObject.scene.GetPhysicsScene().Raycast(sole.position + Vector3.up * width,
                        Vector3.down, out var hit, 4f * width, contactShadowLayers, QueryTriggerInteraction.Ignore))
                    continue;
                StoreContact(count++, hit, sole.position, forward, width, 0f);
                if (count == kMaxContacts) break;
            }
#endif
            return count;
        }

#if ENABLE_PHYSICS
        void StoreContact(int index, RaycastHit hit, Vector3 origin, Vector3 forward, float width, float height)
        {
            var normal = hit.normal;
            var axis = Vector3.ProjectOnPlane(forward, normal);
            float distance = Vector3.Dot(origin - hit.point, normal);
            var center = origin - distance * normal;
            int k = index * 3;
            m_Contacts[k] = new Vector4(center.x, center.y, center.z, width);
            m_Contacts[k + 1] = axis.normalized * Mathf.Max(0f, axis.magnitude - width);
            m_Contacts[k + 1].w = Mathf.Clamp01(1f - height / width);
            m_Contacts[k + 2] = new Vector4(normal.x, normal.y, normal.z, Mathf.Max(0f, distance - height) / width);
        }
#endif

        void SetCommonShadowParameters(CommandBuffer cmd, ShadowBackendMode backend, int res, bool hasDynamicLit, bool hasShadowCatcher)
        {
            cmd.SetGlobalFloat(s_ShadowBiasID_Main, shadowBias);
            cmd.SetGlobalFloat(s_ShadowBrightnessID_Main, shadowBrightness);
            float pcfRadius = shadowSoftnessQuality == ShadowSoftnessQuality.Hard ? 0.0f : Mathf.Max(0.0f, pcfFilterRadius);
            cmd.SetGlobalVector(s_ShadowPcfParamsID_Main, new Vector4(pcfRadius,
                1.0f / res, Mathf.Max(0.0f, shadowDistanceBiasScale), (float)shadowSoftnessQuality));
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.ShadowEnabled, 1);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.ShadowBackendMode, (int)backend);
            cmd.SetGlobalVector(GaussianSplatRenderer.Props.QtsmParams, new Vector4(res, 1f / res, hasDynamicLit ? 1f : 0f, hasShadowCatcher ? 1f : 0f));
            cmd.SetGlobalVector(s_GSDepthFilterParamsID, new Vector4(receiverDepthAlphaCutoff, receiverDepthAlphaPower, 0f, 0f));
            cmd.SetGlobalVector(s_ShadowReceiverParamsID, new Vector4(shadowNormalBias, shadowVarianceBias, enablePCSS ? 1f : 0f, lightRadius));
            Color tint = shadowTintColor.linear;
            cmd.SetGlobalVector(s_ShadowTintColorID, new Vector4(tint.r, tint.g, tint.b, bakedShadowPreserve));
        }

        internal static Vector4 ComputeSoftDepthOrthoParams(Camera cam) =>
            new Vector4(cam.orthographic ? 1f : 0f, cam.nearClipPlane, cam.farClipPlane, 0f);

        internal static Vector4 ComputeZBufferParams(float near, float far)
        {
            float ratio = far / near;
            float x = SystemInfo.usesReversedZBuffer ? ratio - 1f : 1f - ratio;
            float y = SystemInfo.usesReversedZBuffer ? 1f : ratio;
            return new Vector4(x, y, x / far, y / far);
        }

        internal Material GetOrCreateDeferredShadowMaterial()
        {
            var shader = ResolveDeferredShadowShader();
            if (m_DeferredShadowMaterial && m_DeferredShadowMaterial.shader != shader)
                DestroyDeferredShadowMaterial();
            if (!m_DeferredShadowMaterial && shader)
                m_DeferredShadowMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            return m_DeferredShadowMaterial;
        }

        private static void DestroyResource(Object resource)
        {
            if (!resource) return;
            if (Application.isPlaying) Destroy(resource);
            else DestroyImmediate(resource);
        }

        private void DestroyDeferredShadowMaterial()
        {
            DestroyResource(m_DeferredShadowMaterial);
            m_DeferredShadowMaterial = null;
        }

        internal bool DispatchExtractSceneDepth(CommandBuffer cmd, RenderTargetIdentifier srcDepth, TextureDimension srcDim,
            bool isMsaa, int arraySlice, RenderTargetIdentifier dstDepth2D, Vector2Int size) =>
            DispatchExtractSceneDepth(cmd, GetOrCreateDeferredShadowMaterial(), srcDepth, srcDim, isMsaa, arraySlice, dstDepth2D, size);

        internal static bool DispatchExtractSceneDepth(CommandBuffer cmd, Material deferredMat, RenderTargetIdentifier srcDepth,
            TextureDimension srcDim, bool isMsaa, int arraySlice, RenderTargetIdentifier dstDepth2D, Vector2Int size)
        {
            if (!deferredMat)
                return false;

            // Unity represents multisampled arrays as Tex2DArray with separate MSAA state.
            bool isArray = srcDim == TextureDimension.Tex2DArray;
            int pass = isMsaa ? (isArray ? 7 : 6) : (isArray ? 8 : 9);
            if (deferredMat.passCount <= pass)
                return false;

            int sourceId = isMsaa
                ? (isArray ? GaussianSplatRenderer.Props.MsaaDepthArrayTexture : GaussianSplatRenderer.Props.MsaaDepthTexture)
                : (isArray ? GaussianSplatRenderer.Props.DepthArrayTexture : GaussianSplatRenderer.Props.CameraDepthTexture);
            cmd.SetGlobalTexture(sourceId, srcDepth);
            if (isArray)
                cmd.SetGlobalInteger(GaussianSplatRenderer.Props.DepthArraySlice, Mathf.Max(0, arraySlice));
            DrawFullscreenPass(cmd, deferredMat, pass, dstDepth2D, size);
            return true;
        }

        internal bool DispatchDeferredShadowPasses(CommandBuffer cmd, Camera cam, Matrix4x4 viewMatrix, Matrix4x4 gpuProjMatrix,
            RenderTargetIdentifier splatRT, RenderTargetIdentifier depthRT, RenderTargetIdentifier shadowMaskRT,
            RenderTargetIdentifier shadowTempRT, RenderTargetIdentifier fullResShadowMaskRT, RenderTargetIdentifier targetColorRT,
            RenderTargetIdentifier cameraDepthRT, Vector2 depthRtScale, Vector2Int viewportSize, Vector2 shadowMaskScale, Vector2Int shadowMaskSize,
            bool allowMeshReceive = true, Vector2Int? targetViewportSize = null, Matrix4x4? sceneDepthProjMatrix = null)
        {
            if (!DispatchDeferredShadowMask(cmd, cam, viewMatrix, gpuProjMatrix, depthRT, shadowMaskRT, shadowTempRT,
                    fullResShadowMaskRT, depthRtScale, viewportSize, shadowMaskScale, shadowMaskSize, sceneDepthProjMatrix))
                return false;
            if (DispatchDeferredDebugView(cmd, targetColorRT, viewportSize, targetViewportSize))
                return true;
            if (allowMeshReceive)
                DispatchMeshReceiveShadow(cmd, splatRT, cameraDepthRT, targetColorRT, viewportSize);
            return false;
        }

        internal bool DispatchDeferredShadowMask(CommandBuffer cmd, Camera cam, Matrix4x4 viewMatrix, Matrix4x4 gpuProjMatrix,
            RenderTargetIdentifier depthRT, RenderTargetIdentifier shadowMaskRT, RenderTargetIdentifier shadowTempRT,
            RenderTargetIdentifier fullResShadowMaskRT, Vector2 depthRtScale, Vector2Int viewportSize, Vector2 shadowMaskScale,
            Vector2Int shadowMaskSize, Matrix4x4? sceneDepthProjMatrix = null)
        {
            var mat = GetOrCreateDeferredShadowMaterial();
            if (!mat)
            {
                GaussianSplatRenderSystem.instance.SetShadowDisabledGlobals(cmd);
                return false;
            }
            var cameraToWorld = viewMatrix.inverse;
            Vector3 pos = cameraToWorld.GetColumn(3);
            var effectiveSceneProj = sceneDepthProjMatrix ?? gpuProjMatrix;
            cmd.SetGlobalTexture(s_GaussianDepthRTID, depthRT);
            cmd.SetGlobalVector(s_GSDepthRTScaleID, new Vector4(depthRtScale.x, depthRtScale.y, viewportSize.x, viewportSize.y));
            cmd.SetGlobalVector(s_GSShadowMaskScaleID, new Vector4(shadowMaskScale.x, shadowMaskScale.y, shadowMaskSize.x, shadowMaskSize.y));
            cmd.SetGlobalMatrix(s_GSCameraInvProjID, gpuProjMatrix.inverse);
            cmd.SetGlobalMatrix(s_GSCameraToWorldID, cameraToWorld);
            cmd.SetGlobalMatrix(s_GSCameraInvVPID, (gpuProjMatrix * viewMatrix).inverse);
            cmd.SetGlobalMatrix(s_GSSceneDepthInvProjID, effectiveSceneProj.inverse);
            cmd.SetGlobalMatrix(s_GSSceneDepthInvVPID, (effectiveSceneProj * viewMatrix).inverse);
            cmd.SetGlobalVector(s_GSCameraPosID, new Vector4(pos.x, pos.y, pos.z, cam.orthographic ? 1f : 0f));
            cmd.SetGlobalVector(s_GSShadowDenoiseParamsID, new Vector4(denoiserDepthSigma, denoiserNormalPower, meshShadowStrength, 0f));
            cmd.SetGlobalInteger(s_GSDebugViewModeID, (int)debugViewMode);

            DrawFullscreenPass(cmd, mat, 0, shadowMaskRT, shadowMaskSize);
            if (enableDenoiser && debugViewMode != ShadowDebugViewMode.RawShadow)
            {
                cmd.SetGlobalTexture(s_GSShadowSourceRTID, shadowMaskRT);
                DrawFullscreenPass(cmd, mat, 1, shadowTempRT, shadowMaskSize);
                cmd.SetGlobalTexture(s_GSShadowSourceRTID, shadowTempRT);
                DrawFullscreenPass(cmd, mat, 2, shadowMaskRT, shadowMaskSize);
            }
            if (halfResShadow && shadowMaskSize != viewportSize)
            {
                cmd.SetGlobalTexture(s_GSShadowSourceRTID, shadowMaskRT);
                DrawFullscreenPass(cmd, mat, 3, fullResShadowMaskRT, viewportSize);
                cmd.SetGlobalTexture(s_ShadowMaskRTID, fullResShadowMaskRT);
            }
            else cmd.SetGlobalTexture(s_ShadowMaskRTID, shadowMaskRT);

            return true;
        }

        internal bool DispatchDeferredDebugView(CommandBuffer cmd, RenderTargetIdentifier targetColorRT, Vector2Int viewportSize,
            Vector2Int? targetViewportSize = null, int targetSlice = -1)
        {
            if (debugViewMode == ShadowDebugViewMode.None)
                return false;
            var mat = GetOrCreateDeferredShadowMaterial();
            if (!mat)
                return false;

            var finalViewport = targetViewportSize ?? viewportSize;
            cmd.SetGlobalVector(CompositeViewportId, new Vector4(finalViewport.x, finalViewport.y, viewportSize.x, viewportSize.y));
            DrawFullscreenPass(cmd, mat, 5, targetColorRT, finalViewport, targetSlice);
            cmd.SetGlobalVector(CompositeViewportId, Vector4.zero);
            return true;
        }

        internal void DispatchMeshReceiveShadow(CommandBuffer cmd, RenderTargetIdentifier splatRT,
            RenderTargetIdentifier cameraDepth2DRT, RenderTargetIdentifier targetColorRT, Vector2Int viewportSize, int targetSlice = -1)
        {
            if (!enableMeshShadowReceiving || meshShadowStrength <= 1e-4f)
                return;
            var mat = GetOrCreateDeferredShadowMaterial();
            if (!mat)
                return;

            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.GaussianSplatRT, splatRT);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.CameraDepthTexture, cameraDepth2DRT);
            DrawFullscreenPass(cmd, mat, 4, targetColorRT, viewportSize, targetSlice);
        }

        static void DrawFullscreenPass(CommandBuffer cmd, Material material, int pass, RenderTargetIdentifier target, Vector2Int size, int slice = -1)
        {
            if (slice >= 0)
                cmd.SetRenderTarget(target, 0, CubemapFace.Unknown, slice);
            else
                cmd.SetRenderTarget(target);
            cmd.SetViewport(new Rect(0, 0, size.x, size.y));
            cmd.DrawProcedural(Matrix4x4.identity, material, pass, MeshTopology.Triangles, 3, 1);
        }

        internal int GetTemporalShadowHash()
        {
            var hash = new System.HashCode();
            hash.Add(m_BakeVersion);
            bool multiLight = IsMultiLightActive;
            hash.Add(multiLight);
            if (multiLight)
            {
                if (m_ContactCount > 0)
                {
                    hash.Add(contactShadowStrength);
                    for (int k = 0; k < m_ContactCount * 3; k++) hash.Add(m_Contacts[k]);
                }
                hash.Add(m_MultiLightCount);
                for (int i = 0; i < m_MultiLightCount; i++)
                {
                    ref var state = ref m_MultiLights[i];
                    var light = state.Entry.light;
                    if (!light) continue;
                    hash.Add(light.GetInstanceID());
                    hash.Add(state.PublishedVersion);
                    hash.Add(state.Published);
                    hash.Add(light.transform.localToWorldMatrix);
                    hash.Add(light.color);
                    hash.Add(light.intensity);
                    hash.Add(light.useColorTemperature);
                    hash.Add(light.colorTemperature);
                    hash.Add(light.innerSpotAngle);
                    hash.Add(state.Entry.role);
                    hash.Add(state.Entry.shadowStrength);
                    hash.Add(state.Entry.catcherAmbientLuminance);
                    hash.Add(state.Entry.bakeMode);
                    hash.Add(state.PublishedFit.RefCameraPosition.w);
                    hash.Add(state.PublishedFit.RefCameraForward.w);
                    hash.Add(state.PublishedFit.CascadeOverlap);
                }
            }
            else
            {
                if (EffectiveLightTransform) hash.Add(EffectiveLightTransform.position);
                hash.Add(GetEffectiveNearPlane());
                hash.Add(GetEffectiveFarPlane());
                hash.Add(GetEffectiveAttenuationRange());
                hash.Add(pointLight ? (pointLight.color, pointLight.intensity, pointLight.useColorTemperature, pointLight.colorTemperature) : default);
            }
            hash.Add(lightBrightness);
            hash.Add(shadowBrightness);
            hash.Add(shadowTintColor);
            hash.Add(bakedShadowPreserve);
            hash.Add(shadowBias);
            hash.Add(pcfFilterRadius);
            hash.Add(shadowSoftnessQuality);
            hash.Add(shadowDistanceBiasScale);
            hash.Add(shadowNormalBias);
            hash.Add(shadowVarianceBias);
            hash.Add(enablePCSS);
            hash.Add(lightRadius);
            hash.Add(enableDistanceAttenuation);
            hash.Add(attenuationSoftening);
            hash.Add(shadowFarFadeStart);
            hash.Add(enableDenoiser);
            hash.Add(denoiserDepthSigma);
            hash.Add(denoiserNormalPower);
            hash.Add(halfResShadow);
            hash.Add(syncUnityLightSettings);
            hash.Add(useLinearLighting);
            return hash.ToHashCode();
        }

        static (int, int, GraphicsBuffer, GraphicsBuffer, float, float) GeometryState(GaussianSplatRenderer gs) =>
            (gs.GetInstanceID(), gs.splatCount, gs.GpuPosData, gs.GpuOtherData, gs.m_SplatScale, gs.m_OpacityScale);

        private bool HasSharedDataChanged()
        {
            if (m_TotalSplats != m_PreviousSplatCount || m_PreviousGeometry.Count != m_SplatRenderersScratch.Count ||
                !FloaterParams.Equals(m_PreviousFloaterParams))
                return true;
            for (int i = 0; i < m_PreviousGeometry.Count; i++)
                if (m_PreviousGeometry[i] != GeometryState(m_SplatRenderersScratch[i]))
                    return true;
            return false;
        }

        private static Mesh GetCasterMesh(Renderer renderer)
        {
            if (renderer is SkinnedMeshRenderer skinned) return skinned.sharedMesh;
            return renderer.TryGetComponent<MeshFilter>(out var filter) ? filter.sharedMesh : null;
        }

        private static bool IsAlphaClipped(Material material) => material &&
            (material.renderQueue >= (int)RenderQueue.AlphaTest || material.IsKeywordEnabled("_ALPHATEST_ON") ||
             (material.HasProperty("_AlphaClip") && material.GetFloat("_AlphaClip") > 0.5f) ||
             (material.HasProperty("_AlphaCutoffEnable") && material.GetFloat("_AlphaCutoffEnable") > 0.5f));

        private static bool IsDoubleSided(Material material) => material &&
            ((material.HasProperty("_Cull") && material.GetFloat("_Cull") < 0.5f) ||
             (material.HasProperty("_DoubleSidedEnable") && material.GetFloat("_DoubleSidedEnable") > 0.5f));

        private static bool TryGetFloat(MaterialPropertyBlock properties, Material material, string name, out float value)
        {
            if (properties != null && properties.HasFloat(name))
            {
                value = properties.GetFloat(name);
                return true;
            }
            if (material.HasProperty(name))
            {
                value = material.GetFloat(name);
                return true;
            }
            value = default;
            return false;
        }

        private void ResolveCutoutInputs(Renderer caster, int submeshIndex, Material material, out Texture map, out Vector4 st,
            out Vector4 cutoutParams)
        {
            MaterialPropertyBlock properties = null;
            if (caster.HasPropertyBlock())
            {
                properties = m_CasterMpbScratch ??= new MaterialPropertyBlock();
                caster.GetPropertyBlock(properties, submeshIndex);
                if (properties.isEmpty)
                    caster.GetPropertyBlock(properties);
            }

            map = Texture2D.whiteTexture;
            st = new Vector4(1f, 1f, 0f, 0f);
            foreach (var property in s_CutoutMaps)
            {
                bool materialHasMap = material.HasProperty(property.Map);
                bool blockHasMap = properties != null && properties.HasTexture(property.Map);
                if (!materialHasMap && !blockHasMap)
                    continue;

                map = blockHasMap ? properties.GetTexture(property.Map) : material.GetTexture(property.Map);
                if (properties != null && properties.HasVector(property.ST))
                    st = properties.GetVector(property.ST);
                else if (materialHasMap)
                {
                    var scale = material.GetTextureScale(property.Map);
                    var offset = material.GetTextureOffset(property.Map);
                    st = new Vector4(scale.x, scale.y, offset.x, offset.y);
                }
                break;
            }

            bool useShadowThreshold = TryGetFloat(properties, material, "_UseShadowThreshold", out float useShadowCutoff) && useShadowCutoff > 0.5f;
            if (!(useShadowThreshold && TryGetFloat(properties, material, "_AlphaCutoffShadow", out float cutoff)) &&
                !TryGetFloat(properties, material, "_Cutoff", out cutoff) &&
                !TryGetFloat(properties, material, "_AlphaCutoff", out cutoff))
                cutoff = 0.5f;
            float baseAlpha = properties != null && properties.HasColor("_BaseColor") ? properties.GetColor("_BaseColor").a
                : properties != null && properties.HasColor("_Color") ? properties.GetColor("_Color").a
                : material.HasProperty("_BaseColor") ? material.GetColor("_BaseColor").a
                : material.HasProperty("_Color") ? material.GetColor("_Color").a : 1f;
            TryGetFloat(properties, material, "_AlphaRemapMin", out float alphaRemapMin);
            if (!TryGetFloat(properties, material, "_AlphaRemapMax", out float alphaRemapMax))
                alphaRemapMax = 1f;
            cutoutParams = new Vector4(cutoff, baseAlpha, alphaRemapMin, alphaRemapMax);
        }

        Renderer[] GetSceneMeshRenderers()
        {
            int frame = Time.renderedFrameCount;
            if (m_SceneMeshRenderers == null || m_SceneMeshFrame != frame)
            {
                m_SceneMeshRenderers = Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);
                m_SceneMeshFrame = frame;
            }
            return m_SceneMeshRenderers;
        }

        private int GetSkinnedPoseHash(SkinnedMeshRenderer skinned, Mesh mesh, out bool untrackedDynamic)
        {
            // shortcut: same-mesh bone rebinds need MarkShadowsDirty until rebinds can be detected without allocations.
            if (!m_SkinnedBones.TryGetValue(skinned, out var cached) || cached.Mesh != mesh)
                m_SkinnedBones[skinned] = cached = (mesh, skinned.bones);

            var poseHash = new System.HashCode();
            var rootBone = skinned.rootBone;
            poseHash.Add(rootBone ? rootBone.localToWorldMatrix : Matrix4x4.identity);
            poseHash.Add(skinned.localBounds);
            if (cached.Bones != null)
                foreach (var bone in cached.Bones)
                    if (bone)
                        poseHash.Add(bone.localToWorldMatrix);

            int blendShapeCount = mesh.blendShapeCount;
            for (int b = 0; b < blendShapeCount; ++b)
                poseHash.Add(skinned.GetBlendShapeWeight(b));

            untrackedDynamic = (cached.Bones == null || cached.Bones.Length == 0) && blendShapeCount == 0;
            return poseHash.ToHashCode();
        }

        private int ComputeMeshMaterialHash(Renderer caster, Mesh mesh)
        {
            caster.GetSharedMaterials(m_MeshMaterialScratch);
            var materialHash = new System.HashCode();
            for (int sub = 0; sub < mesh.subMeshCount; ++sub)
            {
                var material = sub < m_MeshMaterialScratch.Count ? m_MeshMaterialScratch[sub] : null;
                bool twoSided = caster.shadowCastingMode == ShadowCastingMode.TwoSided || IsDoubleSided(material);
                bool alphaClip = IsAlphaClipped(material);
                materialHash.Add(System.HashCode.Combine(material ? material.GetInstanceID() : 0,
                    material ? material.shader : null, material ? material.renderQueue : 0, twoSided, alphaClip));
                if (alphaClip)
                {
                    ResolveCutoutInputs(caster, sub, material, out var map, out var st, out var cutoutParams);
                    materialHash.Add(System.HashCode.Combine(map ? map.GetInstanceID() : 0, map ? map.updateCount : 0u, st, cutoutParams));
                }
            }
            return materialHash.ToHashCode();
        }

        private void CollectLightMeshCasters(Vector3 lightPos, float far, out int stateHash) =>
            CollectLightMeshCasters(GetSceneMeshRenderers(),
                new Bounds(lightPos, Vector3.one * (far * 2f)), out stateHash);

        private void CollectLightMeshCasters(Renderer[] renderers, Bounds lightBounds, out int stateHash)
        {
            int frame = Time.renderedFrameCount;
            if (m_CasterHashFrame != frame)
            {
                m_CasterHashCache.Clear();
                m_CasterHashFrame = frame;
            }
            foreach (var pair in m_SkinnedBones)
                if (!pair.Key || !pair.Value.Mesh) m_DeadSkinnedCasters.Add(pair.Key);
            foreach (var caster in m_DeadSkinnedCasters) m_SkinnedBones.Remove(caster);
            m_DeadSkinnedCasters.Clear();
            m_MeshCasterScratch.Clear();
            m_HasUntrackedDynamicMeshCasters = false;
            stateHash = 0;
            foreach (var caster in renderers)
            {
                if (!caster || !(caster is MeshRenderer or SkinnedMeshRenderer) || !caster.enabled || !caster.gameObject.activeInHierarchy ||
                    caster.shadowCastingMode == ShadowCastingMode.Off || (meshShadowCasterLayers.value & (1 << caster.gameObject.layer)) == 0 ||
                    !caster.bounds.Intersects(lightBounds)) continue;
                var mesh = GetCasterMesh(caster);
                if (!mesh) continue;
                m_MeshCasterScratch.Add(caster);
                int casterId = caster.GetInstanceID();
                int meshId = mesh.GetInstanceID();
                if (!m_CasterHashCache.TryGetValue(casterId, out var cached) || cached.Renderer != caster || cached.MeshId != meshId)
                {
                    int materialHash = ComputeMeshMaterialHash(caster, mesh);
                    int poseHash = 0;
                    bool untracked = false;
                    if (caster is SkinnedMeshRenderer skinned)
                        poseHash = GetSkinnedPoseHash(skinned, mesh, out untracked);
                    cached = new CasterHashCacheEntry
                    {
                        Renderer = caster, MeshId = meshId, MaterialHash = materialHash, PoseHash = poseHash, UntrackedDynamic = untracked
                    };
                    m_CasterHashCache[casterId] = cached;
                }
                m_HasUntrackedDynamicMeshCasters |= cached.UntrackedDynamic;
                // Unsorted scene queries can return static casters in a different order.
                stateHash = unchecked(stateHash + System.HashCode.Combine(casterId, caster.transform.localToWorldMatrix,
                    caster.bounds, caster.shadowCastingMode, meshId, mesh.subMeshCount, cached.PoseHash, cached.MaterialHash));
            }
        }

        private bool HasLightViewChanged()
        {
            if (enableMeshShadowCasting)
            {
                CollectLightMeshCasters(EffectiveLightTransform.position, GetEffectiveFarPlane(), out m_MeshCasterHash);
                bool hasSplatOnlyCopy = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance ? m_QtsmHasMeshDepth : m_SplatOnlyShadowCubemapRT && m_SplatOnlyShadowCubemapRT.IsCreated();
                bool needSplatOnlyCopy = m_MeshCasterScratch.Count > 0 && (EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth || ResolveMeshShadowCasterShader());
                var bakedShader = m_MeshShadowCasterMaterial ? m_MeshShadowCasterMaterial.shader : null;
                if (m_PreviousMeshCasterHash != m_MeshCasterHash || needSplatOnlyCopy != hasSplatOnlyCopy ||
                    (m_MeshCasterScratch.Count > 0 && ResolveMeshShadowCasterShader() != bakedShader))
                    return true;
            }
            if (HasSharedDataChanged()) return true;
            for (int i = 0; i < m_PreviousMatrices.Count; i++)
                if (!m_PreviousMatrices[i].Equals(m_SplatRenderersScratch[i].transform.localToWorldMatrix))
                    return true;
            return !CasterParams.Equals(m_PreviousCasterParams) ||
                   enableMeshShadowCasting != m_PreviousMeshCasting || meshShadowCasterLayers.value != m_PreviousCasterLayers.value ||
                   m_PreviousLightPosition != EffectiveLightTransform.position ||
                   m_PreviousBackend != EffectiveShadowBackendMode || m_PreviousResolution != EffectiveResolution ||
                   m_PreviousNear != GetEffectiveNearPlane() ||
                   m_PreviousFar != GetEffectiveFarPlane() ||
                   m_PreviousAlpha != shadowAlphaCutoff ||
                   (EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth &&
                    (m_ShadowCasterMaterial == null || m_ShadowCasterMaterial.shader != ResolveShadowCasterShader()));
        }

        private void UpdatePreviousSettings(bool castMeshes)
        {
            m_PreviousLightPosition = EffectiveLightTransform.position;
            m_PreviousBackend = EffectiveShadowBackendMode;
            m_PreviousResolution = EffectiveResolution;
            m_PreviousNear = GetEffectiveNearPlane();
            m_PreviousFar = GetEffectiveFarPlane();
            m_PreviousMeshCasterHash = m_MeshCasterHash;
            m_PreviousMeshCasting = castMeshes;
            m_PreviousCasterLayers = meshShadowCasterLayers;
            RememberSplatInputs();
        }

        private void RememberSplatInputs()
        {
            m_PreviousCasterParams = CasterParams;
            m_PreviousFloaterParams = FloaterParams;
            m_PreviousAlpha = shadowAlphaCutoff;
            m_PreviousSplatCount = m_TotalSplats;
            m_PreviousGeometry.Clear();
            m_PreviousMatrices.Clear();
            foreach (var gs in m_SplatRenderersScratch)
            {
                m_PreviousGeometry.Add(GeometryState(gs));
                m_PreviousMatrices.Add(gs.transform.localToWorldMatrix);
            }
        }

        private bool EnsureShadowCasterMaterial()
        {
            var shader = ResolveShadowCasterShader();
            if (!shader)
            {
                if (!m_LoggedMissingShadowCasterShader)
                {
                    Debug.LogError($"[{nameof(GaussianSplatShadowRenderer)}] ShadowCasterShader is not assigned.", this);
                    m_LoggedMissingShadowCasterShader = true;
                }
                return false;
            }
            m_LoggedMissingShadowCasterShader = false;
            if (!m_ShadowCasterMaterial || m_ShadowCasterMaterial.shader != shader)
            {
                DestroyResource(m_ShadowCasterMaterial);
                m_ShadowCasterMaterial = new Material(shader) {
                    name = $"ShadowCasterSplat_Mat_{gameObject.GetInstanceID()}",
                    hideFlags = HideFlags.HideAndDontSave
                };
            }
            return true;
        }

        private void EnsureGpuResourcesForCompute(bool quantile)
        {
            int splatCount = m_TotalSplats;
            if (splatCount == 0) return;

            if (!quantile && (m_LightViewDataBuffer == null || !m_LightViewDataBuffer.IsValid() || m_LightViewDataBuffer.count != splatCount))
            {
                CleanupLightViewBuffer();
                m_LightViewDataBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, splatCount, kLightViewDataStride) { name = "LightViewDataBuffer_GSSR" };
            }

            if (m_SharedLightDataBuffer == null || !m_SharedLightDataBuffer.IsValid() || m_SharedLightDataBuffer.count != splatCount)
            {
                CleanupSharedLightBuffer();
                m_SharedLightDataBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, splatCount, kSharedLightDataStride) { name = "SharedLightDataBuffer_GSSR" };
                m_SharedDataDirty = true;
            }

            if (!quantile && (m_LightIndirectArgsBuffer == null || !m_LightIndirectArgsBuffer.IsValid()))
            {
                m_LightIndirectArgsBuffer?.Dispose();
                m_LightIndirectArgsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Structured, 5, sizeof(uint))
                    { name = "LightIndirectArgs_GSSR" };
            }
        }

        // UNITY_MATRIX_V 대체
        // Camera.worldToCameraMatrix는 카메라의 전방이 -Z축이 되는 OpenGL 표준 규칙을 따름
        // https://discussions.unity.com/t/unity-custom-camera-view-matrix-in-shader/533800/5
        private Matrix4x4 GetLightViewMatrixForFace(CubemapFace face) => HasValidLegacyLightSource
            ? GetLightViewMatrixForFace(face, EffectiveLightTransform.position)
            : Matrix4x4.identity;

        private static Matrix4x4 GetLightViewMatrixForFace(CubemapFace face, Vector3 position)
        {
            Vector3 right, up, forward;

            // Unity 큐브맵 렌더링 표준 좌표계 기준
            switch (face)
            {
                case CubemapFace.PositiveX: // +X
                    forward = Vector3.right;
                    up      = Vector3.down;
                    right   = Vector3.back;
                    break;
                case CubemapFace.NegativeX: // -X
                    forward = Vector3.left;
                    up      = Vector3.down;
                    right   = Vector3.forward;
                    break;
                case CubemapFace.PositiveY: // +Y
                    forward = Vector3.up;
                    up      = Vector3.forward;
                    right   = Vector3.right;
                    break;
                case CubemapFace.NegativeY: // -Y
                    forward = Vector3.down;
                    up      = Vector3.back;
                    right   = Vector3.right;
                    break;
                case CubemapFace.PositiveZ: // +Z
                    forward = Vector3.forward;
                    up      = Vector3.down;
                    right   = Vector3.right;
                    break;
                case CubemapFace.NegativeZ: // -Z
                    forward = Vector3.back;
                    up      = Vector3.down;
                    right   = Vector3.left;
                    break;
                default:
                    return Matrix4x4.identity;
            }

            // UNITY_MATRIX_V와 동일한 구조의 View Matrix를 직접 계산
            return BuildLightView(position, right, up, forward);
        }

        private static Matrix4x4 BuildLightView(Vector3 pos, Vector3 right, Vector3 up, Vector3 forward)
        {
            Matrix4x4 matrix = new Matrix4x4();

            // Rotation part (좌표축 변환)
            // m20 : Unity/OpenGL은 -Z를 바라보므로 forward에 - 붙임
            matrix.m00 = right.x;    matrix.m01 = right.y;    matrix.m02 = right.z;
            matrix.m10 = up.x;       matrix.m11 = up.y;       matrix.m12 = up.z;
            matrix.m20 = -forward.x; matrix.m21 = -forward.y; matrix.m22 = -forward.z;

            // Translation part (원점 이동)
            matrix.m03 = -Vector3.Dot(right, pos);
            matrix.m13 = -Vector3.Dot(up, pos);
            matrix.m23 = Vector3.Dot(forward, pos); // -(-forward.dot(pos)) 이므로 +가 됨

            matrix.m33 = 1.0f;

            return matrix;
        }

        private void CleanupResources()
        {
            DestroyDeferredShadowMaterial();
            DestroyResource(m_MeshShadowCasterMaterial);
            m_MeshShadowCasterMaterial = null;
            m_SplatRenderersScratch.Clear();
            m_AdmittedLights.Clear();
            m_AutoLightCandidates.Clear();
            System.Array.Clear(m_MultiLights, 0, m_MultiLights.Length);
            System.Array.Clear(m_PreviousMultiLights, 0, m_PreviousMultiLights.Length);
            m_AutoAdmissionFrame = -1;
            System.Array.Clear(m_ReferenceCameras, 0, m_ReferenceCameras.Length);
            m_SceneLights = null;
            m_SceneMeshRenderers = null;
            m_MultiLightCount = m_MultiQtsmSlices = m_MultiMeshSlices = 0;
            m_BakedMultiLight = m_ShadowMapValid = false;
            m_PreviousGeometry.Clear();
            m_PreviousMatrices.Clear();
            m_MeshCasterScratch.Clear();
            m_MeshMaterialScratch.Clear();
            m_CasterHashCache.Clear();
            m_CasterHashFrame = -1;
            m_SkinnedBones.Clear();
            ReleaseQtsmResources();
            CleanupShadowCubemap();
            CleanupTransientBuffers();

            DestroyResource(m_ShadowCasterMaterial);
            m_ShadowCasterMaterial = null;
        }

        internal Texture GetSplatOnlyShadowCubemap(RenderTexture combinedCubemap) =>
            enableMeshShadowCasting && m_SplatOnlyShadowCubemapRT && m_SplatOnlyShadowCubemapRT.IsCreated()
                ? m_SplatOnlyShadowCubemapRT : combinedCubemap;

        private void ReleaseSplatOnlyCubemap() => ReleaseTexture(ref m_SplatOnlyShadowCubemapRT);

        private void CleanupShadowCubemap()
        {
            ReleaseSplatOnlyCubemap();
            ReleaseTexture(ref m_ShadowCubemapRT);
            m_ShadowMapValid = false;
        }
        internal RenderTexture GetOrCreateShadowCubemap()
        {
            var desc = GetShadowFaceDescriptor();
            bool needsRecreate = m_ShadowCubemapRT == null ||
                                 !m_ShadowCubemapRT.IsCreated() ||
                                 m_ShadowCubemapRT.width != desc.width ||
                                 m_ShadowCubemapRT.height != desc.height ||
                                 m_ShadowCubemapRT.graphicsFormat != desc.graphicsFormat ||
                                 m_ShadowCubemapRT.depthStencilFormat != desc.depthStencilFormat;
            if (needsRecreate)
            {
                CleanupShadowCubemap();
                m_ShadowCubemapRT = new RenderTexture(desc)
                {
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    name = $"ShadowCubemap_{gameObject.GetInstanceID()}",
                    hideFlags = HideFlags.HideAndDontSave
                };
                if (!m_ShadowCubemapRT.Create())
                {
                    Debug.LogError($"[{nameof(GaussianSplatShadowRenderer)}] Failed to create the shadow cubemap RenderTexture.", this);
                    CleanupShadowCubemap();
                    return null;
                }
                m_ShadowMapValid = false;
            }
            return m_ShadowCubemapRT;
        }
        internal bool HasValidShadowMap => m_ShadowMapValid && m_PreviousBackend == EffectiveShadowBackendMode &&
            m_BakedMultiLight == IsMultiLightActive &&
            (m_PreviousBackend == ShadowBackendMode.QuantileTransmittance
                ? ((m_BakedMultiLight && m_MultiQtsmSlices == 0) ||
                    (m_QtsmCrossingsRT && m_QtsmCrossingsRT.IsCreated() && m_QtsmMetaRT && m_QtsmMetaRT.IsCreated())) &&
                    (!m_QtsmHasMeshDepth || (m_QtsmMeshDepthRT && m_QtsmMeshDepthRT.IsCreated()))
                : m_ShadowCubemapRT && m_ShadowCubemapRT.IsCreated());

        private void CleanupTransientBuffers()
        {
            ReleaseQtsmBuffers();
            m_ShadowMpb?.Clear();
            CleanupLightViewBuffer();
            CleanupSharedLightBuffer();
            m_LightIndirectArgsBuffer?.Dispose();
            m_LightIndirectArgsBuffer = null;
            m_SharedDataDirty = true;
        }

        private void CleanupLightViewBuffer()
        {
            m_LightViewDataBuffer?.Dispose();
            m_LightViewDataBuffer = null;
        }

        private void CleanupSharedLightBuffer()
        {
            m_SharedLightDataBuffer?.Dispose();
            m_SharedLightDataBuffer = null;
        }

#if UNITY_EDITOR
        private void OnDrawGizmosSelected()
        {
            if (!showShadowGizmos || !IsMultiLightActive) return;
            AdmitMultiLights(Camera.current ? Camera.current : Camera.main);
            Color previousColor = Gizmos.color;
            Matrix4x4 previousMatrix = Gizmos.matrix;
            foreach (var entry in m_AdmittedLights)
            {
                var light = entry.light;
                var tr = light.transform;
                Gizmos.color = light.color;
                Gizmos.matrix = Matrix4x4.TRS(tr.position, tr.rotation, Vector3.one);
                switch (light.type)
                {
                    case LightType.Point:
                        Gizmos.DrawWireSphere(Vector3.zero, light.range);
                        break;
                    case LightType.Spot:
                        Gizmos.DrawFrustum(Vector3.zero, light.spotAngle, light.range,
                            Mathf.Min(GetEffectiveNearPlane(), light.range * 0.25f), 1f);
                        break;
                    case LightType.Directional:
                        Gizmos.DrawWireSphere(Vector3.zero, 0.25f);
                        Gizmos.DrawRay(Vector3.zero, Vector3.forward * 2f);
                        break;
                }
            }
            Gizmos.matrix = previousMatrix;
            Gizmos.color = previousColor;
        }

        private void OnDrawGizmos()
        {
            if (!showShadowGizmos || IsMultiLightActive || !HasValidLegacyLightSource)
                return;

            var lightTr = EffectiveLightTransform;
            var activeGo = UnityEditor.Selection.activeGameObject;
            bool isSelected = activeGo == gameObject || (lightTr != null && activeGo == lightTr.gameObject);
            if (!isSelected)
                return;

            Vector3 pos = lightTr.position;
            float near = GetEffectiveNearPlane();
            float far = GetEffectiveFarPlane();

            Color prevColor = Gizmos.color;
            Matrix4x4 prevMatrix = Gizmos.matrix;
            Gizmos.matrix = Matrix4x4.identity;

            // Light center marker
            Color lightTint = (pointLight != null && syncUnityLightSettings) ? pointLight.color : Color.yellow;
            lightTint.a = 0.9f;
            Gizmos.color = lightTint;
            Gizmos.DrawWireSphere(pos, Mathf.Min(0.15f, near * 0.25f));

            // Cubemap axis indicators (+X red, +Y green, +Z blue)
            float axisLen = Mathf.Max(0.25f, near * 0.6f);
            Gizmos.color = new Color(1.0f, 0.3f, 0.3f, 0.85f);
            Gizmos.DrawLine(pos, pos + Vector3.right * axisLen);
            Gizmos.color = new Color(0.3f, 1.0f, 0.3f, 0.85f);
            Gizmos.DrawLine(pos, pos + Vector3.up * axisLen);
            Gizmos.color = new Color(0.3f, 0.6f, 1.0f, 0.85f);
            Gizmos.DrawLine(pos, pos + Vector3.forward * axisLen);

            // Exact L-infinity cubemap Near/Far clip bounds
            Gizmos.color = new Color(0.2f, 0.9f, 1.0f, 0.75f);
            Gizmos.DrawWireCube(pos, Vector3.one * (near * 2.0f));

            Gizmos.color = new Color(1.0f, 0.85f, 0.2f, 0.35f);
            Gizmos.DrawWireCube(pos, Vector3.one * (far * 2.0f));

            // Spherical L2 distance attenuation range
            if (enableDistanceAttenuation)
            {
                float attenRange = GetEffectiveAttenuationRange();
                Gizmos.color = new Color(1.0f, 0.55f, 0.15f, 0.6f);
                Gizmos.DrawWireSphere(pos, attenRange);
            }

            Gizmos.matrix = prevMatrix;
            Gizmos.color = prevColor;
        }
#endif
    }
}
