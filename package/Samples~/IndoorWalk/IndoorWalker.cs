// SPDX-License-Identifier: MIT
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace GaussianSplatting.IndoorWalk
{
    [RequireComponent(typeof(CharacterController))]
    public sealed class IndoorWalker : MonoBehaviour
    {
        public Animator actor;
        public AnimationClip idle, walk;
        public Camera view;
        [Min(0.1f)] public float speed = 1.35f;
        [Tooltip("Travel in metres per walk cycle. Zero uses the clip's root motion.")]
        [Min(0f)] public float stride;
        public LayerMask floorLayers = 1;
        public LayerMask cameraObstacles = 1;
        [Tooltip("Left heel, left forefoot, right heel, right forefoot.")]
        public Transform[] soles;

        CharacterController body;
        PlayableGraph graph;
        AnimationMixerPlayable mixer;
        AnimationClipPlayable walking;
        Vector3 spawn, rest;
        readonly Vector3?[] planted = new Vector3?[2];
        readonly float[] clearance = new float[4];
        readonly Collider[] nearby = new Collider[16];
        Quaternion facing;
        float yaw, initialYaw, fall, blend, distance, cycle, initialNear;

        void Start()
        {
            body = GetComponent<CharacterController>();
            if (!actor || !actor.avatar || !actor.isHuman || !actor.avatar.isValid || !actor.hasTransformHierarchy ||
                actor.transform.parent != transform || speed <= 0f ||
                !idle || !walk || !idle.humanMotion || !walk.humanMotion || !view || !walk.isLooping || !idle.isLooping ||
                (stride <= 0f && walk.averageSpeed.sqrMagnitude < 0.001f))
            {
                Debug.LogError("Indoor Walk needs a Humanoid child, looping idle and walk clips, and a camera. Set Stride for in-place clips.", this);
                enabled = false;
                return;
            }
            initialNear = view.nearClipPlane;
            spawn = transform.position;
            if (!Physics.Raycast(spawn + Vector3.up * body.stepOffset, Vector3.down, body.height,
                floorLayers, QueryTriggerInteraction.Ignore))
            {
                Debug.LogError("No walkable floor under Indoor Walker. Align a non-trigger collider with the scan and include its layer in Floor Layers.", this);
                enabled = false;
                return;
            }
            rest = actor.transform.localPosition;
            facing = actor.transform.localRotation;
            cycle = stride > 0 ? stride : walk.averageSpeed.magnitude * walk.length * actor.humanScale * actor.transform.lossyScale.y;
            initialYaw = yaw = view.transform.eulerAngles.y;
            actor.applyRootMotion = false;
            actor.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            graph = PlayableGraph.Create("Indoor Walk");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            mixer = AnimationMixerPlayable.Create(graph, 2);
            var standing = AnimationClipPlayable.Create(graph, idle);
            walking = AnimationClipPlayable.Create(graph, walk);
            standing.SetApplyFootIK(true);
            walking.SetApplyFootIK(true);
            mixer.ConnectInput(0, standing, 0, 1f);
            mixer.ConnectInput(1, walking, 0);
            AnimationPlayableOutput.Create(graph, "Humanoid", actor).SetSourcePlayable(mixer);
            graph.Play();
        }

        void OnDisable()
        {
            if (view && initialNear > 0) view.nearClipPlane = initialNear;
        }

        void OnDestroy()
        {
            if (graph.IsValid()) graph.Destroy();
        }

        public void ResetWalk()
        {
            body.enabled = false;
            transform.position = spawn;
            body.enabled = true;
            body.Move(Vector3.down * body.stepOffset);
            actor.transform.SetLocalPositionAndRotation(rest, facing);
            yaw = initialYaw;
            fall = blend = distance = 0f;
            planted[0] = planted[1] = null;
            EvaluatePose(0f, 0f);
        }

        void Update()
        {
            float dt = Mathf.Min(Time.deltaTime, 0.08f);
            if (dt <= 0f) return;
            Vector2 input = default;
            float turn = 0;
#if ENABLE_INPUT_SYSTEM
            var k = Keyboard.current;
            if (k != null)
            {
                if (k.rKey.wasPressedThisFrame) ResetWalk();
                if (k.wKey.isPressed || k.upArrowKey.isPressed) input.y++;
                if (k.sKey.isPressed || k.downArrowKey.isPressed) input.y--;
                if (k.aKey.isPressed || k.leftArrowKey.isPressed) input.x--;
                if (k.dKey.isPressed || k.rightArrowKey.isPressed) input.x++;
                if (k.eKey.isPressed) turn++;
                if (k.qKey.isPressed) turn--;
            }
            if (Mouse.current != null && Mouse.current.rightButton.isPressed)
                yaw += Mouse.current.delta.ReadValue().x * 0.18f;
#elif ENABLE_LEGACY_INPUT_MANAGER
            if (Input.GetKeyDown(KeyCode.R)) ResetWalk();
            input = new Vector2(Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical"));
            if (Input.GetKey(KeyCode.E)) turn++;
            if (Input.GetKey(KeyCode.Q)) turn--;
            if (Input.GetMouseButton(1)) yaw += Input.GetAxis("Mouse X") * 3f;
#endif
            yaw += turn * 100f * dt;
            var direction = Quaternion.Euler(0, yaw, 0) * new Vector3(input.x, 0, input.y).normalized;
            var model = actor.transform;
            var previousRotation = model.rotation;
            if (direction.sqrMagnitude > 0f)
            {
                model.rotation = Quaternion.RotateTowards(model.rotation, Quaternion.LookRotation(direction), 540f * dt);
                direction *= Mathf.Clamp01(Vector3.Dot(model.forward, direction));
            }
            var before = transform.position;
            fall = body.isGrounded ? -2f : fall + Physics.gravity.y * dt;
            var collision = body.Move((direction * speed + Vector3.up * fall) * dt);
            var delta = transform.position - before;
            delta.y = 0;
            float moved = delta.magnitude;
            float velocity = moved / dt;
            if ((collision & CollisionFlags.Sides) != 0 && velocity > 0.15f)
                model.rotation = Quaternion.RotateTowards(previousRotation, Quaternion.LookRotation(delta), 540f * dt);
            float target = Mathf.InverseLerp(0.05f, 0.55f * speed, velocity);
            blend = Mathf.MoveTowards(blend, target, 8f * dt);
            EvaluatePose(velocity, dt);
        }

        void EvaluatePose(float velocity, float dt)
        {
            if (blend == 0f) walking.SetTime(0);
            mixer.SetInputWeight(0, 1f - blend);
            mixer.SetInputWeight(1, blend);
            walking.SetSpeed(velocity * walk.length / Mathf.Max(0.1f, cycle));
            var model = actor.transform;
            model.localPosition = rest;
            graph.Evaluate(dt);
            if (!body.isGrounded || soles == null || soles.Length != 4)
            {
                planted[0] = planted[1] = null;
                return;
            }
            for (int i = 0; i < soles.Length; i++)
            {
                var sole = soles[i];
                clearance[i] = sole && Physics.Raycast(sole.position + Vector3.up * 0.2f, Vector3.down,
                    out var hit, 0.45f, floorLayers, QueryTriggerInteraction.Ignore)
                    ? sole.position.y - hit.point.y : float.PositiveInfinity;
            }
            float gap = Mathf.Min(clearance);
            Plant(0, gap, HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot);
            Plant(1, gap, HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot);
            gap = Mathf.Min(clearance);
            if (gap < 0.1f) model.position -= Vector3.up * Mathf.Max(gap, -0.1f);
        }

        void Plant(int side, float gap, HumanBodyBones thigh, HumanBodyBones shin, HumanBodyBones foot)
        {
            int i = side * 2;
            float lift = Mathf.Max(clearance[i], clearance[i + 1]) - gap;
            if (gap >= 0.1f || lift > 0.04f || blend < 0.99f)
            {
                planted[side] = null;
                return;
            }
            Vector3 center = (soles[i].position + soles[i + 1].position) * 0.5f;
            if (planted[side] == null && lift <= 0.013f) planted[side] = center;
            if (!planted[side].HasValue) return;
            Vector3 shift = Vector3.ProjectOnPlane(planted[side].Value - center, Vector3.up);
            if (shift.sqrMagnitude > 0.01f)
            {
                planted[side] = null;
                return;
            }
            // Bend in the animated knee plane and keep the shoe rotation through toe-off.
            var hip = actor.GetBoneTransform(thigh);
            var knee = actor.GetBoneTransform(shin);
            var ankle = actor.GetBoneTransform(foot);
            var rotation = ankle.rotation;
            Vector3 target = ankle.position + shift * Mathf.InverseLerp(0.04f, 0.013f, lift);
            var upper = knee.position - hip.position;
            var lower = ankle.position - knee.position;
            var axis = target - hip.position;
            float length = Mathf.Clamp(axis.magnitude, Mathf.Abs(upper.magnitude - lower.magnitude) + 0.0001f,
                upper.magnitude + lower.magnitude - 0.0001f);
            float along = (upper.sqrMagnitude - lower.sqrMagnitude + length * length) / (2f * length);
            var bend = Vector3.ProjectOnPlane(upper, ankle.position - hip.position);
            var next = axis.normalized * along + Vector3.ProjectOnPlane(bend, axis).normalized *
                Mathf.Sqrt(Mathf.Max(0f, upper.sqrMagnitude - along * along));
            hip.rotation = Quaternion.FromToRotation(upper, next) * hip.rotation;
            knee.rotation = Quaternion.FromToRotation(ankle.position - knee.position, target - knee.position) * knee.rotation;
            ankle.rotation = rotation;
            // Let the pelvis absorb any remaining height error when the leg reaches full extension.
            float residual = ankle.position.y - target.y;
            clearance[i] += residual;
            clearance[i + 1] += residual;
        }

        void LateUpdate()
        {
            var pivot = transform.position + Vector3.up * body.height;
            var back = Quaternion.Euler(0, yaw, 0) * Vector3.back;
            float reach = 1.55f * body.height, limit = reach;
            // Sweeps miss door jambs already overlapping the wide approach zone.
            const float radius = 0.18f, margin = 0.85f, skin = 0.04f;
            int count = Physics.OverlapBoxNonAlloc(pivot + back * (reach * 0.5f),
                new Vector3(margin, radius, reach * 0.5f + margin), nearby, Quaternion.LookRotation(back),
                cameraObstacles, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; ++i)
            {
                if (!(nearby[i] is BoxCollider box)) continue;
                // Fade out walls in front of the player so approaching a wall keeps the view behind them.
                Bounds bounds = box.bounds;
                float far = Vector3.Dot(bounds.center - pivot, back) +
                    Mathf.Abs(back.x) * bounds.extents.x + Mathf.Abs(back.z) * bounds.extents.z;
                float influence = Mathf.InverseLerp(-0.3f, 0.3f, far);
                // Check both ends of the sweep for corners crossing the camera during a turn.
                for (int end = 0; end <= 1; ++end)
                {
                    Vector3 obstacle = box.ClosestPoint(pivot + back * (reach * end)) - pivot;
                    float along = Mathf.Clamp(Vector3.Dot(obstacle, back), 0f, reach);
                    float side = (obstacle - back * along).magnitude;
                    float behind = Mathf.Max(0.05f, along - radius - skin);
                    float target = Mathf.SmoothStep(behind, reach, Mathf.InverseLerp(radius, margin, side));
                    limit = Mathf.Min(limit, Mathf.SmoothStep(reach, target, influence));
                }
            }
            // Ease the approach, but always respect the actual camera sweep below.
            if (distance > limit) limit = Mathf.MoveTowards(distance, limit, 5f * Time.deltaTime);
            if (Physics.SphereCast(pivot, radius, back, out var hit, limit, cameraObstacles,
                QueryTriggerInteraction.Ignore)) limit = Mathf.Max(0.05f, hit.distance - skin);
            distance = distance <= 0 ? limit : Mathf.Min(limit, distance + 4f * Time.deltaTime);
            float near = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.5f, 1.45f, distance / body.height));
            var position = pivot + back * distance;
            float rise = 0.54f * body.height * near;
            if (rise > 0f && Physics.SphereCast(position, radius, Vector3.up, out var roof, rise,
                cameraObstacles, QueryTriggerInteraction.Ignore)) rise = Mathf.Max(0f, roof.distance - 0.02f);
            view.transform.position = position + Vector3.up * rise;
            // Clip close wall splats when the boom contracts, but keep the animated head in view.
            float gap = Mathf.Sqrt(distance * distance + rise * rise) - body.radius;
            view.nearClipPlane = Mathf.Max(initialNear, Mathf.Min(gap, near * 0.38f * body.height));
            // Bisect the angles to the feet and head, including in tight corners.
            float look = distance + 0.12f * Mathf.Clamp01(1 - distance / 0.65f);
            float pitch = 0.5f * (Mathf.Atan2(rise + body.height, look) + Mathf.Atan2(rise, look));
            view.transform.rotation = Quaternion.Euler(pitch * Mathf.Rad2Deg, yaw, 0);
        }
    }
}
