// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GaussianSplatting.IndoorWalk.Editor
{
    public static class IndoorWalkSetup
    {
        [MenuItem("Tools/Gaussian Splats/Indoor Walk/Prepare Selected Humanoid")]
        static void PrepareSelected()
        {
            var actor = Selection.activeGameObject ? Selection.activeGameObject.GetComponent<Animator>() : null;
            if (!CanPrepare(actor, out string error))
            {
                Debug.LogError(error, actor);
                return;
            }
            var scene = actor.gameObject.scene;
            var settings = scene.GetRootGameObjects().SelectMany(o => o.GetComponentsInChildren<GaussianSplatShadowRenderer>())
                .FirstOrDefault(s => s.isActiveAndEnabled);
            var camera = scene.GetRootGameObjects().SelectMany(o => o.GetComponentsInChildren<Camera>())
                .FirstOrDefault(c => c.isActiveAndEnabled && c.CompareTag("MainCamera"));
            Selection.activeGameObject = Prepare(actor, camera, settings).gameObject;
        }

        static bool CanPrepare(Animator actor, out string error)
        {
            error = null;
            if (!actor || !actor.gameObject.scene.IsValid() || actor.transform.parent || !actor.avatar ||
                !actor.avatar.isValid || !actor.isHuman || !actor.hasTransformHierarchy)
                error = "Select a top-level Humanoid in its rest pose. Turn off Optimize Game Objects to expose the bones.";
            else if (actor.GetComponentsInChildren<Collider>().Any(c => c.enabled && !c.isTrigger))
                error = "Remove the model's own colliders before adding a character controller.";
            return error == null;
        }

        public static IndoorWalker Prepare(Animator actor, Camera camera, GaussianSplatShadowRenderer shadows)
        {
            if (!CanPrepare(actor, out string error)) throw new InvalidOperationException(error);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Prepare indoor walker");
            var root = new GameObject("Indoor Walker") { layer = LayerMask.NameToLayer("Ignore Raycast") };
            SceneManager.MoveGameObjectToScene(root, actor.gameObject.scene);
            root.transform.position = actor.transform.position;
            Undo.RegisterCreatedObjectUndo(root, "Create walker");
            Undo.SetTransformParent(actor.transform, root.transform, "Parent Humanoid");
            float scale = actor.humanScale * actor.transform.lossyScale.y;
            var controller = Undo.AddComponent<CharacterController>(root);
            controller.height = Mathf.Max(0.8f, actor.GetBoneTransform(HumanBodyBones.Head).position.y -
                root.transform.position.y + 0.24f * scale);
            controller.radius = 0.26f * scale;
            controller.skinWidth = 0.025f * scale;
            controller.stepOffset = 0.14f * scale;
            controller.minMoveDistance = 0f;
            controller.center = Vector3.up * (controller.height * 0.5f + controller.skinWidth);
            Transform Pad(HumanBodyBones foot, HumanBodyBones toes, bool front)
            {
                var ankle = actor.GetBoneTransform(foot);
                var toe = actor.GetBoneTransform(toes);
                var bone = front && toe ? toe : ankle;
                var pad = new GameObject(front ? "Forefoot" : "Heel") { layer = actor.gameObject.layer }.transform;
                pad.position = bone.position + actor.transform.forward * ((front ? (toe ? 0.05f : 0.15f) : 0f) * scale);
                pad.position = new Vector3(pad.position.x, root.transform.position.y, pad.position.z);
                pad.rotation = actor.transform.rotation;
                pad.localScale = new Vector3(front ? 0.12f : 0.10f, 0.01f, 0.13f) * scale;
                SceneManager.MoveGameObjectToScene(pad.gameObject, actor.gameObject.scene);
                Undo.RegisterCreatedObjectUndo(pad.gameObject, "Create sole");
                Undo.SetTransformParent(pad, bone, "Attach sole");
                return pad;
            }
            var soles = new[]
            {
                Pad(HumanBodyBones.LeftFoot, HumanBodyBones.LeftToes, false),
                Pad(HumanBodyBones.LeftFoot, HumanBodyBones.LeftToes, true),
                Pad(HumanBodyBones.RightFoot, HumanBodyBones.RightToes, false),
                Pad(HumanBodyBones.RightFoot, HumanBodyBones.RightToes, true)
            };
            // Redo restores references only to objects already recreated in this Undo group.
            var walker = Undo.AddComponent<IndoorWalker>(root);
            walker.actor = actor;
            walker.view = camera;
            walker.soles = soles;
            if (shadows && (shadows.contactShadowSoles == null || shadows.contactShadowSoles.Length == 0))
            {
                Undo.RecordObject(shadows, "Bind soles");
                shadows.contactShadowSoles = soles;
                if (shadows.contactShadowLayers.value == ~0 &&
                    (shadows.contactShadowCasters == null || shadows.contactShadowCasters.Length == 0))
                    shadows.contactShadowLayers = Physics.DefaultRaycastLayers;
                PrefabUtility.RecordPrefabInstancePropertyModifications(shadows);
            }
            Undo.FlushUndoRecordObjects();
            Undo.CollapseUndoOperations(group);
            return walker;
        }
    }
}
