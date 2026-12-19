// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Text;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Proxy = GaussianSplatting.Editor.GaussianSplatCollisionProxy;

namespace GaussianSplatting.Editor
{
    public static class GaussianSplatCollisionTests
    {
        const string Log = "[CollisionTests]";

        // Use -batchmode with graphics, without -quit. Optionally add -collisionSource <absolute.ply|.spz>.
        public static void RunBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Collision tests require batch mode.");
#if ENABLE_PHYSICS
            new Run().Start();
#else
            Debug.LogError($"{Log} FAIL: the Physics module is required.");
            EditorApplication.Exit(1);
#endif
        }

#if ENABLE_PHYSICS
        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        static void ExpectRejection(Action build)
        {
            try { build(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Invalid collision input was accepted.");
        }

        static void Support(Proxy.Grid grid, Vector3 point)
        {
            for (int i = 0; i < 3; ++i) grid.Add(point, 0.25f);
        }

        // Only value types and managed collections here: this portion can also run outside the editor.
        internal static void CheckGeometry()
        {
            var grid = new Proxy.Grid(Vector3.zero);
            var noise = new Vector3(1, 0, 0);
            grid.Add(noise, 0.249f);
            grid.Add(noise, 1f);
            grid.Add(noise, 1f);
            ExpectRejection(grid.Triangulate);
            ExpectRejection(() => grid.Add(new Vector3(float.NaN, 0, 0), 1f));
            ExpectRejection(() => grid.Add(new Vector3(float.MaxValue, 0, 0), 1f));

            var left = new Vector3(-0.01f, -0.01f, -0.01f);
            var right = new Vector3(0.01f, -0.01f, -0.01f);
            Support(grid, left);
            Support(grid, right);
            grid.Triangulate();
            Require(grid.Accepted == 8 && grid.Kept == 2 && grid.Vertices.Count == 8 && grid.Triangles.Count == 36,
                "Opacity, support, internal faces or coplanar merging failed.");
            Require(grid.Vertices.Contains(new Vector3(-0.125f, -0.125f, -0.125f)) &&
                    grid.Vertices.Contains(new Vector3(0.125f, 0, 0)), "Negative coordinates must floor, not truncate.");
            var center = new Vector3(0, -0.0625f, -0.0625f);
            for (int i = 0; i < grid.Triangles.Count; i += 3)
            {
                var a = grid.Vertices[grid.Triangles[i]];
                var b = grid.Vertices[grid.Triangles[i + 1]];
                var c = grid.Vertices[grid.Triangles[i + 2]];
                Require(Vector3.Dot(Vector3.Cross(b - a, c - a), a - center) > 0, "Degenerate or inward triangle.");
            }
            var reverse = new Proxy.Grid(Vector3.zero);
            Support(reverse, right);
            Support(reverse, left);
            reverse.Triangulate();
            Require(grid.Vertices.SequenceEqual(reverse.Vertices) && grid.Triangles.SequenceEqual(reverse.Triangles),
                "Vertex or triangle order depends on insertion order.");

            var crowded = new Proxy.Grid(Vector3.zero);
            for (int i = 0; i <= Proxy.Grid.MaxCells; ++i)
                crowded.Add(new Vector3(i % 64, i / 64 % 64, i / 4096) * 0.125f, 1f);
            Require(crowded.CellSize == 0.25f && crowded.CellCount <= Proxy.Grid.MaxCells, "Cell cap was not enforced.");
            crowded.Triangulate();
            Require(crowded.Kept > 0, "Coarsening lost support counts.");

            // Each separated cube takes 12 triangles until doubling the cell size makes them neighbours.
            var sparse = new Proxy.Grid(Vector3.zero);
            for (int i = 0; i <= Proxy.Grid.MaxTriangles / 12; ++i)
                Support(sparse, new Vector3(i % 32, i / 32 % 32, i / 1024) * 0.25f);
            sparse.Triangulate();
            Require(sparse.CellSize == 0.25f && sparse.Triangles.Count / 3 <= Proxy.Grid.MaxTriangles &&
                    sparse.Kept == Proxy.Grid.MaxTriangles / 12 + 1, "Triangle cap truncated or dropped geometry.");
        }

        static string SourceArgument()
        {
            string source = null;
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; ++i)
            {
                if (!args[i].StartsWith("-collisionSource", StringComparison.OrdinalIgnoreCase)) continue;
                Require(source == null && args[i].Equals("-collisionSource", StringComparison.OrdinalIgnoreCase) && ++i < args.Length,
                    "Expected one -collisionSource <absolute.ply|.spz>.");
                source = args[i];
                Require(Path.IsPathRooted(source) && (Path.DirectorySeparatorChar != '\\' || Path.GetPathRoot(source).Length >= 3) &&
                        Proxy.IsSupported(source) && File.Exists(source), $"Expected an existing absolute PLY or SPZ path: {source}");
            }
            return source;
        }

        // Exercise the actual async PLY loader, GPU upload, half opacity and world-space readback
        // even when the caller doesn't supply a scan. Three solid splats, three faint, one stray.
        static void WriteFixture(Stream file)
        {
            using var writer = new BinaryWriter(file, Encoding.ASCII, true);
            string header = "ply\nformat binary_little_endian 1.0\nelement vertex 7\n";
            foreach (string field in "x y z scale_0 scale_1 scale_2 rot_1 rot_2 rot_3 rot_0 f_dc_0 f_dc_1 f_dc_2 opacity".Split(' '))
                header += $"property float {field}\n";
            writer.Write(Encoding.ASCII.GetBytes(header + "end_header\n"));
            for (int i = 0; i < 7; ++i)
            {
                float x = i < 3 ? 0.15f + i * 0.002f : i < 6 ? 2f : 3f;
                foreach (float value in new[] { x, 0.02f, -0.14f, -4f, -4f, -4f, 0, 0, 0, 1, 0, 0, 0, i >= 3 && i < 6 ? -10f : 0f })
                    writer.Write(value);
            }
        }

        static void CheckRay(MeshCollider collider, Vector3 point, Vector3 normal, float step)
        {
            Physics.SyncTransforms();
            var ray = new Ray(point + normal * (0.5f * step), -normal);
            Require(collider.Raycast(ray, out var hit, step) && hit.collider == collider &&
                    Vector3.Dot(hit.normal, normal) > 0.99f && Vector3.Distance(point, hit.point) < step * 0.1f,
                $"Proxy raycast missed or hit an unexpected surface at {point}.");
            Debug.Log($"{Log} Raycast hit {hit.point}, normal={hit.normal}, distance={hit.distance}.");
        }

        sealed class Run
        {
            string m_Folder, m_Fixture, m_Source;
            Scene m_Scene;
            GaussianSplatRenderer m_Scan;
            double m_Deadline;

            internal void Start()
            {
                try
                {
                    m_Source = SourceArgument();
                    CheckGeometry();
                    string id = "CollisionTest_" + Guid.NewGuid().ToString("N");
                    string folder = AssetDatabase.GUIDToAssetPath(AssetDatabase.CreateFolder("Assets", id));
                    Require(folder == "Assets/" + id, "Cannot create isolated collision test folder.");
                    m_Folder = folder;
                    string fixture = Path.Combine(Application.temporaryCachePath, id + ".ply");
                    using (var file = new FileStream(fixture, FileMode.CreateNew, FileAccess.Write))
                    {
                        m_Fixture = fixture;
                        WriteFixture(file);
                    }
                    // Batch mode starts with an untitled scene. Unity cannot add a second
                    // untitled scene, or close the last loaded scene without a replacement.
                    m_Scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    Load(m_Fixture);
                    EditorApplication.update += Update;
                    AssemblyReloadEvents.beforeAssemblyReload += Interrupted;
                }
                catch (Exception e) { Finish(e); }
            }

            void Load(string path)
            {
                var go = new GameObject("Collision source");
                if (go.scene != m_Scene) SceneManager.MoveGameObjectToScene(go, m_Scene);
                if (path == m_Fixture)
                {
                    go.transform.SetPositionAndRotation(new Vector3(4, -3, 2), Quaternion.Euler(0, 90, 0));
                    go.transform.localScale = new Vector3(2, 3, 0.5f);
                }
                m_Deadline = EditorApplication.timeSinceStartup + 300;
                m_Scan = go.AddComponent<GaussianSplatRenderer>();
                m_Scan.m_SourcePath = path;
                m_Scan.Reload();
            }

            void Update()
            {
                try
                {
                    if (EditorApplication.timeSinceStartup > m_Deadline) throw new TimeoutException("Scan load exceeded 300 seconds.");
                    Require(m_Scan && m_Scan.isActiveAndEnabled, "Lost test renderer.");
                    Require(string.IsNullOrEmpty(m_Scan.loadError), $"Load failed: {m_Scan.loadError}");
                    if (m_Scan.isLoading) return;
                    string path = m_Scan.m_SourcePath;
                    var matrix = m_Scan.transform.localToWorldMatrix;
                    int revision = m_Scan.EditorSourceRevision;
                    var collider = Proxy.Create(m_Scan, out var grid, m_Folder);
                    Require(m_Scan.EditorSourceRevision == revision && m_Scan.transform.localToWorldMatrix == matrix &&
                            m_Scan.m_SourcePath == path && m_Scan.transform.childCount == 0 && !m_Scan.GetComponent<Collider>(),
                        "Generation modified the scan.");
                    Require(collider && collider.gameObject.scene == m_Scene && collider.gameObject.isStatic &&
                            !collider.transform.parent && !collider.convex && !collider.attachedRigidbody &&
                            collider.sharedMesh && collider.sharedMesh.isReadable && AssetDatabase.Contains(collider.sharedMesh) &&
                            collider.sharedMesh.vertexCount == grid.Vertices.Count && grid.Vertices.Count > 0 &&
                            collider.sharedMesh.GetIndexCount(0) == grid.Triangles.Count && grid.Triangles.Count > 0,
                        "Expected an independent static collider with the saved editable mesh.");
                    Debug.Log($"{Log} Source={path}, {grid.Statistics(m_Scan.splatCount)}");
                    if (path == m_Fixture)
                    {
                        CheckFixture(collider, grid);
                        if (m_Source != null)
                        {
                            Load(m_Source);
                            return;
                        }
                    }
                    else
                    {
                        Require(path == m_Source, "Unexpected real scan.");
                        // The triangle centroid is off the shared diagonal. The adjacent half-cell is empty.
                        var a = grid.Vertices[grid.Triangles[0]];
                        var b = grid.Vertices[grid.Triangles[1]];
                        var c = grid.Vertices[grid.Triangles[2]];
                        CheckRay(collider, grid.Origin + (a + b + c) / 3, Vector3.Cross(b - a, c - a).normalized, grid.CellSize);
                    }
                }
                catch (Exception e) { Finish(e); return; }
                Finish(null);
            }

            void CheckFixture(MeshCollider collider, Proxy.Grid grid)
            {
                Require(m_Scan.splatCount == 7 && grid.Accepted == 4 && grid.Kept == 1 && grid.Triangles.Count == 36,
                    "Unexpected PLY readback or support counts.");
                // Independently known top face after rotation, translation and non-uniform scaling.
                var top = new Vector3(3.92f, -2.875f, 1.7f);
                CheckRay(collider, top, Vector3.up, 0.125f);
                string meshPath = AssetDatabase.GetAssetPath(collider.sharedMesh);
                var second = Proxy.Create(m_Scan, out _, m_Folder);
                string secondPath = AssetDatabase.GetAssetPath(second.sharedMesh);
                Require(secondPath != meshPath, "Regeneration overwrote the first mesh.");
                Undo.PerformUndo();
                Require(!second && collider && m_Scan && m_Scene.rootCount == 2, "Undo did not isolate the latest proxy.");
                Undo.PerformRedo();
                Require(m_Scene.GetRootGameObjects().Any(go => go.TryGetComponent(out MeshCollider copy) &&
                    AssetDatabase.GetAssetPath(copy.sharedMesh) == secondPath), "Redo lost the mesh reference.");
                Undo.PerformUndo();
                Object.DestroyImmediate(m_Scan.gameObject);
                string scenePath = m_Folder + "/Reload.unity";
                Require(EditorSceneManager.SaveScene(m_Scene, scenePath), "Could not save the fixture scene.");
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                m_Scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
                var restored = m_Scene.GetRootGameObjects().Single().GetComponent<MeshCollider>();
                Require(restored && restored.sharedMesh && AssetDatabase.GetAssetPath(restored.sharedMesh) == meshPath,
                    "Saved collision mesh did not survive a scene reload.");
                CheckRay(restored, top, Vector3.up, 0.125f);
            }

            void Interrupted() => Finish(new InvalidOperationException("Assembly reload interrupted the collision test."));

            void Finish(Exception error)
            {
                EditorApplication.update -= Update;
                AssemblyReloadEvents.beforeAssemblyReload -= Interrupted;
                void Cleanup(Action action)
                {
                    try { action(); }
                    catch (Exception e) { error = error == null ? e : new AggregateException(error, e); }
                }
                if (m_Scene.IsValid() && m_Scene.isLoaded)
                    Cleanup(() => EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single));
                if (m_Fixture != null) Cleanup(() => File.Delete(m_Fixture));
                if (m_Folder != null) Cleanup(() => Require(AssetDatabase.DeleteAsset(m_Folder), "Could not remove test assets."));
                if (error == null) Debug.Log($"{Log} PASS");
                else Debug.LogError($"{Log} FAIL: {error}");
                EditorApplication.Exit(error == null ? 0 : 1);
            }
        }
#endif
    }
}
