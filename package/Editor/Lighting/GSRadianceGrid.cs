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
