// SPDX-License-Identifier: MIT

using UnityEngine;

namespace GaussianSplatting.Runtime
{
    public enum TransparencyMode
    {
        SortedBlended,
        Stochastic,
    }

    public enum RenderMode
    {
        Splats,
        DebugPoints,
    }

    public enum StochasticTemporalFilter
    {
        None,
        SimpleAccumulation,
        Reprojected,
    }

#if UNITY_6000_5_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [ExecuteInEditMode] // so that Awake is called in edit mode
    [DefaultExecutionOrder(-100)]
    public class GaussianSplatRenderingOptions : MonoBehaviour
    {
        public static GaussianSplatRenderingOptions instance
        {
            get
            {
                if (ms_Instance == null)
                    ms_Instance = FindAnyObjectByType<GaussianSplatRenderingOptions>();
                if (ms_Instance == null)
                {
                    var go = new GameObject($"{nameof(GaussianSplatRenderingOptions)} (Defaults)")
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    ms_Instance = go.AddComponent<GaussianSplatRenderingOptions>();
                }
                ms_Instance.EnsureResources();
                return ms_Instance;
            }
        }
        static GaussianSplatRenderingOptions ms_Instance;

        [Header("Options")]
        [Tooltip("Gaussian splat transparency rendering algorithm")]
        public TransparencyMode m_Transparency = TransparencyMode.SortedBlended;
        [Tooltip("Stochastic temporal filtering")]
        public StochasticTemporalFilter m_TemporalFilter = StochasticTemporalFilter.Reprojected;

        [Header("Debugging Tweaks")]
        public RenderMode m_RenderMode = RenderMode.Splats;
        [Range(1.0f,15.0f)] public float m_PointDisplaySize = 3.0f;
        [Tooltip("Show only Spherical Harmonics contribution, using gray color")]
        public bool m_SHOnly;

        internal StochasticTemporalFilter temporalFilter => m_Transparency == TransparencyMode.Stochastic && m_RenderMode == RenderMode.Splats
            ? m_TemporalFilter : StochasticTemporalFilter.None;

        internal bool needSorting => m_Transparency == TransparencyMode.SortedBlended && m_RenderMode == RenderMode.Splats;

        internal bool resourcesFound { get; private set; }
        bool resourcesLoadAttempted;
        internal Shader shaderSplats { get; private set; }
        internal Shader shaderComposite { get; private set; }
        internal Shader shaderDebugPoints { get; private set; }
        internal ComputeShader csUtilities { get; private set; }

        internal ComputeShader csShadowUtilities { get; private set; }
        internal ComputeShader csQuantileShadow { get; private set; }
        internal Shader shaderShadowCasterSplat { get; private set; }
        internal Shader shaderShadowCasterMesh { get; private set; }
        internal Shader shaderDeferredShadow { get; private set; }
        internal bool shadowResourcesFound => csShadowUtilities != null && shaderShadowCasterSplat != null &&
            shaderShadowCasterMesh != null && shaderDeferredShadow != null && SystemInfo.supportsComputeShaders;

        void Awake()
        {
            if (ms_Instance != null && ms_Instance != this && ms_Instance.gameObject.hideFlags == HideFlags.HideAndDontSave)
                DestroyImmediate(ms_Instance.gameObject);
            ms_Instance = this;
            EnsureResources();
        }

        void EnsureResources()
        {
            if (resourcesLoadAttempted)
                return;
            resourcesLoadAttempted = true;

            shaderSplats = Resources.Load<Shader>("GaussianSplats");
            shaderComposite = Resources.Load<Shader>("GaussianComposite");
            shaderDebugPoints = Resources.Load<Shader>("GaussianDebugRenderPoints");
            csUtilities = Resources.Load<ComputeShader>("GaussianSplatUtilities");

            csShadowUtilities = Resources.Load<ComputeShader>("GaussianShadowUtilities");
            csQuantileShadow = Resources.Load<ComputeShader>("GaussianQuantileShadow");
            shaderShadowCasterSplat = Resources.Load<Shader>("ShadowCasterSplat");
            shaderShadowCasterMesh = Resources.Load<Shader>("ShadowCasterMesh");
            shaderDeferredShadow = Resources.Load<Shader>("GaussianDeferredShadow");

            resourcesFound = shaderSplats != null && shaderComposite != null && shaderDebugPoints != null &&
                             csUtilities != null && SystemInfo.supportsComputeShaders;

            if (shaderSplats == null || shaderComposite == null || shaderDebugPoints == null || csUtilities == null ||
                csShadowUtilities == null || csQuantileShadow == null || shaderShadowCasterSplat == null ||
                shaderShadowCasterMesh == null || shaderDeferredShadow == null)
            {
                var missing = new System.Text.StringBuilder();
                if (shaderSplats == null) missing.AppendLine("shaderSplats (Resources/GaussianSplats)");
                if (shaderComposite == null) missing.AppendLine("shaderComposite (Resources/GaussianComposite)");
                if (shaderDebugPoints == null) missing.AppendLine("shaderDebugPoints (Resources/GaussianDebugRenderPoints)");
                if (csUtilities == null) missing.AppendLine("csUtilities (Resources/GaussianSplatUtilities)");
                if (csShadowUtilities == null) missing.AppendLine("csShadowUtilities (Resources/GaussianShadowUtilities)");
                if (csQuantileShadow == null) missing.AppendLine("csQuantileShadow (Resources/GaussianQuantileShadow)");
                if (shaderShadowCasterSplat == null) missing.AppendLine("shaderShadowCasterSplat (Resources/ShadowCasterSplat)");
                if (shaderShadowCasterMesh == null) missing.AppendLine("shaderShadowCasterMesh (Resources/ShadowCasterMesh)");
                if (shaderDeferredShadow == null) missing.AppendLine("shaderDeferredShadow (Resources/GaussianDeferredShadow)");
                Debug.LogError("GaussianSplatRenderingOptions: missing required resources:\n" + missing.ToString().TrimEnd());
            }
        }

        void OnDestroy()
        {
            if (ms_Instance == this) ms_Instance = null;
        }
    }
}
