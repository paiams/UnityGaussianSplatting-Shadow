// SPDX-License-Identifier: MIT

using UnityEngine;

namespace GaussianSplatting.HybridDemo
{
    [RequireComponent(typeof(CharacterController))]
    public sealed class HybridDemoWalker : MonoBehaviour
    {
        public bool autoReplay = true;
        public Transform canopyAnchor;
        public Transform clearingAnchor;
        public Camera demoCamera;
        public float floorY;

        [Min(0.01f)] public float walkSpeed = 1.35f;

        public Transform torso;
        public Transform head;
        public Transform leftShoulder;
        public Transform rightShoulder;
        public Transform leftElbow;
        public Transform rightElbow;
        public Transform leftHip;
        public Transform rightHip;
        public Transform leftKnee;
        public Transform rightKnee;
        public Transform flashlightMount;

        CharacterController m_Controller;
        bool m_PoseHeld;
        bool m_WalkingToClearing = true;
        float m_WalkPhase;

        void Awake() => m_Controller = GetComponent<CharacterController>();

        public void SetDeterministicPose(Vector3 worldPos, Quaternion worldRotation, float walkPhaseRadians)
        {
            m_PoseHeld = true;
            m_WalkPhase = walkPhaseRadians;
            var controller = GetComponent<CharacterController>();
            bool wasEnabled = controller.enabled;
            controller.enabled = false;
            worldPos.y = floorY;
            transform.SetPositionAndRotation(worldPos, worldRotation);
            PoseLimbs(walkPhaseRadians);
            controller.enabled = wasEnabled;
            Physics.SyncTransforms();
        }

        public void ResumeWalking() => m_PoseHeld = false;

        void Update()
        {
            if (m_PoseHeld || !m_Controller.enabled)
                return;

            float deltaTime = Time.deltaTime;
            Vector3 displacement = autoReplay ? ReplayDisplacement(deltaTime) : KeyboardDirection() * (walkSpeed * deltaTime);
            if (displacement.sqrMagnitude > 0f)
            {
                Quaternion facing = Quaternion.LookRotation(displacement);
                transform.rotation = Quaternion.RotateTowards(transform.rotation, facing, 360f * deltaTime);
                if (autoReplay && Quaternion.Angle(transform.rotation, facing) > 40f)
                    displacement = Vector3.zero;
            }

            Vector3 before = transform.position;
            m_Controller.Move(displacement + Vector3.down * (2f * deltaTime));
            float distance = Vector3.ProjectOnPlane(transform.position - before, Vector3.up).magnitude;
            if (distance > 0.0001f)
            {
                m_WalkPhase = Mathf.Repeat(m_WalkPhase + distance * 9f, 2f * Mathf.PI);
                PoseLimbs(m_WalkPhase);
            }
            else
            {
                PoseLimbs(0f, 0f);
            }
        }

        Vector3 ReplayDisplacement(float deltaTime)
        {
            if (!canopyAnchor || !clearingAnchor)
                return Vector3.zero;

            Transform target = m_WalkingToClearing ? clearingAnchor : canopyAnchor;
            Vector3 offset = Vector3.ProjectOnPlane(target.position - transform.position, Vector3.up);
            if (offset.sqrMagnitude < 0.01f)
            {
                m_WalkingToClearing = !m_WalkingToClearing;
                target = m_WalkingToClearing ? clearingAnchor : canopyAnchor;
                offset = Vector3.ProjectOnPlane(target.position - transform.position, Vector3.up);
            }

            return Vector3.ClampMagnitude(offset, walkSpeed * deltaTime);
        }

        Vector3 KeyboardDirection()
        {
#if ENABLE_LEGACY_INPUT_MANAGER
            int side = (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow) ? 1 : 0)
                - (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow) ? 1 : 0);
            int forward = (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow) ? 1 : 0)
                - (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow) ? 1 : 0);

            var view = demoCamera ? demoCamera : Camera.main;
            Vector3 viewForward = view ? Vector3.ProjectOnPlane(view.transform.forward, Vector3.up).normalized : Vector3.forward;
            if (viewForward.sqrMagnitude < 0.01f)
                viewForward = view ? Vector3.Cross(view.transform.right, Vector3.up).normalized : Vector3.forward;
            Vector3 viewRight = Vector3.Cross(Vector3.up, viewForward);
            return Vector3.ClampMagnitude(viewForward * forward + viewRight * side, 1f);
#else
            return Vector3.zero;
#endif
        }

        void PoseLimbs(float phase, float weight = 1f)
        {
            float swing = Mathf.Sin(phase) * weight;
            SetPitch(leftShoulder, 28f * swing);
            SetPitch(rightShoulder, -28f * swing);
            SetPitch(leftElbow, -8f * weight - 22f * Mathf.Max(swing, 0f));
            SetPitch(rightElbow, -8f * weight - 22f * Mathf.Max(-swing, 0f));
            SetPitch(leftHip, -24f * swing);
            SetPitch(rightHip, 24f * swing);
            SetPitch(leftKnee, 32f * Mathf.Max(swing, 0f));
            SetPitch(rightKnee, 32f * Mathf.Max(-swing, 0f));
            SetPitch(torso, 4f * weight);
            SetPitch(head, -3f * weight);
        }

        static void SetPitch(Transform pivot, float degrees)
        {
            if (pivot)
                pivot.localRotation = Quaternion.Euler(degrees, 0f, 0f);
        }

        public static HybridDemoWalker BuildArticulatedCharacter(Transform parent, Material characterMaterial, out Transform flashlightMount)
        {
            var root = CreatePivot("Demo Character", parent, Vector3.zero);
            var walker = root.gameObject.AddComponent<HybridDemoWalker>();
            var controller = root.GetComponent<CharacterController>();
            controller.height = 1.8f;
            controller.radius = 0.27f;
            controller.center = Vector3.up * 0.9f;
            controller.stepOffset = 0.12f;
            controller.minMoveDistance = 0f;

            walker.torso = CreatePivot("Torso", root, Vector3.up * 0.88f);
            walker.head = CreatePivot("Head", walker.torso, Vector3.up * 0.64f);
            AddCapsule(walker.torso, "Body", Vector3.up * 0.3f, new Vector3(0.48f, 0.31f, 0.28f), characterMaterial);
            AddCapsule(walker.head, "Head Mesh", Vector3.up * 0.10f, new Vector3(0.25f, 0.15f, 0.24f), characterMaterial);

            walker.leftShoulder = CreatePivot("Left Shoulder", walker.torso, new Vector3(-0.285f, 0.49f, 0f));
            walker.rightShoulder = CreatePivot("Right Shoulder", walker.torso, new Vector3(0.285f, 0.49f, 0f));
            walker.leftElbow = AddLimb(walker.leftShoulder, "Left Elbow", 0.30f, 0.15f, 0.26f, 0.12f, characterMaterial);
            walker.rightElbow = AddLimb(walker.rightShoulder, "Right Elbow", 0.30f, 0.15f, 0.26f, 0.12f, characterMaterial);

            walker.leftHip = CreatePivot("Left Hip", root, new Vector3(-0.13f, 0.88f, 0f));
            walker.rightHip = CreatePivot("Right Hip", root, new Vector3(0.13f, 0.88f, 0f));
            walker.leftKnee = AddLimb(walker.leftHip, "Left Knee", 0.44f, 0.20f, 0.44f, 0.16f, characterMaterial);
            walker.rightKnee = AddLimb(walker.rightHip, "Right Knee", 0.44f, 0.20f, 0.44f, 0.16f, characterMaterial);

            walker.flashlightMount = CreatePivot("Flashlight Mount", walker.rightShoulder, new Vector3(0.10f, 0.04f, 0.12f));
            walker.flashlightMount.localRotation = Quaternion.Euler(12f, 0f, 0f);
            flashlightMount = walker.flashlightMount;
            return walker;
        }

        static Transform AddLimb(Transform upper, string jointName, float upperLength, float upperWidth,
            float lowerLength, float lowerWidth, Material material)
        {
            AddCapsule(upper, "Upper Limb", Vector3.down * (upperLength * 0.5f),
                new Vector3(upperWidth, upperLength * 0.5f, upperWidth), material);
            Transform joint = CreatePivot(jointName, upper, Vector3.down * upperLength);
            AddCapsule(joint, "Lower Limb", Vector3.down * (lowerLength * 0.5f),
                new Vector3(lowerWidth, lowerLength * 0.5f, lowerWidth), material);
            return joint;
        }

        static Transform CreatePivot(string name, Transform parent, Vector3 localPosition)
        {
            Transform pivot = new GameObject(name).transform;
            pivot.SetParent(parent, false);
            pivot.localPosition = localPosition;
            return pivot;
        }

        static void AddCapsule(Transform parent, string name, Vector3 localPosition, Vector3 scale, Material material)
        {
            var capsule = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            capsule.name = name;
            capsule.transform.SetParent(parent, false);
            capsule.transform.localPosition = localPosition;
            capsule.transform.localScale = scale;
            var collider = capsule.GetComponent<Collider>();
            collider.enabled = false;
            if (Application.isPlaying)
                Destroy(collider);
            else
                DestroyImmediate(collider);

            capsule.GetComponent<MeshRenderer>().sharedMaterial = material;
        }
    }
}
