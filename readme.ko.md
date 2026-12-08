_Read this in other languages: [English](./readme.md)_
***
# Unity Gaussian Splatting Shadow Rendering

Unity 6 URP(Universal Render Pipeline) 환경에서 Gaussian Splatting 모델에 동적 포인트 라이트 그림자를 구현한 렌더링 시스템입니다.

## TL;DR

Unity 6 URP 환경에서 포인트 라이트 위치 기준 6방향 깊이를 단일 `D32_SFloat` 큐브 `RenderTexture`에 기록합니다. 섀도우 패스는 GPU 웨이브 기반 프러스텀 컬링과 `DrawProceduralIndirect`로 가시 스플랫만 렌더링하며, 주 렌더링 단계의 **`CSCalcViewData` 컴퓨트 셰이더**에서 **1/9/17-tap PCF 소프트 섀도우**, **리니어 색공간 조명 보정**, **Unity Point Light 색상·거리 감쇠**를 스플랫당 1회 계산해 적용합니다.

### 핵심 파이프라인:

1. **`CSCalcSharedLightData` (Compute Shader)**: 에셋·스케일·투명도·편집·컷아웃이 바뀔 때만 실행됩니다(`m_SharedDataDirty` — 광원만 이동할 때는 실행 생략). SH 로딩을 생략한 `LoadSplatDataForShadows`로 위치·회전·스케일·불투명도를 읽고, 삭제/컷아웃 스플랫을 컬링한 뒤 40바이트 `SharedLightData`(로컬 좌표, 3D 공분산, `float opacity`)에 저장합니다.
2. **큐브맵 6면 섀도우 루프 (`CSResetLightIndirectArgs` → `CSCalcLightViewData` → `ShadowCasterSplat.shader`)**:
   - `CSResetLightIndirectArgs`: 면마다 5-uint `DrawProceduralIndirect` 인자 버퍼(`[6, 0, 0, 0, 0]`)를 초기화합니다.
   - `CSCalcLightViewData`: CPU에서 사전 계산한 `_LightMVPMatrix`와 `_LightModelViewMatrix`를 사용해 알파 컷오프·Near/Far·보수적 3D 공분산 마진·2D NDC 프러스텀 컬링을 수행하고, 웨이브 압축(`WavePrefixCountBits` / `WaveActiveCountBits`)으로 가시 스플랫만 `LightViewData`(36바이트)에 기록합니다.
   - `ShadowCasterSplat.shader`: 캐싱된 `MaterialPropertyBlock`과 수학적 타이트 쿼드 반경($r = \min(2, \sqrt{\ln(\text{opacity}/\text{cutoff})} + 0.01)$)을 적용해 `DrawProceduralIndirect`로 `FilterMode.Point` 큐브맵 면에 깊이를 기록합니다.
3. **`CSCalcViewData` + `RenderGaussianSplats.shader` (메인 패스)**:
   - `CSCalcViewData`에서 `SampleLevel(sampler_point_clamp, ...)`로 스플랫당 1회 큐브맵을 샘플링합니다(프래그먼트 큐브맵 샘플링 0회). 직교 접평면 1/9/17-tap PCF, 거리 비례 바이어스, Unity `Light` 색상·색온도·강도·범위·부드러운 역제곱 감쇠 및 리니어 색공간 조명을 적용한 뒤 40바이트 `SplatViewData`에 패킹합니다.
   - `RenderGaussianSplats.shader`는 사전 셰이딩된 `SplatViewData`를 그대로 래스터라이징하며, SRP Core 셰이더 의존성이 없어 URP·BiRP·HDRP 모두에서 컴파일됩니다.

```mermaid
---
title: 가우시안 스플래팅 그림자 파이프라인
---
%%{
  init: {
    'theme': 'base',
    'themeVariables': {
      'primaryColor': '#ffffff',
      'primaryTextColor': '#000',
      'primaryBorderColor': '#7C839D',
      'lineColor': '#5C6178',
      'secondaryColor': '#F4F6FB',
      'tertiaryColor': '#E9ECF5'
    }
  }
}%%

graph TD
    accTitle: 가우시안 스플래팅 그림자 파이프라인
    accDescr: 웨이브 압축 간접 드로우로 섀도우 큐브맵을 생성하고 CSCalcViewData에서 PCF 소프트 섀도우와 리니어 조명을 계산하는 2단계 GPU 파이프라인.

    subgraph "단계 1: 섀도우 큐브맵 생성"
        direction TB
        S1_Control["C#: GaussianSplatURPFeature & GaussianSplatShadowRenderer"]
        S1_CS1("Compute: CSCalcSharedLightData (m_SharedDataDirty일 때만 실행)")
        S1_Data1[("SharedLightData Buffer (40B/splat)")]
        S1_Result[/"Shadow Cubemap (D32_SFloat, Point)"/]

        S1_Control -- "Dispatch (변경 시)" --> S1_CS1
        S1_CS1 -- "writes" --> S1_Data1

        subgraph "Loop x6: 큐브맵 면별 반복 작업"
            direction TB
            S1_Reset("Compute: CSResetLightIndirectArgs")
            S1_CS2("Compute: CSCalcLightViewData (프러스텀 컬링 + 웨이브 압축)")
            S1_Data2[("LightViewData (36B) & IndirectArgs")]
            S1_HLSL("HLSL: ShadowCasterSplat.shader (DrawProceduralIndirect)")

            S1_Reset --> S1_CS2
            S1_CS2 -- "writes" --> S1_Data2
            S1_Data2 -- "reads" --> S1_HLSL
        end

        S1_Data1 -- "reads" --> S1_CS2
        S1_HLSL -- "face[i] 깊이 기록" --> S1_Result
    end

    subgraph "단계 2: 주 렌더링 및 컴퓨트 그림자 조명 적용"
        direction TB
        S2_Control["C#: GaussianSplatRenderSystem"]
        S2_CS("Compute: CSCalcViewData (PCF + 리니어 조명 + 거리 감쇠)")
        S2_Data1[("SplatViewData Buffer (40B/splat)")]
        S2_HLSL("HLSL: RenderGaussianSplats.shader")
        S2_Compose("HLSL: GaussianComposite.shader")
        S2_Result[/"Final FrameBuffer"/]

        S2_Control -- "Dispatch" --> S2_CS
        S2_CS -- "셰이딩 색상 기록" --> S2_Data1
        S2_Data1 -- "reads" --> S2_HLSL
        S2_HLSL --> S2_Compose
        S2_Compose -- "writes" --> S2_Result
    end

    S1_Result -- "SampleLevel (sampler_point_clamp)" --> S2_CS
```

## 1. 개요 (Overview)

본 문서는 Unity 6 URP 환경에서 가우시안 스플래팅(Gaussian Splatting) 모델에 동적 포인트 라이트 그림자와 조명을 적용하는 렌더링 파이프라인을 기술합니다. BiRP(Built-in RP) 및 HDRP 프로젝트와의 C#·셰이더 컴파일 호환성도 함께 유지합니다.

**주요 구성 요소:**

- **`GaussianSplatRenderer.cs` & `GaussianSplatRenderSystem`**: 스플랫 GPU 버퍼 및 기수 정렬(DeviceRadixSort)을 관리하며, 활성 `GaussianSplatShadowRenderer` 중앙 레지스트리(`FindObjectsByType` 제거), 그림자 비활성 시 1×1 더미 큐브맵 폴백, Fast Enter Play Mode 대응 `ResetStaticState`를 제공합니다.
- **`GaussianSplatShadowRenderer.cs`**: 재사용 가능한 `D32_SFloat` 섀도우 큐브맵 관리, `m_SharedDataDirty`/`m_LightDirty` 분리 추적, Unity `Light`(`LightType.Point`) 연동 및 `pointLightTransform` 하위 호환, PCF 품질·리니어 조명·거리 감쇠·선택적 정적 버퍼 지연 해제를 담당합니다.
- **`GaussianSplatURPFeature.cs`**: Unity 6 URP Render Graph에 섀도우 생성 패스와 주 스플랫 렌더링 패스를 삽입하고 `CommandBuffer` 기반 전역 상태를 관리합니다.
- **`SplatUtilities.compute`**:
  - `CSCalcSharedLightData`: SH를 제외한 경량 로더(`LoadSplatDataForShadows`)로 삭제·컷아웃 컬링 및 3D 공분산을 계산합니다.
  - `CSResetLightIndirectArgs`: 면별 인덱스 간접 드로우 인자를 초기화합니다.
  - `CSCalcLightViewData`: 면별 투영·프러스텀 컬링·웨이브 압축을 수행합니다.
  - `CSCalcViewData`: 스플랫별 PCF 소프트 섀도우(`SamplePointShadowCompute`), 부드러운 역제곱 거리 감쇠, IEC sRGB↔Linear 조명을 적용해 `SplatViewData`에 패킹합니다.
- **`ShadowCasterSplat.shader`**: `DrawProceduralIndirect`로 압축된 가시 스플랫을 알파 컷오프 기반 타이트 쿼드로 큐브맵 면에 깊이 렌더링합니다.
- **`RenderGaussianSplats.shader`**: 사전 셰이딩된 `SplatViewData`를 읽어 프래그먼트 그림자 샘플링 없이 고속 렌더링합니다.
- **`GaussianSplatting.hlsl`**: 공통 구조체(`SplatViewData` 40B, `SharedLightData` 40B, `LightViewData` 36B)와 `LoadSplatDataForShadows`를 제공합니다.

---

## 2. 섀도우 맵 생성 단계 (Shadow Map Generation Phase)

### 2.1. `GaussianSplatShadowRenderer.cs`

- **광원 연동 및 하위 호환**:
  - `pointLight`(`LightType.Point`, 선택) 할당 및 `syncUnityLightSettings` 활성화 시 위치, sRGB 색상, 리니어 색온도(CCT), 강도, `range`를 자동 동기화합니다.
  - `pointLight`가 비어 있으면 기존처럼 `pointLightTransform`으로 동작합니다.
- **Dirty 상태 분리 추적**:
  - `m_SharedDataDirty`: 에셋 해시, `splatCount`, `m_SplatScale`, `m_OpacityScale`, 편집 상태(`editDeletedSplats`, `editCutSplats`, `editModified`, `editSelectedBounds`), `GaussianCutout` 해시 변경을 감지합니다.
  - `m_LightDirty`: 광원 위치, 오브젝트 `localToWorldMatrix`, 큐브맵 해상도, 유효 Near/Far(동기화된 `pointLight.range` 포함), `shadowAlphaCutoff` 변경을 감지합니다.
  - PCF 품질·필터 반경·광원 색상·강도·밝기 조절 시에는 큐브맵을 다시 베이크하지 않고 유니폼만 갱신합니다.
- **큐브맵 6면 행렬**:
  - `GetLightViewMatrixForFace()`가 6개 면(`+X, -X, +Y, -Y, +Z, -Z`) 모두 $\det = +1$인 정상 회전 행렬과 D3D12/Vulkan/OpenGL 표준 큐브맵 UV 규약을 일치시키며, `GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(90f, 1.0f, near, far), true)`와 결합합니다.
- **간접 드로우 및 메모리 최적화**:
  - CPU에서 면당 1회 `_LightMVPMatrix`와 `_LightObjectMaxScale`을 사전 계산합니다.
  - 단일 `MaterialPropertyBlock`을 캐싱해 루프 내 GC 할당을 제거했습니다.
  - `releaseTransientBuffersWhenStatic` 옵션을 켜면 정적 베이크 후 4개의 별도 렌더 프레임이 지난 뒤 임시 GPU 버퍼를 안전하게 해제해 VRAM을 절약합니다.

### 2.2. `SplatUtilities.compute` (섀도우 커널)

- **`CSCalcSharedLightData`**: `_SplatDeletedBits`와 `IsSplatCut`에 해당하는 스플랫을 조기 제외하고, `LoadSplatDataForShadows`로 3D 공분산을 계산해 40바이트 `SharedLightData`에 저장합니다.
- **`CSResetLightIndirectArgs`**: `_LightIndirectArgs`를 `[6, 0, 0, 0, 0]`으로 초기화합니다.
- **`CSCalcLightViewData`**:
  1. `cutoff = max(_ShadowAlphaCutoff, 1/255)` 미만 불투명도 및 `[near, far]` 범위 밖 스플랫을 조기 컬링합니다.
  2. `CalcCovariance2D` / `DecomposeCovariance` 이전에 보수적 3D 공분산 트레이스 마진(`5.0 * _LightObjectMaxScale * sqrt(traceV)`)으로 프러스텀 밖 스플랫을 1차 제거합니다.
  3. 타이트 `quadRadius` 기반 2D NDC 겹침 검사를 통과한 스플랫만 uniform control flow 웨이브 연산(`WavePrefixCountBits` / `WaveActiveCountBits` / `WaveIsFirstLane` / `WaveReadLaneFirst`)으로 압축 기록합니다.

### 2.3. `ShadowCasterSplat.shader`

- `DrawProceduralIndirect`로 압축된 `_LightSplatViewDataOutput[instID]`만 실행됩니다.
- 쿼드 반경을 고정 `[-2, 2]` 대신 픽셀 생존 조건의 정확한 상한 $r = \min(2.0, \sqrt{\max(0, \ln(\text{opacity} / \text{cutoff}))} + 0.01)$로 축소해 시각 손실 없이 섀도우 래스터라이징 면적을 최대 ~65% 절감합니다.
- `ZWrite On`, `ColorMask 0` 설정으로 `D32_SFloat` `FilterMode.Point` 큐브맵 면에 깊이만 기록합니다.

---

## 3. 주 렌더링 및 컴퓨트 그림자 조명 단계

### 3.1. `CSCalcViewData` (`SplatUtilities.compute`)

- `_ShadowCubemap`(비활성 시 1×1 더미 큐브맵)과 스칼라 `uint _ShadowEnabled`(0/1)를 바인딩해 컴퓨트 셰이더 변형 폭증과 미바인딩 SRV 오류를 방지합니다.
- **`SamplePointShadowCompute(float3 worldPos)`**:
  - `[_LightNearPlaneGS, _LightFarPlaneGS]` 범위 밖이나 비어 있는 far 텍셀은 비차폐(`1.0`)로 처리해 정육면체 암흑 절단 현상을 제거했습니다.
  - 텍셀 월드 크기(`2.0 * currentLinearDepth / resolution`) 기반 동적 바이어스(`_ShadowBias + distanceBiasScale * texelWorldSize`)를 적용합니다.
  - 직교 접평면 기반 **Hard(1-tap)** / **Medium(9-tap 대칭 디스크)** / **High(17-tap 대칭 디스크)** PCF를 지원하며, 각 탭의 `max(abs(sampleVec))` 깊이를 사용해 큐브맵 면 모서리에서도 심리스하게 판정합니다.
- **색공간 보정 및 거리 감쇠**:
  - `enableDistanceAttenuation` 활성화 시 URP 방식의 부드러운 역제곱 감쇠(`windowAtten / (distSq + softeningSq)`)를 적용합니다.
  - `useLinearLighting` 활성화 시 IEC `FastSRGBToLinear` / `FastLinearToSRGB`로 리니어 공간에서 조명·그림자 밝기를 계산한 뒤 재인코딩하며, FP16 패킹 전 `col.rgb = min(col.rgb, 65000.0h)` 클램프로 `+Inf`/`NaN` 아티팩트를 방지합니다.

### 3.2. `RenderGaussianSplats.shader` & `GaussianComposite.shader`

- `RenderGaussianSplats.shader`는 40바이트 `SplatViewData`를 읽어 프래그먼트 그림자 샘플링과 SRP Core 의존성 없이 고속 렌더링합니다.
- `GaussianComposite.shader`가 `_GaussianSplatRT`를 `GammaToLinearSpace`로 최종 컬러 타깃에 합성합니다.

---

## 4. 구현된 주요 기능 및 개선 사항

- **정확성·안정성**:
  - 큐브맵 `+Y` 면 X축 반전 수정(`right = Vector3.right`, 6면 모두 $\det = +1$).
  - `NullReferenceException` 전면 방어, 비-Point `Light` 검증, BiRP/HDRP 컴파일 호환성 확보.
  - 삭제/컷아웃 스플랫 그림자 컬링 및 Transform·투명도·편집·컷아웃·`Light.range` 전체 Dirty 추적.
  - 큐브맵 `FilterMode.Point` 강제 및 구조체 `float opacity` 정렬(36B/40B).
- **GPU·CPU·VRAM 성능**:
  - 그림자 샘플링을 프래그먼트에서 `CSCalcViewData`로 이동(프래그먼트 중복 페치 100% 제거, `SplatViewData` 52B → 40B).
  - `SharedLightData` 52B → 40B 경량화 및 광원 이동 시 `CSCalcSharedLightData` 재실행 스킵.
  - 웨이브 기반 프러스텀/알파 컬링 + `DrawProceduralIndirect` + 수학적 타이트 쿼드 반경 적용.
  - 중앙 레지스트리 등록(`FindObjectsByType` 제거), `MaterialPropertyBlock` 캐싱, 선택적 정적 버퍼 지연 해제.
- **조명·그림자 품질**:
  - 1/9/17-tap 직교 접평면 PCF 소프트 섀도우 및 거리 비례 바이어스.
  - IEC sRGB↔Linear 리니어 조명 보정 및 FP16 오버플로우 보호.
  - Unity `Light`(`LightType.Point`) 색상·색온도(CCT)·강도·범위·역제곱 거리 감쇠 연동.
- **에디터 편의성**:
  - Scene 뷰 기즈모(`showShadowGizmos`)로 광원 중심, `+X/+Y/+Z` 큐브맵 축, Near/Far 정육면체 경계, 구형 거리 감쇠 반경 시각화.
  - `GaussianSplatShadowRenderer.cs.meta`의 `defaultReferences`를 통한 `ShadowCasterSplat.shader` 자동 바인딩.

### 향후 확장 가능 사항:

- **다중 오브젝트 및 Render Graph 정식 통합**:
  - 여러 `GaussianSplatRenderer`를 단일 섀도우 큐브맵에 함께 렌더링하고 `renderGraph.ImportTexture(RTHandle)`로 리소스 의존성 관리.
- **Unity 메시 ↔ 3DGS 상호 그림자**:
  - 일반 불투명 메시를 섀도우 큐브맵에 함께 기록(Mesh → 3DGS)하고, URP Lit / ShaderGraph에서 `_ShadowCubemap`을 샘플링(3DGS → Mesh).
- **추가 광원 및 반투명 3DGS 특화 그림자**:
  - Directional(CSM), Spot 및 다중 포인트 라이트 지원.
  - Stochastic Alpha + PCF 또는 누적 광학 깊이(Transmittance) 기반 반투명 섀도우 맵 확장.
- **추가 에디터 도구**:
  - 전용 `CustomEditor` 및 큐브맵 6면 실시간 프리뷰 인스펙터 추가.
