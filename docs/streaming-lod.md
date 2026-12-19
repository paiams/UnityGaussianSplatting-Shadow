# Streaming & LOD

`GaussianSplatStreamingVolume` provides a lightweight streaming layer for multi-room
scans. Each chunk is represented by a child `GaussianSplatRenderer`, so existing
shadow discovery, rendering options, and pipeline integrations keep working.

## Try the demo without a scan

In Edit Mode choose **Tools → Gaussian Splats → Create Streaming Demo**. Save any
nonempty untitled scene first. The command reuses an untouched empty scene or
opens a new scene additively. It writes a unique `GaussianSplatDemo-*` folder
under `Assets/StreamingAssets` each time. Save the demo scene and open it alone
to avoid rendering other scenes' cameras and splats. Use the normal URP renderer
feature or HDRP custom pass if applicable.

Press Play. The glTF globe on the left and PNG-backed SOG knot on the right
start at 512 splats each. Change **Splat Budget** from `1024` to `256` to see
both switch to 128 splats each, then to `0` to evict both. Restore `1024` and
move the camera from Z `-5` to `-11`, then `-13` and back. On the way out the
active chunks stay at `-11`; on the way back they wait until they are within
the load distance. No WebP plug-in is needed. Remove the demo scene and its
matching data folder when done; StreamingAssets are included in builds.

## Split a Gaussian PLY offline

Run the [splitter](../tools/split-gaussian-ply.py) from this checkout with
Python 3.8+ (standard library only). Use a **new** output folder. For example,
with Unity closed, replace `MyProject` with your consuming project's path:

```sh
python tools/split-gaussian-ply.py room.ply MyProject/Assets/StreamingAssets/room --cell-size 4 --lod-distance 10 25 --streaming-assets MyProject/Assets/StreamingAssets
```

Set **Manifest Path** to `room/manifest.json`. Without `--streaming-assets`,
the manifest contains absolute source paths for local testing; moving the
folder will break those references. The input must be binary little-endian
Gaussian PLY. Only vertex records are exported. Allow disk space for the
temporary partitions and all LODs.

Unity's 16,000,000-splat limit applies to each cell at full detail (LOD0), not
to the whole input. If the splitter rejects a cell, reduce `--cell-size`.
Splats at identical positions always share a cell, so you may need to thin them.

The grid uses local units. Bounds enclose splat centers, not their full radii.
LOD0 preserves the cell's original records in input order. Each following LOD
keeps every other record, stopping at one. Here the world-space distance limits
are 10 and 25; the last level has no limit. Distances must remain strictly
increasing after conversion to Unity's 32-bit floats. This is deterministic subsampling,
not retraining or density compensation. Inspect thin details and opacity before
using the coarser files. Smaller cells increase the number of files and renderers.

## Setup

1. Author one renderer asset per chunk and LOD (`.ply`, `.spz`, `.gltf`/`.glb`, or
   bundled `.sog`).
2. Create a JSON manifest in `Assets/StreamingAssets` (or use an absolute path/URL).
3. Add `GaussianSplatStreamingVolume` to a GameObject and set **Manifest Path**.
   The volume's Transform defines the local space for chunk bounds and is inherited
   by the generated child renderers.
4. Assign a **Camera** (falls back to `Camera.main`) and a **Splat Budget**.

## Manifest (`version: 1`)

```json
{
  "version": 1,
  "chunks": [
    {
      "name": "room_a",
      "boundsMin": [-4.0, 0.0, -3.0],
      "boundsMax": [4.0, 2.8, 3.0],
      "lods": [
        { "source": "room_a_lod0.sog", "splatCount": 500000, "maxDistance": 18 },
        { "source": "room_a_lod1.spz", "splatCount": 120000 }
      ]
    }
  ]
}
```

- `boundsMin` / `boundsMax` are required and use the volume's local space.
- `lods` are ordered from highest detail to lowest. `source` uses the same path
  conventions as `GaussianSplatRenderer.m_SourcePath`; relative sources resolve
  against `StreamingAssets` (not the manifest directory).
- `splatCount` is a required positive estimate used for budget admission. After a
  renderer loads, its real `splatCount` is used as the cost when it is larger than
  the estimate.
- `maxDistance` is optional: the first LOD whose `maxDistance` is at least the
  camera distance to the chunk bounds is selected (missing means unlimited distance).
- `name` must be unique and non-empty.

## Runtime behavior

- Planning runs every 0.25s. Visible chunks are prioritized first, then chunks
  kept alive for shadow relevance, nearest first.
- With **Shadow Aware** enabled, chunks near active shadow-casting point/spot lights
  remain candidates even when off-screen. A directional shadow light makes all
  chunks within the load distance shadow-relevant. Neither case bypasses the budget.
- The **Splat Budget** limits admission, not instantaneous memory use. Each LOD
  costs the larger of its estimate and its last measured count, even after eviction.
  `residentSplats` reports loaded counts or, while loading, estimates. A low estimate
  can briefly exceed the budget until the next planning interval. If the best LOD
  does not fit, the planner falls back to coarser LODs.
- **Load Distance** culls by world distance to chunk bounds (0 disables culling).
  **Unload Distance Margin** adds hysteresis so chunks do not thrash at the edge.
- `OnDisable`/`OnDestroy` destroys generated child renderers; call `ReloadManifest()`
  after changing the manifest path.

## Current limits

- Play mode only; no edit-mode preview.
- LOD switches deactivate the outgoing renderer before activating the replacement,
  so a chunk can briefly be invisible while the new source loads.
- A failed chunk load keeps its budget reservation until it is deactivated.
- Splitting and manifest generation are offline steps, not runtime operations.
- Source data is stored per child. **Sorted Blended** gathers all loaded renderers
  into a shared view buffer and sorts one global index range, not one range per chunk.
  On small evictions it can reuse up to `min(active splats, 262144)` spare slots;
  [buffer capacity](./shadow-resource-budget.md) is not a VRAM budget. Even the
  coarsest LOD of a chunk must fit the remaining splat budget.

## Large-scan check

One Windows Editor run (Unity 6000.0.81f1, URP 17, Direct3D 12, RTX 3080) used
the 6,131,954-splat Bicycle PLY with `--cell-size 16 --lod-distance 12`. The
splitter wrote 105 chunks and 207 PLY files. Each LOD0 cell's vertex bytes
matched the corresponding input records. The selection camera was disabled,
at `(0, 0, -5)` facing +Z, with 16:9 aspect, 80° vertical FOV and far clip 160.
The volume used load distance 35, zero unload margin and shadow awareness off.
With those settings, Play Mode gave:

| Budget | Active chunks | Resident splats |
| ---: | ---: | ---: |
| 4,000,000 | 17 | 3,999,906 |
| 1,500,000 | 15 | 1,493,063 |
| 0 | 0 | 0 |

Both nonzero stages also passed a shared GPU sort check before, during and
after removing one small chunk. This checks admission, sorting and eviction,
not frame rate, peak memory or image quality on other scans.
