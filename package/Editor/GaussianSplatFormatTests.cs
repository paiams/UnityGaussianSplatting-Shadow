// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using GaussianSplatting.Runtime;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    public static class GaussianSplatFormatTests
    {
        [MenuItem("Tools/Gaussian Splats/Debug/Validate Format Readers")]
        static void RunInteractive() => Run(false);

        public static void RunBatch() => Run(true);

        static void Run(bool batch)
        {
            bool passed = true;
            void Test(string name, Action check)
            {
                try
                {
                    check();
                    Debug.Log($"[FormatTests] {name}: PASS");
                }
                catch (Exception e)
                {
                    passed = false;
                    Debug.LogError($"[FormatTests] {name}: FAIL - {e}");
                }
            }

            Test("SPZ v4 extensions", TestSpz);
            Test("glTF embedded POINTS", TestGltf);
            Test("SOG v2 PNG bundle", TestSog);
            // A present but incompatible decoder must fail, not masquerade as a missing package.
            bool requireWebP = Array.Exists(Environment.GetCommandLineArgs(),
                arg => string.Equals(arg, "-requireWebP", StringComparison.OrdinalIgnoreCase));
            if (requireWebP || Array.Exists(AppDomain.CurrentDomain.GetAssemblies(),
                    a => a.GetName().Name == "unity.webp" || a.GetType("WebP.Texture2DExt", false) != null))
                Test("SOG v2 lossless WebP bundle", TestSogWebP);
            else
                Test("SOG WebP missing dependency", TestSogMissingWebP);
            if (passed) Debug.Log("[FormatTests] PASS");
            else Debug.LogError("[FormatTests] FAIL");
            if (batch) EditorApplication.Exit(passed ? 0 : 1);
        }

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        static void ExpectInvalid(string name, Action read)
        {
            try { read(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException($"Expected InvalidDataException for {name}");
        }

        static SPZFileReader.Header ReadSpz(byte flags, params uint[] records)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(0x5053474eu);
            writer.Write(4u);
            writer.Write(1u);
            writer.Write(new byte[] { 0, 12, flags, 5 });
            writer.Write(32 + records.Length * sizeof(uint));
            writer.Write(new byte[12]);
            foreach (uint word in records) writer.Write(word);
            writer.Write(new byte[5 * 16]); // Header validation only; no compressed streams.
            stream.Position = 0;
            return SPZFileReader.ReadHeader(stream);
        }

        static void TestSpz()
        {
            const uint orbit = 0xADBE0002, coordinates = 0xADBE0003, unknown = 0xF00D0001;
            // Antialiasing and unknown extension warnings are expected.
            var header = ReadSpz(0x3, orbit, 4, 42, unknown, 4, 99);
            Require(header.version == 4 && header.count == 1 && header.degree == 0 && header.fractionalBits == 12 &&
                    header.streamCount == 5 && header.tocOffset == 56, "Unexpected v4 header or extension offset");
            Require(ReadSpz(0x2, coordinates, 4, 4).tocOffset == 44, "Expected RUB coordinate record");
            ExpectInvalid("non-RUB coordinates", () => ReadSpz(0x2, coordinates, 4, 1));
            ExpectInvalid("payload crossing TOC", () => ReadSpz(0x2, orbit, 8, 42));
            ExpectInvalid("unknown flag", () => ReadSpz(0x4));
        }

        static void CheckPair(GaussianSplatData data, Vector3 lower, Vector3 upper)
        {
            Require(data.count == 2 && data.shDegree == 0, $"Unexpected count/degree: {data.count}/{data.shDegree}");
            Require(data.bounds.min == lower && data.bounds.max == upper, $"Unexpected bounds: {data.bounds}");
            Require(Mathf.Approximately(math.asfloat(data.positions[0]), lower.x) &&
                    Mathf.Approximately(math.asfloat(data.positions[3]), upper.x), "Wrong X positions or row order");
            Require(data.geometry[1] != 0 && data.colors[0] != 0, "Missing packed scale or color");
        }

        static void TestGltf()
        {
            // Interleaved float32 rows: position, XYZW, scale, opacity, DC.
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            foreach (float value in new float[]
            {
                -1, -2, -3, 0, 0, 0, 1, 1, 1, 1, 0.5f, 1, 0, 0,
                 1,  2,  3, 0, 0, 0, 1, 2, 2, 2, 0.75f, 0, 1, 0
            }) writer.Write(value);
            string json = @"{
                ""asset"":{""version"":""2.0""}, ""extensionsUsed"":[""KHR_gaussian_splatting""],
                ""scene"":0, ""scenes"":[{""nodes"":[0]}], ""nodes"":[{""mesh"":0}],
                ""meshes"":[{""primitives"":[{""mode"":0,
                    ""extensions"":{""KHR_gaussian_splatting"":{""kernel"":""ellipse"",""colorSpace"":""lin_rec709_display""}},
                    ""attributes"":{""POSITION"":0,""KHR_gaussian_splatting:ROTATION"":1,
                        ""KHR_gaussian_splatting:SCALE"":2,""KHR_gaussian_splatting:OPACITY"":3,
                        ""KHR_gaussian_splatting:SH_DEGREE_0_COEF_0"":4}}]}],
                ""buffers"":[{""byteLength"":112,""uri"":""data:application/octet-stream;base64,DATA""}],
                ""bufferViews"":[{""buffer"":0,""byteLength"":112,""byteStride"":56}],
                ""accessors"":[
                    {""bufferView"":0,""byteOffset"":0,""componentType"":5126,""count"":2,""type"":""VEC3"",""min"":[-1,-2,-3],""max"":[1,2,3]},
                    {""bufferView"":0,""byteOffset"":12,""componentType"":5126,""count"":2,""type"":""VEC4""},
                    {""bufferView"":0,""byteOffset"":28,""componentType"":5126,""count"":2,""type"":""VEC3""},
                    {""bufferView"":0,""byteOffset"":40,""componentType"":5126,""count"":2,""type"":""SCALAR""},
                    {""bufferView"":0,""byteOffset"":44,""componentType"":5126,""count"":2,""type"":""VEC3""}]
            }".Replace("DATA", Convert.ToBase64String(buffer.ToArray()));
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            using var data = GaussianSplatGltfReader.Read(stream);
            CheckPair(data, new Vector3(-1, -2, -3), new Vector3(1, 2, 3));
            string compressed = json.Replace("\"extensionsUsed\":[", "\"extensionsUsed\":[\"EXT_meshopt_compression\",");
            using var invalid = new MemoryStream(Encoding.UTF8.GetBytes(compressed));
            ExpectInvalid("meshopt compression", () => GaussianSplatGltfReader.Read(invalid).Dispose());
        }

        static void AddEntry(ZipArchive zip, string name, byte[] bytes)
        {
            using var output = zip.CreateEntry(name).Open();
            output.Write(bytes, 0, bytes.Length);
        }

        static byte[] Png(Color32 top, Color32 bottom)
        {
            var texture = new Texture2D(1, 2, TextureFormat.RGBA32, false, true);
            try
            {
                texture.SetPixels32(new[] { bottom, top }); // Texture2D rows start at the bottom.
                texture.Apply();
                return ImageConversion.EncodeToPNG(texture);
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        static GaussianSplatData ReadSogBundle(string extension, byte[] lo, byte[] hi, byte[] scales, byte[] quats, byte[] sh0)
        {
            // Zero codebooks give unit scales and neutral DC for every index.
            string meta = @"{
                ""version"":2,""count"":2,
                ""means"":{""mins"":[-1,-1,-1],""maxs"":[1,1,1],""files"":[""lo.EXT"",""hi.EXT""]},
                ""scales"":{""codebook"":[TABLE],""files"":[""scales.EXT""]},
                ""quats"":{""files"":[""quats.EXT""]},
                ""sh0"":{""codebook"":[TABLE],""files"":[""sh0.EXT""]}
            }".Replace("EXT", extension).Replace("TABLE", string.Join(",", new int[256]));
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            {
                AddEntry(zip, "meta.json", Encoding.UTF8.GetBytes(meta));
                AddEntry(zip, $"lo.{extension}", lo);
                AddEntry(zip, $"hi.{extension}", hi);
                AddEntry(zip, $"scales.{extension}", scales);
                AddEntry(zip, $"quats.{extension}", quats);
                AddEntry(zip, $"sh0.{extension}", sh0);
            }
            stream.Position = 0;
            return GaussianSplatSogReader.ReadBundle(stream);
        }

        static void TestSog()
        {
            var zero = new Color32(0, 0, 0, 255);
            var max = new Color32(255, 255, 255, 255);
            var identity = new Color32(128, 128, 128, 252);
            byte[] means = Png(zero, max), zeros = Png(zero, zero);
            using var data = ReadSogBundle("png", means, means, zeros, Png(identity, identity), zeros);
            Vector3 extent = Vector3.one * (Mathf.Exp(1f) - 1f);
            CheckPair(data, -extent, extent);

            using var invalid = new MemoryStream();
            using (var zip = new ZipArchive(invalid, ZipArchiveMode.Create, true))
                AddEntry(zip, "meta.json", Encoding.UTF8.GetBytes("{\"version\":2}"));
            invalid.Position = 0;
            ExpectInvalid("missing SOG sections", () => GaussianSplatSogReader.ReadBundle(invalid).Dispose());
        }

        static GaussianSplatData ReadWebPSog(bool truncate = false)
        {
            // 1x2 lossless VP8L, encoded with Pillow/libwebp. Top-to-bottom RGBA in docs/sog-webp.md.
            byte[] lo = Convert.FromBase64String("UklGRiAAAABXRUJQVlA4TBMAAAAvAEAAAA8w//O///MfPJiAiP6HAA==");
            byte[] hi = Convert.FromBase64String("UklGRiAAAABXRUJQVlA4TBMAAAAvAEAAAA8w//s///MfWpiAiP5HAA==");
            byte[] quats = Convert.FromBase64String("UklGRiAAAABXRUJQVlA4TBMAAAAvAEAAEA8wgAM4gMsfD5iAiP6HAA==");
            byte[] sh0 = Convert.FromBase64String("UklGRh4AAABXRUJQVlA4TBEAAAAvAEAAEA8QEQcCDDEBEf0PAQA=");
            if (truncate) Array.Resize(ref lo, 12); // RIFF header and WEBP signature only.
            return ReadSogBundle("webp", lo, hi, hi, quats, sh0);
        }

        static void TestSogMissingWebP()
        {
            try { ReadWebPSog().Dispose(); }
            catch (NotSupportedException e)
            {
                Require(e.Message.Contains("lo.webp") && e.Message.Contains("com.netpyoung.webp 0.3.22") &&
                        e.Message.Contains("SplatTransform"), $"Missing WebP instructions: {e.Message}");
                return;
            }
            throw new InvalidOperationException("Expected NotSupportedException without the WebP decoder");
        }

        static void TestSogWebP()
        {
            using var data = ReadWebPSog();
            // Top XYZ = (0x0000, 0xff00, 0xffff); bottom is the bitwise complement.
            float full = Mathf.Exp(1f) - 1f, y = Mathf.Exp(1f - 2f * 255f / 65535f) - 1f;
            var extent = new Vector3(full, y, full);
            CheckPair(data, -extent, extent);
            Require(Mathf.Approximately(math.asfloat(data.positions[1]), y) && Mathf.Approximately(math.asfloat(data.positions[2]), full) &&
                    Mathf.Approximately(math.asfloat(data.positions[4]), -y) && Mathf.Approximately(math.asfloat(data.positions[5]), -full),
                "Wrong WebP Y/Z values or row order");
            Require((data.geometry[0] >> 30) == 3 && (data.geometry[3] >> 30) == 0, "Expected WebP quaternion tags W then X");
            Require((data.geometry[2] >> 16) == math.f32tof16(64f / 255f) && (data.geometry[5] >> 16) == math.f32tof16(192f / 255f),
                "Wrong WebP opacity values or row order");
            ExpectInvalid("truncated lo.webp", () => ReadWebPSog(truncate: true).Dispose());
        }
    }
}
