// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GaussianSplatting.HybridDemo.Editor
{
    [Serializable]
    public sealed class HybridDemoCaptureManifest
    {
        [Serializable]
        public struct Entry
        {
            public string pose;
            public string mode;
            public string filename;
        }

        [Serializable]
        public struct ReplayTiming
        {
            public float medianMs;
            public float p95Ms;
        }

        public string backdropSource;
        public string backdropAssetHint;
        public string pipeline;
        public string graphicsApi;
        public string unityVersion;
        public int width;
        public int height;
        public string capturedAtUtc;
        public List<Entry> entries = new List<Entry>(6);
        public ReplayTiming[] timings = Array.Empty<ReplayTiming>();
    }

    public static class HybridDemoCapture
    {
        const int Divider = 2;
        static readonly DemoPosePreset[] Poses = { DemoPosePreset.UnderCanopy, DemoPosePreset.SunlitClearing };
        static readonly DemoComparisonMode[] Modes =
        {
            DemoComparisonMode.Unshadowed, DemoComparisonMode.ProxyOnly, DemoComparisonMode.MultiLightQtsm
        };

        [MenuItem("Tools/Gaussian Splats/Hybrid Demo/Capture 2x3 Comparison...")]
        static void CaptureFromMenu()
        {
            string defaultFolder = Path.Combine(Path.GetTempPath(), "HybridDemoComparison");
            string output = EditorUtility.SaveFolderPanel("Capture Hybrid Reference Demo comparison", Path.GetTempPath(),
                Path.GetFileName(defaultFolder));
            if (string.IsNullOrEmpty(output))
                return;

            try
            {
                var rig = HybridDemoBuilder.FindRig(SceneManager.GetActiveScene());
                CaptureComparison(rig, output);
                Debug.Log($"Saved the Hybrid Reference Demo comparison to {output}.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"Hybrid Reference Demo capture failed. {ex.Message}");
            }
        }

        public static HybridDemoCaptureManifest CaptureComparison(HybridDemoRig rig, string outputDirectory,
            int width = 1280, int height = 720)
        {
            if (!rig)
                throw new ArgumentException("Build and select a Hybrid Reference Demo rig before capturing.", nameof(rig));
            var diagnostics = HybridDemoBuilder.ValidateScene(rig);
            if (diagnostics.Count != 0)
                throw new InvalidOperationException(string.Join("\n", diagnostics));
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
                throw new InvalidOperationException("Run the comparison with a graphics device. Omit -nographics in batch mode.");
            if (SystemInfo.graphicsDeviceType is GraphicsDeviceType.Direct3D11 or GraphicsDeviceType.OpenGLCore)
                throw new InvalidOperationException("Splat rendering needs a wave-capable graphics API. Use Direct3D 12, Vulkan, or Metal.");
            if (rig.backdropRenderer.isLoading || !rig.backdropRenderer.HasValidRenderSetup)
                throw new InvalidOperationException("Wait for the demo backdrop to finish loading and check its source in the Inspector.");

            int maxSize = SystemInfo.maxTextureSize;
            if (width < 1 || width > (maxSize - Divider * (Modes.Length - 1)) / Modes.Length)
                throw new ArgumentOutOfRangeException(nameof(width), "The three columns must fit within the GPU texture size limit.");
            if (height < 1 || height > (maxSize - Divider * (Poses.Length - 1)) / Poses.Length)
                throw new ArgumentOutOfRangeException(nameof(height), "The two rows must fit within the GPU texture size limit.");

            outputDirectory = Path.GetFullPath(outputDirectory);
            RequireExternalDirectory(outputDirectory);
            Directory.CreateDirectory(outputDirectory);

            var camera = rig.demoCamera;
            var shadow = rig.shadowRenderer;
            var walker = rig.walker;
            var restore = SaveRigState(rig);
            var previousActive = RenderTexture.active;
            string source = rig.backdropRenderer.m_SourcePath;
            var manifest = new HybridDemoCaptureManifest
            {
                backdropSource = source,
                backdropAssetHint = source == HybridDemoRig.DefaultBackdropUrl
                    ? $"Git blob SHA-1 {HybridDemoRig.DefaultBackdropSha256Hint}" : Path.GetFileName(source),
                pipeline = GraphicsSettings.currentRenderPipeline ? GraphicsSettings.currentRenderPipeline.GetType().Name : "BiRP",
                graphicsApi = SystemInfo.graphicsDeviceType.ToString(),
                unityVersion = Application.unityVersion,
                width = width,
                height = height,
                capturedAtUtc = DateTime.UtcNow.ToString("O")
            };

            RenderTexture target = null;
            Texture2D frame = null;
            Texture2D sheet = null;
            try
            {
                target = RenderTexture.GetTemporary(width, height, 24, RenderTextureFormat.ARGB32);
                frame = new Texture2D(width, height, TextureFormat.RGB24, false);
                int sheetWidth = Modes.Length * width + (Modes.Length - 1) * Divider;
                int sheetHeight = Poses.Length * height + (Poses.Length - 1) * Divider;
                sheet = new Texture2D(sheetWidth, sheetHeight, TextureFormat.RGB24, false);
                var border = new Color32(35, 39, 43, 255);
                for (int x = width; x < sheetWidth; x += width + Divider)
                    sheet.SetPixels32(x, 0, Divider, sheetHeight, Enumerable.Repeat(border, Divider * sheetHeight).ToArray());
                for (int y = height; y < sheetHeight; y += height + Divider)
                    sheet.SetPixels32(0, y, sheetWidth, Divider, Enumerable.Repeat(border, sheetWidth * Divider).ToArray());

                walker.autoReplay = false;
                camera.enabled = false;
                camera.targetTexture = target;
                rig.directionalSunLight.enabled = true;
                // A synchronous batch may render repeatedly in one frame. Budget all three QTSM slices up front.
                shadow.maxDirtySlicesPerFrame = 18;
                shadow.shadowLights = new List<GaussianSplatShadowRenderer.ShadowLightEntry>(2);

                for (int row = 0; row < Poses.Length; ++row)
                {
                    var pose = Poses[row];
                    rig.ApplyPosePreset(pose);
                    for (int column = 0; column < Modes.Length; ++column)
                    {
                        var mode = Modes[column];
                        rig.ApplyComparisonMode(mode);
                        rig.backdropRenderer.InvalidateTemporalHistory();
                        if (mode == DemoComparisonMode.MultiLightQtsm)
                        {
                            Render(camera, target);
                            Render(camera, target);
                        }
                        Render(camera, target);

                        RenderTexture.active = target;
                        frame.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                        string filename = $"{pose}_{mode}.png";
                        File.WriteAllBytes(Path.Combine(outputDirectory, filename), frame.EncodeToPNG());
                        sheet.SetPixels32(column * (width + Divider), (Poses.Length - 1 - row) * (height + Divider),
                            width, height, frame.GetPixels32());
                        manifest.entries.Add(new HybridDemoCaptureManifest.Entry
                        {
                            pose = pose.ToString(), mode = mode.ToString(), filename = filename
                        });
                    }
                }

                File.WriteAllBytes(Path.Combine(outputDirectory, "contact_sheet_2x3.png"), sheet.EncodeToPNG());
                File.WriteAllText(Path.Combine(outputDirectory, "manifest.json"), JsonUtility.ToJson(manifest, true));
                return manifest;
            }
            finally
            {
                try
                {
                    restore();
                    rig.backdropRenderer.InvalidateTemporalHistory();
                }
                finally
                {
                    RenderTexture.active = previousActive;
                    if (target)
                        RenderTexture.ReleaseTemporary(target);
                    if (frame)
                        Object.DestroyImmediate(frame);
                    if (sheet)
                        Object.DestroyImmediate(sheet);
                }
            }
        }

        static void Render(Camera camera, RenderTexture target)
        {
            if (!GraphicsSettings.currentRenderPipeline)
            {
                camera.Render();
                return;
            }

            var request = new RenderPipeline.StandardRequest { destination = target };
            if (!RenderPipeline.SupportsRenderRequest(camera, request))
                throw new InvalidOperationException("The active render pipeline does not support offscreen requests for the demo camera.");
            RenderPipeline.SubmitRenderRequest(camera, request);
        }

        static Action SaveRigState(HybridDemoRig rig)
        {
            var walker = rig.walker;
            var camera = rig.demoCamera;
            var shadow = rig.shadowRenderer;
            var sun = rig.directionalSunLight;
            var spot = rig.shoulderSpotLight;
            var controller = walker.GetComponent<CharacterController>();
            var blocker = rig.proxyCanopyBlocker.GetComponent<Renderer>();
            var mode = rig.currentMode;
            var walkerState = (walker.transform.position, walker.transform.rotation, walker.autoReplay,
                walker.canopyAnchor, walker.clearingAnchor, walker.demoCamera, walker.floorY);
            var transforms = walker.GetComponentsInChildren<Transform>(true);
            var rotations = transforms.Select(t => t.localRotation).ToArray();
            bool controllerEnabled = controller.enabled;
            var cameraState = (camera.targetTexture, camera.enabled, camera.depthTextureMode, camera.forceIntoRenderTexture);
            var shadowState = (shadow.enabled, shadow.shadowBackendMode, shadow.lightDiscoveryMode,
                shadow.enableMeshShadowCasting, shadow.enableMeshShadowReceiving, shadow.maxDirtySlicesPerFrame, shadow.shadowLights);
            var sunState = (sun.shadows, sun.enabled);
            var spotState = (spot.shadows, spot.enabled);
            bool floorActive = rig.collisionFloor.activeSelf;
            bool blockerActive = rig.proxyCanopyBlocker.activeSelf;
            bool receiverActive = rig.proxyFloorReceiver.activeSelf;
            var blockerCasting = blocker ? blocker.shadowCastingMode : ShadowCastingMode.Off;

            // The runtime pose API changes nonserialized playback state with no corresponding getter.
            var hiddenPose = new[] { SaveField(rig, "m_CurrentPose"), SaveField(walker, "m_PoseHeld"), SaveField(walker, "m_WalkPhase") };
            return () =>
            {
                rig.currentMode = mode;
                controller.enabled = false;
                for (int i = 1; i < transforms.Length; ++i)
                    transforms[i].localRotation = rotations[i];
                walker.transform.SetPositionAndRotation(walkerState.position, walkerState.rotation);
                (walker.autoReplay, walker.canopyAnchor, walker.clearingAnchor, walker.demoCamera, walker.floorY) =
                    (walkerState.autoReplay, walkerState.canopyAnchor, walkerState.clearingAnchor, walkerState.demoCamera, walkerState.floorY);
                foreach (var restoreField in hiddenPose)
                    restoreField();
                controller.enabled = controllerEnabled;

                (camera.targetTexture, camera.enabled, camera.depthTextureMode, camera.forceIntoRenderTexture) = cameraState;
                (sun.shadows, sun.enabled) = sunState;
                (spot.shadows, spot.enabled) = spotState;
                if (blocker)
                    blocker.shadowCastingMode = blockerCasting;
                rig.collisionFloor.SetActive(floorActive);
                rig.proxyCanopyBlocker.SetActive(blockerActive);
                rig.proxyFloorReceiver.SetActive(receiverActive);
                (shadow.shadowBackendMode, shadow.lightDiscoveryMode, shadow.enableMeshShadowCasting,
                    shadow.enableMeshShadowReceiving, shadow.maxDirtySlicesPerFrame, shadow.shadowLights) =
                    (shadowState.shadowBackendMode, shadowState.lightDiscoveryMode, shadowState.enableMeshShadowCasting,
                        shadowState.enableMeshShadowReceiving, shadowState.maxDirtySlicesPerFrame, shadowState.shadowLights);
                shadow.enabled = shadowState.enabled;
                if (shadow.enabled)
                    shadow.MarkShadowsDirty();
                Physics.SyncTransforms();
            };
        }

        static Action SaveField(object target, string name)
        {
            var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field == null)
                throw new InvalidOperationException($"Cannot preserve demo playback state. Update the sample to match {target.GetType().Name}.");
            var value = field.GetValue(target);
            return () => field.SetValue(target, value);
        }

        static void RequireExternalDirectory(string output)
        {
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(GaussianSplatRenderer).Assembly);
            if (package != null && IsWithin(output, package.resolvedPath))
                throw new ArgumentException("Choose a comparison output folder outside the Gaussian Splatting package.", nameof(output));

            foreach (string start in new[] { Application.dataPath, package?.resolvedPath })
            {
                if (string.IsNullOrEmpty(start))
                    continue;
                for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                {
                    string git = Path.Combine(dir.FullName, ".git");
                    if ((Directory.Exists(git) || File.Exists(git)) && IsWithin(output, dir.FullName))
                        throw new ArgumentException("Choose a comparison output folder outside the Git checkout.", nameof(output));
                }
            }
        }

        static bool IsWithin(string path, string directory)
        {
            string relative = Path.GetRelativePath(directory, path);
            return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
        }
    }
}
