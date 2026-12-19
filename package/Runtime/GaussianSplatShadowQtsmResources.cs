// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace GaussianSplatting.Runtime
{
    /// <summary>
    /// Owns every QTSM (quantile transmittance shadow map) GPU resource of one <see cref="GaussianSplatShadowRenderer"/>:
    /// compute shader/kernel/format support, crossings/meta/mesh-depth targets, dispatch buffers, overflow readback,
    /// and retired multi-light textures.
    /// Contract:
    /// - Plain internal object owned by exactly one renderer; it never reads renderer fields. Scene/settings inputs
    ///   (splat count, renderers, shared light data, caster settings) are passed per call.
    /// - Targets are read-only views; only this class creates, replaces, retires, or destroys them.
    /// - <see cref="Release"/> is idempotent, releases retired textures first, and invalidates any in-flight overflow
    ///   readback by bumping the generation. Compute support checks and the fallback-log latch survive release.
    /// - Steady-state calls allocate no managed memory except the overflow readback callback (same as before).
    /// </summary>
    internal sealed class ShadowQtsmResources
    {
        internal const int ProjectedSplatStride = 56;
        internal const int TileSize = 8;
        internal const int LargeSceneSplatCount = 2_500_000;
        internal const int MaxWideSplats = 256;
        internal const int MaxFaceRefs = 2097152;
        internal const int GroupSize = 256;
        internal const int SingleLightSlices = 6;

        static class Ids
        {
            internal static readonly int ResetOverflow = Shader.PropertyToID("_QtsmResetOverflow");
            internal static readonly int LinearDepthEncoding = Shader.PropertyToID("_QtsmLinearDepthEncoding");
            internal static readonly int BlockSums = Shader.PropertyToID("_QtsmBlockSums");
            internal static readonly int Counters = Shader.PropertyToID("_QtsmCounters");
            internal static readonly int CrossingsOut = Shader.PropertyToID("_QtsmCrossingsOut");
            internal static readonly int FaceIndex = Shader.PropertyToID("_QtsmFaceIndex");
            internal static readonly int MaxFaceRefs = Shader.PropertyToID("_QtsmMaxFaceRefs");
            internal static readonly int MaxProjectedSplats = Shader.PropertyToID("_QtsmMaxProjectedSplats");
            internal static readonly int MaxSplatsPerTile = Shader.PropertyToID("_QtsmMaxSplatsPerTile");
            internal static readonly int MaxWideSplats = Shader.PropertyToID("_QtsmMaxWideSplats");
            internal static readonly int MetaOut = Shader.PropertyToID("_QtsmMetaOut");
            internal static readonly int NumBlocks = Shader.PropertyToID("_QtsmNumBlocks");
            internal static readonly int NumTiles = Shader.PropertyToID("_QtsmNumTiles");
            internal static readonly int ProjectedSplats = Shader.PropertyToID("_QtsmProjectedSplats");
            internal static readonly int TileCounts = Shader.PropertyToID("_QtsmTileCounts");
            internal static readonly int TileCursors = Shader.PropertyToID("_QtsmTileCursors");
            internal static readonly int TileOffsets = Shader.PropertyToID("_QtsmTileOffsets");
            internal static readonly int TileSplatIds = Shader.PropertyToID("_QtsmTileSplatIds");
            internal static readonly int TilesX = Shader.PropertyToID("_QtsmTilesX");
            internal static readonly int TilesY = Shader.PropertyToID("_QtsmTilesY");
            internal static readonly int WideSplatIds = Shader.PropertyToID("_QtsmWideSplatIds");
            internal static readonly int LightScreenParams = Shader.PropertyToID("_LightScreenParams");
            internal static readonly int ShadowAlphaCutoff = Shader.PropertyToID("_ShadowAlphaCutoff");
            internal static readonly int ShadowMinOpacity = Shader.PropertyToID("_ShadowMinOpacity");
            internal static readonly int ShadowCasterParams = Shader.PropertyToID("_ShadowCasterParams");
            internal static readonly int SharedLightDataInput = Shader.PropertyToID("_SharedLightDataInput");
            internal static readonly int LightProjMatrix = Shader.PropertyToID("_LightProjMatrix");
            internal static readonly int LightNearPlane = Shader.PropertyToID("_LightNearPlaneGS");
            internal static readonly int LightFarPlane = Shader.PropertyToID("_LightFarPlaneGS");
            internal static readonly int LightMVPMatrix = Shader.PropertyToID("_LightMVPMatrix");
            internal static readonly int LightModelViewMatrix = Shader.PropertyToID("_LightModelViewMatrix");
        }

        // Logging context and destroyed-owner guard for the async overflow callback; may be null (tests).
        readonly Object m_Owner;

        ComputeShader m_Compute, m_CheckedShader;
        bool m_CheckedSupport, m_LoggedFallback;
        GraphicsFormat m_Format;
        int m_ClearFaceKernel, m_ProjectAndCountKernel, m_PrefixSumBlocksKernel, m_PrefixSumBlockTotalsKernel;
        int m_AddBlockOffsetsKernel, m_ScatterTilesKernel, m_EvaluateFaceKernel, m_SharedKernel;
        uint m_ProjectGroupSize, m_SharedGroupSize;

        RenderTexture m_Crossings, m_Meta, m_MeshDepth, m_MeshDepthFace;
        RenderTexture m_PreviousCrossings, m_PreviousMeta;
        bool m_HasMeshDepth;
        readonly List<RenderTexture> m_RetiredTextures = new();
        int m_RetiredFrame = -1;

        GraphicsBuffer m_ProjectedSplatsBuffer, m_TileCountsBuffer, m_TileOffsetsBuffer, m_TileCursorsBuffer;
        GraphicsBuffer m_BlockSumsBuffer, m_TileSplatIdsBuffer, m_WideSplatIdsBuffer, m_CountersBuffer;

        bool m_OverflowReadbackPending, m_ClearOverflowOnNextSlice;
        uint m_LoggedOverflowMask;
        int m_OverflowGeneration, m_DispatchedSplats;

        internal ShadowQtsmResources(Object owner) => m_Owner = owner;

        // ---- Read-only views -------------------------------------------------------------------------------

        /// <summary>True once <see cref="EnsureCompute"/> resolved every kernel and a usable texture format.</summary>
        internal bool IsSupported => m_Compute != null;
        /// <summary>Resolved QTSM compute shader (named Compute to avoid hiding UnityEngine.Shader).</summary>
        internal ComputeShader Compute => m_Compute;
        internal int SharedKernel => m_SharedKernel;
        internal uint ProjectGroupSize => m_ProjectGroupSize;
        internal uint SharedGroupSize => m_SharedGroupSize;
        internal GraphicsFormat Format => m_Format;
        internal RenderTexture Crossings => m_Crossings;
        internal RenderTexture Meta => m_Meta;
        internal RenderTexture MeshDepth => m_MeshDepth;
        /// <summary>Non-null only when depth-to-color face copies are supported; mesh faces render here, then copy.</summary>
        internal RenderTexture MeshDepthFace => m_MeshDepthFace;
        internal bool HasMeshDepth => m_HasMeshDepth;
        internal bool AreTargetsCreated => m_Crossings && m_Crossings.IsCreated() && m_Meta && m_Meta.IsCreated();
        internal bool IsMeshDepthCreated => m_MeshDepth && m_MeshDepth.IsCreated();

        // Guard-test views.
        internal int RetiredTextureCount => m_RetiredTextures.Count;
        internal int OverflowGeneration => m_OverflowGeneration;
        internal bool IsDispatchPendingReadback => m_DispatchedSplats > 0;
        internal bool IsOverflowReadbackPending => m_OverflowReadbackPending;
        internal bool HasBuffers => m_CountersBuffer != null;

        // ---- Configuration ---------------------------------------------------------------------------------

        /// <summary>Bound the per-pixel QTSM work in a six-face bake on large scenes.</summary>
        internal static int MaxSplatsPerTile(int totalSplats) => totalSplats <= 1_000_000 ? 1024 :
            totalSplats <= LargeSceneSplatCount ? 512 : 256;

        internal static int RoundToTile(int value) => (value + TileSize - 1) / TileSize * TileSize;

        /// <summary>Single-light QTSM face resolution (the stochastic-depth branch stays with the renderer).</summary>
        internal int EffectiveResolution(int requested, int totalSplats) =>
            EffectiveResolution(requested, totalSplats, m_Format);

        internal static int EffectiveResolution(int requested, int totalSplats, GraphicsFormat format) =>
            RoundToTile(Mathf.Clamp(requested, 64,
                totalSplats > LargeSceneSplatCount || format == GraphicsFormat.R32G32B32A32_SFloat ? 512 : 1024));

        /// <summary>Multi-light slice resolution shared by QTSM and mesh-depth arrays.</summary>
        internal int MultiLightResolution(int requested, int qtsmSlices, int totalSplats) =>
            MultiLightResolution(requested, qtsmSlices, totalSplats, m_Format);

        internal static int MultiLightResolution(int requested, int qtsmSlices, int totalSplats, GraphicsFormat format)
        {
            int maxRes = qtsmSlices > 6 ? (format == GraphicsFormat.R32G32B32A32_SFloat ? 256 : 512) : 1024;
            if (qtsmSlices > 0 && totalSplats > LargeSceneSplatCount) maxRes = Mathf.Min(maxRes, 512);
            return RoundToTile(Mathf.Clamp(requested, 64, maxRes));
        }

        /// <summary>Prefers RGBA16F, falls back to RGBA32F; returns whether the chosen format is usable.</summary>
        internal static bool TrySelectFormat(System.Func<GraphicsFormat, bool> isSupported, out GraphicsFormat format)
        {
            format = GraphicsFormat.R16G16B16A16_SFloat;
            if (!isSupported(format)) format = GraphicsFormat.R32G32B32A32_SFloat;
            return isSupported(format);
        }

        static bool IsLoadStoreSampleSupported(GraphicsFormat format) =>
            SystemInfo.IsFormatSupported(format, GraphicsFormatUsage.LoadStore | GraphicsFormatUsage.Sample);

        /// <summary>
        /// Resolves kernels and format for <paramref name="cs"/>; the result is cached until the shader changes.
        /// <paramref name="becameSupported"/> is true only on the call that newly resolved support; the renderer
        /// must then mark shadows dirty (former EnsureQtsmCompute side effect).
        /// </summary>
        internal bool EnsureCompute(ComputeShader cs, out bool becameSupported)
        {
            becameSupported = false;
            if (m_CheckedSupport && m_CheckedShader == cs) return m_Compute != null;

            m_CheckedSupport = true;
            m_CheckedShader = cs;
            m_Compute = null;
            m_ProjectGroupSize = m_SharedGroupSize = 0;
            if (!cs || !SystemInfo.supportsComputeShaders || !SystemInfo.supports2DArrayTextures) return false;

            if (!TrySelectFormat(IsLoadStoreSampleSupported, out m_Format) ||
                !TryFindSupportedKernel(cs, "CSQtsmCalcSharedLightData", out m_SharedKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmClearFace", out m_ClearFaceKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmProjectAndCount", out m_ProjectAndCountKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmPrefixSumBlocks", out m_PrefixSumBlocksKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmPrefixSumBlockTotals", out m_PrefixSumBlockTotalsKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmAddBlockOffsets", out m_AddBlockOffsetsKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmScatterTiles", out m_ScatterTilesKernel) ||
                !TryFindSupportedKernel(cs, "CSQtsmEvaluateFace", out m_EvaluateFaceKernel))
                return false;

            cs.GetKernelThreadGroupSizes(m_ProjectAndCountKernel, out m_ProjectGroupSize, out _, out _);
            cs.GetKernelThreadGroupSizes(m_SharedKernel, out m_SharedGroupSize, out _, out _);
            if (m_ProjectGroupSize == 0 || m_SharedGroupSize == 0) return false;
            m_Compute = cs;
            becameSupported = true;
            return true;
        }

        /// <summary>Logs the Stochastic Depth fallback warning once per collaborator lifetime.</summary>
        internal void LogFallbackOnce()
        {
            if (m_LoggedFallback) return;
            Debug.LogWarning("QTSM compute kernels or texture formats unavailable. Using Stochastic Depth.", m_Owner);
            m_LoggedFallback = true;
        }

        static bool TryFindSupportedKernel(ComputeShader cs, string name, out int kernel)
        {
            kernel = cs.HasKernel(name) ? cs.FindKernel(name) : -1;
            return kernel >= 0 && cs.IsSupported(kernel);
        }

        // ---- Texture helpers -------------------------------------------------------------------------------

        static void DestroyResource(Object resource)
        {
            if (!resource) return;
            if (Application.isPlaying) Object.Destroy(resource);
            else Object.DestroyImmediate(resource);
        }

        /// <summary>Releases and destroys <paramref name="rt"/> (Unity fake-null safe) and clears the reference.</summary>
        internal static void ReleaseTexture(ref RenderTexture rt)
        {
            if (!rt) return;
            rt.Release();
            DestroyResource(rt);
            rt = null;
        }

        /// <summary>Keeps <paramref name="rt"/> if it matches <paramref name="desc"/>; otherwise recreates it.</summary>
        internal static bool EnsureTexture(ref RenderTexture rt, string name, RenderTextureDescriptor desc)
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

        RenderTextureDescriptor TargetDescriptor(int res, int slices) => new(res, res, m_Format, 0)
        {
            dimension = TextureDimension.Tex2DArray, volumeDepth = slices, enableRandomWrite = true, msaaSamples = 1
        };

        // ---- Single-light targets --------------------------------------------------------------------------

        /// <summary>
        /// Ensures six-slice crossings/meta arrays and, when <paramref name="meshDepth"/>, six mesh-depth slices.
        /// <see cref="HasMeshDepth"/> is updated before mesh-depth allocation, matching the former bake path.
        /// </summary>
        internal bool EnsureSingleTargets(int res, bool meshDepth)
        {
            var desc = TargetDescriptor(res, SingleLightSlices);
            if (!EnsureTexture(ref m_Crossings, "GS_QtsmCrossings", desc) ||
                !EnsureTexture(ref m_Meta, "GS_QtsmMeta", desc)) return false;
            m_HasMeshDepth = meshDepth;
            return EnsureMeshDepthTextures(res, meshDepth ? SingleLightSlices : 0);
        }

        /// <summary>Allocates <paramref name="slices"/> mesh-depth slices, or releases mesh depth when zero.</summary>
        internal bool EnsureMeshDepthTextures(int res, int slices)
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
                if (!EnsureTexture(ref m_MeshDepth, "GS_QtsmMeshDepth", desc)) return false;
                if (copyFace)
                {
                    desc.dimension = TextureDimension.Tex2D;
                    desc.volumeDepth = 1;
                    desc.depthStencilFormat = depthFormat;
                    if (!EnsureTexture(ref m_MeshDepthFace, "GS_QtsmMeshDepthFace", desc)) return false;
                }
                else ReleaseTexture(ref m_MeshDepthFace);
            }
            else
            {
                ReleaseTexture(ref m_MeshDepth);
                ReleaseTexture(ref m_MeshDepthFace);
            }

            return true;
        }

        /// <summary>Multi-light bake publishes whether mesh-depth slices are bound (meshSlices &gt; 0).</summary>
        internal void SetHasMeshDepth(bool value) => m_HasMeshDepth = value;

        // ---- Multi-light targets ---------------------------------------------------------------------------

        /// <summary>
        /// Ensures multi-light crossings/meta arrays of <paramref name="qtsmSlices"/> + <paramref name="stagingSlices"/>
        /// slices. <paramref name="forceReset"/> is the renderer's "entering multi-light or resolution changed" signal.
        /// On success: <paramref name="reset"/> is true when prior slice contents cannot be reused (includes
        /// replacement without copy support); <paramref name="replaced"/> is true when new arrays were allocated and
        /// <see cref="CopyPreviousSlices"/> may copy retained slices. Replaced or dropped arrays are retired, not
        /// destroyed, because recorded copies and earlier cameras may still read them this frame.
        /// On allocation failure returns false and leaves current targets and the retired list unchanged.
        /// </summary>
        internal bool EnsureMultiTargets(int res, int qtsmSlices, int stagingSlices, int previousQtsmSlices,
            bool forceReset, bool canCopySlices, int frame, out bool reset, out bool replaced)
        {
            var oldCrossings = m_Crossings;
            var oldMeta = m_Meta;
            m_PreviousCrossings = oldCrossings;
            m_PreviousMeta = oldMeta;
            reset = forceReset || !oldCrossings || !oldCrossings.IsCreated() || !oldMeta || !oldMeta.IsCreated() ||
                oldCrossings.graphicsFormat != m_Format;
            replaced = qtsmSlices > 0 &&
                (reset || qtsmSlices != previousQtsmSlices || oldCrossings.volumeDepth != qtsmSlices + stagingSlices);
            if (replaced)
            {
                if (!AllocateMultiTargets(res, qtsmSlices + stagingSlices)) return false;
                reset |= !canCopySlices;
            }
            if (qtsmSlices == 0)
            {
                m_Crossings = null;
                m_Meta = null;
            }
            if (replaced || qtsmSlices == 0)
            {
                if (oldCrossings) m_RetiredTextures.Add(oldCrossings);
                if (oldMeta) m_RetiredTextures.Add(oldMeta);
                m_RetiredFrame = frame;
            }
            return true;
        }

        bool AllocateMultiTargets(int res, int slices)
        {
            var desc = TargetDescriptor(res, slices);
            RenderTexture crossings = null, meta = null;
            if (!EnsureTexture(ref crossings, "GS_QtsmCrossings", desc) ||
                !EnsureTexture(ref meta, "GS_QtsmMeta", desc))
            {
                ReleaseTexture(ref crossings);
                ReleaseTexture(ref meta);
                return false;
            }
            m_Crossings = crossings;
            m_Meta = meta;
            return true;
        }

        /// <summary>Copies slices from the arrays current before the last <see cref="EnsureMultiTargets"/> call.</summary>
        internal void CopyPreviousSlices(CommandBuffer cmd, int from, int to, int count) =>
            CopySlices(cmd, m_PreviousCrossings, m_PreviousMeta, from, to, count);

        /// <summary>Copies slices within the current arrays (staging slices into a light's published range).</summary>
        internal void CopyCurrentSlices(CommandBuffer cmd, int from, int to, int count) =>
            CopySlices(cmd, m_Crossings, m_Meta, from, to, count);

        void CopySlices(CommandBuffer cmd, RenderTexture crossings, RenderTexture meta, int from, int to, int count)
        {
            for (int slice = 0; slice < count; slice++)
            {
                cmd.CopyTexture(crossings, from + slice, 0, m_Crossings, to + slice, 0);
                cmd.CopyTexture(meta, from + slice, 0, m_Meta, to + slice, 0);
            }
        }

        /// <summary>Frame-boundary release: destroys retired arrays once a later frame starts a multi-light bake.</summary>
        internal void ReleaseRetiredIfNewFrame(int frame)
        {
            if (m_RetiredFrame != frame) ReleaseRetired();
        }

        /// <summary>Destroys all retired arrays now. Idempotent.</summary>
        internal void ReleaseRetired()
        {
            foreach (var retired in m_RetiredTextures)
            {
                var texture = retired;
                ReleaseTexture(ref texture);
            }
            m_RetiredTextures.Clear();
            m_PreviousCrossings = null;
            m_PreviousMeta = null;
        }

        // ---- Dispatch ---------------------------------------------------------------------------------------

        static void EnsureBuffer(ref GraphicsBuffer buffer, int count, int stride = sizeof(uint))
        {
            if (buffer != null && buffer.IsValid() && buffer.count == count) return;
            buffer?.Dispose();
            buffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, stride);
        }

        /// <summary>
        /// Ensures dispatch buffers and records per-bake compute parameters/bindings. Requires
        /// <see cref="IsSupported"/> and current crossings/meta targets.
        /// </summary>
        internal void PrepareDispatch(CommandBuffer cmd, int res, int totalSplats, GraphicsBuffer sharedLightData,
            float alphaCutoff, float minOpacity, Vector4 casterParams)
        {
            int tiles = res / TileSize;
            int numTiles = tiles * tiles;
            int blocks = (numTiles + GroupSize - 1) / GroupSize;
            EnsureBuffer(ref m_ProjectedSplatsBuffer, totalSplats, ProjectedSplatStride);
            EnsureBuffer(ref m_TileCountsBuffer, numTiles);
            EnsureBuffer(ref m_TileOffsetsBuffer, numTiles);
            EnsureBuffer(ref m_TileCursorsBuffer, numTiles);
            EnsureBuffer(ref m_BlockSumsBuffer, 256);
            EnsureBuffer(ref m_TileSplatIdsBuffer, MaxFaceRefs);
            EnsureBuffer(ref m_WideSplatIdsBuffer, MaxWideSplats);
            EnsureBuffer(ref m_CountersBuffer, 4);
            var cs = m_Compute;
            cmd.SetComputeIntParam(cs, Ids.MaxProjectedSplats, totalSplats);
            cmd.SetComputeIntParam(cs, Ids.TilesX, tiles);
            cmd.SetComputeIntParam(cs, Ids.TilesY, tiles);
            cmd.SetComputeIntParam(cs, Ids.NumTiles, numTiles);
            cmd.SetComputeIntParam(cs, Ids.NumBlocks, blocks);
            cmd.SetComputeIntParam(cs, Ids.MaxSplatsPerTile, MaxSplatsPerTile(totalSplats));
            cmd.SetComputeIntParam(cs, Ids.MaxFaceRefs, MaxFaceRefs);
            cmd.SetComputeIntParam(cs, Ids.MaxWideSplats, MaxWideSplats);

            cmd.SetComputeVectorParam(cs, Ids.LightScreenParams, new Vector4(res, res, 1f / res, 1f / res));
            cmd.SetComputeFloatParam(cs, Ids.ShadowAlphaCutoff, alphaCutoff);
            cmd.SetComputeFloatParam(cs, Ids.ShadowMinOpacity, minOpacity);
            cmd.SetComputeVectorParam(cs, Ids.ShadowCasterParams, casterParams);
            cmd.SetComputeBufferParam(cs, m_ProjectAndCountKernel, Ids.SharedLightDataInput, sharedLightData);
            cmd.SetComputeBufferParam(cs, m_ClearFaceKernel, Ids.TileCounts, m_TileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_ClearFaceKernel, Ids.TileCursors, m_TileCursorsBuffer);
            cmd.SetComputeBufferParam(cs, m_ClearFaceKernel, Ids.Counters, m_CountersBuffer);
            cmd.SetComputeBufferParam(cs, m_ProjectAndCountKernel, Ids.ProjectedSplats, m_ProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_ProjectAndCountKernel, Ids.TileCounts, m_TileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_ProjectAndCountKernel, Ids.WideSplatIds, m_WideSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_ProjectAndCountKernel, Ids.Counters, m_CountersBuffer);
            cmd.SetComputeBufferParam(cs, m_PrefixSumBlocksKernel, Ids.TileCounts, m_TileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_PrefixSumBlocksKernel, Ids.TileOffsets, m_TileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_PrefixSumBlocksKernel, Ids.BlockSums, m_BlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_PrefixSumBlockTotalsKernel, Ids.BlockSums, m_BlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_PrefixSumBlockTotalsKernel, Ids.Counters, m_CountersBuffer);
            cmd.SetComputeBufferParam(cs, m_AddBlockOffsetsKernel, Ids.TileCounts, m_TileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_AddBlockOffsetsKernel, Ids.TileOffsets, m_TileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_AddBlockOffsetsKernel, Ids.BlockSums, m_BlockSumsBuffer);
            cmd.SetComputeBufferParam(cs, m_AddBlockOffsetsKernel, Ids.Counters, m_CountersBuffer);
            cmd.SetComputeBufferParam(cs, m_ScatterTilesKernel, Ids.ProjectedSplats, m_ProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_ScatterTilesKernel, Ids.TileOffsets, m_TileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_ScatterTilesKernel, Ids.TileCursors, m_TileCursorsBuffer);
            cmd.SetComputeBufferParam(cs, m_ScatterTilesKernel, Ids.TileSplatIds, m_TileSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_ScatterTilesKernel, Ids.Counters, m_CountersBuffer);
            cmd.SetComputeBufferParam(cs, m_EvaluateFaceKernel, Ids.ProjectedSplats, m_ProjectedSplatsBuffer);
            cmd.SetComputeBufferParam(cs, m_EvaluateFaceKernel, Ids.TileCounts, m_TileCountsBuffer);
            cmd.SetComputeBufferParam(cs, m_EvaluateFaceKernel, Ids.TileOffsets, m_TileOffsetsBuffer);
            cmd.SetComputeBufferParam(cs, m_EvaluateFaceKernel, Ids.TileSplatIds, m_TileSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_EvaluateFaceKernel, Ids.WideSplatIds, m_WideSplatIdsBuffer);
            cmd.SetComputeBufferParam(cs, m_EvaluateFaceKernel, Ids.Counters, m_CountersBuffer);
            cmd.SetComputeTextureParam(cs, m_EvaluateFaceKernel, Ids.CrossingsOut, m_Crossings);
            cmd.SetComputeTextureParam(cs, m_EvaluateFaceKernel, Ids.MetaOut, m_Meta);
        }

        /// <summary>
        /// Records one QTSM slice bake into <paramref name="slice"/> of the current arrays. Must follow
        /// <see cref="PrepareDispatch"/> with the same <paramref name="res"/> and <paramref name="totalSplats"/>.
        /// An orthographic projection (m33 == 1) selects linear depth encoding.
        /// </summary>
        internal void DispatchSlice(CommandBuffer cmd, int res, int slice, Matrix4x4 view, Matrix4x4 rawProjection,
            float near, float far, List<GaussianSplatRenderer> splatRenderers, int totalSplats)
        {
            var cs = m_Compute;
            int tiles = res / TileSize;
            int blocks = (tiles * tiles + GroupSize - 1) / GroupSize;
            cmd.SetComputeIntParam(cs, Ids.FaceIndex, slice);
            cmd.SetComputeIntParam(cs, Ids.LinearDepthEncoding, rawProjection.m33 == 1f ? 1 : 0);
            cmd.SetComputeMatrixParam(cs, Ids.LightProjMatrix, rawProjection);
            cmd.SetComputeFloatParam(cs, Ids.LightNearPlane, near);
            cmd.SetComputeFloatParam(cs, Ids.LightFarPlane, far);
            cmd.SetComputeIntParam(cs, Ids.ResetOverflow, m_ClearOverflowOnNextSlice ? 1 : 0);
            m_ClearOverflowOnNextSlice = false;
            m_DispatchedSplats = totalSplats;
            cmd.DispatchCompute(cs, m_ClearFaceKernel, blocks, 1, 1);
            int offset = 0;
            foreach (var gs in splatRenderers)
            {
                var mv = view * gs.transform.localToWorldMatrix;
                cmd.SetComputeIntParam(cs, GaussianSplatRenderer.Props.SplatCount, gs.splatCount);
                cmd.SetComputeIntParam(cs, GaussianSplatRenderer.Props.SplatOffset, offset);
                cmd.SetComputeMatrixParam(cs, Ids.LightMVPMatrix, rawProjection * mv);
                cmd.SetComputeMatrixParam(cs, Ids.LightModelViewMatrix, mv);
                cmd.DispatchCompute(cs, m_ProjectAndCountKernel, (gs.splatCount - 1) / (int)m_ProjectGroupSize + 1, 1, 1);
                offset += gs.splatCount;
            }
            cmd.DispatchCompute(cs, m_PrefixSumBlocksKernel, blocks, 1, 1);
            cmd.DispatchCompute(cs, m_PrefixSumBlockTotalsKernel, 1, 1, 1);
            cmd.DispatchCompute(cs, m_AddBlockOffsetsKernel, blocks, 1, 1);
            cmd.DispatchCompute(cs, m_ScatterTilesKernel, (totalSplats - 1) / GroupSize + 1, 1, 1);
            cmd.DispatchCompute(cs, m_EvaluateFaceKernel, tiles, tiles, 1);
        }

        // ---- Overflow readback ------------------------------------------------------------------------------

        /// <summary>
        /// Requests one async counters readback after a dispatch and logs newly seen overflow flags once.
        /// The callback is ignored after <see cref="Release"/>/<see cref="ReleaseBuffers"/> (generation bump) or once the
        /// owner object is destroyed. The next dispatched slice asks the shader to reset its overflow flags.
        /// </summary>
        internal void PollOverflow()
        {
            if (!IsDispatchPendingReadback || m_OverflowReadbackPending) return;
            // Keep both warning caps tied to the last dispatch, even if streaming changes the count.
            int totalSplats = m_DispatchedSplats;
            m_DispatchedSplats = 0;
            if (m_CountersBuffer == null || !m_CountersBuffer.IsValid()) return;
            m_OverflowReadbackPending = true;
            m_ClearOverflowOnNextSlice = true;
            int generation = m_OverflowGeneration;
            int perTileCap = MaxSplatsPerTile(totalSplats);
            AsyncGPUReadback.Request(m_CountersBuffer, request =>
            {
                // `is not null && == null`: owner was supplied and has since been destroyed (Unity fake null).
                if (generation != m_OverflowGeneration || (m_Owner is not null && m_Owner == null)) return;
                m_OverflowReadbackPending = false;
                if (request.hasError) return;
                var data = request.GetData<uint>();
                if (data.Length < 4) return;
                uint flags = data[3]; // projected count, tile references, wide count, overflow flags
                uint newFlags = flags & ~m_LoggedOverflowMask;
                if (newFlags != 0u)
                {
                    var message = "QTSM shadow overflow detected; shadows may be incomplete in dense areas.";
                    if ((newFlags & 1u) != 0u) message += $"\n- per-tile splat cap exceeded ({perTileCap})";
                    if ((newFlags & 2u) != 0u) message += $"\n- face reference cap exceeded ({MaxFaceRefs})";
                    if ((newFlags & 4u) != 0u) message += $"\n- wide-splat cap exceeded ({MaxWideSplats})";
                    if ((newFlags & 8u) != 0u) message += $"\n- projected splat cap exceeded ({totalSplats})";
                    Debug.LogWarning(message, m_Owner);
                    m_LoggedOverflowMask |= newFlags;
                }
                if (flags == 0u) m_LoggedOverflowMask = 0u;
            });
        }

        // ---- Release ----------------------------------------------------------------------------------------

        /// <summary>Disposes dispatch buffers and resets overflow state; invalidates pending readbacks. Idempotent.</summary>
        internal void ReleaseBuffers()
        {
            m_ProjectedSplatsBuffer?.Dispose();
            m_ProjectedSplatsBuffer = null;
            m_TileCountsBuffer?.Dispose();
            m_TileCountsBuffer = null;
            m_TileOffsetsBuffer?.Dispose();
            m_TileOffsetsBuffer = null;
            m_TileCursorsBuffer?.Dispose();
            m_TileCursorsBuffer = null;
            m_BlockSumsBuffer?.Dispose();
            m_BlockSumsBuffer = null;
            m_TileSplatIdsBuffer?.Dispose();
            m_TileSplatIdsBuffer = null;
            m_WideSplatIdsBuffer?.Dispose();
            m_WideSplatIdsBuffer = null;
            m_CountersBuffer?.Dispose();
            m_CountersBuffer = null;
            m_DispatchedSplats = 0;
            m_ClearOverflowOnNextSlice = false;
            m_OverflowReadbackPending = false;
            m_LoggedOverflowMask = 0u;
            ++m_OverflowGeneration;
        }

        /// <summary>Releases retired arrays, all targets, and buffers (former ReleaseQtsmResources). Idempotent.</summary>
        internal void Release()
        {
            ReleaseRetired();
            ReleaseTexture(ref m_Crossings);
            ReleaseTexture(ref m_Meta);
            ReleaseTexture(ref m_MeshDepth);
            ReleaseTexture(ref m_MeshDepthFace);
            m_HasMeshDepth = false;
            ReleaseBuffers();
        }
    }
}
