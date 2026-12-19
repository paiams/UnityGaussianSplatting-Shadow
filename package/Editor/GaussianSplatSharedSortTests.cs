// SPDX-License-Identifier: MIT

using System;
using GaussianSplatting.Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace GaussianSplatting.Editor
{
    // Synchronous GPU reads are confined to the streaming smoke test, never the render loop.
    internal static class GaussianSplatSharedSortTests
    {
        internal static void Verify(Camera camera, GaussianSplatRenderer[] chunks)
        {
            if (chunks.Length < 2) throw new ArgumentException("Shared sort needs at least two loaded chunks");
            var options = GaussianSplatRenderingOptions.instance;
            var mode = options.m_RenderMode;
            var transparency = options.m_Transparency;
            var system = new GaussianSplatRenderSystem();
            try
            {
                options.m_RenderMode = GaussianSplatting.Runtime.RenderMode.Splats;
                options.m_Transparency = GaussianSplatting.Runtime.TransparencyMode.SortedBlended;
                int count = 0;
                var smallest = chunks[0];
                foreach (var chunk in chunks)
                {
                    if (!chunk.HasValidRenderSetup) throw new InvalidOperationException($"Not loaded: {chunk.name}");
                    system.RegisterSplat(chunk);
                    count = checked(count + chunk.splatCount);
                    if (chunk.splatCount < smallest.splatCount) smallest = chunk;
                }

                var full = CheckOrder(system, camera, count);
                system.UnregisterSplat(smallest);
                var reduced = CheckOrder(system, camera, count - smallest.splatCount);
                bool reuse = smallest.splatCount <= 262144;
                if (reuse != (full == reduced))
                    throw new InvalidOperationException("Unexpected shared sort capacity after eviction");
                system.RegisterSplat(smallest);
                var restored = CheckOrder(system, camera, count);
                if (reuse && full != restored)
                    throw new InvalidOperationException("Restoring a chunk within capacity reallocated the sort buffer");

                options.m_Transparency = GaussianSplatting.Runtime.TransparencyMode.Stochastic;
                if (!system.GatherSplatsForCamera(camera) || system.EditorSortBuffers.indices.count != 1 || restored.IsValid())
                    throw new InvalidOperationException("Switching to stochastic rendering retained the sorted buffers");
                options.m_Transparency = GaussianSplatting.Runtime.TransparencyMode.SortedBlended;
                var final = CheckOrder(system, camera, count);
                foreach (var chunk in chunks) system.UnregisterSplat(chunk);
                if (final.IsValid() || system.EditorSortBuffers.indices != null)
                    throw new InvalidOperationException("The last eviction did not release the shared sort buffer");
                Debug.Log($"[SharedSort] PASS: {chunks.Length} chunks, {count} -> {count - smallest.splatCount} -> {count} splats");
            }
            finally
            {
                foreach (var chunk in chunks) system.UnregisterSplat(chunk);
                options.m_Transparency = transparency;
                options.m_RenderMode = mode;
            }
        }

        static GraphicsBuffer CheckOrder(GaussianSplatRenderSystem system, Camera camera, int count)
        {
            if (!system.GatherSplatsForCamera(camera)) throw new InvalidOperationException("Camera gather failed");
            using var cmd = new CommandBuffer { name = "Verify shared splat order" };
            system.CacheViewDataForAllSplats(camera, cmd, GL.GetGPUProjectionMatrix(camera.projectionMatrix, true),
                camera.worldToCameraMatrix, 640, 360);
            Graphics.ExecuteCommandBuffer(cmd);
            cmd.Clear();
            var (distances, indices) = system.EditorSortBuffers;
            var input = new uint[count];
            distances.GetData(input, 0, 0, count);
            system.SortAllSplats(camera, cmd);
            Graphics.ExecuteCommandBuffer(cmd);
            var sorted = new uint[count];
            var order = new uint[count];
            var seen = new bool[count];
            distances.GetData(sorted, 0, 0, count);
            indices.GetData(order, 0, 0, count);
            for (int i = 0; i < count; ++i)
            {
                uint index = order[i];
                if (index >= count || seen[index] || sorted[i] != input[index] || (i > 0 && sorted[i] < sorted[i - 1]))
                    throw new InvalidOperationException($"Invalid shared depth order at {i} of {count}, index {index}");
                seen[index] = true;
            }
            return indices;
        }
    }
}
