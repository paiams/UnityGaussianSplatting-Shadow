// SPDX-License-Identifier: MIT

using Unity.Profiling;
using Unity.Profiling.LowLevel;
using UnityEngine;
using UnityEngine.Experimental.Rendering; // Required for TextureHandle in some Unity versions
using UnityEngine.Rendering;
using UnityEngine.Serialization;

namespace GaussianSplatting.Runtime
{
    [ExecuteAlways]
    [RequireComponent(typeof(GaussianSplatRenderer))]
    public class GaussianSplatShadowRenderer : MonoBehaviour
    {
        public enum ShadowSoftnessQuality { Hard = 0, Medium = 1, High = 2 }

        [Header("광원 설정 (Light Settings)")]
        [Tooltip("그림자에 사용할 Unity 점 광원입니다. 지정하면 아래의 광원 위치보다 우선합니다.")]
        public Light pointLight;
        [FormerlySerializedAs("pointLightPosition")]
        [Tooltip("Unity 점 광원을 지정하지 않았을 때 사용할 광원 위치입니다.")]
        public Transform pointLightTransform;
        [Tooltip("Unity 광원의 색상, 색온도, 강도, 범위를 사용합니다.")]
        public bool syncUnityLightSettings = true;
        
        [Range(0.0f, 2.0f), Tooltip("그림자가 없는 영역의 밝기 배율입니다.")]
        public float lightBrightness = 1.0f;
        [Range(0.0f, 1.0f), Tooltip("그림자가 진 영역의 밝기")]
        public float shadowBrightness = 0.2f;

        [Tooltip("선형 색 공간에서 조명을 계산합니다.")]
        public bool useLinearLighting = true;
        [Tooltip("광원과의 거리에 따라 밝기를 줄이고 광원 범위에 이르면 빛을 없앱니다.")]
        public bool enableDistanceAttenuation = false;
        [Min(0.1f), Tooltip("Unity 광원 설정과 동기화하지 않을 때 거리 감쇠에 사용할 범위입니다.")]
        public float lightRange = 10.0f;
        [Min(0.01f), Tooltip("광원 가까이에서 밝기가 급격히 커지는 것을 완화하는 거리입니다.")]
        public float attenuationSoftening = 1.0f;

        [Header("소프트 섀도우 (Soft Shadows / PCF)")]
        [Tooltip("그림자 필터의 샘플 수입니다. Hard는 1개, Medium은 9개, High는 17개를 사용합니다.")]
        public ShadowSoftnessQuality shadowSoftnessQuality = ShadowSoftnessQuality.Medium;
        [Range(0.0f, 4.0f), Tooltip("큐브맵 텍셀 단위로 지정하는 그림자 필터 반경입니다.")]
        public float pcfFilterRadius = 1.5f;
        [Range(0.0f, 2.0f), Tooltip("기본 깊이 바이어스에 더할 텍셀의 월드 공간 크기 배율입니다.")]
        public float shadowDistanceBiasScale = 0.5f;

        [Header("그림자 맵 설정 (Shadow Map Settings)")]
        public int shadowCubemapResolution = 1024;
        public float lightNearPlane = 0.5f;
        public float lightFarPlane = 100.0f;
        public float shadowBias = 0.005f;
        
        [Range(0.0f, 1.0f)]
        [Tooltip("그림자 맵 생성 시 이 알파 값보다 낮은 스플랫은 그리지 않습니다.")]
        public float shadowAlphaCutoff = 0.2f;

        [Tooltip("정적 그림자 베이크 완료 후 일정 프레임이 지나면 임시 GPU 버퍼를 해제해 VRAM을 절약합니다.")]
        public bool releaseTransientBuffersWhenStatic = false;

        [Header("셰이더 참조 (Shader Reference)")]
        public Shader shadowCasterShader; // 필수

        [Header("디버깅 (Debugging)")]
        [Tooltip("디버깅을 위해 매 프레임 큐브맵 렌더링을 강제합니다 (성능 저하 유발).")]
        public bool forceCubemapRenderForDebug = false;
        [Tooltip("Scene 뷰에서 광원 위치, Near/Far 큐브맵 범위 및 감쇠 반경 기즈모를 표시합니다.")]
        public bool showShadowGizmos = true;

        private RenderTexture m_ShadowCubemapRT; // URP 경로에서 재사용할 큐브맵 RT
        private bool m_ShadowCubemapValid;
        private Material m_ShadowCasterMaterial;
        private GaussianSplatRenderer m_GaussianSplatRenderer;
        const int kLightViewDataStride = 36; // float4 + two float2 + float opacity
        const int kSharedLightDataStride = 40; // float3 splatLocalPos + float3 cov3d0 + float3 cov3d1 + float opacity
        const int kIdleFramesBeforeRelease = 4;
        private bool m_SharedDataDirty = true;
        private bool m_LightDirty = true;
        private int m_IdleFramesSinceBake;
        private int m_LastShadowFrame;

        internal bool HasValidSplatRenderer => m_GaussianSplatRenderer != null &&
            m_GaussianSplatRenderer.isActiveAndEnabled && m_GaussianSplatRenderer.HasValidAsset &&
            m_GaussianSplatRenderer.HasValidRenderSetup;

        internal bool HasValidLightSource => pointLight != null
            ? (pointLight.isActiveAndEnabled && pointLight.type == LightType.Point)
            : pointLightTransform != null;
        private Transform EffectiveLightTransform => pointLight != null ? pointLight.transform : pointLightTransform;

        // 이전 상태 저장 변수들
        private Vector3 m_PreviousLightPosition;
        private int m_PreviousResolution;
        private float m_PreviousNear;
        private float m_PreviousFar;
        private float m_PreviousAlpha;
        private Matrix4x4 m_PreviousObjectMatrix;
        private float m_PreviousSplatScale;
        private float m_PreviousOpacityScale;
        private Hash128 m_PreviousAssetHash;
        private int m_PreviousSplatCount;
        private uint m_PreviousDeleted;
        private uint m_PreviousCut;
        private bool m_PreviousModified;
        private Bounds m_PreviousSelectedBounds;
        private int m_PreviousCutoutsHash;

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
        private static readonly int s_ShadowBiasID_Main = Shader.PropertyToID("_ShadowBias");
        private static readonly int s_LightFarPlaneID_Main = Shader.PropertyToID("_LightFarPlaneGS");
        private static readonly int s_LightNearPlaneID_Main = Shader.PropertyToID("_LightNearPlaneGS");
        
        private static readonly int s_LightZBufferParamsID_Main = Shader.PropertyToID("_LightZBufferParams");
        
        private static readonly int s_LightBrightnessID_Main = Shader.PropertyToID("_LightBrightness");
        private static readonly int s_ShadowBrightnessID_Main = Shader.PropertyToID("_ShadowBrightness");
        private static readonly int s_ShadowPcfParamsID_Main = Shader.PropertyToID("_ShadowPcfParams");
        private static readonly int s_PointLightColorID_Main = Shader.PropertyToID("_PointLightColor");
        private static readonly int s_PointLightAttenParamsID_Main = Shader.PropertyToID("_PointLightAttenParams");

        private ComputeShader m_SplatUtilitiesCS;
        private GraphicsBuffer m_LightViewDataBuffer;
        private GraphicsBuffer m_SharedLightDataBuffer;
        private GraphicsBuffer m_LightIndirectArgsBuffer;
        private MaterialPropertyBlock m_ShadowMpb;
        private const int k_CSResetLightIndirectArgsKernel = (int)GaussianSplatRenderer.KernelIndices.ResetLightIndirectArgs;
        private const int k_CSCalcLightViewDataKernel = (int)GaussianSplatRenderer.KernelIndices.CalcLightViewData;
        private const int k_CSCalcSharedLightDataKernel = (int)GaussianSplatRenderer.KernelIndices.CalcSharedLightData;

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
        
        void Awake()
        {
            m_GaussianSplatRenderer = GetComponent<GaussianSplatRenderer>();
        }

        void OnEnable()
        {
            if (m_GaussianSplatRenderer == null)
                m_GaussianSplatRenderer = GetComponent<GaussianSplatRenderer>();

            if (m_GaussianSplatRenderer == null || m_GaussianSplatRenderer.CSSplatUtilities == null) // GaussianSplatRenderer의 CSSplatUtilities 접근자 사용
            {
                Debug.LogError($"[{nameof(GaussianSplatShadowRenderer)}] GaussianSplatRenderer 또는 그것의 CSSplatUtilities가 할당되지 않았습니다. 이 컴포넌트를 비활성화합니다.", this);
                enabled = false;
                return;
            }
            m_SplatUtilitiesCS = m_GaussianSplatRenderer.CSSplatUtilities;
            bool hasLightKernel = m_SplatUtilitiesCS.HasKernel("CSCalcLightViewData");
            bool hasSharedKernel = m_SplatUtilitiesCS.HasKernel("CSCalcSharedLightData");
            if (!hasLightKernel || !hasSharedKernel || !m_SplatUtilitiesCS.HasKernel("CSResetLightIndirectArgs"))
            {
                Debug.LogError($"[{nameof(GaussianSplatShadowRenderer)}] '{m_SplatUtilitiesCS.name}'에서 필요한 컴퓨트 셰이더 커널을 찾을 수 없습니다. 이 컴포넌트를 비활성화합니다.", this);
                enabled = false;
                return;
            }
            
            CleanupResources(); // 이전 리소스 정리 확실히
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
        }

        void OnValidate()
        {
            if (shadowCubemapResolution < 16) shadowCubemapResolution = 16;
            lightNearPlane = Mathf.Max(0.01f, lightNearPlane);
            if (lightFarPlane <= lightNearPlane) lightFarPlane = lightNearPlane + 0.1f;
            pcfFilterRadius = Mathf.Clamp(pcfFilterRadius, 0.0f, 4.0f);
            shadowDistanceBiasScale = Mathf.Clamp(shadowDistanceBiasScale, 0.0f, 2.0f);
            lightRange = Mathf.Max(0.1f, lightRange);
            attenuationSoftening = Mathf.Max(0.01f, attenuationSoftening);
            if (pointLight != null && pointLight.type != LightType.Point)
                Debug.LogWarning($"[{nameof(GaussianSplatShadowRenderer)}] pointLight는 Point 타입이어야 합니다 (현재: {pointLight.type}).", this);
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

        public bool IsRenderNeeded()
        {
            if (!HasValidLightSource) return false;
            m_LightDirty |= HasLightViewChanged();
            return m_LightDirty || forceCubemapRenderForDebug;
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
        
        void DispatchSharedDataKernel(CommandBuffer cmd)
        {
            cmd.BeginSample(s_ProfCalcSharedData);
            
            m_GaussianSplatRenderer.SetAssetDataOnCS(cmd, GaussianSplatRenderer.KernelIndices.CalcSharedLightData);
            
            cmd.SetComputeFloatParam(m_SplatUtilitiesCS, GaussianSplatRenderer.Props.SplatScale, m_GaussianSplatRenderer.m_SplatScale);
            cmd.SetComputeFloatParam(m_SplatUtilitiesCS, GaussianSplatRenderer.Props.SplatOpacityScale, m_GaussianSplatRenderer.m_OpacityScale);
            
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, k_CSCalcSharedLightDataKernel, s_SharedLightDataOutputID, m_SharedLightDataBuffer);

            m_SplatUtilitiesCS.GetKernelThreadGroupSizes(k_CSCalcSharedLightDataKernel, out uint gsX, out _, out _);
            int threadGroups = (m_GaussianSplatRenderer.splatCount + (int)gsX - 1) / (int)gsX;

            cmd.DispatchCompute(m_SplatUtilitiesCS, k_CSCalcSharedLightDataKernel, threadGroups, 1, 1);
            
            cmd.EndSample(s_ProfCalcSharedData);
        }

        // URP Feature가 호출: 큐브맵 6개 면에 깊이 렌더링 명령 기록
        public void RenderShadowFacesURP(CommandBuffer cmd, RenderTexture shadowCubemap)
        {
            m_ShadowCubemapValid = false;
            if (!HasValidLightSource || !HasValidSplatRenderer) return;
            if (shadowCubemap == null)
            {
                Debug.LogError("RenderShadowFacesURP: 큐브맵 RenderTexture가 준비되지 않았습니다.", this);
                return;
            }
            
            m_SharedDataDirty |= HasSharedDataChanged();
            EnsureGpuResourcesForCompute();
            if (m_LightViewDataBuffer == null || !m_LightViewDataBuffer.IsValid() ||
                m_SharedLightDataBuffer == null || !m_SharedLightDataBuffer.IsValid() ||
                m_LightIndirectArgsBuffer == null || !m_LightIndirectArgsBuffer.IsValid())
            {
                Debug.LogError("RenderShadowFacesURP: GPU 버퍼가 준비되지 않았습니다.", this);
                return;
            }
            EnsureShadowCasterMaterial(); // 머티리얼 확인
            if (m_ShadowCasterMaterial == null)
                return;

            if (m_SharedDataDirty)
                DispatchSharedDataKernel(cmd);

            float near = GetEffectiveNearPlane();
            float far = GetEffectiveFarPlane();
            Matrix4x4 lightProjectionMatrix = GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(90f, 1.0f, near, far), true);
            Matrix4x4 o2w = m_GaussianSplatRenderer.transform.localToWorldMatrix;
            float objectMaxScale = Mathf.Max(o2w.GetColumn(0).magnitude, Mathf.Max(o2w.GetColumn(1).magnitude, o2w.GetColumn(2).magnitude));
            var screenParams = new Vector4(shadowCubemapResolution, shadowCubemapResolution, 0, 0);
            int splatCount = m_GaussianSplatRenderer.splatCount;

            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, k_CSCalcLightViewDataKernel, s_SharedLightDataInputID, m_SharedLightDataBuffer);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, k_CSCalcLightViewDataKernel, s_LightSplatViewDataOutputID, m_LightViewDataBuffer);
            cmd.SetComputeBufferParam(m_SplatUtilitiesCS, k_CSCalcLightViewDataKernel, s_LightIndirectArgsID, m_LightIndirectArgsBuffer);
            cmd.SetComputeIntParam(m_SplatUtilitiesCS, GaussianSplatRenderer.Props.SplatCount, splatCount);
            cmd.SetComputeFloatParam(m_SplatUtilitiesCS, s_ShadowAlphaCutoffID, shadowAlphaCutoff);
            cmd.SetComputeFloatParam(m_SplatUtilitiesCS, s_LightObjectMaxScaleID, objectMaxScale);
            cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightProjMatrixID, lightProjectionMatrix);
            cmd.SetComputeVectorParam(m_SplatUtilitiesCS, s_LightScreenParamsID_Shadow, screenParams);

            m_SplatUtilitiesCS.GetKernelThreadGroupSizes(k_CSCalcLightViewDataKernel, out uint gsX, out _, out _);
            int threadGroups = (splatCount + (int)gsX - 1) / (int)gsX;
            m_ShadowMpb ??= new MaterialPropertyBlock();
            m_ShadowMpb.Clear();
            m_ShadowMpb.SetVector(s_LightScreenParamsID_Shadow, screenParams);
            m_ShadowMpb.SetBuffer(s_LightSplatViewDataOutputID, m_LightViewDataBuffer);
            m_ShadowMpb.SetFloat(s_ShadowAlphaCutoffID, shadowAlphaCutoff);

            for (int i = 0; i < 6; ++i)
            {
                cmd.BeginSample(s_ProfDrawFaceMarkers[i]);
                cmd.SetComputeBufferParam(m_SplatUtilitiesCS, k_CSResetLightIndirectArgsKernel, s_LightIndirectArgsID, m_LightIndirectArgsBuffer);
                cmd.DispatchCompute(m_SplatUtilitiesCS, k_CSResetLightIndirectArgsKernel, 1, 1, 1);

                CubemapFace face = (CubemapFace)i;
                Matrix4x4 modelView = GetLightViewMatrixForFace(face) * o2w;
                Matrix4x4 mvp = lightProjectionMatrix * modelView;
                cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightMVPMatrixID, mvp);
                cmd.SetComputeMatrixParam(m_SplatUtilitiesCS, s_LightModelViewMatrixID, modelView);
                cmd.DispatchCompute(m_SplatUtilitiesCS, k_CSCalcLightViewDataKernel, threadGroups, 1, 1);

                cmd.SetRenderTarget(shadowCubemap, 0, face);
                cmd.ClearRenderTarget(true, false, Color.clear, 1.0f);
                cmd.DrawProceduralIndirect(m_GaussianSplatRenderer.m_GpuIndexBuffer, o2w, m_ShadowCasterMaterial, 0,
                    MeshTopology.Triangles, m_LightIndirectArgsBuffer, 0, m_ShadowMpb);
                cmd.EndSample(s_ProfDrawFaceMarkers[i]);
            }

            m_SharedDataDirty = false;
            m_LightDirty = false;
            m_ShadowCubemapValid = true;
            m_IdleFramesSinceBake = 0;
            m_LastShadowFrame = Time.renderedFrameCount;
            UpdatePreviousSettings();
        }

        internal void TickStaticBufferRelease()
        {
            if (!releaseTransientBuffersWhenStatic || forceCubemapRenderForDebug || !HasValidShadowCubemap ||
                m_IdleFramesSinceBake >= kIdleFramesBeforeRelease || m_LastShadowFrame == Time.renderedFrameCount)
                return;

            m_LastShadowFrame = Time.renderedFrameCount;
            if (++m_IdleFramesSinceBake >= kIdleFramesBeforeRelease)
                CleanupTransientBuffers();
        }

        public void SetGlobalShadowParameters(CommandBuffer cmd)
        {
            if (!HasValidLightSource) return;
            float near = GetEffectiveNearPlane();
            float far = GetEffectiveFarPlane();

            cmd.SetGlobalVector(s_PointLightPositionID_Main, EffectiveLightTransform.position);
            cmd.SetGlobalFloat(s_ShadowBiasID_Main, shadowBias);
            cmd.SetGlobalFloat(s_LightFarPlaneID_Main, far);
            cmd.SetGlobalFloat(s_LightNearPlaneID_Main, near);
            
            cmd.SetGlobalFloat(s_LightBrightnessID_Main, lightBrightness);
            cmd.SetGlobalFloat(s_ShadowBrightnessID_Main, shadowBrightness);

            float pcfRadius = shadowSoftnessQuality == ShadowSoftnessQuality.Hard ? 0.0f : Mathf.Max(0.0f, pcfFilterRadius);
            cmd.SetGlobalVector(s_ShadowPcfParamsID_Main, new Vector4(pcfRadius,
                1.0f / Mathf.Max(16, shadowCubemapResolution), Mathf.Max(0.0f, shadowDistanceBiasScale), (float)shadowSoftnessQuality));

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
                directLight = lightColor * (Mathf.Max(0.0f, pointLight.intensity) * lightBrightness);
            }
            cmd.SetGlobalVector(s_PointLightColorID_Main,
                new Vector4(directLight.r, directLight.g, directLight.b, useLinearLighting ? 1.0f : 0.0f));

            float range = GetEffectiveAttenuationRange();
            float inverseRangeSquared = enableDistanceAttenuation ? 1.0f / (range * range) : 0.0f;
            float softeningSquared = Mathf.Max(1e-4f, attenuationSoftening * attenuationSoftening);
            cmd.SetGlobalVector(s_PointLightAttenParamsID_Main, new Vector4(inverseRangeSquared, softeningSquared, 0.0f, 0.0f));
            
            // 2. _LightZBufferParams 계산 및 설정
            Vector4 zBufferParams;
            float f_div_n = far / near;

            // 현재 프로젝트의 Z 버퍼 설정(Reversed or Normal)에 맞게 파라미터를 계산합니다.
            if (SystemInfo.usesReversedZBuffer) // Reversed Z Buffer (modern platforms)
            {
                zBufferParams.x = -1.0f + f_div_n;
                zBufferParams.y = 1.0f;
                zBufferParams.z = zBufferParams.x / far;
                zBufferParams.w = zBufferParams.y / far;
            }
            else // Normal Z Buffer
            {
                zBufferParams.x = 1.0f - f_div_n;
                zBufferParams.y = f_div_n;
                zBufferParams.z = zBufferParams.x / far;
                zBufferParams.w = zBufferParams.y / far;
            }

            cmd.SetGlobalVector(s_LightZBufferParamsID_Main, zBufferParams);
        }
        
        int ComputeCutoutsHash()
        {
            var cutouts = m_GaussianSplatRenderer.m_Cutouts;
            if (cutouts == null) return 0;
            var hash = new System.HashCode();
            hash.Add(cutouts.Length);
            foreach (var cutout in cutouts)
            {
                hash.Add(cutout != null);
                if (!cutout) continue;
                hash.Add(cutout.isActiveAndEnabled);
                hash.Add(cutout.m_Type);
                hash.Add(cutout.m_Invert);
                hash.Add(cutout.transform.localToWorldMatrix);
            }
            return hash.ToHashCode();
        }

        private bool HasSharedDataChanged()
        {
            var r = m_GaussianSplatRenderer;
            if (!r || !r.asset) return true;

            // Deliberately released buffers are recreated when a later bake needs them.
            bool sharedBufferMissing = m_IdleFramesSinceBake < kIdleFramesBeforeRelease &&
                (m_SharedLightDataBuffer == null || !m_SharedLightDataBuffer.IsValid() || m_SharedLightDataBuffer.count != r.splatCount);
            return sharedBufferMissing ||
                   m_PreviousSplatScale != r.m_SplatScale ||
                   m_PreviousOpacityScale != r.m_OpacityScale ||
                   m_PreviousAssetHash != r.asset.dataHash ||
                   m_PreviousSplatCount != r.splatCount ||
                   m_PreviousDeleted != r.editDeletedSplats ||
                   m_PreviousCut != r.editCutSplats ||
                   m_PreviousModified != r.editModified ||
                   m_PreviousSelectedBounds != r.editSelectedBounds ||
                   m_PreviousCutoutsHash != ComputeCutoutsHash() ||
                   (r.m_Cutouts != null && r.m_Cutouts.Length > 0 && m_PreviousObjectMatrix != r.transform.localToWorldMatrix);
        }

        private bool HasLightViewChanged()
        {
            return HasSharedDataChanged() ||
                   m_PreviousLightPosition != EffectiveLightTransform.position ||
                   m_PreviousObjectMatrix != m_GaussianSplatRenderer.transform.localToWorldMatrix ||
                   m_PreviousResolution != shadowCubemapResolution ||
                   m_PreviousNear != GetEffectiveNearPlane() ||
                   m_PreviousFar != GetEffectiveFarPlane() ||
                   m_PreviousAlpha != shadowAlphaCutoff ||
                   m_ShadowCasterMaterial == null || m_ShadowCasterMaterial.shader != shadowCasterShader;
        }

        private void UpdatePreviousSettings()
        {
            var r = m_GaussianSplatRenderer;
            if (!r || !r.asset || !HasValidLightSource) return;
            m_PreviousLightPosition = EffectiveLightTransform.position;
            m_PreviousResolution = shadowCubemapResolution;
            m_PreviousNear = GetEffectiveNearPlane();
            m_PreviousFar = GetEffectiveFarPlane();
            m_PreviousAlpha = shadowAlphaCutoff;
            m_PreviousObjectMatrix = r.transform.localToWorldMatrix;
            m_PreviousSplatScale = r.m_SplatScale;
            m_PreviousOpacityScale = r.m_OpacityScale;
            m_PreviousAssetHash = r.asset.dataHash;
            m_PreviousSplatCount = r.splatCount;
            m_PreviousDeleted = r.editDeletedSplats;
            m_PreviousCut = r.editCutSplats;
            m_PreviousModified = r.editModified;
            m_PreviousSelectedBounds = r.editSelectedBounds;
            m_PreviousCutoutsHash = ComputeCutoutsHash();
        }

        private void EnsureShadowCasterMaterial()
        {
            if (!shadowCasterShader) {
                Debug.LogError($"[{nameof(GaussianSplatShadowRenderer)}] ShadowCasterShader가 할당되지 않았습니다.", this);
                enabled = false; // 또는 적절한 예외 처리
                return;
            }
            if (!m_ShadowCasterMaterial || m_ShadowCasterMaterial.shader != shadowCasterShader)
            {
                // 이전 머티리얼이 있다면 파괴
                if (m_ShadowCasterMaterial) 
                {
                    if (Application.isPlaying) Destroy(m_ShadowCasterMaterial);
                    else DestroyImmediate(m_ShadowCasterMaterial);
                }
                m_ShadowCasterMaterial = new Material(shadowCasterShader) { 
                    name = $"ShadowCasterSplat_Mat_{gameObject.GetInstanceID()}",
                    hideFlags = HideFlags.HideAndDontSave // 씬에 저장되지 않도록
                };
            }
        }
        
        private void EnsureGpuResourcesForCompute()
        {
            if (!m_GaussianSplatRenderer || !m_GaussianSplatRenderer.HasValidAsset) return;
            int splatCount = m_GaussianSplatRenderer.splatCount;
            if (splatCount == 0) return;

            if (m_LightViewDataBuffer == null || !m_LightViewDataBuffer.IsValid() || m_LightViewDataBuffer.count != splatCount)
            {
                CleanupLightViewBuffer();
                // struct LightViewData { float4 centerClipPos; float2 axis1; float2 axis2; float opacity; } = 36 bytes
                m_LightViewDataBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, splatCount, kLightViewDataStride) { name = "LightViewDataBuffer_GSSR" };
            }

            if (m_SharedLightDataBuffer == null || !m_SharedLightDataBuffer.IsValid() || m_SharedLightDataBuffer.count != splatCount)
            {
                CleanupSharedLightBuffer();
                m_SharedLightDataBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, splatCount, kSharedLightDataStride) { name = "SharedLightDataBuffer_GSSR" };
                m_SharedDataDirty = true;
            }

            if (m_LightIndirectArgsBuffer == null || !m_LightIndirectArgsBuffer.IsValid())
            {
                m_LightIndirectArgsBuffer?.Dispose();
                m_LightIndirectArgsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Structured, 5, sizeof(uint))
                    { name = "LightIndirectArgs_GSSR" };
            }
        }
        
        // UNITY_MATRIX_V 대체
        // Camera.worldToCameraMatrix는 카메라의 전방이 -Z축이 되는 OpenGL 표준 규칙을 따름
        // https://discussions.unity.com/t/unity-custom-camera-view-matrix-in-shader/533800/5
        private Matrix4x4 GetLightViewMatrixForFace(CubemapFace face)
        {
            if (!HasValidLightSource) return Matrix4x4.identity;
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
            Vector3 pos = EffectiveLightTransform.position;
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
            CleanupShadowCubemap();
            CleanupTransientBuffers();

            if (m_ShadowCasterMaterial != null)
            {
                if (Application.isPlaying) Destroy(m_ShadowCasterMaterial);
                else DestroyImmediate(m_ShadowCasterMaterial);
                m_ShadowCasterMaterial = null;
            }
        }
        
        private void CleanupShadowCubemap()
        {
            if (m_ShadowCubemapRT != null)
            {
                if (m_ShadowCubemapRT.IsCreated())
                {
                    m_ShadowCubemapRT.Release();
                }
                if (Application.isPlaying) Destroy(m_ShadowCubemapRT);
                else DestroyImmediate(m_ShadowCubemapRT);
                m_ShadowCubemapRT = null;
            }
            m_ShadowCubemapValid = false;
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
                    Debug.LogError($"[{nameof(GaussianSplatShadowRenderer)}] 큐브맵 RenderTexture 생성에 실패했습니다.", this);
                    CleanupShadowCubemap();
                    return null;
                }
                m_ShadowCubemapValid = false;
            }
            return m_ShadowCubemapRT;
        }
        internal bool HasValidShadowCubemap => m_ShadowCubemapValid && m_ShadowCubemapRT != null && m_ShadowCubemapRT.IsCreated();

        private void CleanupTransientBuffers()
        {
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
        private void OnDrawGizmos()
        {
            if (!showShadowGizmos || !HasValidLightSource)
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
