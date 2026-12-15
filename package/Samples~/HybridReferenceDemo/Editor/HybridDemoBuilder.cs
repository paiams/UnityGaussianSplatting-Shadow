// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GaussianSplatting.Editor;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GaussianSplatting.HybridDemo.Editor
{
    public static class HybridDemoBuilder
    {
        const string Menu = "Tools/Gaussian Splats/Hybrid Demo/";
        const string RootName = "GS_HybridReferenceDemo";
        const string UndoName = "Build Hybrid Reference Demo";

        [MenuItem(Menu + "Build Rig")]
        static void BuildOrRebuildRig() => BuildRig();

        [MenuItem(Menu + "Validate Scene")]
        static void ValidateActiveSceneMenu()
        {
            var diagnostics = ValidateScene();
            if (diagnostics.Count == 0)
                Debug.Log("Hybrid Reference Demo scene validation passed.");
            else
                foreach (string diagnostic in diagnostics)
                    Debug.LogWarning(diagnostic);
        }

        [MenuItem(Menu + "Extract Lights & Probes for Demo")]
        static void ExtractLightsAndProbes()
        {
            var rig = FindRig(SceneManager.GetActiveScene());
            if (!rig || !rig.backdropRenderer)
            {
                Debug.LogWarning("Build the Hybrid Reference Demo rig and assign its backdrop before extracting lights and probes.");
                return;
            }
            GSLightExtractorWindow.Open(rig.backdropRenderer);
        }

        public static HybridDemoRig BuildRig(string backdropSourcePath = null)
        {
            var scene = SceneManager.GetActiveScene();
            var previousRig = FindRig(scene);
            var previousRoot = previousRig && !previousRig.transform.parent && previousRig.name == RootName
                ? previousRig.gameObject : null;
            var backdrop = previousRig ? previousRig.backdropRenderer : null;
            if (!backdrop || backdrop.gameObject.scene != scene)
                backdrop = SceneComponents<GaussianSplatRenderer>(scene).FirstOrDefault(r => r.isActiveAndEnabled);
            bool ownedBackdrop = backdrop && previousRoot && backdrop.transform.IsChildOf(previousRoot.transform);
            var shadow = previousRig ? previousRig.shadowRenderer : null;
            if (!shadow || shadow.gameObject.scene != scene || (previousRoot && shadow.transform.IsChildOf(previousRoot.transform)))
                shadow = SceneComponents<GaussianSplatShadowRenderer>(scene)
                    .FirstOrDefault(s => s.isActiveAndEnabled && (!previousRoot || !s.transform.IsChildOf(previousRoot.transform)));

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(UndoName);
            GameObject root = null;
            bool registered = false;
            try
            {
                root = new GameObject(RootName);
                root.SetActive(false);
                var rig = root.AddComponent<HybridDemoRig>();
                var parent = root.transform;
                if (previousRoot)
                {
                    var previous = previousRoot.transform;
                    parent.SetPositionAndRotation(previous.position, previous.rotation);
                    parent.localScale = previous.localScale;
                }

                rig.backdropRenderer = backdrop;
                if (!rig.backdropRenderer)
                {
                    var backdropTransform = CreateChild(parent, "Splat Backdrop", Vector3.zero);
                    rig.backdropRenderer = backdropTransform.gameObject.AddComponent<GaussianSplatRenderer>();
                    rig.backdropRenderer.m_SourcePath = backdropSourcePath ?? HybridDemoRig.DefaultBackdropUrl;
                    if (backdropSourcePath == null)
                    {
                        // Align the Niantic scan's ground with the demo floor.
                        backdropTransform.localPosition = new Vector3(0f, 2.52f, 4.8f);
                        backdropTransform.localScale = Vector3.one * 3f;
                    }
                }

                rig.collisionFloor = CreateChild(parent, "Collision Floor", Vector3.down * 0.1f).gameObject;
                var surface = rig.collisionFloor.AddComponent<BoxCollider>();
                surface.size = new Vector3(8f, 0.2f, 6f);
                rig.canopyAnchor = CreateChild(parent, "Under Canopy", new Vector3(-1.15f, 0f, 1.15f));
                rig.clearingAnchor = CreateChild(parent, "Sunlit Clearing", new Vector3(1.05f, 0f, -0.55f));
                rig.canopyAnchor.localRotation = Quaternion.Euler(0f, 35f, 0f);
                rig.clearingAnchor.localRotation = Quaternion.Euler(0f, -35f, 0f);

                var characterMaterial = rig.CreateCharacterMaterial();
                Undo.RegisterCreatedObjectUndo(characterMaterial, UndoName);
                rig.walker = HybridDemoWalker.BuildArticulatedCharacter(parent, characterMaterial, out var flashlightMount);

                rig.walker.walkSurface = surface;

                rig.proxyCanopyBlocker = CreateProxy(parent, "Proxy Canopy Blocker", PrimitiveType.Cube,
                    new Vector3(-0.15f, 2.1f, 0.90f), new Vector3(1.4f, 1.6f, 1.2f));
                var blocker = rig.proxyCanopyBlocker.GetComponent<MeshRenderer>();
                blocker.sharedMaterial = characterMaterial;
                blocker.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                blocker.receiveShadows = false;

                var receiverShader = Shader.Find("Hidden/Gaussian Splatting/HybridDemoProxyShadowReceiver");
                if (!receiverShader)
                    throw new InvalidOperationException("Import the Hybrid Reference Demo proxy receiver shader before building.");
                var receiverMaterial = new Material(receiverShader) { name = "Hybrid Demo Proxy Receiver" };
                Undo.RegisterCreatedObjectUndo(receiverMaterial, UndoName);
                rig.proxyFloorReceiver = CreateProxy(parent, "Proxy Floor Receiver", PrimitiveType.Plane,
                    Vector3.up * 0.01f, new Vector3(0.8f, 1f, 0.6f));
                var receiver = rig.proxyFloorReceiver.GetComponent<MeshRenderer>();
                receiver.sharedMaterial = receiverMaterial;
                receiver.shadowCastingMode = ShadowCastingMode.Off;
                receiver.receiveShadows = true;

                rig.directionalSunLight = CreateLight(parent, "Demo Sun", LightType.Directional, new Vector3(34f, -75f, 0f));
                GSProbeHdrpAdapter.ApplyLightIntensity(rig.directionalSunLight, LightType.Directional, 1.2f, new Color(1f, 0.88f, 0.71f));
                rig.shoulderSpotLight = CreateLight(flashlightMount, "Shoulder Spotlight", LightType.Spot, new Vector3(18f, 0f, 0f));
                rig.shoulderSpotLight.range = 8f;
                rig.shoulderSpotLight.spotAngle = 48f;
                GSProbeHdrpAdapter.ApplyLightIntensity(rig.shoulderSpotLight, LightType.Spot, 8f, new Color(1f, 0.45f, 0.08f));

                rig.shadowRenderer = shadow;
                if (!shadow)
                {
                    rig.shadowRenderer = root.AddComponent<GaussianSplatShadowRenderer>();
                    rig.shadowRenderer.directionalShadowDistance = 20f;
                    rig.shadowRenderer.meshShadowStrength = 0.85f;
                    rig.shadowRenderer.shadowCubemapResolution = 512;
                }

                rig.reflectionProbe = CreateChild(parent, "Demo Reflection Probe", Vector3.up * 1.2f).gameObject.AddComponent<ReflectionProbe>();
                rig.reflectionProbe.mode = ReflectionProbeMode.Custom;
                rig.reflectionProbe.size = new Vector3(8f, 3f, 6f);
                rig.reflectionProbe.boxProjection = true;

                var view = CreateChild(parent, "Demo Camera", new Vector3(0.6f, 3.2f, -5.4f));
                view.rotation = Quaternion.LookRotation(parent.TransformPoint(new Vector3(0f, 0.88f, 0.35f)) - view.position, parent.up);
                rig.demoCamera = view.gameObject.AddComponent<Camera>();
                rig.demoCamera.fieldOfView = 39f;
                rig.demoCamera.clearFlags = CameraClearFlags.SolidColor;
                rig.demoCamera.backgroundColor = new Color(0.22f, 0.29f, 0.33f);
                if (!Camera.main || (previousRig && Camera.main == previousRig.demoCamera))
                    view.tag = "MainCamera";

                if (shadow)
                    Undo.RegisterCompleteObjectUndo(shadow, UndoName);
                BindFeet(rig.shadowRenderer, rig.walker, previousRoot ? previousRig.walker : null);
                rig.ApplyComparisonMode(DemoComparisonMode.MultiLightQtsm);
                rig.ApplyPosePreset(DemoPosePreset.UnderCanopy);
                root.SetActive(true);
                Undo.RegisterCreatedObjectUndo(root, UndoName);
                registered = true;

                if (ownedBackdrop)
                    Undo.SetTransformParent(backdrop.transform, parent, UndoName);
                if (previousRoot)
                    Undo.DestroyObjectImmediate(previousRoot);

                if (backdrop && backdropSourcePath != null && backdrop.m_SourcePath != backdropSourcePath)
                {
                    Undo.RegisterCompleteObjectUndo(backdrop, UndoName);
                    backdrop.m_SourcePath = backdropSourcePath;
                    backdrop.Reload();
                }

                EditorSceneManager.MarkSceneDirty(scene);
                Selection.activeGameObject = root;
                Undo.CollapseUndoOperations(group);
                return rig;
            }
            catch
            {
                if (root && !registered)
                    Object.DestroyImmediate(root);
                Undo.RevertAllDownToGroup(group);
                throw;
            }
        }

        static void BindFeet(GaussianSplatShadowRenderer shadow, HybridDemoWalker walker, HybridDemoWalker previous)
        {
            var contacts = shadow.contactShadowCasters;
            var left = walker.leftFoot.GetComponent<MeshRenderer>();
            var right = walker.rightFoot.GetComponent<MeshRenderer>();
            if (contacts == null || contacts.Length == 0)
            {
                shadow.contactShadowCasters = new[] { left, right };
                return;
            }
            if (!previous) return;
            // On rebuild, replace only references into the outgoing rig. Keep hand-authored props.
            for (int i = 0; i < contacts.Length; i++)
            {
                if (!contacts[i]) continue;
                if (contacts[i].transform == previous.leftFoot) contacts[i] = left;
                else if (contacts[i].transform == previous.rightFoot) contacts[i] = right;
            }
        }

        // Also runnable with -executeMethod, without loading a scan or changing the open demo.
        public static void CheckFootPlacement()
        {
            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var root = new GameObject("Footing check");
                SceneManager.MoveGameObjectToScene(root, scene);
                var floor = root.AddComponent<BoxCollider>();
                floor.size = new Vector3(4f, 0.2f, 4f);
                floor.center = Vector3.down * 0.1f;
                var walker = HybridDemoWalker.BuildArticulatedCharacter(root.transform, null, out _);
                walker.walkSurface = floor;
                Physics.SyncTransforms();
                var anchor = Vector3.zero;
                for (int i = 0; i <= 32; i++)
                {
                    float t = i / 32f;
                    walker.SetDeterministicPose(Vector3.forward * (t * 0.46f), Quaternion.identity, t * Mathf.PI);
                    var sole = walker.leftFoot.TransformPoint(Vector3.down * 0.5f);
                    if (i == 0) anchor = sole;
                    if (Mathf.Abs(sole.y) > 0.001f || Vector3.Distance(sole, anchor) > 0.001f)
                        throw new InvalidOperationException($"Support foot lost its contact at phase {t}.");
                    if (i == 16 && walker.rightFoot.TransformPoint(Vector3.down * 0.5f).y < 0.07f)
                        throw new InvalidOperationException("The swinging foot did not clear the floor.");
                }
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        public static List<string> ValidateScene(HybridDemoRig rig = null)
        {
            var scene = rig ? rig.gameObject.scene : SceneManager.GetActiveScene();
            if (!rig)
                rig = FindRig(scene);
            var diagnostics = new List<string>();
            if (!rig)
                diagnostics.Add("Build the Hybrid Reference Demo rig in the active scene.");
            else
            {
                Require(rig.backdropRenderer, nameof(rig.backdropRenderer), diagnostics);
                Require(rig.shadowRenderer, nameof(rig.shadowRenderer), diagnostics);
                Require(rig.walker, nameof(rig.walker), diagnostics);
                Require(rig.demoCamera, nameof(rig.demoCamera), diagnostics);
                Require(rig.canopyAnchor, nameof(rig.canopyAnchor), diagnostics);
                Require(rig.clearingAnchor, nameof(rig.clearingAnchor), diagnostics);
                Require(rig.directionalSunLight, nameof(rig.directionalSunLight), diagnostics);
                Require(rig.shoulderSpotLight, nameof(rig.shoulderSpotLight), diagnostics);
                Require(rig.collisionFloor, nameof(rig.collisionFloor), diagnostics);
                Require(rig.proxyCanopyBlocker, nameof(rig.proxyCanopyBlocker), diagnostics);
                Require(rig.proxyFloorReceiver, nameof(rig.proxyFloorReceiver), diagnostics);
                if (rig.backdropRenderer)
                {
                    try
                    {
                        string source = GaussianSplatReader.ResolvePath(Application.streamingAssetsPath, rig.backdropRenderer.m_SourcePath);
                        if (!GaussianSplatPaths.IsUrl(source) && !File.Exists(source))
                            diagnostics.Add($"Backdrop file '{source}' is missing. Set the PLY / SPZ / glTF / GLB / SOG field to an existing file or URL.");
                    }
                    catch (ArgumentException e)
                    {
                        diagnostics.Add($"Set a valid PLY / SPZ / glTF / GLB / SOG source on the demo backdrop. {e.Message}");
                    }
                }
            }

            // A second enabled component would take over when comparison mode enables the demo's component.
            if (SceneComponents<GaussianSplatShadowRenderer>(scene).Count(s => s.isActiveAndEnabled || (rig && s == rig.shadowRenderer)) > 1)
                diagnostics.Add("Multiple GaussianSplatShadowRenderer components would be active in the comparison. Disable the extra renderers.");

            var pipeline = GraphicsSettings.currentRenderPipeline;
            switch (pipeline ? pipeline.GetType().Name : null)
            {
#if GS_DEMO_URP
                case "UniversalRenderPipelineAsset":
                    ValidateUrp(pipeline, rig ? rig.demoCamera : null, diagnostics);
                    break;
#endif
#if GS_DEMO_HDRP
                case "HDRenderPipelineAsset":
                    ValidateHdrp(scene, rig, diagnostics);
                    break;
#endif
                case null:
                    break;
                default:
                    diagnostics.Add($"The demo requires BiRP, URP, or HDRP. The active pipeline is {pipeline.GetType().Name}.");
                    break;
            }
            return diagnostics;
        }

#if GS_DEMO_URP
        static void ValidateUrp(RenderPipelineAsset pipeline, Camera camera, List<string> diagnostics)
        {
            // Serialized fields let the sample compile even when this render pipeline is absent.
            var settings = new SerializedObject(pipeline);
            var renderers = settings.FindProperty("m_RendererDataList");
            int fallback = settings.FindProperty("m_DefaultRendererIndex")?.intValue ?? -1;
            var cameraData = camera ? camera.GetComponent("UniversalAdditionalCameraData") : null;
            int index = cameraData ? new SerializedObject(cameraData).FindProperty("m_RendererIndex")?.intValue ?? -1 : -1;
            Object GetRenderer(int i) => renderers != null && i >= 0 && i < renderers.arraySize
                ? renderers.GetArrayElementAtIndex(i).objectReferenceValue : null;
            var data = GetRenderer(index);
            if (!data)
                data = GetRenderer(fallback);
            var features = data ? new SerializedObject(data).FindProperty("m_RendererFeatures") : null;
            for (int i = 0; features != null && i < features.arraySize; ++i)
            {
                var feature = features.GetArrayElementAtIndex(i).objectReferenceValue;
                if (feature && feature.GetType().FullName == "GaussianSplatting.Runtime.GaussianSplatURPFeature" &&
                    (new SerializedObject(feature).FindProperty("m_Active")?.boolValue ?? true))
                    return;
            }

            diagnostics.Add("Add and enable GaussianSplatURPFeature on the URP renderer used by the demo camera.");
        }
#endif

#if GS_DEMO_HDRP
        static void ValidateHdrp(Scene scene, HybridDemoRig rig, List<string> diagnostics)
        {
            bool found = false;
            bool afterPostProcess = false;
            foreach (var component in SceneComponents<Behaviour>(scene))
            {
                if (!component || !component.isActiveAndEnabled ||
                    component.GetType().FullName != "UnityEngine.Rendering.HighDefinition.CustomPassVolume")
                    continue;
                var volume = new SerializedObject(component);
                var passes = volume.FindProperty("customPasses");
                for (int i = 0; passes != null && i < passes.arraySize; ++i)
                {
                    var pass = passes.GetArrayElementAtIndex(i);
                    if (pass.managedReferenceValue?.GetType().FullName != "GaussianSplatting.Runtime.GaussianSplatHDRPPass" ||
                        !(pass.FindPropertyRelative("enabled")?.boolValue ?? true))
                        continue;
                    found = true;
                    var injection = volume.FindProperty("injectionPoint");
                    afterPostProcess |= injection != null && injection.enumNames[injection.enumValueIndex] == "AfterPostProcess";
                }
            }
            if (!found)
                diagnostics.Add("Add an enabled GaussianSplatHDRPPass to a Custom Pass Volume in the demo scene.");
            if (afterPostProcess && rig && rig.shadowRenderer && rig.shadowRenderer.enableMeshShadowReceiving)
                diagnostics.Add("Set the HDRP Custom Pass Volume injection point to BeforeTransparent for mesh shadow receiving.");
        }
#endif

        internal static HybridDemoRig FindRig(Scene scene) =>
            SceneComponents<HybridDemoRig>(scene).OrderByDescending(rig => !rig.transform.parent && rig.name == RootName).FirstOrDefault();

        static IEnumerable<T> SceneComponents<T>(Scene scene) where T : Component =>
            scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<T>(true)).Where(component => component);

        static void Require(Object reference, string field, List<string> diagnostics)
        {
            if (!reference)
                diagnostics.Add($"Assign {field} on the HybridDemoRig or rebuild the demo.");
        }

        static Transform CreateChild(Transform parent, string name, Vector3 localPosition)
        {
            var child = new GameObject(name).transform;
            child.SetParent(parent, false);
            child.localPosition = localPosition;
            return child;
        }

        static GameObject CreateProxy(Transform parent, string name, PrimitiveType shape, Vector3 position, Vector3 scale)
        {
            var proxy = GameObject.CreatePrimitive(shape);
            proxy.name = name;
            proxy.transform.SetParent(parent, false);
            proxy.transform.localPosition = position;
            proxy.transform.localScale = scale;
            Object.DestroyImmediate(proxy.GetComponent<Collider>());
            return proxy;
        }

        static Light CreateLight(Transform parent, string name, LightType type, Vector3 angles)
        {
            var light = CreateChild(parent, name, Vector3.zero).gameObject.AddComponent<Light>();
            light.transform.localRotation = Quaternion.Euler(angles);
            light.type = type;
            light.shadows = LightShadows.Soft;
            return light;
        }
    }
}
