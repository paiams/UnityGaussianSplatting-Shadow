// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.SceneManagement;

namespace GaussianSplatting.Editor
{
    static class GaussianSplatStreamingDemo
    {
        [MenuItem("Tools/Gaussian Splats/Create Streaming Demo", true)]
        static bool CanCreate() => !EditorApplication.isPlayingOrWillChangePlaymode;

        [MenuItem("Tools/Gaussian Splats/Create Streaming Demo")]
        static void Create()
        {
            // Unity only allows one untitled scene. Reuse a blank one, but never
            // save, close or populate an existing scene containing the user's work.
            Scene scene = default;
            for (int i = 0; i < SceneManager.sceneCount; ++i)
            {
                var open = SceneManager.GetSceneAt(i);
                if (!open.isLoaded || !string.IsNullOrEmpty(open.path)) continue;
                if (open.isDirty || open.rootCount != 0)
                {
                    Debug.LogWarning("Save the untitled scene first, then choose Create Streaming Demo again. No changes made.");
                    return;
                }
                scene = open;
            }
            if (!scene.IsValid()) scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            if (!scene.IsValid() || (SceneManager.GetActiveScene() != scene && !SceneManager.SetActiveScene(scene)))
                throw new InvalidOperationException("Could not activate the streaming demo scene.");
            string folder = $"GaussianSplatDemo-{Guid.NewGuid():N}";
            string manifest = GaussianSplatStreamingFixtures.Write(Path.Combine(Application.streamingAssetsPath, folder), folder);
            AssetDatabase.Refresh();
            var volume = CreateVolume(manifest);
            volume.m_LogStreaming = true;
            EditorSceneManager.MarkSceneDirty(scene);
            Selection.activeGameObject = volume.gameObject;
            Debug.Log($"Streaming demo: Assets/StreamingAssets/{manifest}. Press Play for the globe and knot. " +
                $"Try a budget of {2 * GaussianSplatStreamingFixtures.LowCount} or move the camera back along -Z. " +
                "Use the usual Gaussian splat renderer feature (URP) or custom pass (HDRP).", volume);
        }

        internal static GaussianSplatStreamingVolume CreateVolume(string manifest)
        {
            var camera = new GameObject("Streaming Camera").AddComponent<Camera>();
            camera.transform.position = new Vector3(0, 0, -5);
            camera.fieldOfView = 50;
            camera.depth = 100;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.015f, 0.025f, 0.06f);

            // OnEnable reads the manifest immediately in Play Mode.
            var root = new GameObject("Streaming Demo");
            root.SetActive(false);
            var volume = root.AddComponent<GaussianSplatStreamingVolume>();
            volume.m_Camera = camera;
            volume.m_ManifestPath = manifest;
            volume.m_SplatBudget = 2 * GaussianSplatStreamingFixtures.HighCount;
            volume.m_LoadDistance = 9;
            volume.m_UnloadDistanceMargin = 2;
            volume.m_ShadowAware = false;
            root.SetActive(true);
            return volume;
        }
    }

    static class GaussianSplatStreamingFixtures
    {
        internal const int HighCount = 512, LowCount = 128;

        // Both source paths and manifest paths resolve against StreamingAssets, not the JSON's folder.
        // The batch runner instead passes its absolute, private temporary directory for both arguments.
        internal static string Write(string directory, string sourceRoot)
        {
            Directory.CreateDirectory(directory);
            WriteGlobe(Path.Combine(directory, "Globe_lod0.gltf"), HighCount, 0.075f);
            WriteGlobe(Path.Combine(directory, "Globe_lod1.gltf"), LowCount, 0.14f);
            WriteKnot(Path.Combine(directory, "Knot_lod0.sog"), HighCount, 0.065f);
            WriteKnot(Path.Combine(directory, "Knot_lod1.sog"), LowCount, 0.1f);
            sourceRoot = GaussianSplatPaths.ToForwardSlashes(sourceRoot);
            string manifest = @"{
                ""version"":1, ""chunks"":[
                    {""name"":""Globe"", ""boundsMin"":[-2.3,-1,-1], ""boundsMax"":[-0.1,1,1], ""lods"":[
                        {""source"":""ROOT/Globe_lod0.gltf"", ""splatCount"":HIGH, ""maxDistance"":6},
                        {""source"":""ROOT/Globe_lod1.gltf"", ""splatCount"":LOW}]},
                    {""name"":""Knot"", ""boundsMin"":[0.1,-1,-1], ""boundsMax"":[2.3,1,1], ""lods"":[
                        {""source"":""ROOT/Knot_lod0.sog"", ""splatCount"":HIGH, ""maxDistance"":6},
                        {""source"":""ROOT/Knot_lod1.sog"", ""splatCount"":LOW}]}]
            }".Replace("HIGH", HighCount.ToString()).Replace("LOW", LowCount.ToString())
               .Replace("ROOT", sourceRoot.Replace("\"", "\\\""));
            File.WriteAllText(Path.Combine(directory, "manifest.json"), manifest);
            return sourceRoot + "/manifest.json";
        }

        static float Dc(int channel) => (channel / 255f - 0.5f) / 0.2820948f;
        static string Number(float value) => value.ToString("R", CultureInfo.InvariantCulture);

        static void WriteGlobe(string path, int count, float scale)
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            var min = Vector3.positiveInfinity;
            var max = Vector3.negativeInfinity;
            for (int i = 0; i < count; ++i)
            {
                // Fibonacci sphere with a blue-to-mint gradient. Positions are volume-local.
                double y = 2 * (i + 0.5) / count - 1;
                double radius = 0.86 * Math.Sqrt(1 - y * y);
                double angle = i * Math.PI * (3 - Math.Sqrt(5));
                var p = new Vector3((float)(-1.2 + radius * Math.Cos(angle)), (float)(0.86 * y), (float)(radius * Math.Sin(angle)));
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
                writer.Write(p.x); writer.Write(p.y); writer.Write(p.z);
                writer.Write(0f); writer.Write(0f); writer.Write(0f); writer.Write(1f);
                writer.Write(scale); writer.Write(scale); writer.Write(scale);
                writer.Write(0.9f);
                writer.Write(Dc(35)); writer.Write(Dc((int)(157 + 96 * y))); writer.Write(Dc((int)(205 - 48 * y)));
            }
            string Vector(Vector3 v) => $"{Number(v.x)},{Number(v.y)},{Number(v.z)}";
            string json = @"{
                ""asset"":{""version"":""2.0""}, ""extensionsUsed"":[""KHR_gaussian_splatting""],
                ""scene"":0, ""scenes"":[{""nodes"":[0]}], ""nodes"":[{""mesh"":0}],
                ""meshes"":[{""primitives"":[{""mode"":0,
                    ""extensions"":{""KHR_gaussian_splatting"":{""kernel"":""ellipse"",""colorSpace"":""srgb_rec709_display""}},
                    ""attributes"":{""POSITION"":0,""KHR_gaussian_splatting:ROTATION"":1,
                        ""KHR_gaussian_splatting:SCALE"":2,""KHR_gaussian_splatting:OPACITY"":3,
                        ""KHR_gaussian_splatting:SH_DEGREE_0_COEF_0"":4}}]}],
                ""buffers"":[{""byteLength"":SIZE,""uri"":""data:application/octet-stream;base64,DATA""}],
                ""bufferViews"":[{""buffer"":0,""byteLength"":SIZE,""byteStride"":56}],
                ""accessors"":[
                    {""bufferView"":0,""byteOffset"":0,""componentType"":5126,""count"":COUNT,""type"":""VEC3"",""min"":[MIN],""max"":[MAX]},
                    {""bufferView"":0,""byteOffset"":12,""componentType"":5126,""count"":COUNT,""type"":""VEC4""},
                    {""bufferView"":0,""byteOffset"":28,""componentType"":5126,""count"":COUNT,""type"":""VEC3""},
                    {""bufferView"":0,""byteOffset"":40,""componentType"":5126,""count"":COUNT,""type"":""SCALAR""},
                    {""bufferView"":0,""byteOffset"":44,""componentType"":5126,""count"":COUNT,""type"":""VEC3""}]
            }".Replace("MIN", Vector(min)).Replace("MAX", Vector(max)).Replace("SIZE", bytes.Length.ToString())
               .Replace("COUNT", count.ToString()).Replace("DATA", Convert.ToBase64String(bytes.ToArray()));
            File.WriteAllText(path, json);
        }

        static void WriteKnot(string path, int count, float scale)
        {
            // SOG v2: signed logarithmic means in [-1.25, 1.25], split into two PNGs.
            var lo = new byte[4 * count];
            var hi = new byte[4 * count];
            var scales = new byte[4 * count];
            var quats = new byte[4 * count];
            var colors = new byte[4 * count];
            void Mean(int offset, double value)
            {
                double log = Math.Sign(value) * Math.Log(1 + Math.Abs(value));
                int packed = (int)Math.Round((log + 1.25) / 2.5 * 65535);
                lo[offset] = (byte)(packed & 255);
                hi[offset] = (byte)(packed >> 8);
            }
            for (int i = 0; i < count; ++i)
            {
                int offset = i * 4;
                double t = 2 * Math.PI * i / count;
                double radius = 0.62 + 0.24 * Math.Cos(3 * t);
                double wave = Math.Sin(3 * t);
                Mean(offset, 1.2 + radius * Math.Cos(2 * t));
                Mean(offset + 1, radius * Math.Sin(2 * t));
                Mean(offset + 2, 0.33 * wave);
                lo[offset + 3] = hi[offset + 3] = scales[offset + 3] = 255;
                quats[offset] = quats[offset + 1] = quats[offset + 2] = 128;
                quats[offset + 3] = 252; // Omit W for identity rotation.
                colors[offset] = 255;
                colors[offset + 1] = (byte)(126 + 90 * wave);
                colors[offset + 2] = (byte)(120 - 92 * wave);
                colors[offset + 3] = 230;
            }
            string json = @"{
                ""version"":2,""count"":COUNT,
                ""means"":{""mins"":[-1.25,-1.25,-1.25],""maxs"":[1.25,1.25,1.25],""files"":[""lo.png"",""hi.png""]},
                ""scales"":{""codebook"":[SCALES],""files"":[""scales.png""]},
                ""quats"":{""files"":[""quats.png""]},
                ""sh0"":{""codebook"":[COLORS],""files"":[""sh0.png""]}
            }".Replace("COUNT", count.ToString())
               .Replace("SCALES", string.Join(",", Enumerable.Repeat(Number((float)Math.Log(scale)), 256)))
               .Replace("COLORS", string.Join(",", Enumerable.Range(0, 256).Select(i => Number(Dc(i)))));

            using var file = File.Create(path);
            using var zip = new ZipArchive(file, ZipArchiveMode.Create);
            void Add(string name, byte[] data)
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write(data, 0, data.Length);
            }
            // One row keeps all five attributes aligned independent of texture row order.
            byte[] Png(byte[] rgba) => ImageConversion.EncodeArrayToPNG(rgba, GraphicsFormat.R8G8B8A8_UNorm, (uint)count, 1);
            Add("meta.json", Encoding.UTF8.GetBytes(json));
            Add("lo.png", Png(lo));
            Add("hi.png", Png(hi));
            Add("scales.png", Png(scales));
            Add("quats.png", Png(quats));
            Add("sh0.png", Png(colors));
        }
    }
}
