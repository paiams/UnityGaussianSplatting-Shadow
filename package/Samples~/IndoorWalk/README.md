# Indoor Humanoid Walk

This sample connects a Humanoid you supply to a third-person camera, a CharacterController and the package's contact shadows. It includes scripts only. Your scan, rig, motions, materials and collision geometry stay in your project.

## From a blank Universal 3D project

1. In Unity 6 with URP 17, install Gaussian Splatting from this checkout's `package/package.json`. In Package Manager import **Indoor Humanoid Walk**. Keep the Animation and Physics modules. The default Input System works. With legacy input the arrow keys and WASD use the Horizontal and Vertical axes.
2. Use an empty scene with a **MainCamera**. Add **Gaussian Splat URP Feature** (`GaussianSplatURPFeature`) to the renderer used by the active quality level, usually **PC_Renderer**. Keep Render Graph enabled. Use Direct3D 12 or Vulkan on Windows. No VR module is required for a desktop project.
3. Copy a binary Gaussian PLY or SPZ to `Assets/StreamingAssets`. Add a **Gaussian Splat Renderer** and enter the filename relative to that folder. Wait for the scan to appear. Rotate and scale the scan until its floor is up and a doorway fits a person. Check a known dimension before treating a scan unit as a metre.
4. Set up separate **Walkable** and **Obstacles** layers. Keep them separate from the character layer and enable collisions with the character. Keep an existing BoxCollider or static MeshCollider floor, or [fit a new floor](#fit-a-walkable-floor) after step 7. Add invisible colliders for walls and furniture manually or use the [PLY workflow](#obstacle-boxes-from-a-ply).
5. Import the model and clips as **Humanoid**. Check the Avatar, leave **Optimize Game Objects** off, and enable **Loop Time** on both clips. Drag the model into the scene as a root, feet on the floor with the pivot at sole height, facing local +Z. Use a uniform scale. Remove any existing character controller or solid colliders. The sample drives the Animator using Playables, so no controller asset is required.
6. Add one **Gaussian Splat Shadow Renderer**. Include a Unity point or spot light in **Shadow Lights**, set its role to **Shadow Catcher**, and choose **Full Bidirectional Qtsm**. Enable mesh casting and receiving. Set **Contact Shadow Layers** to **Walkable**. Keep the character in **Mesh Shadow Caster Layers**. Use a lit opaque material and enable Cast Shadows on its renderers.
7. Select the model's Animator root. Choose **Tools → Gaussian Splats → Indoor Walk → Prepare Selected Humanoid**. On the new parent, assign **Idle**, **Walk**, **View**, **Floor Layers** and **Camera Obstacles**. Use **Walkable** for the floor and **Obstacles** for the camera. Place the camera facing the initial direction of travel, with a field of view around 55°. Finish the collision setup before entering Play and focusing the Game view.

**WASD / arrows** walk relative to the view. **Q / E** orbit. Hold the **right mouse button** and drag horizontally for fine control. **R** resets the player and camera. The additional comparison keys in the Green Rooms build belong to that project.

## Fit a walkable floor

In Edit Mode, wait for one aligned scan to load. Select **Indoor Walker** at an open spot with the feet within 20 cm of the photographed floor. Set each of the two masks to one layer. Choose **Tools → Gaussian Splats → Indoor Walk → Fit Walkable Floor**. Skip this step if you have a floor.

The tool estimates a plane from connected 20 cm patches around the walker. It adjusts the walker's height and creates one tilted BoxCollider with four editable boundary colliders in **Walk area limits**. Check the result in Scene view. Undo reverts the whole operation. If the tool reports insufficient support or an obstruction, move the start to visible open floor or supply your own collider.

This fits a single nearly level storey, using points within 16 m on each horizontal axis. The rectangle may extend beyond visible floors or bridge holes. Check all exits, drops and stairs before walking. The outer limits only keep the character on the rectangle. If you resize the floor, adjust the boundary colliders too. No external conversion is needed for this step.

## Obstacle boxes from a PLY

For a single, nearly level room or connected rooms, the Editor can turn [PlayCanvas voxels](https://developer.playcanvas.com/user-manual/splat-transform/voxel-format/) into editable Unity BoxColliders. Keep one active renderer with a local Gaussian PLY, uniform scale (reflection is OK) and metre-scale furniture. The collider under the walker defines the horizontal crop, so it should span the whole play area. Set **Camera Obstacles** to one layer that collides with the walker and is separate from both the floor and the walker.

1. In Edit Mode, select **Indoor Walker** at an open start position. Choose **Tools → Gaussian Splats → Indoor Walk → Copy Voxel Command**.
2. Review and run the copied command in PowerShell in a trusted folder with Node.js and npx available (tested with Node 24 on Windows). The first run can download `@playcanvas/splat-transform@3.13.1`. It processes the scan locally and writes a matching `.voxel.json` and `.voxel.bin` under `Library`. Recopy and rerun after changing the floor, scan or spawn.
3. Select the same walker and choose **Import Obstacle Boxes** in the same menu. Inspect **Scan obstacles (SplatTransform)** with collider gizmos enabled. The importer leaves your existing colliders in place. Disable overlapping manual obstacles for comparison and keep the floor active. Undo the import or move a previous group aside and disable it before reimporting.
4. Check both sides of doorways, thin furniture, the camera near corners and the perimeter of the scan. Edit the boxes and close any gaps before saving. The player needs only the saved scene. No Node installation or voxel files are required at runtime.

The importer samples four heights above the spawn, ignores shallow low protrusions along straight walls, merges adjacent cells of the same height and pads each horizontal edge by 4 cm. Check radiators and other thin obstacles against walls. Narrow gaps may close. Angled walls become steps. Glass, stairs, overhead clutter and missing surfaces need manual review. For SPZ or multiple storeys, author the colliders separately.

## Calibrate in motion

- The follow camera eases in near walls and adjusts its near clip plane to reduce foreground splat occlusion. It restores the initial near clip plane when disabled. Sweep the camera through narrow corners. It can look straight down and a blurred wall can still cover the character.

- With **Stride** at zero the sample estimates travel per cycle from the forward clip and avatar scale. For in-place motion set it manually. Measure a complete left-to-left cycle. If a planted shoe slides backwards, increase the stride. If it slides forward, decrease it. Check the clip's cycle offset if the first step starts with widely separated feet.
- Inspect **Soles** in order, left heel, left forefoot, right heel, right forefoot. Adjust their world positions at rest to the bottom of the shoe. Marker X spans the width, Z spans the length. The forefoot uses the toe bone if present. Check that the markers follow the correct bones while walking. An existing non-empty shadow sole list is left alone. Assign the markers there manually if needed. Rigid mesh casters take the first slots of a shared four-contact budget.
- The walker samples four ground heights and applies a short leg correction while a foot is flat. It needs a continuous, nearly level static floor. It cannot climb a staircase, handle moving platforms or prevent all hand and toe intersections during turns. A proxy collider can align perfectly with the character while missing the photographed floor.
- **Light & Probe Auto-Extractor** accepts two to four **Custom Sample Positions** in world coordinates. Place them in open air at torso height. Compare the numbered results to real fixtures and edit positions and ranges before applying. A marker outside the play area can be a real source. Check the captured scene and calibration again after switching scans.

For a Windows build, save the scene, include it in the active build profile and distribute the entire build directory locally. Test it from another working directory. The scan must be in the player's `StreamingAssets` folder. Check source asset terms before sharing a build or project.
