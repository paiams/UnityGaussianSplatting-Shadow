# Hybrid Reference Demo

Walk a mesh character through a Gaussian splat backdrop and compare Unity proxy shadows with bidirectional QTSM shadows from a directional sun and a shoulder-mounted spotlight.

## Import and build

1. In **Window → Package Manager**, select **Gaussian Splatting**, open **Samples**, and import **Hybrid Reference Demo**.
2. Open an empty scene. In **Tools → Gaussian Splats → Hybrid Demo**, choose **Build Rig**. The builder reuses a scene backdrop and shadow renderer when available. Each build is a single Undo step.
3. Configure your render pipeline and run **Validate Scene** from the same menu.
   - **BiRP** uses the built-in camera integration.
   - **URP 17** needs an enabled `GaussianSplatURPFeature` on the renderer used by the demo camera. Turn off Render Graph Compatibility Mode.
   - **HDRP 14/17** needs a global Custom Pass Volume with an enabled `GaussianSplatHDRPPass` at **BeforeTransparent**.
4. Wait for the backdrop to load, then enter Play Mode and focus the Game view. Enable **Input Manager (Old)** or **Both** in Active Input Handling for keyboard controls.

## Backdrop

A fresh rig loads Niantic Labs' `racoonfamily.spz` over HTTPS. To reproduce the exact input offline, download the pinned file and set the backdrop renderer's **PLY / SPZ / glTF / GLB / SOG** field to its path. The Git blob SHA-1 is `d21ab3d660c64d134219702b6a11deeaefc43878`. Keep the MIT license notice if you redistribute the file. [Pinned racoonfamily.spz](https://raw.githubusercontent.com/nianticlabs/spz/bf305418722bb0663a3074f3828699df44b8c1d2/samples/racoonfamily.spz) · [MIT license, © 2024 Niantic Labs](https://github.com/nianticlabs/spz/blob/bf305418722bb0663a3074f3828699df44b8c1d2/LICENSE)

For another backdrop, use Niantic's `hornedlizard.spz` or a custom Gaussian splat `.ply`, `.spz`, `.gltf`/`.glb`, or bundled `.sog`. Assign it to **PLY / SPZ / glTF / GLB / SOG**, or configure a backdrop renderer before building the rig. Align the backdrop with the collider floor and adjust the anchors, proxy canopy, or camera as needed. [Pinned hornedlizard.spz](https://raw.githubusercontent.com/nianticlabs/spz/bf305418722bb0663a3074f3828699df44b8c1d2/samples/hornedlizard.spz)

Use **Extract Lights & Probes for Demo** to open the Auto-Extractor with the backdrop selected. Use the playable area as the analysis bounds and assign the resulting cubemap to **Demo Reflection Probe** if you want to use it for reflections.

## Foot placement

Align **Collision Floor** with the scanned ground. A new walker uses this collider to place each foot and holds the supporting foot in world space during steps and turns. The builder binds both soles to an empty **Contact Shadow Casters** list. If you already have props in that list, add the soles yourself. Keep the floor in **Contact Shadow Layers** and exclude other colliders that could sit between a sole and the floor.

In **Multi-Light QTSM**, set **Contact Shadow Strength** to 0 to isolate the lighting and cast shadows, then restore 0.95 to compare the contact patch. Unassigned feet or a missing walk surface retain the previous animation. To update a previously imported sample, back up your own edits and reimport the sample before building a new rig.

For a quick check, run Unity in batch mode with `-executeMethod GaussianSplatting.HybridDemo.Editor.HybridDemoBuilder.CheckFootPlacement` after importing the sample. This checks support and clearance across a step in a preview scene. The package check `-executeMethod GaussianSplatting.Editor.GSIndoorLightSelfCheck.Run` also checks contact defaults, duplicate entries, layer filtering and clearance when 3D physics is enabled.

## Controls and comparison

| Key | Action |
| --- | --- |
| `1` | Unshadowed |
| `2` | Proxy-Only, using Unity shadows and a coarse canopy and floor receiver |
| `3` | Multi-Light QTSM, using splat and mesh shadows with a Shadow Catcher sun and a Dynamic Lit spot |
| `Space` | Toggle between replay and manual walking, and resume movement after posing |
| `R` | Switch between the Under Canopy and Sunlit Clearing poses |
| WASD / arrows | Move in manual walking mode |

With the backdrop loaded, choose **Capture 2x3 Comparison...** and select an output folder outside the Git checkout. The default location is `HybridDemoComparison` under your system's temporary directory. Capture writes six PNGs at 1280 × 720 by default, plus `contact_sheet_2x3.png` and `manifest.json`. The manifest records the source, pipeline, graphics API, Unity version, and filenames.

Read the contact sheet left to right for **Unshadowed**, **Proxy-Only**, and **Multi-Light QTSM**. The top row is **Under Canopy**, and the bottom row is **Sunlit Clearing**. Compare the lighting on the character and the receiving surface around its feet. The camera stays fixed, and the same collision floor is available in every mode. Use Direct3D 12, Vulkan, or Metal for splat rendering. For batch capture, omit `-nographics`.
