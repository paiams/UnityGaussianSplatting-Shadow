# UnityGaussianSplatting-Shadow 최종 목표 및 로드맵

> **작성:** 2026-12-09 · **방향 재정리:** 2026-12-12 · **기준:** `feature/hybrid-reference-demo` (`7675530`)

---

## 1. 목표: 촬영한 공간을 걸을 수 있는 게임 씬으로 만들기

> 표준 `.ply` / `.spz`를 불러오면 Unity 메시 캐릭터가 촬영된 공간에 서 있는 것처럼 보이고, 장애물을 피해 그늘과 밝은 곳을 오갈 수 있어야 한다. 배경을 다시 학습하거나 그림자용 메시를 만들지 않고, RT 코어도 요구하지 않는다. 충돌과 길 찾기에는 단순한 비가시 프록시를 허용한다.

### 플레이 화면을 기준으로 삼는다

1. **검출기 튜닝은 보류한다.** 밝은 영역은 검토할 후보이지 모두 켜야 할 조명이 아니다. 카페의 마지막 전구를 찾기 위한 임계값 조정이나 새 검출기는 실제 플레이 화면의 문제가 검출 누락으로 좁혀질 때만 재개한다.
2. **수동 기준 씬을 먼저 만든다.** 원본과 자동 추출 결과를 보존한다. 예제 태양·손전등·조각상·바닥 렌더러를 빼고, 통로에 충돌체와 보행 경로를 잡는다. 환경광·반사·재질을 맞춘 뒤 주광원 1~2개만 `ShadowCatcher`로 연결한다. `DynamicLit`은 새로 연출하는 빛에만 쓴다.
3. **접지와 조명을 분리해서 확인한다.** 디딘 발의 위치와 발밑 그늘을 먼저 고정한다. 같은 자세에서 직접광을 바꾸고, 스캔만 캡처한 큐브맵으로 추정한 방향과 색을 비교한다. 지점별 확산광 SH는 구간별 차이가 화면에 보일 때 보간을 검토한다. 반사와 직접광을 중복 계산하지 않는다.
4. **그림자를 만들 광원만 추린다.** 경로에서 캐릭터에 미치는 영향, 가림, 전환 안정성, 파이프라인별 광원 한도를 함께 본다. 후보 개수와 실시간 조명·QTSM 예산은 별개다.
5. **다른 스캔에서도 확인한 뒤** 충돌 자동 생성, 성능·파이프라인 검증, 원클릭 설정, 대규모 맵 순으로 확장한다.

### 첫 판정: 카페에서 같은 동선을 30초 걷기

- 카메라·노출·재질·환경광·반사·포즈를 고정하고 **저장된 자동 직접광 / 수동 직접광**을 비교한다. 그림자만 끈 대조군으로 발밑 접지와 몸의 가림을 구분하고, 캐릭터를 치웠을 때 GS 원본 색이 유지되는지도 본다.
- 통로, 기둥 그늘, 창가에서 발과 바닥이 닿는지, 밝기와 색 변화가 자연스러운지, 이동·Play 진입 때 조명이나 그림자가 튀지 않는지 확인한다. 한 장의 정지 화면이나 컴파일 성공만으로 통과시키지 않는다.
- **수동도 어색하면** 바닥 정렬·카메라·재질·광량·그림자 합성을 먼저 고친다. **수동은 자연스럽고 자동만 어색하면** 같은 지점에서 간접광과 직접광을 하나씩 바꿔 원인을 좁힌다. 이후 다른 실내·실외 스캔에서 수동 수정 횟수와 준비 시간, 프레임 비용도 기록한다.

**2026-12-12 · [광량에 따른 그림자 배분](cafe-walk.md)** — 기둥 뒤의 빛은 캐릭터에 그늘을 만들었다. 새로 추출한 `ShadowCatcher`에 광량과 환경광을 반영하자 긴 겹그림자가 줄었지만 발밑도 옅어졌다.

**2026-12-12 · [카페 접지와 조명 실험](cafe-grounding.md)** — 디딘 발을 고정하고 바닥 충돌체에 닿는 신발과 소품에 짧은 그림자를 더했다. 수동 광원과 기둥 차광은 별도로 비교했다. 다음 검증 대상은 바닥이 고르지 않은 다른 스캔과 실제 애니메이션 캐릭터다. 같은 설정으로 발을 떼고 돌아설 때도 접지감이 유지되는지, 플레이 영역을 준비하는 데 얼마나 걸리는지 확인한다.

### 경쟁 구도 대비 차별점
- **vs XGRIDS LCC Unity SDK:** 폐쇄형 상용 포맷(`LCC`)·URP 편향 대비 → **MIT 오픈소스 + 표준 `.ply`/`.spz` + BiRP/URP/HDRP 3종 패리티**.
- **vs Splat Box Editor:** 유료 에디터 도구·일반 Shadow Mapping 대비 → **4-Quantile Beer–Lambert 투과율 기반 Compute Tile QTSM**으로 나뭇잎·철망·반투명 경계 보존.
- **vs Unity Gaussian Ray Tracing / NVIDIA 3DGRT:** DX12/Vulkan RT 코어 필수·HDRP 전용·BVH 비용 대비 → **SM 5.0 wave-free Compute QTSM**으로 RT 코어 없이 D3D12/Vulkan + MSAA + XR 동작.
- **vs UnitySplats / OpenGS / PlayCanvas / SplatXR:** 단방향 그림자·프록시 메시 의존(발밑 붕뜸·박스 그림자) 대비 → **프록시 메시 없는 실제 스플랫 깊이/투과율 기반 양방향 그림자 + 원본 색 보존 `Shadow Catcher` + 정적 QTSM(0 ms)/동적 메시 뎁스 분리 캐싱**.

### 보완할 핵심 과제 (현재 약점)
1. **초기 씬 셋업 마찰(UX):** `.ply`/`.spz` 임포트 → 광원 위치·색 매칭 → `ReflectionProbe`/`LightProbe` 베이크 → 충돌 콜라이더 세팅을 원클릭 자동화로 단축 필요.
2. **실제 스캔에서의 품질 검증:** 관절형 메시 샘플은 비교 도구다. 실제 실내 동선과 `SkinnedMesh` 캐릭터에서도 같은 품질이 나오는지는 별도로 확인한다.
3. **대규모 게임 맵 확장성:** 단일 `.ply`/`.spz` 로드는 방 1~2개 규모에 최적화되어 있으며, 대형 스테이지 대응을 위해 중장기적으로 `.sog` / glTF `KHR_gaussian_splatting` / 청크 LOD 스트리밍 검토 필요. (기본 `.sog`·glTF 로더와 SPZ v4 확장 파싱은 구현됨. 청크/LOD 스트리밍은 남음.)

### Anti-Goals (피해야 할 방향)
- 자체 Relightable 3DGS 파이썬 학습 레포 구축
- 3DGS 자체의 스켈레탈 리깅·파괴 엔진화 (동적 캐릭터·파괴는 Unity 메시가 담당)
- HDRP DXR 전용 3DGRT 전면 전환 (최대 강점인 범용성·SM 5.0·3종 파이프라인 패리티 훼손)

---

## 2. 게임 씬 아키텍처 원칙 (하이브리드 역할 분담)

| 구성 요소 | 담당 | 핵심 원칙 |
|---|---|---|
| **정적 배경 (80~90%)** | **3DGS (`.ply` / `.spz`)** | 촬영된 초실사 비주얼과 원래 조명 분위기를 그대로 유지 (재학습 불필요) |
| **동적·리깅·파괴 (10~20%)** | **Unity 표준 메시** | 스켈레탈 애니메이션, 물리 파괴, 랙돌, VFX, 게임플레이는 엔진 네이티브 기능 그대로 활용 |
| **물리 충돌 / NavMesh** | **거친 Proxy Collider** | 수동 프리미티브(Box/Plane/Ramp) 또는 단순화/복셀 로우폴리 `MeshCollider`로 물리만 가볍게 처리 (UV·텍스처·디테일 불필요) |
| **양방향 그림자 & 조명 접합** | **다중 광원 QTSM + Shadow Catcher** | 충돌용 Proxy 메시의 표면 오차·네모난 그림자 한계를 넘어, 실제 3DGS 깊이 모멘트와 반투명 밀도(QTSM)로 `Mesh ↔ Splat` 그림자 일치 |

---

## 3. 핵심 기능 축 3가지

### 축 1. 다중 광원 QTSM + `Shadow Catcher` 런타임 코어
- **지원 광원 조합 (기본 상한):**
  - **Point Light** 최대 2개 (`2 × 6 = 12 slices`)
  - **Directional Light** 최대 1개 (2-Cascade CSM, `2 slices`)
  - **Spot Light** 최대 4개 (`4 × 1 = 4 slices`)
  - 총 18 visible slices (+ 최대 6 staging slices), 통합 `Texture2DArray` 구조, 기존 단일 Point 레거시 경로 100% 호환.
- **2가지 광원 운용 모드:**
  - **`Shadow Catcher` 모드 (실전 게임 배경 주력):**
    - GS 원본 SH 색상은 건드리지 않아 **Double Lighting 방지**.
    - 오직 **메시 → GS 그림자(`Mesh → Splat`)**만 투과율/농도로 감쇠 적용.
    - 필요 시 **GS → 메시 반투명 그림자(`Splat → Mesh`)**를 QTSM으로 드리워 캐릭터가 배경 구조물(나무·기둥·철망) 그늘에 들어갈 때 자연스럽게 어두워짐.
  - **`Dynamic Lit + QTSM` 모드 (동적 연출용):**
    - 손전등·횃불·폭발 등 게임 내 동적 광원이 GS와 메시 양쪽에 직접 유색 빛과 양방향 그림자를 투사 (`RGBA16F` 컬러 가산 마스크).
- **게임 최적화 핵심 전략:**
  1. **정적 스플랫 QTSM 캐시 vs 동적 메시 Depth 갱신 분리:**
     - 정적 3DGS 배경 + 정적 씬 광원의 QTSM은 1회 베이크 후 영구 캐시 (**런타임 0 ms/frame**, Directional CSM만 카메라 이동 시 갱신).
     - 움직이는 캐릭터/프롭의 `Mesh → Splat` 그림자만 가벼운 메시 Depth 패스로 매 프레임 갱신.
  2. **`Mesh → Splat` 전용 광원의 QTSM 0 MB 할당:**
     - `Splat → Mesh`가 불필요한 보조 광원은 QTSM Crossings/Meta(`4 MiB/slice`)를 할당하지 않고 경량 메시 Depth(`1 MiB/slice`)만 사용하여 VRAM과 베이크 비용 최소화.
  3. **프레임 분산(Amortization) 및 원자적 Publish:**
     - 동적 갱신 시 프레임당 1~2개 512² 슬라이스(GPU 2 ms 목표)로 분산 베이크, Staging → Atomic Publish 및 Temporal 히스토리 해시 연동.
  4. **Unity 씬 광원 자동 수집:**
     - 수동 광원 리스트 외에도 씬/카메라 내 활성 Unity `Light`를 중요도·거리순으로 자동 바인딩.

### 축 2. Unity Editor 오프라인 `GS Light & Probe Auto-Extractor` (재학습 불필요)
- 이미 학습된 `.ply` / `.spz` 씬을 분석해 버튼 한 번으로 게임 씬 조명 기반을 자동 세팅:
  1. **가상 360° 큐브맵 프로브 렌더링 + 삼각측량(Triangulation):**
     - 씬 내부 대표 지점(2~4곳)에서 3DGS만 360° 큐브맵으로 렌더링 → 고휘도 피크 클러스터링으로 원거리 **Directional Light(태양)**와 실내 국소 **Point/Spot Light** 위치·방향·색·상대 강도 추정.
  2. **고휘도(Emissive) 스플랫 3D 클러스터링:**
     - `SH0` 휘도가 포화된 스플랫을 3D 공간에서 군집화해 천장등·가로등·창문 위치 보강.
  3. **IBL 자동 베이크:**
     - 추출된 큐브맵을 Unity `ReflectionProbe` / `LightProbe(SH)`로 자동 생성해 게임 메시가 GS 배경의 환경광·반사를 자연스럽게 수신.
  4. **아티스트 미세 조정 워크플로우:**
     - 표준 LDR `.ply`의 밝기 클리핑 한계를 보완할 수 있도록, 생성된 일반 Unity `Light`의 강도·그림자 농도를 씬 뷰에서 즉시 조정 가능(기본 `Shadow Catcher` 모드 연결).

### 축 3. (선택 확장) 로우폴리 Collision Proxy 자동 생성 보조
- 기본은 수동 프리미티브(Box/Plane/Ramp) 또는 스캔 툴에서 동시 추출된 Decimated 메시를 `MeshCollider`로 사용.
- 이미 학습된 `.ply` / `.spz`만 있을 때는 에디터의 **Create Collision Proxy**로 스플랫 중심을 복셀화해 정적 `MeshCollider`를 만든다. 멀티뷰 깊이 복원은 사용하지 않는다.

---

## 4. 불변 기술 제약 (`AGENTS.md` 준수)

- **렌더 파이프라인 패리티:** **BiRP**, **URP 17**, **HDRP 14/17** 모두 호환 (양방향 Unity 메시 그림자, Sorted Blended / Stochastic + Temporal, MSAA, XR 경로 유지).
- **Compute Shader SM 5.0 제약:** `package/Shaders/Resources/GaussianQuantileShadow.compute`는 `Wave*` 내장 함수 및 전역 CAS 스핀락 없이 SM 5.0 wave-free 유지.
- **필수 검증 기준:**
  - FXC (`cs_5_0`) & DXC (`cs_6_0`) 컴파일 0에러·0경고
  - Unity `6000.0.81f1` 배치 컴파일(BiRP / URP / HDRP) 0에러·0경고
  - Vulkan (`-force-vulkan`) 셰이더 임포트 0경고
- **문서 동기화:** 사용자 대면 기능·기본값·벤치마크 변경 시 `readme.md`와 `readme.ko.md` 동기화.

---

## 5. 단계별 마일스톤 로드맵

### Phase 1 — 다중 광원 QTSM + Shadow Catcher + 정적/동적 분리 캐싱 *(구현 완료 · `feature/multi-light-qtsm` → `develop` PR)*
- Multi-Point(최대 2) + Directional(최대 1, 2-Cascade CSM) + Spot(최대 4) 통합 `Texture2DArray` QTSM, `-viewPos.z` 선형 깊이 및 Ortho 선형 인코딩 통일.
- `Shadow Catcher` 모드(원본 GS 색 보존 + 정규화 범위/콘 감쇠), 정적 QTSM / 동적 메시 뎁스 분리, `MeshToSplatOnly` 0-QTSM 슬라이스 경로, 원자적 Staging 분할 베이크, `AutoSceneLights` 주 카메라 고정 및 `LightId` 기반 캐시 매칭.
- BiRP / URP 17 / HDRP 14·17 통합, FXC `cs_5_0` · DXC `cs_6_0` · Unity `6000.0.81f1` · `-force-vulkan` 0에러·0경고 검증 및 `readme.md` / `readme.ko.md` / `docs/render-pipeline-integration.md` 동기화.

### 단기 후속 — 플레이어블 하이브리드 레퍼런스 데모 씬 *(구현 완료)*
- UPM 샘플에서 3DGS 배경, 관절형 메시 캐릭터, 태양광 `Shadow Catcher` 2-CSM, 어깨에 부착된 `Dynamic Lit` Spot, 반사 프로브를 구성합니다. 씬 설정을 검사하고 두 포즈와 세 조명 모드의 비교 이미지를 캡처할 수 있습니다. [샘플 사용법](../package/Samples~/HybridReferenceDemo/README.md)

### Phase 2 — Unity Editor `GS Light & Probe Auto-Extractor` *(후보 추출 구현, 플레이 품질 검증 중)*
- 가상 360° 큐브맵 프로브 렌더링 + 다중 프로브 삼각측량 + 고휘도 스플랫 3D 클러스터링 기반 광원 자동 추정 및 Unity `Light` 생성.
- Custom `ReflectionProbe` 큐브맵 저장, Unity `LightProbeGroup` 베이크 옵션, `GaussianSplatShadowRenderer`에 `Shadow Catcher` 광원 등록.
- 현재 `ProjectAmbientSH`는 여러 캡처를 합쳐 전역 환경광 한 벌을 만든다. `LightProbeGroup` 위치 배치와 Unity 베이크 옵션은 GS에서 위치별 SH를 계산해 보간하는 기능과 다르다. 다음 구현 순서는 1절의 카페 판정 결과를 따른다.

### Phase 3 — 실내 보행과 Collision Proxy 자동 추출기 ("Drop-in Unity 3DGS Hybrid Game Toolkit" 완성)
- [실내 보행 도구](../package/Samples~/IndoorWalk/README.md)로 단층 바닥을 추정하고 로컬 Gaussian PLY에서 편집 가능한 장애물 상자를 생성한다. 계단, 복층과 촬영되지 않은 출구에는 별도 충돌 설정이 필요하다.
- `.ply` / `.spz` 로딩이 끝난 렌더러 하나를 선택한 뒤 **Tools → Gaussian Splats → Create Collision Proxy**를 실행한다. 생성한 메시의 출입구와 바닥을 직접 확인한다. [충돌 메시와 보행 검사 범위](./indoor-walk.md)
- **Scene Setup Wizard**: `Tools → Gaussian Splats → Scene Setup Wizard`에서 씬 진단, 스플랫 렌더러 생성/소스 지정, 섀도우 렌더러 생성, 자동 광원 탐색 설정, Light & Probe Auto-Extractor 실행을 한 창에서 처리.

### Phase 4 (중장기) — 대규모 게임 스테이지 확장
- `.sog` / glTF `KHR_gaussian_splatting` 표준 포맷 및 청크/LOD 스트리밍 지원 검토 (기존 정적 QTSM 캐시 + 동적 메시 뎁스 분리 구조와 결합).
  - 기본 `.sog`(v1~v3 번들) 및 glTF/GLB 기본 로더, SPZ v4 확장 레코드 파싱 구현됨.
  - 기본 스트리밍/LOD 컨트롤러 `GaussianSplatStreamingVolume` 구현됨(청크 예산, 거리 하이스테리시스, 그림자 인식 우선순위). [문서](./streaming-lod.md)
  - `Sorted Blended` 모드는 활성 청크의 뷰 데이터를 모아 하나의 인덱스 범위로 정렬한다. 작은 청크가 빠지면 공유 버퍼를 제한적으로 재사용하며, 원본 데이터는 렌더러별로 보관한다.
  - **Create Streaming Demo**와 [PLY 공간 분할 도구](../tools/split-gaussian-ply.py)를 추가했다. Bicycle 스캔 6,131,954개를 105개 청크로 나누고 예산 축소, 공유 정렬, 전량 해제를 확인했다. [SOG WebP](./sog-webp.md)는 선택 의존성이다.
  - [라이선스가 있는 Windows 환경의 통합 검사](./unity-gates.md)는 로컬 명령과 수동 실행용 워크플로를 제공한다. GPU 러너는 기본 비활성 상태로 둔다.
  - 남은 측정: 카메라 이동 중 프레임 시간과 최대 GPU 메모리, 여러 광원에서의 스트리밍 비용.
