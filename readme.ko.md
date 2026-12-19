<div align="center">

# Unity Gaussian Splatting — 다중 광원 그림자

[English](./readme.md) · **한국어**

![Unity 6](https://img.shields.io/badge/Unity-6000.0.81f1-black?logo=unity)
![Render Pipelines](https://img.shields.io/badge/Pipelines-URP%2017%20%7C%20HDRP%2014%20%26%2017%20%7C%20BiRP-blue)
![Graphics APIs](https://img.shields.io/badge/APIs-D3D12%20%7C%20Vulkan-orange)
![License](https://img.shields.io/badge/License-MIT-green)

[aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0 기반으로 결정론적 볼류메트릭 다중 광원 그림자(QTSM)와 Unity 메시 양방향 그림자를 추가한 포크입니다.

![Unity 6 URP 양방향 QTSM 점 광원 그림자](./docs/Images/qtsm_hero.jpg)
*Unity 6 URP에서 단일 Compute Tile QTSM 베이크로 3DGS 조각상 3개(447,294 스플랫)와 Unity 메시가 서로 그림자를 주고받는 모습.*

</div>

---

## 시각 비교

### 최종 렌더링 (Sorted Blended)

| 그림자 꺼짐 (Shadow Off) | 기존 Stochastic Depth | Compute Tile QTSM (기본값) |
| :---: | :---: | :---: |
| ![그림자 꺼짐](./docs/Images/compare_shadow_off.jpg) | ![기존 Stochastic Depth](./docs/Images/compare_stochastic.jpg) | ![Compute Tile QTSM](./docs/Images/qtsm_hero.jpg) |

### 그림자 마스크 (볼류메트릭 투과율)

| 기존 Stochastic Depth 마스크 (이진 0/1) | Compute Tile QTSM 마스크 (4-분위수 볼류메트릭) |
| :---: | :---: |
| ![기존 Stochastic Depth 마스크](./docs/Images/mask_stochastic.jpg) | ![Compute Tile QTSM 마스크](./docs/Images/mask_qtsm.jpg) |

---

## 주요 기능

- **타일 기반 QTSM (기본 백엔드):** `ShadowBackendMode.QuantileTransmittance`는 [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute)에서 웨이브 연산 없이 셰이더 모델 5.0으로 스플랫을 8×8 타일에 분류합니다. 각 픽셀은 16개 적응형 깊이 구간에 Q16.16 고정소수점 Beer–Lambert 광학 깊이를 순서 무관하게 누적하고, τ = 0.02, 0.10, 0.35, 1.40에 도달하는 4개 깊이를 `RGBAHalf` `Texture2DArray`(`RGBAFloat` 폴백)에 저장한 뒤 2×2 이중선형 보간으로 샘플링합니다. 대규모 씬(250만 스플랫 초과)에서는 타일 한도(1,024 / 512 / 256)와 512×512 해상도 상한을 자동 적용해 GPU TDR을 방지합니다. 기존 `StochasticDepth` 백엔드도 인스펙터에서 선택할 수 있습니다.
- **Sorted Blended 및 Stochastic + Temporal:** **Sorted Blended**는 3×3 양방향 깊이 평활화, 3×3 가중 평면 피팅 법선, 저알파 번짐 마스킹, 광원 방향 깊이 분산 바이어스를 적용해 시간 필터 없이 깔끔한 경계를 만듭니다. **Stochastic + Temporal**은 선형 공간에서 음영을 계산한 뒤 이전 프레임을 재투영하며 필요 시 전용 `D32_SFloat` 깊이 타깃을 사용합니다.
- **Unity 메시 양방향 그림자:** [ShadowCasterMesh.shader](./package/Shaders/Resources/ShadowCasterMesh.shader)의 패스 4–7(불투명, 컷아웃, 양면, 스킨드 메시, HDRP Lit 알파 컷오프·리매핑)로 메시의 선형 깊이 배열(`R32_SFloat`)을 함께 기록합니다. `enableMeshShadowReceiving`을 켜면 메시 패스가 [`GS_EvaluateMultiLightMeshReceive`](./package/Shaders/Resources/GaussianShadowCommon.hlsl)(커스텀 셰이더용 광원별 헬퍼는 [`SampleGaussianSplatOnlyLightShadow`](./package/Shaders/Resources/GaussianShadowCommon.hlsl))로 스플랫 투과율만 샘플링해 메시 자체 그림자를 방지하며, MSAA 최근접 깊이 리졸브와 XR 싱글패스/멀티패스를 지원합니다.
- **디퍼드 그림자 처리·디노이저·디버그 뷰:** 수신면 기울기 바이어스, IGN 회전 푸아송 PCF, 선택적 `1 − T` 가중 PCSS, à-trous 양방향 디노이저, 절반 해상도 양방향 업샘플링, 색조·베이크 보존·원거리 페이드([GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader)) 및 `Depth`, `Normal`, `DepthVariance`, `RawShadow`, `DenoisedShadow` 디버그 뷰를 제공합니다.

---

## 성능 측정 및 지원 환경

**Unity `6000.0.81f1` URP** 실측 (`1920×1080`, NVIDIA GeForce RTX 3080, 조각상 3개 총 447,294 스플랫 + Plane + Capsule, GPU 동기화 기준 중앙값):

| 구성 | D3D12 | Vulkan | Shadow RT VRAM |
| --- | ---: | ---: | ---: |
| Sorted Blended / QTSM 1024 (정적 캐시) | `12.22 ms` (`81.8 FPS`) | `12.22 ms` (`81.8 FPS`) | `149.5 MB` |
| Sorted Blended / QTSM 1024 (매 프레임 동적 베이크) | `17.40 ms` (`57.5 FPS`) | `15.36 ms` (`65.1 FPS`) | `151.4 MB` |
| Sorted Blended / QTSM 512 (매 프레임 동적 베이크) | `14.28 ms` (`70.0 FPS`) | `13.99 ms` (`71.5 FPS`) | `52.4 MB` |
| Stochastic + Temporal / QTSM 1024 (정적 캐시) | — | `4.22 ms` (`237.0 FPS`) | `149.5 MB` |
| Stochastic + Temporal / QTSM 1024 (매 프레임 동적 베이크) | `11.44 ms` (`87.4 FPS`) | `8.90 ms` (`112.4 FPS`) | `151.4 MB` |
| Stochastic + Temporal / QTSM 512 (매 프레임 동적 베이크) | `7.78 ms` (`128.6 FPS`) | `7.37 ms` (`135.6 FPS`) | `52.4 MB` |

### 렌더 파이프라인별 비교 (D3D12, QTSM 1024)

동일 씬 (`1920×1080`, RTX 3080, D3D12, 447,294 스플랫, 양방향 메시 그림자 및 디노이저 활성):

| 렌더 파이프라인 | Sorted Blended (정적 캐시) | Sorted Blended (동적 베이크) | Stochastic + Temporal (동적 베이크) |
| --- | ---: | ---: | ---: |
| **BiRP** | `11.24 ms` (`89.0 FPS`) | `17.57 ms` (`56.9 FPS`) | `10.54 ms` (`94.9 FPS`) |
| **URP 17** | `12.79 ms` (`78.2 FPS`) | `18.16 ms` (`55.1 FPS`) | `11.81 ms` (`84.7 FPS`) |
| **HDRP 17** | `17.97 ms` (`55.7 FPS`) | `26.42 ms` (`37.8 FPS`) | `25.24 ms` (`39.6 FPS`) |

- **렌더 파이프라인:** Unity `6000.0.81f1`의 **URP 17**, **HDRP 17**, **빌트인 렌더 파이프라인(BiRP)**에서 메시와 스플랫이 서로 그림자를 주고받는 Compute Tile QTSM 다중 광원 그림자를 지원합니다. BiRP는 Direct3D 12에서 검증했습니다. **HDRP 14**도 지원합니다.
- **Unity 버전:** `package/package.json`은 업스트림의 `2022.3` 최소 버전을 유지합니다. 이 포크의 그림자 파이프라인은 Unity `6000.0.81f1`에서 검증했으며 URP 17 / HDRP 14 이상은 Unity 6가 필요합니다.
- **그래픽스 API:** **Direct3D 12**와 **Vulkan**에서 동일한 렌더링 품질과 타일 오버플로 `0`을 검증했습니다. [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) 자체는 웨이브 연산 없는 Shader Model 5.0이지만, 업스트림 v2.0.0 스플랫 렌더러(`GaussianSplatUtilities.compute` / `DeviceRadixSort.hlsl`)가 SM 6.0 웨이브 연산(`wavebasic` / `waveballot`)을 요구하므로 전체 스플랫 렌더링에는 **D3D12, Vulkan 또는 Metal**이 필요합니다 (Direct3D 11 및 OpenGL Core에서는 스플랫이 출력되지 않습니다).

### 그림자 리소스 예산

[그림자 리소스 예산 및 벤치마크 방법](./docs/shadow-resource-budget.md) 문서(영문)에는 소스 코드로 계산한 GPU 메모리 추정치가 있습니다. 실측값은 아닙니다. 소스 위치와 앞으로 다중 광원 벤치마크를 측정할 방법도 정리했습니다.

- **버퍼(추정):** Sorted 렌더링은 스플랫당 약 `116 B`를 씁니다. QTSM 베이크 중에는 그림자를 드리우는 스플랫당 약 `100 B`와 고정 타일 버퍼 약 `8 MiB`가 더 필요합니다. 447,294 스플랫에서는 QTSM 없이 약 `49.6 MiB`, QTSM 포함 약 `100.5 MiB`입니다. 1,600만 스플랫에서는 각각 약 `1,774 MiB`와 `3,308 MiB`입니다. 텍스처는 포함하지 않았습니다.
- **QTSM 텍스처(추정):** 점 광원 하나를 1024로 쓰면 약 `120–128 MiB`입니다. 게시 슬라이스가 6개 이하면 1024를 쓰고, 6개를 넘으면 512(`RGBAHalf`) 또는 256(`RGBAFloat`)으로 낮춥니다. 다중 광원 최대 구성의 QTSM 텍스처는 512에서 약 `114–116 MiB`, 256에서 약 `52.5–53 MiB`입니다. QTSM 그림자는 전체 스플랫 16,776,960개까지 지원합니다.
- **다중 광원:** 다중 광원 성능은 **아직 측정하지 않았습니다**. 위 표는 점 광원 하나를 기준으로 측정했습니다. 실측값 `149.5 MB` Shadow RT의 세부 내역은 공개되지 않았습니다.

---

## 빠른 시작

### 설치 (UPM)

Unity Package Manager에서 **+ → Install package from git URL...**을 선택합니다. 안정판을 설치하려면 아래 주소를 사용하세요.

```text
https://github.com/paiams/UnityGaussianSplatting-Shadow.git?path=/package#v2.0.0-shadow.2
```

**Indoor Walk Tools**, 접촉 그림자와 최신 조명 추출기를 사용하려면 아래 개발 브랜치 주소로 설치하세요. 업데이트할 때마다 내용이 달라질 수 있습니다.

```text
https://github.com/paiams/UnityGaussianSplatting-Shadow.git?path=/package#develop
```

### 씬 설정

1. 바이너리 3DGS `.ply`, `.spz`, `.gltf`, `.glb` 또는 번들 `.sog` 파일을 `Assets/StreamingAssets`에 넣습니다. 게임 오브젝트에 `GaussianSplatRenderer`를 추가하고 파일을 **PLY / SPZ / glTF / GLB / SOG** 필드로 끌어다 놓습니다.
2. *(선택)* 투명도 처리 방식을 바꾸려면 `GaussianSplatRenderingOptions`를 추가해 **Sorted Blended** 또는 **Stochastic + Temporal**을 선택합니다.
3. 씬에 `GaussianSplatShadowRenderer`를 하나 추가합니다. 점 광원 하나만 사용하려면 `pointLight`에 할당합니다. 활성 스플랫 렌더러는 자동으로 수집됩니다.
4. **URP:** 렌더러에 `GaussianSplatURPFeature`를 추가합니다. **HDRP:** Custom Pass Volume에 `GaussianSplatHDRPPass`를 추가하고 Injection Point를 **BeforeTransparent**로 설정합니다. **BiRP**에서는 카메라가 스플랫 렌더링 패스를 자동으로 실행합니다.

**지원 소스 포맷:** `.ply`(바이너리 3DGS), `.spz` 1~4 버전, `KHR_gaussian_splatting`을 사용하는 `.gltf`/`.glb`(기본 비압축 확장, POINTS 프리미티브, 씬 노드 변환, SH 0~3차), 번들 `.sog`(v1~v3; 비번들 SOG는 `GaussianSplatSogReader` API로 읽을 수 있음). SPZ v4 확장 레코드는 파싱하며, RUB가 아닌 좌표계 확장과 압축·미지원 glTF 확장은 명확한 오류로 거부합니다. SOG WebP 텍스처는 선택적 MIT `com.netpyoung.webp` 0.3.22 Unity 패키지가 필요하고, PNG/JPEG SOG 텍스처는 추가 패키지 없이 동작합니다. 또는 PlayCanvas SplatTransform으로 SOG를 SPZ/PLY로 변환하세요.

[선택 사항인 WebP 설치 및 플레이어 검사](./docs/sog-webp.md) · [라이선스가 있는 Unity 에디터의 로컬 검사 및 선택적 CI](./docs/unity-gates.md)

### 스트리밍 및 LOD

편집 모드에서 **Tools → Gaussian Splats → Create Streaming Demo**를 선택하고 Play를 누르세요. 외부 스캔 없이 구체와 매듭이 나타납니다. **Splat Budget**을 `256`으로 낮추면 두 모델 모두 낮은 LOD로 전환되고, `0`으로 바꾸면 둘 다 해제됩니다. 직접 준비한 Gaussian PLY는 [오프라인 분할 도구](./docs/streaming-lod.md#split-a-gaussian-ply-offline)로 매니페스트와 청크 파일을 생성하세요.

여러 방 규모의 스캔에는 `GaussianSplatStreamingVolume`을 추가하고 **Manifest Path**에 청크 경계와 LOD 소스 목록을 담은 JSON 매니페스트를 지정합니다. 플레이 모드에서 화면에 보이는 청크를 우선하고, 활성 광원 근처에서 그림자에 영향을 주는 화면 밖 청크도 고려해 스플랫 예산 안에서 LOD를 선택합니다. **Sorted Blended**는 로드한 모든 청크를 함께 정렬하며 소량의 스플랫을 내릴 때 공유 GPU 버퍼를 재사용합니다. [스트리밍 및 LOD](./docs/streaming-lod.md)

### Scene Setup Wizard

**Tools → Gaussian Splats → Scene Setup Wizard**를 열면 씬을 진단하고, 스플랫 렌더러 생성·소스 지정, 섀도우 렌더러 생성, 자동 광원 탐색 설정, Light & Probe Auto-Extractor 실행을 한 창에서 처리합니다. 카메라와 광원 자체는 바꾸지 않습니다.

### GS Light & Probe Auto-Extractor

**Tools → Gaussian Splats → Light & Probe Auto-Extractor** 메뉴를 열거나, 로딩이 끝난 `GaussianSplatRenderer`에서 **Extract Lights & Probes...**를 클릭합니다. 표준 `.ply`, `.spz` 씬은 다시 학습할 필요가 없습니다. BiRP, URP, HDRP에서 스플랫만 따로 360° 큐브맵으로 캡처하고 GPU에서 수집한 밝은 스플랫 샘플을 묶어 광원을 찾습니다.

플레이 영역을 지정한 뒤 **Analyze Scene**을 클릭해 추출된 광원을 검토합니다. **Apply to Scene**을 누르면 Unity 실시간 광원을 만들고 기본 역할인 `ShadowCatcher`로 `GaussianSplatShadowRenderer`에 추가합니다. Custom `ReflectionProbe`용 큐브맵은 에셋으로 저장됩니다. 다시 적용하면 생성된 리그가 갱신되고 직접 추가한 그림자 광원 항목은 유지됩니다. 환경광(HDRP에서는 HDRI Sky)과 Unity의 `LightProbeGroup` 베이크는 선택 사항입니다. 적용할 때마다 씬 변경 사항을 한 번에 실행 취소하거나 다시 실행할 수 있습니다. 가져온 큐브맵은 다시 실행할 때 참조를 복원할 수 있도록 출력 폴더에 남습니다.

**Apply to Scene**으로 새로 만든 `ShadowCatcher`는 스캔에서 측정한 환경광과 그림자가 맺히는 지점에 도달한 각 광원의 밝기에 따라 그림자 강도를 나눕니다. 광량을 낮추면 그림자도 옅어지고, **Shadow Strength**는 강도의 상한이 됩니다. 환경광 적용 옵션을 꺼도 그림자 강도는 이렇게 계산합니다. 기존 항목, 수동으로 추가한 광원과 `AutoSceneLights`는 이전처럼 그림자를 개별 적용합니다. 새 항목도 **Catcher Ambient Luminance**를 0으로 설정하면 이전 방식으로 돌아갑니다.

균등하게 배치한 캡처 지점이 가구 안에 들어가거나 방 하나가 빠진다면 **Custom Sample Positions**를 켜고 월드 좌표 2~4개를 입력하세요. **Analyze Scene**을 누른 뒤 씬 뷰의 번호로 광원과 실제 등기구를 대조합니다. **World Position**과 **Range**를 조정하거나 후보의 선택을 해제할 수 있습니다. 범위 밖이라는 안내가 떠도 창밖의 빛이라면 그대로 둘 수 있습니다.

### 충돌 메시 생성

편집 모드에서 PLY 또는 SPZ 로딩이 끝난 렌더러 하나를 선택하고 **Tools → Gaussian Splats → Create Collision Proxy**를 누르세요. 정적 `MeshCollider`와 별도의 메시 에셋이 생성됩니다. 바닥과 출입구를 확인하고 충돌 레이어를 지정한 뒤 씬을 저장하세요. 이후 스캔을 수정해도 충돌체는 따라 바뀌지 않습니다. 실행 취소 시 오브젝트만 제거하고 다시 실행을 위해 에셋은 남깁니다.

### Indoor Humanoid Walk

이 체크아웃에서 **Samples → Indoor Humanoid Walk**를 가져옵니다. 준비한 Humanoid를 충돌 바닥 위에 놓고 Animator가 있는 최상위 오브젝트를 선택한 뒤 **Tools → Gaussian Splats → Indoor Walk → Prepare Selected Humanoid**를 누릅니다. 반복 재생할 대기·걷기 클립과 바닥·카메라 장애물 레이어, 메인 카메라를 지정하세요. WASD나 방향키로 걷고 Q/E 또는 우클릭 드래그로 회전합니다. R을 누르면 출발 위치로 돌아옵니다. 새 Input System과 기존 입력을 모두 지원합니다.

정렬된 단층 실내에서 기존 바닥을 유지하거나 **Indoor Walker**를 선택해 [Fit Walkable Floor](./package/Samples~/IndoorWalk/README.md#fit-a-walkable-floor)로 바닥을 만듭니다. 로컬 Gaussian PLY에서는 PlayCanvas SplatTransform으로 [편집 가능한 장애물 상자](./package/Samples~/IndoorWalk/README.md#obstacle-boxes-from-a-ply)도 생성할 수 있습니다. 출구와 가구를 확인하고 씬을 저장하세요. 따라가기 카메라는 모서리에서 근거리 클리핑 거리를 조절합니다. 플레이어에 추가 의존성이 생기지 않습니다. [추가 실내 두 곳의 플레이 검증과 한계](./docs/indoor-transfer.md)

신발이 한 스킨드 메시여도 뒤꿈치와 앞꿈치에 접촉점을 만듭니다. **Contact Shadow Soles**와 **Contact Shadow Casters**를 합쳐 최대 4개까지 처리하며 기존 메시가 우선입니다. 스캔, 캐릭터, 모션은 패키지에 포함되지 않습니다. [샘플 설정과 보정](./package/Samples~/IndoorWalk/README.md) · [Windows 플레이 검증과 한계](./docs/indoor-walk.md)

### Hybrid Reference Demo

Package Manager에서 **Samples → Hybrid Reference Demo**를 가져온 뒤 **Tools → Gaussian Splats → Hybrid Demo → Build Rig**를 선택합니다. 3DGS 배경에서 메시 캐릭터를 움직이며 **Unshadowed**, **Proxy-Only**, **Multi-Light QTSM**을 비교할 수 있습니다. 같은 메뉴에서 렌더 파이프라인 설정을 검사하고, 배경용 Light & Probe Auto-Extractor를 열고, 두 포즈를 2×3 비교 이미지와 매니페스트로 저장할 수 있습니다. [샘플 설정 및 조작법](./package/Samples~/HybridReferenceDemo/README.md)

새로 만든 리그는 걷거나 방향을 바꿀 때 디딘 발을 바닥에 고정합니다. **Collision Floor**를 스캔의 바닥에 맞추세요. 발과 바닥 참조가 없는 기존 리그는 이전 보행을 유지합니다. [카페 실험과 한계](./docs/cafe-grounding.md)

### 다중 광원 설정

기본 QTSM 백엔드에서는 렌더러 하나가 **점 광원 2개**(각 6면), **방향 광원 1개**(카메라에 맞춘 캐스케이드 2개), **스폿 광원 4개**(각 1슬라이스)까지 처리합니다. 기본값인 `LightDiscoveryMode.Manual`에서는 우선순위가 높은 광원부터 `shadowLights`에 추가합니다. 목록을 비우면 기존 단일 점 광원 설정을 사용합니다. `AutoSceneLights`를 선택하면 씬에서 그림자를 켰고 강도가 0보다 큰 활성 광원을 찾습니다. 방향 광원을 먼저 선택하고 나머지는 카메라와 가까운 순서로 선택합니다.

스플랫에 조명을 적용하려면 `ShadowLightRole.DynamicLit`을, 촬영 당시의 색을 유지하면서 그림자가 지는 부분만 어둡게 하려면 `ShadowCatcher`를 선택합니다. 수동으로 추가한 광원의 기본값은 `DynamicLit`과 그림자 강도 1이며, 자동으로 찾은 광원의 기본값은 `ShadowCatcher`와 강도 0.85입니다.

두 경우 모두 기본 베이크 모드는 `ShadowLightBakeMode.FullBidirectionalQtsm`입니다. 렌더러는 스플랫 투과율을 캐시하고 메시가 움직이면 메시 깊이를 별도로 갱신합니다. 스플랫을 다시 구울 때 프레임당 처리하는 슬라이스 수(`maxDirtySlicesPerFrame`)의 기본값은 6입니다. 메시가 스플랫에 드리우는 그림자만 필요하면 해당 광원에서 `MeshToSplatOnly`를 선택하고 `enableMeshShadowCasting`을 켭니다. 이 광원에서는 스플랫 베이크를 건너뛰므로 스플랫이 그림자를 드리우지 않습니다.

**접촉 그림자 옵션.** QTSM에서 `ShadowCatcher`와 메시 그림자 투사를 켠 뒤 `contactShadowCasters`에 고정된 형태의 `MeshRenderer`를, `contactShadowSoles`에 발 뼈를 따라 움직이는 접촉점을 지정합니다. 접촉점은 신발 바닥에 놓고 X와 Z 크기를 각각 접촉면의 폭과 길이에 맞추세요. 광원 수와 관계없이 한 마스크에서 기존 메시를 우선으로 총 4개까지 처리합니다. `contactShadowLayers`에는 트리거가 아닌 바닥 충돌체를 포함하고 캐릭터와 소품은 제외하세요. 물체가 들리면 그림자가 옅어집니다. 두 목록을 모두 비우거나 `contactShadowStrength`를 0으로 설정하면 꺼집니다. Unity 3D 물리가 필요합니다.

<details>
<summary><strong>주요 인스펙터 기본값 (<code>GaussianSplatShadowRenderer</code>)</strong></summary>

새 [GaussianSplatShadowRenderer](./package/Runtime/GaussianSplatShadowRenderer.cs) 컴포넌트의 기본값입니다.

| 설정 | 기본값 |
| --- | --- |
| `shadowBackendMode` | `QuantileTransmittance` |
| `shadowCubemapResolution` | `1024` |
| `lightNearPlane` / `lightFarPlane` | `0.5` / `100.0` |
| `shadowBias` / `shadowNormalBias` / `shadowVarianceBias` | `0.01` / `1.25` / `2.0` |
| `shadowSoftnessQuality` / `pcfFilterRadius` | `Medium` / `1.5` |
| `receiverDepthAlphaCutoff` / `receiverDepthAlphaPower` | `0.0` / `1.0` |
| `enablePCSS` / `lightRadius` | `false` / `0.15` |
| `enableDenoiser` / `denoiserNormalPower` | `true` / `6.0` |
| `halfResShadow` | `false` |
| `enableMeshShadowCasting` / `enableMeshShadowReceiving` | `true` / `false` |
| `meshShadowStrength` | `0.75` |
| `contactShadowCasters` / `contactShadowSoles` | 두 목록 모두 비어 있음(꺼짐) |
| `contactShadowLayers` / `contactShadowStrength` | 모든 레이어 / `0.95` |
| `debugViewMode` | `None` |

</details>

---

## 크레딧 및 라이선스

- [aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0 (MIT License) 기반입니다.
- 이 포크에 추가된 그림자 파이프라인 코드는 **MIT License**를 따릅니다. 단, `.ply` 에셋 생성에 사용하는 원본 [3D Gaussian Splatting](https://github.com/graphdeco-inria/gaussian-splatting) 학습 코드의 라이선스 조건은 별도로 확인해야 합니다.
