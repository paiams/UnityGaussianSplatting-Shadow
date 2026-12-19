// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GaussianSplatting.Runtime
{
    // Borrowed for one draw. Only array slices may need a staging face before copying.
    internal readonly struct ShadowMeshCasterTarget
    {
        internal readonly RenderTexture Destination, CopyFace;
        internal readonly int Slice, Resolution;
        internal readonly CubemapFace Face;
        internal bool IsArray => Face == CubemapFace.Unknown;

        internal ShadowMeshCasterTarget(RenderTexture cubemap, CubemapFace face)
        {
            Destination = cubemap;
            Resolution = cubemap.width;
            Face = face;
            Slice = 0;
            CopyFace = null;
        }

        internal ShadowMeshCasterTarget(RenderTexture array, int slice, RenderTexture copyFace = null)
        {
            Destination = array;
            Resolution = array.width;
            Face = CubemapFace.Unknown;
            Slice = slice;
            CopyFace = copyFace;
        }
    }

    // One tracker per shadow renderer. Collect replaces the current light's selection;
    // draw all of its faces before collecting the next light.
    internal sealed class ShadowMeshCasterTracker
    {
        private static readonly int s_CutoutMapID = Shader.PropertyToID("_GSCutoutMap");
        private static readonly int s_CutoutMapSTID = Shader.PropertyToID("_GSCutoutMap_ST");
        private static readonly int s_CutoutParamsID = Shader.PropertyToID("_GSCutoutParams");
        private static readonly (string Map, string ST)[] s_CutoutMaps =
        {
            ("_BaseMap", "_BaseMap_ST"), ("_BaseColorMap", "_BaseColorMap_ST"), ("_MainTex", "_MainTex_ST")
        };

        private readonly Func<Renderer[]> m_QueryScene;
        private Renderer[] m_SceneMeshRenderers;
        private int m_SceneMeshFrame = -1;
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
        private MaterialPropertyBlock m_CasterMpbScratch;

        internal IReadOnlyList<Renderer> Casters => m_MeshCasterScratch;
        internal bool HasUntrackedDynamic { get; private set; }
        internal Shader BakedShader => m_MeshShadowCasterMaterial ? m_MeshShadowCasterMaterial.shader : null;

        internal ShadowMeshCasterTracker() : this(QueryScene) { }

        internal ShadowMeshCasterTracker(Func<Renderer[]> queryScene)
        {
            m_QueryScene = queryScene ?? throw new ArgumentNullException(nameof(queryScene));
        }

        private static Renderer[] QueryScene() => Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None);

        // Preserve the shared scene and hash snapshot for the rest of this rendered frame.
        internal void MarkDirty() => m_SkinnedBones.Clear();

        internal void Release()
        {
            DestroyMaterial();
            m_SceneMeshRenderers = null;
            m_SceneMeshFrame = m_CasterHashFrame = -1;
            m_MeshCasterScratch.Clear();
            m_MeshMaterialScratch.Clear();
            m_CasterHashCache.Clear();
            m_SkinnedBones.Clear();
            m_DeadSkinnedCasters.Clear();
            m_CasterMpbScratch = null;
            HasUntrackedDynamic = false;
        }

        private void DestroyMaterial()
        {
            if (m_MeshShadowCasterMaterial)
            {
                if (Application.isPlaying) Object.Destroy(m_MeshShadowCasterMaterial);
                else Object.DestroyImmediate(m_MeshShadowCasterMaterial);
            }
            m_MeshShadowCasterMaterial = null;
        }

        internal bool EnsureMaterial(Shader meshShader)
        {
            if (!meshShader) return false;
            if (!m_MeshShadowCasterMaterial || m_MeshShadowCasterMaterial.shader != meshShader)
            {
                DestroyMaterial();
                m_MeshShadowCasterMaterial = new Material(meshShader) { hideFlags = HideFlags.HideAndDontSave };
            }
            return true;
        }

        // Caller ensures the material and brackets the face loop with culling and light globals.
        internal void DrawSlice(CommandBuffer cmd, ShadowMeshCasterTarget target, Matrix4x4 view, Matrix4x4 projection)
        {
            bool copyFace = target.CopyFace;
            int passOffset = target.IsArray ? 4 : 0;
            if (copyFace) cmd.SetRenderTarget(target.CopyFace);
            else if (target.IsArray) cmd.SetRenderTarget(target.Destination, 0, CubemapFace.Unknown, target.Slice);
            else cmd.SetRenderTarget(target.Destination, 0, target.Face);
            cmd.SetViewport(new Rect(0, 0, target.Resolution, target.Resolution));
            if (target.IsArray) cmd.ClearRenderTarget(true, true, Color.clear, 1f);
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
            if (copyFace) cmd.CopyTexture(target.CopyFace, 0, 0, target.Destination, target.Slice, 0);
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
                m_SceneMeshRenderers = m_QueryScene();
                m_SceneMeshFrame = frame;
            }
            return m_SceneMeshRenderers;
        }

        private static bool BoneListsEqual(Transform[] a, Transform[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; ++i)
                if (!ReferenceEquals(a[i], b[i])) return false;
            return true;
        }

        private int GetSkinnedPoseHash(SkinnedMeshRenderer skinned, Mesh mesh, out bool untrackedDynamic)
        {
            // SkinnedMeshRenderer.bones allocates a new array, so refresh it only in this per-frame hash path and
            // replace the cached bind list when same-mesh bone rebinds change it.
            Transform[] bones = skinned.bones;
            if (!m_SkinnedBones.TryGetValue(skinned, out var cached) || cached.Mesh != mesh || !BoneListsEqual(cached.Bones, bones))
                m_SkinnedBones[skinned] = cached = (mesh, bones);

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

        internal void Collect(Bounds lightBounds, LayerMask layers, out int stateHash)
        {
            var renderers = GetSceneMeshRenderers();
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
            HasUntrackedDynamic = false;
            stateHash = 0;
            foreach (var caster in renderers)
            {
                if (!caster || !(caster is MeshRenderer or SkinnedMeshRenderer) || !caster.enabled || !caster.gameObject.activeInHierarchy ||
                    caster.shadowCastingMode == ShadowCastingMode.Off || (layers.value & (1 << caster.gameObject.layer)) == 0 ||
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
                HasUntrackedDynamic |= cached.UntrackedDynamic;
                // Unsorted scene queries can return static casters in a different order.
                stateHash = unchecked(stateHash + System.HashCode.Combine(casterId, caster.transform.localToWorldMatrix,
                    caster.bounds, caster.shadowCastingMode, meshId, mesh.subMeshCount, cached.PoseHash, cached.MaterialHash));
            }
        }
    }
}
