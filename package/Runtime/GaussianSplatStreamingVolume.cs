// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Scripting;

namespace GaussianSplatting.Runtime
{
    /// <summary>
    /// Play-mode streaming of volume-local chunks. Version 1 JSON: chunks[] contains name,
    /// boundsMin/boundsMax (three numbers each) and high-to-low lods[] with source,
    /// splatCount and optional maxDistance. Relative sources use StreamingAssets, not the manifest directory.
    /// </summary>
    public sealed class GaussianSplatStreamingVolume : MonoBehaviour
    {
        [Tooltip("JSON path relative to StreamingAssets or current directory, absolute path, or URL")]
        public string m_ManifestPath;
        public Camera m_Camera;
        [Min(0)] public int m_SplatBudget = 2000000;
        [Min(0), Tooltip("World distance to chunk bounds; zero disables distance culling")]
        public float m_LoadDistance = 0f;
        [Min(0)] public float m_UnloadDistanceMargin = 10f;
        public bool m_ShadowAware = true;
        public bool m_LogStreaming;

        public bool isReady { get; private set; }
        public string manifestError { get; private set; }
        public long residentSplats { get; private set; }
        public int activeChunkCount { get; private set; }
        public int totalChunkCount => m_Chunks.Length;
        public int budget => Mathf.Max(0, m_SplatBudget);

        // TinyJSON populates these properties by reflection without running constructors.
        sealed class Manifest
        {
            [Preserve] public int version { get; set; }
            [Preserve] public ChunkData[] chunks { get; set; }
        }

        sealed class ChunkData
        {
            [Preserve] public object name { get; set; }
            [Preserve] public float[] boundsMin { get; set; }
            [Preserve] public float[] boundsMax { get; set; }
            [Preserve] public Lod[] lods { get; set; }
        }

        sealed class Lod
        {
            [Preserve] public string source { get; set; }
            [Preserve] public int splatCount { get; set; }
            float? m_MaxDistance;
            [Preserve] public float maxDistance
            {
                get => m_MaxDistance ?? float.PositiveInfinity;
                set => m_MaxDistance = float.IsFinite(value) && value >= 0 ? value
                    : throw new FormatException("maxDistance must be finite and non-negative");
            }

            internal int actualCount;
            internal bool warned;
        }

        sealed class Chunk : IComparable<Chunk>
        {
            internal string name;
            internal Bounds bounds;
            internal Lod[] lods;
            internal float distance;
            internal bool visible;
            internal int selected = -1, active = -1;
            internal GaussianSplatRenderer renderer;

            public int CompareTo(Chunk other)
            {
                int order = other.visible.CompareTo(visible);
                if (order == 0) order = distance.CompareTo(other.distance);
                return order != 0 ? order : string.CompareOrdinal(name, other.name);
            }
        }

        Chunk[] m_Chunks = Array.Empty<Chunk>();
        readonly List<Chunk> m_Candidates = new();
        readonly Plane[] m_Planes = new Plane[6];
        readonly List<(Vector3 position, float range)> m_LocalLights = new();
        UnityWebRequest m_Request;
        double m_NextUpdate;

        void OnEnable() => ReloadManifest();
        void OnDisable() => Clear();
        void OnDestroy() => Clear();

        void Clear()
        {
            StopAllCoroutines();
            if (m_Request != null)
            {
                m_Request.Abort();
                m_Request.Dispose();
                m_Request = null;
            }
            foreach (var chunk in m_Chunks)
                if (chunk.renderer)
                {
                    chunk.renderer.gameObject.SetActive(false);
                    Destroy(chunk.renderer.gameObject);
                }
            m_Chunks = Array.Empty<Chunk>();
            m_Candidates.Clear();
            m_LocalLights.Clear();
            isReady = false;
            manifestError = null;
            residentSplats = activeChunkCount = 0;
        }

        public void ReloadManifest()
        {
            Clear();
            if (!Application.isPlaying || !isActiveAndEnabled) return;
            try
            {
                if (string.IsNullOrWhiteSpace(m_ManifestPath))
                    throw new ArgumentException("Choose a streaming manifest path or URL");
                string path = m_ManifestPath;
                if (!GaussianSplatPaths.IsUrl(path))
                {
                    path = GaussianSplatPaths.ToForwardSlashes(path);
                    if (!Path.IsPathRooted(path))
                    {
                        string streaming = GaussianSplatPaths.Combine(Application.streamingAssetsPath, path);
                        if (GaussianSplatPaths.IsUrl(streaming) || File.Exists(streaming)) path = streaming;
                    }
                }
                if (GaussianSplatPaths.IsUrl(path))
                {
                    m_Request = UnityWebRequest.Get(path);
                    StartCoroutine(ReadManifest(m_Request.SendWebRequest()));
                }
                else
                    ParseManifest(File.ReadAllText(path));
            }
            catch (Exception e) { Fail(e); }
        }

        IEnumerator ReadManifest(UnityWebRequestAsyncOperation operation)
        {
            yield return operation;
            try
            {
                if (m_Request.result != UnityWebRequest.Result.Success)
                    throw new IOException(m_Request.error);
                string json = m_Request.downloadHandler.text;
                m_Request.Dispose();
                m_Request = null;
                ParseManifest(json);
            }
            catch (Exception e) { Fail(e); }
        }

        void Fail(Exception error)
        {
            Clear();
            manifestError = $"Streaming manifest '{m_ManifestPath}': {error.GetBaseException().Message}";
            Debug.LogWarning(manifestError, this);
        }

        static Vector3 ReadBounds(float[] values, string field)
        {
            if (values == null || values.Length != 3 || !float.IsFinite(values[0]) ||
                !float.IsFinite(values[1]) || !float.IsFinite(values[2]))
                throw new FormatException($"{field} requires three finite coordinates");
            return new Vector3(values[0], values[1], values[2]);
        }

        void ParseManifest(string json)
        {
            var manifest = json.TrimStart('\uFEFF').FromJson<Manifest>();
            if (manifest == null || manifest.version != 1)
                throw new FormatException("Expected a JSON object with version 1");
            if (manifest.chunks == null || manifest.chunks.Length == 0)
                throw new FormatException("Expected a non-empty chunks array");

            var names = new HashSet<string>(StringComparer.Ordinal);
            var chunks = new Chunk[manifest.chunks.Length];
            for (int i = 0; i < chunks.Length; ++i)
            {
                var data = manifest.chunks[i];
                if (data?.name is not string label || string.IsNullOrWhiteSpace(label) || !names.Add(label))
                    throw new FormatException($"chunks[{i}] needs a unique non-empty name");
                var min = ReadBounds(data.boundsMin, label + ".boundsMin");
                var max = ReadBounds(data.boundsMax, label + ".boundsMax");
                var size = max - min;
                if (size.x < 0 || size.y < 0 || size.z < 0 || !float.IsFinite(size.x) ||
                    !float.IsFinite(size.y) || !float.IsFinite(size.z))
                    throw new FormatException($"{label}: invalid boundsMin/boundsMax range");
                if (data.lods == null || data.lods.Length == 0)
                    throw new FormatException($"{label}: expected a non-empty lods array");
                for (int j = 0; j < data.lods.Length; ++j)
                {
                    var lod = data.lods[j];
                    if (lod == null || lod.splatCount <= 0)
                        throw new FormatException($"{label}.lods[{j}] requires a positive integer splatCount");
                    // Validate extension/URL but let each renderer resolve the original source at load time.
                    try { GaussianSplatReader.ResolvePath(Application.streamingAssetsPath, lod.source); }
                    catch (Exception e) { throw new FormatException($"{label}.lods[{j}].source: {e.Message}"); }
                }
                chunks[i] = new Chunk { name = label, bounds = new Bounds(min + size * 0.5f, size), lods = data.lods };
            }
            m_Chunks = chunks;
            m_Candidates.Capacity = Mathf.Max(m_Candidates.Capacity, chunks.Length);
            m_NextUpdate = 0;
            isReady = true;
            if (m_LogStreaming) Debug.Log($"Streaming manifest ready: {chunks.Length} chunks", this);
        }

        static Bounds WorldBounds(Matrix4x4 matrix, Bounds local)
        {
            // Absolute matrix rows preserve a conservative AABB under rotation, shear and negative scale.
            var e = local.extents;
            var size = Vector3.zero;
            for (int i = 0; i < 3; ++i)
                size[i] = 2 * (Mathf.Abs(matrix[i, 0]) * e.x + Mathf.Abs(matrix[i, 1]) * e.y + Mathf.Abs(matrix[i, 2]) * e.z);
            return new Bounds(matrix.MultiplyPoint3x4(local.center), size);
        }

        bool GatherLights()
        {
            m_LocalLights.Clear();
            if (!m_ShadowAware) return false;
            // One scene query per planning interval, not per frame or chunk. Spots use a conservative sphere.
            foreach (var light in FindObjectsByType<Light>(FindObjectsSortMode.None))
            {
                if (!light.isActiveAndEnabled || light.shadows == LightShadows.None || light.intensity <= 0) continue;
                if (light.type == LightType.Directional) return true;
                if (light.type == LightType.Point || light.type == LightType.Spot)
                    m_LocalLights.Add((light.transform.position, light.range));
            }
            return false;
        }

        bool InLightRange(Bounds bounds, float margin)
        {
            foreach (var light in m_LocalLights)
            {
                float range = light.range + margin;
                if (bounds.SqrDistance(light.position) <= range * range) return true;
            }
            return false;
        }

        void Update()
        {
            if (!isReady || Time.unscaledTimeAsDouble < m_NextUpdate) return;
            m_NextUpdate = Time.unscaledTimeAsDouble + 0.25;
            var camera = m_Camera ? m_Camera : Camera.main;
            m_Candidates.Clear();
            foreach (var chunk in m_Chunks)
            {
                chunk.selected = -1;
                if (chunk.active < 0 || !chunk.renderer) continue;
                var lod = chunk.lods[chunk.active];
                if (chunk.renderer.splatCount > 0) lod.actualCount = chunk.renderer.splatCount;
                if (!lod.warned && !string.IsNullOrEmpty(chunk.renderer.loadError))
                {
                    lod.warned = true;
                    Debug.LogWarning($"Streaming {chunk.renderer.name}: {chunk.renderer.loadError}", this);
                }
            }
            if (camera && budget > 0)
            {
                GeometryUtility.CalculateFrustumPlanes(camera, m_Planes);
                var position = camera.transform.position;
                var matrix = transform.localToWorldMatrix;
                bool directional = GatherLights();
                foreach (var chunk in m_Chunks)
                {
                    var bounds = WorldBounds(matrix, chunk.bounds);
                    float margin = chunk.active >= 0 ? Mathf.Max(0, m_UnloadDistanceMargin) : 0;
                    chunk.distance = Mathf.Sqrt(bounds.SqrDistance(position));
                    if (m_LoadDistance > 0 && chunk.distance > m_LoadDistance + margin) continue;
                    chunk.visible = GeometryUtility.TestPlanesAABB(m_Planes, bounds);
                    if (chunk.visible || directional || InLightRange(bounds, margin)) m_Candidates.Add(chunk);
                }
                SelectLods();
            }
            ApplySelection();
        }

        void SelectLods()
        {
            // Visible first, then shadow-only; nearest first within each group. Remember measured
            // counts across evictions so an underestimated LOD doesn't repeatedly load and unload.
            m_Candidates.Sort();
            int remaining = budget;
            foreach (var chunk in m_Candidates)
            {
                for (int i = 0; i < chunk.lods.Length; ++i)
                {
                    var lod = chunk.lods[i];
                    int cost = Mathf.Max(lod.splatCount, lod.actualCount);
                    // First distance-eligible LOD that fits; try coarser levels before skipping.
                    if (chunk.distance > lod.maxDistance || cost > remaining) continue;
                    remaining -= cost;
                    chunk.selected = i;
                    break;
                }
            }
        }

        void ApplySelection()
        {
            // Disable outgoing renderers first to release buffers and cancel loads. No cross-fade:
            // a switched chunk can be absent until its new source finishes loading.
            foreach (var chunk in m_Chunks)
            {
                if (chunk.active < 0 || chunk.active == chunk.selected) continue;
                if (chunk.renderer) chunk.renderer.gameObject.SetActive(false);
                if (m_LogStreaming) Debug.Log($"Unloading {chunk.name}_lod{chunk.active}", this);
                chunk.active = -1;
            }

            residentSplats = activeChunkCount = 0;
            foreach (var chunk in m_Candidates)
            {
                if (chunk.selected < 0) continue;
                var lod = chunk.lods[chunk.selected];
                if (!chunk.renderer)
                {
                    var child = new GameObject { layer = gameObject.layer };
                    child.SetActive(false);
                    child.transform.SetParent(transform, false);
                    chunk.renderer = child.AddComponent<GaussianSplatRenderer>();
                    chunk.active = -1;
                }
                if (chunk.active != chunk.selected)
                {
                    chunk.active = chunk.selected;
                    chunk.renderer.name = $"{chunk.name}_lod{chunk.active}";
                    chunk.renderer.m_SourcePath = lod.source;
                    chunk.renderer.m_SHOrder = 3;
                    chunk.renderer.gameObject.SetActive(true);
                    if (m_LogStreaming) Debug.Log($"Loading {chunk.renderer.name}", this);
                }
                ++activeChunkCount;
                // Loading and failed children continue to reserve their estimates until deactivated.
                residentSplats += chunk.renderer.splatCount > 0 ? chunk.renderer.splatCount : lod.splatCount;
            }
        }
    }
}
