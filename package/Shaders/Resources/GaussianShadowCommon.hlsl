// SPDX-License-Identifier: MIT
#ifndef GAUSSIAN_SHADOW_COMMON_HLSL
#define GAUSSIAN_SHADOW_COMMON_HLSL

TextureCube _ShadowCubemap;
TextureCube _SplatOnlyShadowCubemap;
#ifndef GS_POINT_CLAMP_SAMPLER_DECLARED
SamplerState sampler_point_clamp;
#define GS_POINT_CLAMP_SAMPLER_DECLARED
#endif
uint _ShadowEnabled;
uint _ShadowBackendMode; // 0: StochasticDepth, 1: QuantileTransmittance
Texture2DArray<float4> _QtsmCrossingsArray;
Texture2DArray<float4> _QtsmMetaArray;
Texture2DArray<float> _QtsmMeshDepthArray;
uint _QtsmHasMeshDepth;
float4 _QtsmParams; // resolution, inverse resolution, has Dynamic Lit lights, has Shadow Catcher lights
float3 _PointLightPosition;
float _GSShadowBias;
float _LightNearPlaneGS;
float _LightFarPlaneGS;
float4 _LightZBufferParams;
float _LightBrightness;
float _ShadowBrightness;
float4 _ShadowPcfParams; // radius in texels, inverse resolution, distance bias scale, quality
float4 _PointLightColor; // direct RGB, linear lighting flag
float4 _PointLightAttenParams; // inverse squared range, squared softening, far fade start ratio, unused
float4 _ShadowReceiverParams; // normal bias, variance bias, PCSS flag, light radius
float4 _ShadowTintColor; // linear ambient RGB, baked shadow preservation

#define GS_MAX_SHADOW_LIGHTS 8
#define GS_MAX_PROJ_SLICES 8

uint _GSMultiLightMode;
uint _GSMultiLightCount;
float4 _GSLightPosType[GS_MAX_SHADOW_LIGHTS];
float4 _GSLightDirSpot[GS_MAX_SHADOW_LIGHTS];
float4 _GSLightColorStrength[GS_MAX_SHADOW_LIGHTS];
float4 _GSLightAttenParams[GS_MAX_SHADOW_LIGHTS];
float4 _GSLightSliceInfo[GS_MAX_SHADOW_LIGHTS]; // QTSM base, mesh base, direct/ambient (-1: independent), role
float4 _GSLightNearFarBias[GS_MAX_SHADOW_LIGHTS];
float4x4 _GSProjSliceView[GS_MAX_PROJ_SLICES];
float4x4 _GSProjSliceVP[GS_MAX_PROJ_SLICES];
float4 _GSProjSliceDepthRange[GS_MAX_PROJ_SLICES];
float4 _GSDirRefCamPos;
float4 _GSDirRefCamForward;

static const float4 kQtsmTauThresholds = float4(0.02f, 0.10f, 0.35f, 1.40f);

static const float2 kGS_PcfOffsets9[9] =
{
    float2(0.0f, 0.0f),
    float2(0.353553f, 0.353553f),
    float2(-0.353553f, 0.353553f),
    float2(-0.353553f, -0.353553f),
    float2(0.353553f, -0.353553f),
    float2(1.0f, 0.0f),
    float2(0.0f, 1.0f),
    float2(-1.0f, 0.0f),
    float2(0.0f, -1.0f),
};

static const float2 kGS_PcfOffsets17[17] =
{
    float2(0.0f, 0.0f),
    float2(0.520000f, 0.0f),
    float2(0.260000f, 0.450333f),
    float2(-0.260000f, 0.450333f),
    float2(-0.520000f, 0.0f),
    float2(-0.260000f, -0.450333f),
    float2(0.260000f, -0.450333f),
    float2(1.0f, 0.0f),
    float2(0.809016f, 0.587785f),
    float2(0.309016f, 0.951056f),
    float2(-0.309016f, 0.951056f),
    float2(-0.809016f, 0.587785f),
    float2(-1.0f, 0.0f),
    float2(-0.809016f, -0.587785f),
    float2(-0.309016f, -0.951056f),
    float2(0.309016f, -0.951056f),
    float2(0.809016f, -0.587785f),
};

float GS_IGN(float2 pixelCoord)
{
    return frac(52.9829189f * frac(dot(floor(pixelCoord), float2(0.06711056f, 0.00583715f))));
}

float GS_GetLightFaceDepth(float3 lightVec)
{
    lightVec = abs(lightVec);
    return max(lightVec.x, max(lightVec.y, lightVec.z));
}

float GS_DecodeLightLinearDepth(float rawDepth)
{
    return rcp(_LightZBufferParams.z * rawDepth + _LightZBufferParams.w);
}

bool GS_IsClearShadowDepth(float rawDepth)
{
#if UNITY_REVERSED_Z
    return rawDepth <= 1e-6f;
#else
    return rawDepth >= 1.0f - 1e-6f;
#endif
}

int GS_QtsmTexel(float3 sampleVec, float faceDepth, out float2 uv)
{
    // Match the face view matrices, choosing X then Y at edges tied for largest axis.
    float3 axis = abs(sampleVec);
    float2 projected;
    int face;
    if (axis.x >= axis.y && axis.x >= axis.z)
    {
        face = sampleVec.x >= 0.0f ? 0 : 1;
        projected = float2(face == 0 ? -sampleVec.z : sampleVec.z, -sampleVec.y);
    }
    else if (axis.y >= axis.z)
    {
        face = sampleVec.y >= 0.0f ? 2 : 3;
        projected = float2(sampleVec.x, face == 2 ? sampleVec.z : -sampleVec.z);
    }
    else
    {
        face = sampleVec.z >= 0.0f ? 4 : 5;
        projected = float2(face == 4 ? sampleVec.x : -sampleVec.x, -sampleVec.y);
    }

    uv = 0.5f + 0.5f * projected / faceDepth;
    return face;
}

float GS_DecodeQtsmTransmittance(float4 crossings, float tauTotal, float u)
{
    if (u >= 1.0f)
        return exp(-tauTotal);

    float prevU = 0.0f;
    float prevTau = 0.0f;
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        if (crossings[i] > 1.0f)
            continue;
        float knotU = max(prevU, crossings[i]);
        float knotTau = min(kQtsmTauThresholds[i], tauTotal);
        if (u < knotU)
            return exp(-lerp(prevTau, knotTau, (u - prevU) / (knotU - prevU)));
        prevU = knotU;
        prevTau = knotTau;
    }
    return exp(-lerp(prevTau, tauTotal, (u - prevU) / (1.0f - prevU)));
}

float2 GS_SampleQtsmDistribution(int4 texel, float evalDepth, float nearPlane, float farPlane, bool linearDepthEncoding)
{
    float4 meta = _QtsmMetaArray.Load(texel);
    if (meta.w < 0.5f || meta.z <= 0.0f)
        return float2(1.0f, 0.0f);

    float tMin = linearDepthEncoding ? lerp(nearPlane, farPlane, meta.x) : exp2(meta.x);
    if (evalDepth <= tMin)
        return float2(1.0f, 0.0f);

    float tMax = linearDepthEncoding ? lerp(nearPlane, farPlane, meta.y) : exp2(meta.y);
    float4 crossings = _QtsmCrossingsArray.Load(texel);
    float blockerFaceDepth = 0.5f * (tMin + tMax);
    [unroll]
    for (int i = 0; i < 4; ++i)
    {
        if (crossings[i] <= 1.0f)
        {
            blockerFaceDepth = lerp(tMin, tMax, saturate(crossings[i]));
            break;
        }
    }

    if (evalDepth >= tMax)
        return float2(exp(-meta.z), blockerFaceDepth);
    float u = saturate((evalDepth - tMin) / max(tMax - tMin, 1e-6f));
    return float2(GS_DecodeQtsmTransmittance(crossings, meta.z, u), blockerFaceDepth);
}

float2 GS_SampleQtsmTexelSlice(int2 coord, int qtsmSlice, int meshSlice, float linearDepth,
    float nearPlane, float farPlane, float effectiveBias, bool includeMeshDepth, bool includeSplatQtsm, bool linearDepthEncoding)
{
    // A single initialized return avoids FXC X4000 when mesh and splat taps share a loop.
    float2 result = float2(1.0f, 0.0f);
    if (includeMeshDepth && _QtsmHasMeshDepth != 0u && meshSlice >= 0)
    {
        float meshDepth = _QtsmMeshDepthArray.Load(int4(coord, meshSlice, 0));
        if (meshDepth > 0.0f && meshDepth < farPlane && linearDepth > meshDepth + effectiveBias)
            result = float2(0.0f, meshDepth);
    }
    if (result.x > 0.0f && includeSplatQtsm && qtsmSlice >= 0)
        result = GS_SampleQtsmDistribution(int4(coord, qtsmSlice, 0), linearDepth - effectiveBias,
            nearPlane, farPlane, linearDepthEncoding);
    return result;
}

float2 GS_SampleQtsmTexel(int4 texel, float faceDepth, float effectiveBias, bool includeMeshDepth)
{
    if (includeMeshDepth && _QtsmHasMeshDepth != 0u)
    {
        float meshDepth = _QtsmMeshDepthArray.Load(texel);
        if (meshDepth > 0.0f && meshDepth < _LightFarPlaneGS && faceDepth > meshDepth + effectiveBias)
            return float2(0.0f, meshDepth);
    }
    return GS_SampleQtsmDistribution(texel, faceDepth - effectiveBias, _LightNearPlaneGS, _LightFarPlaneGS, false);
}

float GS_SampleQtsmSliceUV(float2 uv, int qtsmSlice, int meshSlice, float linearDepth,
    float nearPlane, float farPlane, float effectiveBias, bool includeMeshDepth, bool includeSplatQtsm, bool linearDepthEncoding,
    out float blockerDepth)
{
    blockerDepth = 0.0f;
    if (any(uv < 0.0f) || any(uv > 1.0f))
        return 1.0f;
    float2 texCoord = uv * _QtsmParams.x - 0.5f;
    int2 baseTexel = int2(floor(texCoord));
    int texelMax = int(_QtsmParams.x) - 1;
    int2 lo = clamp(baseTexel, 0, texelMax);
    int2 hi = clamp(baseTexel + 1, 0, texelMax);
    float2 fraction = frac(texCoord);
    float4 weights = float4((1.0f - fraction.x) * (1.0f - fraction.y), fraction.x * (1.0f - fraction.y),
        (1.0f - fraction.x) * fraction.y, fraction.x * fraction.y);

    float2 tap00 = GS_SampleQtsmTexelSlice(lo, qtsmSlice, meshSlice, linearDepth,
        nearPlane, farPlane, effectiveBias, includeMeshDepth, includeSplatQtsm, linearDepthEncoding);
    float2 tap10 = GS_SampleQtsmTexelSlice(int2(hi.x, lo.y), qtsmSlice, meshSlice, linearDepth,
        nearPlane, farPlane, effectiveBias, includeMeshDepth, includeSplatQtsm, linearDepthEncoding);
    float2 tap01 = GS_SampleQtsmTexelSlice(int2(lo.x, hi.y), qtsmSlice, meshSlice, linearDepth,
        nearPlane, farPlane, effectiveBias, includeMeshDepth, includeSplatQtsm, linearDepthEncoding);
    float2 tap11 = GS_SampleQtsmTexelSlice(hi, qtsmSlice, meshSlice, linearDepth,
        nearPlane, farPlane, effectiveBias, includeMeshDepth, includeSplatQtsm, linearDepthEncoding);
    float4 vis = float4(tap00.x, tap10.x, tap01.x, tap11.x);
    float4 depths = float4(tap00.y, tap10.y, tap01.y, tap11.y);

    float4 blockerWeights = weights * (1.0f - vis);
    float blockerWeight = dot(blockerWeights, 1.0f);
    blockerDepth = dot(blockerWeights, depths) / max(blockerWeight, 1e-6f);
    return saturate(dot(weights, vis));
}

float GS_SampleQtsmTap(float3 sampleVec, float faceDepth, float effectiveBias, bool includeMeshDepth,
    out float blockerFaceDepth)
{
    float2 uv;
    int face = GS_QtsmTexel(sampleVec, faceDepth, uv);
    return GS_SampleQtsmSliceUV(saturate(uv), face, face, faceDepth, _LightNearPlaneGS, _LightFarPlaneGS,
        effectiveBias, includeMeshDepth, true, false, blockerFaceDepth);
}

float SampleGaussianPointShadowTapFrom(TextureCube shadowCube, float3 sampleVec, float effectiveBias,
    bool includeMeshDepth)
{
    float receiverDepth = GS_GetLightFaceDepth(sampleVec);
    if (receiverDepth < _LightNearPlaneGS || receiverDepth > _LightFarPlaneGS)
        return 1.0f;

    if (_ShadowBackendMode == 1u && receiverDepth > 1e-6f)
    {
        float unusedBlockerDepth;
        return GS_SampleQtsmTap(sampleVec, receiverDepth, effectiveBias, includeMeshDepth, unusedBlockerDepth);
    }
    if (_ShadowBackendMode != 0u)
        return 1.0f;

    float rawDepth = shadowCube.SampleLevel(sampler_point_clamp, sampleVec, 0).r;
    if (GS_IsClearShadowDepth(rawDepth))
        return 1.0f;
    float mapDepth = GS_DecodeLightLinearDepth(rawDepth);
    return receiverDepth <= mapDepth + effectiveBias || mapDepth >= _LightFarPlaneGS ? 1.0f : 0.0f;
}

float SampleGaussianPointShadowTapFrom(TextureCube shadowCube, float3 sampleVec, float effectiveBias)
{
    return SampleGaussianPointShadowTapFrom(shadowCube, sampleVec, effectiveBias, true);
}

float GS_ComputeSmoothFarFade(float3 lightVec)
{
    // The far plane clips along each face's forward axis.
    float startRatio = clamp(_PointLightAttenParams.z, 0.0f, 0.9999f);
    return smoothstep(_LightFarPlaneGS * startRatio, _LightFarPlaneGS, GS_GetLightFaceDepth(lightVec));
}

float GS_ComputePointLightAttenuation(float3 lightVec)
{
    if (_PointLightAttenParams.x <= 0.0f)
        return 1.0f;

    float distSq = dot(lightVec, lightVec);
    float factor = distSq * _PointLightAttenParams.x;
    float window = saturate(1.0f - factor * factor);
    return window * window / (distSq + max(_PointLightAttenParams.y, 1e-4f));
}

float3 GS_ProjectShadowTap(float3 tap, float3 normal, float planeDistance, float planeWeight)
{
    float denominator = dot(tap, normal);
    denominator = (denominator < 0.0f ? -1.0f : 1.0f) * max(abs(denominator), 1e-5f);
    float planeScale = clamp(planeDistance / denominator, 0.75f, 1.35f);
    return tap * lerp(1.0f, planeScale, planeWeight);
}

float SampleGaussianPointShadowReceiverPlaneFrom(TextureCube shadowCube, float3 worldPos, float3 worldNormal,
    float depthStdDev, float2 pixelCoord, bool includeMeshDepth)
{
    if (_ShadowEnabled == 0u)
        return 1.0f;

    float3 lightVec = worldPos - _PointLightPosition;
    float faceDepth = GS_GetLightFaceDepth(lightVec);
    if (faceDepth <= 1e-6f || faceDepth < _LightNearPlaneGS || faceDepth >= _LightFarPlaneGS)
        return 1.0f;

    float3 normal = worldNormal * rsqrt(max(dot(worldNormal, worldNormal), 1e-12f));
    float NdotL = saturate(dot(normal, -normalize(lightVec)));
    float sinTheta = sqrt(saturate(1.0f - NdotL * NdotL));
    bool useQtsm = _ShadowBackendMode == 1u;
    float texelWorldSize = 2.0f * faceDepth * (useQtsm ? _QtsmParams.y : _ShadowPcfParams.y);
    float normalOffset = _ShadowReceiverParams.x * texelWorldSize * sinTheta;
    float3 biasedVec = lightVec + normal * normalOffset;
    float varianceBias = _ShadowReceiverParams.y * clamp(depthStdDev, 0.0f, 0.25f);
    float effectiveBias = _GSShadowBias + _ShadowPcfParams.z * texelWorldSize + varianceBias;
    float farFade = GS_ComputeSmoothFarFade(lightVec);
    float diskRadius = _ShadowPcfParams.x * texelWorldSize;
    float centerVisibility = SampleGaussianPointShadowTapFrom(shadowCube, biasedVec, effectiveBias, includeMeshDepth);
    if (_ShadowPcfParams.w < 0.5f || diskRadius <= 1e-5f || dot(biasedVec, biasedVec) <= 1e-12f)
        return lerp(centerVisibility, 1.0f, farFade);

    float3 dir = biasedVec * rsqrt(max(dot(biasedVec, biasedVec), 1e-12f));
    float3 up = abs(dir.y) < 0.99f ? float3(0.0f, 1.0f, 0.0f) : float3(1.0f, 0.0f, 0.0f);
    float3 tangent = normalize(cross(up, dir));
    float3 bitangent = cross(dir, tangent);
    float sinAngle, cosAngle;
    sincos(GS_IGN(pixelCoord) * 6.28318530718f, sinAngle, cosAngle);
    float3 diskX = cosAngle * tangent + sinAngle * bitangent;
    float3 diskY = -sinAngle * tangent + cosAngle * bitangent;
    float planeDistance = dot(biasedVec, normal);
    float planeWeight = smoothstep(0.05f, 0.25f, NdotL);

    if (_ShadowBackendMode <= 1u && _ShadowReceiverParams.z >= 0.5f && _ShadowReceiverParams.w > 1e-4f)
    {
        float blockerDistance = 0.0f;
        float blockerWeight = 0.0f;
        [unroll]
        for (int i = 1; i < 9; ++i)
        {
            float2 offset = kGS_PcfOffsets9[i];
            float3 tap = biasedVec + diskRadius * (offset.x * diskX + offset.y * diskY);
            tap = GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight);
            float tapDepth = GS_GetLightFaceDepth(tap);
            if (tapDepth <= 1e-6f || tapDepth < _LightNearPlaneGS || tapDepth > _LightFarPlaneGS)
                continue;
            float blockerFaceDepth;
            float occ;
            if (useQtsm)
            {
                float tapVis = GS_SampleQtsmTap(tap, tapDepth, effectiveBias, includeMeshDepth, blockerFaceDepth);
                occ = saturate(1.0f - tapVis);
                if (occ <= 0.02f)
                    continue;
            }
            else
            {
                float rawDepth = shadowCube.SampleLevel(sampler_point_clamp, tap, 0).r;
                if (GS_IsClearShadowDepth(rawDepth))
                    continue;
                blockerFaceDepth = GS_DecodeLightLinearDepth(rawDepth);
                if (!(blockerFaceDepth < _LightFarPlaneGS && blockerFaceDepth + effectiveBias < tapDepth))
                    continue;
                occ = 1.0f;
            }
            // Convert face depths to distances before averaging blockers across cube faces.
            blockerDistance += occ * length(tap) * blockerFaceDepth / tapDepth;
            blockerWeight += occ;
        }

        float minRadius = min(0.5f * texelWorldSize, diskRadius);
        diskRadius = minRadius;
        if (blockerWeight > 0.0f)
        {
            float avgBlocker = blockerDistance / blockerWeight;
            float penumbra = _ShadowReceiverParams.w * (length(biasedVec) - avgBlocker) / max(avgBlocker, 1e-4f);
            diskRadius = clamp(penumbra, minRadius, _ShadowPcfParams.x * texelWorldSize);
        }
    }

    float visibility = centerVisibility;
    if (_ShadowPcfParams.w < 1.5f)
    {
        [unroll]
        for (int i = 1; i < 9; ++i)
        {
            float2 offset = kGS_PcfOffsets9[i];
            float3 tap = biasedVec + diskRadius * (offset.x * diskX + offset.y * diskY);
            visibility += SampleGaussianPointShadowTapFrom(shadowCube,
                GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight), effectiveBias, includeMeshDepth);
        }
        visibility *= 1.0f / 9.0f;
    }
    else
    {
        [unroll]
        for (int i = 1; i < 17; ++i)
        {
            float2 offset = kGS_PcfOffsets17[i];
            float3 tap = biasedVec + diskRadius * (offset.x * diskX + offset.y * diskY);
            visibility += SampleGaussianPointShadowTapFrom(shadowCube,
                GS_ProjectShadowTap(tap, normal, planeDistance, planeWeight), effectiveBias, includeMeshDepth);
        }
        visibility *= 1.0f / 17.0f;
    }
    return lerp(visibility, 1.0f, farFade);
}

float SampleGaussianPointShadowReceiverPlane(float3 worldPos, float3 worldNormal, float depthStdDev, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlaneFrom(_ShadowCubemap, worldPos, worldNormal, depthStdDev, pixelCoord, true);
}

float SampleGaussianPointShadow(float3 worldPos, float3 worldNormal, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlane(worldPos, worldNormal, 0.0f, pixelCoord);
}

float SampleGaussianSplatOnlyPointShadow(float3 worldPos, float3 worldNormal, float2 pixelCoord)
{
    return SampleGaussianPointShadowReceiverPlaneFrom(_SplatOnlyShadowCubemap, worldPos, worldNormal, 0.0f, pixelCoord, false);
}

struct GS_ReceiverSlice
{
    int type;
    int projSlice;
    int qtsmBase;
    int meshBase;
    float2 nearFar;
    float3 lightPos;
};

bool GS_ProjectReceiver(GS_ReceiverSlice slice, float3 pos, out float2 uv, out float depth, out int face)
{
    uv = 0.0f;
    face = 0;
    if (slice.type == 0)
    {
        float3 ray = pos - slice.lightPos;
        depth = GS_GetLightFaceDepth(ray);
        if (depth <= 1e-6f)
            return false;
        face = GS_QtsmTexel(ray, depth, uv);
    }
    else
    {
        float4 clip = mul(_GSProjSliceVP[slice.projSlice], float4(pos, 1.0f));
        depth = -mul(_GSProjSliceView[slice.projSlice], float4(pos, 1.0f)).z;
        if (clip.w <= 1e-6f)
            return false;
        uv = 0.5f + 0.5f * clip.xy / clip.w;
    }
    return depth >= slice.nearFar.x && depth <= slice.nearFar.y && all(uv >= 0.0f) && all(uv <= 1.0f);
}

float GS_ReceiverTap(GS_ReceiverSlice slice, float3 pos, float bias, bool includeMeshDepth, bool includeSplatQtsm,
    out float blocker)
{
    int face;
    float depth;
    float2 uv;
    blocker = 0.0f;
    if (!GS_ProjectReceiver(slice, pos, uv, depth, face))
        return 1.0f;
    float vis = GS_SampleQtsmSliceUV(uv, slice.qtsmBase < 0 ? -1 : slice.qtsmBase + face,
        slice.meshBase < 0 ? -1 : slice.meshBase + face, depth, slice.nearFar.x, slice.nearFar.y, bias,
        includeMeshDepth, includeSplatQtsm, slice.type == 2, blocker);
    if (slice.type != 2)
        blocker *= length(pos - slice.lightPos) / max(depth, 1e-6f);
    return vis;
}

float GS_FilterLightSlice(uint index, int cascade, float3 pos, float3 normal, float depthStdDev,
    float2 pixelCoord, bool includeMeshDepth, bool includeSplatQtsm, out bool covered)
{
    float4 slices = _GSLightSliceInfo[index];
    float4 settings = _GSLightNearFarBias[index];
    GS_ReceiverSlice slice;
    slice.type = int(_GSLightPosType[index].w);
    slice.lightPos = _GSLightPosType[index].xyz;
    slice.projSlice = int(_GSLightDirSpot[index].w) + cascade;
    slice.qtsmBase = slices.x < 0.0f ? -1 : int(slices.x) + cascade;
    slice.meshBase = slices.y < 0.0f ? -1 : int(slices.y) + cascade;
    slice.nearFar = settings.xy;
    float texelSize = 2.0f * _QtsmParams.y;
    covered = false;
    if (slice.type != 0 && (slice.projSlice < 0 || slice.projSlice >= GS_MAX_PROJ_SLICES))
        return 1.0f;
    if (slice.type != 0)
    {
        float4 range = _GSProjSliceDepthRange[slice.projSlice];
        slice.nearFar = range.xy;
        texelSize = range.z;
    }
    float2 uv;
    float depth;
    int face;
    covered = GS_ProjectReceiver(slice, pos, uv, depth, face);
    if (!covered)
        return 1.0f;
    float3 ray = slice.type == 2 ? _GSLightDirSpot[index].xyz : pos - slice.lightPos;
    float3 dir = ray * rsqrt(max(dot(ray, ray), 1e-12f));
    normal *= rsqrt(max(dot(normal, normal), 1e-12f));
    float ndotl = saturate(dot(normal, -dir));
    if (slice.type != 2)
        texelSize *= depth;
    float3 center = pos + normal * (_ShadowReceiverParams.x * texelSize * sqrt(saturate(1.0f - ndotl * ndotl)));
    float bias = settings.z + _ShadowPcfParams.z * texelSize + _ShadowReceiverParams.y * clamp(depthStdDev, 0.0f, 0.25f);
    float blocker;
    float vis = GS_ReceiverTap(slice, center, bias, includeMeshDepth, includeSplatQtsm, blocker);
    float radius = _ShadowPcfParams.x * texelSize;
    if (_ShadowPcfParams.w < 0.5f || radius <= 1e-5f)
        return vis;

    float3 up = abs(dir.y) < 0.99f ? float3(0, 1, 0) : float3(1, 0, 0);
    float3 tangent = normalize(cross(up, dir));
    float3 bitangent = cross(dir, tangent);
    float sn, cs;
    sincos(GS_IGN(pixelCoord) * 6.28318530718f, sn, cs);
    float3 diskX = cs * tangent + sn * bitangent;
    float3 diskY = -sn * tangent + cs * bitangent;
    // Project the disk along the incident ray onto the receiver's tangent plane.
    float planeScale = smoothstep(0.05f, 0.25f, ndotl) / max(ndotl, 0.05f);
    diskX += dir * (dot(diskX, normal) * planeScale);
    diskY += dir * (dot(diskY, normal) * planeScale);

    if (_ShadowReceiverParams.z >= 0.5f && settings.w > 1e-4f)
    {
        float blockerSum = 0.0f;
        float weight = 0.0f;
        [loop]
        for (int j = 1; j < 9; ++j)
        {
            float2 offset = kGS_PcfOffsets9[j];
            float occ = 1.0f - GS_ReceiverTap(slice, center + radius * (offset.x * diskX + offset.y * diskY),
                bias, includeMeshDepth, includeSplatQtsm, blocker);
            if (occ > 0.02f)
            {
                blockerSum += occ * blocker;
                weight += occ;
            }
        }
        float avg = blockerSum / max(weight, 1e-6f);
        float separation = slice.type == 2 ? depth - avg : (length(center - slice.lightPos) - avg) / max(avg, 1e-4f);
        radius = clamp(weight > 0.0f ? settings.w * separation : 0.0f, min(0.5f * texelSize, radius), radius);
    }

    int taps = _ShadowPcfParams.w < 1.5f ? 9 : 17;
    [loop]
    for (int k = 1; k < taps; ++k)
    {
        float2 offset = taps == 9 ? kGS_PcfOffsets9[min(k, 8)] : kGS_PcfOffsets17[k];
        vis += GS_ReceiverTap(slice, center + radius * (offset.x * diskX + offset.y * diskY),
            bias, includeMeshDepth, includeSplatQtsm, blocker);
    }
    return vis / float(taps);
}

float GS_DirectionalVisibility(uint index, float3 pos, float3 normal, float depthStdDev, float2 pixelCoord,
    bool includeMeshDepth, bool includeSplatQtsm)
{
    float4 params = _GSLightAttenParams[index];
    bool covered = false;
    float dist = dot(pos - _GSDirRefCamPos.xyz, _GSDirRefCamForward.xyz);
    if (dist >= params.y)
        return 1.0f;
    float blendStart = params.x * (1.0f - saturate(params.w));
    float vis = 1.0f;
    if (dist < params.x)
    {
        vis = GS_FilterLightSlice(index, 0, pos, normal, depthStdDev, pixelCoord, includeMeshDepth, includeSplatQtsm, covered);
    }
    if (!covered || dist > blendStart)
    {
        bool farCovered;
        float farVis = GS_FilterLightSlice(index, 1, pos, normal, depthStdDev, pixelCoord, includeMeshDepth, includeSplatQtsm, farCovered);
        if (!covered)
            vis = farVis;
        else if (farCovered)
            vis = lerp(vis, farVis, smoothstep(blendStart, params.x, dist));
    }
    return lerp(vis, 1.0f, smoothstep(params.y * clamp(params.z, 0.0f, 0.9999f), params.y, dist));
}

float GS_EvaluateLight(uint index, float3 pos, float3 normal, float depthStdDev, float2 pixelCoord,
    bool includeMeshDepth, bool includeSplatQtsm, out float attenuation, out float catcherAtten)
{
    int type = int(_GSLightPosType[index].w);
    float4 params = _GSLightAttenParams[index];
    attenuation = 1.0f;
    catcherAtten = 1.0f;
    float vis = 1.0f;
    if (type == 2)
        vis = GS_DirectionalVisibility(index, pos, normal, depthStdDev, pixelCoord, includeMeshDepth, includeSplatQtsm);
    else
    {
        float3 ray = pos - _GSLightPosType[index].xyz;
        float distSq = dot(ray, ray);
        if (params.x > 0.0f)
        {
            float rangeFraction = distSq * params.x;
            float window = saturate(1.0f - rangeFraction * rangeFraction);
            catcherAtten = window * window;
            attenuation = catcherAtten / (distSq + max(params.y, 1e-4f));
        }
        if (type == 1)
        {
            float cosine = dot(ray * rsqrt(max(distSq, 1e-12f)), _GSLightDirSpot[index].xyz);
            float cone = saturate((cosine - params.w) / max(params.z - params.w, 1e-6f));
            float coneSmooth = cone * cone * (3.0f - 2.0f * cone);
            attenuation *= coneSmooth;
            catcherAtten *= coneSmooth;
        }
        if (attenuation > 0.0f)
        {
            bool covered;
            vis = GS_FilterLightSlice(index, 0, pos, normal, depthStdDev, pixelCoord, includeMeshDepth, includeSplatQtsm, covered);
            if (type == 0)
                vis = lerp(vis, 1.0f, smoothstep(params.w * clamp(params.z, 0.0f, 0.9999f), params.w, GS_GetLightFaceDepth(ray)));
        }
    }
    return vis;
}

float4 GS_EvaluateMultiLightReceiver(float3 worldPos, float3 worldNormal, float depthStdDev, float2 pixelCoord)
{
    float4 mask = float4(0, 0, 0, 1);
    float blocked = 0.0f;
    float total = 1.0f; // Count the captured ambient once, even when all direct lights dim together.
    [loop]
    for (uint i = 0u; i < min(_GSMultiLightCount, (uint)GS_MAX_SHADOW_LIGHTS); ++i)
    {
        float atten, catcherAtten;
        float4 slices = _GSLightSliceInfo[i];
        bool dynamicLit = slices.w < 0.5f;
        // Preserve existing manual and automatic lights. Only weighted catchers assume baked splat shadows.
        bool includeSplatQtsm = dynamicLit || slices.z < 0.0f;
        float vis = GS_EvaluateLight(i, worldPos, worldNormal, depthStdDev, pixelCoord, true, includeSplatQtsm, atten, catcherAtten);
        float4 color = _GSLightColorStrength[i];
        if (dynamicLit)
            mask.rgb += color.rgb * (atten * vis);
        else if (slices.z < 0.0f)
            mask.a *= lerp(1.0f, vis, saturate(color.a * catcherAtten));
        else if (slices.y >= 0.0f)
        {
            float weight = slices.z * atten;
            blocked += weight * color.a * (1.0f - vis);
            total += weight;
        }
    }
    mask.a *= 1.0f - blocked / total;
    return mask;
}

float SampleGaussianSplatOnlyLightShadow(uint lightIndex, float3 worldPos, float3 worldNormal, float2 pixelCoord)
{
    if (_ShadowEnabled == 0u || lightIndex >= min(_GSMultiLightCount, (uint)GS_MAX_SHADOW_LIGHTS))
        return 1.0f;
    if (_GSLightSliceInfo[lightIndex].x < 0.0f)
        return 1.0f;
    float atten, catcherAtten;
    return GS_EvaluateLight(lightIndex, worldPos, worldNormal, 0.0f, pixelCoord, false, true, atten, catcherAtten);
}

float GS_EvaluateMultiLightMeshReceive(float3 worldPos, float3 worldNormal, float2 pixelCoord)
{
    float weightedVis = 0.0f;
    float weightSum = 0.0f;
    [loop]
    for (uint i = 0u; i < min(_GSMultiLightCount, (uint)GS_MAX_SHADOW_LIGHTS); ++i)
    {
        if (_GSLightSliceInfo[i].x < 0.0f)
            continue;
        float atten, catcherAtten;
        float vis = GS_EvaluateLight(i, worldPos, worldNormal, 0.0f, pixelCoord, false, true, atten, catcherAtten);
        float4 color = _GSLightColorStrength[i];
        float luma = dot(color.rgb, float3(0.2126f, 0.7152f, 0.0722f));
        float weight = max((luma > 0.0f ? luma : color.a) * atten, 0.0f);
        weightedVis += weight * vis;
        weightSum += weight;
    }
    return weightSum > 1e-5f ? saturate(weightedVis / weightSum) : 1.0f;
}

#endif // GAUSSIAN_SHADOW_COMMON_HLSL
