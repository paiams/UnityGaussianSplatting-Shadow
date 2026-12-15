// SPDX-License-Identifier: MIT
// SOG decoding adapted from PlayCanvas (c) 2011-2026 PlayCanvas Ltd (MIT),
// SOG specification 0198e6b, and UnitySplats PlayCanvasSogReader (c) 2026 ARLOOPA (MIT).
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Unity.Mathematics;
using UnityEngine;
using Json = System.Collections.Generic.Dictionary<string, object>;

namespace GaussianSplatting.Runtime
{
    /// <summary>
    /// Synchronous PlayCanvas SOG reader. Call on the Unity main thread for images decoded by
    /// Texture2D. The caller owns the returned buffers. Coordinates match the PLY reader.
    /// </summary>
    public static class GaussianSplatSogReader
    {
        const int MaxCount = 16_000_000;
        const int MaxMetadataBytes = 4 * 1024 * 1024;
        const int MaxImageBytes = 128 * 1024 * 1024;

        static InvalidDataException Error(string message) => new("SOG: " + message);

        // GaussianSplatData is internal to the runtime assembly.
        internal static GaussianSplatData ReadFile(string path)
        {
            if (Directory.Exists(path)) path = Path.Combine(path, "meta.json");
            if (!string.Equals(Path.GetFileName(path), "meta.json", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = File.OpenRead(path);
                return ReadBundle(stream);
            }

            string folder = Path.GetDirectoryName(Path.GetFullPath(path));
            if (new FileInfo(path).Length > MaxMetadataBytes) throw Error("meta.json is too large.");
            return ReadUnpacked(File.ReadAllText(path), name =>
            {
                string file = Path.Combine(folder, name);
                if (new FileInfo(file).Length > MaxImageBytes) throw Error($"Image '{name}' is too large.");
                return File.ReadAllBytes(file);
            });
        }

        /// <summary>Reads a ZIP bundle without extracting files or closing the caller's stream.</summary>
        internal static GaussianSplatData ReadBundle(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            string meta = null;
            foreach (var entry in archive.Entries)
            {
                if (entry.Name.Length == 0) continue;
                string name = RelativeName(entry.FullName);
                if (!entries.TryAdd(name, entry)) throw Error($"Duplicate ZIP entry '{name}'.");
                if (name.EndsWith("/meta.json", StringComparison.OrdinalIgnoreCase))
                    meta = meta == null ? name : string.Empty;
            }
            if (entries.ContainsKey("meta.json")) meta = "meta.json";
            if (string.IsNullOrEmpty(meta)) throw Error("Expected one meta.json in the bundle.");
            string folder = meta.Substring(0, meta.LastIndexOf('/') + 1);

            byte[] ReadEntry(string name, int limit)
            {
                if (!entries.TryGetValue(name, out var entry)) throw Error($"Missing ZIP entry '{name}'.");
                if (entry.Length <= 0 || entry.Length > limit) throw Error($"Invalid size for ZIP entry '{name}'.");
                using var reader = new BinaryReader(entry.Open());
                byte[] bytes = reader.ReadBytes((int)entry.Length);
                if (bytes.Length != entry.Length || reader.BaseStream.ReadByte() != -1)
                    throw Error($"ZIP entry '{name}' does not match its declared size.");
                return bytes;
            }

            string json = Encoding.UTF8.GetString(ReadEntry(meta, MaxMetadataBytes));
            return ReadUnpacked(json, name => ReadEntry(folder + name, MaxImageBytes));
        }

        // Never use absolute or parent paths from metadata as filesystem paths or resolver keys.
        static string RelativeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOf(':') >= 0 || name[0] == '/' || name[0] == '\\')
                throw Error($"Invalid relative path '{name}'.");
            var parts = new List<string>();
            foreach (string part in name.Replace('\\', '/').Split('/'))
            {
                if (part.Length == 0 || part == ".") continue;
                if (part.TrimEnd() == ".." || part.IndexOf('\0') >= 0) throw Error($"Invalid relative path '{name}'.");
                parts.Add(part);
            }
            if (parts.Count == 0) throw Error("Empty relative path.");
            return string.Join("/", parts);
        }

        static object Get(Json section, string key) => section.TryGetValue(key, out var value) ? value : null;
        static Json Section(Json root, string key) => Get(root, key) as Json ?? throw Error($"Expected object '{key}'.");
        static List<object> Items(Json section, string key, int length) =>
            Get(section, key) is List<object> list && list.Count == length ? list : throw Error($"Expected {length} entries in '{key}'.");

        static int Integer(object value, string field)
        {
            if (value is int i) return i;
            if (value is double d && d >= int.MinValue && d <= int.MaxValue && d == (int)d) return (int)d;
            throw Error($"Expected integer '{field}'.");
        }

        static float Number(object value)
        {
            if (value is int i) return i;
            if (value is double d && math.isfinite((float)d)) return (float)d;
            throw Error("Expected a finite number in metadata.");
        }

        static float3 Vector(List<object> values) => new(Number(values[0]), Number(values[1]), Number(values[2]));
        static float Scalar(object value) => Number(value is List<object> list && list.Count > 0 ? list[0] : value);

        // Expand v1's channel-specific linear quantizers into the same RGB lookup as v2/v3.
        static float3[] Lookup(Json section, int version, string name)
        {
            var table = new float3[256];
            if (version == 1)
            {
                int channels = name == "sh0" ? 4 : 3;
                float3 min = name == "shN" ? new float3(Scalar(Get(section, "mins"))) : Vector(Items(section, "mins", channels));
                float3 max = name == "shN" ? new float3(Scalar(Get(section, "maxs"))) : Vector(Items(section, "maxs", channels));
                for (int i = 0; i < table.Length; ++i) table[i] = math.lerp(min, max, i / 255f);
                return table;
            }
            var values = Items(section, "codebook", 256);
            for (int i = 1; i < table.Length; ++i) table[i] = new float3(Number(values[i]));
            // Some older SOG exporters left the first codebook slot null.
            table[0] = values[0] == null ? table[1] + (table[1] - table[255]) / 255f : new float3(Number(values[0]));
            if (!math.all(math.isfinite(table[0]))) throw Error($"Invalid {name}.codebook[0].");
            return table;
        }

        static float3 LookupRgb(float3[] table, Color32 pixel) => new(table[pixel.r].x, table[pixel.g].y, table[pixel.b].z);

        static Json ParseMetadata(string metadataJson)
        {
            if (string.IsNullOrWhiteSpace(metadataJson) || metadataJson.Length > MaxMetadataBytes)
                throw Error("Empty or oversized meta.json.");
            // Bound recursion before calling TinyJSON. Its anonymous parser strips backslashes
            // and treats numbers without a decimal point (even 1e-7) as Int32.
            int depth = 0;
            const string tokens = @"""(?:[^""\\]|\\.)*""|[{}\[\]]|(?<![\d.])\d+(?=[eE][+-]?\d)";
            string json = Regex.Replace(metadataJson.TrimStart('\uFEFF'), tokens, m =>
            {
                string s = m.Value;
                if (s[0] == '"') return s.Replace(@"\\", "/");
                if (char.IsDigit(s[0])) return s + ".0";
                depth += s == "[" || s == "{" ? 1 : -1;
                if (depth < 0 || depth > 64) throw Error("Invalid metadata nesting depth.");
                return s;
            });
            if (depth != 0) throw Error("Unbalanced meta.json.");
            try { return JSONParser.FromJson<object>(json) as Json ?? throw Error("Invalid meta.json."); }
            catch (Exception e) when (e is ArgumentException || e is IndexOutOfRangeException)
            {
                throw new InvalidDataException("SOG: Invalid meta.json.", e);
            }
        }

        /// <summary>Resolves each encoded image by normalized path relative to meta.json.</summary>
        internal static GaussianSplatData ReadUnpacked(string metadataJson, Func<string, byte[]> resolveFile)
        {
            if (resolveFile == null) throw new ArgumentNullException(nameof(resolveFile));
            Json root = ParseMetadata(metadataJson);
            int version = root.ContainsKey("version") ? Integer(root["version"], "version") : 1;
            if (version < 1 || version > 3) throw new NotSupportedException($"Unsupported SOG version {version}; expected 1, 2 or 3.");
            Json means = Section(root, "means"), scales = Section(root, "scales"), sh0 = Section(root, "sh0");
            Json shN = Get(root, "shN") == null ? null : Section(root, "shN");
            int degree = shN != null && shN.ContainsKey("bands") ? Integer(shN["bands"], "shN.bands") : 0;
            if (degree < 0 || degree > 3) throw Error($"Unsupported SH degree {degree}; expected 0 through 3.");
            int? declared = root.ContainsKey("count") ? Integer(root["count"], "count") : (int?)null;
            if (!declared.HasValue && Get(means, "shape") is List<object> shape && shape.Count > 0)
                declared = Integer(shape[0], "means.shape[0]");
            if (declared <= 0 || declared > MaxCount) throw Error("Splat count must be between 1 and 16,000,000.");
            float3 min = Vector(Items(means, "mins", 3)), max = Vector(Items(means, "maxs", 3));
            if (math.any(min > max)) throw Error("Invalid means min/max range.");
            float3[] scaleTable = Lookup(scales, version, "scales"), dcTable = Lookup(sh0, version, "sh0");
            float alphaMin = version == 1 ? Number(Items(sh0, "mins", 4)[3]) : 0f;
            float alphaMax = version == 1 ? Number(Items(sh0, "maxs", 4)[3]) : 0f;

            Image Load(Json section, int files = 1, int index = 0)
            {
                string name = RelativeName(Items(section, "files", files)[index] as string);
                return DecodeImage(resolveFile(name), name);
            }

            Image lo = Load(means, 2), hi = Load(means, 2, 1);
            int count = declared ?? lo.Width * lo.Height; // Without count/shape there is no way to identify padding.
            if (count > MaxCount || count > lo.Width * lo.Height) throw Error($"Invalid splat count {count} for {lo.Width}x{lo.Height}.");
            Image scaleImage = Load(scales), quats = Load(Section(root, "quats")), colors = Load(sh0);
            lo.RequireSameSize(hi, scaleImage, quats, colors);
            Image centroids = default, labels = default;
            float3[] shTable = null;
            int[] firstSplat = null;
            if (shN != null && (degree != 0 || !shN.ContainsKey("bands")))
            {
                centroids = Load(shN, 2);
                labels = Load(shN, 2, 1);
                lo.RequireSameSize(labels);
                if (!shN.ContainsKey("bands")) degree = centroids.Width switch { 192 => 1, 512 => 2, 960 => 3, _ => 0 };
                if (degree == 0 || centroids.Width != 64 * degree * (degree + 2))
                    throw Error($"Invalid SH centroid width {centroids.Width}; expected 64 groups of 3, 8 or 15 coefficients.");
                int capacity = 64 * centroids.Height;
                int paletteCount = shN.ContainsKey("count") ? Integer(shN["count"], "shN.count") : capacity;
                if (paletteCount <= 0 || paletteCount > capacity || paletteCount > (version == 3 ? 1_048_576 : 65_536))
                    throw Error($"Invalid SH palette count {paletteCount}.");
                shTable = Lookup(shN, version, "shN");
                firstSplat = new int[paletteCount];
            }

            bool flip = FlipRows(quats, count, version);
            var data = new GaussianSplatData(count, degree);
            try
            {
                var coefficients = new float3[data.shCoefficients];
                float3 lower = new(float.PositiveInfinity), upper = new(float.NegativeInfinity);
                for (int i = 0; i < count; ++i)
                {
                    int offset = lo.Offset(i, flip);
                    Color32 l = lo.Pixel(offset), h = hi.Pixel(offset), dc = colors.Pixel(offset);
                    float3 t = new float3(l.r | h.r << 8, l.g | h.g << 8, l.b | h.b << 8) / 65535f;
                    float3 log = math.lerp(min, max, t);
                    float3 position = math.sign(log) * (math.exp(math.abs(log)) - 1f);
                    float3 scale = math.exp(LookupRgb(scaleTable, scaleImage.Pixel(offset)));
                    float4 rotation = DecodeRotation(quats.Pixel(offset), version, i);
                    float3 color = GaussianUtils.SH0ToColor(LookupRgb(dcTable, dc));
                    float opacity = version switch
                    {
                        1 => GaussianUtils.Sigmoid(math.lerp(alphaMin, alphaMax, dc.a / 255f)),
                        2 => dc.a / 255f,
                        _ => (dc.a / 204f) * (dc.a / 204f)
                    };
                    if (!math.all(math.isfinite(position)) || !FitsHalf(scale) || !math.all(math.isfinite(color)) ||
                        !math.isfinite(opacity) || !math.all(math.isfinite(rotation)) || math.lengthsq(rotation) < 1e-20f)
                        throw Error($"Non-finite or out-of-range value at splat {i}.");
                    lower = math.min(lower, position);
                    upper = math.max(upper, position);
                    data.positions[3 * i] = math.asuint(position.x);
                    data.positions[3 * i + 1] = math.asuint(position.y);
                    data.positions[3 * i + 2] = math.asuint(position.z);
                    data.geometry[3 * i] = GaussianUtils.EncodeSpzSmallest3Rotation(math.normalize(rotation));
                    data.geometry[3 * i + 1] = Half2(scale.x, scale.y);
                    data.geometry[3 * i + 2] = Half2(scale.z, opacity);
                    data.colors[i] = GaussianUtils.PackColorRGB10E2(color);
                    if (degree == 0) continue; // GaussianSplatData initializes sh[0] to zero.

                    Color32 label = labels.Pixel(offset);
                    int id = label.r | label.g << 8 | (version == 3 ? label.b << 16 : 0);
                    if (id >= firstSplat.Length) throw Error($"SH label {id} outside palette at splat {i}.");
                    // All splats sharing a centroid have identical range and packed coefficients.
                    if (firstSplat[id] == 0)
                    {
                        PackSH(data, i, centroids, id, flip, shTable, coefficients);
                        firstSplat[id] = i + 1;
                    }
                    else
                    {
                        int words = GaussianUtils.GetSHDataSize(data.shCoefficients) / 4;
                        int source = (firstSplat[id] - 1) * words;
                        for (int k = 0; k < words; ++k) data.sh[i * words + k] = data.sh[source + k];
                    }
                }
                if (!math.all(math.isfinite(upper - lower))) throw Error("Bounds exceed float range.");
                data.bounds = new Bounds(lower * 0.5f + upper * 0.5f, upper - lower);
                return data;
            }
            catch { data.Dispose(); throw; }
        }

        static uint Half2(float a, float b) => math.f32tof16(a) | (math.f32tof16(b) << 16);
        static bool FitsHalf(float3 value) => math.all(math.isfinite(value)) && math.cmax(math.abs(value)) <= 65504f;

        static void PackSH(GaussianSplatData data, int index, Image palette, int id, bool flip, float3[] table, float3[] values)
        {
            int start = palette.Offset(id * values.Length, flip);
            float range = 0;
            for (int k = 0; k < values.Length; ++k)
            {
                float3 value = LookupRgb(table, palette.Pixel(start + k * 4));
                if (!FitsHalf(value)) throw Error($"Invalid SH coefficient {k} at splat {index}.");
                values[k] = value;
                range = math.max(range, math.cmax(math.abs(value)));
            }
            int dst = index * (GaussianUtils.GetSHDataSize(values.Length) / 4);
            uint word = math.f32tof16(range);
            range = math.f16tof32(word);
            for (int k = 0; k < values.Length; ++k)
            {
                uint packed = GaussianUtils.PackSHCoefficient(values[k], range);
                if ((k & 1) == 0) data.sh[dst++] = word | (packed << 16);
                else word = packed;
            }
            if ((values.Length & 1) == 0) data.sh[dst] = word; // zero high-half padding for degree 2
        }

        static float4 DecodeRotation(Color32 p, int version, int index)
        {
            float3 rgb = new(p.r, p.g, p.b);
            if (version == 3)
            {
                float3 v = (rgb - 128f) / 127f;
                float radius = math.length(v);
                float angle = (math.PI * 0.5f) * radius;
                return new float4(v * (radius > 0f ? math.sin(angle) / radius : 0f), math.cos(angle));
            }
            // V1/V2 tag the omitted component in WXYZ order. Our packer takes XYZW.
            float3 q = (rgb / 255f - 0.5f) * math.sqrt(2f);
            float missing = math.sqrt(math.max(0f, 1f - math.lengthsq(q)));
            return p.a switch
            {
                252 => new float4(q, missing),
                253 => new float4(missing, q.y, q.z, q.x),
                254 => new float4(q.y, missing, q.z, q.x),
                255 => new float4(q.y, q.z, missing, q.x),
                _ => throw Error($"Invalid quaternion tag {p.a} at splat {index}.")
            };
        }

        // Both Texture2D and unity.webp's negative output stride are bottom-up. For older
        // decoders detect top-down padded v1/v2 images by their valid quaternion tags.
        // V3 leaves A unused, so it must not be used to disambiguate orientation.
        static bool FlipRows(Image quats, int count, int version)
        {
            if (version == 3 || count == quats.Width * quats.Height) return true;
            int score = 0;
            for (int i = 0; i < count; i += math.max(1, count / 128))
            {
                if (quats.Pixel(quats.Offset(i, true)).a >= 252) ++score;
                if (quats.Pixel(quats.Offset(i, false)).a >= 252) --score;
            }
            return score >= 0;
        }

        readonly struct Image
        {
            public readonly int Width, Height;
            readonly byte[] m_Rgba;

            public Image(int width, int height, byte[] rgba, string filename)
            {
                CheckSize(width, height, filename);
                if (rgba == null || rgba.Length != width * height * 4) throw Error($"Invalid RGBA buffer for '{filename}'.");
                Width = width;
                Height = height;
                m_Rgba = rgba;
            }

            public void RequireSameSize(params Image[] images)
            {
                foreach (var image in images)
                    if (image.Width != Width || image.Height != Height) throw Error("Splat texture dimensions must match.");
            }

            public int Offset(int index, bool flip) => 4 * (flip ? (Height - 1 - index / Width) * Width + index % Width : index);
            public Color32 Pixel(int offset) => new(m_Rgba[offset], m_Rgba[offset + 1], m_Rgba[offset + 2], m_Rgba[offset + 3]);
        }

        static void CheckSize(int width, int height, string filename)
        {
            if (width <= 0 || height <= 0 || (long)width * height > MaxImageBytes / 4)
                throw Error($"Invalid image size {width}x{height} for '{filename}'.");
        }

        static Image DecodeImage(byte[] bytes, string filename)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxImageBytes) throw Error($"Missing or oversized image '{filename}'.");
            if (!filename.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            {
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
                try
                {
                    if (ImageConversion.LoadImage(texture, bytes, false))
                    {
                        CheckSize(texture.width, texture.height, filename);
                        if (texture.format == TextureFormat.RGBA32)
                            return new Image(texture.width, texture.height, texture.GetRawTextureData(), filename);
                        Color32[] pixels = texture.GetPixels32();
                        var rgba = new byte[pixels.Length * 4];
                        for (int i = 0; i < pixels.Length; ++i)
                        {
                            rgba[4 * i] = pixels[i].r;
                            rgba[4 * i + 1] = pixels[i].g;
                            rgba[4 * i + 2] = pixels[i].b;
                            rgba[4 * i + 3] = pixels[i].a;
                        }
                        return new Image(texture.width, texture.height, rgba, filename);
                    }
                }
                finally
                {
                    if (Application.isPlaying) UnityEngine.Object.Destroy(texture);
                    else UnityEngine.Object.DestroyImmediate(texture);
                }
            }
            return DecodeWebP(bytes, filename);
        }

        static Image DecodeWebP(byte[] bytes, string filename)
        {
            string message = $"Could not decode SOG image '{filename}'. WebP requires the optional MIT com.netpyoung.webp 0.3.22 package " +
                "or offline conversion to SPZ/PLY with PlayCanvas SplatTransform.";
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            Type type = Type.GetType("WebP.Texture2DExt, unity.webp", false);
            if (type == null)
            {
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    type = assembly.GetType("WebP.Texture2DExt", false);
                    if (type != null) break;
                }
            }
            Type error = type?.Assembly.GetType("WebP.Error");
            if (error == null) throw new NotSupportedException(message);
            Type byRefInt = typeof(int).MakeByRefType();
            var dimensions = type.GetMethod("GetWebPDimensions", flags, null, new[] { typeof(byte[]), byRefInt, byRefInt }, null);
            var signature = new[] { typeof(byte[]), byRefInt, byRefInt, typeof(bool), error.MakeByRefType() };
            var decode = type.GetMethod("LoadRGBAFromWebP", flags, null, signature, null);
            // In 0.3.22 the sixth argument is optional in C# but not in MethodInfo.Invoke.
            if (decode == null && type.GetNestedType("ScalingFunction") is Type scaling)
            {
                Array.Resize(ref signature, 6);
                signature[5] = scaling;
                decode = type.GetMethod("LoadRGBAFromWebP", flags, null, signature, null);
            }
            if (dimensions == null || decode == null) throw new NotSupportedException(message);
            try
            {
                object[] size = { bytes, 0, 0 };
                dimensions.Invoke(null, size);
                CheckSize((int)size[1], (int)size[2], filename);
                object[] args = new object[signature.Length]; // Out error and optional scaling function start null.
                args[0] = bytes;
                args[1] = size[1];
                args[2] = size[2];
                args[3] = false;
                var rgba = (byte[])decode.Invoke(null, args);
                if (rgba == null || args[4]?.ToString() != "Success") throw Error($"{message} WebP error: {args[4]}.");
                return new Image((int)args[1], (int)args[2], rgba, filename);
            }
            catch (TargetInvocationException e) { throw new InvalidDataException(message, e.InnerException ?? e); }
        }
    }
}
