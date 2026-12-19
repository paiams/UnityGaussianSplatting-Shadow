// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Text;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GaussianSplatting.Editor
{
    // One-window onboarding: scans the active scene and wraps the existing splat/shadow setup tools.
    public class GaussianSplatSceneSetupWizard : EditorWindow
    {
        const string kAutoExtractorMenu = "Tools/Gaussian Splats/Light & Probe Auto-Extractor";
        const string kShadowRegressionMenu = "Tools/Gaussian Splats/Debug/Validate Shadow Regression";
        const double kLoadingRescanInterval = 1.0;

        enum Status { Pass, Warn, Fail }

        // Cached scan results; refreshed on events, never on every OnGUI.
        GaussianSplatRenderer[] m_Renderers = Array.Empty<GaussianSplatRenderer>();
        GaussianSplatShadowRenderer[] m_ShadowRenderers = Array.Empty<GaussianSplatShadowRenderer>();
        readonly List<Light> m_ShadowLights = new();
        Camera m_MainCamera;
        Collider m_Ground;
        string m_PipelineName = "Built-in";
        bool m_ResourcesFound;
        double m_LastScanTime;

        string m_SourcePath = "";
        string m_ResolvedPath;
        string m_PathError;
        string m_Report;
        MessageType m_ReportType = MessageType.Info;
        Vector2 m_Scroll;

        [MenuItem("Tools/Gaussian Splats/Scene Setup Wizard")]
        public static void ShowWindow()
        {
            var window = GetWindow<GaussianSplatSceneSetupWizard>();
            window.titleContent = new GUIContent("Gaussian Splat Setup");
            window.minSize = new Vector2(360, 420);
            window.Show();
        }

        void OnEnable()
        {
            titleContent = new GUIContent("Gaussian Splat Setup");
            Scan();
            var target = TargetRenderer;
            if (target && string.IsNullOrEmpty(m_SourcePath))
                m_SourcePath = target.m_SourcePath ?? "";
            ValidatePath();
            EditorSceneManager.activeSceneChangedInEditMode += OnActiveSceneChanged;
            Undo.undoRedoPerformed += Scan;
        }

        void OnDisable()
        {
            EditorSceneManager.activeSceneChangedInEditMode -= OnActiveSceneChanged;
            Undo.undoRedoPerformed -= Scan;
        }

        void OnActiveSceneChanged(UnityEngine.SceneManagement.Scene a, UnityEngine.SceneManagement.Scene b) => Scan();
        void OnHierarchyChange() => Scan();
        void OnFocus() => Scan();
        void OnSelectionChange() => Repaint();

        // Poll only while a renderer is still loading so load status/errors update.
        void OnInspectorUpdate()
        {
            if (EditorApplication.timeSinceStartup - m_LastScanTime < kLoadingRescanInterval) return;
            foreach (var r in m_Renderers)
            {
                if (r && r.isLoading)
                {
                    Scan();
                    return;
                }
            }
        }

        internal Camera MainCamera => m_MainCamera;
        internal int ShadowLightCount => m_ShadowLights.Count;

        internal void Scan()
        {
            m_LastScanTime = EditorApplication.timeSinceStartup;
            m_Renderers = Object.FindObjectsByType<GaussianSplatRenderer>(FindObjectsSortMode.InstanceID);
            m_ShadowRenderers = Object.FindObjectsByType<GaussianSplatShadowRenderer>(FindObjectsSortMode.InstanceID);
            m_ShadowLights.Clear();
            foreach (var light in Object.FindObjectsByType<Light>(FindObjectsSortMode.InstanceID))
                if (IsShadowCastingLight(light))
                    m_ShadowLights.Add(light);
            m_MainCamera = Camera.main;
            m_Ground = null;
            foreach (var col in Object.FindObjectsByType<Collider>(FindObjectsSortMode.InstanceID))
            {
                if (col.enabled && col.gameObject.activeInHierarchy)
                {
                    m_Ground = col;
                    break;
                }
            }
            m_PipelineName = PipelineName(GraphicsSettings.currentRenderPipeline);
            m_ResourcesFound = GaussianSplatRenderingOptions.instance != null && GaussianSplatRenderingOptions.instance.resourcesFound;
            Repaint();
        }

        static bool IsShadowCastingLight(Light light) =>
            light && light.isActiveAndEnabled && light.shadows != LightShadows.None && light.intensity > 0f &&
            light.type is LightType.Point or LightType.Spot or LightType.Directional;

        // Type-name check keeps this assembly free of URP/HDRP references.
        static string PipelineName(RenderPipelineAsset asset)
        {
            if (!asset) return "Built-in";
            string typeName = asset.GetType().Name;
            if (typeName.Contains("Universal")) return "URP";
            if (typeName.Contains("HDRenderPipeline")) return "HDRP";
            return typeName;
        }

        // Prefer a selected renderer, otherwise the first one found.
        GaussianSplatRenderer TargetRenderer
        {
            get
            {
                var go = Selection.activeGameObject;
                if (go && go.TryGetComponent<GaussianSplatRenderer>(out var selected) && selected.isActiveAndEnabled)
                    return selected;
                foreach (var r in m_Renderers)
                    if (r) return r;
                return null;
            }
        }

        GaussianSplatRenderer SelectedRenderer
        {
            get
            {
                var go = Selection.activeGameObject;
                return go && go.TryGetComponent<GaussianSplatRenderer>(out var r) ? r : null;
            }
        }

        GaussianSplatShadowRenderer FirstShadowRenderer
        {
            get
            {
                foreach (var s in m_ShadowRenderers)
                    if (s) return s;
                return null;
            }
        }

        internal void SetSourcePath(string path)
        {
            m_SourcePath = path;
            ValidatePath();
        }

        void ValidatePath()
        {
            m_ResolvedPath = null;
            m_PathError = null;
            if (string.IsNullOrWhiteSpace(m_SourcePath)) return;
            try
            {
                m_ResolvedPath = GaussianSplatReader.ResolvePath(Application.streamingAssetsPath, m_SourcePath.Trim());
            }
            catch (ArgumentException ex)
            {
                m_PathError = ex.Message;
            }
        }

        void OnGUI()
        {
            m_Scroll = EditorGUILayout.BeginScrollView(m_Scroll);
            DrawSceneStatus();
            EditorGUILayout.Space();
            DrawSource();
            EditorGUILayout.Space();
            DrawActions();
            if (!string.IsNullOrEmpty(m_Report))
                EditorGUILayout.HelpBox(m_Report, m_ReportType);
            EditorGUILayout.Space();
            DrawGuidance();
            EditorGUILayout.EndScrollView();
        }

        void DrawSceneStatus()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUILayout.LabelField("Scene Status", EditorStyles.boldLabel);
                if (GUILayout.Button("Refresh", EditorStyles.miniButton, GUILayout.Width(70)))
                    Scan();
            }
            EditorGUILayout.LabelField("Render Pipeline", m_PipelineName);

            StatusLine(m_ResourcesFound ? Status.Pass : Status.Fail, m_ResourcesFound
                ? "Shader resources found."
                : "Shader resources are missing or compute shaders are unsupported.");

            var target = TargetRenderer;
            if (target == null)
                StatusLine(Status.Fail, "No active Gaussian Splat Renderer in the scene.");
            else
            {
                StatusLine(Status.Pass, $"{m_Renderers.Length} splat renderer(s). Target: '{target.name}'.");
                using (new EditorGUI.IndentLevelScope())
                {
                    EditorGUILayout.LabelField("Source", string.IsNullOrEmpty(target.m_SourcePath) ? "(none)" : target.m_SourcePath);
                    if (string.IsNullOrWhiteSpace(target.m_SourcePath))
                        StatusLine(Status.Fail, "Target renderer has no source path.");
                    else if (target.isLoading)
                        StatusLine(Status.Warn, "Loading...");
                    else if (!string.IsNullOrEmpty(target.loadError))
                        StatusLine(Status.Fail, "Load error: " + target.loadError);
                    else if (target.HasValidRenderSetup)
                        StatusLine(Status.Pass, $"Loaded {target.splatCount:N0} splats; GPU resources ready.");
                    else
                        StatusLine(Status.Warn, "Not loaded yet. Press Reload on the renderer if needed.");
                }
            }

            var shadow = FirstShadowRenderer;
            if (shadow == null)
                StatusLine(Status.Warn, "No Gaussian Splat Shadow Renderer (splat shadows disabled).");
            else
                StatusLine(Status.Pass, $"{m_ShadowRenderers.Length} shadow renderer(s); light discovery: {shadow.lightDiscoveryMode}, backend: {shadow.shadowBackendMode}.");

            StatusLine(m_ShadowLights.Count > 0 ? Status.Pass : Status.Warn, m_ShadowLights.Count > 0
                ? $"{m_ShadowLights.Count} active shadow-casting light(s)."
                : "No active point/spot/directional light with shadows and intensity > 0.");
            StatusLine(m_MainCamera ? Status.Pass : Status.Fail, m_MainCamera
                ? $"Main camera: '{m_MainCamera.name}'."
                : "No camera tagged MainCamera.");
            StatusLine(m_Ground ? Status.Pass : Status.Warn, m_Ground
                ? $"Collider found: '{m_Ground.name}'."
                : "No active collider (ground) in the scene.");
        }

        static void StatusLine(Status status, string text)
        {
            var type = status == Status.Pass ? MessageType.Info : status == Status.Warn ? MessageType.Warning : MessageType.Error;
            string prefix = status == Status.Pass ? "PASS  " : status == Status.Warn ? "WARN  " : "FAIL  ";
            EditorGUILayout.HelpBox(prefix + text, type);
        }

        void DrawSource()
        {
            EditorGUILayout.LabelField("Splat Source", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            string path = EditorGUILayout.TextField(new GUIContent("Source Path",
                "Path relative to StreamingAssets or current directory, an absolute path, or a URL (.ply/.spz/.gltf/.glb/.sog)"), m_SourcePath);
            if (EditorGUI.EndChangeCheck())
                SetSourcePath(path);
            if (string.IsNullOrWhiteSpace(m_SourcePath))
                EditorGUILayout.HelpBox("Enter a source path to create or assign a splat renderer.", MessageType.None);
            else if (m_PathError != null)
                EditorGUILayout.HelpBox("Invalid source: " + m_PathError, MessageType.Error);
            else
                EditorGUILayout.HelpBox("Resolves to: " + m_ResolvedPath, MessageType.None);
        }

        internal bool HasValidSource => !string.IsNullOrWhiteSpace(m_SourcePath) && m_PathError == null;
        bool CanAssignToSelected => HasValidSource && SelectedRenderer != null;
        internal bool CanApplyBasicSetup => HasValidSource || !string.IsNullOrWhiteSpace(TargetRenderer?.m_SourcePath);

        // Share eligibility, Undo grouping and reporting between window buttons and batch callers.
        internal bool TryCreateRenderer() => HasValidSource && RunAction("Create Splat Renderer", sb => CreateSplatRenderer(sb));
        internal bool TryAssignToSelected() => CanAssignToSelected && RunAction("Assign Splat Source", sb => AssignSource(SelectedRenderer, sb));
        internal bool TryEnsureShadowRenderer() => RunAction("Ensure Shadow Renderer", EnsureShadowRenderer);
        internal bool TryConfigureSceneLights() => RunAction("Configure Scene Lights", ConfigureLights);
        internal bool TryApplyBasicSetup() => CanApplyBasicSetup && RunAction("Gaussian Splat Basic Setup", ApplyBasicSetup);

        void DrawActions()
        {
            EditorGUILayout.LabelField("Actions", EditorStyles.boldLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!HasValidSource))
                {
                    if (GUILayout.Button(new GUIContent("Create Splat Renderer", "Creates a new GameObject with a Gaussian Splat Renderer using the source path.")))
                        TryCreateRenderer();
                }
                using (new EditorGUI.DisabledScope(!CanAssignToSelected))
                {
                    if (GUILayout.Button(new GUIContent("Assign to Selected Renderer", "Sets the source path on the splat renderer selected in the Hierarchy.")))
                        TryAssignToSelected();
                }
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Ensure Shadow Renderer"))
                    TryEnsureShadowRenderer();
                if (GUILayout.Button("Configure Scene Lights"))
                    TryConfigureSceneLights();
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Open Light & Probe Auto-Extractor"))
                    OpenMenu(kAutoExtractorMenu);
                using (new EditorGUI.DisabledScope(TargetRenderer == null))
                {
                    if (GUILayout.Button("Select Splat Renderer", GUILayout.Width(150)))
                    {
                        var r = TargetRenderer;
                        Selection.activeGameObject = r.gameObject;
                        EditorGUIUtility.PingObject(r.gameObject);
                    }
                }
            }

            EditorGUILayout.Space(2);
            using (new EditorGUI.DisabledScope(!CanApplyBasicSetup))
            {
                if (GUILayout.Button(new GUIContent("Apply Basic Setup",
                        "Creates the splat renderer if none exists (or fills an empty source), ensures a shadow renderer and configures scene lights."),
                        GUILayout.Height(26)))
                    TryApplyBasicSetup();
            }
        }

        // Runs one action as a single Undo group and reports its summary or error in the window.
        bool RunAction(string undoName, Action<StringBuilder> action)
        {
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(undoName);
            int group = Undo.GetCurrentGroup();
            var sb = new StringBuilder();
            m_ReportType = MessageType.Info; // actions may downgrade to Warning
            try
            {
                action(sb);
            }
            catch (Exception ex)
            {
                sb.AppendLine("Error: " + ex.Message);
                m_ReportType = MessageType.Error;
                Debug.LogException(ex);
            }
            Undo.CollapseUndoOperations(group);
            m_Report = sb.ToString().TrimEnd();
            Scan();
            return m_ReportType != MessageType.Error;
        }

        void OpenMenu(string path)
        {
            if (!EditorApplication.ExecuteMenuItem(path))
            {
                m_Report = $"Menu item not found: {path}";
                m_ReportType = MessageType.Warning;
            }
        }

        void ApplyBasicSetup(StringBuilder sb)
        {
            var target = TargetRenderer;
            if (target == null)
            {
                if (!HasValidSource) throw new InvalidOperationException("Enter a valid source path first.");
                CreateSplatRenderer(sb);
            }
            else if (string.IsNullOrWhiteSpace(target.m_SourcePath))
            {
                if (!HasValidSource) throw new InvalidOperationException($"'{target.name}' has no source path; enter a valid one.");
                AssignSource(target, sb);
            }
            else
                sb.AppendLine($"Kept existing splat renderer '{target.name}' ({target.m_SourcePath}).");

            EnsureShadowRenderer(sb);
            Scan();
            ConfigureLights(sb);

            if (!m_MainCamera) sb.AppendLine("Next: tag a camera as MainCamera (not changed automatically).");
            if (!m_Ground) sb.AppendLine("Next: add a ground collider if characters/controllers need one (not changed automatically).");
        }

        GaussianSplatRenderer CreateSplatRenderer(StringBuilder sb)
        {
            ValidatePath();
            if (m_PathError != null) throw new ArgumentException(m_PathError);
            var go = new GameObject("GaussianSplatRenderer");
            Undo.RegisterCreatedObjectUndo(go, "Create Gaussian Splat Renderer");
            var r = Undo.AddComponent<GaussianSplatRenderer>(go);
            r.m_SourcePath = m_SourcePath.Trim();
            r.Reload();
            MarkDirty(go);
            Selection.activeGameObject = go;
            sb.AppendLine($"Created '{go.name}' with source '{r.m_SourcePath}'.");
            return r;
        }

        void AssignSource(GaussianSplatRenderer r, StringBuilder sb)
        {
            if (r == null) throw new InvalidOperationException("Select a Gaussian Splat Renderer in the Hierarchy.");
            ValidatePath();
            if (m_PathError != null) throw new ArgumentException(m_PathError);
            Undo.RecordObject(r, "Assign Splat Source");
            r.m_SourcePath = m_SourcePath.Trim();
            PrefabUtility.RecordPrefabInstancePropertyModifications(r);
            r.Reload();
            MarkDirty(r.gameObject);
            sb.AppendLine($"Set source of '{r.name}' to '{r.m_SourcePath}'.");
        }

        void EnsureShadowRenderer(StringBuilder sb)
        {
            var existing = FirstShadowRenderer;
            if (existing)
            {
                sb.AppendLine($"Shadow renderer already present ('{existing.name}').");
                return;
            }
            var go = new GameObject("GaussianSplatShadowRenderer");
            Undo.RegisterCreatedObjectUndo(go, "Create Gaussian Splat Shadow Renderer");
            Undo.AddComponent<GaussianSplatShadowRenderer>(go);
            MarkDirty(go);
            sb.AppendLine("Created 'GaussianSplatShadowRenderer'.");
            Scan();
        }

        // Uses the shadow renderer's public discovery fields; does not modify the lights themselves.
        void ConfigureLights(StringBuilder sb)
        {
            if (m_ShadowRenderers.Length == 0)
            {
                sb.AppendLine("No shadow renderer: use Ensure Shadow Renderer first.");
                m_ReportType = MessageType.Warning;
                return;
            }
            Light firstPoint = null;
            foreach (var l in m_ShadowLights)
            {
                if (l.type == LightType.Point)
                {
                    firstPoint = l;
                    break;
                }
            }
            foreach (var shadow in m_ShadowRenderers)
            {
                if (!shadow) continue;
                Undo.RecordObject(shadow, "Configure Scene Lights");
                bool changed = false;
                if (shadow.shadowBackendMode == GaussianSplatShadowRenderer.ShadowBackendMode.QuantileTransmittance)
                {
                    if (shadow.lightDiscoveryMode != GaussianSplatShadowRenderer.LightDiscoveryMode.AutoSceneLights)
                    {
                        shadow.lightDiscoveryMode = GaussianSplatShadowRenderer.LightDiscoveryMode.AutoSceneLights;
                        sb.AppendLine($"'{shadow.name}': light discovery set to AutoSceneLights.");
                        changed = true;
                    }
                    else
                        sb.AppendLine($"'{shadow.name}': already uses AutoSceneLights.");
                }
                else
                    sb.AppendLine($"'{shadow.name}': {shadow.shadowBackendMode} backend uses a single point light (auto discovery needs QuantileTransmittance).");

                // Legacy single-light path: fill an empty pointLight slot.
                if (!shadow.pointLight && !shadow.pointLightTransform && firstPoint)
                {
                    shadow.pointLight = firstPoint;
                    sb.AppendLine($"'{shadow.name}': point light set to '{firstPoint.name}'.");
                    changed = true;
                }
                if (changed)
                {
                    PrefabUtility.RecordPrefabInstancePropertyModifications(shadow);
                    MarkDirty(shadow.gameObject);
                }
            }
            if (m_ShadowLights.Count == 0)
            {
                sb.AppendLine("No shadow-casting lights found: enable shadows on a point/spot/directional light.");
                m_ReportType = MessageType.Warning;
            }
        }

        static void MarkDirty(GameObject go)
        {
            if (!Application.isPlaying && go.scene.IsValid())
                EditorSceneManager.MarkSceneDirty(go.scene);
        }

        static void DrawGuidance()
        {
            EditorGUILayout.LabelField("Next Steps", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "• Tag your view camera as MainCamera.\n" +
                "• Add a ground collider for characters or physics; the wizard never creates cameras or colliders.\n" +
                "• Enable shadows on a point/spot/directional light, then use Configure Scene Lights.\n" +
                "• Open the Light & Probe Auto-Extractor to derive lights and probes from the splat scene.\n" +
                "• Run Tools > Gaussian Splats > Debug > Validate Shadow Regression to check shadow output.",
                MessageType.None);
            if (GUILayout.Button("Run Shadow Regression"))
            {
                if (!EditorApplication.ExecuteMenuItem(kShadowRegressionMenu))
                    Debug.LogWarning($"Menu item not found: {kShadowRegressionMenu}");
            }
        }
    }
}
