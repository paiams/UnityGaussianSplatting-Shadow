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
        static readonly int s_QtsmResetOverflowID = Shader.PropertyToID("_QtsmResetOverflow");
        bool m_QtsmDispatched, m_QtsmOverflowReadbackPending, m_QtsmClearOverflowOnNextSlice;
        uint m_LoggedQtsmOverflowMask;
        int m_QtsmOverflowGeneration;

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
            m_QtsmDispatched = false;
            m_QtsmClearOverflowOnNextSlice = false;
            m_QtsmOverflowReadbackPending = false;
            m_LoggedQtsmOverflowMask = 0u;
            ++m_QtsmOverflowGeneration;
        }

        static void EnsureQtsmBuffer(ref GraphicsBuffer buffer, int count, int stride = sizeof(uint))
        {
            if (buffer != null && buffer.IsValid() && buffer.count == count) return;
            buffer?.Dispose();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride);
        }

        internal void PollQtsmOverflow()
        {
            if (!m_QtsmDispatched || m_QtsmOverflowReadbackPending) return;
            if (m_QtsmCountersBuffer == null || !m_QtsmCountersBuffer.IsValid())
            {
                m_QtsmDispatched = false;
                return;
            }
            m_QtsmDispatched = false;
            m_QtsmOverflowReadbackPending = true;
            m_QtsmClearOverflowOnNextSlice = true;
            int generation = m_QtsmOverflowGeneration;
            int perTileCap = EffectiveQtsmMaxSplatsPerTile;
            AsyncGPUReadback.Request(m_QtsmCountersBuffer, request =>
            {
                if (generation != m_QtsmOverflowGeneration || this == null) return;
                m_QtsmOverflowReadbackPending = false;
                if (request.hasError) return;
                var data = request.GetData<uint>();
                if (data.Length < 4) return;
                uint flags = data[3]; // projected count, tile references, wide count, overflow flags
                uint newFlags = flags & ~m_LoggedQtsmOverflowMask;
                if (newFlags != 0u)
                {
                    var message = "QTSM shadow overflow detected; shadows may be incomplete in dense areas.";
                    if ((newFlags & 1u) != 0u) message += $"\n- per-tile splat cap exceeded ({perTileCap})";
                    if ((newFlags & 2u) != 0u) message += $"\n- face reference cap exceeded ({kQtsmMaxFaceRefs})";
                    if ((newFlags & 4u) != 0u) message += $"\n- wide-splat cap exceeded ({kQtsmMaxWideSplats})";
                    if ((newFlags & 8u) != 0u) message += $"\n- projected splat cap exceeded ({m_TotalSplats})";
                    Debug.LogWarning(message, this);
                    m_LoggedQtsmOverflowMask |= newFlags;
                }
                if (flags == 0u) m_LoggedQtsmOverflowMask = 0u;
            });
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
            cmd.SetComputeIntParam(cs, s_QtsmResetOverflowID, m_QtsmClearOverflowOnNextSlice ? 1 : 0);
            m_QtsmClearOverflowOnNextSlice = false;
            m_QtsmDispatched = true;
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
    }
}
