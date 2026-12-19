// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using Shadow = GaussianSplatting.Runtime.GaussianSplatShadowRenderer;

namespace GaussianSplatting.Editor
{
    public static class GaussianSplatWizardTests
    {
        // Run with graphics and without -quit: real renderer uploads advance on editor updates.
        public static void RunBatch()
        {
            Require(Application.isBatchMode, "Wizard tests require a dedicated batch editor.");
            var tests = ExerciseWizard();
            double deadline = EditorApplication.timeSinceStartup + 120;
            string logError = null;
            Application.logMessageReceivedThreaded += OnLog;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.update += Tick;

            void OnLog(string message, string trace, LogType type)
            {
                if (type is LogType.Error or LogType.Exception or LogType.Assert)
                    Interlocked.CompareExchange(ref logError, message + "\n" + trace, null);
            }

            void BeforeReload() => Finish(new InvalidOperationException("Assembly reload interrupted wizard tests."));

            void Tick()
            {
                try
                {
                    if (EditorApplication.timeSinceStartup > deadline)
                        throw new TimeoutException("Timed out waiting for the wizard's splat uploads.");
                    if (Volatile.Read(ref logError) == null && tests.MoveNext()) return;
                }
                catch (Exception e) { Finish(e); return; }
                Finish(null);
            }

            void Finish(Exception failure)
            {
                EditorApplication.update -= Tick;
                AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
                try { tests.Dispose(); } // Also runs fixture cleanup on timeout or logged error.
                catch (Exception e) { failure = failure == null ? e : new AggregateException(failure, e); }
                Application.logMessageReceivedThreaded -= OnLog;
                bool passed = failure == null && Volatile.Read(ref logError) == null;
                if (passed) Debug.Log("[WizardTests] PASS");
                else Debug.LogError($"[WizardTests] FAIL: {failure}\n{logError}");
                EditorApplication.Exit(passed ? 0 : 1);
            }
        }

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        static T[] All<T>() where T : Component =>
            Object.FindObjectsByType<T>(FindObjectsInactive.Include, FindObjectsSortMode.None);

        static T Only<T>() where T : Component
        {
            var found = All<T>();
            Require(found.Length == 1, $"Expected one {typeof(T).Name}, found {found.Length}.");
            return found[0];
        }

        static void WritePly(string path, int count)
        {
            const string fields = "x y z scale_0 scale_1 scale_2 rot_0 rot_1 rot_2 rot_3 f_dc_0 f_dc_1 f_dc_2 opacity";
            string header = $"ply\nformat binary_little_endian 1.0\nelement vertex {count}\n";
            foreach (string field in fields.Split(' ')) header += $"property float {field}\n";
            using var writer = new BinaryWriter(File.Open(path, FileMode.CreateNew, FileAccess.Write));
            writer.Write(Encoding.ASCII.GetBytes(header + "end_header\n"));
            for (int i = 0; i < count; ++i)
                foreach (float value in new float[] { i, 0, 3, -3, -3, -3, 1, 0, 0, 0, 0, 0, 0, 1 })
                    writer.Write(value);
        }

        static bool Loaded(GaussianSplatRenderer renderer, string source, int count)
        {
            Require(renderer && renderer.isActiveAndEnabled && renderer.m_SourcePath == source,
                $"Missing renderer or wrong source, expected '{source}'.");
            Require(string.IsNullOrEmpty(renderer.loadError), $"Load failed: {renderer.loadError}");
            if (renderer.isLoading) return false;
            Require(renderer.HasValidRenderSetup && renderer.splatCount == count,
                $"Expected {count} uploaded splat(s) from '{source}', got {renderer.splatCount}.");
            return true;
        }

        static void UndoOnce()
        {
            Undo.FlushUndoRecordObjects();
            Undo.IncrementCurrentGroup();
            Undo.PerformUndo();
        }

        static IEnumerator<object> ExerciseWizard()
        {
            Require(!EditorApplication.isPlayingOrWillChangePlaymode, "Expected Edit Mode.");
            // The wizard scans all loaded scenes. Never let it target a project scene or a stale selection.
            for (int i = 0; i < SceneManager.sceneCount; ++i)
                Require(!SceneManager.GetSceneAt(i).isDirty, "Refusing to close a dirty scene.");
            string stem = Path.Combine(Application.temporaryCachePath, "WizardTests-" + Guid.NewGuid().ToString("N"));
            string first = stem + "-one.ply", second = stem + "-two.ply";
            GaussianSplatSceneSetupWizard wizard = null;
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            try
            {
                Require(scene.IsValid() && scene.isLoaded && scene == SceneManager.GetActiveScene(), "No test scene.");
                Selection.activeObject = null;
                WritePly(first, 1);
                WritePly(second, 2);
                new GameObject("Test options").AddComponent<GaussianSplatRenderingOptions>();
                var camera = new GameObject("Existing camera").AddComponent<Camera>();
                camera.tag = "MainCamera";
                camera.fieldOfView = 47;
                camera.transform.position = new Vector3(1, 2, -5);
                var point = new GameObject("Key").AddComponent<Light>();
                point.type = LightType.Point;
                point.shadows = LightShadows.Hard;
                point.intensity = 2.5f;
                point.range = 17;
                point.transform.position = new Vector3(3, 4, 5);
                var fill = new GameObject("Fill").AddComponent<Light>();
                fill.type = LightType.Point;
                fill.shadows = LightShadows.None;

                void CheckRig()
                {
                    Require(camera && Only<Camera>() == camera && Camera.main == camera &&
                            Mathf.Approximately(camera.fieldOfView, 47) && camera.transform.position == new Vector3(1, 2, -5),
                        "Wizard replaced or changed the main camera.");
                    Require(All<Light>().Length == 2 && point && fill && point.isActiveAndEnabled && fill.isActiveAndEnabled &&
                            point.type == LightType.Point && point.intensity == 2.5f && point.range == 17 &&
                            point.shadows == LightShadows.Hard && point.transform.position == new Vector3(3, 4, 5) &&
                            fill.type == LightType.Point && fill.shadows == LightShadows.None,
                        "Wizard replaced or changed existing lights.");
                }

                Require(EditorApplication.ExecuteMenuItem("Tools/Gaussian Splats/Scene Setup Wizard"), "Wizard menu failed.");
                var windows = Resources.FindObjectsOfTypeAll<GaussianSplatSceneSetupWizard>();
                Require(windows.Length == 1, $"Expected one wizard window, found {windows.Length}.");
                wizard = windows[0];
                Require(wizard.MainCamera == camera && wizard.ShadowLightCount == 1, "Incorrect initial scene scan.");
                point.enabled = false;
                wizard.Scan();
                Require(wizard.ShadowLightCount == 0, "Disabled or shadowless light passed the scan.");
                point.enabled = true;
                wizard.Scan();

                wizard.SetSourcePath("unsupported.txt");
                Require(!wizard.TryCreateRenderer() && !wizard.TryApplyBasicSetup() &&
                        All<GaussianSplatRenderer>().Length == 0 && All<Shadow>().Length == 0,
                    "Invalid source created scene objects.");
                wizard.SetSourcePath("  " + first + "  ");
                Require(!wizard.TryAssignToSelected(), "Assigned without a selected renderer.");
                Require(wizard.TryApplyBasicSetup(), "Basic setup failed on an empty scene.");
                var created = Only<GaussianSplatRenderer>();
                var shadow = Only<Shadow>();
                var splatObject = created.gameObject;
                var shadowObject = shadow.gameObject;
                while (!Loaded(created, first, 1)) yield return null;
                Require(shadow.lightDiscoveryMode == Shadow.LightDiscoveryMode.AutoSceneLights && shadow.pointLight == point,
                    "Basic setup did not configure the new shadow renderer.");
                CheckRig();
                UndoOnce();
                Require(!splatObject && !shadowObject && All<GaussianSplatRenderer>().Length == 0 && All<Shadow>().Length == 0,
                    "A single Undo should remove both objects created by basic setup.");
                CheckRig();

                var existing = new GameObject("Existing renderer").AddComponent<GaussianSplatRenderer>();
                Selection.activeGameObject = existing.gameObject;
                wizard.Scan();
                foreach (string invalid in new[] { "  ", "unsupported.txt" })
                {
                    wizard.SetSourcePath(invalid);
                    int group = Undo.GetCurrentGroup();
                    Require(!wizard.HasValidSource && !wizard.CanApplyBasicSetup && !wizard.TryApplyBasicSetup() &&
                            !wizard.TryAssignToSelected() && !wizard.TryCreateRenderer() &&
                            Undo.GetCurrentGroup() == group && Only<GaussianSplatRenderer>() == existing &&
                            string.IsNullOrEmpty(existing.m_SourcePath) && All<Shadow>().Length == 0,
                        "An empty target still needs a valid source before starting an action.");
                }

                Require(wizard.TryEnsureShadowRenderer(), "Ensure Shadow Renderer failed.");
                shadow = Only<Shadow>();
                Require(wizard.TryEnsureShadowRenderer() && Only<Shadow>() == shadow, "Ensure duplicated the shadow renderer.");
                Require(wizard.TryConfigureSceneLights() && shadow.pointLight == point &&
                        shadow.lightDiscoveryMode == Shadow.LightDiscoveryMode.AutoSceneLights, "Light discovery failed.");
                UndoOnce();
                Require(Only<Shadow>() == shadow && !shadow.pointLight && shadow.lightDiscoveryMode == Shadow.LightDiscoveryMode.Manual,
                    "Undo did not restore manual discovery and the empty light slot.");

                shadow.pointLight = fill; // An explicit binding must win over the first eligible point light.
                wizard.SetSourcePath(first);
                Require(wizard.TryApplyBasicSetup() && Only<GaussianSplatRenderer>() == existing,
                    "Basic setup did not reuse the empty renderer.");
                while (!Loaded(existing, first, 1)) yield return null;
                int revision = existing.EditorSourceRevision;
                wizard.SetSourcePath(second);
                Require(wizard.TryApplyBasicSetup() && Only<GaussianSplatRenderer>() == existing && Only<Shadow>() == shadow &&
                        existing.EditorSourceRevision == revision && Loaded(existing, first, 1) && shadow.pointLight == fill &&
                        shadow.lightDiscoveryMode == Shadow.LightDiscoveryMode.AutoSceneLights,
                    "Reapplying setup replaced an object, reloaded the source or overwrote an explicit point light.");
                CheckRig();

                Require(wizard.TryCreateRenderer(), "Create Splat Renderer failed.");
                var added = Selection.activeGameObject.GetComponent<GaussianSplatRenderer>();
                Require(added && added != existing && All<GaussianSplatRenderer>().Length == 2, "New renderer not selected.");
                while (!Loaded(added, second, 2)) yield return null;
                int otherRevision = added.EditorSourceRevision;
                Selection.activeGameObject = existing.gameObject;
                wizard.SetSourcePath("unsupported.txt");
                Require(!wizard.TryAssignToSelected() && Loaded(existing, first, 1) && existing.EditorSourceRevision == revision,
                    "Invalid assignment disturbed an existing source.");
                wizard.SetSourcePath(second);
                Require(wizard.TryAssignToSelected(), "Assign to Selected Renderer failed.");
                while (!Loaded(existing, second, 2)) yield return null;
                UndoOnce();
                Require(existing.m_SourcePath == first && added.EditorSourceRevision == otherRevision && Loaded(added, second, 2),
                    "Assignment or Undo did not isolate the selected source.");
                CheckRig();
            }
            finally
            {
                try
                {
                    try { if (wizard) wizard.Close(); }
                    finally
                    {
                        Selection.activeObject = null;
                        if (scene.isLoaded) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    }
                }
                finally
                {
                    try { File.Delete(first); }
                    finally { File.Delete(second); }
                }
            }
        }
    }
}
