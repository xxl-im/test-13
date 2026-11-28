using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Plays MediaPipe JSON animation data on the rigged model.
/// Attach to the model root (e.g. test-13(1)), set rigRoot to the metarig transform.
/// </summary>
public class MediaPipeAnimationPlayer : MonoBehaviour
{
    [Header("References")]
    [Tooltip("The root transform of the bone hierarchy (e.g. metarig)")]
    public Transform rigRoot;

    [Header("Playback")]
    public bool loop = true;
    public bool applyRotations = true;
    public bool applyPositions = false;
    [Range(0.1f, 3f)]
    public float playbackSpeed = 1.0f;
    public bool interpolateFrames = true;

    public enum RigInput { Auto, JointPoints, Original }
    [Tooltip("Auto detects upper-body point clips like the supplied samples. JointPoints drives rotations only. Original uses the previous JSON player.")]
    public RigInput rigInput = RigInput.Auto;
    [Tooltip("For nearly straight source arms, preserve the rig's neutral elbow crease. 0 restores the original solve.")]
    [Range(0f, 1f)] public float elbowStability = 1f;

    [Header("Debug")]
    public bool debugLog = false;

    // Serialized state — survives Play Mode transitions
    [SerializeField] private string _jsonText;
    [SerializeField] private bool _wasPlaying;
    [SerializeField] private float _serializedFrameTime;

    // Loaded data (rebuilt from _jsonText in OnEnable)
    public MediaPipeAnimData Data { get; private set; }
    public MediaPipeFormat Format { get; private set; }
    public bool IsLoaded { get; private set; }
    public bool IsPlaying { get; private set; }

    // Current playback state
    public float CurrentFrameTime { get; private set; }

    // Internal lookups
    private Dictionary<string, Transform> _boneMap;
    private Dictionary<string, int> _blendshapeIndices;
    private SkinnedMeshRenderer _smr;

    // Initial bone states (for restoration on stop)
    private struct BoneState
    {
        public Vector3 localPos;
        public Quaternion localRot;
    }
    private Dictionary<Transform, BoneState> _initialStates;
    private Dictionary<int, float> _initialBlendshapeWeights;

    // Per-frame bone lookup: frame index -> (bone_name -> bone_pose)
    private List<Dictionary<string, MediaPipeBonePose>> _frameLookups;

    private MediaPipePointRig _pointRig;
    private bool _autoPoints;
    private bool _usedPoints;
    [Serializable]
    private struct SavedBone { public Transform bone; public Vector3 pos; public Quaternion rot; }
    [SerializeField, HideInInspector] private SavedBone[] _previewRest;
    [SerializeField, HideInInspector] private bool _poseApplied;

    void OnEnable()
    {
        // Reload animation data after Play Mode transition (non-serialized fields are reset)
        if (!IsLoaded && !string.IsNullOrEmpty(_jsonText))
        {
            ReloadFromSerialized();
        }
    }

    private void ReloadFromSerialized()
    {
        Data = JsonUtility.FromJson<MediaPipeAnimData>(_jsonText);
        if (Data == null || Data.frames == null || Data.frames.Count == 0)
        {
            IsLoaded = false;
            return;
        }

        Format = MediaPipeBoneMapping.DetectFormat(Data);
        RecoverRestPose();
        BuildBoneMap();
        BuildBlendshapeLookup();
        BuildFrameLookups();
        StoreInitialStates();
        PreparePointRig();

        CurrentFrameTime = Mathf.Clamp(_serializedFrameTime, 0, Data.frames.Count - 1);
        IsLoaded = true;

        if (_wasPlaying)
        {
            IsPlaying = true;
            Debug.Log($"[MediaPipePlayer] Resumed playback: {Data.sample_id} at frame {CurrentFrameTime:F1}");
        }
        else
        {
            ApplyFrame(CurrentFrameTime);
            Debug.Log($"[MediaPipePlayer] Reloaded: {Data.sample_id} | Frames: {Data.total_frames} | Format: {Format}");
        }
    }

    /// <summary>
    /// Load animation from JSON text.
    /// </summary>
    public void LoadAnimation(string jsonText)
    {
        RecoverRestPose();
        IsPlaying = false;
        _jsonText = jsonText;
        _wasPlaying = false;
        _serializedFrameTime = 0f;

        Data = JsonUtility.FromJson<MediaPipeAnimData>(jsonText);
        if (Data == null || Data.frames == null || Data.frames.Count == 0)
        {
            Debug.LogError("[MediaPipePlayer] Failed to parse JSON or no frames found.");
            IsLoaded = false;
            return;
        }

        Format = MediaPipeBoneMapping.DetectFormat(Data);
        Debug.Log($"[MediaPipePlayer] Loaded: {Data.sample_id} | FPS: {Data.fps} | Frames: {Data.total_frames} | Format: {Format}");

        BuildBoneMap();
        BuildBlendshapeLookup();
        BuildFrameLookups();
        StoreInitialStates();
        PreparePointRig();

        CurrentFrameTime = 0f;
        IsLoaded = true;
    }

    /// <summary>
    /// Load animation from a TextAsset.
    /// </summary>
    public void LoadAnimation(TextAsset jsonAsset)
    {
        if (jsonAsset == null)
        {
            Debug.LogError("[MediaPipePlayer] JSON TextAsset is null.");
            return;
        }
        LoadAnimation(jsonAsset.text);
    }

    public void Play()
    {
        if (!IsLoaded)
        {
            Debug.LogWarning("[MediaPipePlayer] No animation loaded.");
            return;
        }
        IsPlaying = true;
        _wasPlaying = true;
    }

    public void Pause()
    {
        IsPlaying = false;
        _wasPlaying = false;
        _serializedFrameTime = CurrentFrameTime;
    }

    public void Stop()
    {
        IsPlaying = false;
        _wasPlaying = false;
        CurrentFrameTime = 0f;
        _serializedFrameTime = 0f;
        RestoreInitialStates();
        _poseApplied = false;
    }

    public void SetFrame(int frameIndex)
    {
        if (!IsLoaded) return;
        CurrentFrameTime = Mathf.Clamp(frameIndex, 0, Data.frames.Count - 1);
        _serializedFrameTime = CurrentFrameTime;
        ApplyFrame(CurrentFrameTime);
    }

    public float GetProgress()
    {
        if (!IsLoaded || Data.frames.Count <= 1) return 0f;
        return CurrentFrameTime / (Data.frames.Count - 1);
    }

    void Update()
    {
        if (!IsPlaying || !IsLoaded) return;
        AdvanceAndApply(Time.deltaTime);
    }

    /// <summary>
    /// Manual update for Edit Mode playback (called by editor window).
    /// </summary>
    public void ManualUpdate(float deltaTime)
    {
        if (!IsPlaying || !IsLoaded) return;
        AdvanceAndApply(deltaTime);
    }

    private void AdvanceAndApply(float deltaTime)
    {
        CurrentFrameTime += deltaTime * Data.fps * playbackSpeed;

        int count = Data.frames.Count;
        if (loop)
        {
            CurrentFrameTime = Mathf.Repeat(CurrentFrameTime, count);
        }
        else if (CurrentFrameTime >= count - 1)
        {
            CurrentFrameTime = count - 1;
            IsPlaying = false;
            _wasPlaying = false;
        }

        _serializedFrameTime = CurrentFrameTime;
        ApplyFrame(CurrentFrameTime);
    }

    private void ApplyFrame(float frameTime)
    {
        if (Data?.frames == null || Data.frames.Count == 0) return;

        int frameIdx = Mathf.FloorToInt(frameTime);
        int nextIdx = Mathf.Min(frameIdx + 1, Data.frames.Count - 1);
        float t = frameTime - frameIdx;

        if (!interpolateFrames || frameIdx == nextIdx)
        {
            t = 0;
            ApplyFrameBones(frameIdx, 0, frameIdx);
        }
        else
        {
            ApplyFrameBones(frameIdx, t, nextIdx);
        }

        ApplyBlendshapes(frameIdx, t, nextIdx);
    }

    private void ApplyFrameBones(int frameIdx, float t, int nextIdx)
    {
        var frameLookup = _frameLookups[frameIdx];
        var nextLookup = _frameLookups[nextIdx];

        bool points = _pointRig != null &&
            (rigInput == RigInput.JointPoints || (rigInput == RigInput.Auto && _autoPoints));
        if (_poseApplied && points != _usedPoints)
            RestoreInitialStates();
        _usedPoints = points;
        _poseApplied = true;
        if (points)
        {
            if (applyRotations) _pointRig.Apply(frameLookup, nextLookup, t, elbowStability);
            return;
        }
        // Explicit point mode must never fall through to position assignment on an unbound rig.
        if (rigInput == RigInput.JointPoints || (rigInput == RigInput.Auto && _autoPoints)) return;

        foreach (var kvp in frameLookup)
        {
            string boneName = kvp.Key;
            var pose = kvp.Value;

            if (string.IsNullOrEmpty(boneName)) continue;

            string modelBoneName = MediaPipeBoneMapping.MapBoneName(boneName, Format);
            if (modelBoneName == null) continue; // Skip unmapped bones

            if (!_boneMap.TryGetValue(modelBoneName, out var bone))
            {
                if (debugLog)
                    Debug.LogWarning($"[MediaPipePlayer] Bone not found: {modelBoneName} (from {boneName})");
                continue;
            }

            // Apply rotation
            if (applyRotations && pose.HasRotation)
            {
                Quaternion rot = GetRotation(pose);
                if (interpolateFrames && t > 0 && nextLookup.TryGetValue(boneName, out var nextPose) && nextPose.HasRotation)
                {
                    Quaternion nextRot = GetRotation(nextPose);
                    bone.localRotation = Quaternion.Slerp(rot, nextRot, t);
                }
                else
                {
                    bone.localRotation = rot;
                }
            }

            // Apply position
            if (applyPositions && pose.HasPosition)
            {
                Vector3 pos = GetPosition(pose);
                if (interpolateFrames && t > 0 && nextLookup.TryGetValue(boneName, out var nextPose) && nextPose.HasPosition)
                {
                    Vector3 nextPos = GetPosition(nextPose);
                    bone.localPosition = Vector3.Lerp(pos, nextPos, t);
                }
                else
                {
                    bone.localPosition = pos;
                }
            }
        }
    }

    private void ApplyBlendshapes(int frameIdx, float t, int nextIdx)
    {
        if (_smr == null || _smr.sharedMesh == null) return;

        var frame = Data.frames[frameIdx];
        if (frame.blendshapes == null || frame.blendshapes.Count == 0) return;

        var nextFrame = Data.frames[nextIdx];

        foreach (var bs in frame.blendshapes)
        {
            string modelBsName = MediaPipeBoneMapping.MapBlendshapeName(bs.name);
            if (!_blendshapeIndices.TryGetValue(modelBsName, out int idx))
            {
                if (debugLog)
                    Debug.LogWarning($"[MediaPipePlayer] Blendshape not found: {modelBsName} (from {bs.name})");
                continue;
            }

            float weight = bs.weight;
            if (interpolateFrames && t > 0 && nextFrame?.blendshapes != null)
            {
                foreach (var nextBs in nextFrame.blendshapes)
                {
                    if (nextBs.name == bs.name)
                    {
                        weight = Mathf.Lerp(bs.weight, nextBs.weight, t);
                        break;
                    }
                }
            }
            _smr.SetBlendShapeWeight(idx, weight);
        }
    }

    /// <summary>
    /// Extract rotation quaternion from bone pose, handling both formats.
    /// Format 1 (Unity): local_rotation [x, y, z, w]
    /// Format 2 (Blender): rotation_quaternion [w, x, y, z] or rotation_euler [x, y, z] radians
    /// </summary>
    private Quaternion GetRotation(MediaPipeBonePose pose)
    {
        // Format 1: local_rotation [x, y, z, w]
        if (pose.local_rotation != null && pose.local_rotation.Length >= 4)
        {
            var r = pose.local_rotation;
            return new Quaternion(r[0], r[1], r[2], r[3]);
        }

        // Format 2: rotation_quaternion [w, x, y, z]
        if (pose.rotation_quaternion != null && pose.rotation_quaternion.Length >= 4)
        {
            var r = pose.rotation_quaternion;
            // Blender [w, x, y, z] -> Unity [x, y, z, w]
            return new Quaternion(r[1], r[2], r[3], r[0]);
        }

        // Format 2: rotation_euler [x, y, z] in radians
        if (pose.rotation_euler != null && pose.rotation_euler.Length >= 3)
        {
            var e = pose.rotation_euler;
            return Quaternion.Euler(
                e[0] * Mathf.Rad2Deg,
                e[1] * Mathf.Rad2Deg,
                e[2] * Mathf.Rad2Deg
            );
        }

        return Quaternion.identity;
    }

    /// <summary>
    /// Extract position vector from bone pose, handling both formats.
    /// </summary>
    private Vector3 GetPosition(MediaPipeBonePose pose)
    {
        if (pose.local_position != null && pose.local_position.Length >= 3)
            return new Vector3(pose.local_position[0], pose.local_position[1], pose.local_position[2]);

        if (pose.location != null && pose.location.Length >= 3)
            return new Vector3(pose.location[0], pose.location[1], pose.location[2]);

        return Vector3.zero;
    }

    private void BuildBoneMap()
    {
        _boneMap = new Dictionary<string, Transform>();
        if (rigRoot == null)
        {
            Debug.LogError("[MediaPipePlayer] rigRoot is not assigned.");
            return;
        }
        BuildBoneMapRecursive(rigRoot);
        Debug.Log($"[MediaPipePlayer] Found {_boneMap.Count} bones under {rigRoot.name}.");
    }

    private void BuildBoneMapRecursive(Transform t)
    {
        if (!_boneMap.ContainsKey(t.name))
            _boneMap[t.name] = t;

        for (int i = 0; i < t.childCount; i++)
            BuildBoneMapRecursive(t.GetChild(i));
    }

    private void BuildBlendshapeLookup()
    {
        _blendshapeIndices = new Dictionary<string, int>();
        _smr = GetComponentInChildren<SkinnedMeshRenderer>(true);

        if (_smr == null || _smr.sharedMesh == null)
        {
            Debug.LogWarning("[MediaPipePlayer] No SkinnedMeshRenderer found.");
            return;
        }

        var mesh = _smr.sharedMesh;
        for (int i = 0; i < mesh.blendShapeCount; i++)
        {
            string name = mesh.GetBlendShapeName(i);
            _blendshapeIndices[name] = i;
            // Also add the last part after '/' if present (Unity may prefix with mesh name)
            int slash = name.LastIndexOf('/');
            if (slash >= 0 && slash < name.Length - 1)
            {
                string shortName = name.Substring(slash + 1);
                if (!_blendshapeIndices.ContainsKey(shortName))
                    _blendshapeIndices[shortName] = i;
            }
        }

        Debug.Log($"[MediaPipePlayer] Found {_blendshapeIndices.Count} blendshape entries on {_smr.gameObject.name}.");
    }

    private void BuildFrameLookups()
    {
        _frameLookups = new List<Dictionary<string, MediaPipeBonePose>>();
        foreach (var frame in Data.frames)
        {
            var lookup = new Dictionary<string, MediaPipeBonePose>();
            if (frame.bone_poses != null)
            {
                foreach (var pose in frame.bone_poses)
                {
                    if (!string.IsNullOrEmpty(pose.bone_name))
                        lookup[pose.bone_name] = pose;
                }
            }
            _frameLookups.Add(lookup);
        }
    }

    private void StoreInitialStates()
    {
        _initialStates = new Dictionary<Transform, BoneState>();
        if (_boneMap == null) return;

        foreach (var kvp in _boneMap)
        {
            var bone = kvp.Value;
            _initialStates[bone] = new BoneState
            {
                localPos = bone.localPosition,
                localRot = bone.localRotation
            };
        }

        _previewRest = new SavedBone[_initialStates.Count];
        int restIndex = 0;
        foreach (var item in _initialStates)
            _previewRest[restIndex++] = new SavedBone {
                bone = item.Key, pos = item.Value.localPos, rot = item.Value.localRot
            };

        _initialBlendshapeWeights = new Dictionary<int, float>();
        if (_smr != null && _smr.sharedMesh != null)
        {
            for (int i = 0; i < _smr.sharedMesh.blendShapeCount; i++)
            {
                _initialBlendshapeWeights[i] = _smr.GetBlendShapeWeight(i);
            }
        }
    }

    private void RestoreInitialStates()
    {
        if (_initialStates == null) return;

        foreach (var kvp in _initialStates)
        {
            if (kvp.Key != null)
            {
                kvp.Key.localPosition = kvp.Value.localPos;
                kvp.Key.localRotation = kvp.Value.localRot;
            }
        }

        if (_initialBlendshapeWeights != null && _smr != null)
        {
            foreach (var kvp in _initialBlendshapeWeights)
                _smr.SetBlendShapeWeight(kvp.Key, kvp.Value);
        }
    }

    private void RecoverRestPose()
    {
        if (!_poseApplied) return;
        if (_initialStates != null)
            RestoreInitialStates();
        else if (_previewRest != null)
            foreach (var state in _previewRest)
                if (state.bone != null)
                {
                    state.bone.localPosition = state.pos;
                    state.bone.localRotation = state.rot;
                }
        _poseApplied = false;
    }

    private void PreparePointRig()
    {
        _pointRig = null;
        _autoPoints = MediaPipePointRig.Matches(_frameLookups);
        if (rigRoot == null) return;
        Animator avatar = rigRoot.GetComponentInParent<Animator>();
        if (avatar == null) avatar = rigRoot.GetComponentInChildren<Animator>(true);
        if (avatar != null && (avatar.avatar == null || !avatar.avatar.isValid || !avatar.isHuman))
            avatar = null;
        _pointRig = new MediaPipePointRig(rigRoot, name => {
            Transform target;
            string mapped = MediaPipeBoneMapping.MapBoneName(name, Format);
            if (mapped != null && _boneMap.TryGetValue(mapped, out target)) return target;
            if (_boneMap.TryGetValue(name, out target)) return target;
            HumanBodyBones id;
            if (avatar != null && Enum.TryParse(name, out id) && id != HumanBodyBones.LastBone)
            {
                target = avatar.GetBoneTransform(id);
                if (target != null && (target == rigRoot || target.IsChildOf(rigRoot))) return target;
            }
            return null;
        });
        if (rigInput == RigInput.JointPoints || (rigInput == RigInput.Auto && _autoPoints))
        {
            string summary = "[MediaPipePlayer] JointPoints | " + _pointRig.BindingSummary;
            if (_pointRig.CompleteHands) Debug.Log(summary); else Debug.LogWarning(summary);
        }
        _pointRig.SetReference(_frameLookups);
    }
}

// Reconstructs rotations from points in ONE source coordinate system. Bone lengths come from the rig.
// No position/scale setters are used in this solver. All objectives are rebuilt per sample.
internal sealed class MediaPipePointRig
{
    private const float MinSquared = 1e-12f;
    private static readonly string[] Fingers = { "Thumb", "Index", "Middle", "Ring", "Little" };
    private readonly Transform anchor;
    private readonly Quaternion inputToAnchor;
    private readonly float depthSign;
    private readonly Transform trunk, head;
    private readonly Quaternion trunkOffset, trunkRest, headOffset, headRest;
    private readonly AimLink neck;
    private readonly HandChain[] sides;
    private bool hasHeadReference;
    private Quaternion referenceHeadInBody;

    internal string BindingSummary { get; private set; }
    internal bool CompleteHands { get; private set; }

    internal static bool Matches(List<Dictionary<string, MediaPipeBonePose>> frames)
    {
        // Narrow automatic detection to the exporter signature in the two example clips.
        bool signature = false;
        foreach (var frame in frames)
        {
            foreach (var item in frame)
                if ((item.Key.EndsWith("Hand", StringComparison.Ordinal) ||
                     item.Key.EndsWith("Proximal", StringComparison.Ordinal) ||
                     item.Key.EndsWith("Intermediate", StringComparison.Ordinal) ||
                     item.Key.EndsWith("Distal", StringComparison.Ordinal)) &&
                    ((item.Value.local_rotation != null && item.Value.local_rotation.Length >= 4) ||
                     (item.Value.rotation_quaternion != null && item.Value.rotation_quaternion.Length >= 4) ||
                     (item.Value.rotation_euler != null && item.Value.rotation_euler.Length >= 3)))
                    return false;
            if (signature) continue;
            var points = new Sample(frame, frame, 0);
            Vector3 wrist, tip;
            Quaternion spine, chest, upper;
            signature = (points.Point("LeftHand", out wrist) && points.Point("LeftIndexTip", out tip) ||
                         points.Point("RightHand", out wrist) && points.Point("RightIndexTip", out tip)) &&
                        points.Rotation("Spine", out spine) && points.Rotation("Chest", out chest) &&
                        points.Rotation("UpperChest", out upper) &&
                        Mathf.Abs(Quaternion.Dot(spine, chest)) > 0.99999f &&
                        Mathf.Abs(Quaternion.Dot(spine, upper)) > 0.99999f;
        }
        return signature;
    }

    private struct Sample
    {
        private readonly Dictionary<string, MediaPipeBonePose> first, second;
        private readonly float t;
        private readonly float depth;
        internal Sample(Dictionary<string, MediaPipeBonePose> a, Dictionary<string, MediaPipeBonePose> b, float t, float depth = 1f)
        { first = a; second = b; this.t = t; this.depth = depth; }

        private static bool ReadPoint(Dictionary<string, MediaPipeBonePose> f, string name, out Vector3 v)
        {
            v = Vector3.zero;
            MediaPipeBonePose pose;
            if (!f.TryGetValue(name, out pose) || pose.local_position == null || pose.local_position.Length < 3)
                return false;
            var p = pose.local_position;
            v = new Vector3(p[0], p[1], p[2]);
            return Finite(v.sqrMagnitude);
        }

        internal bool Point(string name, out Vector3 v)
        {
            bool have = ReadPoint(first, name, out v);
            Vector3 b;
            if (t > 0 && ReadPoint(second, name, out b))
            {
                v = have ? Vector3.Lerp(v, b, t) : b;
                have = true;
            }
            v.z *= depth;
            return have;
        }

        private static bool ReadRotation(Dictionary<string, MediaPipeBonePose> f, string name, out Quaternion q)
        {
            q = Quaternion.identity;
            MediaPipeBonePose pose;
            if (!f.TryGetValue(name, out pose) || pose.local_rotation == null || pose.local_rotation.Length < 4)
                return false;
            var a = pose.local_rotation;
            q = new Quaternion(a[0], a[1], a[2], a[3]);
            float norm = Quaternion.Dot(q, q);
            if (!Finite(norm) || norm < MinSquared) return false;
            q = q.normalized;
            return true;
        }

        internal bool Rotation(string name, out Quaternion q)
        {
            bool have = ReadRotation(first, name, out q);
            Quaternion b;
            if (t > 0 && ReadRotation(second, name, out b))
            {
                q = have ? Quaternion.Slerp(q, b, t) : b;
                have = true;
            }
            // Conjugating a rotation by a reflection in Z negates its X and Y quaternion components.
            q.x *= depth;
            q.y *= depth;
            return have;
        }

        internal bool Body(out Quaternion basis)
        {
            basis = Quaternion.identity;
            Vector3 l, r, hips;
            return Point("LeftUpperArm", out l) && Point("RightUpperArm", out r) &&
                   Point("Hips", out hips) && BodyFrame(l, r, hips, out basis);
        }
    }

    internal MediaPipePointRig(Transform rig, Func<string, Transform> resolve)
    {
        var l = resolve("LeftUpperArm");
        var r = resolve("RightUpperArm");
        var hips = resolve("Hips");
        trunk = resolve("Spine") ?? resolve("Chest") ?? resolve("UpperChest") ?? hips;
        head = resolve("Head");
        anchor = (rig == trunk || rig == hips || rig == l || rig == r) ? rig.parent : rig;

        Quaternion restBody = rig.rotation;
        bool aligned = l != null && r != null && hips != null && BodyFrame(l.position, r.position, hips.position, out restBody);
        if (!aligned) restBody = rig.rotation;
        Vector3 feetForward = Vector3.zero;
        foreach (string side in new[] { "Left", "Right" })
        {
            var foot = resolve(side + "Foot");
            var toes = resolve(side + "Toes");
            if (foot != null && toes != null) feetForward += toes.position - foot.position;
        }
        Vector3 forwardAxis = restBody * Vector3.forward;
        var nose = resolve("DEF-nose");
        Vector3 facing = Vector3.ProjectOnPlane(feetForward, restBody * Vector3.up);
        if (!Usable(facing) && nose != null && head != null)
            facing = Vector3.ProjectOnPlane(nose.position - head.position, restBody * Vector3.up);
        depthSign = Usable(facing) && Vector3.Dot(facing, forwardAxis) < 0f ? -1f : 1f;
        inputToAnchor = Quaternion.Inverse(AnchorRotation()) * restBody;
        trunkRest = trunk != null ? trunk.localRotation : Quaternion.identity;
        trunkOffset = trunk != null ? Quaternion.Inverse(restBody) * trunk.rotation : Quaternion.identity;
        headRest = head != null ? head.localRotation : Quaternion.identity;
        headOffset = head != null ? Quaternion.Inverse(restBody) * head.rotation : Quaternion.identity;
        neck = new AimLink("Neck", "Head", resolve("Neck"), head, null);
        sides = new[] { new HandChain("Left", resolve, hips), new HandChain("Right", resolve, hips) };
        CompleteHands = sides[0].Complete && sides[1].Complete;
        BindingSummary = "left " + sides[0].Summary + "; right " + sides[1].Summary +
                         (aligned ? "" : "; missing shoulder/hip calibration: using rig axes") +
                         "; forward calibration " + (!Usable(facing) ? "fallback" : depthSign < 0 ? "depth flipped" : "direct");
    }

    private Quaternion AnchorRotation() { return anchor != null ? anchor.rotation : Quaternion.identity; }
    private static bool Finite(float v) { return !float.IsNaN(v) && !float.IsInfinity(v); }
    private static bool Usable(Vector3 v) { return Finite(v.sqrMagnitude) && v.sqrMagnitude > MinSquared; }

    private static bool BodyFrame(Vector3 left, Vector3 right, Vector3 hips, out Quaternion q)
    {
        Vector3 x = left - right;
        Vector3 up = (left + right) * 0.5f - hips;
        Vector3 forward = Vector3.Cross(x, up);
        q = Quaternion.identity;
        if (!Usable(x) || !Usable(up) || !Usable(forward) ||
            forward.sqrMagnitude < 0.0001f * x.sqrMagnitude * up.sqrMagnitude) return false;
        q = Quaternion.LookRotation(forward, Vector3.Cross(forward, x));
        return true;
    }

    private static bool PalmFrame(Vector3 wrist, Vector3 index, Vector3 little, Vector3 middle, out Quaternion q)
    {
        Vector3 a = index - wrist, b = little - wrist;
        Vector3 normal = Vector3.Cross(a, b), forward = middle - wrist;
        q = Quaternion.identity;
        if (!Usable(a) || !Usable(b) || !Usable(forward) || !Usable(normal) ||
            normal.sqrMagnitude < 0.0001f * a.sqrMagnitude * b.sqrMagnitude) return false;
        Vector3 across = Vector3.Cross(normal, forward);
        if (across.sqrMagnitude < 0.0001f * normal.sqrMagnitude * forward.sqrMagnitude) return false;
        q = Quaternion.LookRotation(forward, normal);
        return true;
    }

    internal void SetReference(List<Dictionary<string, MediaPipeBonePose>> frames)
    {
        // Reference is taken from the clip, never from the first frame a user happens to scrub to.
        foreach (var frame in frames)
        {
            var sample = new Sample(frame, frame, 0, depthSign);
            Quaternion body, q;
            if (sample.Body(out body) && sample.Rotation("Head", out q))
            {
                referenceHeadInBody = Quaternion.Inverse(body) * q;
                hasHeadReference = true;
                break;
            }
        }
    }

    internal void Apply(Dictionary<string, MediaPipeBonePose> a, Dictionary<string, MediaPipeBonePose> b, float t, float elbowStability)
    {
        var sample = new Sample(a, b, t, depthSign);
        Quaternion toWorld = AnchorRotation() * inputToAnchor;
        Quaternion body;
        bool haveBody = sample.Body(out body);
        if (trunk != null)
        {
            if (haveBody) trunk.rotation = toWorld * body * trunkOffset;
            else trunk.localRotation = trunkRest;
        }
        neck.Apply(sample, toWorld);
        if (head != null)
        {
            Quaternion q;
            if (haveBody && hasHeadReference && sample.Rotation("Head", out q))
                head.rotation = toWorld * q * Quaternion.Inverse(referenceHeadInBody) * headOffset;
            else head.localRotation = headRest;
        }
        foreach (var side in sides) side.Apply(sample, toWorld, elbowStability);
    }

    private sealed class AimLink
    {
        private readonly string startName, endName;
        private readonly Transform bone;
        private readonly Quaternion rest;
        private readonly Vector3 localAxis;
        internal bool Bound { get { return bone != null && Usable(localAxis); } }

        internal AimLink(string start, string end, Transform bone, Transform child, Transform previous)
        {
            startName = start; endName = end; this.bone = bone;
            if (bone == null) return;
            rest = bone.localRotation;
            Vector3 dir = Vector3.zero;
            if (child != null && child != bone && child.IsChildOf(bone))
                dir = child.position - bone.position;
            // A terminal joint often has no mapped tip. Prefer a real end marker, then the incoming rest axis.
            if (!Usable(dir) && previous != null && previous != bone && bone.IsChildOf(previous))
            {
                if (bone.childCount == 1) dir = bone.GetChild(0).position - bone.position;
                if (!Usable(dir)) dir = bone.position - previous.position;
            }
            if (Usable(dir)) localAxis = (Quaternion.Inverse(bone.rotation) * dir).normalized;
        }

        internal void Apply(Sample s, Quaternion toWorld)
        {
            if (!Bound) return;
            Vector3 a, b;
            if (!s.Point(startName, out a) || !s.Point(endName, out b) || !Usable(b - a))
            { bone.localRotation = rest; return; }
            Quaternion parent = bone.parent != null ? bone.parent.rotation : Quaternion.identity;
            Vector3 targetInParent = Quaternion.Inverse(parent) * (toWorld * (b - a));
            bone.localRotation = Quaternion.FromToRotation(rest * localAxis, targetInParent) * rest;
        }
    }

    // These angles are animation tuning values in degrees, measured from this rig's bind pose.
    private const float WristBend = 55f, WristTwist = 18f, ForearmRoll = 65f;

    private static float AxialAngle(Vector3 from, Vector3 to, Vector3 axis)
    {
        Vector3 a = Vector3.ProjectOnPlane(from, axis), b = Vector3.ProjectOnPlane(to, axis);
        if (!Usable(a) || !Usable(b)) return 0f;
        float angle = Vector3.SignedAngle(a, b, axis);
        // The sign is undefined at 180 degrees. Fade the hint before it can switch sides.
        return angle * (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(145f, 180f, Mathf.Abs(angle))));
    }

    private sealed class FingerJoint
    {
        private readonly Transform bone;
        private readonly Quaternion rest;
        private readonly Vector3 axis, curl, hinge;
        private readonly string start, end, previous;
        private readonly bool thumb;
        private readonly int joint;
        private readonly float restBend;
        internal bool Bound { get { return bone != null && Usable(axis) && Usable(curl); } }
        internal void Reset() { bone.localRotation = rest; }

        internal FingerJoint(Transform[] bones, string[] names, int j, string digit, Vector3 inward)
        {
            joint = j; thumb = digit == "Thumb"; bone = bones[j];
            start = names[j]; end = names[j + 1]; previous = j == 0 ? null : names[j - 1];
            if (bone == null) return;
            rest = bone.localRotation;
            Transform child = bones[j + 1], parentJoint = j == 0 ? null : bones[j - 1];
            Vector3 direction = Vector3.zero;
            if (child != null && child != bone && child.IsChildOf(bone))
                direction = child.position - bone.position;
            if (!Usable(direction) && j == 2 && parentJoint != null)
            {
                if (bone.childCount == 1) direction = bone.GetChild(0).position - bone.position;
                if (!Usable(direction)) direction = bone.position - parentJoint.position;
            }
            if (!Usable(direction)) return;
            Quaternion inv = Quaternion.Inverse(bone.rotation);
            axis = (inv * direction).normalized;
            curl = Vector3.ProjectOnPlane(inv * inward, axis).normalized;
            hinge = Vector3.Cross(axis, curl).normalized;
            if (parentJoint != null && Usable(hinge))
                restBend = Vector3.SignedAngle(bone.position - parentJoint.position, direction, bone.rotation * hinge);
        }

        internal void Apply(Sample s, Quaternion pointsToHand)
        {
            Vector3 a, b;
            if (!s.Point(start, out a) || !s.Point(end, out b) || !Usable(b - a))
            { bone.localRotation = rest; return; }
            if (joint > 0)
            {
                Vector3 prev;
                if (!s.Point(previous, out prev) || !Usable(a - prev))
                { bone.localRotation = rest; return; }
                float maxBend = joint == 1 ? (thumb ? 70f : 100f) : (thumb ? 75f : 70f);
                float angle = Mathf.Min(maxBend, Vector3.Angle(a - prev, b - a)) - restBend;
                bone.localRotation = rest * Quaternion.AngleAxis(angle, hinge);
                return;
            }

            Quaternion parent = bone.parent != null ? bone.parent.rotation : Quaternion.identity;
            Vector3 local = Quaternion.Inverse(parent * rest) * (pointsToHand * (b - a).normalized);
            float bend = Mathf.Clamp(Mathf.Atan2(Vector3.Dot(local,curl), Vector3.Dot(local,axis)) * Mathf.Rad2Deg,
                thumb ? -30f : -12f, thumb ? 65f : 85f) * Mathf.Deg2Rad;
            float spreadLimit = thumb ? 50f : 22f;
            float spread = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(Vector3.Dot(local,hinge), -1f, 1f)) * Mathf.Rad2Deg,
                -spreadLimit, spreadLimit) * Mathf.Deg2Rad;
            Vector3 aim = (axis * Mathf.Cos(bend) + curl * Mathf.Sin(bend)) * Mathf.Cos(spread) + hinge * Mathf.Sin(spread);
            bone.localRotation = rest * Quaternion.FromToRotation(axis, aim);
        }
    }

    private sealed class HandChain
    {
        private readonly string shoulderName, elbowName;
        private readonly Transform upperBone;
        private readonly Quaternion upperRest, elbowRest;
        private readonly Vector3 reachInParent;
        private readonly float upperLength, lowerLength;
        private readonly bool stabilize;
        private readonly string wrist, index, little, middle;
        private readonly Transform hand, forearm, rollBone;
        private readonly AimLink upper, lower;
        private readonly List<FingerJoint> fingers = new List<FingerJoint>(15);
        private readonly Quaternion handRest, rollRest, palmOffset;
        private readonly bool hasPalm;
        internal string Summary { get; private set; }
        internal bool Complete { get; private set; }

        internal HandChain(string side, Func<string, Transform> resolve, Transform hips)
        {
            wrist = side + "Hand"; index = side + "IndexProximal"; little = side + "LittleProximal";
            middle = side + "MiddleProximal";
            string upperName = side + "UpperArm", lowerName = side + "LowerArm";
            hand = resolve(wrist); forearm = resolve(lowerName);
            shoulderName = upperName; elbowName = lowerName; upperBone = resolve(upperName);
            upper = new AimLink(upperName, lowerName, upperBone, forearm, null);
            lower = new AimLink(lowerName, wrist, forearm, hand, null);
            if (upper.Bound && lower.Bound && upperBone.parent != null)
            {
                upperRest = upperBone.localRotation;
                elbowRest = forearm.localRotation;
                Vector3 u = forearm.position - upperBone.position, f = hand.position - forearm.position;
                upperLength = u.magnitude;
                lowerLength = f.magnitude;
                reachInParent = Quaternion.Inverse(upperBone.parent.rotation) * (u + f).normalized;
                float neutralBend = Vector3.Angle(u, f);
                // Use the character's own slight pre-bend only on suitable rigs.
                stabilize = neutralBend >= 2f && neutralBend <= 22f;
            }
            Transform helper = resolve(side + "ForearmTwist");
            if (hand != null && forearm != null && hand.IsChildOf(forearm))
            {
                // Use a dedicated twist joint only if axial roll will preserve the wrist's position.
                if (helper != null && helper != hand && helper.IsChildOf(forearm) && hand.IsChildOf(helper) &&
                    Vector3.Angle(hand.position - helper.position, hand.position - forearm.position) < 4f)
                    rollBone = helper;
                else rollBone = forearm;
                rollRest = rollBone.localRotation;
            }

            var ix = resolve(index); var lt = resolve(little); var md = resolve(middle);
            Quaternion restPalm;
            Vector3 inward = Vector3.zero;
            if (hand != null && ix != null && lt != null && PalmFrame(hand.position, ix.position, lt.position,
                md != null ? md.position : (ix.position + lt.position) * 0.5f, out restPalm))
            {
                hasPalm = true; handRest = hand.localRotation;
                palmOffset = Quaternion.Inverse(restPalm) * hand.rotation;
                inward = restPalm * Vector3.up;
                // The character's open hands in A-pose face down/inwards toward the pelvis.
                if (hips != null && Vector3.Dot(inward, hips.position - hand.position) < 0f) inward = -inward;
                else if (hips == null && side == "Right") inward = -inward;
            }

            var missing = new List<string>();
            foreach (string digit in Fingers)
            {
                string prefix = side + digit;
                string[] names = { prefix + "Proximal", prefix + "Intermediate", prefix + "Distal", prefix + "Tip" };
                Transform[] bones = Array.ConvertAll(names, name => resolve(name));
                Vector3 bendSide = inward;
                if (digit == "Thumb" && lt != null && bones[0] != null)
                    bendSide = lt.position - bones[0].position;
                for (int j = 0; j < 3; j++)
                {
                    var link = new FingerJoint(bones, names, j, digit, bendSide);
                    if (link.Bound) fingers.Add(link); else missing.Add(names[j]);
                }
            }
            Complete = upper.Bound && lower.Bound && hasPalm && fingers.Count == 15;
            Summary = "arm " + ((upper.Bound ? 1 : 0) + (lower.Bound ? 1 : 0)) + "/2, palm " +
                      (hasPalm ? "OK" : "unbound") + ", fingers " + fingers.Count + "/15" +
                      (missing.Count == 0 ? "" : " (missing " + string.Join(", ", missing.ToArray()) + ")");
        }

        private Quaternion FitWrist(Quaternion targetPalm)
        {
            Quaternion neutral = (hand.parent != null ? hand.parent.rotation : Quaternion.identity) * handRest;
            Quaternion axes = Quaternion.Inverse(palmOffset);
            Vector3 forward = axes * Vector3.forward, up = axes * Vector3.up;
            Vector3 goal = targetPalm * Vector3.forward, targetUp = targetPalm * Vector3.up;
            Vector3 fore = forearm != null ? hand.position - forearm.position : neutral * forward;
            if (!Usable(fore)) fore = neutral * forward;
            fore.Normalize();
            if (rollBone != null)
            {
                Vector3 twistAxis = hand.position - rollBone.position;
                if (Usable(twistAxis))
                {
                    twistAxis.Normalize();
                    // Transport the observed palm normal onto the forearm axis before extracting roll.
                    Vector3 desired = Quaternion.FromToRotation(goal, twistAxis) * targetUp;
                    Vector3 neutralUp = Quaternion.FromToRotation(neutral * forward, twistAxis) * (neutral * up);
                    float roll = Mathf.Clamp(AxialAngle(neutralUp, desired, twistAxis), -ForearmRoll, ForearmRoll);
                    rollBone.rotation = Quaternion.AngleAxis(roll, twistAxis) * rollBone.rotation;
                    neutral = hand.parent.rotation * handRest;
                }
            }
            Vector3 baseRay = neutral * forward;
            float restOffset = Vector3.Angle(fore, baseRay);
            Vector3 ray = Vector3.RotateTowards(baseRay, goal, Mathf.Max(0f, WristBend - restOffset) * Mathf.Deg2Rad, 0f);
            ray = Vector3.RotateTowards(fore, ray, WristBend * Mathf.Deg2Rad, 0f).normalized;
            Quaternion bent = Quaternion.FromToRotation(baseRay, ray) * neutral;
            Vector3 transportedUp = Quaternion.FromToRotation(goal, ray) * targetUp;
            float residual = Mathf.Clamp(AxialAngle(bent * up, transportedUp, ray), -WristTwist, WristTwist);
            hand.rotation = Quaternion.AngleAxis(residual, ray) * bent;
            return hand.rotation * axes;
        }

        private void ApplyArm(Sample s, Quaternion toWorld, float strength)
        {
            upper.Apply(s, toWorld);
            float weight = 0f;
            Vector3 shoulder, elbow, wristPoint;
            if (stabilize && strength > 0f && s.Point(shoulderName, out shoulder) &&
                s.Point(elbowName, out elbow) && s.Point(wrist, out wristPoint))
            {
                Vector3 u = elbow - shoulder, f = wristPoint - elbow;
                if (Usable(u) && Usable(f))
                {
                    float angle = Vector3.Angle(u, f);
                    weight = Mathf.Clamp01(strength) * (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(5f, 18f, angle)));
                    if (weight > 0f)
                    {
                        // Maintain the wrist line in MODEL proportions even when capture segment lengths differ.
                        Vector3 reach = toWorld * (upperLength * u.normalized + lowerLength * f.normalized);
                        Vector3 parentReach = Quaternion.Inverse(upperBone.parent.rotation) * reach;
                        Quaternion restAim = Quaternion.FromToRotation(reachInParent, parentReach) * upperRest;
                        upperBone.localRotation = Quaternion.Slerp(upperBone.localRotation, restAim, weight);
                    }
                }
            }
            lower.Apply(s, toWorld);
            if (weight > 0f)
                forearm.localRotation = Quaternion.Slerp(forearm.localRotation, elbowRest, weight);
        }

        internal void Apply(Sample s, Quaternion toWorld, float elbowStability)
        {
            if (rollBone != null && rollBone != forearm) rollBone.localRotation = rollRest;
            ApplyArm(s, toWorld, elbowStability);
            if (!hasPalm) return;
            Vector3 w, i, l, m;
            Quaternion basis;
            if (!s.Point(wrist, out w) || !s.Point(index, out i) || !s.Point(little, out l))
            { ResetHand(); return; }
            if (!s.Point(middle, out m)) m = (i + l) * 0.5f;
            if (!PalmFrame(w, i, l, m, out basis)) { ResetHand(); return; }
            Quaternion fitted = FitWrist(toWorld * basis);
            // Preserve finger shape in the moving palm even when wrist bend is constrained.
            Quaternion pointsToHand = fitted * Quaternion.Inverse(basis);
            foreach (var finger in fingers) finger.Apply(s, pointsToHand);
        }

        private void ResetHand()
        {
            hand.localRotation = handRest;
            foreach (var finger in fingers) finger.Reset();
        }
    }
}
