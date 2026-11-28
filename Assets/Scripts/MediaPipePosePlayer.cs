using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// MediaPipe 骨骼姿态 JSON 播放/重定向组件（适配 Unity_Export_Rig 等标准人形骨架）。
/// JSON 为 MediaPipeAnimData 格式：每帧每根骨骼记录 local_position / local_rotation。
/// 其中 local_position 是导出坐标系下的关节位置（已对样本数值验证），本组件据此重建各关节段方向，
/// 用"方向瞄准 + 模型静止姿态校准"求解骨骼旋转——不依赖绑定旧骨架轴向的 local_rotation，
/// 因此同一份数据可以直接驱动当前模型，动作自然不扭曲。
/// 前臂/手掌/手指的自旋(roll)另用数据掌面法线（腕→指根 × 食指根→小指根）锁定，
/// 不再依赖静止姿态继承，左右对称性由数据几何自动保证。
/// </summary>
[AddComponentMenu("MediaPipe/MediaPipe 姿态播放器")]
public class MediaPipePosePlayer : MonoBehaviour
{
    public enum RootFollowMode { None, VerticalOnly, Full }

    public enum MirrorMode { Auto, Mirrored, Normal }

    [Header("引用")]
    [Tooltip("模型根物体（骨架所在）。留空=本物体")]
    public Transform modelRoot;
    [Tooltip("可选：进入运行时自动播放的 JSON（TextAsset）")]
    public TextAsset jsonAsset;
    [Tooltip("Start 时自动播放 jsonAsset（打包运行也可用）")]
    public bool playOnStart = false;

    [Header("播放")]
    public bool loop = true;
    [Range(0.1f, 3f), Tooltip("播放倍速")]
    public float playbackSpeed = 1f;
    [Range(1f, 40f), Tooltip("姿态跟踪速率：大=跟手，小=更平滑")]
    public float responsiveness = 15f;

    [Header("重定向")]
    [Range(0f, 1f), Tooltip("盆骨承担躯干倾角的比例，其余由 Spine/Chest/UpperChest 三段分摊")]
    public float hipsLeanShare = 0.25f;
    [Range(0.1f, 1f), Tooltip("深度(前后)分量缩放：抑制 MediaPipe 深度夸张；0.5=减半，1=原始")]
    public float depthScale = 0.5f;
    [Range(-180f, 180f), Tooltip("手肘手动微调：前臂绕自身长轴的额外自旋（掌面自旋已由数据掌面法线锁定，一般保持0）")]
    public float elbowTwist = 0f;
    [Tooltip("驱动手指关节（数据含手指时）")]
    public bool driveFingers = true;
    [Tooltip("驱动下颌（优先用网格口型 blendshape，否则用 DEF-jaw 骨骼）")]
    public bool driveJaw = true;
    [Range(0f, 45f), Tooltip("JawOpen 权重(0~100)满值时下颌张开的角度")]
    public float jawOpenDegrees = 25f;
    [Tooltip("左右分配：Auto=按数据与模型的实测解剖左右自动判定是否交叉；Mirrored=强制交叉(模型Left←数据Right)；Normal=不交叉")]
    public MirrorMode mirrorMode = MirrorMode.Auto;
    [Tooltip("根(盆骨)位移跟随：无腿数据时保持原地更稳")]
    public RootFollowMode rootFollow = RootFollowMode.None;
    [Range(0f, 3f), Tooltip("根位移跟随强度")]
    public float rootFollowGain = 1f;

    public MediaPipeAnimData Data { get; private set; }
    public bool IsLoaded { get; private set; }
    public bool IsPlaying => _playing;
    public float CurrentTime => _time;
    public float Duration => (Data == null || Data.frames == null || Data.frames.Count == 0 || Data.fps <= 0f)
        ? 0f : Data.frames.Count / Data.fps;
    public string SourceName => _sourceName;
    public bool LegsInData => _legsInData;
    public bool FingersInData => _fingersInData;

    [SerializeField, HideInInspector] private string _loadedJsonText;   // 窗口加载的JSON（跨域重载恢复）
    [SerializeField, HideInInspector] private string _sourceName;
    [SerializeField, HideInInspector] private bool _wasPlaying;
    [SerializeField, HideInInspector] private float _savedTime;

    private bool _playing;
    private float _time;

    // ---------- 校准与解算数据 ----------
    private class Driven
    {
        public Transform bone, parent;
        public Vector3 restDir;                                  // 模型根空间：本关节 -> 参考子关节（静止姿态）
        public Quaternion restModelRot, restLocalRot, smoothLocal;
        public bool isForearm;                                   // 左右 LowerArm：受 elbowTwist 自旋补偿
        public bool palmHintValid;                               // 静止掌面法线与长轴不平行（可用数据自旋约束）
        public Quaternion frameRestInv;                          // LookRotation(restDir, 静止掌面法线) 之逆（自旋参考系）
    }

    private sealed class Aim
    {
        public Driven d;
        public string from, to, to2;                             // 数据侧关节名
        public bool isFinger;
        public bool palmRoll;                                    // 用数据掌面法线锁定自旋
        public string palmSide;                                  // 提供掌面法线的数据侧（Left/Right）
    }

    private readonly Dictionary<string, Transform> _bones = new Dictionary<string, Transform>();
    private readonly List<Driven> _allDriven = new List<Driven>();
    private readonly Dictionary<Transform, Driven> _drivenByBone = new Dictionary<Transform, Driven>();
    private readonly List<Aim> _aims = new List<Aim>();
    private MirrorMode _builtMirrorMode;
    private float _builtDepthScale = -1f;
    private bool _mirror;
    private float _modelNamingFlip = 1f;   // 模型骨骼命名是否解剖一致(+1)/翻转(-1)（Calibrate 用脚趾方向实测）
    private Driven _hips, _spine, _chest, _upperChest, _neck, _head;
    private Driven _leftUpperLeg, _rightUpperLeg;
    private bool _legsInData, _fingersInData;
    private Transform _jawBone;
    private Quaternion _jawRestLocal, _jawRestModelRot, _jawSmoothLocal;
    private SkinnedMeshRenderer _jawSmr;
    private int _jawShapeIdx = -1;
    private float _jawShapeRest;

    private Quaternion _rootRotInv;          // 校准时 modelRoot 世界旋转的逆
    private Matrix4x4 _worldToModel;         // 校准时 world -> 模型根空间
    private Quaternion _personToModel;       // 数据公共系 -> 模型根空间（解剖对齐，含镜像）
    private Quaternion _modelToHipsParent;  // 模型根空间偏移 -> Hips 父节点局部
    private Vector3 _avgFwdP, _avgHipsP, _leftM;
    private Vector3 _hipsRestLocalPos;
    private float _autoScale;
    private bool _calibrated;

    private List<Dictionary<string, Vector3>> _framePos;
    private List<float> _frameJaw;

    private void Awake()
    {
        if (modelRoot == null) modelRoot = transform;
    }

    private void Start()
    {
        // playOnStart：进入运行时自动播放。OnEnable 已从 _loadedJsonText 恢复数据时直接续播，
        // 否则加载 jsonAsset（此前 "!IsLoaded" 的前置条件会导致恢复后跳过 Play()，出现静止一帧）
        if (playOnStart && jsonAsset != null)
        {
            if (!IsLoaded) { if (!LoadAnimation(jsonAsset)) return; }
            Play();
        }
    }

    private void OnEnable()
    {
        if (modelRoot == null) modelRoot = transform;
        // 跨域重载 / 进出播放模式后恢复已加载数据
        if (!IsLoaded && !string.IsNullOrEmpty(_loadedJsonText))
        {
            bool was = _wasPlaying;
            if (LoadAnimation(_loadedJsonText, _sourceName))
            {
                _time = Mathf.Clamp(_savedTime, 0f, Duration);
                if (Application.isPlaying)
                {
                    Solve(_time * Data.fps, 0.02f, true);
                    if (was) _playing = true;
                }
                else
                {
                    // 编辑模式只恢复数据、姿态还原到静止：
                    // 防止"域重载摆了第0帧 -> 场景被自动保存 -> 下次重载校准吃到已摆姿态"污染静止参考系
                    RestoreRestPose();
                }
            }
        }
    }

    private void Update()
    {
        if (_playing && Application.isPlaying) ManualUpdate(Time.deltaTime);
    }

    // ============================================================ 加载

    public bool LoadAnimation(TextAsset asset)
    {
        if (asset == null) { Debug.LogError("[MediaPipePosePlayer] TextAsset 为空"); return false; }
        return LoadAnimation(asset.text, asset.name);
    }

    public bool LoadAnimation(string json, string sourceName = null)
    {
        var d = JsonUtility.FromJson<MediaPipeAnimData>(json);
        if (d == null || d.frames == null || d.frames.Count == 0)
        {
            Debug.LogError("[MediaPipePosePlayer] JSON 解析失败或没有帧数据");
            return false;
        }
        if (d.fps <= 0f) d.fps = 24f;

        Data = d;
        _sourceName = string.IsNullOrEmpty(sourceName) ? d.sample_id : sourceName;
        _loadedJsonText = json;

        BuildFrameData();
        DampDepthPass();
        // 自愈护栏：域重载/生命周期时序可能把校准数据(_bones)留在空状态，此时强制重建
        if (!_calibrated || _bones.Count == 0) Calibrate();
        _builtMirrorMode = mirrorMode;
        _builtDepthScale = depthScale;
        EstimatePersonFrame();
        BuildAims();

        _time = 0f; _savedTime = 0f;
        IsLoaded = true;
        Solve(0f, 0.02f, true);

        Debug.Log($"[MediaPipePosePlayer] 已加载 '{_sourceName}': 词汇={d.word}, {d.frames.Count}帧 @ {d.fps}fps, " +
                  $"时长={Duration:F2}s, 腿部数据={(_legsInData ? "有" : "无")}, 手指数据={(_fingersInData ? "有" : "无")}");
        return true;
    }

    private void BuildFrameData()
    {
        _framePos = new List<Dictionary<string, Vector3>>(Data.frames.Count);
        _frameJaw = new List<float>(Data.frames.Count);
        bool fingers = false, legs = false;
        foreach (var f in Data.frames)
        {
            var dict = new Dictionary<string, Vector3>();
            if (f.bone_poses != null)
            {
                foreach (var bp in f.bone_poses)
                {
                    if (string.IsNullOrEmpty(bp.bone_name) || bp.local_position == null || bp.local_position.Length < 3) continue;
                    if (!dict.ContainsKey(bp.bone_name))
                        dict.Add(bp.bone_name, new Vector3(bp.local_position[0], bp.local_position[1], bp.local_position[2]));
                }
            }
            if (!fingers && dict.ContainsKey("LeftIndexTip")) fingers = true;
            if (!legs && dict.ContainsKey("LeftUpperLeg")) legs = true;
            _framePos.Add(dict);

            float jaw = 0f;
            if (f.blendshapes != null)
            {
                foreach (var bs in f.blendshapes)
                {
                    if (!string.IsNullOrEmpty(bs.name) && bs.name.ToLowerInvariant().Contains("jaw"))
                    {
                        jaw = bs.weight;
                        break;
                    }
                }
            }
            _frameJaw.Add(jaw);
        }
        _fingersInData = fingers;
        _legsInData = legs;
    }

    // ============================================================ 校准

    private void Calibrate()
    {
        if (modelRoot == null) modelRoot = transform;
        _bones.Clear();
        foreach (var t in modelRoot.GetComponentsInChildren<Transform>(true))
            if (!_bones.ContainsKey(t.name)) _bones.Add(t.name, t);

        _rootRotInv = Quaternion.Inverse(modelRoot.rotation);
        _worldToModel = modelRoot.worldToLocalMatrix;

        _allDriven.Clear();
        _drivenByBone.Clear();

        _hips       = MakeDriven("Hips", "Spine", false);
        _spine      = MakeDriven("Spine", "Chest", false);
        _chest      = MakeDriven("Chest", "UpperChest", false);
        _upperChest = MakeDriven("UpperChest", "Neck", false);
        _neck       = MakeDriven("Neck", FirstOf("NeckExtra", "Head"), false);
        _head       = MakeDrivenIncoming("Head", FirstOf("NeckExtra", "Neck"), false);
        if (_hips == null || _upperChest == null)
            Debug.LogError("[MediaPipePosePlayer] 模型缺少核心骨骼(Hips/UpperChest)，请确认 modelRoot 指向骨架所在物体");

        // 手臂链：锁骨 -> 上臂 -> 前臂
        foreach (string s in new[] { "Left", "Right" })
        {
            MakeDriven(s + "Shoulder", s + "UpperArm", false);
            MakeDriven(s + "UpperArm", s + "LowerArm", false);
            var forearm = MakeDriven(s + "LowerArm", s + "Hand", false);
            if (forearm != null) forearm.isForearm = true;
        }

        // 手：参考方向 = 手腕 -> 各指近节平均
        var handL = MakeDriven("LeftHand", "LeftIndexProximal", false);
        var handR = MakeDriven("RightHand", "RightIndexProximal", false);
        FixHandRestDir(handL, true);
        FixHandRestDir(handR, false);

        // 手指链（模型无 Tip 骨，Distal 用延伸方向）
        foreach (string s in new[] { "Left", "Right" })
        {
            foreach (string f in new[] { "Thumb", "Index", "Middle", "Ring", "Little" })
            {
                MakeDriven($"{s}{f}Proximal", $"{s}{f}Intermediate", true);
                MakeDriven($"{s}{f}Intermediate", $"{s}{f}Distal", true);
                MakeDrivenIncoming($"{s}{f}Distal", $"{s}{f}Intermediate", true);
            }
        }

        // 腿（数据无腿时用于锁定站立）
        _leftUpperLeg  = MakeDriven("LeftUpperLeg", "LeftLowerLeg", false);
        _rightUpperLeg = MakeDriven("RightUpperLeg", "RightLowerLeg", false);
        if (_legsInData)
        {
            foreach (string s in new[] { "Left", "Right" })
            {
                MakeDriven($"{s}UpperLeg", $"{s}LowerLeg", false);
                MakeDriven($"{s}LowerLeg", $"{s}Foot", false);
                MakeDriven($"{s}Foot", $"{s}Toes", false);
            }
        }

        // 模型命名解剖一致性（脚趾方向=朝向铁证）：+1=Left骨在解剖左侧，-1=命名翻转
        _modelNamingFlip = 1f;
        Vector3 toeFwd = Vector3.zero;
        foreach (string s in new[] { "Left", "Right" })
        {
            Vector3 f = ModelPos(s + "Toes") - ModelPos(s + "Foot");
            if (f.sqrMagnitude > 1e-10f) toeFwd += f;
        }
        if (toeFwd.sqrMagnitude > 1e-10f)
        {
            Vector3 upM = ModelPos("Head") - ModelPos("Hips");
            Vector3 leftNaming = ModelPos("LeftShoulder") - ModelPos("RightShoulder");
            if (upM.sqrMagnitude > 1e-10f && leftNaming.sqrMagnitude > 1e-10f)
            {
                Vector3 leftTrue = Vector3.Cross(upM.normalized, toeFwd.normalized).normalized;
                _modelNamingFlip = Vector3.Dot(leftNaming.normalized, leftTrue) >= 0f ? 1f : -1f;
            }
        }

        // 静止掌面法线（前臂/手掌/非拇指手指的自旋参考，模型空间）：
        // 解剖上"cross(腕→指根平均, 食指根→小指根)"对左右手符号相反（轴向量特性），
        // 与数据侧同公式计算，配合实测镜像判定保证两侧约定一致。
        foreach (string s in new[] { "Left", "Right" })
        {
            Vector3 wrist = ModelPos(s + "Hand");
            Vector3 idx = ModelPos(s + "IndexProximal");
            Vector3 mid = ModelPos(s + "MiddleProximal");
            Vector3 lit = ModelPos(s + "LittleProximal");
            Vector3 palm = Vector3.Cross((idx + mid) * 0.5f - wrist, lit - idx);
            if (palm.sqrMagnitude < 1e-10f) continue;
            palm.Normalize();
            foreach (var d in _allDriven)
            {
                string n = d.bone.name;
                bool armChain = n == s + "LowerArm" || n == s + "Hand"
                    || n.StartsWith(s + "Index") || n.StartsWith(s + "Middle")
                    || n.StartsWith(s + "Ring") || n.StartsWith(s + "Little");
                if (!armChain) continue;
                Vector3 hintO = palm - d.restDir * Vector3.Dot(palm, d.restDir);
                if (hintO.sqrMagnitude > 1e-6f)
                {
                    d.palmHintValid = true;
                    d.frameRestInv = Quaternion.Inverse(Quaternion.LookRotation(d.restDir, hintO.normalized));
                }
            }
        }

        // 下颌
        _jawBone = FirstBone("DEF-jaw", "Jaw", "jaw", "J_Bip_C_Jaw");
        if (_jawBone != null)
        {
            _jawRestLocal = _jawBone.localRotation;
            _jawRestModelRot = _rootRotInv * _jawBone.rotation;
            _jawSmoothLocal = _jawRestLocal;
        }
        _jawSmr = null; _jawShapeIdx = -1;
        foreach (var smr in modelRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            var m = smr.sharedMesh;
            if (m == null) continue;
            for (int i = 0; i < m.blendShapeCount; i++)
            {
                string n = m.GetBlendShapeName(i).ToLowerInvariant();
                if ((n.Contains("jaw") && n.Contains("open")) || n.Contains("mouth_open") || n == "open_mouth")
                {
                    _jawSmr = smr; _jawShapeIdx = i; _jawShapeRest = smr.GetBlendShapeWeight(i);
                    break;
                }
            }
            if (_jawShapeIdx >= 0) break;
        }

        _hipsRestLocalPos = _hips != null ? _hips.bone.localPosition : Vector3.zero;
        _modelToHipsParent = Quaternion.identity;
        if (_hips != null && _hips.bone.parent != null)
            _modelToHipsParent = Quaternion.Inverse(_rootRotInv * _hips.bone.parent.rotation);

        _calibrated = true;
    }

    private Transform FirstBone(params string[] names)
    {
        foreach (string n in names) if (_bones.TryGetValue(n, out var t)) return t;
        return null;
    }

    private string FirstOf(params string[] names)
    {
        foreach (string n in names) if (_bones.ContainsKey(n)) return n;
        return names[names.Length - 1];
    }

    private Driven MakeDriven(string boneName, string refChild, bool quiet)
    {
        if (!_bones.TryGetValue(boneName, out var bone))
        {
            if (!quiet) Debug.LogWarning($"[MediaPipePosePlayer] 模型骨骼缺失: {boneName}");
            return null;
        }
        if (_drivenByBone.TryGetValue(bone, out var existing)) return existing;
        return CreateDriven(bone, refChild);
    }

    private Driven MakeDrivenIncoming(string boneName, string fromBone, bool quiet)
    {
        if (!_bones.TryGetValue(boneName, out var bone))
        {
            if (!quiet) Debug.LogWarning($"[MediaPipePosePlayer] 模型骨骼缺失: {boneName}");
            return null;
        }
        if (_drivenByBone.TryGetValue(bone, out var existing)) return existing;
        Driven d = CreateDriven(bone, null);
        if (d == null) return null;
        if (_bones.TryGetValue(fromBone, out var from))
        {
            Vector3 dir = _worldToModel.MultiplyPoint3x4(bone.position) - _worldToModel.MultiplyPoint3x4(from.position);
            if (dir.sqrMagnitude > 1e-10f) d.restDir = dir.normalized;
        }
        return d;
    }

    private Driven CreateDriven(Transform bone, string refChild)
    {
        var d = new Driven
        {
            bone = bone,
            parent = bone.parent,
            restModelRot = _rootRotInv * bone.rotation,
            restLocalRot = bone.localRotation,
            smoothLocal = bone.localRotation,
            restDir = Vector3.up,
        };
        Vector3 p0 = _worldToModel.MultiplyPoint3x4(bone.position);
        if (!string.IsNullOrEmpty(refChild) && _bones.TryGetValue(refChild, out var rc))
        {
            Vector3 dir = _worldToModel.MultiplyPoint3x4(rc.position) - p0;
            if (dir.sqrMagnitude > 1e-10f) d.restDir = dir.normalized;
        }
        else if (bone.childCount > 0)
        {
            Vector3 dir = _worldToModel.MultiplyPoint3x4(bone.GetChild(0).position) - p0;
            if (dir.sqrMagnitude > 1e-10f) d.restDir = dir.normalized;
        }
        _allDriven.Add(d);
        _drivenByBone[bone] = d;
        return d;
    }

    private void FixHandRestDir(Driven hand, bool left)
    {
        if (hand == null) return;
        string s = left ? "Left" : "Right";
        Vector3 acc = Vector3.zero; int n = 0;
        foreach (string f in new[] { "Index", "Middle", "Ring", "Little" })
        {
            if (_bones.TryGetValue($"{s}{f}Proximal", out var t))
            {
                acc += _worldToModel.MultiplyPoint3x4(t.position);
                n++;
            }
        }
        if (n > 0)
        {
            Vector3 dir = acc / n - _worldToModel.MultiplyPoint3x4(hand.bone.position);
            if (dir.sqrMagnitude > 1e-10f) hand.restDir = dir.normalized;
        }
    }

    private Vector3 ModelPos(string name)
    {
        return _bones.TryGetValue(name, out var t) ? _worldToModel.MultiplyPoint3x4(t.position) : Vector3.zero;
    }

    // ============================================================ 数据系姿态帧估计（含镜像）

    private string Side(bool left) => (left ^ _mirror) ? "Left" : "Right";

    // 用"标签"左右肩直接估计数据系姿态轴（不含镜像解析）
    private void EstimateRawFrameAxes(out Vector3 up, out Vector3 right, out Vector3 fwd)
    {
        Vector3 upAcc = Vector3.zero, rightAcc = Vector3.zero;
        int n = 0;
        foreach (var f in _framePos)
        {
            Vector3 ls, rs, h;
            if (f.TryGetValue("LeftShoulder", out ls) && f.TryGetValue("RightShoulder", out rs) && f.TryGetValue("Hips", out h))
            {
                Vector3 u = (ls + rs) * 0.5f - h;
                Vector3 r = rs - ls;
                if (u.sqrMagnitude > 1e-8f && r.sqrMagnitude > 1e-8f)
                {
                    upAcc += u.normalized; rightAcc += r.normalized; n++;
                }
            }
        }
        if (n > 0) { up = upAcc.normalized; right = rightAcc.normalized; }
        else { up = Vector3.up; right = Vector3.right; }
        fwd = Vector3.Cross(right, up).normalized;
        if (fwd.sqrMagnitude < 1e-6f) fwd = Vector3.forward;
    }

    // 加载时统一做深度阻尼：MediaPipe 的 z 相对身体尺度被夸大(髋部前后摆/前伸距离尤其失真)，
    // 会把"人物平均躯干轴"带歪(实测倾斜~25°)，进而让手臂整体抬高。以双肩中点为稳定锚点，
    // 把所有关节的 z 偏移按 depthScale 缩放（数据约定人物面向数据+Z）。
    private void DampDepthPass()
    {
        if (depthScale >= 0.999f || _framePos == null || _framePos.Count == 0) return;
        for (int i = 0; i < _framePos.Count; i++)
        {
            var f = _framePos[i];
            Vector3 ls, rs;
            if (!f.TryGetValue("LeftShoulder", out ls) || !f.TryGetValue("RightShoulder", out rs)) continue;
            float zMid = (ls.z + rs.z) * 0.5f;
            var keys = new List<string>(f.Keys);
            foreach (var k in keys)
            {
                Vector3 p = f[k];
                f[k] = new Vector3(p.x, p.y, zMid + (p.z - zMid) * depthScale);
            }
        }
    }

    // 参数（镜像模式/深度缩放）变化后重建映射并按当前时间重摆
    private void RebuildMapping()
    {
        _builtMirrorMode = mirrorMode;
        _builtDepthScale = depthScale;
        BuildFrameData();
        DampDepthPass();
        EstimatePersonFrame();
        BuildAims();
        Solve(_time * Data.fps, 0.02f, true);
    }

    private void EstimatePersonFrame()
    {
        // 1) 标签系姿态轴（只需上轴；前/右由第3步的 +Z 约定决定）
        Vector3 up;
        EstimateRawFrameAxes(out up, out _, out _);

        // 2) 累计数据"标签右肩线"（用于实测数据标签是否解剖翻转）
        Vector3 rightLabel = Vector3.zero; int rn = 0;
        foreach (var f in _framePos)
        {
            Vector3 ls, rs;
            if (f.TryGetValue("LeftShoulder", out ls) && f.TryGetValue("RightShoulder", out rs))
            {
                rightLabel += rs - ls; rn++;
            }
        }

        // 3) 映射用人物轴：上=躯干轴(阻尼后)，前=数据+Z 投影到垂直于上轴。
        //    不用肩线叉积求前向：双肩 z 噪声会让前向偏航 ~20°，导致双臂整体偏向一侧。
        //    MediaPipe 视频导出约定人物面向采集相机(数据+Z)，前向取 +Z 最稳。
        Vector3 fwd = (Vector3.forward - up * Vector3.Dot(Vector3.forward, up)).normalized;
        if (fwd.sqrMagnitude < 1e-6f) fwd = Vector3.forward;
        Vector3 right = Vector3.Cross(up, fwd).normalized;
        up = Vector3.Cross(fwd, right).normalized;
        _avgFwdP = fwd;

        // 4) 左右分配（实测解剖，替代旧"手在身前"启发式）：
        //    数据标签侧(肩线) vs 数据解剖侧(前×上)；模型命名侧 vs 模型解剖侧(脚趾实测)。
        //    两侧翻转状态不一致才交叉(镜像)：既保证左右手动作语义正确，
        //    也保证掌面法线(轴向量)在交叉映射下的符号一致。
        float dataNamingFlip = 1f;
        if (rn > 0 && rightLabel.sqrMagnitude > 1e-10f)
            dataNamingFlip = Vector3.Dot(rightLabel.normalized, Vector3.Cross(fwd, up).normalized) >= 0f ? 1f : -1f;
        _mirror = mirrorMode == MirrorMode.Mirrored
            || (mirrorMode == MirrorMode.Auto && _modelNamingFlip != dataNamingFlip);

        Vector3 hipsAcc = Vector3.zero; int hn = 0;
        foreach (var f in _framePos)
        {
            Vector3 h2;
            if (f.TryGetValue("Hips", out h2)) { hipsAcc += h2; hn++; }
        }
        _avgHipsP = hn > 0 ? hipsAcc / hn : Vector3.zero;

        // 模型解剖系：上=Hips->Head，左=左肩-右肩，前=叉积
        Vector3 upM = (ModelPos("Head") - ModelPos("Hips")).normalized;
        _leftM = (ModelPos("LeftShoulder") - ModelPos("RightShoulder")).normalized;
        Vector3 fwdM = Vector3.Cross(upM, _leftM).normalized;

        _personToModel = Quaternion.LookRotation(fwdM, upM) * Quaternion.Inverse(Quaternion.LookRotation(fwd, up));

        // 自动比例：数据躯干长 -> 模型躯干长（根位移跟随时换算）
        string lSh = Side(true) + "Shoulder", rSh = Side(false) + "Shoulder";
        float personTorso = 0f; int pn = 0;
        foreach (var f in _framePos)
        {
            Vector3 ls, rs, h;
            if (f.TryGetValue(lSh, out ls) && f.TryGetValue(rSh, out rs) && f.TryGetValue("Hips", out h))
            {
                personTorso += ((ls + rs) * 0.5f - h).magnitude; pn++;
            }
        }
        Vector3 shoulderMidM = (ModelPos("LeftShoulder") + ModelPos("RightShoulder")) * 0.5f;
        float modelTorso = (shoulderMidM - ModelPos("Hips")).magnitude;
        float avgPersonTorso = pn > 0 ? personTorso / pn : 1f;
        _autoScale = avgPersonTorso > 1e-6f ? modelTorso / avgPersonTorso : 1f;
    }

    private void BuildAims()
    {
        _aims.Clear();
        // 镜像时：模型左侧骨骼取数据"Right*"（源视频为镜像拍摄时数据左右标签互换）
        string dataL = _mirror ? "Right" : "Left";
        string dataR = _mirror ? "Left" : "Right";

        AddAim("Neck", "UpperChest", "Neck", null, false);
        AddAim("Head", "Neck", "Head", null, false);

        AddSideAims("Left", dataL);
        AddSideAims("Right", dataR);

        if (_legsInData)
        {
            AddSideLegAims("Left", dataL);
            AddSideLegAims("Right", dataR);
        }
    }

    private void AddSideAims(string modelSide, string dataSide)
    {
        AddAim(modelSide + "Shoulder", "UpperChest", dataSide + "Shoulder", null, false);
        AddAim(modelSide + "UpperArm", dataSide + "Shoulder", dataSide + "LowerArm", null, false);
        TagPalmRoll(AddAim(modelSide + "LowerArm", dataSide + "LowerArm", dataSide + "Hand", null, false), dataSide);
        TagPalmRoll(AddAim(modelSide + "Hand", dataSide + "Hand", dataSide + "IndexProximal", dataSide + "MiddleProximal", false), dataSide);
        foreach (string f in new[] { "Thumb", "Index", "Middle", "Ring", "Little" })
        {
            var p1 = AddAim(modelSide + f + "Proximal", dataSide + f + "Proximal", dataSide + f + "Intermediate", null, true);
            var p2 = AddAim(modelSide + f + "Intermediate", dataSide + f + "Intermediate", dataSide + f + "Distal", null, true);
            var p3 = AddAim(modelSide + f + "Distal", dataSide + f + "Distal", dataSide + f + "Tip", null, true);
            if (f != "Thumb")   // 拇指不在掌面平面内，自旋仍走静止继承
            {
                TagPalmRoll(p1, dataSide);
                TagPalmRoll(p2, dataSide);
                TagPalmRoll(p3, dataSide);
            }
        }
    }

    private void TagPalmRoll(Aim a, string dataSide)
    {
        if (a == null) return;
        a.palmRoll = true;
        a.palmSide = dataSide;
    }

    private void AddSideLegAims(string modelSide, string dataSide)
    {
        AddAim(modelSide + "UpperLeg", dataSide + "UpperLeg", dataSide + "LowerLeg", null, false);
        AddAim(modelSide + "LowerLeg", dataSide + "LowerLeg", dataSide + "Foot", null, false);
        AddAim(modelSide + "Foot", dataSide + "Foot", dataSide + "Toes", null, false);
    }

    private Aim AddAim(string modelBone, string from, string to, string to2, bool finger)
    {
        if (!_bones.TryGetValue(modelBone, out var t)) return null;
        if (!_drivenByBone.TryGetValue(t, out var d)) return null;
        var a = new Aim { d = d, from = from, to = to, to2 = to2, isFinger = finger };
        _aims.Add(a);
        return a;
    }

    // ============================================================ 播放控制

    public void Play()
    {
        if (!IsLoaded)
        {
            if (jsonAsset != null) { if (!LoadAnimation(jsonAsset)) return; }
            else { Debug.LogWarning("[MediaPipePosePlayer] 尚未加载 JSON，无法播放"); return; }
        }
        _playing = true; _wasPlaying = true;
    }

    public void Pause()
    {
        _playing = false; _wasPlaying = false; _savedTime = _time;
    }

    public void Stop()
    {
        _playing = false; _wasPlaying = false; _time = 0f; _savedTime = 0f;
        RestoreRestPose();
    }

    public void SetTime(float t)
    {
        if (!IsLoaded) return;
        _time = Mathf.Clamp(t, 0f, Duration);
        _savedTime = _time;
        Solve(_time * Data.fps, 0.02f, true);
    }

    public void ManualUpdate(float dt)
    {
        if (!IsLoaded || !_playing) return;
        _time += dt * playbackSpeed;
        float dur = Duration;
        if (_time >= dur)
        {
            if (loop && dur > 0f) _time %= dur;
            else { _time = dur; _playing = false; _wasPlaying = false; }
        }
        _savedTime = _time;
        Solve(_time * Data.fps, dt, false);
    }

    public void RestoreRestPose()
    {
        if (!_calibrated) return;
        foreach (var d in _allDriven)
        {
            if (d.bone == null) continue;
            d.bone.localRotation = d.restLocalRot;
            d.smoothLocal = d.restLocalRot;
        }
        if (_hips != null && _hips.bone != null) _hips.bone.localPosition = _hipsRestLocalPos;
        if (_jawBone != null) { _jawBone.localRotation = _jawRestLocal; _jawSmoothLocal = _jawRestLocal; }
        if (_jawSmr != null && _jawShapeIdx >= 0) _jawSmr.SetBlendShapeWeight(_jawShapeIdx, _jawShapeRest);
    }

    // ============================================================ 解算

    private void Solve(float frameF, float dt, bool snap)
    {
        if (!IsLoaded || !_calibrated) return;
        if (_builtMirrorMode != mirrorMode || !Mathf.Approximately(_builtDepthScale, depthScale))
        {
            RebuildMapping();
            return;
        }

        var P = SamplePositions(frameF, out bool any);
        if (!any) return;
        float jawW = SampleJawWeight(frameF);

        var solved = new Dictionary<Transform, Quaternion>();

        // 躯干整体方向：盆骨 -> 颈
        Vector3 torsoDir = Vector3.zero;
        if (P.TryGetValue("Hips", out var h0) && P.TryGetValue("Neck", out var n0))
        {
            Vector3 dd = n0 - h0;
            if (dd.sqrMagnitude > 1e-10f) torsoDir = _personToModel * dd.normalized;
        }

        // 1) 盆骨：躯干分摊 + 根位移跟随
        if (_hips != null)
        {
            AimDriven(_hips, torsoDir, Vector3.zero, hipsLeanShare, solved, dt, snap);
            if (rootFollow != RootFollowMode.None && P.TryGetValue("Hips", out var hp))
            {
                Vector3 off = (_personToModel * (hp - _avgHipsP)) * (_autoScale * rootFollowGain);
                if (rootFollow == RootFollowMode.VerticalOnly) off = new Vector3(0f, off.y, 0f);
                _hips.bone.localPosition = _hipsRestLocalPos + _modelToHipsParent * off;
            }
            else _hips.bone.localPosition = _hipsRestLocalPos;
        }

        // 2) 脊柱三段均摊剩余倾角
        float w = (1f - Mathf.Clamp01(hipsLeanShare)) / 3f;
        AimDriven(_spine, torsoDir, Vector3.zero, w, solved, dt, snap);
        AimDriven(_chest, torsoDir, Vector3.zero, w, solved, dt, snap);
        AimDriven(_upperChest, torsoDir, Vector3.zero, w, solved, dt, snap);

        // 3) 腿：无腿数据时锁定站立
        if (!_legsInData)
        {
            LockAtRest(_leftUpperLeg, solved, dt, snap);
            LockAtRest(_rightUpperLeg, solved, dt, snap);
        }

        // 4) 颈/头/肩/臂/手/指/腿（数据存在时）；前臂/手掌/手指自旋由数据掌面法线锁定
        string dataL = _mirror ? "Right" : "Left";
        string dataR = _mirror ? "Left" : "Right";
        Vector3 palmHintL = _personToModel * DataPalmNormal(P, dataL);
        Vector3 palmHintR = _personToModel * DataPalmNormal(P, dataR);
        foreach (var a in _aims)
        {
            if (a.isFinger && !driveFingers) continue;
            Vector3 hint = a.palmRoll ? (a.palmSide == dataL ? palmHintL : palmHintR) : Vector3.zero;
            AimDriven(a.d, AimDir(P, a), hint, 1f, solved, dt, snap);
        }

        // 5) 下颌 / 口型
        if (driveJaw) SolveJaw(jawW, solved, dt, snap);
    }

    private Vector3 AimDir(Dictionary<string, Vector3> p, Aim a)
    {
        if (!p.TryGetValue(a.from, out var from) || !p.TryGetValue(a.to, out var to)) return Vector3.zero;
        if (a.to2 != null && p.TryGetValue(a.to2, out var to2)) to = (to + to2) * 0.5f;
        Vector3 d = to - from;
        return d.sqrMagnitude <= 1e-10f ? Vector3.zero : _personToModel * d.normalized;
    }

    // 数据侧掌面法线：cross(腕→指根平均, 食指根→小指根)（数据空间，未映射）
    private Vector3 DataPalmNormal(Dictionary<string, Vector3> p, string side)
    {
        Vector3 wrist, idx, mid, lit;
        if (!p.TryGetValue(side + "Hand", out wrist) || !p.TryGetValue(side + "IndexProximal", out idx)
            || !p.TryGetValue(side + "MiddleProximal", out mid) || !p.TryGetValue(side + "LittleProximal", out lit))
            return Vector3.zero;
        Vector3 n = Vector3.Cross((idx + mid) * 0.5f - wrist, lit - idx);
        return n.sqrMagnitude > 1e-10f ? n.normalized : Vector3.zero;
    }

    private void AimDriven(Driven d, Vector3 targetDir, Vector3 rollHint, float weight, Dictionary<Transform, Quaternion> solved, float dt, bool snap)
    {
        if (d == null || d.bone == null) return;
        Vector3 dir = d.restDir;
        if (targetDir.sqrMagnitude > 1e-10f && weight > 1e-4f)
            dir = Vector3.Slerp(d.restDir, targetDir.normalized, Mathf.Clamp01(weight));
        Quaternion desired = Quaternion.FromToRotation(d.restDir, dir) * d.restModelRot;   // 回退：静止姿态继承
        // 数据驱动自旋：掌面法线与长轴正交后，用"静止帧 ↔ 当前帧"双参考系构造完全约束的目标姿态，
        // 自旋不再依赖静止姿态继承（左右对称由数据几何保证）。
        // 回退条件：骨骼无静止掌面参考 / 数据缺掌面 / hint 与长轴近平行。
        if (d.palmHintValid && rollHint.sqrMagnitude > 1e-10f)
        {
            Vector3 hintO = rollHint - dir * Vector3.Dot(rollHint, dir);
            if (hintO.sqrMagnitude > 1e-6f)
            {
                Quaternion q = Quaternion.LookRotation(dir, hintO.normalized) * d.frameRestInv * d.restModelRot;
                if (!IsNaN(q)) desired = q;
            }
        }
        // 手肘手动微调：绕当前长轴额外滚转（默认0）
        if (d.isForearm && Mathf.Abs(elbowTwist) > 0.01f)
            desired = Quaternion.AngleAxis(elbowTwist, dir) * desired;
        ApplyDriven(d, desired, solved, dt, snap);
    }

    private void LockAtRest(Driven d, Dictionary<Transform, Quaternion> solved, float dt, bool snap)
    {
        if (d == null) return;
        ApplyDriven(d, d.restModelRot, solved, dt, snap);
    }

    private void ApplyDriven(Driven d, Quaternion desiredModel, Dictionary<Transform, Quaternion> solved, float dt, bool snap)
    {
        Quaternion parentModel;
        if (d.parent != null && solved.TryGetValue(d.parent, out var pm)) parentModel = pm;
        else if (d.parent != null) parentModel = _rootRotInv * d.parent.rotation;
        else parentModel = Quaternion.identity;

        Quaternion targetLocal = Quaternion.Inverse(parentModel) * desiredModel;
        if (IsNaN(targetLocal)) return;

        float k = snap ? 1f : 1f - Mathf.Exp(-responsiveness * Mathf.Max(dt, 0f));
        d.smoothLocal = Quaternion.Slerp(d.smoothLocal, targetLocal, k);
        d.bone.localRotation = d.smoothLocal;
        solved[d.bone] = parentModel * d.smoothLocal;
    }

    private void SolveJaw(float weight, Dictionary<Transform, Quaternion> solved, float dt, bool snap)
    {
        float w01 = Mathf.Clamp01(weight / 100f);
        if (_jawSmr != null && _jawShapeIdx >= 0)
        {
            _jawSmr.SetBlendShapeWeight(_jawShapeIdx, w01 * 100f);
            return;
        }
        if (_jawBone == null) return;
        // 绕模型"左"轴负向旋转 = 颏部向下张开
        Quaternion desired = Quaternion.AngleAxis(-w01 * jawOpenDegrees, _leftM) * _jawRestModelRot;
        Quaternion parentModel = _jawBone.parent != null
            ? (solved.TryGetValue(_jawBone.parent, out var pm) ? pm : _rootRotInv * _jawBone.parent.rotation)
            : Quaternion.identity;
        Quaternion targetLocal = Quaternion.Inverse(parentModel) * desired;
        if (IsNaN(targetLocal)) return;
        float k = snap ? 1f : 1f - Mathf.Exp(-responsiveness * Mathf.Max(dt, 0f));
        _jawSmoothLocal = Quaternion.Slerp(_jawSmoothLocal, targetLocal, k);
        _jawBone.localRotation = _jawSmoothLocal;
    }

    private static bool IsNaN(Quaternion q) =>
        float.IsNaN(q.x) || float.IsNaN(q.y) || float.IsNaN(q.z) || float.IsNaN(q.w);

    // ============================================================ 帧采样

    private Dictionary<string, Vector3> SamplePositions(float frameF, out bool any)
    {
        any = false;
        var result = new Dictionary<string, Vector3>();
        int n = _framePos.Count;
        if (n == 0) return result;
        int i0 = Mathf.Clamp(Mathf.FloorToInt(frameF), 0, n - 1);
        int i1 = Mathf.Min(i0 + 1, n - 1);
        float a = Mathf.Clamp01(frameF - i0);
        var f0 = _framePos[i0];
        var f1 = _framePos[i1];
        foreach (var kv in f0)
            result[kv.Key] = f1.TryGetValue(kv.Key, out var v1) ? Vector3.Lerp(kv.Value, v1, a) : kv.Value;
        foreach (var kv in f1)
            if (!result.ContainsKey(kv.Key)) result.Add(kv.Key, kv.Value);
        if (result.Count == 0) return result;
        any = true;
        return result;
    }

    private float SampleJawWeight(float frameF)
    {
        int n = _frameJaw.Count;
        if (n == 0) return 0f;
        int i0 = Mathf.Clamp(Mathf.FloorToInt(frameF), 0, n - 1);
        int i1 = Mathf.Min(i0 + 1, n - 1);
        return Mathf.Lerp(_frameJaw[i0], _frameJaw[i1], Mathf.Clamp01(frameF - i0));
    }
}