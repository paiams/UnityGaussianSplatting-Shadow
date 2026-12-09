// SPDX-License-Identifier: MIT
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
#if GS_ENABLE_HDRP
using UnityEngine.Rendering.HighDefinition;
#endif

namespace GaussianSplatting.Editor
{
    public static class GSProbeHdrpAdapter
    {
        internal const string AmbientSkyName = "GS Ambient Sky";

        public static bool IsHdrpActive()
        {
#if GS_ENABLE_HDRP
            return GraphicsSettings.currentRenderPipeline is HDRenderPipelineAsset;
#else
            return false;
#endif
        }

        public static void ConfigureReflectionProbe(ReflectionProbe probe, Cubemap unconvolvedHdrCube,
            Bounds influenceBounds, List<string> warnings)
        {
#if GS_ENABLE_HDRP
            if (!IsHdrpActive()) return;
            var data = GSProbeBake.GetOrAdd<HDAdditionalReflectionData>(probe.gameObject);
            Undo.RecordObject(data, "Configure HDRP reflection probe");
            var capturePosition = probe.transform.position;
            Undo.RecordObject(probe.transform, "Position HDRP influence volume");
            probe.transform.position = influenceBounds.center;
            data.settingsRaw.proxySettings.capturePositionProxySpace =
                Quaternion.Inverse(probe.transform.rotation) * (capturePosition - influenceBounds.center);
            data.influenceVolume.boxSize = influenceBounds.size;
            data.influenceVolume.boxBlendDistancePositive = data.influenceVolume.boxBlendDistanceNegative =
                Vector3.one * probe.blendDistance;
            data.mode = ProbeSettings.Mode.Custom;
            data.SetTexture(ProbeSettings.Mode.Custom, unconvolvedHdrCube);
#endif
        }

        public static void ApplyLightIntensity(Light light, LightType type, float relativeIntensity, Color linearColor)
        {
            Undo.RecordObject(light, "Set extracted light intensity");
            light.color = new Color(
                Mathf.LinearToGammaSpace(Mathf.Max(0f, linearColor.r)),
                Mathf.LinearToGammaSpace(Mathf.Max(0f, linearColor.g)),
                Mathf.LinearToGammaSpace(Mathf.Max(0f, linearColor.b)),
                1f);
            float intensity = Mathf.Max(0.01f, relativeIntensity);
#if GS_ENABLE_HDRP
            if (IsHdrpActive())
            {
                var extra = GSProbeBake.GetOrAdd<HDAdditionalLightData>(light.gameObject);
                bool directional = type == LightType.Directional;
                // Invert SetMultiLightParameters' piecewise physical-intensity normalization.
                if (directional && intensity >= 0.05f)
                    intensity = Mathf.Min(intensity, 4f) * 100000f;
                else if (!directional && intensity > 0.8f)
                    intensity = Mathf.Pow(intensity / 0.08f, 2f);
                var unit = directional ? LightUnit.Lux : LightUnit.Candela;
#if UNITY_6000_0_OR_NEWER
                light.lightUnit = unit;
#else
                Undo.RecordObject(extra, "Set physical light intensity");
                extra.SetIntensity(intensity, unit);
                return;
#endif
            }
#endif
            light.intensity = intensity;
        }

        public static GameObject CreateOrUpdateHdrpAmbientSkyVolume(Transform rigRoot, Cubemap ambientSkyCube,
            float exposureMultiplier, List<string> warnings)
        {
#if GS_ENABLE_HDRP
            if (!IsHdrpActive()) return null;
            var obj = GSProbeBake.Child(rigRoot, AmbientSkyName);
            var volume = GSProbeBake.GetOrAdd<Volume>(obj);
            Undo.RecordObject(volume, "Apply HDRI sky");
            volume.isGlobal = true;
            foreach (var other in Object.FindObjectsByType<Volume>(FindObjectsSortMode.None))
            {
                if (other == volume || !other.isGlobal || !other.sharedProfile ||
                    !other.sharedProfile.TryGet<VisualEnvironment>(out var environment) ||
                    !environment.skyType.overrideState) continue;
                warnings?.Add($"Global sky volume '{other.name}' is also active. Check the volumes' priorities and camera layer mask.");
                break;
            }

            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            var path = AssetDatabase.GenerateUniqueAssetPath(System.IO.Path.ChangeExtension(
                AssetDatabase.GetAssetPath(ambientSkyCube), ".asset"));
            AssetDatabase.CreateAsset(profile, path);
            var visual = profile.Add<VisualEnvironment>();
            visual.skyType.Override((int)SkyType.HDRI);
            visual.skyAmbientMode.Override(SkyAmbientMode.Dynamic);
            var sky = profile.Add<HDRISky>();
            sky.hdriSky.Override(ambientSkyCube);
            sky.skyIntensityMode.Override(SkyIntensityMode.Multiplier);
            sky.multiplier.Override(Mathf.Max(0f, exposureMultiplier));
            AssetDatabase.AddObjectToAsset(visual, profile);
            AssetDatabase.AddObjectToAsset(sky, profile);
            EditorUtility.SetDirty(profile);
            AssetDatabase.SaveAssetIfDirty(profile);
            volume.sharedProfile = profile;
            return obj;
#else
            return null;
#endif
        }
    }
}
