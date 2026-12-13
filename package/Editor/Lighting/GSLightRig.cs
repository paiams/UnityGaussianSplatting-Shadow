// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Shadow = GaussianSplatting.Runtime.GaussianSplatShadowRenderer;

namespace GaussianSplatting.Editor
{
    public sealed class GSLightRigApplyResult
    {
        public GameObject RigRoot;
        public Shadow ShadowRenderer;
        public List<Light> CreatedLights = new();
        public GSProbeBakeResult ProbeResult;
        public List<string> Warnings = new();
    }

    [InitializeOnLoad]
    public static class GSLightRig
    {
        const string UndoName = "Apply Extracted GS Lights & Probes";
        const string RigName = "GS_ExtractedLightingRig";
        const string RigPrefix = "GS Extracted";
        const string LightContainerName = "Generated Lights";
        const string OwnershipMarker = "GaussianSplatting.ExtractedLightingRig.738b7a4f";

        static GSLightRig()
        {
            Undo.undoRedoPerformed -= RefreshShadows;
            Undo.undoRedoPerformed += RefreshShadows;
        }

        static void RefreshShadows()
        {
            foreach (var shadow in Object.FindObjectsByType<Shadow>(FindObjectsSortMode.None))
                if (shadow.isActiveAndEnabled)
                    shadow.MarkShadowsDirty();
        }

        public static GSLightRigApplyResult Apply(IReadOnlyList<GaussianSplatRenderer> sources, GSCaptureBundle capture,
            GSInferenceResult inference, GSExtractionSettings settings, Shadow targetShadowRenderer = null,
            bool startNativeLightProbeBake = false)
        {
            if (sources == null) throw new ArgumentNullException(nameof(sources));
            if (capture == null) throw new ArgumentNullException(nameof(capture));
            if (inference == null) throw new ArgumentNullException(nameof(inference));
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            var scene = targetShadowRenderer ? targetShadowRenderer.gameObject.scene : default;
            if (targetShadowRenderer && !scene.IsValid())
                throw new ArgumentException("Choose a shadow renderer in a loaded scene.", nameof(targetShadowRenderer));
            foreach (var source in sources)
            {
                if (!source) continue;
                if (!scene.IsValid()) scene = source.gameObject.scene;
                if (source.gameObject.scene != scene)
                    throw new ArgumentException("The splat sources and shadow renderer must belong to the same scene.");
            }
            if (!scene.IsValid()) scene = SceneManager.GetActiveScene();
            if (!scene.isLoaded || EditorSceneManager.IsPreviewScene(scene))
                throw new InvalidOperationException("Apply extracted lighting to a loaded scene.");

            var result = new GSLightRigApplyResult();
            var acceptedLights = SelectLights(inference, result.Warnings);
            var probeCapture = settings.bakeReflectionProbes ? ResizeProbes(capture, settings.reflectionResolution) : capture;
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(UndoName);
            try
            {
                var lights = GetOrCreateLightContainer(scene);
                var root = result.RigRoot = lights.parent.gameObject;
                var shadow = result.ShadowRenderer = targetShadowRenderer ? targetShadowRenderer : FindShadowRenderer(scene, root);
                var entries = shadow.shadowLights?.FindAll(entry =>
                    entry.light && !entry.light.transform.IsChildOf(lights)) ?? new List<Shadow.ShadowLightEntry>();

                for (int i = lights.childCount - 1; i >= 0; i--)
                    if (lights.GetChild(i).TryGetComponent<Light>(out _))
                        Undo.DestroyObjectImmediate(lights.GetChild(i).gameObject);

                var admitted = new HashSet<Light>();
                var usedSlots = new Dictionary<LightType, int>();
                foreach (var entry in entries)
                    if (entry.enabled && entry.light.isActiveAndEnabled && admitted.Add(entry.light))
                        usedSlots[entry.light.type] = usedSlots.GetValueOrDefault(entry.light.type) + 1;

                inference.AmbientSH = GSLightInference.ProjectAmbientSH(capture.Probes, acceptedLights);
                foreach (var extracted in acceptedLights)
                {
                    var light = CreateLight(lights, extracted, settings.intensityMultiplier, capture.PlayableBounds, out float relativeIntensity);
                    result.CreatedLights.Add(light);
                    int slots = usedSlots.GetValueOrDefault(light.type);
                    if (slots >= LightCap(light.type))
                    {
                        light.shadows = LightShadows.None;
                        string warning = $"'{light.name}' exceeds the QTSM {light.type} shadow limit ({LightCap(light.type)}) and was created as a non-shadow fill light.";
                        result.Warnings.Add(warning);
                        continue;
                    }
                    usedSlots[light.type] = slots + 1;
                    entries.Add(CreateShadowEntry(light, extracted, inference.AmbientSH, light.intensity / relativeIntensity));
                }

                Undo.RegisterCompleteObjectUndo(shadow, UndoName);
                if (shadow.shadowBackendMode != Shadow.ShadowBackendMode.QuantileTransmittance ||
                    shadow.lightDiscoveryMode != Shadow.LightDiscoveryMode.Manual)
                    result.Warnings.Add($"'{shadow.name}' now uses Quantile Transmittance and Manual discovery to use the extracted shadow entries.");
                shadow.shadowBackendMode = Shadow.ShadowBackendMode.QuantileTransmittance;
                shadow.lightDiscoveryMode = Shadow.LightDiscoveryMode.Manual;
                shadow.shadowLights = entries;
                PrefabUtility.RecordPrefabInstancePropertyModifications(shadow);

                var bakeInference = new GSInferenceResult { Lights = acceptedLights, AmbientSH = inference.AmbientSH };
                result.ProbeResult = GSProbeBake.BakeAndApplyProbes(root.transform, probeCapture, bakeInference, settings, RigPrefix);
                result.Warnings.AddRange(result.ProbeResult.Warnings);
                RemoveUnusedProbes(root.transform, capture, settings);

                shadow.MarkShadowsDirty();
                EditorSceneManager.MarkSceneDirty(scene);
                Undo.FlushUndoRecordObjects();
                Undo.SetCurrentGroupName(UndoName);
                Undo.CollapseUndoOperations(group);
            }
            catch
            {
                Undo.FlushUndoRecordObjects();
                Undo.RevertAllDownToGroup(group);
                throw;
            }

            if (settings.bakeLightProbeGroup && startNativeLightProbeBake && result.ProbeResult.LightProbeGroupObject &&
                !GSProbeBake.StartNativeLightProbeBake())
                result.Warnings.Add("Unity could not start the native light probe bake. Check the Lighting window for an active bake.");
            return result;
        }

        static Transform GetOrCreateLightContainer(Scene scene)
        {
            foreach (var root in scene.GetRootGameObjects())
            {
                var container = root.transform.Find(LightContainerName);
                if (container && container.Find(OwnershipMarker))
                    return container;
            }

            var rig = new GameObject(RigName);
            SceneManager.MoveGameObjectToScene(rig, scene);
            Undo.RegisterCreatedObjectUndo(rig, UndoName);
            var lights = GSProbeBake.Child(rig.transform, LightContainerName);
            // Keep a persistent ownership marker without adding an editor-only component to the scene.
            var marker = new GameObject(OwnershipMarker) { hideFlags = HideFlags.HideInHierarchy };
            marker.transform.SetParent(lights.transform, false);
            Undo.RegisterCreatedObjectUndo(marker, UndoName);
            return lights.transform;
        }

        static Shadow FindShadowRenderer(Scene scene, GameObject root)
        {
            if (root.TryGetComponent<Shadow>(out var owned) && owned.isActiveAndEnabled)
                return owned;
            foreach (var shadow in Object.FindObjectsByType<Shadow>(FindObjectsSortMode.None))
                if (shadow.isActiveAndEnabled && shadow.gameObject.scene == scene)
                    return shadow;
            return owned ? owned : Undo.AddComponent<Shadow>(root);
        }

        static int LightCap(LightType type) => type switch
        {
            LightType.Directional => 1,
            LightType.Point => 2,
            LightType.Spot => 4,
            _ => 0
        };

        static List<GSExtractedLight> SelectLights(GSInferenceResult inference, List<string> warnings)
        {
            var lights = new List<GSExtractedLight>();
            int directionalCount = 0;
            foreach (var light in inference.Lights)
            {
                if (light == null || !light.Accepted) continue;
                if (light.Type == LightType.Directional)
                {
                    if (directionalCount >= 1)
                    {
                        warnings.Add($"Skipped '{light.Label}'. Only one Directional light is supported.");
                        continue;
                    }
                    directionalCount++;
                }
                else if (light.Type != LightType.Point && light.Type != LightType.Spot)
                {
                    warnings.Add($"Skipped '{light.Label}'. Unsupported light type {light.Type}.");
                    continue;
                }
                lights.Add(light);
            }
            return lights;
        }

        internal static Shadow.ShadowLightEntry CreateShadowEntry(Light light, GSExtractedLight extracted, SphericalHarmonicsL2 ambient,
            float unitsPerRelativeIntensity = 1f)
        {
            float luma = Shadow.ShadowLightEntry.Luminance(ambient[0, 0], ambient[1, 0], ambient[2, 0]);
            // Use a unit reference for an empty capture; zero opts into independent shadows.
            if (!(luma > 0f) || !float.IsFinite(luma)) luma = 1f;
            return new Shadow.ShadowLightEntry(light)
            {
                role = extracted.Role,
                bakeMode = extracted.BakeMode,
                shadowStrength = Mathf.Clamp01(extracted.ShadowStrength),
                // Calibrate once so dimming an HDRP light stays linear even across the physical unit thresholds.
                catcherAmbientLuminance = extracted.Role == Shadow.ShadowLightRole.ShadowCatcher ? luma * unitsPerRelativeIntensity : 0f
            };
        }

        static Light CreateLight(Transform parent, GSExtractedLight extracted, float intensityMultiplier, Bounds bounds, out float relativeIntensity)
        {
            var obj = new GameObject(string.IsNullOrWhiteSpace(extracted.Label) ? extracted.Type.ToString() : extracted.Label);
            obj.transform.SetParent(parent, false);
            Undo.RegisterCreatedObjectUndo(obj, UndoName);
            Undo.RecordObject(obj.transform, UndoName);
            Vector3 position = extracted.Type == LightType.Directional ? parent.position : extracted.Position;
            Quaternion rotation = Quaternion.identity;
            if (extracted.Type != LightType.Point)
            {
                var direction = extracted.Direction.normalized;
                if (direction == Vector3.zero) direction = Vector3.down;
                var up = Mathf.Abs(Vector3.Dot(direction, Vector3.up)) > 0.999f ? Vector3.forward : Vector3.up;
                rotation = Quaternion.LookRotation(direction, up);
            }
            obj.transform.SetPositionAndRotation(position, rotation);
            var light = Undo.AddComponent<Light>(obj);
            Undo.RegisterCompleteObjectUndo(light, UndoName);
            light.type = extracted.Type;
            light.lightmapBakeType = LightmapBakeType.Realtime;
            light.shadows = LightShadows.Soft;
            light.range = extracted.Range > 0f ? extracted.Range : Mathf.Max(0.01f, bounds.size.magnitude);
            light.spotAngle = extracted.SpotAngle > 0f ? Mathf.Clamp(extracted.SpotAngle, 1f, 179f) : 45f;
            float multiplier = float.IsFinite(intensityMultiplier) ? Mathf.Max(0f, intensityMultiplier) : 0f;
            relativeIntensity = Mathf.Max(0.01f, extracted.RelativeIntensity * multiplier);
            GSProbeHdrpAdapter.ApplyLightIntensity(light, extracted.Type, relativeIntensity, extracted.LinearColor);
            return light;
        }

        static void RemoveUnusedProbes(Transform root, GSCaptureBundle capture, GSExtractionSettings settings)
        {
            int count = settings.bakeReflectionProbes ? Mathf.Min(capture.Probes?.Length ?? 0, settings.samplePointCount) : 0;
            const string reflectionPrefix = RigPrefix + " Reflection ";
            for (int i = root.childCount - 1; i >= 0; i--)
            {
                var child = root.GetChild(i);
                if (child.TryGetComponent<ReflectionProbe>(out _) && child.name.StartsWith(reflectionPrefix, StringComparison.Ordinal) &&
                    int.TryParse(child.name.Substring(reflectionPrefix.Length), out int index) && index > count)
                    Undo.DestroyObjectImmediate(child.gameObject);
                else if (!settings.bakeLightProbeGroup && child.name == RigPrefix + " Light Probe Group" &&
                         child.TryGetComponent<LightProbeGroup>(out _))
                    Undo.DestroyObjectImmediate(child.gameObject);
                else if (!settings.applyAmbientLighting && child.name == GSProbeHdrpAdapter.AmbientSkyName)
                    Undo.DestroyObjectImmediate(child.gameObject);
            }
        }

        static GSCaptureBundle ResizeProbes(GSCaptureBundle capture, int resolution)
        {
            if (capture.Probes == null) return capture;
            resolution = Mathf.Clamp(resolution, 64, 512);
            var probes = new GSProbeCubemapData[capture.Probes.Length];
            for (int i = 0; i < probes.Length; i++)
            {
                var probe = probes[i] = capture.Probes[i];
                if (probe == null || probe.Resolution <= 0 || probe.Resolution == resolution || probe.Faces?.Length != 6 ||
                    !Array.TrueForAll(probe.Faces, face => face != null && face.LongLength == (long)probe.Resolution * probe.Resolution))
                    continue;

                var faces = new Color[6][];
                for (int face = 0; face < faces.Length; face++)
                    faces[face] = ResizeFace(probe.Faces[face], probe.Resolution, resolution);
                probes[i] = new GSProbeCubemapData
                {
                    WorldPosition = probe.WorldPosition, Resolution = resolution, Faces = faces,
                    MeanCoverage = probe.MeanCoverage, UpwardCoverage = probe.UpwardCoverage
                };
            }
            return new GSCaptureBundle { Probes = probes, PlayableBounds = capture.PlayableBounds };
        }

        static Color[] ResizeFace(Color[] pixels, int sourceSize, int size)
        {
            var result = new Color[size * size];
            float scale = (float)sourceSize / size;
            for (int y = 0; y < size; y++)
            {
                float v = Mathf.Clamp((y + 0.5f) * scale - 0.5f, 0f, sourceSize - 1);
                int y0 = (int)v, y1 = Mathf.Min(y0 + 1, sourceSize - 1);
                for (int x = 0; x < size; x++)
                {
                    float u = Mathf.Clamp((x + 0.5f) * scale - 0.5f, 0f, sourceSize - 1);
                    int x0 = (int)u, x1 = Mathf.Min(x0 + 1, sourceSize - 1);
                    var lower = Color.LerpUnclamped(pixels[y0 * sourceSize + x0], pixels[y0 * sourceSize + x1], u - x0);
                    var upper = Color.LerpUnclamped(pixels[y1 * sourceSize + x0], pixels[y1 * sourceSize + x1], u - x0);
                    result[y * size + x] = Color.LerpUnclamped(lower, upper, v - y0);
                }
            }
            return result;
        }
    }
}
