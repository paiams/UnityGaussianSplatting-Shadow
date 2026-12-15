// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Unity.Profiling;
using Unity.Profiling.LowLevel;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.Serialization;

namespace GaussianSplatting.Runtime
{
    public partial class GaussianSplatShadowRenderer : MonoBehaviour
    {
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
    }
}
