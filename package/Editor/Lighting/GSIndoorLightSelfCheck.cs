// SPDX-License-Identifier: MIT
using System;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Shadow = GaussianSplatting.Runtime.GaussianSplatShadowRenderer;

namespace GaussianSplatting.Editor
{
    public static class GSIndoorLightSelfCheck
    {
        public static void Run()
        {
            CheckCatcherWeights();
#if ENABLE_PHYSICS
            CheckContactCasters();
#endif
            CheckTwoLights();
            CheckPendantLights();
        }

        static void CheckCatcherWeights()
        {
            var manual = new Shadow.ShadowLightEntry(null) { role = Shadow.ShadowLightRole.ShadowCatcher };
            var light = new GSExtractedLight { Role = manual.role, ShadowStrength = 0.85f };
            var ambient = new SphericalHarmonicsL2();
            ambient[0, 0] = ambient[1, 0] = ambient[2, 0] = 0.25f;
            var entry = GSLightRig.CreateShadowEntry(null, light, ambient);
            foreach (float threshold in new[] { 20f, 100f })
            {
                float units = threshold == 20f ? 100000f : 156.25f;
                var physical = GSLightRig.CreateShadowEntry(null, light, ambient, units);
                if (!Mathf.Approximately(physical.CatcherWeight(Color.white, units), entry.CatcherWeight(Color.white)) ||
                    physical.CatcherWeight(Color.white, threshold) >= physical.CatcherWeight(Color.white, threshold + 1f))
                    throw new InvalidOperationException("Dimming an HDRP catcher must reduce its shadow weight.");
            }
            light.Role = Shadow.ShadowLightRole.DynamicLit;
            var dynamicLit = GSLightRig.CreateShadowEntry(null, light, ambient);
            if (manual.CatcherWeight(Color.white) >= 0f || dynamicLit.catcherAmbientLuminance != 0f ||
                entry.shadowStrength != 0.85f ||
                !Mathf.Approximately(entry.CatcherWeight(Color.white), 4f) ||
                !Mathf.Approximately(entry.CatcherWeight(Color.white * 0.01f), 0.04f) ||
                entry.CatcherWeight(Color.black) != 0f)
                throw new InvalidOperationException("Only extracted catchers should track direct light relative to ambient.");
        }

#if ENABLE_PHYSICS
        static void CheckContactCasters()
        {
            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var root = new GameObject("Contact check");
                SceneManager.MoveGameObjectToScene(root, scene);
                var floor = root.AddComponent<BoxCollider>();
                floor.center = Vector3.down * 0.5f;
                var caster = GameObject.CreatePrimitive(PrimitiveType.Cube);
                caster.transform.SetParent(root.transform, false);
                caster.transform.localScale = new Vector3(0.16f, 0.04f, 0.32f);
                caster.transform.localPosition = Vector3.up * 0.02f;
                caster.GetComponent<Collider>().enabled = false;
                Physics.SyncTransforms();

                var owner = new GameObject("Shadow settings");
                owner.SetActive(false);
                owner.transform.SetParent(root.transform, false);
                var shadows = owner.AddComponent<Shadow>();
                var mesh = caster.GetComponent<MeshRenderer>();
                if (shadows.CollectContacts() != 0)
                    throw new InvalidOperationException("Contacts must be opt-in.");
                shadows.contactShadowCasters = new[] { mesh, mesh };
                if (shadows.CollectContacts() != 1)
                    throw new InvalidOperationException("One supported mesh must produce one contact.");
                var sole = new GameObject("Skinned sole").transform;
                sole.SetParent(root.transform, false);
                sole.localScale = new Vector3(0.11f, 1f, 0.25f);
                sole.localPosition = new Vector3(0.2f, -0.01f, 0f);
                shadows.contactShadowSoles = new[] { sole, null, sole };
                if (shadows.CollectContacts() != 2)
                    throw new InvalidOperationException("A slightly embedded sole must add one contact without a mesh.");
                shadows.contactShadowLayers = 0;
                if (shadows.CollectContacts() != 0)
                    throw new InvalidOperationException("Excluded floors must not receive contacts.");
                shadows.contactShadowLayers = ~0;
                caster.transform.position = Vector3.up;
                if (shadows.CollectContacts() != 1)
                    throw new InvalidOperationException("An airborne mesh must lose contact without affecting the sole.");
                shadows.meshShadowCasterLayers = 0;
                if (shadows.CollectContacts() != 0)
                    throw new InvalidOperationException("Excluded soles must not cast contacts.");
                shadows.meshShadowCasterLayers = ~0;
                shadows.contactShadowCasters = null;
                if (shadows.CollectContacts() != 1)
                    throw new InvalidOperationException("A sole must work without a mesh list.");
                sole.position = Vector3.up;
                if (shadows.CollectContacts() != 0)
                    throw new InvalidOperationException("An airborne sole must lose contact.");
                sole.position = Vector3.zero;
                sole.gameObject.SetActive(false);
                if (shadows.CollectContacts() != 0)
                    throw new InvalidOperationException("An inactive character must lose contact.");
                shadows.contactShadowSoles = new Transform[5];
                for (int i = 0; i < shadows.contactShadowSoles.Length; i++)
                {
                    var pad = new GameObject("Pad").transform;
                    pad.SetParent(root.transform, false);
                    pad.localScale = sole.localScale;
                    shadows.contactShadowSoles[i] = pad;
                }
                if (shadows.CollectContacts() != 4)
                    throw new InvalidOperationException("Soles must respect the shader's four-contact limit.");
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }
#endif

        static void CheckTwoLights()
        {
            var bounds = new Bounds(Vector3.zero, new Vector3(8f, 6f, 8f));
            var grid = new GSLuminanceGrid(bounds, 0.1f);
            Vector3 first = new(-1.25f, 1.85f, -0.25f), second = new(1.25f, 2.15f, 0.25f);
            Add(first, 1f);
            Add(second, 1f);
            for (int z = -1; z <= 1; ++z)
            for (int x = -1; x <= 1; ++x)
                Add(first + new Vector3(x * 0.08f, 0.16f, z * 0.08f), 0.15f);
            Vector3 outerSample = second + new Vector3(0.3f, 0.3f, 0.3f);
            Add(outerSample, ReceiverLuminance(outerSample));
            for (int z = -5; z <= 5; ++z)
            for (int x = -5; x <= 5; ++x)
            {
                var p = new Vector3(0.05f + x * 0.1f, 0.85f, 0.05f + z * 0.1f);
                Add(p, Mathf.Abs(x) <= 3 && Mathf.Abs(z) <= 3 ? 0.96f : ReceiverLuminance(p));
            }

            for (int z = -18; z <= 18; ++z)
            for (int x = -18; x <= 18; ++x)
            {
                var p = new Vector3(0.05f + x * 0.2f, -0.05f, 0.05f + z * 0.2f);
                Add(p, ReceiverLuminance(p));
            }

            var result = GSLightInference.Infer(new GSCaptureBundle { RadianceGrid = grid, SceneBounds = bounds },
                new GSExtractionSettings());
            if (result.Lights.Count != 2 ||
                !result.Lights.Exists(light => Vector3.Distance(light.Position, first) < 0.01f &&
                    light.Type == LightType.Spot && light.SpotAngle == 110f && light.Direction == Vector3.down) ||
                !result.Lights.Exists(light => Vector3.Distance(light.Position, second) < 0.01f && light.Type == LightType.Point) ||
                !result.IndoorDiagnostics.candidates.Exists(candidate => candidate.rejectReason == "surfacePatch"))
                throw new InvalidOperationException("Expected one ceiling spot, one point light, and rejection of the white table. " +
                    JsonUtility.ToJson(result.IndoorDiagnostics));
            Debug.Log("Indoor light extraction self-check passed (2/2 lights, white table rejected).");

            float ReceiverLuminance(Vector3 p) => 0.11f + 0.25f * Feature(p, first) + 0.16f * Feature(p, second);

            void Add(Vector3 position, float luminance) => grid.AccumulateRadiance(new GSEmissiveSplatPoint
            {
                WorldPosition = position, LinearColor = new Color(luminance, luminance, luminance),
                Luminance = luminance, Opacity = 1f
            });
        }

        static void CheckPendantLights()
        {
            Vector3[] pendants =
            {
                new(-1.75f, 1.82f, -0.85f), new(-0.08f, 1.94f, -0.79f), new(1.66f, 1.87f, -0.91f),
                new(-1.61f, 1.97f, 0.91f), new(0.12f, 1.85f, 0.96f), new(1.8f, 1.92f, 0.82f)
            };
            var bounds = new Bounds(new Vector3(0f, 1.5f, 0f), new Vector3(7f, 3.4f, 6f));
            var grid = new GSLuminanceGrid(bounds, 0.08f);
            var darkTile = Color.white * 0.21f;
            var lightTile = Color.white * 0.77f;
            var floorPatch = new Vector3(-0.89f, 0.01f, 0.01f);
            var tables = new[] { new Vector3(-2.49f, 0.75f, -0.45f), new Vector3(1.03f, 0.75f, 0.19f) };
            var visibilityCheckStart = new Vector3(0f, 1f, 2f);
            Plane(new Vector3(-3.29f, 0.01f, -2.79f), Vector3.right, Vector3.forward, 82, 70,
                (x, z) => Mathf.Abs(x - 30) <= 1 && Mathf.Abs(z - 35) <= 1 ? Color.white * 4f :
                    (x / 3 + z / 3) % 2 == 0 ? darkTile : lightTile);
            Plane(new Vector3(-3.29f, 0.01f, 2.73f), Vector3.right, Vector3.up, 82, 36, (_, _) => Color.white * 2.4f);
            Plane(new Vector3(-3.29f, 2.81f, -2.79f), Vector3.right, Vector3.forward, 82, 70, (_, _) => Color.white);
            foreach (var table in tables)
                Plane(table, Vector3.right, Vector3.forward, 18, 12, (_, _) => Color.white * 2.4f);
            var red = new Color(0.62f, 0.035f, 0.022f);
            Plane(new Vector3(-2.8f, 0.09f, -1.44f), Vector3.right, Vector3.up, 6, 34, (_, _) => red);
            Plane(new Vector3(-2.4f, 0.09f, -1.44f), Vector3.forward, Vector3.up, 6, 34, (_, _) => red);
            foreach (var light in pendants)
            {
                for (int z = -1; z <= 1; ++z)
                for (int x = -1; x <= 1; ++x)
                    Add(light + new Vector3(0.055f * x, 0f, 0.055f * z), Color.white);
                Add(light + new Vector3(0.21f, 0.18f, 0.19f), Color.white * 0.16f);
            }

            var capture = new GSCaptureBundle
            {
                RadianceGrid = grid, SceneBounds = bounds,
                Probes = new[] { Probe(new Vector3(-0.65f, 1.1f, 0f)), Probe(new Vector3(0.65f, 1.1f, 0f)) }
            };
            var result = GSLightInference.Infer(capture, new GSExtractionSettings { maxPointLights = 8, maxSpotLights = 0 });
            float worstError = 0f;
            foreach (var pendant in pendants)
            {
                float error = float.PositiveInfinity;
                foreach (var light in result.Lights)
                    error = Mathf.Min(error, Vector3.Distance(pendant, light.Position));
                worstError = Mathf.Max(worstError, error);
            }
            if (result.IsOutdoor || result.Lights.Count != pendants.Length || worstError >= 0.15f ||
                !result.IndoorDiagnostics.candidates.Exists(c => c.rejectReason == "surfacePatch" &&
                    Vector3.Distance(c.position, floorPatch) < 0.15f))
                throw new InvalidOperationException($"Expected six pendant lights, found {result.Lights.Count}, " +
                    $"outdoor={result.IsOutdoor} ({result.OutdoorConfidence:F3}), max error={worstError:F3} m. " +
                    JsonUtility.ToJson(result.IndoorDiagnostics));
            var visibility = new GSLuminanceGrid.Visibility(grid);
            if (!visibility.Blocked(visibilityCheckStart, visibilityCheckStart + 0.95f * Vector3.forward, 0f, 0f) ||
                visibility.Blocked(visibilityCheckStart, visibilityCheckStart + 0.5f * Vector3.forward, 0f, 0f))
                throw new InvalidOperationException("Expected the wall to block only the ray crossing it.");
            Debug.Log($"Pendant light extraction self-check passed (6/6 pendants, max error {worstError:F3} m, indoor).");

            void Plane(Vector3 start, Vector3 u, Vector3 v, int width, int height, Func<int, int, Color> albedo)
            {
                for (int y = 0; y < height; ++y)
                for (int x = 0; x < width; ++x)
                {
                    var p = start + 0.08f * (x * u + y * v);
                    float shading = 0.14f;
                    foreach (var pendant in pendants)
                    {
                        bool shadowed = false;
                        foreach (var table in tables)
                        {
                            if (p.y >= table.y)
                                continue;
                            Vector3 hit = Vector3.Lerp(p, pendant, (table.y - p.y) / (pendant.y - p.y)) - table;
                            shadowed |= hit.x >= -0.04f && hit.x <= 1.40f && hit.z >= -0.04f && hit.z <= 0.92f;
                        }
                        if (!shadowed)
                            shading += 0.31f / Mathf.Max(0.3f, (p - pendant).sqrMagnitude);
                    }
                    Color color = albedo(x, y) * shading;
                    Add(p, new Color(Mathf.Min(0.98f, color.r), Mathf.Min(0.98f, color.g), Mathf.Min(0.98f, color.b)));
                }
            }

            void Add(Vector3 position, Color color) => grid.AccumulateRadiance(new GSEmissiveSplatPoint
            {
                WorldPosition = position, LinearColor = color, Luminance = color.grayscale, Opacity = 1f
            });
        }

        static GSProbeCubemapData Probe(Vector3 position)
        {
            const int resolution = 16;
            var faces = new Color[6][];
            for (int f = 0; f < faces.Length; ++f)
            {
                faces[f] = new Color[resolution * resolution];
                for (int y = 0; y < resolution; ++y)
                for (int x = 0; x < resolution; ++x)
                {
                    var direction = GSProbeCubemapData.GetFaceDirection((CubemapFace)f, x, y, resolution);
                    float luminance = direction.y > 0.15f ? 0.8f : 0.12f;
                    faces[f][y * resolution + x] = new Color(luminance, luminance, luminance, 1f);
                }
            }
            return new GSProbeCubemapData { WorldPosition = position, Resolution = resolution, Faces = faces };
        }

        static float Feature(Vector3 a, Vector3 b)
        {
            float squaredDistance = (a - b).sqrMagnitude;
            return squaredDistance <= 16f ? 1f / (squaredDistance + 0.01f) : 0f;
        }
    }
}
