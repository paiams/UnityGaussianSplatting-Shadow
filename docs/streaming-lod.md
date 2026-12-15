# Streaming & LOD

`GaussianSplatStreamingVolume` provides a lightweight streaming layer for multi-room
scans without changing the core `GaussianSplatRenderer` buffers or the QTSM shadow
pipeline. Each chunk is represented by a child `GaussianSplatRenderer`, so existing
shadow discovery, rendering options, and pipeline integrations keep working.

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
  remain candidates even when off-screen; any active directional shadow light makes
  all chunks shadow-relevant.
- The **Splat Budget** caps the sum of resident chunk estimates. If the best LOD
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
- The volume does not generate manifests or split source files automatically; use
  your existing splat pipeline (for example PlayCanvas SplatTransform) to produce
  chunk/LOD assets and estimates.
- Streaming is per-renderer child objects, not a single sorted GPU buffer; very large
  single visible chunks still need a budget large enough for that chunk's LOD.
