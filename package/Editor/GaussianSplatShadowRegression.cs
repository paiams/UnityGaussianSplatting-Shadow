// SPDX-License-Identifier: MIT

using System;
using System.Globalization;
using System.IO;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GaussianSplatting.Editor
{
#if UNITY_6000_5_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class GaussianSplatShadowRegression
    {
        const string kLog = "[ShadowRegression]";
        const int kWarmupFrames = 3;
        static Run s_Run;

        [MenuItem("Tools/Gaussian Splats/Debug/Validate Shadow Regression")]
        public static void Validate() => Start(false);

        // Do not pass -quit: the editor update loop also advances asynchronous splat loading.
        public static void RunBatch() => Start(Application.isBatchMode);

        static void Start(bool batch)
        {
            if (s_Run != null)
            {
                Debug.LogError($"{kLog} A run is already in progress.");
                return;
            }
            s_Run = new Run();
            s_Run.Begin(batch);
        }

        [Serializable]
        struct Metrics
        {
            public double rmse, psnr;
            public int diffPixels;
            public bool identical;
        }

        [Serializable]
        class Capture
        {
            public string caseName, path, referencePath, status;
            public bool shadowsEnabled, compared, passed;
            public Metrics metrics;
        }

        [Serializable]
        class Report
        {
            public string scene, camera, mode, error;
            public int width, height;
            public float thresholdPsnr = 40f;
            public string shadowRenderer, shadowBackendMode, lightDiscoveryMode;
            public int shadowCubemapResolution, maxDirtySlicesPerFrame;
            public bool enableMeshShadowCasting, enableMeshShadowReceiving, enableDenoiser, halfResShadow;
            public Capture[] cases =
            {
                new Capture { caseName = "shadow-on", shadowsEnabled = true },
                new Capture { caseName = "shadow-off", shadowsEnabled = false }
            };
            public Metrics onVsOff;
            public bool smokePassed, passed;
        }

        class Run
        {
            readonly Report m_Report = new();
            string m_Output, m_Reference, m_CameraName;
            bool m_Batch, m_UpdateBaselines;
            GaussianSplatRenderer[] m_Splats;
            GaussianSplatShadowRenderer m_Shadow;
            Camera m_Camera;
            double m_Deadline;
            int m_Warmup;

            public void Begin(bool batch)
            {
                m_Batch = batch;
                try
                {
                    m_Output = Path.Combine(Application.temporaryCachePath, "ShadowRegression");
                    if (batch) ParseArguments(Environment.GetCommandLineArgs());
                    if (m_UpdateBaselines && m_Reference == null)
                        m_Reference = Path.Combine(m_Output, "Baselines");
                    if (m_Reference != null && string.Equals(Path.GetFullPath(m_Reference).TrimEnd('/', '\\'),
                            Path.GetFullPath(m_Output).TrimEnd('/', '\\'), StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Reference and output directories must be different.");
                    m_Report.mode = m_UpdateBaselines ? "update baselines (no comparison)" :
                        m_Reference == null ? "capture only (no reference compared)" : "compare baselines";
                    Directory.CreateDirectory(m_Output);
                    var scene = m_Report.scene == null ? SceneManager.GetActiveScene() : EditorSceneManager.OpenScene(m_Report.scene);
                    if (!scene.IsValid() || !scene.isLoaded)
                        throw new InvalidOperationException($"No loaded scene: {m_Report.scene}. Use -shadowRegressionScene Assets/....unity");
                    m_Report.scene = scene.path;
                    FindComponents(scene);
                    m_Deadline = EditorApplication.timeSinceStartup + 300;
                    EditorApplication.update += Update;
                    AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
                    if (!batch) EditorUtility.DisplayProgressBar("Shadow regression", "Loading splats", 0f);
                }
                catch (Exception e) { Finish(e.Message); }
            }

            void ParseArguments(string[] args)
            {
                for (int i = 0; i < args.Length; ++i)
                {
                    string key = args[i];
                    if (!key.StartsWith("-shadowRegression", StringComparison.Ordinal)) continue;
                    if (key == "-shadowRegressionUpdateBaselines")
                    {
                        m_UpdateBaselines = true;
                        continue;
                    }
                    if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("-", StringComparison.Ordinal))
                        throw new ArgumentException($"Missing value for {key}");
                    string value = args[i];
                    switch (key)
                    {
                        case "-shadowRegressionScene": m_Report.scene = value; break;
                        case "-shadowRegressionCamera": m_CameraName = value; break;
                        case "-shadowRegressionReference": m_Reference = Path.GetFullPath(value); break;
                        case "-shadowRegressionOutput": m_Output = Path.GetFullPath(value); break;
                        case "-shadowRegressionThresholdPsnr":
                            if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float threshold) ||
                                !(threshold > 0) || float.IsInfinity(threshold))
                                throw new ArgumentException($"Expected a positive PSNR threshold in dB, got '{value}'.");
                            m_Report.thresholdPsnr = threshold;
                            break;
                        default: throw new ArgumentException($"Unknown shadow regression argument: {key}");
                    }
                }
            }

            static T[] Active<T>(Scene scene) where T : Behaviour =>
                Array.FindAll(Object.FindObjectsByType<T>(FindObjectsSortMode.InstanceID),
                    item => item.gameObject.scene == scene && item.isActiveAndEnabled);

            void FindComponents(Scene scene)
            {
                m_Splats = Active<GaussianSplatRenderer>(scene);
                if (m_Splats.Length == 0)
                    throw new InvalidOperationException($"Scene '{scene.name}' needs an active GaussianSplatRenderer.");
                var shadows = Active<GaussianSplatShadowRenderer>(scene);
                if (shadows.Length != 1)
                    throw new InvalidOperationException($"Scene '{scene.name}' needs exactly one active GaussianSplatShadowRenderer (found {shadows.Length}).");
                m_Shadow = shadows[0];
                var cameras = Active<Camera>(scene);
                if (m_CameraName != null)
                    m_Camera = Array.Find(cameras, c => c.name == m_CameraName);
                else if (cameras.Length != 0)
                    m_Camera = Array.Find(cameras, c => c == Camera.main) ?? cameras[0];
                if (!m_Camera)
                    throw new InvalidOperationException($"Scene '{scene.name}' has no enabled camera matching '{m_CameraName ?? "any"}'.");
                m_Report.camera = m_Camera.name;
                // Some batchmode projects have no Game view dimensions yet.
                m_Report.width = m_Camera.pixelWidth;
                m_Report.height = m_Camera.pixelHeight;
                if (m_Report.width <= 0 || m_Report.height <= 0)
                {
                    m_Report.width = 1280;
                    m_Report.height = 720;
                }
            }

            bool Ready()
            {
                if (!m_Camera || !m_Camera.isActiveAndEnabled || !m_Shadow || !m_Shadow.isActiveAndEnabled)
                    throw new InvalidOperationException("Camera or GaussianSplatShadowRenderer disappeared or was disabled.");
                bool loading = false;
                foreach (var splat in m_Splats)
                {
                    if (!splat || !splat.isActiveAndEnabled)
                        throw new InvalidOperationException("A GaussianSplatRenderer disappeared or was disabled.");
                    if (!string.IsNullOrEmpty(splat.loadError))
                        throw new InvalidOperationException($"Cannot load '{splat.m_SourcePath}': {splat.loadError}");
                    if (splat.isLoading) loading = true;
                    else if (!splat.HasValidRenderSetup)
                        throw new InvalidOperationException($"Invalid splat data on '{splat.name}' (source '{splat.m_SourcePath}').");
                }
                return !loading;
            }

            void Update()
            {
                try
                {
                    if (EditorApplication.timeSinceStartup > m_Deadline)
                        throw new TimeoutException("Timed out loading splats or warming up shadows after 300 seconds.");
                    if (!Ready())
                    {
                        m_Warmup = 0;
                        return;
                    }
                    if (m_Warmup < kWarmupFrames)
                    {
                        if (m_Warmup == 0)
                        {
                            if (!m_Shadow.HasValidLightSource)
                                throw new InvalidOperationException("GaussianSplatShadowRenderer has no valid light source. Check the light and discovery settings.");
                            if (GaussianSplatRenderSystem.instance.GetActiveShadowRenderer() != m_Shadow || !m_Shadow.HasValidDeferredShadowSetup)
                                throw new InvalidOperationException("The selected shadow renderer is not active. Check splat registration and shadow shader resources.");
                            m_Shadow.MarkShadowsDirty();
                        }
                        if (!m_Batch) EditorUtility.DisplayProgressBar("Shadow regression", "Warming up shadows", (float)m_Warmup / kWarmupFrames);
                        Render(null);
                        ++m_Warmup;
                        EditorApplication.QueuePlayerLoopUpdate();
                        return;
                    }
                    CapturePair();
                }
                catch (Exception e)
                {
                    Finish(e.Message);
                    return;
                }
                Finish(m_Report.error);
            }

            void CapturePair()
            {
                m_Report.shadowRenderer = m_Shadow.name;
                m_Report.shadowBackendMode = m_Shadow.shadowBackendMode.ToString();
                m_Report.lightDiscoveryMode = m_Shadow.lightDiscoveryMode.ToString();
                m_Report.shadowCubemapResolution = m_Shadow.shadowCubemapResolution;
                m_Report.maxDirtySlicesPerFrame = m_Shadow.maxDirtySlicesPerFrame;
                m_Report.enableMeshShadowCasting = m_Shadow.enableMeshShadowCasting;
                m_Report.enableMeshShadowReceiving = m_Shadow.enableMeshShadowReceiving;
                m_Report.enableDenoiser = m_Shadow.enableDenoiser;
                m_Report.halfResShadow = m_Shadow.halfResShadow;

                // Keep both renders in the same update to minimize animation and temporal jitter.
                var on = Render(m_Report.cases[0]);
                bool baked = m_Shadow.HasValidShadowMap;
                var off = Render(m_Report.cases[1]);
                m_Report.onVsOff = Compare(on, off);
                m_Report.smokePassed = baked && !m_Report.onVsOff.identical;
                if (!baked) m_Report.error = "No valid shadow map after warm-up. Check the render pipeline's splat pass and camera visibility.";
                else if (!m_Report.smokePassed) m_Report.error = "Shadow-on and shadow-off captures are identical (RGB).";

                CheckReference(m_Report.cases[0], on);
                CheckReference(m_Report.cases[1], off);
                foreach (var item in m_Report.cases)
                    if (!item.passed && m_Report.error == null)
                        m_Report.error = $"{item.caseName}: {item.status}";
            }

            Color32[] Render(Capture item)
            {
                int width = m_Report.width, height = m_Report.height;
                var previousTarget = m_Camera.targetTexture;
                var previousActive = RenderTexture.active;
                var position = m_Camera.transform.localPosition;
                var rotation = m_Camera.transform.localRotation;
                float fov = m_Camera.fieldOfView;
                var depthMode = m_Camera.depthTextureMode;
                int budget = m_Shadow.maxDirtySlicesPerFrame;
                bool enabled = m_Shadow.enabled;
                var target = RenderTexture.GetTemporary(width, height, 24, GraphicsFormat.R8G8B8A8_SRGB);
                Texture2D texture = null;
                try
                {
                    // Budget zero means all QTSM slices. Editor updates may share a renderedFrameCount;
                    // only lift the throttle for warm-up, never for the measured scene renders.
                    if (item == null) m_Shadow.maxDirtySlicesPerFrame = 0;
                    else
                    {
                        m_Splats[0].InvalidateTemporalHistory();
                        if (!item.shadowsEnabled)
                        {
                            // OnDisable unregisters the renderer synchronously in all three pipelines.
                            m_Shadow.enabled = false;
                            if (GaussianSplatRenderSystem.instance.GetActiveShadowRenderer())
                                throw new InvalidOperationException("Another active shadow renderer would invalidate the shadow-off capture.");
                        }
                    }
                    m_Camera.targetTexture = target;
                    m_Camera.Render();
                    if (item == null) return null;
                    RenderTexture.active = target;
                    texture = new Texture2D(width, height, GraphicsFormat.R8G8B8A8_SRGB, TextureCreationFlags.None);
                    texture.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                    item.path = Path.Combine(m_Output, item.caseName + ".png");
                    File.WriteAllBytes(item.path, ImageConversion.EncodeToPNG(texture));
                    return texture.GetPixels32();
                }
                finally
                {
                    if (m_Camera)
                    {
                        m_Camera.targetTexture = previousTarget;
                        m_Camera.depthTextureMode = depthMode;
                        m_Camera.transform.localPosition = position;
                        m_Camera.transform.localRotation = rotation;
                        if (m_Camera.fieldOfView != fov) m_Camera.fieldOfView = fov;
                    }
                    RenderTexture.active = previousActive;
                    RenderTexture.ReleaseTemporary(target);
                    if (texture) Object.DestroyImmediate(texture);
                    if (m_Shadow)
                    {
                        m_Shadow.maxDirtySlicesPerFrame = budget;
                        if (m_Shadow.enabled != enabled)
                        {
                            m_Shadow.enabled = enabled;
                            GaussianSplatRenderSystem.instance.InvalidateTemporalHistory();
                        }
                    }
                }
            }

            void CheckReference(Capture item, Color32[] pixels)
            {
                if (m_Reference == null)
                {
                    item.status = "Captured; no reference compared";
                    item.passed = true;
                    return;
                }
                item.referencePath = Path.Combine(m_Reference, item.caseName + ".png");
                if (m_UpdateBaselines)
                {
                    item.status = "Baseline not updated: smoke check failed";
                    if (!m_Report.smokePassed) return;
                    Directory.CreateDirectory(m_Reference);
                    File.Copy(item.path, item.referencePath, true);
                    item.status = "Baseline updated; no reference compared";
                    item.passed = true;
                    return;
                }
                if (!File.Exists(item.referencePath))
                {
                    item.status = $"Missing reference: {item.referencePath}";
                    return;
                }
                var reference = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                try
                {
                    if (!ImageConversion.LoadImage(reference, File.ReadAllBytes(item.referencePath), false))
                        item.status = $"Cannot decode reference: {item.referencePath}";
                    else if (reference.width != m_Report.width || reference.height != m_Report.height)
                        item.status = $"Reference is {reference.width}x{reference.height}; capture is {m_Report.width}x{m_Report.height}.";
                    else
                    {
                        // GetPixels32 normalizes PNG channel order, unlike reading raw ARGB bytes.
                        item.metrics = Compare(pixels, reference.GetPixels32());
                        item.compared = true;
                        item.passed = item.metrics.identical || item.metrics.psnr >= m_Report.thresholdPsnr;
                        item.status = item.passed ? "Matched" : $"PSNR {item.metrics.psnr:F2} dB below {m_Report.thresholdPsnr:F2} dB";
                    }
                }
                finally { Object.DestroyImmediate(reference); }
            }

            static Metrics Compare(Color32[] a, Color32[] b)
            {
                double sum = 0;
                int changed = 0;
                for (int i = 0; i < a.Length; ++i)
                {
                    int r = a[i].r - b[i].r, g = a[i].g - b[i].g, blue = a[i].b - b[i].b;
                    int squared = r * r + g * g + blue * blue;
                    sum += squared;
                    if (squared != 0) ++changed;
                }
                double rmse = Math.Sqrt(sum / (3.0 * a.Length));
                // JSON has no Infinity. Use a finite sentinel for a perfect match and flag it explicitly.
                return new Metrics { rmse = rmse, psnr = changed == 0 ? 999 : 20 * Math.Log10(255 / rmse),
                    diffPixels = changed, identical = changed == 0 };
            }

            void BeforeReload() => Finish("Assembly reload interrupted shadow regression.");

            void Finish(string error)
            {
                EditorApplication.update -= Update;
                AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
                if (!m_Batch) EditorUtility.ClearProgressBar();
                s_Run = null;
                m_Report.error = error;
                m_Report.passed = error == null;
                string path = null;
                try
                {
                    path = Path.Combine(m_Output, "report.json");
                    Directory.CreateDirectory(m_Output);
                    File.WriteAllText(path, JsonUtility.ToJson(m_Report, true));
                }
                catch (Exception e)
                {
                    m_Report.passed = false;
                    error = $"{error} Cannot write report: {e.Message}";
                }
                if (m_Report.passed) Debug.Log($"{kLog} PASS ({m_Report.mode}): {path}");
                else Debug.LogError($"{kLog} FAIL: {error} Report: {path}");
                if (m_Batch) EditorApplication.Exit(m_Report.passed ? 0 : 1);
            }
        }
    }
}
