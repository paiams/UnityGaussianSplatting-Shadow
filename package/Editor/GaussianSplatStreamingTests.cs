// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.IO;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace GaussianSplatting.Editor
{
    [InitializeOnLoad]
    public static class GaussianSplatStreamingTests
    {
        const string kRun = "GaussianSplatting.StreamingTests.Run";
        const string kDeadline = kRun + ".Deadline";
        const string kComplete = kRun + ".Complete";
        static IEnumerator s_Checks;
        static GaussianSplatStreamingVolume s_Volume;

        // Entering and leaving Play Mode can each discard all static fields and delegates.
        // An unrelated batch job (and every interactive editor) must remain untouched.
        static GaussianSplatStreamingTests()
        {
            if (Application.isBatchMode && SessionState.GetString(kRun, "") != "")
                EditorApplication.update += Tick;
        }

        // Unity.exe -batchmode -projectPath <project> -executeMethod GaussianSplatting.Editor.GaussianSplatStreamingTests.RunBatch
        // Keep graphics enabled for the renderer uploads. Do not pass -quit: this runner owns the exit code.
        public static void RunBatch()
        {
            if (!Application.isBatchMode)
                throw new InvalidOperationException("Streaming tests require -batchmode.");
            try
            {
                Require(!EditorApplication.isPlayingOrWillChangePlaymode, "Start the runner in Edit Mode.");
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                SessionState.SetString(kRun, Guid.NewGuid().ToString("N"));
                SessionState.SetFloat(kDeadline, (float)EditorApplication.timeSinceStartup + 120);
                SessionState.SetBool(kComplete, false);
                EditorApplication.update += Tick; // Also works with domain reload disabled.
                EditorApplication.EnterPlaymode();
            }
            catch (Exception e) { Finish(e); }
        }

        static string DirectoryFor(string id) => Path.Combine(Path.GetTempPath(), "GaussianSplatStreamingTests-" + id);

        static void Tick()
        {
            try
            {
                bool complete = SessionState.GetBool(kComplete, false);
                if (EditorApplication.timeSinceStartup >= SessionState.GetFloat(kDeadline, 0))
                    throw new TimeoutException($"Timed out: {(complete ? "leaving Play Mode" : s_Checks?.Current ?? "entering Play Mode")}");
                if (complete)
                {
                    if (!EditorApplication.isPlayingOrWillChangePlaymode && !Application.isPlaying) Finish(null);
                    return;
                }
                if (!Application.isPlaying || !EditorApplication.isPlaying)
                {
                    Require(s_Checks == null, "Left Play Mode before checks finished.");
                    return;
                }

                // Start only after the entry reload. Let actual player frames run Update and deferred Destroy.
                s_Checks ??= Exercise(DirectoryFor(SessionState.GetString(kRun, "")));
                if (s_Checks.MoveNext()) return;
                SessionState.SetBool(kComplete, true);
                EditorApplication.ExitPlaymode();
            }
            catch (Exception e) { Finish(e); }
        }

        static IEnumerator Exercise(string directory)
        {
            Require(!Directory.Exists(directory), "Unexpected restart during the streaming checks.");
            string manifest = GaussianSplatStreamingFixtures.Write(directory, directory);
            var volume = s_Volume = GaussianSplatStreamingDemo.CreateVolume(manifest);
            var camera = volume.m_Camera.transform;
            var start = camera.position;
            int fullBudget = volume.m_SplatBudget;
            while (!LoadedPair(volume, 0)) yield return "loading the initial pair";
            GaussianSplatSharedSortTests.Verify(volume.m_Camera, volume.GetComponentsInChildren<GaussianSplatRenderer>());

            volume.m_SplatBudget = 2 * GaussianSplatStreamingFixtures.LowCount;
            while (!LoadedPair(volume, 1)) yield return "downgrading both chunks under budget pressure";
            volume.m_SplatBudget = fullBudget;
            while (!LoadedPair(volume, 0)) yield return "restoring full detail";
            Debug.Log("[StreamingTests] Both formats resident at both budget levels");

            // The nearest faces are at z = -1. At z = -11 the distance is just over 10:
            // outside load distance 9 but inside the active limit 11. A change to LOD1
            // proves the planner ran here, rather than observing the previous frame.
            var band = new Vector3(0, 0, -11);
            camera.position = band;
            while (!LoadedPair(volume, 1)) yield return "retaining active chunks in the unload margin";
            camera.position = new Vector3(0, 0, -13);
            while (!Evicted(volume)) yield return "evicting beyond the unload margin";
            camera.position = band;
            double until = Time.unscaledTimeAsDouble + 0.6; // More than two 0.25s planning intervals.
            while (Time.unscaledTimeAsDouble < until)
            {
                Require(Evicted(volume), "Inactive chunks reloaded inside the unload margin.");
                yield return "checking hysteresis on re-entry";
            }
            Require(Evicted(volume), "Chunks became resident outside the load radius.");
            camera.position = start;
            while (!LoadedPair(volume, 0)) yield return "returning to the load radius";
            camera.rotation = Quaternion.Euler(0, 180, 0);
            while (!Evicted(volume)) yield return "evicting behind the camera";
            camera.rotation = Quaternion.identity;
            while (!LoadedPair(volume, 0)) yield return "returning to the camera frustum";
            Debug.Log("[StreamingTests] Distance hysteresis and frustum eviction verified");

            // A single manifest warning is expected for this unsupported version.
            volume.m_ManifestPath = Path.Combine(directory, "invalid.json");
            File.WriteAllText(volume.m_ManifestPath, "{\"version\":0,\"chunks\":[]}");
            volume.ReloadManifest();
            Require(!string.IsNullOrEmpty(volume.manifestError) && volume.manifestError.Contains("version 1"),
                "Invalid manifest was not rejected for its version.");
            RequireCleared(volume);
            while (volume.transform.childCount != 0) yield return "destroying children after invalid reload";
            volume.m_ManifestPath = manifest;
            volume.ReloadManifest();
            while (!LoadedPair(volume, 0)) yield return "recovering after the invalid manifest";
            volume.enabled = false;
            RequireCleared(volume);
            Require(volume.manifestError == null, "Stale error after disable.");
            while (volume.transform.childCount != 0) yield return "destroying children after disable";
            Debug.Log("[StreamingTests] Invalid reload, recovery and disable cleanup verified");
        }

        static bool LoadedPair(GaussianSplatStreamingVolume volume, int lod)
        {
            Require(volume.isReady && volume.totalChunkCount == 2 && volume.manifestError == null,
                volume.manifestError ?? "Expected a valid two-chunk manifest.");
            int count = lod == 0 ? GaussianSplatStreamingFixtures.HighCount : GaussianSplatStreamingFixtures.LowCount;
            var children = volume.GetComponentsInChildren<GaussianSplatRenderer>();
            bool globe = false, knot = false;
            foreach (var child in children)
            {
                Require(string.IsNullOrEmpty(child.loadError), $"{child.name}: {child.loadError}");
                if (!child.isActiveAndEnabled || child.isLoading) return false;
                string file = Path.GetFileName(child.m_SourcePath);
                bool left = file == $"Globe_lod{lod}.gltf";
                if (!left && file != $"Knot_lod{lod}.sog") return false; // Waiting for the planner to switch LOD.
                // activeChunkCount and residentSplats alone also include failed and pending loads.
                Require(child.splatCount == count && child.HasValidRenderSetup,
                    $"{file}: expected {count} uploaded splats, got {child.splatCount}.");
                var bounds = child.localBounds; // The test volume and both children have identity transforms.
                Require((left ? bounds.max.x < 0 : bounds.min.x > 0) && bounds.size.y > 1 &&
                    GeometryUtility.TestPlanesAABB(GeometryUtility.CalculateFrustumPlanes(volume.m_Camera), bounds),
                    $"{file}: unexpected or invisible decoded bounds {bounds}.");
                if (left) globe = true;
                else knot = true;
            }
            return children.Length == 2 && globe && knot && volume.activeChunkCount == 2 &&
                volume.residentSplats == 2 * count && volume.residentSplats <= volume.budget;
        }

        static bool Evicted(GaussianSplatStreamingVolume volume)
        {
            if (volume.activeChunkCount != 0 || volume.residentSplats != 0) return false;
            foreach (var child in volume.GetComponentsInChildren<GaussianSplatRenderer>(true))
                Require(!child.gameObject.activeSelf && !child.isLoading && child.splatCount == 0 && !child.HasValidRenderSetup,
                    $"{child.name}: resources still resident after eviction.");
            return true;
        }

        static void RequireCleared(GaussianSplatStreamingVolume volume) =>
            Require(!volume.isReady && volume.totalChunkCount == 0 && Evicted(volume), "Volume did not release its chunks.");

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        static void Finish(Exception failure)
        {
            EditorApplication.update -= Tick;
            string id = SessionState.GetString(kRun, "");
            SessionState.EraseString(kRun);
            SessionState.EraseFloat(kDeadline);
            SessionState.EraseBool(kComplete);
            try
            {
                if (s_Volume) s_Volume.enabled = false;
                if (id != "" && Directory.Exists(DirectoryFor(id))) Directory.Delete(DirectoryFor(id), true);
            }
            catch (Exception e) { failure = failure == null ? e : new AggregateException(failure, e); }
            if (failure == null) Debug.Log("[StreamingTests] PASS");
            else Debug.LogError($"[StreamingTests] FAIL: {failure}");
            EditorApplication.Exit(failure == null ? 0 : 1);
        }
    }
}
