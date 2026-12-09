// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using GaussianSplatting.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using ShadowRenderer = GaussianSplatting.Runtime.GaussianSplatShadowRenderer;

namespace GaussianSplatting.HybridDemo
{
    public enum DemoComparisonMode { Unshadowed = 0, ProxyOnly = 1, MultiLightQtsm = 2 }
    public enum DemoPosePreset { UnderCanopy = 0, SunlitClearing = 1 }

    public sealed class HybridDemoRig : MonoBehaviour
    {
        public const string DefaultBackdropUrl = "https://raw.githubusercontent.com/nianticlabs/spz/main/samples/racoonfamily.spz";
        public const string DefaultBackdropSha256Hint = "d21ab3d660c64d134219702b6a11deeaefc43878"; // Git blob SHA-1
        public const string AlternateBackdropUrl = "https://raw.githubusercontent.com/nianticlabs/spz/main/samples/hornedlizard.spz";

        public GaussianSplatRenderer backdropRenderer;
        public GaussianSplatShadowRenderer shadowRenderer;
        public HybridDemoWalker walker;
        public Camera demoCamera;
        public Transform canopyAnchor;
        public Transform clearingAnchor;
        public Light directionalSunLight;
        public Light shoulderSpotLight;
        public GameObject collisionFloor;
        public GameObject proxyCanopyBlocker;
        public GameObject proxyFloorReceiver;
        public ReflectionProbe reflectionProbe;
        public DemoComparisonMode currentMode = DemoComparisonMode.MultiLightQtsm;
        public bool showOnScreenHud = true;

        DemoPosePreset m_CurrentPose;

        void Start()
        {
            ApplyComparisonMode(currentMode);
            ConfigureWalker();
        }

        public void ApplyComparisonMode(DemoComparisonMode mode)
        {
            currentMode = mode;
            bool proxy = mode == DemoComparisonMode.ProxyOnly;
            bool qtsm = mode == DemoComparisonMode.MultiLightQtsm;

            if (collisionFloor)
                collisionFloor.SetActive(true);

            if (proxyCanopyBlocker)
            {
                if (proxy && proxyCanopyBlocker.TryGetComponent<Renderer>(out var blocker))
                    blocker.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                proxyCanopyBlocker.SetActive(proxy);
            }

            if (proxyFloorReceiver)
                proxyFloorReceiver.SetActive(proxy);

            if (directionalSunLight)
                directionalSunLight.shadows = mode == DemoComparisonMode.Unshadowed ? LightShadows.None : LightShadows.Soft;

            if (shoulderSpotLight)
            {
                shoulderSpotLight.shadows = mode == DemoComparisonMode.Unshadowed ? LightShadows.None : LightShadows.Soft;
                shoulderSpotLight.enabled = mode != DemoComparisonMode.Unshadowed;
            }

            if (!shadowRenderer)
                return;

            if (qtsm)
            {
                shadowRenderer.shadowBackendMode = ShadowRenderer.ShadowBackendMode.QuantileTransmittance;
                shadowRenderer.lightDiscoveryMode = ShadowRenderer.LightDiscoveryMode.Manual;
                shadowRenderer.enableMeshShadowCasting = true;
                shadowRenderer.enableMeshShadowReceiving = true;
                shadowRenderer.shadowLights ??= new List<ShadowRenderer.ShadowLightEntry>(2);
                shadowRenderer.shadowLights.Clear();
                shadowRenderer.shadowLights.Add(new ShadowRenderer.ShadowLightEntry(directionalSunLight)
                {
                    role = ShadowRenderer.ShadowLightRole.ShadowCatcher
                });
                shadowRenderer.shadowLights.Add(new ShadowRenderer.ShadowLightEntry(shoulderSpotLight));
            }

            shadowRenderer.enabled = qtsm;
            if (qtsm)
                shadowRenderer.MarkShadowsDirty();
        }

        public void ApplyPosePreset(DemoPosePreset pose, float walkPhaseRadians = 0.65f)
        {
            Transform anchor = pose == DemoPosePreset.UnderCanopy ? canopyAnchor : clearingAnchor;
            if (!walker || !anchor)
                return;

            m_CurrentPose = pose;
            ConfigureWalker();
            walker.SetDeterministicPose(anchor.position, anchor.rotation, walkPhaseRadians);
        }

        void ConfigureWalker()
        {
            if (!walker)
                return;

            walker.canopyAnchor = canopyAnchor;
            walker.clearingAnchor = clearingAnchor;
            walker.demoCamera = demoCamera;
            if (collisionFloor && collisionFloor.TryGetComponent<BoxCollider>(out var floor))
            {
                // The collision floor is a horizontal box. Its top defines the walker origin height.
                walker.floorY = floor.transform.TransformPoint(floor.center + Vector3.up * (floor.size.y * 0.5f)).y;
            }
        }

#if ENABLE_LEGACY_INPUT_MANAGER
        void Update()
        {
            if (Input.GetKeyDown(KeyCode.Alpha1))
                ApplyComparisonMode(DemoComparisonMode.Unshadowed);
            if (Input.GetKeyDown(KeyCode.Alpha2))
                ApplyComparisonMode(DemoComparisonMode.ProxyOnly);
            if (Input.GetKeyDown(KeyCode.Alpha3))
                ApplyComparisonMode(DemoComparisonMode.MultiLightQtsm);
            if (Input.GetKeyDown(KeyCode.R))
                ApplyPosePreset(m_CurrentPose == DemoPosePreset.UnderCanopy ? DemoPosePreset.SunlitClearing : DemoPosePreset.UnderCanopy);
            if (walker && Input.GetKeyDown(KeyCode.Space))
            {
                walker.autoReplay = !walker.autoReplay;
                walker.ResumeWalking();
            }
        }
#endif

        void OnGUI()
        {
            if (!showOnScreenHud || !Application.isPlaying)
                return;

            string mode = currentMode switch
            {
                DemoComparisonMode.Unshadowed => "Unshadowed",
                DemoComparisonMode.ProxyOnly => "Proxy-Only",
                _ => "Multi-Light QTSM"
            };
            GUILayout.BeginArea(new Rect(12f, 12f, 450f, 96f), GUI.skin.box);
            GUILayout.Label(mode);
#if ENABLE_LEGACY_INPUT_MANAGER
            GUILayout.Label("1: Unshadowed | 2: Proxy-Only | 3: Multi-Light QTSM");
            GUILayout.Label(walker && walker.autoReplay ? "R: Pose | Space: Manual walk" : "R: Pose | Space: Replay | WASD / Arrows: Walk");
#else
            if (GUILayout.Button("Unshadowed")) ApplyComparisonMode(DemoComparisonMode.Unshadowed);
            if (GUILayout.Button("Proxy-Only")) ApplyComparisonMode(DemoComparisonMode.ProxyOnly);
            if (GUILayout.Button("Multi-Light QTSM")) ApplyComparisonMode(DemoComparisonMode.MultiLightQtsm);
#endif
            GUILayout.EndArea();
        }

        public Material CreateCharacterMaterial()
        {
            string shaderName = GraphicsSettings.currentRenderPipeline?.GetType().Name switch
            {
                "UniversalRenderPipelineAsset" => "Universal Render Pipeline/Lit",
                "HDRenderPipelineAsset" => "HDRP/Lit",
                _ => "Standard"
            };
            Shader shader = Shader.Find(shaderName);
            if (!shader)
                throw new InvalidOperationException($"The demo character shader '{shaderName}' is unavailable.");

            var material = new Material(shader) { name = "Hybrid Demo Character", color = new Color(0.3f, 0.57f, 0.57f) };
            material.SetFloat("_Metallic", 0f);
            material.SetFloat(shaderName == "Standard" ? "_Glossiness" : "_Smoothness", 0.25f);
            return material;
        }
    }
}
