// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Reflection;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GaussianSplatting.Editor
{
    // Characterization gate for the shadow renderer refactor: pins current temporal-hash inputs and mesh-caster
    // tracking behavior. System.HashCode is seeded per process, so checks compare hashes within one run only.
    public static class GaussianSplatShadowCharacterizationTests
    {
        const string kTag = "[ShadowChar]";
        const BindingFlags kFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        static readonly List<Object> s_Created = new();

        [MenuItem("Tools/Gaussian Splats/Debug/Run Shadow Characterization Tests")]
        static void RunInteractive() => Run(false);

        public static void RunBatch() => Run(true);

        static void Run(bool batch)
        {
            bool passed = true;
            void Test(string name, Action check)
            {
                try
                {
                    check();
                    Debug.Log($"{kTag} {name}: PASS");
                }
                catch (Exception e)
                {
                    passed = false;
                    if (e is TargetInvocationException { InnerException: not null } tie) e = tie.InnerException;
                    Debug.LogError($"{kTag} {name}: FAIL - {e}");
                }
                finally
                {
                    Cleanup();
                }
            }

            Test("temporal hash: identical state", TestTemporalHashIdentical);
            Test("temporal hash: legacy single-light inputs", TestTemporalHashLegacy);
            Test("temporal hash: legacy Unity point-light inputs", TestTemporalHashPointLight);
            Test("temporal hash: multi-light inputs", TestTemporalHashMultiLight);
            Test("mesh casters: filter snapshot", TestMeshCasterFilter);
            Test("mesh casters: state hash", TestMeshCasterStateHash);
            Test("mesh casters: skinned tracking", TestMeshCasterSkinned);
            Test("mesh casters: cutout and material sensitivity", TestMeshCasterCutoutAndMaterial);
            Test("mesh casters: draw target and lifecycle", TestMeshCasterDrawTargetAndLifecycle);
            Test("qtsm: config and format fallback", TestQtsmConfigAndFormatFallback);
            Test("qtsm: lifecycle, retirement, and overflow generation", TestQtsmLifecycleAndIdempotence);
            if (passed) Debug.Log($"{kTag} PASS");
            else Debug.LogError($"{kTag} FAIL");
            if (batch) EditorApplication.Exit(passed ? 0 : 1);
        }

        // ---------------------------------------------------------------- helpers

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        static T Track<T>(T obj) where T : Object
        {
            s_Created.Add(obj);
            return obj;
        }

        static GameObject NewObject(string name, Vector3 position = default)
        {
            var go = Track(new GameObject(name) { hideFlags = HideFlags.HideAndDontSave });
            go.transform.position = position;
            return go;
        }

        static void Cleanup()
        {
            for (int i = s_Created.Count - 1; i >= 0; --i)
                if (s_Created[i]) Object.DestroyImmediate(s_Created[i]);
            s_Created.Clear();
        }

        static FieldInfo Field(Type type, string name) =>
            type.GetField(name, kFlags) ?? throw new MissingFieldException(type.FullName, name);

        static object Get(object target, string name) => Field(target.GetType(), name).GetValue(target);
        static void Set(object target, string name, object value) => Field(target.GetType(), name).SetValue(target, value);

        static GaussianSplatShadowRenderer NewShadowRenderer(string name, Transform lightTransform)
        {
            var renderer = NewObject(name).AddComponent<GaussianSplatShadowRenderer>();
            renderer.shadowBackendMode = GaussianSplatShadowRenderer.ShadowBackendMode.StochasticDepth;
            renderer.pointLight = null;
            renderer.pointLightTransform = lightTransform;
            renderer.shadowLights.Clear();
            renderer.lightDiscoveryMode = GaussianSplatShadowRenderer.LightDiscoveryMode.Manual;
            return renderer;
        }

        static Light NewPointLight(string name, Vector3 position)
        {
            var light = NewObject(name, position).AddComponent<Light>();
            light.type = LightType.Point;
            light.range = 12f;
            light.intensity = 1.5f;
            light.color = new Color(1f, 0.9f, 0.8f);
            light.useColorTemperature = false;
            light.colorTemperature = 6500f;
            light.innerSpotAngle = 20f;
            return light;
        }

        // Asserts that a mutation changes the hash and that restoring the state restores the exact hash.
        sealed class HashProbe
        {
            readonly GaussianSplatShadowRenderer m_Renderer;
            readonly string m_Scope;
            public int Checked;

            public HashProbe(GaussianSplatShadowRenderer renderer, string scope)
            {
                m_Renderer = renderer;
                m_Scope = scope;
            }

            public int Hash() => m_Renderer.GetTemporalShadowHash();

            void Check(string label, Action mutate, Action restore, bool expectChange)
            {
                int before = Hash();
                Require(before == Hash(), $"{m_Scope}/{label}: hash is not stable for unchanged state");
                mutate();
                int after = Hash();
                restore();
                int restored = Hash();
                if (expectChange) Require(after != before, $"{m_Scope}/{label}: hash did not change");
                else Require(after == before, $"{m_Scope}/{label}: hash changed but input is not hashed today");
                Require(restored == before, $"{m_Scope}/{label}: hash did not return after restoring state");
                Checked++;
            }

            public void Sensitive(string label, Action mutate, Action restore) => Check(label, mutate, restore, true);
            public void Insensitive(string label, Action mutate, Action restore) => Check(label, mutate, restore, false);

            void FieldCheck(string name, object value, bool expectChange)
            {
                var field = Field(typeof(GaussianSplatShadowRenderer), name);
                object old = field.GetValue(m_Renderer);
                Require(!Equals(old, value), $"{m_Scope}/{name}: test value equals current value");
                Check(name, () => field.SetValue(m_Renderer, value), () => field.SetValue(m_Renderer, old), expectChange);
            }

            public void SensitiveField(string name, object value) => FieldCheck(name, value, true);
            public void InsensitiveField(string name, object value) => FieldCheck(name, value, false);

            public void SensitiveToggle(string name)
            {
                var field = Field(typeof(GaussianSplatShadowRenderer), name);
                FieldCheck(name, !(bool)field.GetValue(m_Renderer), true);
            }
        }

        // Shadow settings hashed after the light-specific block in both single- and multi-light paths.
        static void CheckSharedTail(HashProbe probe)
        {
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.lightBrightness), 1.5f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowBrightness), 0.6f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowTintColor), Color.red);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.bakedShadowPreserve), 0.75f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowBias), 0.05f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.pcfFilterRadius), 3f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowSoftnessQuality), GaussianSplatShadowRenderer.ShadowSoftnessQuality.High);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowDistanceBiasScale), 1.25f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowNormalBias), 2.5f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowVarianceBias), 3.5f);
            probe.SensitiveToggle(nameof(GaussianSplatShadowRenderer.enablePCSS));
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.lightRadius), 0.5f);
            probe.SensitiveToggle(nameof(GaussianSplatShadowRenderer.enableDistanceAttenuation));
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.attenuationSoftening), 2.5f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowFarFadeStart), 0.6f);
            probe.SensitiveToggle(nameof(GaussianSplatShadowRenderer.enableDenoiser));
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.denoiserDepthSigma), 0.1f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.denoiserNormalPower), 20f);
            probe.SensitiveToggle(nameof(GaussianSplatShadowRenderer.halfResShadow));
            probe.SensitiveToggle(nameof(GaussianSplatShadowRenderer.syncUnityLightSettings));
            probe.SensitiveToggle(nameof(GaussianSplatShadowRenderer.useLinearLighting));
            probe.SensitiveField("m_BakeVersion", 7);

            // Current behavior: these settings do not participate in the temporal hash.
            probe.InsensitiveField(nameof(GaussianSplatShadowRenderer.shadowCubemapResolution), 2048);
            probe.InsensitiveField(nameof(GaussianSplatShadowRenderer.shadowAlphaCutoff), 0.3f);
            probe.InsensitiveField(nameof(GaussianSplatShadowRenderer.meshShadowStrength), 0.3f);
            probe.InsensitiveField(nameof(GaussianSplatShadowRenderer.debugViewMode), GaussianSplatShadowRenderer.ShadowDebugViewMode.Depth);
        }

        // ---------------------------------------------------------------- temporal hash

        static void TestTemporalHashIdentical()
        {
            var lightTransform = NewObject("ShadowChar Light", new Vector3(1f, 2f, 3f)).transform;
            var a = NewShadowRenderer("ShadowChar A", lightTransform);
            var b = NewShadowRenderer("ShadowChar B", lightTransform);
            Require(!a.IsMultiLightActive && !b.IsMultiLightActive, "legacy path expected");
            int hashA = a.GetTemporalShadowHash();
            Require(hashA == a.GetTemporalShadowHash(), "repeated hash differs");
            Require(hashA == b.GetTemporalShadowHash(), "identically configured renderers hash differently");
            b.lightBrightness += 0.25f;
            Require(hashA != b.GetTemporalShadowHash(), "diverged renderers hash equally");
        }

        static void TestTemporalHashLegacy()
        {
            var lightTransform = NewObject("ShadowChar Light", new Vector3(1f, 2f, 3f)).transform;
            var renderer = NewShadowRenderer("ShadowChar Legacy", lightTransform);
            renderer.syncUnityLightSettings = true; // no Unity light assigned: plane/range fields are used directly
            Require(!renderer.IsMultiLightActive, "legacy path expected");
            var probe = new HashProbe(renderer, "legacy");

            var oldPos = lightTransform.position;
            probe.Sensitive("light position", () => lightTransform.position = oldPos + Vector3.right, () => lightTransform.position = oldPos);
            var oldRot = lightTransform.rotation;
            probe.Insensitive("light rotation", () => lightTransform.rotation = Quaternion.Euler(0f, 90f, 0f), () => lightTransform.rotation = oldRot);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.lightNearPlane), 1.5f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.lightFarPlane), 50f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.lightRange), 25f);
            probe.Sensitive("light transform removed", () => renderer.pointLightTransform = null, () => renderer.pointLightTransform = lightTransform);
            CheckSharedTail(probe);
            Debug.Log($"{kTag} snapshot legacy hash inputs checked={probe.Checked}");
        }

        static void TestTemporalHashPointLight()
        {
            var light = NewPointLight("ShadowChar PointLight", new Vector3(-2f, 3f, 1f));
            var renderer = NewShadowRenderer("ShadowChar Point", null);
            renderer.pointLight = light;
            renderer.syncUnityLightSettings = true;
            Require(!renderer.IsMultiLightActive, "legacy path expected");
            var probe = new HashProbe(renderer, "point-light");

            var oldPos = light.transform.position;
            probe.Sensitive("light position", () => light.transform.position = oldPos + Vector3.up, () => light.transform.position = oldPos);
            probe.Sensitive("light range (synced far/attenuation)", () => light.range = 30f, () => light.range = 12f);
            var oldColor = light.color;
            probe.Sensitive("light color", () => light.color = Color.green, () => light.color = oldColor);
            probe.Sensitive("light intensity", () => light.intensity = 3f, () => light.intensity = 1.5f);
            probe.Sensitive("light useColorTemperature", () => light.useColorTemperature = true, () => light.useColorTemperature = false);
            probe.Sensitive("light colorTemperature", () => light.colorTemperature = 3000f, () => light.colorTemperature = 6500f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.lightNearPlane), 1.5f);
            // Current behavior: synced Unity light range overrides the manual far plane and attenuation range.
            probe.InsensitiveField(nameof(GaussianSplatShadowRenderer.lightFarPlane), 50f);
            probe.InsensitiveField(nameof(GaussianSplatShadowRenderer.lightRange), 25f);
            // When syncUnityLightSettings is disabled, manual far plane and attenuation range are used instead.
            renderer.syncUnityLightSettings = false;
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.lightFarPlane), 50f);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.lightRange), 25f);
            renderer.syncUnityLightSettings = true;
            Debug.Log($"{kTag} snapshot point-light hash inputs checked={probe.Checked}");
        }

        static void TestTemporalHashMultiLight()
        {
            var light = NewPointLight("ShadowChar MultiLight", new Vector3(0f, 4f, 0f));
            var twin = NewPointLight("ShadowChar MultiLight Twin", new Vector3(0f, 4f, 0f));
            var renderer = NewShadowRenderer("ShadowChar Multi", null);
            renderer.shadowBackendMode = GaussianSplatShadowRenderer.ShadowBackendMode.QuantileTransmittance;
            renderer.shadowLights.Add(new GaussianSplatShadowRenderer.ShadowLightEntry(light));
            Require(renderer.IsMultiLightActive,
                "multi-light path inactive: QTSM compute unsupported on this device (run with a graphics device, not -nographics)");

            var rendererType = typeof(GaussianSplatShadowRenderer);
            var states = (Array)Field(rendererType, "m_MultiLights").GetValue(renderer);
            var stateType = states.GetType().GetElementType();
            object state = Activator.CreateInstance(stateType);
            Set(state, "Entry", new GaussianSplatShadowRenderer.ShadowLightEntry(light));
            Set(state, "Type", LightType.Point);
            Set(state, "LightId", light.GetInstanceID());
            Set(state, "QtsmBase", 0);
            Set(state, "QtsmPublished", true);
            Set(state, "PublishedVersion", 3);
            object fit = Get(state, "PublishedFit");
            Set(fit, "RefCameraPosition", new Vector4(1f, 2f, 3f, 0.5f));
            Set(fit, "RefCameraForward", new Vector4(0f, 0f, 1f, 0.25f));
            Set(fit, "CascadeOverlap", 0.1f);
            Set(state, "PublishedFit", fit);
            states.SetValue(state, 0);
            Field(rendererType, "m_MultiLightCount").SetValue(renderer, 1);

            var probe = new HashProbe(renderer, "multi-light");

            // Mutates one field of m_MultiLights[0] (optionally nested in a struct field) and restores it.
            void StateField(string label, string outer, string inner, Func<object, object> change)
            {
                object Read()
                {
                    object s = states.GetValue(0);
                    return inner == null ? Get(s, outer) : Get(Get(s, outer), inner);
                }
                void Write(object value)
                {
                    object s = states.GetValue(0);
                    if (inner == null) Set(s, outer, value);
                    else
                    {
                        object nested = Get(s, outer);
                        Set(nested, inner, value);
                        Set(s, outer, nested);
                    }
                    states.SetValue(s, 0);
                }
                object old = Read();
                probe.Sensitive(label, () => Write(change(old)), () => Write(old));
            }

            Vector4 W(object v, float w) { var vec = (Vector4)v; vec.w = w; return vec; }
            StateField("state PublishedVersion", "PublishedVersion", null, _ => 4);
            StateField("state Published (QtsmPublished)", "QtsmPublished", null, _ => false);
            StateField("state Entry.role", "Entry", nameof(GaussianSplatShadowRenderer.ShadowLightEntry.role),
                _ => GaussianSplatShadowRenderer.ShadowLightRole.ShadowCatcher);
            StateField("state Entry.shadowStrength", "Entry", nameof(GaussianSplatShadowRenderer.ShadowLightEntry.shadowStrength), _ => 0.5f);
            StateField("state Entry.catcherAmbientLuminance", "Entry",
                nameof(GaussianSplatShadowRenderer.ShadowLightEntry.catcherAmbientLuminance), _ => 0.4f);
            StateField("state Entry.bakeMode", "Entry", nameof(GaussianSplatShadowRenderer.ShadowLightEntry.bakeMode),
                _ => GaussianSplatShadowRenderer.ShadowLightBakeMode.MeshToSplatOnly);
            StateField("state Entry.light identity", "Entry", nameof(GaussianSplatShadowRenderer.ShadowLightEntry.light), _ => twin);
            StateField("state PublishedFit.RefCameraPosition.w", "PublishedFit", "RefCameraPosition", v => W(v, 0.75f));
            StateField("state PublishedFit.RefCameraForward.w", "PublishedFit", "RefCameraForward", v => W(v, 0.5f));
            StateField("state PublishedFit.CascadeOverlap", "PublishedFit", "CascadeOverlap", _ => 0.2f);
            // Published evaluates MeshValid when QtsmBase < 0.
            StateField("state QtsmBase<0 MeshValid", "QtsmBase", null, _ => -1);
            object meshState = states.GetValue(0);
            Set(meshState, "QtsmBase", -1);
            states.SetValue(meshState, 0);
            StateField("state MeshValid (QtsmBase<0)", "MeshValid", null, _ => true);
            states.SetValue(state, 0);

            var oldPos = light.transform.position;
            probe.Sensitive("light transform", () => light.transform.position = oldPos + Vector3.forward, () => light.transform.position = oldPos);
            var oldRot = light.transform.rotation;
            probe.Sensitive("light rotation", () => light.transform.rotation = Quaternion.Euler(30f, 45f, 0f), () => light.transform.rotation = oldRot);
            var oldColor = light.color;
            probe.Sensitive("light color", () => light.color = Color.blue, () => light.color = oldColor);
            probe.Sensitive("light intensity", () => light.intensity = 4f, () => light.intensity = 1.5f);
            probe.Sensitive("light useColorTemperature", () => light.useColorTemperature = true, () => light.useColorTemperature = false);
            probe.Sensitive("light colorTemperature", () => light.colorTemperature = 4000f, () => light.colorTemperature = 6500f);
            probe.Sensitive("light innerSpotAngle", () => light.innerSpotAngle = 25f, () => light.innerSpotAngle = 20f);
            probe.SensitiveField("m_MultiLightCount", 2);
            // Current behavior: the legacy plane settings are not hashed in the multi-light path.
            probe.InsensitiveField(nameof(GaussianSplatShadowRenderer.lightNearPlane), 1.5f);

            // Contacts are hashed only while m_ContactCount > 0.
            probe.InsensitiveField(nameof(GaussianSplatShadowRenderer.contactShadowStrength), 0.4f);
            var contacts = (Vector4[])Field(rendererType, "m_Contacts").GetValue(renderer);
            for (int k = 0; k < 3; ++k) contacts[k] = new Vector4(k, k + 1, k + 2, 0.5f);
            probe.SensitiveField("m_ContactCount", 1);
            Field(rendererType, "m_ContactCount").SetValue(renderer, 1);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.contactShadowStrength), 0.4f);
            for (int k = 0; k < 3; ++k)
            {
                int index = k;
                var old = contacts[index];
                probe.Sensitive($"m_Contacts[{index}]", () => contacts[index] = old + Vector4.one, () => contacts[index] = old);
            }

            CheckSharedTail(probe);
            probe.SensitiveField(nameof(GaussianSplatShadowRenderer.shadowBackendMode),
                GaussianSplatShadowRenderer.ShadowBackendMode.StochasticDepth);
            Debug.Log($"{kTag} snapshot multi-light hash inputs checked={probe.Checked}");
        }

        // ---------------------------------------------------------------- mesh casters

        sealed class CasterProbe
        {
            readonly ShadowMeshCasterTracker m_Tracker;
            readonly FieldInfo m_HashFrame, m_SkinnedBones;
            Renderer[] m_Scene = Array.Empty<Renderer>();
            public Bounds LightBounds = new Bounds(Vector3.zero, Vector3.one * 100f);
            public LayerMask Layers = ~(1 << 31);

            public CasterProbe()
            {
                m_Tracker = new ShadowMeshCasterTracker(() => m_Scene);
                var type = typeof(ShadowMeshCasterTracker);
                m_HashFrame = Field(type, "m_CasterHashFrame");
                m_SkinnedBones = Field(type, "m_SkinnedBones");
            }

            public ShadowMeshCasterTracker Tracker => m_Tracker;

            public int Collect(params Renderer[] renderers)
            {
                m_Scene = renderers ?? Array.Empty<Renderer>();
                // Reset scene frame cache so injected scene arrays take effect within the same Unity frame.
                Set(m_Tracker, "m_SceneMeshFrame", -1);
                m_Tracker.Collect(LightBounds, Layers, out int stateHash);
                return stateHash;
            }

            public IReadOnlyList<Renderer> Casters => m_Tracker.Casters;
            public bool Untracked => m_Tracker.HasUntrackedDynamic;
            public Dictionary<SkinnedMeshRenderer, (Mesh, Transform[])> SkinnedBones =>
                (Dictionary<SkinnedMeshRenderer, (Mesh, Transform[])>)m_SkinnedBones.GetValue(m_Tracker);

            // The per-caster hash cache lives for one rendered frame; batch tests run inside one frame.
            public void ResetFrameCache() => m_HashFrame.SetValue(m_Tracker, -1);

            public string Names()
            {
                var names = new List<string>();
                foreach (var caster in Casters) names.Add(caster ? caster.name : "<null>");
                return "[" + string.Join(",", names) + "]";
            }
        }

        static MeshRenderer NewCube(string name, Vector3 position)
        {
            var go = Track(GameObject.CreatePrimitive(PrimitiveType.Cube));
            go.name = name;
            go.hideFlags = HideFlags.HideAndDontSave;
            go.transform.position = position;
            var renderer = go.GetComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.On;
            return renderer;
        }

        static Mesh PrimitiveMesh(PrimitiveType type)
        {
            var go = GameObject.CreatePrimitive(type);
            var mesh = go.GetComponent<MeshFilter>().sharedMesh;
            Object.DestroyImmediate(go);
            return mesh;
        }

        static GaussianSplatShadowRenderer NewCasterRenderer()
        {
            var renderer = NewShadowRenderer("ShadowChar Casters", NewObject("ShadowChar Light").transform);
            renderer.meshShadowCasterLayers = ~(1 << 31);
            return renderer;
        }

        static void TestMeshCasterFilter()
        {
            var probe = new CasterProbe();
            var inside = NewCube("Inside", Vector3.zero);
            var twoSided = NewCube("TwoSided", new Vector3(2f, 0f, 0f));
            twoSided.shadowCastingMode = ShadowCastingMode.TwoSided;
            var shadowsOnly = NewCube("ShadowsOnly", new Vector3(-2f, 0f, 0f));
            shadowsOnly.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            var outside = NewCube("OutsideBounds", new Vector3(500f, 0f, 0f));
            var disabled = NewCube("DisabledRenderer", Vector3.zero);
            disabled.enabled = false;
            var castOff = NewCube("CastingOff", Vector3.zero);
            castOff.shadowCastingMode = ShadowCastingMode.Off;
            var inactive = NewCube("InactiveObject", Vector3.zero);
            inactive.gameObject.SetActive(false);
            var excludedLayer = NewCube("ExcludedLayer", Vector3.zero);
            excludedLayer.gameObject.layer = 31;
            var noMesh = NewObject("NoMeshFilter").AddComponent<MeshRenderer>();
            var line = NewObject("LineRenderer").AddComponent<LineRenderer>();
            line.SetPositions(new[] { Vector3.zero, Vector3.one });

            int hash = probe.Collect(inside, null, outside, twoSided, disabled, castOff, inactive, excludedLayer, noMesh, line, shadowsOnly);
            string names = probe.Names();
            Debug.Log($"{kTag} snapshot filter collected={names} untracked={probe.Untracked}");
            Require(names == "[Inside,TwoSided,ShadowsOnly]", $"unexpected caster set {names}");
            Require(!probe.Untracked, "static mesh casters flagged as untracked dynamic");
            Require(hash != 0, "non-empty caster set produced zero state hash");

            Require(probe.Collect() == 0 && probe.Casters.Count == 0, "empty input must produce hash 0 and no casters");
            probe.LightBounds = new Bounds(new Vector3(500f, 0f, 0f), Vector3.one * 4f);
            Require(probe.Collect(inside, outside) != 0 && probe.Names() == "[OutsideBounds]", "light bounds filter mismatch");
        }

        static void TestMeshCasterStateHash()
        {
            var probe = new CasterProbe();
            var a = NewCube("A", Vector3.zero);
            var b = NewCube("B", new Vector3(3f, 0f, 0f));

            int hashAB = probe.Collect(a, b);
            Require(hashAB == probe.Collect(a, b), "repeated collection hash differs");
            Require(hashAB == probe.Collect(b, a), "state hash depends on scene query order");
            Require(probe.Names() == "[B,A]", "collected casters must keep input order");
            Require(hashAB != probe.Collect(a), "removing a caster did not change the hash");

            void Sensitive(string label, Action mutate, Action restore)
            {
                mutate();
                int changed = probe.Collect(a, b);
                restore();
                Require(changed != hashAB, $"{label}: caster state hash did not change");
                Require(probe.Collect(a, b) == hashAB, $"{label}: caster state hash did not return after restore");
            }

            var oldPos = a.transform.position;
            Sensitive("transform", () => a.transform.position = oldPos + Vector3.up, () => a.transform.position = oldPos);
            Sensitive("shadowCastingMode", () => a.shadowCastingMode = ShadowCastingMode.TwoSided, () => a.shadowCastingMode = ShadowCastingMode.On);
            var filter = a.GetComponent<MeshFilter>();
            var cubeMesh = filter.sharedMesh;
            var sphereMesh = PrimitiveMesh(PrimitiveType.Sphere);
            Sensitive("mesh swap", () => filter.sharedMesh = sphereMesh, () => filter.sharedMesh = cubeMesh);

            // Material hashes are cached per caster for one rendered frame (keyed by caster + mesh id).
            var oldMaterial = a.sharedMaterial;
            Require(oldMaterial, "primitive cube has no default material");
            var material = Track(new Material(oldMaterial) { name = "ShadowChar Material Copy", hideFlags = HideFlags.HideAndDontSave });
            a.sharedMaterial = material;
            int cachedHash = probe.Collect(a, b);
            probe.ResetFrameCache();
            int refreshedHash = probe.Collect(a, b);
            a.sharedMaterial = oldMaterial;
            probe.ResetFrameCache();
            int restoredHash = probe.Collect(a, b);
            Debug.Log($"{kTag} snapshot material-cache sameFrameStale={cachedHash == hashAB} nextFrameChanged={refreshedHash != hashAB}");
            Require(cachedHash == hashAB, "material change was visible within the same frame (cache behavior changed)");
            Require(refreshedHash != hashAB, "material change not reflected after frame cache reset");
            Require(restoredHash == hashAB, "restoring the material did not restore the hash");
        }

        static void TestMeshCasterSkinned()
        {
            var shadowRenderer = NewCasterRenderer();
            var probe = new CasterProbe();
            var mesh = Track(new Mesh { name = "ShadowChar Skinned Mesh", hideFlags = HideFlags.HideAndDontSave });
            mesh.vertices = new[] { new Vector3(-1f, 0f, -1f), new Vector3(1f, 0f, -1f), new Vector3(0f, 0f, 1f), new Vector3(0f, 1f, 0f) };
            mesh.triangles = new[] { 0, 2, 1, 0, 1, 3, 1, 2, 3, 2, 0, 3 };
            mesh.RecalculateBounds();
            // The boneless probe must not have a bind pose requiring a missing bone.
            var boneless = Track(Object.Instantiate(mesh));
            var weights = new BoneWeight[mesh.vertexCount];
            for (int i = 0; i < weights.Length; ++i) weights[i] = new BoneWeight { boneIndex0 = 0, weight0 = 1f };
            mesh.boneWeights = weights;
            mesh.bindposes = new[] { Matrix4x4.identity };

            var boneA = NewObject("BoneA", new Vector3(0f, 1f, 0f)).transform;
            // Opposite Y translations can collide in Unity's matrix hash. Vary the axis too.
            var boneB = NewObject("BoneB", new Vector3(3.25f, -1f, 0f)).transform;
            var skinned = NewObject("Skinned").AddComponent<SkinnedMeshRenderer>();
            skinned.sharedMesh = boneless;
            skinned.localBounds = new Bounds(Vector3.zero, Vector3.one * 2f);
            skinned.shadowCastingMode = ShadowCastingMode.On;

            // No bones and no blend shapes: pose cannot be tracked.
            probe.Collect(skinned);
            bool untrackedWithoutBones = probe.Untracked;
            Require(probe.Names() == "[Skinned]", "skinned caster not collected");
            Require(untrackedWithoutBones, "boneless skinned caster must be untracked dynamic");

            skinned.bones = new[] { boneA };
            skinned.sharedMesh = mesh;
            probe.ResetFrameCache();
            int hashA = probe.Collect(skinned);
            Require(!probe.Untracked, "boned skinned caster must be tracked");
            Require(probe.SkinnedBones.TryGetValue(skinned, out var cachedA) && cachedA.Item2 != null &&
                    cachedA.Item2.Length == 1 && cachedA.Item2[0] == boneA, "bone cache must hold BoneA");

            // Pose hash is cached for the frame; bone movement is seen after the frame cache resets.
            var oldA = boneA.position;
            boneA.position = oldA + Vector3.right;
            bool movedSameFrame = probe.Collect(skinned) != hashA;
            probe.ResetFrameCache();
            bool movedNextFrame = probe.Collect(skinned) != hashA;
            boneA.position = oldA;
            probe.ResetFrameCache();
            Require(probe.Collect(skinned) == hashA, "restoring bone pose did not restore the hash");
            Require(!movedSameFrame && movedNextFrame, $"bone movement tracking changed (sameFrame={movedSameFrame}, nextFrame={movedNextFrame})");

            // Same-mesh bone rebind replaces the cached bone list.
            skinned.bones = new[] { boneB };
            probe.ResetFrameCache();
            int hashB = probe.Collect(skinned);
            Require(hashB != hashA, "bone rebind did not change the hash");
            Require(probe.SkinnedBones.TryGetValue(skinned, out var cachedB) && cachedB.Item2[0] == boneB, "bone rebind not cached");
            boneA.position = oldA + Vector3.forward;
            probe.ResetFrameCache();
            Require(probe.Collect(skinned) == hashB, "unbound bone movement changed the hash");
            boneA.position = oldA;

            // MarkDirty drops the bone cache; MarkShadowsDirty forwards to the renderer's tracker;
            // destroyed skinned casters are pruned on the next collection.
            probe.Tracker.MarkDirty();
            Require(probe.SkinnedBones.Count == 0, "MarkDirty did not clear the skinned bone cache");
            var ownerTracker = (ShadowMeshCasterTracker)Get(shadowRenderer, "m_MeshCasterTracker");
            var ownerSkinnedBones = (Dictionary<SkinnedMeshRenderer, (Mesh, Transform[])>)Field(typeof(ShadowMeshCasterTracker), "m_SkinnedBones").GetValue(ownerTracker);
            ownerSkinnedBones[skinned] = (mesh, new[] { boneB });
            shadowRenderer.MarkShadowsDirty();
            Require(ownerSkinnedBones.Count == 0, "MarkShadowsDirty did not clear the renderer tracker's skinned bone cache");

            // Blend shapes on a boneless skinned mesh are tracked (not untracked dynamic) and sensitive to weight changes.
            var blendMesh = Track(Object.Instantiate(boneless));
            var delta = new Vector3[blendMesh.vertexCount];
            delta[0] = Vector3.up;
            blendMesh.AddBlendShapeFrame("Raise", 100f, delta, null, null);
            var blendSkinned = NewObject("BlendSkinned").AddComponent<SkinnedMeshRenderer>();
            blendSkinned.sharedMesh = blendMesh;
            blendSkinned.localBounds = new Bounds(Vector3.zero, Vector3.one * 2f);
            blendSkinned.shadowCastingMode = ShadowCastingMode.On;
            // Keep the live blend caster out of the bone cache under test for pruning below.
            var blendProbe = new CasterProbe();
            int blendHash0 = blendProbe.Collect(blendSkinned);
            Require(!blendProbe.Untracked, "skinned caster with blend shapes must be tracked");
            blendSkinned.SetBlendShapeWeight(0, 75f);
            blendProbe.ResetFrameCache();
            int blendHash75 = blendProbe.Collect(blendSkinned);
            Require(blendHash75 != blendHash0, "blend shape weight change did not change pose hash");

            probe.ResetFrameCache();
            probe.Collect(skinned);
            Require(probe.SkinnedBones.Count == 1, "skinned bone cache not repopulated");
            Object.DestroyImmediate(skinned);
            probe.ResetFrameCache();
            probe.Collect();
            Require(probe.SkinnedBones.Count == 0, "destroyed skinned caster not pruned from bone cache");
            Debug.Log($"{kTag} snapshot skinned untrackedWithoutBones={untrackedWithoutBones} moveSameFrame={movedSameFrame} " +
                      $"moveNextFrame={movedNextFrame} rebindChanged={hashB != hashA}");
        }

        static void TestMeshCasterCutoutAndMaterial()
        {
            var probe = new CasterProbe();
            var cube = NewCube("CutoutCube", Vector3.zero);
            var baseMaterial = cube.sharedMaterial;
            Require(baseMaterial, "primitive cube has no default material");
            var mat = Track(new Material(baseMaterial) { name = "ShadowChar Cutout Mat", hideFlags = HideFlags.HideAndDontSave });
            cube.sharedMaterial = mat;

            // Opaque baseline
            int hashOpaque = probe.Collect(cube);
            mat.renderQueue = (int)RenderQueue.AlphaTest;
            probe.ResetFrameCache();
            int hashAlphaQueue = probe.Collect(cube);
            Require(hashAlphaQueue != hashOpaque, "renderQueue=AlphaTest did not change material hash");

            // Keyword _ALPHATEST_ON also triggers alpha-clip hashing even with Geometry queue.
            mat.renderQueue = (int)RenderQueue.Geometry;
            probe.ResetFrameCache();
            int hashGeo = probe.Collect(cube);
            Require(hashGeo == hashOpaque, "restoring Geometry queue did not restore opaque hash");
            mat.EnableKeyword("_ALPHATEST_ON");
            probe.ResetFrameCache();
            int hashKeyword = probe.Collect(cube);
            Require(hashKeyword != hashOpaque, "_ALPHATEST_ON did not change material hash");

            // Cutout inputs via MaterialPropertyBlock (pipeline-independent).
            var texA = Track(new Texture2D(2, 2) { name = "CutoutTexA", hideFlags = HideFlags.HideAndDontSave });
            var texB = Track(new Texture2D(2, 2) { name = "CutoutTexB", hideFlags = HideFlags.HideAndDontSave });
            var mpb = new MaterialPropertyBlock();
            void SetMpb(Texture tex, Vector4 st, float cutoff, float useShadowThreshold, float shadowCutoff, Color color, float remapMin, float remapMax)
            {
                mpb.Clear();
                mpb.SetTexture("_BaseMap", tex);
                mpb.SetVector("_BaseMap_ST", st);
                mpb.SetFloat("_Cutoff", cutoff);
                mpb.SetFloat("_UseShadowThreshold", useShadowThreshold);
                mpb.SetFloat("_AlphaCutoffShadow", shadowCutoff);
                mpb.SetColor("_BaseColor", color);
                mpb.SetFloat("_AlphaRemapMin", remapMin);
                mpb.SetFloat("_AlphaRemapMax", remapMax);
                cube.SetPropertyBlock(mpb);
                probe.ResetFrameCache();
            }

            SetMpb(texA, new Vector4(1f, 1f, 0f, 0f), 0.5f, 0f, 0.25f, new Color(1f, 1f, 1f, 0.8f), 0f, 1f);
            int baseCutoutHash = probe.Collect(cube);

            void CutoutSensitive(string label, Action apply)
            {
                apply();
                int changed = probe.Collect(cube);
                Require(changed != baseCutoutHash, $"cutout {label}: material hash did not change");
                SetMpb(texA, new Vector4(1f, 1f, 0f, 0f), 0.5f, 0f, 0.25f, new Color(1f, 1f, 1f, 0.8f), 0f, 1f);
                Require(probe.Collect(cube) == baseCutoutHash, $"cutout {label}: restoring did not restore hash");
            }

            CutoutSensitive("_BaseMap", () => SetMpb(texB, new Vector4(1f, 1f, 0f, 0f), 0.5f, 0f, 0.25f, new Color(1f, 1f, 1f, 0.8f), 0f, 1f));
            CutoutSensitive("_BaseMap_ST", () => SetMpb(texA, new Vector4(2f, 2f, 0.5f, 0f), 0.5f, 0f, 0.25f, new Color(1f, 1f, 1f, 0.8f), 0f, 1f));
            CutoutSensitive("_Cutoff", () => SetMpb(texA, new Vector4(1f, 1f, 0f, 0f), 0.2f, 0f, 0.25f, new Color(1f, 1f, 1f, 0.8f), 0f, 1f));
            CutoutSensitive("_UseShadowThreshold/_AlphaCutoffShadow", () => SetMpb(texA, new Vector4(1f, 1f, 0f, 0f), 0.5f, 1f, 0.25f, new Color(1f, 1f, 1f, 0.8f), 0f, 1f));
            CutoutSensitive("_BaseColor.a", () => SetMpb(texA, new Vector4(1f, 1f, 0f, 0f), 0.5f, 0f, 0.25f, new Color(1f, 1f, 1f, 0.4f), 0f, 1f));
            CutoutSensitive("_AlphaRemapMin", () => SetMpb(texA, new Vector4(1f, 1f, 0f, 0f), 0.5f, 0f, 0.25f, new Color(1f, 1f, 1f, 0.8f), 0.1f, 1f));
            CutoutSensitive("_AlphaRemapMax", () => SetMpb(texA, new Vector4(1f, 1f, 0f, 0f), 0.5f, 0f, 0.25f, new Color(1f, 1f, 1f, 0.8f), 0f, 0.9f));
        }

        static void TestMeshCasterDrawTargetAndLifecycle()
        {
            var probe = new CasterProbe();
            var tracker = probe.Tracker;
            var cube = NewCube("DrawCube", Vector3.zero);

            RenderTexture cubemap = null, array = null, copyFace = null;
            CommandBuffer cmd = null;
            try
            {
                cubemap = new RenderTexture(64, 64, 16, RenderTextureFormat.Shadowmap)
                {
                    dimension = TextureDimension.Cube, hideFlags = HideFlags.HideAndDontSave
                };
                cubemap.Create();
                array = new RenderTexture(32, 32, 0, GraphicsFormat.R32_SFloat)
                {
                    dimension = TextureDimension.Tex2DArray, volumeDepth = 6, hideFlags = HideFlags.HideAndDontSave
                };
                array.Create();
                copyFace = new RenderTexture(32, 32, 16, RenderTextureFormat.Depth)
                {
                    dimension = TextureDimension.Tex2D, hideFlags = HideFlags.HideAndDontSave
                };
                copyFace.Create();

                var cubemapTarget = new ShadowMeshCasterTarget(cubemap, CubemapFace.NegativeY);
                Require(!cubemapTarget.IsArray, "cubemap target must not report IsArray");
                Require(cubemapTarget.Face == CubemapFace.NegativeY && cubemapTarget.Resolution == 64 &&
                        cubemapTarget.Slice == 0 && cubemapTarget.CopyFace == null &&
                        cubemapTarget.Destination == cubemap, "cubemap target fields mismatch");

                var arrayTarget = new ShadowMeshCasterTarget(array, 4, copyFace);
                Require(arrayTarget.IsArray, "array target must report IsArray");
                Require(arrayTarget.Face == CubemapFace.Unknown && arrayTarget.Resolution == 32 &&
                        arrayTarget.Slice == 4 && arrayTarget.CopyFace == copyFace &&
                        arrayTarget.Destination == array, "array target fields mismatch");

                Require(tracker.BakedShader == null, "initial BakedShader must be null");
                Require(!tracker.EnsureMaterial(null), "EnsureMaterial(null) must return false");
                Require(tracker.BakedShader == null, "BakedShader must remain null after EnsureMaterial(null)");

                var meshShader = Shader.Find("Hidden/Gaussian Splatting/ShadowCasterMesh");
                Require(meshShader != null, "ShadowCasterMesh shader not found");
                Require(tracker.EnsureMaterial(meshShader), "EnsureMaterial(ShadowCasterMesh) failed");
                Require(tracker.BakedShader == meshShader, "BakedShader did not match ensured shader");

                int hash = probe.Collect(cube);
                Require(hash != 0 && tracker.Casters.Count == 1, "expected 1 collected caster");

                cmd = new CommandBuffer { name = "ShadowChar DrawSlice" };
                tracker.DrawSlice(cmd, cubemapTarget, Matrix4x4.identity, Matrix4x4.identity);
                tracker.DrawSlice(cmd, arrayTarget, Matrix4x4.identity, Matrix4x4.identity);
                Require(cmd.sizeInBytes > 0, "DrawSlice recorded no commands");

                // Release is idempotent and leaves tracker reusable.
                tracker.Release();
                tracker.Release();
                Require(tracker.BakedShader == null, "Release did not clear BakedShader");
                Require(tracker.Casters.Count == 0, "Release did not clear Casters");
                Require(!tracker.HasUntrackedDynamic, "Release did not reset HasUntrackedDynamic");

                Require(tracker.EnsureMaterial(meshShader), "tracker not reusable after Release");
                Require(probe.Collect(cube) == hash, "re-collected hash after Release differed");
            }
            finally
            {
                tracker.Release();
                cmd?.Dispose();
                if (cubemap) { cubemap.Release(); Object.DestroyImmediate(cubemap); }
                if (array) { array.Release(); Object.DestroyImmediate(array); }
                if (copyFace) { copyFace.Release(); Object.DestroyImmediate(copyFace); }
            }
        }

        // ---------------------------------------------------------------- QTSM resources

        static void TestQtsmConfigAndFormatFallback()
        {
            Require(ShadowQtsmResources.TrySelectFormat(f => f == GraphicsFormat.R16G16B16A16_SFloat || f == GraphicsFormat.R32G32B32A32_SFloat, out var fmtBoth) &&
                    fmtBoth == GraphicsFormat.R16G16B16A16_SFloat, "TrySelectFormat should prefer RGBA16F");
            Require(ShadowQtsmResources.TrySelectFormat(f => f == GraphicsFormat.R32G32B32A32_SFloat, out var fmtFallback) &&
                    fmtFallback == GraphicsFormat.R32G32B32A32_SFloat, "TrySelectFormat should fall back to RGBA32F");
            Require(!ShadowQtsmResources.TrySelectFormat(_ => false, out _),
                "TrySelectFormat must return false when neither format is supported");

            Require(ShadowQtsmResources.MaxSplatsPerTile(100_000) == 1024, "MaxSplatsPerTile(<=1M)");
            Require(ShadowQtsmResources.MaxSplatsPerTile(1_000_000) == 1024, "MaxSplatsPerTile(1M)");
            Require(ShadowQtsmResources.MaxSplatsPerTile(1_000_001) == 512, "MaxSplatsPerTile(1M+1)");
            Require(ShadowQtsmResources.MaxSplatsPerTile(2_500_000) == 512, "MaxSplatsPerTile(2.5M)");
            Require(ShadowQtsmResources.MaxSplatsPerTile(2_500_001) == 256, "MaxSplatsPerTile(>2.5M)");

            Require(ShadowQtsmResources.RoundToTile(64) == 64 && ShadowQtsmResources.RoundToTile(65) == 72, "RoundToTile");

            Require(ShadowQtsmResources.EffectiveResolution(16, 10_000, GraphicsFormat.R16G16B16A16_SFloat) == 64, "EffectiveResolution min clamp");
            Require(ShadowQtsmResources.EffectiveResolution(129, 10_000, GraphicsFormat.R16G16B16A16_SFloat) == 136, "EffectiveResolution tile align");
            Require(ShadowQtsmResources.EffectiveResolution(1024, 10_000, GraphicsFormat.R16G16B16A16_SFloat) == 1024, "EffectiveResolution RGBA16F max");
            Require(ShadowQtsmResources.EffectiveResolution(1024, ShadowQtsmResources.LargeSceneSplatCount + 1, GraphicsFormat.R16G16B16A16_SFloat) == 512,
                "EffectiveResolution large scene cap");
            Require(ShadowQtsmResources.EffectiveResolution(1024, 10_000, GraphicsFormat.R32G32B32A32_SFloat) == 512,
                "EffectiveResolution RGBA32F cap");

            Require(ShadowQtsmResources.MultiLightResolution(1024, 6, 10_000, GraphicsFormat.R16G16B16A16_SFloat) == 1024, "MultiLightResolution 6 slices");
            Require(ShadowQtsmResources.MultiLightResolution(1024, 6, ShadowQtsmResources.LargeSceneSplatCount + 1, GraphicsFormat.R16G16B16A16_SFloat) == 512,
                "MultiLightResolution 6 slices large scene");
            Require(ShadowQtsmResources.MultiLightResolution(1024, 12, 10_000, GraphicsFormat.R16G16B16A16_SFloat) == 512,
                "MultiLightResolution >6 slices RGBA16F");
            Require(ShadowQtsmResources.MultiLightResolution(1024, 12, 10_000, GraphicsFormat.R32G32B32A32_SFloat) == 256,
                "MultiLightResolution >6 slices RGBA32F");
            Require(ShadowQtsmResources.MultiLightResolution(16, 12, 10_000, GraphicsFormat.R32G32B32A32_SFloat) == 64,
                "MultiLightResolution min clamp");
        }

        static void TestQtsmLifecycleAndIdempotence()
        {
            var qtsm = new ShadowQtsmResources(null);
            CommandBuffer cmd = null;
            GraphicsBuffer sharedLightData = null;
            try
            {
                Require(!qtsm.EnsureCompute(null, out bool becameNull) && !becameNull && !qtsm.IsSupported,
                    "EnsureCompute(null) must return false");

                var cs = Resources.Load<ComputeShader>("GaussianQuantileShadow");
                Require(cs != null, "GaussianQuantileShadow compute shader not found in Resources");
                Require(qtsm.EnsureCompute(cs, out bool became1) && became1 && qtsm.IsSupported,
                    "EnsureCompute(GaussianQuantileShadow) must succeed on graphics-enabled runner");
                Require(qtsm.EnsureCompute(cs, out bool became2) && !became2,
                    "second EnsureCompute with same shader must report becameSupported=false");
                cs.GetKernelThreadGroupSizes(cs.FindKernel("CSQtsmProjectAndCount"), out uint projectSize, out _, out _);
                cs.GetKernelThreadGroupSizes(cs.FindKernel("CSQtsmCalcSharedLightData"), out uint sharedSize, out _, out _);
                Require(projectSize > 0 && qtsm.ProjectGroupSize == projectSize &&
                        sharedSize > 0 && qtsm.SharedGroupSize == sharedSize,
                    "QTSM group sizes must be cached before the first allocation check");

                Require(!qtsm.EnsureCompute(null, out _) && qtsm.ProjectGroupSize == 0 && qtsm.SharedGroupSize == 0,
                    "a missing shader must invalidate both cached group sizes");
                Require(qtsm.EnsureCompute(cs, out _) && qtsm.ProjectGroupSize == projectSize && qtsm.SharedGroupSize == sharedSize,
                    "reloading the shader must restore both group sizes");

                // Single-light targets with and without mesh depth.
                Require(qtsm.EnsureSingleTargets(64, true), "EnsureSingleTargets(64, true) failed");
                Require(qtsm.AreTargetsCreated && qtsm.HasMeshDepth && qtsm.IsMeshDepthCreated,
                    "single targets + mesh depth not created");
                Require(qtsm.EnsureSingleTargets(64, false), "EnsureSingleTargets(64, false) failed");
                Require(qtsm.AreTargetsCreated && !qtsm.HasMeshDepth && !qtsm.IsMeshDepthCreated &&
                        qtsm.MeshDepth == null && qtsm.MeshDepthFace == null,
                    "mesh depth should be released when meshDepth=false");

                // Release clears single-light targets while preserving compute support cache.
                qtsm.Release();
                Require(qtsm.IsSupported, "compute support cache must survive Release()");
                Require(qtsm.RetiredTextureCount == 0 && !qtsm.AreTargetsCreated && !qtsm.HasBuffers,
                    "Release did not clear targets/retired/buffers");

                // Multi-light targets, replacement retirement, and frame-boundary release.
                Require(qtsm.EnsureMultiTargets(64, 6, 6, 0, true, true, 10, out bool reset1, out bool replaced1),
                    "EnsureMultiTargets clean initial failed");
                Require(reset1 && replaced1 && qtsm.AreTargetsCreated && qtsm.Crossings.volumeDepth == 12 && qtsm.RetiredTextureCount == 0,
                    "clean initial multi targets mismatch");

                Require(qtsm.EnsureMultiTargets(64, 6, 6, 6, false, true, 10, out bool resetSame, out bool replacedSame),
                    "EnsureMultiTargets steady state failed");
                Require(!resetSame && !replacedSame && qtsm.RetiredTextureCount == 0,
                    "steady state multi targets should not reset or replace");

                Require(qtsm.EnsureMultiTargets(64, 12, 6, 6, false, true, 10, out _, out bool replacedResize),
                    "EnsureMultiTargets resize failed");
                Require(replacedResize && qtsm.Crossings.volumeDepth == 18 && qtsm.RetiredTextureCount == 2,
                    "resizing multi targets should retire previous 2 textures");

                qtsm.ReleaseRetiredIfNewFrame(10);
                Require(qtsm.RetiredTextureCount == 2, "ReleaseRetiredIfNewFrame must not release on the same frame");
                qtsm.ReleaseRetiredIfNewFrame(11);
                Require(qtsm.RetiredTextureCount == 0, "ReleaseRetiredIfNewFrame must release on a new frame");

                Require(qtsm.EnsureMultiTargets(64, 0, 6, 12, false, true, 11, out _, out _),
                    "EnsureMultiTargets(qtsmSlices=0) failed");
                Require(qtsm.Crossings == null && qtsm.Meta == null && !qtsm.AreTargetsCreated && qtsm.RetiredTextureCount == 2,
                    "dropping multi targets must null views and retire old textures");
                qtsm.ReleaseRetired();
                qtsm.ReleaseRetired();
                Require(qtsm.RetiredTextureCount == 0, "ReleaseRetired must be idempotent");

                // Overflow generation bump & release idempotence.
                int gen0 = qtsm.OverflowGeneration;
                qtsm.PollOverflow();
                Require(!qtsm.IsOverflowReadbackPending, "PollOverflow without dispatch must be a no-op");

                Require(qtsm.EnsureSingleTargets(64, false), "EnsureSingleTargets for dispatch failed");
                cmd = new CommandBuffer { name = "ShadowChar QTSM Dispatch" };
                sharedLightData = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 44);
                qtsm.PrepareDispatch(cmd, 64, 1, sharedLightData, 0.5f, 0.05f, Vector4.zero);
                Require(qtsm.HasBuffers, "PrepareDispatch should allocate buffers");
                qtsm.DispatchSlice(cmd, 64, 0, Matrix4x4.identity, Matrix4x4.Perspective(90f, 1f, 0.1f, 10f),
                    0.1f, 10f, new List<GaussianSplatRenderer>(), 1);
                Require(qtsm.IsDispatchPendingReadback, "DispatchSlice should mark dispatch pending readback");
                qtsm.PollOverflow();
                Require(!qtsm.IsDispatchPendingReadback, "PollOverflow should clear IsDispatchPendingReadback");

                qtsm.ReleaseBuffers();
                Require(qtsm.OverflowGeneration == gen0 + 1 && !qtsm.HasBuffers &&
                        !qtsm.IsDispatchPendingReadback && !qtsm.IsOverflowReadbackPending,
                    "ReleaseBuffers must bump OverflowGeneration and clear buffer/readback flags");
                qtsm.ReleaseBuffers();
                Require(qtsm.OverflowGeneration == gen0 + 2, "second ReleaseBuffers must remain idempotent and bump generation");

                qtsm.Release();
                qtsm.Release();
                Require(qtsm.OverflowGeneration == gen0 + 4 && !qtsm.AreTargetsCreated &&
                        !qtsm.IsMeshDepthCreated && !qtsm.HasMeshDepth && qtsm.RetiredTextureCount == 0 &&
                        !qtsm.HasBuffers && qtsm.IsSupported,
                    "Release must be idempotent while preserving compute support cache");
            }
            finally
            {
                qtsm.Release();
                cmd?.Dispose();
                sharedLightData?.Dispose();
            }
        }
    }
}
