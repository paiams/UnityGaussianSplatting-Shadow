// SPDX-License-Identifier: MIT
using System;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    public static class GSIndoorLightSelfCheck
    {
        public static void Run()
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
            Debug.Log("Indoor light extraction self-check passed.");

            float ReceiverLuminance(Vector3 p) => 0.11f + 0.25f * Feature(p, first) + 0.16f * Feature(p, second);

            void Add(Vector3 position, float luminance) => grid.AccumulateRadiance(new GSEmissiveSplatPoint
            {
                WorldPosition = position, LinearColor = new Color(luminance, luminance, luminance),
                Luminance = luminance, Opacity = 1f
            });
        }

        static float Feature(Vector3 a, Vector3 b)
        {
            float squaredDistance = (a - b).sqrMagnitude;
            return squaredDistance <= 16f ? 1f / (squaredDistance + 0.01f) : 0f;
        }
    }
}
