// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Mathematics;
using Json = System.Collections.Generic.Dictionary<string, object>;

namespace GaussianSplatting.Runtime
{
    // Static, uncompressed KHR_gaussian_splatting scenes. Keep the same numeric
    // axes as PLY/SPZ: bake glTF node transforms, but do not reflect any axis.
    sealed class GaussianSplatGltfReader
    {
        const string Extension = "KHR_gaussian_splatting";
        const string Rotation = Extension + ":ROTATION", Scale = Extension + ":SCALE", Opacity = Extension + ":OPACITY";
        const string SH = Extension + ":SH_DEGREE_";
        const uint Magic = 0x46546c67;
        Json m_Root;
        string m_Directory;
        byte[] m_Bin;
        readonly Dictionary<int, byte[]> m_Buffers = new();
        readonly List<Primitive> m_Primitives = new();
        readonly HashSet<int> m_Visited = new();
        int m_Count, m_Degree;
        float3 m_Min = new(float.PositiveInfinity), m_Max = new(float.NegativeInfinity);

        static InvalidDataException Error(string message) => new("glTF: " + message);
        static object Get(Json obj, string key) => obj.TryGetValue(key, out var value) ? value : null;
        static Json Object(object value, string key) => value as Json ?? throw Error("Expected object: " + key);
        static List<object> Items(Json obj, string key) => Get(obj, key) as List<object> ?? throw Error("Expected array: " + key);
        static int Index(object value, string key) => value is int i && i >= 0 ? i : throw Error("Invalid or missing " + key);
        static int Int(Json obj, string key, int fallback = -1) => !obj.ContainsKey(key) && fallback >= 0 ? fallback : Index(Get(obj, key), key);
        Json At(string key, int index)
        {
            var items = Items(m_Root, key);
            if (index >= items.Count) throw Error($"Invalid {key} index {index}");
            return Object(items[index], key);
        }

        static void CheckExtensions(Json obj, bool primitive = false)
        {
            if (!obj.ContainsKey("extensions")) return;
            foreach (string key in Object(obj["extensions"], "extensions").Keys)
                if (!primitive || key != Extension) throw Error("Unsupported extension: " + key);
        }

        public static bool IsGltf(Stream stream)
        {
            long pos = stream.Position;
            try
            {
                int c = stream.ReadByte();
                if (c == 'g') return stream.ReadByte() == 'l' && stream.ReadByte() == 'T' && stream.ReadByte() == 'F';
                if (c == 0xef && stream.ReadByte() == 0xbb && stream.ReadByte() == 0xbf) c = stream.ReadByte();
                while (c == ' ' || c == '\n' || c == '\r' || c == '\t') c = stream.ReadByte();
                return c == '{';
            }
            finally { stream.Position = pos; }
        }

        public static GaussianSplatData Read(Stream stream)
        {
            var reader = new GaussianSplatGltfReader();
            if (stream is FileStream file) reader.m_Directory = Path.GetDirectoryName(file.Name);
            reader.ReadDocument(stream);
            return reader.LoadScene();
        }

        void ReadDocument(Stream stream)
        {
            using var input = new BinaryReader(stream, Encoding.UTF8, true);
            int size = checked((int)stream.Length);
            byte[] json;
            if (input.ReadUInt32() == Magic)
            {
                if (input.ReadUInt32() != 2 || input.ReadUInt32() != size) throw Error("Invalid GLB version or length");
                json = null;
                while (stream.Position < size)
                {
                    uint length = input.ReadUInt32(), type = input.ReadUInt32();
                    if (length > size - stream.Position || length % 4 != 0) throw Error("Invalid GLB chunk length");
                    if (json == null && type == 0x4e4f534a) json = input.ReadBytes((int)length);
                    else if (json == null || type == 0x4e4f534a) throw Error("Expected one leading GLB JSON chunk");
                    else if (type == 0x004e4942 && m_Bin == null) m_Bin = input.ReadBytes((int)length);
                    else if (type == 0x004e4942) throw Error("Duplicate GLB BIN chunk");
                    else stream.Position += length;
                }
                if (json == null) throw Error("Missing GLB JSON chunk");
            }
            else
            {
                stream.Position = 0;
                json = input.ReadBytes(size);
            }
            string text = new UTF8Encoding(false, true).GetString(json).TrimStart('\ufeff');
            m_Root = Object(ParseJson(text), "document");
            if (Get(Object(Get(m_Root, "asset"), "asset"), "version") as string != "2.0") throw Error("Expected glTF 2.0");
            foreach (string key in new[] { "extensionsUsed", "extensionsRequired" })
                if (m_Root.ContainsKey(key))
                    foreach (var ext in Items(m_Root, key))
                        if (ext as string != Extension) throw Error("Unsupported extension: " + ext);
            CheckExtensions(m_Root);
        }

        // TinyJSON recursively parses objects and treats numbers without a dot as
        // Int32 (silently zero on overflow). Bound nesting and normalize exponents.
        static object ParseJson(string text)
        {
            int depth = 0, start = 0;
            StringBuilder normalized = null;
            for (int i = 0; i < text.Length; ++i)
            {
                char c = text[i];
                if (c == '"')
                {
                    while (++i < text.Length && text[i] != '"') if (text[i] == '\\') ++i;
                    if (i >= text.Length) throw Error("Unterminated JSON string");
                }
                else if (c == '[' || c == '{')
                {
                    if (++depth > 64) throw Error("JSON nested too deeply");
                }
                else if (c == ']' || c == '}')
                {
                    if (--depth < 0) throw Error("Unbalanced JSON");
                }
                else if (c == '-' || char.IsDigit(c))
                {
                    int first = i;
                    while (i + 1 < text.Length && "0123456789.eE+-".IndexOf(text[i + 1]) >= 0) ++i;
                    string token = text.Substring(first, i - first + 1);
                    if (int.TryParse(token, out _)) continue;
                    if (!double.TryParse(token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double n)
                        || double.IsInfinity(n)) throw Error("Invalid JSON number");
                    if (token.Contains(".")) continue;
                    int exponent = token.IndexOf('e');
                    if (exponent < 0) exponent = token.IndexOf('E');
                    int end = exponent < 0 ? i + 1 : first + exponent;
                    normalized ??= new StringBuilder();
                    normalized.Append(text, start, end - start).Append(".0");
                    start = end;
                }
            }
            if (depth != 0) throw Error("Unbalanced JSON");
            if (normalized != null) text = normalized.Append(text, start, text.Length - start).ToString();
            return text.FromJson<object>();
        }

        byte[] Buffer(int index, long end)
        {
            var def = At("buffers", index);
            int length = Int(def, "byteLength");
            if (end > length) throw Error("bufferView exceeds buffer");
            if (m_Buffers.TryGetValue(index, out var bytes)) return bytes;
            CheckExtensions(def);
            if (!def.ContainsKey("uri"))
            {
                if (index != 0 || m_Bin == null || m_Bin.Length - length > 3) throw Error("Missing or invalid GLB BIN");
                bytes = m_Bin;
            }
            else
            {
                string uri = def["uri"] as string ?? throw Error("Invalid buffer URI");
                if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    int comma = uri.IndexOf(',');
                    if (comma < 0 || !uri.Substring(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                        throw Error("Expected base64 data URI");
                    bytes = Convert.FromBase64String(uri.Substring(comma + 1));
                }
                else
                {
                    string path = Uri.UnescapeDataString(uri);
                    if (m_Directory == null || path.Contains(":") || path.Contains("\\") || path.StartsWith("/", StringComparison.Ordinal)
                        || !path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                        throw Error("External buffers require a local relative .bin path");
                    foreach (string part in path.Split('/'))
                        if (part.Trim() == "..") throw Error("Buffer outside glTF directory");
                    bytes = File.ReadAllBytes(Path.Combine(m_Directory, path));
                }
            }
            if (bytes.Length < length) throw Error("Truncated buffer");
            m_Buffers.Add(index, bytes);
            return bytes;
        }

        struct Accessor
        {
            public byte[] bytes;
            public int count, offset, stride, type, width;
            public bool normalized;
            public float Read(int row, int channel = 0)
            {
                int i = offset + row * stride + channel * width;
                switch (type)
                {
                    case 5120: return math.max(-1f, unchecked((sbyte)bytes[i]) / 127f);
                    case 5121: return normalized ? bytes[i] / 255f : bytes[i];
                    case 5122: return math.max(-1f, BitConverter.ToInt16(bytes, i) / 32767f);
                    case 5123: return BitConverter.ToUInt16(bytes, i) / (normalized ? 65535f : 1f);
                    default: return BitConverter.ToSingle(bytes, i);
                }
            }
            public float3 RGB(int row) => new(Read(row), Read(row, 1), Read(row, 2));
        }

        Accessor Attribute(Json attributes, string semantic, int count = 0)
        {
            var a = At("accessors", Int(attributes, semantic));
            CheckExtensions(a);
            if (a.ContainsKey("sparse")) throw Error("Sparse accessors are not supported");
            int rows = Int(a, "count"), type = Int(a, "componentType");
            if (rows < 1 || rows > 16_000_000 || (count != 0 && count != rows)) throw Error("Invalid count for " + semantic);
            bool normalized = a.ContainsKey("normalized") ? a["normalized"] as bool? ?? throw Error("Invalid normalized flag") : false;
            int channels = semantic == Rotation ? 4 : semantic == Opacity ? 1 : 3;
            bool valid = type == 5126 && !normalized;
            if (semantic == Rotation) valid |= normalized && (type == 5120 || type == 5122);
            if (semantic == Scale || (semantic == Opacity && normalized)) valid |= type == 5121 || type == 5123;
            if (!valid || Get(a, "type") as string != (channels == 1 ? "SCALAR" : "VEC" + channels))
                throw Error("Invalid accessor format for " + semantic);
            var view = At("bufferViews", Int(a, "bufferView"));
            CheckExtensions(view);
            int width = type == 5126 ? 4 : type >= 5122 ? 2 : 1;
            int size = channels * width, stride = Int(view, "byteStride", size);
            int start = Int(view, "byteOffset", 0), offset = Int(a, "byteOffset", 0), length = Int(view, "byteLength");
            if (stride < size || stride > 252 || (view.ContainsKey("byteStride") && stride % 4 != 0)
                || start % width != 0 || offset % width != 0 || offset + (long)(rows - 1) * stride + size > length)
                throw Error("Invalid stride or range for " + semantic);
            var bytes = Buffer(Int(view, "buffer"), (long)start + length);
            return new Accessor { bytes = bytes, count = rows, offset = start + offset, stride = stride, type = type, width = width, normalized = normalized };
        }

        GaussianSplatData LoadScene()
        {
            var scene = At("scenes", Int(m_Root, "scene", 0));
            foreach (var root in Items(scene, "nodes")) Visit(Index(root, "node"), float4x4.identity, 0);
            if (m_Count == 0) throw Error("No KHR_gaussian_splatting primitives in selected scene");
            var data = new GaussianSplatData(m_Count, m_Degree);
            try
            {
                int first = 0;
                foreach (var primitive in m_Primitives)
                {
                    Pack(primitive, data, first);
                    first += primitive.position.count;
                }
                if (!math.all(math.isfinite(m_Max - m_Min))) throw Error("Bounds overflow");
                data.bounds.SetMinMax(m_Min, m_Max);
                return data;
            }
            catch { data.Dispose(); throw; }
        }

        static float4 Vector(Json node, string key, int size, float4 fallback)
        {
            if (!node.ContainsKey(key)) return fallback;
            var values = Items(node, key);
            if (values.Count != size) throw Error("Invalid " + key);
            for (int i = 0; i < size; ++i) fallback[i] = Number(values[i]);
            return fallback;
        }

        static float Number(object value)
        {
            float n = value is int i ? i : value is double d ? (float)d : float.NaN;
            if (!math.isfinite(n)) throw Error("Expected finite transform value");
            return n;
        }

        static quaternion Unit(float4 q, float tolerance = 0.001f)
        {
            float length = math.length(q);
            if (!math.isfinite(length) || math.abs(length - 1) > tolerance) throw Error("Expected unit quaternion");
            return new quaternion(q / length);
        }

        static float4x4 Local(Json node)
        {
            if (node.ContainsKey("matrix"))
            {
                var values = Items(node, "matrix");
                if (values.Count != 16 || node.ContainsKey("translation") || node.ContainsKey("rotation") || node.ContainsKey("scale"))
                    throw Error("Invalid matrix or mixed matrix/TRS");
                float4 Column(int i) => new(Number(values[i]), Number(values[i+1]), Number(values[i+2]), Number(values[i+3]));
                var matrix = new float4x4(Column(0), Column(4), Column(8), Column(12));
                Decompose(matrix, out _, out _);
                return matrix;
            }
            float3 scale = Vector(node, "scale", 3, new float4(1)).xyz;
            if (math.any(scale <= 0)) throw Error("Expected positive node scale");
            var rotation = Unit(Vector(node, "rotation", 4, quaternion.identity.value));
            return float4x4.TRS(Vector(node, "translation", 3, default).xyz, rotation, scale);
        }

        static void Decompose(float4x4 matrix, out float3 scale, out quaternion rotation)
        {
            float3 x = matrix.c0.xyz, y = matrix.c1.xyz, z = matrix.c2.xyz;
            scale = new float3(math.length(x), math.length(y), math.length(z));
            if (matrix.c0.w != 0 || matrix.c1.w != 0 || matrix.c2.w != 0 || matrix.c3.w != 1 ||
                !math.all(math.isfinite(matrix.c3)) || !math.all(math.isfinite(scale)) || math.any(scale <= 0))
                throw Error("Invalid affine node transform");
            x /= scale.x; y /= scale.y; z /= scale.z;
            if (math.abs(math.dot(x, y)) > 1e-4f || math.length(math.cross(x, y) - z) > 1e-4f)
                throw Error("Reflected or sheared node transform is unsupported");
            rotation = math.normalize(new quaternion(new float3x3(x, y, z)));
        }

        void Visit(int index, float4x4 parent, int depth)
        {
            if (depth > 256 || !m_Visited.Add(index)) throw Error("Deep, cyclic or repeated node");
            var node = At("nodes", index);
            CheckExtensions(node);
            if (node.ContainsKey("skin")) throw Error("Skinned nodes are unsupported");
            var world = math.mul(parent, Local(node));
            if (node.ContainsKey("mesh"))
            {
                var mesh = At("meshes", Int(node, "mesh"));
                CheckExtensions(mesh);
                foreach (var item in Items(mesh, "primitives"))
                {
                    var primitive = Object(item, "primitive");
                    CheckExtensions(primitive, true);
                    if (Get(primitive, "extensions") is Json extensions && extensions.TryGetValue(Extension, out var ext))
                        AddPrimitive(primitive, Object(ext, Extension), world);
                }
            }
            if (node.ContainsKey("children"))
                foreach (var child in Items(node, "children")) Visit(Index(child, "child"), world, depth + 1);
        }

        sealed class Primitive
        {
            public Accessor position, rotation, scale, opacity;
            public Accessor[] coefficients;
            public float4x4 world;
            public float3 nodeScale;
            public quaternion nodeRotation;
        }

        void AddPrimitive(Json primitive, Json ext, float4x4 world)
        {
            CheckExtensions(ext);
            if (Int(primitive, "mode", 4) != 0 || primitive.ContainsKey("indices") || primitive.ContainsKey("targets"))
                throw Error("Expected non-indexed POINTS without morph targets");
            if (Get(ext, "kernel") as string != "ellipse") throw Error("Expected ellipse kernel");
            string space = Get(ext, "colorSpace") as string;
            if (space != "srgb_rec709_display" && space != "lin_rec709_display") throw Error("Unsupported or missing colorSpace");
            if (ext.ContainsKey("projection") && ext["projection"] as string != "perspective") throw Error("Only perspective projection is supported");
            if (ext.ContainsKey("sortingMethod") && ext["sortingMethod"] as string != "cameraDistance") throw Error("Only cameraDistance sorting is supported");
            var attributes = Object(Get(primitive, "attributes"), "attributes");
            var p = new Primitive { world = world, position = Attribute(attributes, "POSITION") };
            Decompose(world, out p.nodeScale, out p.nodeRotation);
            int count = p.position.count;
            if (count > 16_000_000 - m_Count) throw Error("Scene exceeds 16,000,000 splats");
            p.rotation = Attribute(attributes, Rotation, count);
            p.scale = Attribute(attributes, Scale, count);
            p.opacity = Attribute(attributes, Opacity, count);
            int degree = 0;
            foreach (string key in attributes.Keys)
            {
                if (!key.StartsWith(SH, StringComparison.Ordinal)) continue;
                string[] parts = key.Substring(SH.Length).Split('_');
                if (parts.Length != 3 || parts[1] != "COEF" || !int.TryParse(parts[0], out int l) || l < 0 || l > 3
                    || !int.TryParse(parts[2], out int n) || n < 0 || n > 2 * l || key != $"{SH}{l}_COEF_{n}")
                    throw Error("Expected SH degrees 0–3 with valid coefficient indices: " + key);
                degree = math.max(degree, l);
            }
            p.coefficients = new Accessor[(degree + 1) * (degree + 1)];
            for (int l = 0; l <= degree; ++l)
                for (int n = 0; n <= 2 * l; ++n)
                    p.coefficients[l * l + n] = Attribute(attributes, $"{SH}{l}_COEF_{n}", count);
            m_Primitives.Add(p);
            m_Degree = math.max(m_Degree, degree);
            m_Count += count;
        }

        // Nonuniform node scale does not commute with splat rotation. Diagonalize
        // A A^T (A = nodeScale * rotation * scale) with symmetric Jacobi sweeps.
        static void TransformAxes(Primitive p, ref quaternion rotation, ref float3 scale)
        {
            float3 s = p.nodeScale;
            if (math.cmax(s) - math.cmin(s) <= 1e-6f * s.x)
                scale *= s.x;
            else if (math.all(rotation.value.xyz == 0))
                scale *= s;
            else
            {
                var r = new float3x3(rotation);
                var a = new double3x3((double3)r.c0 * s * scale.x, (double3)r.c1 * s * scale.y, (double3)r.c2 * s * scale.z);
                var covariance = math.mul(a, math.transpose(a));
                var axes = double3x3.identity;
                for (int sweep = 0; sweep < 10; ++sweep)
                {
                    bool changed = false;
                    for (int i = 0; i < 3; ++i)
                    {
                        int j = (i + 1) % 3;
                        double off = covariance[i][j], x = covariance[i][i], y = covariance[j][j];
                        if (Math.Abs(off) <= 1e-14 * (Math.Abs(x) + Math.Abs(y))) continue;
                        double angle = 0.5 * Math.Atan2(2 * off, x - y);
                        var q = double3x3.identity;
                        q[i][i] = q[j][j] = Math.Cos(angle);
                        q[i][j] = Math.Sin(angle);
                        q[j][i] = -q[i][j];
                        covariance = math.mul(math.transpose(q), math.mul(covariance, q));
                        axes = math.mul(axes, q);
                        changed = true;
                    }
                    if (!changed) break;
                }
                var diagonal = new double3(covariance.c0.x, covariance.c1.y, covariance.c2.z);
                scale = (float3)math.sqrt(math.max(diagonal, 0.0));
                rotation = new quaternion((float3x3)axes);
            }
            rotation = math.normalize(math.mul(p.nodeRotation, rotation));
        }

        // Project Y_j(R^-1 d) onto Y_i(d) once per rotated primitive. Four-point
        // Gauss-Legendre in z and eight equally spaced azimuths integrate products
        // through degree 3 exactly (up to floating-point error).
        static float[,] SHRotation(quaternion rotation, int count)
        {
            if (count == 0 || math.all(rotation.value.xyz == 0)) return null;
            var matrix = new float[count, count];
            var local = new float[15];
            var world = new float[15];
            var inverse = math.conjugate(rotation);
            foreach (float z in new[] { -0.86113631f, -0.33998104f, 0.33998104f, 0.86113631f })
            {
                float weight = (math.abs(z) > 0.5f ? 0.34785485f : 0.65214515f) * (math.PI / 4);
                float radius = math.sqrt(1 - z * z);
                for (int k = 0; k < 8; ++k)
                {
                    float angle = k * (math.PI / 4);
                    var dir = new float3(radius * math.cos(angle), radius * math.sin(angle), z);
                    Basis(dir, world);
                    Basis(math.rotate(inverse, dir), local);
                    for (int i = 0; i < count; ++i)
                        for (int j = 0; j < count; ++j)
                            matrix[i, j] += weight * world[i] * local[j];
                }
            }
            return matrix;
        }

        static void Basis(float3 d, float[] b)
        {
            float x = d.x, y = d.y, z = d.z, xx = x*x, yy = y*y, zz = z*z;
            b[0] = -0.48860251f*y;
            b[1] = 0.48860251f*z;
            b[2] = -0.48860251f*x;
            b[3] = 1.09254843f*x*y;
            b[4] = -1.09254843f*y*z;
            b[5] = 0.31539157f*(2*zz-xx-yy);
            b[6] = -1.09254843f*x*z;
            b[7] = 0.54627422f*(xx-yy);
            b[8] = -0.59004359f*y*(3*xx-yy);
            b[9] = 2.89061144f*x*y*z;
            b[10] = -0.45704580f*y*(4*zz-xx-yy);
            b[11] = 0.37317633f*z*(2*zz-3*xx-3*yy);
            b[12] = -0.45704580f*x*(4*zz-xx-yy);
            b[13] = 1.44530572f*z*(xx-yy);
            b[14] = -0.59004359f*x*(xx-3*yy);
        }

        static uint Half2(float a, float b) => math.f32tof16(a) | (math.f32tof16(b) << 16);

        void Pack(Primitive p, GaussianSplatData data, int first)
        {
            int count = p.coefficients.Length - 1;
            var transform = SHRotation(p.nodeRotation, count);
            var local = new float3[count];
            var sh = new float3[data.shCoefficients]; // missing higher bands remain zero
            int words = GaussianUtils.GetSHDataSize(sh.Length) / 4;
            for (int row = 0; row < p.position.count; ++row)
            {
                int index = first + row;
                float3 center = math.transform(p.world, p.position.RGB(row));
                float3 scale = p.scale.RGB(row);
                float opacity = p.opacity.Read(row);
                var rotation = Unit(new float4(p.rotation.RGB(row), p.rotation.Read(row, 3)), p.rotation.type == 5120 ? 0.009f : 0.001f);
                // Keep coefficients in their declared training space. Color transfer
                // belongs after compositing, not on individual SH coefficients.
                float3 color = GaussianUtils.SH0ToColor(p.coefficients[0].RGB(row));
                if (!math.all(math.isfinite(center)) || !math.all(math.isfinite(color)) || !math.all(math.isfinite(scale))
                    || math.any(scale < 0) || !math.isfinite(opacity) || opacity < 0 || opacity > 1)
                    throw Error($"Invalid values at splat {index}");
                TransformAxes(p, ref rotation, ref scale);
                if (!math.all(math.isfinite(scale)) || math.cmax(scale) > 65504 || !math.all(math.isfinite(rotation.value)))
                    throw Error($"Unrepresentable geometry at splat {index}");
                m_Min = math.min(m_Min, center);
                m_Max = math.max(m_Max, center);
                data.positions[index * 3] = math.asuint(center.x);
                data.positions[index * 3 + 1] = math.asuint(center.y);
                data.positions[index * 3 + 2] = math.asuint(center.z);
                data.geometry[index * 3] = GaussianUtils.EncodeSpzSmallest3Rotation(rotation.value);
                data.geometry[index * 3 + 1] = Half2(scale.x, scale.y);
                data.geometry[index * 3 + 2] = Half2(scale.z, opacity);
                data.colors[index] = GaussianUtils.PackColorRGB10E2(color);
                if (words == 0) continue;
                for (int c = 0; c < count; ++c) local[c] = p.coefficients[c + 1].RGB(row);
                float range = 0;
                for (int c = 0; c < count; ++c)
                {
                    float3 value = local[c];
                    if (transform != null)
                    {
                        value = default;
                        int start = c < 3 ? 0 : c < 8 ? 3 : 8;
                        int end = c < 3 ? 3 : c < 8 ? 8 : 15;
                        for (int j = start; j < end; ++j) value += transform[c, j] * local[j];
                    }
                    if (!math.all(math.isfinite(value)) || math.cmax(math.abs(value)) > 65504)
                        throw Error($"Unrepresentable SH at splat {index}");
                    sh[c] = value;
                    range = math.max(range, math.cmax(math.abs(value)));
                }
                uint word = math.f32tof16(range);
                range = math.f16tof32(word);
                int dst = index * words;
                for (int c = 0; c < sh.Length; ++c)
                {
                    uint packed = GaussianUtils.PackSHCoefficient(sh[c], range);
                    if ((c & 1) == 0) data.sh[dst++] = word | (packed << 16);
                    else word = packed;
                }
                if ((sh.Length & 1) == 0) data.sh[dst] = word;
            }
        }
    }
}
