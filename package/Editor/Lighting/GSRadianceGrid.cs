// SPDX-License-Identifier: MIT
using System.Collections.Generic;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    internal sealed partial class GSLuminanceGrid
    {
        const int MaxRadianceVoxels = 3000000;
        internal readonly Dictionary<Vector3Int, RadianceVoxel> RadianceVoxels = new();
        internal Bounds Domain => m_Bounds;
        internal bool RadianceCapped { get; private set; }

        internal struct RadianceVoxel
        {
            internal float Weight, Light, MinChannel, LightDc, Chroma;
            internal Vector3 PositionSum, ColorSum;
            internal float Luminance => Light / Weight;
        }

        internal GSLuminanceGrid(Bounds domain, float cellSize)
        {
            m_Bounds = domain;
            m_Origin = domain.center;
            VoxelSize = cellSize;
        }

        internal void AccumulateRadiance(GSEmissiveSplatPoint splat)
        {
            Color color = splat.LinearColor;
            if (!(float.IsFinite(splat.Opacity) && splat.Opacity >= 0.1f &&
                  float.IsFinite(splat.Luminance) && splat.Luminance >= 0f &&
                  float.IsFinite(color.r) && float.IsFinite(color.g) && float.IsFinite(color.b) &&
                  float.IsFinite(splat.ShAcRange) && float.IsFinite(splat.Radius)) ||
                !TryKey(splat.WorldPosition, out var key))
                return;
            if (!RadianceVoxels.TryGetValue(key, out var voxel) && RadianceVoxels.Count >= MaxRadianceVoxels)
            {
                RadianceCapped = true;
                return;
            }
            float weight = Mathf.Min(splat.Opacity, 1f);
            float light = weight * splat.Luminance;
            float minChannel = Mathf.Min(color.r, Mathf.Min(color.g, color.b));
            float peak = color.maxColorComponent;
            voxel.Weight += weight;
            voxel.Light += light;
            voxel.PositionSum += weight * (splat.WorldPosition - m_Origin);
            voxel.MinChannel += weight * minChannel;
            voxel.LightDc += light * splat.DcDominance;
            voxel.Chroma += weight * (peak > 0f ? (peak - minChannel) / peak : 0f);
            voxel.ColorSum += weight * new Vector3(color.r, color.g, color.b);
            RadianceVoxels[key] = voxel;
        }

        internal Vector3 Position(RadianceVoxel voxel) => m_Origin + voxel.PositionSum / voxel.Weight;

        internal sealed class Visibility
        {
            const float OpaqueWeight = 0.8f;
            readonly GSLuminanceGrid m_Grid;
            readonly Vector3Int m_Low, m_Size;
            readonly bool[] m_Occupied;

            internal Visibility(GSLuminanceGrid grid)
            {
                m_Grid = grid;
                if (!grid.TryKey(grid.Domain.min, out m_Low) || !grid.TryKey(grid.Domain.max, out var high))
                    return;
                m_Size = high - m_Low + Vector3Int.one;
                long volume = (long)m_Size.x * m_Size.y * m_Size.z;
                if (volume <= 0 || volume > 2000000)
                    return;
                m_Occupied = new bool[(int)volume];
                foreach (var pair in grid.RadianceVoxels)
                    m_Occupied[Index(pair.Key - m_Low)] = pair.Value.Weight >= OpaqueWeight && Supported(pair.Key);
            }

            int Index(Vector3Int p) => (p.z * m_Size.y + p.y) * m_Size.x + p.x;

            internal bool Blocked(Vector3 from, Vector3 to, float startClearance, float endClearance)
            {
                Vector3 ray = to - from;
                float length = ray.magnitude;
                if (length <= startClearance + endClearance)
                    return false;
                Vector3 direction = ray / length;
                float step = m_Grid.VoxelSize;
                float limit = (length - startClearance - endClearance) / step;
                Vector3 start = (from + direction * startClearance - m_Grid.m_Origin) / step;
                Vector3Int cell = Vector3Int.FloorToInt(start);
                Vector3Int sign = new(direction.x >= 0f ? 1 : -1, direction.y >= 0f ? 1 : -1, direction.z >= 0f ? 1 : -1);
                Vector3 stride = new(StepDistance(direction.x), StepDistance(direction.y), StepDistance(direction.z));
                Vector3 next = new(Crossing(start.x, cell.x, sign.x, stride.x), Crossing(start.y, cell.y, sign.y, stride.y),
                    Crossing(start.z, cell.z, sign.z, stride.z));
                float entered = 0f;
                while (entered < limit)
                {
                    float exit = Mathf.Min(next.x, Mathf.Min(next.y, next.z));
                    // Ignore voxels the ray only grazes along an edge.
                    if (Mathf.Min(exit, limit) - entered > 0.15f && Occupied(cell))
                        return true;
                    if (next.x == exit) { cell.x += sign.x; next.x += stride.x; }
                    if (next.y == exit) { cell.y += sign.y; next.y += stride.y; }
                    if (next.z == exit) { cell.z += sign.z; next.z += stride.z; }
                    entered = exit;
                }
                return false;
            }

            bool Occupied(Vector3Int key)
            {
                if (m_Occupied == null)
                    return Dense(key) && Supported(key);
                var p = key - m_Low;
                return (uint)p.x < (uint)m_Size.x && (uint)p.y < (uint)m_Size.y && (uint)p.z < (uint)m_Size.z &&
                       m_Occupied[Index(p)];
            }

            bool Dense(Vector3Int key) => m_Grid.RadianceVoxels.TryGetValue(key, out var voxel) && voxel.Weight >= OpaqueWeight;

            bool Supported(Vector3Int key)
            {
                // Isolated high-opacity splats can be floaters. Require neighboring density before blocking a ray.
                int count = 0;
                if (Dense(key + Vector3Int.left)) ++count;
                if (Dense(key + Vector3Int.right)) ++count;
                if (Dense(key + Vector3Int.up)) ++count;
                if (Dense(key + Vector3Int.down)) ++count;
                if (Dense(key + Vector3Int.forward)) ++count;
                if (Dense(key + Vector3Int.back)) ++count;
                return count >= 3;
            }

            static float StepDistance(float component) => component == 0f ? float.PositiveInfinity : 1f / Mathf.Abs(component);

            static float Crossing(float start, int cell, int sign, float stride) => float.IsPositiveInfinity(stride)
                ? stride : (sign > 0 ? cell + 1 - start : start - cell) * stride;
        }

        internal float BrightnessThreshold()
        {
            var values = new (float luminance, float weight)[RadianceVoxels.Count];
            int i = 0;
            double total = 0;
            foreach (var voxel in RadianceVoxels.Values)
            {
                values[i++] = (voxel.Luminance, voxel.Weight);
                total += voxel.Weight;
            }
            System.Array.Sort(values, (a, b) => a.luminance.CompareTo(b.luminance));
            double remaining = total * 0.9;
            foreach (var value in values)
            {
                remaining -= value.weight;
                if (remaining <= 0)
                    return Mathf.Clamp(value.luminance, 0.3f, 0.9f);
            }
            return 0.3f;
        }
    }
}
