# 실내 PLY에서 장애물 상자 만들기

**결론**  [Indoor Humanoid Walk](../package/Samples~/IndoorWalk/README.md#obstacle-boxes-from-a-ply)에 선택 기능으로 넣었다. 사람이 맞춘 연속 바닥을 유지하고, 벽과 가구의 첫 배치를 자동화한다. 생성 후 문폭과 출구, 모서리는 직접 확인한다. 원본 [Green Rooms](./indoor-walk.md)의 조명, 캐릭터, 카메라 로직은 그대로 뒀다.

## 실행과 재현

로컬 비교본은 `%USERPROFILE%\Documents\GSIndoorCollision`에 있다. `Windows\GreenRooms.exe`를 실행한다. **W**를 누르고 있으면 식탁 앞에 멈춘다. **A → W → D**로 식탁을 돌아간다. **R**로 돌아와 **A**를 벽까지 누른 뒤 **W+A**를 함께 눌러 벽을 따라 식당으로 들어간다. **R → S → D**로 응접실 책상을 확인한다. **Q/E**로 회전하고 **Esc**로 종료한다.

`Compare.html`에 동일 입력의 화면과 이동 경로를 담았다. `Evidence/results.csv`에 경로별 수치, `ready-*`에 최종 입력·좌표·캡처, `manual-*`에 수동 기준이 있다. 실험용 코드는 실행본에 포함하지 않았다. 스캔·모델·모션이 담긴 프로젝트는 로컬 확인용이다. 배포 전 `Windows/Notices`를 확인한다.

1. Unity 6000.0.81f1에서 `Project`를 열고 `Assets/Scenes/GreenRooms.unity`를 연다. **Tools → Green Rooms → Build Windows Player**로 빌드한다. 기존 `GreenRoomsBuilder.Create`는 수동 씬을 재생성하므로 저장된 씬을 빌드할 때 호출하지 않는다.
2. 새 씬에서는 미터 단위의 단층 실내 PLY 하나와 보행 영역을 덮는 바닥 충돌체를 준비한다. 캐릭터를 바닥에 놓고 **Floor Layers**와 **Camera Obstacles**를 분리한다. 장애물은 캐릭터와 충돌하는 하나의 레이어로 설정한다.
3. 에디터에서 **Indoor Walker**를 선택한다. **Tools → Gaussian Splats → Indoor Walk → Copy Voxel Command**로 명령을 복사한다. PowerShell에서 경로를 확인한 뒤 실행한다. Node 24와 npx로 테스트했다. 도구의 첫 다운로드에는 네트워크가 필요하다. PLY는 로컬에서 처리한다.
4. 같은 선택으로 **Import Obstacle Boxes**를 누른다. 기존 상자는 자동 삭제하지 않는다. 예전 그룹이 있으면 이름을 바꾸고 비활성화한 뒤 재생성한다. 수동 장애물과 중복되지 않게 하고 바닥을 유지한다. 새 그룹은 Undo로 되돌릴 수 있다. 씬을 저장하면 실행 중에 Node나 복셀 파일이 필요 없다.

## 선택 근거

[SplatTransform 3.13.1](https://github.com/playcanvas/splat-transform)의 [충돌 메시](https://developer.playcanvas.com/user-manual/splat-transform/collision/)와 [복셀 형식 1.1](https://developer.playcanvas.com/user-manual/splat-transform/voxel-format/)을 비교했다. Dr Johnson의 Gaussian 3,405,153개를 썼다. Unity의 위치·균일 축척·회전·반사를 변환하고, 바닥 범위와 시작점을 기준으로 잘랐다.

| 방식 | 실제로 본 결과 |
| --- | --- |
| 수동 26개 | 기준 경로에서 한 프레임의 최대 카메라 이동은 0.299m였다. |
| 바닥 포함 메시 | 5cm 복셀과 보행 캡슐로 만든 메시에서 첫 프레임 캐릭터 높이가 수동 기준보다 약 29cm 높았다. 신발이 사진 속 바닥에서 뜬다. |
| 수동 바닥과 장애물 메시 | 바닥을 유지해도 식탁 뒤에서 갑자기 위에서 내려다보는 시점으로 바뀌었다. 최대 이동은 2.219m였다. 샘플의 카메라가 가장자리 접근을 미리 계산하는 대상은 BoxCollider다. |
| 자동 상자 초기안 | 106개일 때 수동 책상 영역에 캐릭터 중심이 18프레임 들어갔다. 137개일 때 이 현상은 없어졌지만 복도 벽을 따라 대각선으로 걷다가 걸렸다. |
| 자동 상자 최종안 | 직선 벽에 붙은 낮은 돌출부를 정리해 121개가 됐다. 식탁 양쪽, 응접실, 복도 대각선 경로를 통과했다. 최대 이동은 0.261m였다. |

카메라 이동량은 Direct3D 12 주 경로 923프레임에서 복귀와 시점 전환을 제외한 연속 따라가기 시점의 거리다. 경로는 같은 키 입력으로 비교했다. 충돌 후에는 위치가 달라진다.

## 실험 설정과 검증

- `--voxel-size=0.04 --voxel-opacity=0.16 --voxel-external-fill=1.6 --voxel-carve=1.4,0.15`로 변환했다. RTX 3080 환경에서 CLI가 기록한 변환 시간은 8.977초다. Unity 가져오기와 최초 설치 시간은 제외했다.
- [에디터 코드](../package/Samples~/IndoorWalk/Editor/IndoorObstacles.cs)는 16cm 격자에서 발밑 기준 32·68·110·165cm 높이를 읽는다. 각 층의 복셀 16개 중 최하층은 3개, 다른 층은 8개 이상 차면 장애물로 잡는다. 최고층까지 닿는 칸이 셋 이상 이어진 벽 바로 옆에서 최하층에만 잡힌 칸을 뺀다. 같은 높이끼리 합친 직사각형 각 변에 4cm 여유를 준다. 실내별 좌표 목록은 사용하지 않는다.
- Unity에서 주 경로와 모서리 경로를 함께 재생해 설정 336개와 벽 처리 방식 36개를 비교했다. `score.csv`와 `smoothScores.csv`는 빠른 물리 검사 결과다. 최종 평가는 저장한 씬으로 빌드한 Windows 플레이어에서 했다. 기존 상자 보존, 중복 방지, Undo/Redo와 복셀 판독 검사도 통과했다. 판독 검사는 샘플을 가져온 프로젝트에서 `-executeMethod GaussianSplatting.IndoorWalk.Editor.IndoorObstacles.CheckVoxelBoxes`로 실행한다.
- URP 17에서 Direct3D 12·Vulkan 주 경로 각 923프레임, 24Hz 787프레임, 60Hz 1,603프레임, 모서리 1,120프레임을 확인했다. 총 5,356 입력 프레임에서 접지가 끊기거나 검사한 몸통·카메라 영역이 생성 상자와 겹친 경우는 없었다. 몸통은 컨트롤러보다 반경이 12mm 작은 캡슐, 카메라는 중심 반경 5cm의 구로 검사했다. 고정 입력 간격이므로 실시간 FPS를 나타내지 않는다.
- 주 경로에서 신발 정점 464개 중 가장 낮은 점과 유지한 바닥 사이 거리의 중앙값은 0.392mm, 95백분위는 1.525mm였다. 사진 속 바닥과의 오차는 알 수 없다. Windows 최종 빌드는 오류·경고 각 0건이었다. 별도 실행해 스캔과 아바타 로딩, 정상 종료를 확인했다.
- 카페 PLY에도 같은 규칙을 적용했다. 기존 카페 씬의 변환·바닥·출발점을 별도 Unity 씬에서 재현했다. 68개 상자가 생겼다. 통로 4.12m를 4cm 간격으로 검사한 104개 위치가 모두 열려 있었다. 빨간 기둥 쪽으로 캡슐을 쓸어 본 접촉점은 Z −0.52m였다. 수동 앞면은 −0.53m다. 이 검사는 물리 범위에 한정했다.

## 후속 검증

거실과 놀이방에 같은 복셀 설정을 적용했다. 수동 바닥이 없는 씬을 위한 **Fit Walkable Floor**와 카메라 변경은 [추가 실내 두 곳의 플레이 검증](./indoor-transfer.md)에 정리했다. 이 문서의 Green Rooms 수치는 변경 전 기록이다.

첫 배치 용도로 사용하고 실제 보행 가능 영역과 카메라 화면을 함께 확인한다. 기존 수동 상자에 같은 캡슐을 대입하면 주 경로의 책상에서 최대 약 7mm, 모서리 경로의 창가 좌석에서 약 31mm 겹친다. 벽 가까이에서 회전할 때 스플랫이 인물을 흐리게 가리는 장면도 있다. `ready-Stress/westOrbit_48.png`가 그 예다. 충돌 검사를 통과해도 이 문제는 남는다.

문폭, 얇은 가구, 벽에 붙은 낮은 물체, 촬영이 끊긴 출구를 확인한다. 계단·복층·유리·움직이는 물체와 대규모 씬의 물리 비용은 별도 검증이 필요하다.
