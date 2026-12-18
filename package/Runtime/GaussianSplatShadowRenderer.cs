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
    public partial class GaussianSplatShadowRenderer : MonoBehaviour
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
        bool HasShadowCasterSetup(bool quantile) => quantile ? Qtsm.IsSupported : ResolveShadowCasterShader() && EnsureShadowCompute();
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
        // Mesh-caster tracking/drawing and QTSM GPU resources are owned by these collaborators; the renderer keeps
        // orchestration, previous/current hash comparison and bake versions. ShadowQtsmResources takes `this` as its
        // log context and destroyed-owner guard, so it is created on first use and kept for the component lifetime.
        private readonly ShadowMeshCasterTracker m_MeshCasterTracker = new();
        private ShadowQtsmResources m_Qtsm;
        private ShadowQtsmResources Qtsm => m_Qtsm ??= new ShadowQtsmResources(this);
        private int m_MeshCasterHash, m_PreviousMeshCasterHash, m_BakeVersion;

        // Legacy mesh-caster state: read only by GaussianSplatShadowRenderer.MeshCasters.cs and the characterization
        // probe. Production paths use m_MeshCasterTracker; remove these with that file during cleanup.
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
            var cs = quantile ? Qtsm.Compute : m_SplatUtilitiesCS;
            cs.GetKernelThreadGroupSizes(quantile ? Qtsm.SharedKernel : m_SharedKernel, out uint sharedGroupSize, out _, out _);
            // ShadowQtsmResources exposes no ProjectAndCount kernel view; resolve the kernel EnsureCompute validated by name.
            cs.GetKernelThreadGroupSizes(quantile ? cs.FindKernel("CSQtsmProjectAndCount") : m_ViewKernel, out uint viewGroupSize, out _, out _);
            foreach (var gs in m_SplatRenderersScratch)
            {
                total += gs.splatCount;
                if (gs.splatCount > 65535L * System.Math.Min(sharedGroupSize, viewGroupSize))
                    error = $"Cannot render shadows for '{gs.name}': splat count exceeds the compute dispatch limit.";
            }
            if (quantile && total > 65535L * ShadowQtsmResources.GroupSize)
                error = "QTSM projected splat count exceeds the compute dispatch limit.";
            if (total > int.MaxValue || total * (quantile ? ShadowQtsmResources.ProjectedSplatStride : kLightViewDataStride) > SystemInfo.maxGraphicsBufferSize)
                error = $"Cannot render shadows for {total:N0} splats: the light view buffer exceeds the device limit.";
            if (error != null && error != m_BufferError)
                Debug.LogError(error, this);
            m_BufferError = error;
            if (error != null) return false;
            m_TotalSplats = (int)total;
            return true;
        }

        // Moved from GaussianSplatShadowRenderer.Qtsm.cs; kernel/format support is resolved by ShadowQtsmResources.
        ShadowBackendMode EffectiveShadowBackendMode
        {
            get
            {
                if (shadowBackendMode != ShadowBackendMode.QuantileTransmittance) return ShadowBackendMode.StochasticDepth;
                var cs = quantileShadowOverride ? quantileShadowOverride : GaussianSplatRenderingOptions.instance.csQuantileShadow;
                if (Qtsm.EnsureCompute(cs, out bool becameSupported))
                {
                    if (becameSupported) MarkShadowsDirty();
                    return ShadowBackendMode.QuantileTransmittance;
                }
                Qtsm.LogFallbackOnce();
                return ShadowBackendMode.StochasticDepth;
            }
        }

        // Moved from GaussianSplatShadowRenderer.Qtsm.cs; the QTSM branch clamps and tile-aligns in ShadowQtsmResources.
        int EffectiveResolution => EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth ? shadowCubemapResolution :
            Qtsm.EffectiveResolution(shadowCubemapResolution, m_TotalSplats);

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
            m_MeshCasterTracker.MarkDirty();
            // Legacy bone cache: still cleared for the characterization probe until it targets the tracker.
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
                (enableMeshShadowCasting && m_MeshCasterTracker.HasUntrackedDynamic);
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

            var cs = quantile ? Qtsm.Compute : m_SplatUtilitiesCS;
            int kernel = quantile ? Qtsm.SharedKernel : m_SharedKernel;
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
            Qtsm.PollOverflow(m_TotalSplats);
            if (IsMultiLightActive)
                return EnsureAndBakeMultiLight(cmd, drawMeshCasters, restoreInvertCulling, beforeBake, afterBake, referenceCamera);
            if (m_BakedMultiLight)
            {
                Qtsm.Release();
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
            if (!quantile) Qtsm.Release();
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
                m_MeshCasterTracker.Collect(new Bounds(EffectiveLightTransform.position, Vector3.one * (far * 2f)),
                    meshShadowCasterLayers, out m_MeshCasterHash);
            // An untracked caster can require a refresh even when all tracked inputs are unchanged.
            bool updateBakeVersion = !castMeshes || !m_MeshCasterTracker.HasUntrackedDynamic || !wasValid ||
                m_LightDirty || m_SharedDataDirty || forceCubemapRenderForDebug || m_MeshCasterHash != m_PreviousMeshCasterHash;
            bool hasMeshCasters = castMeshes && m_MeshCasterTracker.Casters.Count > 0;
            if (quantile)
            {
                if (!BakeQuantileFaces(cmd, hasMeshCasters)) return;
            }
            else if (!shadowCubemap || !BakeStochasticFaces(cmd, shadowCubemap, hasMeshCasters)) return;

            if (quantile ? Qtsm.HasMeshDepth : hasMeshCasters) DrawMeshFaces(cmd, shadowCubemap, quantile, restoreInvertCulling);
            m_SharedDataDirty = false;
            m_LightDirty = false;
            m_ShadowMapValid = quantile || (shadowCubemap == m_ShadowCubemapRT && EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth);
            if (updateBakeVersion)
                m_BakeVersion++;
            m_IdleFramesSinceBake = 0;
            m_LastShadowFrame = Time.renderedFrameCount;
            UpdatePreviousSettings(castMeshes);
        }

        internal void BindShadowMaps(CommandBuffer cmd)
        {
            var system = GaussianSplatRenderSystem.instance;
            bool quantile = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance;
            var array = system.GetDummyShadowTex2DArray();
            var cube = system.GetDummyShadowCubemap();
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.ShadowCubemap, quantile ? (Texture)cube : m_ShadowCubemapRT);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.SplatOnlyShadowCubemap, quantile ? cube : GetSplatOnlyShadowCubemap(m_ShadowCubemapRT));
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmCrossingsArray, quantile && Qtsm.Crossings ? (Texture)Qtsm.Crossings : array);
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmMetaArray, quantile && Qtsm.Meta ? (Texture)Qtsm.Meta : array);
            bool meshDepth = quantile && Qtsm.HasMeshDepth;
            cmd.SetGlobalTexture(GaussianSplatRenderer.Props.QtsmMeshDepthArray, meshDepth ? (Texture)Qtsm.MeshDepth : array);
            cmd.SetGlobalInteger(GaussianSplatRenderer.Props.QtsmHasMeshDepth, meshDepth ? 1 : 0);
            system.SetActiveShadowCubemap(quantile ? null : m_ShadowCubemapRT);
        }

        // Moved from GaussianSplatShadowRenderer.Qtsm.cs; textures, buffers and dispatch are owned by ShadowQtsmResources.
        private bool BakeQuantileFaces(CommandBuffer cmd, bool hasMeshCasters)
        {
            int res = EffectiveResolution;
            if (!Qtsm.EnsureSingleTargets(res, hasMeshCasters && ResolveMeshShadowCasterShader())) return false;

            Qtsm.PrepareDispatch(cmd, res, m_TotalSplats, m_SharedLightDataBuffer, shadowAlphaCutoff, shadowMinOpacity, CasterParams);
            float near = GetEffectiveNearPlane(), far = GetEffectiveFarPlane();
            var projection = Matrix4x4.Perspective(90f, 1f, near, far);
            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            for (int face = 0; face < 6; face++)
                Qtsm.DispatchSlice(cmd, res, face, GetLightViewMatrix((CubemapFace)face), projection, near, far,
                    m_SplatRenderersScratch, m_TotalSplats);
            return true;
        }

        // Moved from GaussianSplatShadowRenderer.MeshCasters.cs; the tracker draws the casters collected for this light.
        private void DrawMeshFaces(CommandBuffer cmd, RenderTexture shadowCubemap, bool quantile, bool restoreInvertCulling)
        {
            if (!m_MeshCasterTracker.EnsureMaterial(ResolveMeshShadowCasterShader())) return;
            var rawLightProj = Matrix4x4.Perspective(90f, 1f, GetEffectiveNearPlane(), GetEffectiveFarPlane());
            // Cubemap face views have the opposite handedness of a regular camera view.
            cmd.SetInvertCulling(true);
            cmd.SetGlobalInteger(s_QtsmLinearDepthEncodingID, 0);
            for (int i = 0; i < 6; ++i)
            {
                // QTSM draws into mesh-depth slice i (via the depth face copy when supported); stochastic draws cubemap face i.
                var target = quantile ? new ShadowMeshCasterTarget(Qtsm.MeshDepth, i, Qtsm.MeshDepthFace)
                    : new ShadowMeshCasterTarget(shadowCubemap, (CubemapFace)i);
                m_MeshCasterTracker.DrawSlice(cmd, target, GetLightViewMatrixForFace((CubemapFace)i), rawLightProj);
            }
            cmd.SetInvertCulling(restoreInvertCulling);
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

        private bool HasLightViewChanged()
        {
            if (enableMeshShadowCasting)
            {
                m_MeshCasterTracker.Collect(new Bounds(EffectiveLightTransform.position, Vector3.one * (GetEffectiveFarPlane() * 2f)),
                    meshShadowCasterLayers, out m_MeshCasterHash);
                bool hasSplatOnlyCopy = EffectiveShadowBackendMode == ShadowBackendMode.QuantileTransmittance ? Qtsm.HasMeshDepth : m_SplatOnlyShadowCubemapRT && m_SplatOnlyShadowCubemapRT.IsCreated();
                bool needSplatOnlyCopy = m_MeshCasterTracker.Casters.Count > 0 && (EffectiveShadowBackendMode == ShadowBackendMode.StochasticDepth || ResolveMeshShadowCasterShader());
                var bakedShader = m_MeshCasterTracker.BakedShader;
                if (m_PreviousMeshCasterHash != m_MeshCasterHash || needSplatOnlyCopy != hasSplatOnlyCopy ||
                    (m_MeshCasterTracker.Casters.Count > 0 && ResolveMeshShadowCasterShader() != bakedShader))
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
            // Destroys the mesh caster material and resets the scene query, caster/hash caches and bone bindings.
            m_MeshCasterTracker.Release();
            m_SplatRenderersScratch.Clear();
            m_AdmittedLights.Clear();
            m_AutoLightCandidates.Clear();
            System.Array.Clear(m_MultiLights, 0, m_MultiLights.Length);
            System.Array.Clear(m_PreviousMultiLights, 0, m_PreviousMultiLights.Length);
            m_AutoAdmissionFrame = -1;
            System.Array.Clear(m_ReferenceCameras, 0, m_ReferenceCameras.Length);
            m_SceneLights = null;
            m_MultiLightCount = m_MultiQtsmSlices = m_MultiMeshSlices = 0;
            m_BakedMultiLight = m_ShadowMapValid = false;
            m_PreviousGeometry.Clear();
            m_PreviousMatrices.Clear();
            Qtsm.Release();
            CleanupShadowCubemap();
            CleanupTransientBuffers();

            DestroyResource(m_ShadowCasterMaterial);
            m_ShadowCasterMaterial = null;
        }

        internal Texture GetSplatOnlyShadowCubemap(RenderTexture combinedCubemap) =>
            enableMeshShadowCasting && m_SplatOnlyShadowCubemapRT && m_SplatOnlyShadowCubemapRT.IsCreated()
                ? m_SplatOnlyShadowCubemapRT : combinedCubemap;

        private void ReleaseSplatOnlyCubemap() => ShadowQtsmResources.ReleaseTexture(ref m_SplatOnlyShadowCubemapRT);

        private void CleanupShadowCubemap()
        {
            ReleaseSplatOnlyCubemap();
            ShadowQtsmResources.ReleaseTexture(ref m_ShadowCubemapRT);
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
                ? ((m_BakedMultiLight && m_MultiQtsmSlices == 0) || Qtsm.AreTargetsCreated) &&
                    (!Qtsm.HasMeshDepth || Qtsm.IsMeshDepthCreated)
                : m_ShadowCubemapRT && m_ShadowCubemapRT.IsCreated());

        private void CleanupTransientBuffers()
        {
            Qtsm.ReleaseBuffers();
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
