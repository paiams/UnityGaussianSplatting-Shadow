// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GaussianSplatting.Editor
{
    public sealed class GSProbeBakeResult
    {
        public List<string> CreatedAssetPaths = new();
        public List<Cubemap> ReflectionCubemaps = new();
        public Cubemap AmbientSkyCubemap;
        public List<GameObject> ReflectionProbeObjects = new();
        public GameObject LightProbeGroupObject;
        public GameObject AmbientSkyVolumeObject;
        public List<string> Warnings = new();
    }

    public static class GSProbeBake
    {
        // Unity serializes the ambient mode for Undo, but the live SH coefficients are transient.
        static readonly Dictionary<int, (Scene scene, SphericalHarmonicsL2 before, SphericalHarmonicsL2 after)> AmbientUndo = new();

        static GSProbeBake()
        {
            Undo.undoRedoEvent += RestoreAmbientProbe;
            UnityEditor.SceneManagement.EditorSceneManager.sceneClosed += scene =>
            {
                foreach (int group in new List<int>(AmbientUndo.Keys))
                    if (AmbientUndo[group].scene == scene) AmbientUndo.Remove(group);
            };
        }

        static void RestoreAmbientProbe(in UndoRedoInfo undo)
        {
            if (AmbientUndo.TryGetValue(undo.undoGroup, out var change) && change.scene == SceneManager.GetActiveScene())
                RenderSettings.ambientProbe = undo.isRedo ? change.after : change.before;
        }

        public static bool EnsureAssetFolder(string assetFolder, out string normalizedFolder, out string error)
        {
            normalizedFolder = assetFolder?.Trim().Replace('\\', '/').TrimEnd('/');
            error = null;
            var parts = normalizedFolder?.Split('/');
            if (parts == null || parts[0] != "Assets" || Array.Exists(parts, InvalidName))
            {
                error = "Choose a folder under Assets without empty names or traversal segments.";
                return false;
            }
            string folder = "Assets";
            for (int i = 1; i < parts.Length; i++)
            {
                string child = folder + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(child) && (File.Exists(child) ||
                    string.IsNullOrEmpty(AssetDatabase.CreateFolder(folder, parts[i])) || !AssetDatabase.IsValidFolder(child)))
                {
                    error = $"Could not create {child}.";
                    return false;
                }
                folder = child;
            }
            return true;
        }

        static bool InvalidName(string part) => string.IsNullOrWhiteSpace(part) || part.EndsWith(".") ||
            part.EndsWith(" ") || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Contains(':');

        static bool Valid(GSProbeCubemapData probe) => probe != null && probe.Resolution > 0 &&
            probe.Faces?.Length == 6 && Array.TrueForAll(probe.Faces, f => f != null && f.LongLength == (long)probe.Resolution * probe.Resolution);

        static Color Sample(GSProbeCubemapData probe, Vector3 dir)
        {
            float ax = Mathf.Abs(dir.x), ay = Mathf.Abs(dir.y), az = Mathf.Abs(dir.z);
            CubemapFace face;
            if (ax >= ay && ax >= az) face = dir.x >= 0 ? CubemapFace.PositiveX : CubemapFace.NegativeX;
            else if (ay >= az) face = dir.y >= 0 ? CubemapFace.PositiveY : CubemapFace.NegativeY;
            else face = dir.z >= 0 ? CubemapFace.PositiveZ : CubemapFace.NegativeZ;
            var (forward, right, up) = GSProbeCubemapData.GetFaceBasis(face);
            int size = probe.Resolution;
            float depth = Vector3.Dot(dir, forward);
            float x = Mathf.Clamp((Vector3.Dot(dir, right) / depth + 1) * size * 0.5f - 0.5f, 0, size - 1);
            float y = Mathf.Clamp((Vector3.Dot(dir, up) / depth + 1) * size * 0.5f - 0.5f, 0, size - 1);
            int x0 = (int)x, y0 = (int)y, x1 = Mathf.Min(x0 + 1, size - 1), y1 = Mathf.Min(y0 + 1, size - 1);
            var pixels = probe.Faces[(int)face];
            return Color.Lerp(Color.Lerp(pixels[y0 * size + x0], pixels[y0 * size + x1], x - x0),
                Color.Lerp(pixels[y1 * size + x0], pixels[y1 * size + x1], x - x0), y - y0);
        }

        public static Cubemap SaveCubemapAsset(GSProbeCubemapData probe, string assetPath, bool specularConvolve, out string error)
        {
            error = null;
            if (!Valid(probe)) { error = "Expected six complete cubemap faces."; return null; }
            string staged = null;
            Texture2D panorama = null;
            try
            {
                assetPath = assetPath?.Replace('\\', '/');
                if (string.IsNullOrEmpty(assetPath) || InvalidName(Path.GetFileName(assetPath)) ||
                    !assetPath.EndsWith(".exr", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Choose an EXR asset path under Assets.");
                if (!EnsureAssetFolder(Path.GetDirectoryName(assetPath), out var folder, out error)) return null;
                assetPath = folder + "/" + Path.GetFileName(assetPath);
                int width = 4 * probe.Resolution, height = width / 2;
                panorama = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true);
                var pixels = panorama.GetRawTextureData<Color>();
                for (int x = 0; x < width; x++)
                {
                    float lon = (0.5f - (x + 0.5f) / width) * 2f * Mathf.PI;
                    float dx = -Mathf.Sin(lon), dz = Mathf.Cos(lon);
                    for (int y = 0; y < height; y++)
                    {
                        float lat = ((y + 0.5f) / height - 0.5f) * Mathf.PI;
                        float radius = Mathf.Cos(lat);
                        pixels[y * width + x] = Sample(probe, new Vector3(dx * radius, Mathf.Sin(lat), dz * radius));
                    }
                }
                staged = assetPath + "." + Guid.NewGuid().ToString("N") + "~";
                File.WriteAllBytes(staged, panorama.EncodeToEXR(Texture2D.EXRFlags.OutputAsFloat | Texture2D.EXRFlags.CompressZIP));
                if (File.Exists(assetPath)) File.Replace(staged, assetPath, null);
                else File.Move(staged, assetPath);
                AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                var importer = (TextureImporter)AssetImporter.GetAtPath(assetPath);
                var options = new TextureImporterSettings();
                importer.ReadTextureSettings(options);
                options.textureShape = TextureImporterShape.TextureCube;
                options.generateCubemap = TextureImporterGenerateCubemap.Cylindrical;
                options.cubemapConvolution = specularConvolve ? TextureImporterCubemapConvolution.Specular : TextureImporterCubemapConvolution.None;
                options.sRGBTexture = false;
                options.mipmapEnabled = true;
                options.alphaSource = TextureImporterAlphaSource.None;
                importer.SetTextureSettings(options);
                importer.maxTextureSize = Mathf.NextPowerOfTwo(probe.Resolution);
                importer.textureCompression = TextureImporterCompression.Uncompressed;
                importer.SaveAndReimport();
                var cube = AssetDatabase.LoadAssetAtPath<Cubemap>(assetPath);
                if (!cube) error = $"Unity could not import {assetPath} as a cubemap.";
                return cube;
            }
            catch (Exception ex) { error = ex.Message; return null; }
            finally
            {
                if (panorama) Object.DestroyImmediate(panorama);
                if (staged != null && File.Exists(staged)) File.Delete(staged);
            }
        }

        public static Cubemap BuildAndSaveAmbientCubemap(GSProbeCubemapData[] probes, IReadOnlyList<GSExtractedLight> acceptedLights,
            string assetPath, out string error)
        {
            if (probes == null || probes.Length == 0 || !Array.TrueForAll(probes, Valid))
            { error = "Ambient lighting needs complete capture probes."; return null; }
            var bounds = new Bounds(probes[0].WorldPosition, Vector3.zero);
            foreach (var p in probes) bounds.Encapsulate(p.WorldPosition);
            var source = probes[0];
            foreach (var p in probes)
                if ((p.WorldPosition - bounds.center).sqrMagnitude < (source.WorldPosition - bounds.center).sqrMagnitude) source = p;
            int size = source.Resolution;
            var ambient = new GSProbeCubemapData { Resolution = size, Faces = new Color[6][] };
            for (int face = 0; face < 6; face++)
            {
                var colors = ambient.Faces[face] = (Color[])source.Faces[face].Clone();
                if (acceptedLights == null) continue;
                foreach (var light in acceptedLights)
                {
                    if (light == null) continue;
                    var axis = (light.Type == LightType.Directional ? -light.Direction : light.Position - source.WorldPosition).normalized;
                    for (int i = 0; i < colors.Length; i++)
                    {
                        var dir = GSProbeCubemapData.GetFaceDirection((CubemapFace)face, i % size, i / size, size);
                        float weight = Mathf.InverseLerp(0.94f, 0.997f, Vector3.Dot(dir, axis));
                        colors[i] *= 1f - Mathf.SmoothStep(0, 1, weight);
                    }
                }
            }
            return SaveCubemapAsset(ambient, assetPath, false, out error);
        }

        internal static GameObject Child(Transform root, string name)
        {
            var existing = root.Find(name);
            if (existing) return existing.gameObject;
            var obj = new GameObject(name);
            obj.transform.SetParent(root, false);
            Undo.RegisterCreatedObjectUndo(obj, "Create lighting probe object");
            return obj;
        }

        internal static T GetOrAdd<T>(GameObject obj) where T : Component =>
            obj.TryGetComponent<T>(out var component) ? component : Undo.AddComponent<T>(obj);

        public static GSProbeBakeResult BakeAndApplyProbes(Transform rigRoot, GSCaptureBundle capture,
            GSInferenceResult inference, GSExtractionSettings settings, string rigNamePrefix)
        {
            var result = new GSProbeBakeResult();
            var bounds = capture.PlayableBounds;
            bool hdrp = GSProbeHdrpAdapter.IsHdrpActive();
            string folder = null;
            if ((settings.bakeReflectionProbes || settings.applyAmbientLighting) &&
                !EnsureAssetFolder(settings.outputAssetFolder, out folder, out var folderError))
            { result.Warnings.Add(folderError); return result; }
            if (string.IsNullOrEmpty(rigNamePrefix)) rigNamePrefix = "GS";
            foreach (var c in Path.GetInvalidFileNameChars()) rigNamePrefix = rigNamePrefix.Replace(c, '_');
            rigNamePrefix = rigNamePrefix.Replace('/', '_').Replace('\\', '_');

            if (settings.bakeReflectionProbes)
            {
                int count = Mathf.Min(capture.Probes?.Length ?? 0, settings.samplePointCount);
                for (int i = 0; i < count; i++)
                {
                    var data = capture.Probes[i];
                    string name = $"{rigNamePrefix} Reflection {i + 1}";
                    var path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{name}.exr");
                    var cube = SaveCubemapAsset(data, path, !hdrp, out var error);
                    if (!cube) { result.Warnings.Add(error); continue; }
                    result.ReflectionCubemaps.Add(cube);
                    result.CreatedAssetPaths.Add(path);
                    var obj = Child(rigRoot, name);
                    var probe = GetOrAdd<ReflectionProbe>(obj);
                    Undo.RecordObject(obj.transform, "Position reflection probe");
                    Undo.RecordObject(probe, "Apply reflection cubemap");
                    obj.transform.SetPositionAndRotation(data.WorldPosition, Quaternion.identity);
                    probe.center = bounds.center - data.WorldPosition;
                    probe.size = bounds.size;
                    probe.blendDistance = Mathf.Min(bounds.extents.x, bounds.extents.y, bounds.extents.z) * 0.2f;
                    probe.mode = ReflectionProbeMode.Custom;
                    probe.customBakedTexture = cube;
                    if (hdrp) GSProbeHdrpAdapter.ConfigureReflectionProbe(probe, cube, bounds, result.Warnings);
                    result.ReflectionProbeObjects.Add(obj);
                }
            }

            if (settings.applyAmbientLighting && hdrp)
            {
                string path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{rigNamePrefix} Ambient.exr");
                var sky = BuildAndSaveAmbientCubemap(capture.Probes, inference.Lights.FindAll(l => l.Accepted), path, out var error);
                if (sky)
                {
                    result.CreatedAssetPaths.Add(path);
                    result.AmbientSkyCubemap = sky;
                    result.AmbientSkyVolumeObject = GSProbeHdrpAdapter.CreateOrUpdateHdrpAmbientSkyVolume(rigRoot, sky, 1f, result.Warnings);
#if GS_ENABLE_HDRP
                    result.CreatedAssetPaths.Add(AssetDatabase.GetAssetPath(result.AmbientSkyVolumeObject.GetComponent<Volume>().sharedProfile));
#endif
                }
                else result.Warnings.Add(error);
            }
            else if (settings.applyAmbientLighting)
            {
                if (rigRoot.gameObject.scene != SceneManager.GetActiveScene())
                    result.Warnings.Add("Activate the rig's scene before applying its ambient lighting.");
                else
                {
                    if (RenderSettings.skybox || Lightmapping.lightingDataAsset)
                        result.Warnings.Add("The scene has a skybox or baked lighting. Undo restores its previous ambient settings.");
                    var previousAmbient = RenderSettings.ambientProbe;
                    var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
#if UNITY_6000_0_OR_NEWER
                    // RenderSettings holds the live SH. Scene reloads restore it from the lighting data asset.
                    var prior = Lightmapping.lightingDataAsset;
                    string path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{rigNamePrefix} Ambient Lighting.asset");
                    LightingDataAsset lighting;
                    if (prior && File.Exists(AssetDatabase.GetAssetPath(prior)))
                    {
                        if (!AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(prior), path))
                        {
                            result.Warnings.Add("Could not copy the scene lighting data for the ambient bake.");
                            return result;
                        }
                        lighting = AssetDatabase.LoadAssetAtPath<LightingDataAsset>(path);
                    }
                    else
                    {
                        lighting = new LightingDataAsset(rigRoot.gameObject.scene);
                        AssetDatabase.CreateAsset(lighting, path);
                    }
                    lighting.SetAmbientProbe(inference.AmbientSH);
                    EditorUtility.SetDirty(lighting);
                    AssetDatabase.SaveAssetIfDirty(lighting);
                    result.CreatedAssetPaths.Add(path);
                    var lightmaps = (Object)typeof(LightmapEditorSettings).GetMethod("GetLightmapSettings", flags).Invoke(null, null);
                    Undo.RecordObject(lightmaps, "Apply ambient lighting data");
                    Lightmapping.lightingDataAsset = lighting;
#else
                    result.Warnings.Add("This Unity version applies ambient SH for the current session. Saving custom SH into lighting data requires Unity 6.");
#endif
                    var getSettings = typeof(RenderSettings).GetMethod("GetRenderSettings", flags);
                    var sceneSettings = (Object)getSettings.Invoke(null, null);
                    Undo.RecordObject(sceneSettings, "Apply extracted ambient light");
                    int undoGroup = Undo.GetCurrentGroup();
                    if (AmbientUndo.TryGetValue(undoGroup, out var earlier) && earlier.scene == rigRoot.gameObject.scene)
                        previousAmbient = earlier.before;
                    AmbientUndo[undoGroup] = (rigRoot.gameObject.scene, previousAmbient, inference.AmbientSH);
                    RenderSettings.ambientMode = AmbientMode.Custom;
                    RenderSettings.ambientProbe = inference.AmbientSH;
                }
            }

            if (settings.bakeLightProbeGroup)
            {
                var obj = Child(rigRoot, rigNamePrefix + " Light Probe Group");
                var group = GetOrAdd<LightProbeGroup>(obj);
                Undo.RecordObject(group, "Set light probe positions");
                var positions = new Vector3[8];
                for (int i = 0; i < positions.Length; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1);
                    positions[i] = obj.transform.InverseTransformPoint(bounds.center + Vector3.Scale(corner, bounds.extents) * 0.9f);
                }
                group.probePositions = positions;
                result.LightProbeGroupObject = obj;
            }
            return result;
        }

        public static bool StartNativeLightProbeBake() => !Lightmapping.isRunning && Lightmapping.BakeAsync();
    }
}
