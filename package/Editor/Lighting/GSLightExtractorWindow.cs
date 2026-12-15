// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Shadow = GaussianSplatting.Runtime.GaussianSplatShadowRenderer;

namespace GaussianSplatting.Editor
{
    public sealed class GSLightExtractorWindow : EditorWindow
    {
        const string SettingsKey = "GaussianSplatting.LightExtractionSettings";
        const string DebugMenu = "Tools/Gaussian Splats/Light Extraction Debug/";
        static readonly string[] LightTypeNames = { "Directional", "Point", "Spot" };
        static readonly int[] LightTypes = { (int)LightType.Directional, (int)LightType.Point, (int)LightType.Spot };
        static readonly string[] ReflectionSizeNames = { "64", "128", "256", "512" };
        static readonly int[] ReflectionSizes = { 64, 128, 256, 512 };

        [SerializeField] List<GaussianSplatRenderer> m_Sources = new();
        [SerializeField] Shadow m_Target;
        [SerializeField] GSExtractionSettings m_Settings = new();
        GSCaptureBundle m_Capture;
        GSInferenceResult m_Inference;
        GSLightRigApplyResult m_Applied;
        Vector2 m_Scroll;
        string m_Error;

        [MenuItem("Tools/Gaussian Splats/Light & Probe Auto-Extractor")]
        static void OpenFromMenu() => Open();

        [MenuItem(DebugMenu + "Analyze Active Scene")]
        static void AnalyzeActiveScene() => RunActiveSceneAnalysis(false);

        [MenuItem(DebugMenu + "Analyze And Apply Active Scene")]
        static void AnalyzeAndApplyActiveScene() => RunActiveSceneAnalysis(true);

        [MenuItem(DebugMenu + "Analyze Active Scene", true)]
        [MenuItem(DebugMenu + "Analyze And Apply Active Scene", true)]
        static bool ValidateActiveSceneAnalysis() => !EditorApplication.isPlayingOrWillChangePlaymode;

        static GSExtractionSettings LoadSettings()
        {
            var settings = new GSExtractionSettings();
            string json = EditorPrefs.GetString(SettingsKey, "");
            if (!string.IsNullOrEmpty(json))
                JsonUtility.FromJsonOverwrite(json, settings);
            return settings;
        }

        static void RunActiveSceneAnalysis(bool apply)
        {
            var report = new GSIndoorLightInference.Diagnostics { status = "captureFailed" };
            try
            {
                var sources = FindActiveSceneSources();
                var settings = LoadSettings();
                var capture = GSCubemapCapture.Capture(sources, settings, out string error);
                if (capture == null)
                {
                    Debug.LogWarning(error);
                    return;
                }

                var inference = GSLightInference.Infer(capture, settings);
                if (inference.IndoorDiagnostics != null)
                    report = inference.IndoorDiagnostics;
                else
                {
                    var grid = capture.RadianceGrid;
                    report.status = inference.IsOutdoor ? "outdoor" : "radianceGridUnavailable";
                    report.domain = grid?.Domain ?? capture.SceneBounds;
                    report.h = grid?.VoxelSize ?? 0f;
                    report.luminanceThreshold = grid?.BrightnessThreshold() ?? 0f;
                    report.gridCapped = grid?.RadianceCapped ?? false;
                }

                if (apply)
                {
                    var applied = GSLightRig.Apply(sources, capture, inference, settings);
                    foreach (string warning in applied.Warnings)
                        Debug.LogWarning(warning);
                }
            }
            finally
            {
                string folder = Path.Combine(Application.dataPath, "..", "Library", "GaussianSplatting");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "LightExtractionDiagnostics.json"), JsonUtility.ToJson(report));
            }
        }

        public static void Open(GaussianSplatRenderer initialRenderer = null)
        {
            var window = GetWindow<GSLightExtractorWindow>("Light & Probe Auto-Extractor");
            window.minSize = new Vector2(340f, 320f);
            if (initialRenderer)
            {
                window.m_Sources.Clear();
                window.m_Sources.Add(initialRenderer);
                if (window.m_Target && window.m_Target.gameObject.scene != initialRenderer.gameObject.scene)
                    window.m_Target = null;
                window.InvalidateAnalysis();
            }
            else if (window.m_Sources.Count == 0)
                window.SelectActiveSceneSources();
            window.Show();
        }

        void OnEnable()
        {
            m_Settings = LoadSettings();
            SceneView.duringSceneGui += DrawPlayableBounds;
            SceneView.RepaintAll();
        }

        void OnDisable()
        {
            SceneView.duringSceneGui -= DrawPlayableBounds;
            SceneView.RepaintAll();
        }

        static bool IsReady(GaussianSplatRenderer source) =>
            source && source.isActiveAndEnabled && !source.isLoading && source.HasValidRenderSetup && source.gameObject.scene.isLoaded;

        static List<GaussianSplatRenderer> FindActiveSceneSources()
        {
            var scene = SceneManager.GetActiveScene();
            var sources = new List<GaussianSplatRenderer>();
            foreach (var source in FindObjectsByType<GaussianSplatRenderer>(FindObjectsSortMode.InstanceID))
                if (IsReady(source) && source.gameObject.scene == scene)
                    sources.Add(source);
            return sources;
        }

        void SelectActiveSceneSources()
        {
            m_Sources = FindActiveSceneSources();
            if (m_Target && m_Target.gameObject.scene != SceneManager.GetActiveScene())
                m_Target = null;
            InvalidateAnalysis();
        }

        void InvalidateAnalysis()
        {
            m_Capture = null;
            m_Inference = null;
            m_Applied = null;
            m_Error = null;
            SceneView.RepaintAll();
        }

        void OnGUI()
        {
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
            using (new EditorGUI.DisabledScope(EditorApplication.isPlayingOrWillChangePlaymode))
            {
                DrawSources();
                using (var changes = new EditorGUI.ChangeCheckScope())
                {
                    DrawCaptureSettings();
                    DrawOutputSettings();
                    if (changes.changed)
                        EditorPrefs.SetString(SettingsKey, JsonUtility.ToJson(m_Settings));
                }

                var first = m_Sources.Find(source => source);
                bool ready = first && m_Sources.TrueForAll(source =>
                    !source || (IsReady(source) && source.gameObject.scene == first.gameObject.scene)) &&
                    (!m_Target || m_Target.gameObject.scene == first.gameObject.scene);
                if (!ready)
                    EditorGUILayout.HelpBox("Select ready splat renderers and an optional shadow renderer from one loaded scene.", MessageType.Info);

                EditorGUILayout.Space();
                using (new EditorGUI.DisabledScope(!ready))
                {
                    if (GUILayout.Button("Analyze Scene")) Analyze();
                    if (GUILayout.Button("One-Click Analyze & Apply") && Analyze()) Apply();
                }

                if (m_Inference != null)
                {
                    DrawPreview();
                    bool stale = ready && m_Capture.SourceRevisionHash != CurrentSourceRevisionHash();
                    using (new EditorGUI.DisabledScope(!ready || stale))
                    {
                        if (GUILayout.Button("Apply to Scene")) Apply();
                        if (m_Settings.bakeLightProbeGroup && GUILayout.Button("Apply & Bake Light Probes Now")) Apply(true);
                    }
                    if (stale)
                        EditorGUILayout.HelpBox("A splat source was reloaded. Analyze the scene again before applying.", MessageType.Info);
                }
            }
            if (!string.IsNullOrEmpty(m_Error))
                EditorGUILayout.HelpBox(m_Error, MessageType.Error);
            if (m_Applied != null)
            {
                EditorGUILayout.HelpBox($"Applied {m_Applied.CreatedLights.Count} lights and {m_Applied.ProbeResult.ReflectionProbeObjects.Count} reflection probes.", MessageType.Info);
                foreach (var warning in m_Applied.Warnings)
                    EditorGUILayout.HelpBox(warning, MessageType.Warning);
            }
            EditorGUILayout.EndScrollView();
        }

        void DrawSources()
        {
            EditorGUILayout.LabelField("Scene Sources", EditorStyles.boldLabel);
            using (var changes = new EditorGUI.ChangeCheckScope())
            {
                int remove = -1;
                for (int i = 0; i < m_Sources.Count; i++)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        m_Sources[i] = (GaussianSplatRenderer)EditorGUILayout.ObjectField($"Splat Renderer {i + 1}",
                            m_Sources[i], typeof(GaussianSplatRenderer), true);
                        if (GUILayout.Button("Remove", GUILayout.ExpandWidth(false))) remove = i;
                    }
                }
                if (remove >= 0)
                {
                    m_Sources.RemoveAt(remove);
                    InvalidateAnalysis();
                }
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Add Source")) m_Sources.Add(null);
                    if (GUILayout.Button("Use Active Scene Sources")) SelectActiveSceneSources();
                }
                if (changes.changed) InvalidateAnalysis();
            }
            m_Target = (Shadow)EditorGUILayout.ObjectField(
                new GUIContent("Shadow Renderer", "Optional. Uses an active shadow renderer in the source scene or creates one."),
                m_Target, typeof(Shadow), true);
        }

        void DrawCaptureSettings()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Capture & Light Inference", EditorStyles.boldLabel);
            var s = m_Settings;
            using var changes = new EditorGUI.ChangeCheckScope();
            bool customBounds = EditorGUILayout.Toggle("Custom Playable Bounds", s.useCustomBounds);
            if (customBounds && !s.useCustomBounds)
                s.playableBounds = GSCubemapCapture.ComputeDefaultPlayableBounds(m_Sources);
            s.useCustomBounds = customBounds;
            if (customBounds)
                s.playableBounds = EditorGUILayout.BoundsField("Playable Bounds", s.playableBounds);
            if (GUILayout.Button("Auto-Fit Playable Bounds"))
            {
                s.playableBounds = GSCubemapCapture.ComputeDefaultPlayableBounds(m_Sources);
                s.useCustomBounds = true;
                GUI.changed = true;
            }
            s.samplePointCount = EditorGUILayout.IntSlider("Sample Points", s.samplePointCount, 2, 4);
            s.useCustomSamplePoints = EditorGUILayout.Toggle("Custom Sample Positions", s.useCustomSamplePoints);
            if (s.useCustomSamplePoints)
            {
                s.customSamplePoints ??= new List<Vector3>();
                if (s.customSamplePoints.Count < s.samplePointCount)
                {
                    var bounds = s.useCustomBounds ? s.playableBounds : GSCubemapCapture.ComputeDefaultPlayableBounds(m_Sources);
                    var defaults = GSCubemapCapture.GenerateSamplePoints(bounds, new GSExtractionSettings
                        { samplePointCount = s.samplePointCount, verticalSampleOffset = s.verticalSampleOffset });
                    for (int i = s.customSamplePoints.Count; i < defaults.Length; ++i)
                        s.customSamplePoints.Add(defaults[i]);
                }
                if (s.customSamplePoints.Count > s.samplePointCount)
                    s.customSamplePoints.RemoveRange(s.samplePointCount, s.customSamplePoints.Count - s.samplePointCount);
                for (int i = 0; i < s.customSamplePoints.Count; ++i)
                    s.customSamplePoints[i] = EditorGUILayout.Vector3Field($"Sample {i + 1} (World)", s.customSamplePoints[i]);
            }
            else
                s.verticalSampleOffset = EditorGUILayout.FloatField("Sample Height Offset", s.verticalSampleOffset);
            s.cubemapResolution = EditorGUILayout.IntSlider("Capture Face Resolution", s.cubemapResolution, 64, 512);
            s.allowDirectionalLight = EditorGUILayout.Toggle("Allow Directional Light", s.allowDirectionalLight);
            s.maxPointLights = EditorGUILayout.IntSlider("Max Point Lights", s.maxPointLights, 0, 16);
            s.maxSpotLights = EditorGUILayout.IntSlider("Max Spot Lights", s.maxSpotLights, 0, 16);
            s.shadowStrength = EditorGUILayout.Slider("Default Shadow Strength", s.shadowStrength, 0f, 1f);
            s.lightRole = (Shadow.ShadowLightRole)EditorGUILayout.EnumPopup("Default Shadow Role", s.lightRole);
            s.bakeMode = (Shadow.ShadowLightBakeMode)EditorGUILayout.EnumPopup("Default Shadow Bake Mode", s.bakeMode);
            if (changes.changed) InvalidateAnalysis();
        }

        void DrawOutputSettings()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Scene Output", EditorStyles.boldLabel);
            var s = m_Settings;
            s.intensityMultiplier = Mathf.Max(0f, EditorGUILayout.FloatField("Intensity Multiplier", s.intensityMultiplier));
            s.bakeReflectionProbes = EditorGUILayout.Toggle("Custom Reflection Probes", s.bakeReflectionProbes);
            using (new EditorGUI.DisabledScope(!s.bakeReflectionProbes))
                s.reflectionResolution = EditorGUILayout.IntPopup("Reflection Face Resolution", s.reflectionResolution,
                    ReflectionSizeNames, ReflectionSizes);
            s.applyAmbientLighting = EditorGUILayout.Toggle(
                new GUIContent("Replace Ambient / HDRI Sky", "Opt in to replacing the scene ambient lighting or adding an HDRP HDRI Sky volume."),
                s.applyAmbientLighting);
            s.bakeLightProbeGroup = EditorGUILayout.Toggle(
                new GUIContent("Create Light Probe Group", "Opt in to generating probe positions for a native Unity light probe bake."),
                s.bakeLightProbeGroup);
            using (new EditorGUI.DisabledScope(!s.bakeReflectionProbes && !s.applyAmbientLighting))
                s.outputAssetFolder = EditorGUILayout.TextField("Output Asset Folder", s.outputAssetFolder);
        }

        void DrawPreview()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Extracted Lights", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Scene Classification",
                $"{(m_Inference.IsOutdoor ? "Outdoor" : "Indoor")} ({m_Inference.OutdoorConfidence:P0} outdoor confidence)");
            foreach (var warning in m_Inference.Warnings)
                EditorGUILayout.HelpBox(warning, MessageType.Warning);

            EditorGUI.BeginChangeCheck();
            for (int i = 0; i < m_Inference.Lights.Count; ++i)
            {
                var light = m_Inference.Lights[i];
                using var box = new EditorGUILayout.VerticalScope(EditorStyles.helpBox);
                light.Accepted = EditorGUILayout.ToggleLeft($"{i + 1}. {light.Label} ({light.Confidence:P0} confidence)", light.Accepted);
                using var disabled = new EditorGUI.DisabledScope(!light.Accepted);
                light.Type = (LightType)EditorGUILayout.IntPopup("Type", (int)light.Type, LightTypeNames, LightTypes);
                if (light.Type != LightType.Directional)
                {
                    var position = EditorGUILayout.Vector3Field("World Position", light.Position);
                    if (float.IsFinite(position.sqrMagnitude)) light.Position = position;
                    float range = EditorGUILayout.FloatField("Range", light.Range);
                    if (float.IsFinite(range)) light.Range = Mathf.Max(0f, range);
                    if (!m_Capture.PlayableBounds.Contains(light.Position))
                        EditorGUILayout.HelpBox("Outside the captured playable bounds. Check the fixture in Scene view.", MessageType.Info);
                }
                light.Role = (Shadow.ShadowLightRole)EditorGUILayout.EnumPopup("Shadow Role", light.Role);
                light.BakeMode = (Shadow.ShadowLightBakeMode)EditorGUILayout.EnumPopup("Shadow Bake Mode", light.BakeMode);
                light.RelativeIntensity = Mathf.Max(0f, EditorGUILayout.FloatField("Relative Intensity", light.RelativeIntensity));
                light.ShadowStrength = EditorGUILayout.Slider("Shadow Strength", light.ShadowStrength, 0f, 1f);
                using var colorChange = new EditorGUI.ChangeCheckScope();
                var lightColor = EditorGUILayout.ColorField(new GUIContent("Color"), light.LinearColor.gamma, true, false, false);
                if (colorChange.changed)
                    light.LinearColor = lightColor.linear;
            }
            if (EditorGUI.EndChangeCheck()) SceneView.RepaintAll();
        }

        int CurrentSourceRevisionHash()
        {
            int hash = 17;
            var seen = new HashSet<GaussianSplatRenderer>();
            foreach (var source in m_Sources)
                if (IsReady(source) && seen.Add(source))
                    hash = unchecked((hash * 31 + source.GetInstanceID()) * 31 + source.EditorSourceRevision);
            return hash;
        }

        bool Analyze()
        {
            InvalidateAnalysis();
            try
            {
                EditorUtility.DisplayProgressBar(titleContent.text, "Capturing splat radiance…", 0.25f);
                m_Capture = GSCubemapCapture.Capture(m_Sources, m_Settings, out m_Error);
                if (m_Capture == null) return false;
                EditorUtility.DisplayProgressBar(titleContent.text, "Inferring lights…", 0.75f);
                m_Inference = GSLightInference.Infer(m_Capture, m_Settings);
                SceneView.RepaintAll();
                return true;
            }
            catch (Exception e)
            {
                m_Error = e.Message;
                return false;
            }
            finally { EditorUtility.ClearProgressBar(); }
        }

        void Apply(bool bakeNative = false)
        {
            m_Error = null;
            m_Applied = null;
            try
            {
                EditorUtility.DisplayProgressBar(titleContent.text, "Applying lights and importing probes…", 0.5f);
                m_Applied = GSLightRig.Apply(m_Sources, m_Capture, m_Inference, m_Settings, m_Target, bakeNative);
            }
            catch (Exception e) { m_Error = e.Message; }
            finally { EditorUtility.ClearProgressBar(); }
        }

        void DrawPlayableBounds(SceneView _)
        {
            if (Event.current.type != EventType.Repaint || !m_Sources.Exists(IsReady)) return;
            var bounds = m_Settings.useCustomBounds ? m_Settings.playableBounds : GSCubemapCapture.ComputeDefaultPlayableBounds(m_Sources);
            using (new Handles.DrawingScope(new Color(0.25f, 0.8f, 1f)))
            {
                Handles.DrawWireCube(bounds.center, bounds.size);
                if (m_Settings.useCustomSamplePoints && m_Settings.customSamplePoints != null)
                    for (int i = 0; i < m_Settings.customSamplePoints.Count; ++i)
                    {
                        var p = m_Settings.customSamplePoints[i];
                        if (!float.IsFinite(p.sqrMagnitude)) continue;
                        Handles.DrawWireDisc(p, Vector3.up, 0.1f);
                        Handles.Label(p, $"  Sample {i + 1}");
                    }
            }
            if (m_Inference == null) return;
            for (int i = 0; i < m_Inference.Lights.Count; ++i)
            {
                var light = m_Inference.Lights[i];
                if (!light.Accepted || light.Type == LightType.Directional) continue;
                using var color = new Handles.DrawingScope(Color.yellow);
                Handles.SphereHandleCap(0, light.Position, Quaternion.identity,
                    HandleUtility.GetHandleSize(light.Position) * 0.1f, EventType.Repaint);
                Handles.Label(light.Position, $"  {i + 1}. {light.Label}");
            }
        }
    }
}
