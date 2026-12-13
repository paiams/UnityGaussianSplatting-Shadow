// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using GaussianSplatting.Editor;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GaussianSplatting.IndoorWalk.Editor
{
    // Editor only. SplatTransform runs outside Unity. The saved scene contains ordinary BoxColliders.
    public static class IndoorObstacles
    {
        const string Menu = "Tools/Gaussian Splats/Indoor Walk/";
        const string Group = "Scan obstacles (SplatTransform)";
        const float Voxel = 0.04f;
        const float Cell = 4 * Voxel;

        [MenuItem(Menu + "Fit Walkable Floor")]
        static void Floor() => Run(walker =>
        {
            var floor = FitFloor(walker);
            Debug.Log("Created a walkable floor. Inspect its extent and seal open exits before playing. Keep the walker selected for Copy Voxel Command.", floor);
        });

        [MenuItem(Menu + "Copy Voxel Command")]
        static void Copy() => Run(walker =>
        {
            GUIUtility.systemCopyBuffer = Command(walker, out _);
            Debug.Log("Copied the SplatTransform command. Run it in PowerShell, then choose Import Obstacle Boxes with the same walker selected.", walker);
        });

        [MenuItem(Menu + "Import Obstacle Boxes")]
        static void Import() => Run(walker =>
        {
            Command(walker, out var path);
            Selection.activeGameObject = Bake(walker, path);
        });

        static void Run(Action<IndoorWalker> action)
        {
            try
            {
                var walker = Selection.activeGameObject ? Selection.activeGameObject.GetComponent<IndoorWalker>() : null;
                if (!walker || EditorApplication.isPlayingOrWillChangePlaymode || !walker.gameObject.scene.IsValid())
                    throw new InvalidOperationException("Select the Indoor Walker parent in an open scene in Edit Mode.");
                action(walker);
            }
            catch (Exception ex) { Debug.LogError("Indoor Walk: " + ex.Message); }
        }

        static string Quote(string path)
        {
            if (path.IndexOfAny(new[] { '\r', '\n', '\u2018', '\u2019', '\u201a', '\u201b' }) >= 0)
                throw new ArgumentException("Use a single-line path without typographic quotes.");
            return "'" + path.Replace("'", "''") + "'";
        }

        static int CollisionLayer(IndoorWalker walker, bool floor = false)
        {
            var layers = floor ? walker.floorLayers : walker.cameraObstacles;
            uint mask = (uint)layers.value;
            if (mask == 0 || (mask & (mask - 1)) != 0 || (walker.cameraObstacles.value & walker.floorLayers.value) != 0 ||
                (mask & (1u << walker.gameObject.layer)) != 0)
                throw new InvalidOperationException($"Set {(floor ? "Floor Layers" : "Camera Obstacles")} to one separate layer. Exclude the walker.");
            int layer = 0;
            while ((mask >>= 1) != 0) layer++;
            if (Physics.GetIgnoreLayerCollision(walker.gameObject.layer, layer))
                throw new InvalidOperationException("Enable collision between the walker and the selected layer.");
            return layer;
        }

        internal static BoxCollider FitFloor(IndoorWalker walker)
        {
            const string name = "Walkable floor (scan)";
            int layer = CollisionLayer(walker, true);
            int obstacleLayer = CollisionLayer(walker);
            var scene = walker.gameObject.scene;
            var feet = walker.transform.position;
            Physics.SyncTransforms();
            if (scene.GetRootGameObjects().Any(o => o.name == name) ||
                scene.GetPhysicsScene().Raycast(feet + Vector3.up * 0.35f, Vector3.down, out _, 0.7f,
                    walker.floorLayers, QueryTriggerInteraction.Ignore))
                throw new InvalidOperationException("There is already a floor. Keep it for Copy Voxel Command or remove it before refitting.");

            var body = walker.GetComponent<CharacterController>();
            var pose = GaussianSplatFloor.Estimate(Scan(scene), feet, body.height, body.radius, out var extent);
            var floor = new GameObject(name) { layer = layer };
            SceneManager.MoveGameObjectToScene(floor, scene);
            floor.transform.SetPositionAndRotation(pose.position, pose.rotation);
            var collider = floor.AddComponent<BoxCollider>();
            collider.size = new Vector3(extent.x, 0.2f, extent.y);
            collider.center = Vector3.down * 0.1f;

            // A cropped scan can leave an open exit even while the capsule is still touching the floor.
            var edges = new GameObject("Walk area limits") { layer = obstacleLayer };
            edges.transform.SetParent(floor.transform, false);
            for (int i = 0; i < 4; ++i)
            {
                int axis = i < 2 ? 0 : 2;
                var wall = edges.AddComponent<BoxCollider>();
                var span = new Vector3(extent.x, body.height * 2, extent.y);
                var offset = Vector3.up * (body.height - 0.1f);
                offset[axis] = (i % 2 == 0 ? -1 : 1) * (span[axis] * 0.5f + 0.05f);
                span[axis] = 0.1f;
                wall.center = offset;
                wall.size = span;
            }

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.RegisterCreatedObjectUndo(floor, "Fit walkable floor");
            Undo.RecordObject(walker.transform, "Place walker on floor");
            Vector3 up = pose.rotation * Vector3.up;
            walker.transform.position += Vector3.up * (Vector3.Dot(up, pose.position - feet) / up.y);
            PrefabUtility.RecordPrefabInstancePropertyModifications(walker.transform);
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(group);
            EditorSceneManager.MarkSceneDirty(scene);
            return collider;
        }

        static GaussianSplatRenderer Scan(Scene scene)
        {
            var scans = scene.GetRootGameObjects().SelectMany(o => o.GetComponentsInChildren<GaussianSplatRenderer>())
                .Where(s => s.isActiveAndEnabled).ToArray();
            if (scans.Length != 1) throw new InvalidOperationException("Keep one active scan in the walker's scene.");
            return scans[0];
        }

        // PlayCanvas first rotates the PLY 180 degrees about Z. Mirror world Z on the way
        // back for reflected scans, so the remaining basis is a proper rotation (Rz Ry Rx).
        static Vector3 Rotation(Matrix4x4 m, out float scale)
        {
            m = Matrix4x4.Scale(new Vector3(1, 1, m.determinant < 0 ? -1 : 1)) * m *
                Matrix4x4.Scale(new Vector3(-1, -1, 1));
            Vector3 x = m.GetColumn(0), y = m.GetColumn(1), z = m.GetColumn(2);
            scale = x.magnitude;
            if (!(scale > 1e-6f) || Mathf.Abs(y.magnitude / scale - 1) > 1e-4f ||
                (Vector3.Cross(x, y) / scale - z).magnitude > scale * 1e-4f || Mathf.Abs(Vector3.Dot(x, y)) > scale * scale * 1e-4f)
                throw new InvalidOperationException("Align the scan with a uniform, nonzero scale and no shear.");
            float horiz = Mathf.Sqrt(x.x * x.x + x.y * x.y);
            bool pole = horiz < scale * 1e-6f;
            return Mathf.Rad2Deg * new Vector3(pole ? 0 : Mathf.Atan2(y.z, z.z), Mathf.Atan2(-x.z, horiz),
                pole ? Mathf.Atan2(-y.x, y.y) : Mathf.Atan2(x.y, x.x));
        }

        static string XYZ(Vector3 v) => FormattableString.Invariant($"{v.x:G9},{v.y:G9},{v.z:G9}");

        internal static string Command(IndoorWalker walker, out string output)
        {
            CollisionLayer(walker);
            var scene = walker.gameObject.scene;
            var scan = Scan(scene);
            var file = GaussianSplatReader.ResolvePath(Application.streamingAssetsPath, scan.m_SourcePath);
            if (GaussianSplatPaths.IsUrl(file) || !File.Exists(file) || !file.EndsWith(".ply", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a local Gaussian PLY on the scan renderer.");
            file = Path.GetFullPath(file);
            var matrix = scan.transform.localToWorldMatrix;
            var angles = Rotation(matrix, out float scale);
            Vector3 ToPC(Vector3 v) => new Vector3(v.x, v.y, matrix.determinant < 0 ? -v.z : v.z);
            var center = ToPC(walker.transform.position);
            float height = walker.GetComponent<CharacterController>().height;
            Physics.SyncTransforms();
            if (!scene.GetPhysicsScene().Raycast(walker.transform.position + Vector3.up * 0.3f, Vector3.down,
                out var hit, 0.6f, walker.floorLayers, QueryTriggerInteraction.Ignore))
                throw new InvalidOperationException("Place the walker on a floor collider included in Floor Layers.");
            var bounds = hit.collider.bounds;
            var min = ToPC(bounds.center) - bounds.extents - Vector3.one * 0.3f;
            var max = ToPC(bounds.center) + bounds.extents + Vector3.one * 0.3f;
            min.y = center.y - 0.65f;
            max.y = center.y + 2.2f * height;
            var seed = center + Vector3.up * (0.6f * height);
            // Do not invalidate a 4 cm grid on sub-millimetre changes to the capsule or collider bounds.
            string GridPoint(Vector3 v) => FormattableString.Invariant($"{v.x:F4},{v.y:F4},{v.z:F4}");
            string args = $"{Quote(file)} --scale={scale.ToString("G9", CultureInfo.InvariantCulture)} --rotate={XYZ(angles)} " +
                $"--translate={XYZ(ToPC(scan.transform.position))} --filter-box={GridPoint(min)},{GridPoint(max)} --seed-pos={GridPoint(seed)}";
            const string tool = "npx --ignore-scripts @playcanvas/splat-transform@3.13.1 -w";
            const string settings = "--voxel-size=0.04 --voxel-opacity=0.16 --voxel-external-fill=1.6 --voxel-carve=1.4,0.15";
            var key = Hash128.Compute($"{tool} {args} {settings} {matrix.determinant < 0} {File.GetLastWriteTimeUtc(file).Ticks}");
            output = Path.GetFullPath($"Library/IndoorWalk-{key}.voxel.json");
            return $"{tool} {args} {Quote(output)} {settings}";
        }

        [Serializable] class Limits { public float[] min = null, max = null; }
        [Serializable] class Grid
        {
            public string version = null;
            public int leafSize = 0, treeDepth = 0, nodeCount = 0, leafDataCount = 0;
            public float voxelResolution = 0;
            public Limits gridBounds = null;
        }

        // https://developer.playcanvas.com/user-manual/splat-transform/voxel-format/
        static int Occupancy(Grid grid, uint[] words, int x, int y, int z)
        {
            int index = 0;
            for (int bit = grid.treeDepth - 1; bit >= 0; --bit)
            {
                uint word = words[index], mask = word >> 24;
                if (word == 0xff000000) return 16;
                int child = (x >> bit & 1) | ((y >> (bit + 2) & 1) << 1) | ((z >> bit & 1) << 2);
                uint flag = 1u << child;
                if (mask == 0) throw new InvalidDataException("Invalid interior node.");
                if ((mask & flag) == 0) return 0;
                int next = (int)(word & 0xffffff);
                for (uint lower = mask & (flag - 1); lower != 0; lower &= lower - 1) next++;
                if (next <= index || next >= grid.nodeCount) throw new InvalidDataException("Invalid child offset.");
                index = next;
            }
            uint leaf = words[index];
            if (leaf == 0xff000000) return 16;
            if (leaf >= grid.leafDataCount / 2) throw new InvalidDataException("Invalid leaf offset.");
            int pair = grid.nodeCount + 2 * (int)leaf, count = 0;
            ulong bits = words[pair] | ((ulong)words[pair + 1] << 32);
            for (ulong row = (bits >> ((y & 3) * 4)) & 0x000f000f000f000fUL; row != 0; row &= row - 1) count++;
            return count;
        }

        // Batch check for the sparse traversal and both 32-bit halves of a mixed leaf.
        public static void CheckVoxelBoxes()
        {
            var grid = new Grid { treeDepth = 1, nodeCount = 3, leafDataCount = 2 };
            uint[] words = { 0x81000001, 0xff000000, 0, 0x00010003, 0x000f0001 };
            if (Occupancy(grid, words, 0, 0, 0) != 16 || Occupancy(grid, words, 1, 0, 0) != 0 ||
                Occupancy(grid, words, 1, 4, 1) != 8 || Occupancy(grid, words, 1, 5, 1) != 0)
                throw new InvalidOperationException("Unexpected SplatTransform leaf occupancy.");
            words[2] = 1;
            try { Occupancy(grid, words, 1, 4, 1); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Invalid mixed leaf was accepted.");
        }

        // shortcut: single, nearly level storey. Split floors before baking multi-storey scans.
        static List<Bounds> Boxes(string path, Vector3 origin, float radius, bool mirror)
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 65536)
                throw new InvalidDataException("Run Copy Voxel Command first. Recopy it if the scan, floor or start changed.");
            var g = JsonUtility.FromJson<Grid>(File.ReadAllText(path));
            if (g == null || g.version != "1.1" || g.leafSize != 4 || g.voxelResolution != Voxel ||
                g.treeDepth < 1 || g.treeDepth > 16 || g.nodeCount < 1 || g.leafDataCount < 0 || (g.leafDataCount & 1) != 0 ||
                (long)g.nodeCount + g.leafDataCount > 16000000 || g.gridBounds?.min?.Length != 3 || g.gridBounds.max?.Length != 3)
                throw new InvalidDataException("Invalid or unsupported SplatTransform voxel header.");
            int Size(int axis)
            {
                float blocks = (g.gridBounds.max[axis] - g.gridBounds.min[axis]) / Cell;
                if (!(blocks >= 1 && blocks <= (1 << g.treeDepth) + 0.001f && Mathf.Abs(blocks - Mathf.Round(blocks)) < 0.001f))
                    throw new InvalidDataException("Invalid grid bounds.");
                return Mathf.RoundToInt(blocks);
            }
            int nx = Size(0), ny = Size(1), nz = Size(2);
            if ((long)nx * nz > 1000000) throw new InvalidDataException("Split this scan into smaller rooms.");
            string bin = Path.ChangeExtension(path, "bin");
            int n = g.nodeCount + g.leafDataCount;
            if (!BitConverter.IsLittleEndian || new FileInfo(bin).Length != 4L * n)
                throw new InvalidDataException("Expected the matching little-endian .voxel.bin.");
            var words = new uint[n];
            Buffer.BlockCopy(File.ReadAllBytes(bin), 0, words, 0, 4 * n);
            var min = g.gridBounds.min;
            float startZ = mirror ? -origin.z : origin.z;
            if (origin.x < min[0] || origin.x >= g.gridBounds.max[0] || startZ < min[2] || startZ >= g.gridBounds.max[2])
                throw new InvalidDataException("Start outside voxel bounds. Check the scan alignment.");
            var cells = new byte[nx, nz];
            // Sample above the floor at seat, table, counter and head height (metres).
            float[] heights = { 0.32f, 0.68f, 1.10f, 1.65f };
            float[] tops = { 0, 0.50f, 0.88f, 1.27f, 3.0f };
            for (int i = 0; i < heights.Length; ++i)
            {
                int y = Mathf.FloorToInt((origin.y + heights[i] - min[1]) / Voxel);
                if (y < 0 || y >= ny * 4) throw new InvalidDataException("Floor is outside the voxel volume.");
                for (int x = 0; x < nx; ++x)
                    for (int z = 0; z < nz; ++z)
                        // Keep thin legs near the floor. Demand more coverage higher up to reject floaters.
                        if (Occupancy(g, words, x, y, z) >= (i == 0 ? 3 : 8)) cells[x, z] = (byte)(i + 1);
            }

            // A one-cell skirting along a straight wall can catch the capsule during a diagonal slide.
            for (int x = 1; x < nx - 1; ++x)
            for (int z = 1; z < nz - 1; ++z)
            {
                if (cells[x, z] != 1) continue;
                bool Wall(int dx, int dz) => cells[x + dx, z + dz] == 4 &&
                    cells[x + dx - dz, z + dz - dx] == 4 && cells[x + dx + dz, z + dz + dx] == 4;
                if (Wall(1, 0) || Wall(-1, 0) || Wall(0, 1) || Wall(0, -1)) cells[x, z] = 0;
            }

            var boxes = new List<Bounds>();
            for (int z = 0; z < nz; ++z)
            for (int x = 0; x < nx; ++x)
            {
                byte level = cells[x, z];
                if (level == 0) continue;
                int end = x + 1, back = z + 1;
                while (end < nx && cells[end, z] == level) end++;
                while (back < nz)
                {
                    int i = x;
                    while (i < end && cells[i, back] == level) i++;
                    if (i < end) break;
                    back++;
                }
                for (int i = x; i < end; ++i)
                    for (int k = z; k < back; ++k) cells[i, k] = 0;
                float h = tops[level];
                var center = new Vector3(min[0] + (end + x) * Cell / 2, origin.y + (h - 0.1f) / 2,
                    (mirror ? -1 : 1) * (min[2] + (back + z) * Cell / 2));
                // Pad each horizontal edge by one voxel to cover gaps left by carving.
                var box = new Bounds(center, new Vector3((end - x) * Cell + 2 * Voxel, h + 0.1f, (back - z) * Cell + 2 * Voxel));
                if (box.SqrDistance(origin) <= radius * radius) throw new InvalidDataException("The start is blocked. Check the scan alignment and floor.");
                boxes.Add(box);
                if (boxes.Count > 2000) throw new InvalidDataException("Too many obstacles. Check the scan scale.");
            }
            if (boxes.Count == 0) throw new InvalidDataException("No obstacles found.");
            return boxes;
        }

        internal static GameObject Bake(IndoorWalker walker, string path)
        {
            int layer = CollisionLayer(walker);
            var scene = walker.gameObject.scene;
            if (scene.GetRootGameObjects().Any(o => o.name == Group))
                throw new InvalidOperationException($"Rename or remove the existing '{Group}' before importing again.");
            var body = walker.GetComponent<CharacterController>();
            var boxes = Boxes(path, walker.transform.position, body.radius, Scan(scene).transform.localToWorldMatrix.determinant < 0);
            var root = new GameObject(Group);
            try
            {
                SceneManager.MoveGameObjectToScene(root, scene);
                foreach (var b in boxes)
                {
                    var obj = new GameObject("Obstacle") { layer = layer };
                    obj.transform.SetParent(root.transform, false);
                    obj.transform.position = b.center;
                    obj.AddComponent<BoxCollider>().size = b.size;
                }
                Undo.RegisterCreatedObjectUndo(root, "Import scan obstacles");
                EditorSceneManager.MarkSceneDirty(scene);
                return root;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(root);
                throw;
            }
        }
    }
}