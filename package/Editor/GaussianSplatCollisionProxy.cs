// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GaussianSplatting.Editor
{
    internal static class GaussianSplatCollisionProxy
    {
        const string ActionName = "Create Collision Proxy";

        [MenuItem("Tools/Gaussian Splats/Create Collision Proxy")]
        static void CreateSelected()
        {
#if ENABLE_PHYSICS
            try
            {
                if (Selection.gameObjects.Length != 1 || !Selection.activeGameObject ||
                    !Selection.activeGameObject.TryGetComponent(out GaussianSplatRenderer scan))
                    throw new InvalidOperationException("Select one scene object with a loaded PLY or SPZ GaussianSplatRenderer.");
                EditorUtility.DisplayProgressBar(ActionName, "Reading splats and merging exposed voxel faces...", 0.5f);
                var collider = Create(scan, out var grid);
                Selection.activeGameObject = collider.gameObject;
                Debug.Log($"Created '{collider.name}': {grid.Statistics(scan.splatCount)}. " +
                          $"Mesh: {AssetDatabase.GetAssetPath(collider.sharedMesh)}. " +
                          "Save the scene to keep the proxy. Undo removes the object but keeps the mesh asset for Redo.", collider);
            }
            catch (Exception e) { Debug.LogError($"{ActionName}: {e.Message}"); }
            finally { EditorUtility.ClearProgressBar(); }
#else
            Debug.LogError($"{ActionName} requires the Unity Physics module (com.unity.modules.physics).");
#endif
        }

#if ENABLE_PHYSICS
        const float MinOpacity = 0.25f;

        internal static bool IsSupported(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (GaussianSplatPaths.IsUrl(path)) path = new Uri(path).AbsolutePath;
            return path.EndsWith(".ply", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".spz", StringComparison.OrdinalIgnoreCase);
        }

        internal static MeshCollider Create(GaussianSplatRenderer scan, out Grid grid, string folder = "Assets")
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode || !scan || !scan.isActiveAndEnabled ||
                EditorUtility.IsPersistent(scan) || EditorSceneManager.IsPreviewSceneObject(scan) || !scan.gameObject.scene.isLoaded)
                throw new InvalidOperationException("Choose an active scene renderer in Edit Mode.");
            if (!IsSupported(scan.m_SourcePath) || scan.isLoading || !string.IsNullOrEmpty(scan.loadError) || !scan.HasValidRenderSetup)
                throw new InvalidOperationException("Load a PLY or SPZ and wait for the renderer to finish loading.");
            float determinant = scan.transform.localToWorldMatrix.determinant;
            if (!float.IsFinite(determinant) || determinant == 0)
                throw new InvalidOperationException("The scan transform must be finite with nonzero scale.");

            var result = new Grid(scan.transform.position);
            scan.EditorReadSplats(scan.EditorSourceRevision, MinOpacity, (world, _, opacity, _) => result.Add(world, opacity));
            result.Triangulate();
            grid = result;
            return Save(scan, grid, folder);
        }

        static MeshCollider Save(GaussianSplatRenderer scan, Grid grid, string folder)
        {
            // GenerateUniqueAssetPath consults the asset database; guard unimported files as well.
            string path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/Gaussian Splat Collision.asset");
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) || !AssetDatabase.IsValidFolder(folder))
                throw new IOException("Choose a valid Assets folder for the collision mesh.");
            string file = Path.Combine(Application.dataPath, path.Substring("Assets/".Length));
            if (File.Exists(file) || File.Exists(file + ".meta") || Directory.Exists(file) || AssetDatabase.LoadMainAssetAtPath(path))
                throw new IOException($"Refusing to overwrite {path}.");

            GameObject proxy = null;
            var mesh = new Mesh();
            try
            {
                mesh.name = Path.GetFileNameWithoutExtension(path);
                mesh.indexFormat = grid.Vertices.Count >= 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
                mesh.SetVertices(grid.Vertices);
                mesh.SetTriangles(grid.Triangles, 0, true);
                AssetDatabase.CreateAsset(mesh, path);
                AssetDatabase.SaveAssetIfDirty(mesh);
                if (!File.Exists(file) || AssetDatabase.LoadAssetAtPath<Mesh>(path) != mesh)
                    throw new IOException($"Could not persist the collision mesh at {path}.");

                proxy = new GameObject(scan.name + " Collision");
                if (proxy.scene != scan.gameObject.scene) SceneManager.MoveGameObjectToScene(proxy, scan.gameObject.scene);
                proxy.transform.position = grid.Origin;
                proxy.isStatic = true;
                var collider = proxy.AddComponent<MeshCollider>();
                collider.convex = false;
                collider.sharedMesh = mesh;
                Physics.SyncTransforms();
                if (collider.sharedMesh != mesh || !(collider.bounds.size.sqrMagnitude > 0))
                    throw new InvalidOperationException("Physics could not cook the collision mesh.");

                // Register the finished hierarchy as a single operation. Keep the asset alive for Redo.
                Undo.IncrementCurrentGroup();
                Undo.RegisterCreatedObjectUndo(proxy, ActionName);
                EditorSceneManager.MarkSceneDirty(proxy.scene);
                return collider;
            }
            catch
            {
                if (proxy) Object.DestroyImmediate(proxy);
                if (mesh && !AssetDatabase.Contains(mesh)) Object.DestroyImmediate(mesh);
                else if (mesh && AssetDatabase.GetAssetPath(mesh) == path && !AssetDatabase.DeleteAsset(path))
                    Debug.LogError($"Could not remove failed collision asset: {path}");
                throw;
            }
        }

        // EditorReadSplats already applies the entire transform hierarchy. Use world-sized
        // voxels about the scan pivot, and bake to an independent, unscaled scene root.
        internal sealed class Grid
        {
            internal const int MaxCells = 262144, MaxTriangles = 100000;
            const int MinSupport = 3;
            const float MaxCellSize = 4f;
            Dictionary<Vector3Int, int> m_Counts = new();
            readonly Dictionary<Vector3Int, int> m_Corners = new();
            internal readonly List<Vector3> Vertices = new();
            internal readonly List<int> Triangles = new();
            internal readonly Vector3 Origin;
            internal float CellSize { get; private set; } = 0.125f;
            internal int Accepted { get; private set; }
            internal int CellCount => m_Counts.Count;
            internal int Kept { get; private set; }

            internal string Statistics(int input) => $"input={input}, opacity>={MinOpacity}: {Accepted}, " +
                $"voxelSize={CellSize}, cells={CellCount}, supported={Kept}, vertices={Vertices.Count}, triangles={Triangles.Count / 3}";

            internal Grid(Vector3 origin)
            {
                CheckPosition(origin);
                Origin = origin;
            }

            static void CheckPosition(Vector3 p)
            {
                // Keep adjacent grid planes distinct as floats and leave ample integer headroom.
                if (!(Math.Abs(p.x) <= 125000 && Math.Abs(p.y) <= 125000 && Math.Abs(p.z) <= 125000))
                    throw new InvalidOperationException("Non-finite position or scan beyond 125000 world units. Check the transform and scale.");
            }

            internal void Add(Vector3 world, float opacity)
            {
                if (!(opacity >= MinOpacity && opacity <= 1)) return;
                CheckPosition(world);
                var p = world - Origin;
                while (true)
                {
                    var cell = Vector3Int.FloorToInt(p / CellSize);
                    if (m_Counts.TryGetValue(cell, out int count) || CellCount < MaxCells)
                    {
                        m_Counts[cell] = count + 1;
                        ++Accepted;
                        return;
                    }
                    Coarsen();
                }
            }

            // Re-bin counts, not just occupied cells: even rejected noise may support a coarser voxel.
            void Coarsen()
            {
                if (CellSize >= MaxCellSize)
                    throw new InvalidOperationException("Scan exceeds the collision budget even at 4-unit voxels. Use a smaller scan or scale.");
                var merged = new Dictionary<Vector3Int, int>(CellCount);
                foreach (var pair in m_Counts)
                {
                    var p = pair.Key;
                    // Arithmetic shift is floor division, including for negative odd coordinates.
                    var parent = new Vector3Int(p.x >> 1, p.y >> 1, p.z >> 1);
                    merged.TryGetValue(parent, out int count);
                    merged[parent] = count + pair.Value;
                }
                m_Counts = merged;
                CellSize *= 2;
            }

            bool Occupied(Vector3Int cell) => m_Counts.TryGetValue(cell, out int count) && count >= MinSupport;

            internal void Triangulate()
            {
                var cells = new List<Vector3Int>(CellCount);
                var faces = new HashSet<Vector3Int>();
                while (true)
                {
                    cells.Clear();
                    foreach (var pair in m_Counts)
                        if (pair.Value >= MinSupport) cells.Add(pair.Key);
                    Kept = cells.Count;
                    if (Kept == 0)
                        throw new InvalidOperationException("No solid voxels. Each needs three splats with opacity at least 0.25.");
                    cells.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) :
                        a.y != b.y ? a.y.CompareTo(b.y) : a.z.CompareTo(b.z));
                    Vertices.Clear();
                    Triangles.Clear();
                    m_Corners.Clear();
                    if (EmitSurface(cells, faces)) return;
                    Coarsen();
                }
            }

            bool EmitSurface(List<Vector3Int> cells, HashSet<Vector3Int> faces)
            {
                var axes = new[] { Vector3Int.right, Vector3Int.up, new Vector3Int(0, 0, 1) };
                for (int side = 0; side < 6; ++side)
                {
                    int axis = side / 2;
                    bool positive = side % 2 == 0;
                    var normal = positive ? axes[axis] : -axes[axis];
                    var u = axes[(axis + 1) % 3];
                    var v = axes[(axis + 2) % 3];
                    if (!positive) (u, v) = (v, u); // Cross(u,v) points out of the solid.
                    faces.Clear();
                    foreach (var p in cells)
                        if (!Occupied(p + normal)) faces.Add(p);

                    // Greedily consume coplanar rectangles in sorted order. Limit runs to avoid
                    // extremely long, thin triangles when cooking large walls and floors.
                    const int maxRun = 64;
                    foreach (var p in cells)
                    {
                        if (!faces.Contains(p)) continue;
                        if (Triangles.Count >= MaxTriangles * 3) return false;
                        int width = 1, height = 1;
                        while (width < maxRun && faces.Contains(p + u * width)) ++width;
                        while (height < maxRun)
                        {
                            int x = 0;
                            while (x < width && faces.Contains(p + v * height + u * x)) ++x;
                            if (x < width) break;
                            ++height;
                        }
                        for (int y = 0; y < height; ++y)
                            for (int x = 0; x < width; ++x) faces.Remove(p + v * y + u * x);
                        var corner = positive ? p + normal : p;
                        int a = Vertex(corner), b = Vertex(corner + u * width);
                        int c = Vertex(corner + u * width + v * height), d = Vertex(corner + v * height);
                        Triangles.Add(a); Triangles.Add(b); Triangles.Add(c);
                        Triangles.Add(a); Triangles.Add(c); Triangles.Add(d);
                    }
                }
                return true;
            }

            int Vertex(Vector3Int corner)
            {
                if (m_Corners.TryGetValue(corner, out int index)) return index;
                index = Vertices.Count;
                Vertices.Add((Vector3)corner * CellSize);
                m_Corners.Add(corner, index);
                return index;
            }
        }
#endif
    }
}
