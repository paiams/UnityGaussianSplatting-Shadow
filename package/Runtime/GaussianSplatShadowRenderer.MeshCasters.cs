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
    }
}
