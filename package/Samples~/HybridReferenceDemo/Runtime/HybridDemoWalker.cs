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

        // Optional on previously imported rigs. Unassigned feet keep the original swing animation.
        public Transform leftFoot, rightFoot;
        public Collider walkSurface;

        const float StepLength = 0.46f, Thigh = 0.44f, Shin = 0.375f, Ankle = 0.065f;

        // World-space support point and heading from the most recent heel strike.
        struct Plant
        {
            public Vector3 position, forward;
            public Vector3 landing, landingForward;
            public float phase, stride;
        }

        Plant m_LeftPlant, m_RightPlant;
        float m_Stride;
        bool HasFeet => leftFoot && rightFoot && walkSurface;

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

        public void ResumeWalking()
        {
            m_PoseHeld = false;
            m_Stride = 1f;
            m_LeftPlant = m_RightPlant = default;
        }

        void Update()
        {
            if (m_PoseHeld || !m_Controller.enabled)
                return;

            float deltaTime = Time.deltaTime;
            if (deltaTime <= 0f) return;
            bool hasFeet = HasFeet;
            float turn = 0f;
            Vector3 displacement = autoReplay ? ReplayDisplacement(deltaTime) : KeyboardDirection() * (walkSpeed * deltaTime);
            if (displacement.sqrMagnitude > 0f)
            {
                Quaternion facing = Quaternion.LookRotation(displacement);
                float turnLimit = (hasFeet ? 260f : 360f) * deltaTime;
                // Measuring two nearly identical quaternions loses small turns at high update rates.
                if (hasFeet) turn = Mathf.Min(Quaternion.Angle(transform.rotation, facing), turnLimit);
                transform.rotation = Quaternion.RotateTowards(transform.rotation, facing, turnLimit);
                if ((autoReplay || hasFeet) && Quaternion.Angle(transform.rotation, facing) > (hasFeet ? 1f : 40f))
                    displacement = Vector3.zero;
            }

            Vector3 before = transform.position;
            m_Controller.Move(displacement + Vector3.down * (2f * deltaTime));
            float distance = Vector3.ProjectOnPlane(transform.position - before, Vector3.up).magnitude;
            if (hasFeet)
            {
                float target = Mathf.Clamp01(distance / Mathf.Max(1e-6f, deltaTime * walkSpeed));
                m_Stride = Mathf.MoveTowards(m_Stride, target, 7f * deltaTime);
                // After an in-place turn the support foot starts underneath the hip, not half a step ahead.
                var support = m_WalkPhase < Mathf.PI ? m_LeftPlant : m_RightPlant;
                float step = support.forward == Vector3.zero ? StepLength : StepLength * (0.5f + 0.5f * support.stride);
                m_WalkPhase = Mathf.Repeat(m_WalkPhase + Mathf.PI * distance / step +
                    turn * Mathf.Deg2Rad * 4f, 2f * Mathf.PI);
                PoseLimbs(m_WalkPhase, Mathf.Max(m_Stride, turn > 0f ? 0.55f : 0f));
            }
            else if (distance > 0.0001f)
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
            bool grounded = HasFeet;
            float swing = (grounded ? Mathf.Cos(phase) : Mathf.Sin(phase)) * weight;
            SetPitch(leftShoulder, 28f * swing);
            SetPitch(rightShoulder, -28f * swing);
            SetPitch(leftElbow, -8f * weight - 22f * Mathf.Max(swing, 0f));
            SetPitch(rightElbow, -8f * weight - 22f * Mathf.Max(-swing, 0f));
            if (grounded)
            {
                var left = FootTarget(leftHip, phase, weight, ref m_LeftPlant);
                var right = FootTarget(rightHip, phase + Mathf.PI, weight, ref m_RightPlant);
                // Lower the pelvis at double support and when pivoting around a planted foot.
                float height = Mathf.Min(Reach(leftHip, left), Reach(rightHip, right));
                // Release a bent knee gradually when its foot lifts, without delaying a required drop.
                if (!m_PoseHeld) height = Mathf.Min(height, torso.localPosition.y + 0.4f * Time.deltaTime);
                float bounce = 0.865f - 0.04f * swing * swing;
                var hips = Vector3.up * Mathf.Clamp(height, 0.77f, bounce);
                torso.localPosition = hips;
                leftHip.localPosition = hips + Vector3.left * 0.13f;
                rightHip.localPosition = hips + Vector3.right * 0.13f;
                SolveLeg(leftHip, leftKnee, leftFoot, left);
                SolveLeg(rightHip, rightKnee, rightFoot, right);
            }
            else
            {
                SetPitch(leftHip, -24f * swing);
                SetPitch(rightHip, 24f * swing);
                SetPitch(leftKnee, 32f * Mathf.Max(swing, 0f));
                SetPitch(rightKnee, 32f * Mathf.Max(-swing, 0f));
            }
            SetPitch(torso, 4f * weight);
            SetPitch(head, -3f * weight);
        }

        float Reach(Transform hip, Pose ankle)
        {
            const float length = Thigh + Shin - 0.003f;
            Vector3 target = transform.InverseTransformPoint(ankle.position);
            float x = target.x - hip.localPosition.x;
            return target.y + Mathf.Sqrt(Mathf.Max(0f, length * length - x * x - target.z * target.z));
        }

        Pose FootTarget(Transform hip, float phase, float weight, ref Plant plant)
        {
            float step = Mathf.Repeat(phase / Mathf.PI, 2f);
            float swing = Mathf.Max(0f, step - 1f);
            float lift = Mathf.Sin(swing * Mathf.PI);
            lift *= lift * weight;
            float length = StepLength * (m_PoseHeld ? 1f : m_Stride);
            var start = hip.position + transform.forward * ((0.5f - step) * length);
            var heading = transform.forward;
            // Keep the last footprint fixed in world space, including during a turn.
            float blend = Mathf.SmoothStep(0f, 1f, swing);
            if (m_PoseHeld)
                start += heading * (2f * length * blend);
            else
            {
                // Widen the stance and turn the toes out as forward travel gives way to a pivot.
                float side = (hip == leftHip ? -1f : 1f) * (1f - m_Stride);
                start += transform.right * (0.04f * side);
                heading = Quaternion.Euler(0f, 15f * side, 0f) * heading;
                if (plant.forward == Vector3.zero || step < plant.phase)
                {
                    // Heel strike can fall between frames. Don't carry the rest of a turn into stance.
                    float t = plant.forward == Vector3.zero ? 0f : step / (2f + step - plant.phase);
                    plant.position = Vector3.Lerp(start, plant.landing, t);
                    plant.forward = Vector3.Slerp(heading, plant.landingForward, t);
                    plant.stride = m_Stride;
                }
                plant.phase = step;
                plant.landing = start + heading * (2f * length);
                plant.landingForward = heading;
                start = Vector3.Lerp(plant.position, plant.landing, blend);
                start.y = hip.position.y;
                heading = Vector3.Slerp(plant.forward, heading, blend);
            }
            bool grounded = walkSurface.Raycast(new Ray(start, Vector3.down), out var hit, 1.25f);
            Vector3 normal = grounded ? hit.normal : transform.up;
            Vector3 floor = grounded ? hit.point : start - transform.up * hip.localPosition.y;
            Vector3 ankle = floor + normal * (Ankle + 0.10f * lift);

            var forward = Vector3.ProjectOnPlane(heading, normal).normalized;
            float toePitch = 22f * lift * Mathf.Cos(swing * Mathf.PI);
            return new Pose(ankle, Quaternion.LookRotation(forward, normal) * Quaternion.Euler(toePitch, 0f, 0f));
        }

        void SolveLeg(Transform hip, Transform knee, Transform foot, Pose ankle)
        {
            Vector3 target = transform.InverseTransformVector(ankle.position - hip.position);
            float cosine = (target.sqrMagnitude - Thigh * Thigh - Shin * Shin) / (2f * Thigh * Shin);
            float bend = Mathf.Acos(Mathf.Clamp(cosine, -1f, 1f));
            float pitch = Mathf.Atan2(Shin * Mathf.Sin(bend), Thigh + Shin * Mathf.Cos(bend));
            hip.localRotation = Quaternion.FromToRotation(Vector3.down, target) * Quaternion.Euler(-pitch * Mathf.Rad2Deg, 0f, 0f);
            SetPitch(knee, bend * Mathf.Rad2Deg);
            foot.SetPositionAndRotation(knee.TransformPoint(Vector3.down * Shin) + ankle.forward * 0.07f, ankle.rotation);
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
            controller.skinWidth = 0.02f;
            controller.center = Vector3.up * (controller.height * 0.5f + controller.skinWidth);
            controller.stepOffset = 0.12f;
            controller.minMoveDistance = 0f;

            walker.torso = CreatePivot("Torso", root, Vector3.up * 0.88f);
            walker.head = CreatePivot("Head", walker.torso, Vector3.up * 0.64f);
            AddPart(walker.torso, "Body", Vector3.up * 0.3f, new Vector3(0.48f, 0.36f, 0.28f), characterMaterial);
            AddPart(walker.head, "Head Mesh", Vector3.up * 0.10f, new Vector3(0.25f, 0.15f, 0.24f), characterMaterial);

            walker.leftShoulder = CreatePivot("Left Shoulder", walker.torso, new Vector3(-0.285f, 0.49f, 0f));
            walker.rightShoulder = CreatePivot("Right Shoulder", walker.torso, new Vector3(0.285f, 0.49f, 0f));
            walker.leftElbow = AddLimb(walker.leftShoulder, "Left Elbow", 0.30f, 0.15f, 0.26f, 0.12f, characterMaterial);
            walker.rightElbow = AddLimb(walker.rightShoulder, "Right Elbow", 0.30f, 0.15f, 0.26f, 0.12f, characterMaterial);

            walker.leftHip = CreatePivot("Left Hip", root, new Vector3(-0.13f, 0.88f, 0f));
            walker.rightHip = CreatePivot("Right Hip", root, new Vector3(0.13f, 0.88f, 0f));
            walker.leftKnee = AddLimb(walker.leftHip, "Left Knee", Thigh, 0.20f, 0.405f, 0.16f, characterMaterial);
            walker.rightKnee = AddLimb(walker.rightHip, "Right Knee", Thigh, 0.20f, 0.405f, 0.16f, characterMaterial);

            walker.leftFoot = AddFoot(walker.leftKnee, characterMaterial);
            walker.rightFoot = AddFoot(walker.rightKnee, characterMaterial);

            walker.flashlightMount = CreatePivot("Flashlight Mount", walker.rightShoulder, new Vector3(0.10f, 0.04f, 0.12f));
            walker.flashlightMount.localRotation = Quaternion.Euler(12f, 0f, 0f);
            flashlightMount = walker.flashlightMount;
            return walker;
        }

        static Transform AddLimb(Transform upper, string jointName, float upperLength, float upperWidth,
            float lowerLength, float lowerWidth, Material material)
        {
            AddPart(upper, "Upper Limb", Vector3.down * (upperLength * 0.5f),
                new Vector3(upperWidth, upperLength * 0.5f + 0.025f, upperWidth), material);
            Transform joint = CreatePivot(jointName, upper, Vector3.down * upperLength);
            AddPart(joint, "Lower Limb", Vector3.down * (lowerLength * 0.5f),
                new Vector3(lowerWidth, lowerLength * 0.5f + 0.015f, lowerWidth), material);
            return joint;
        }

        static Transform CreatePivot(string name, Transform parent, Vector3 localPosition)
        {
            Transform pivot = new GameObject(name).transform;
            pivot.SetParent(parent, false);
            pivot.localPosition = localPosition;
            return pivot;
        }

        static Transform AddFoot(Transform knee, Material material) =>
            AddPart(knee, "Foot", new Vector3(0f, -Shin, 0.07f), new Vector3(0.17f, 2f * Ankle, 0.33f),
                material, PrimitiveType.Sphere);

        static Transform AddPart(Transform parent, string name, Vector3 localPosition, Vector3 scale,
            Material material, PrimitiveType type = PrimitiveType.Capsule)
        {
            var part = GameObject.CreatePrimitive(type);
            part.name = name;
            part.transform.SetParent(parent, false);
            part.transform.localPosition = localPosition;
            part.transform.localScale = scale;
            var collider = part.GetComponent<Collider>();
            collider.enabled = false;
            if (Application.isPlaying)
                Destroy(collider);
            else
                DestroyImmediate(collider);

            part.GetComponent<MeshRenderer>().sharedMaterial = material;
            return part.transform;
        }
    }
}
