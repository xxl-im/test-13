# MediaPipe 数字人动画播放插件

把 MediaPipe 识别导出的 JSON 直接拖进 Unity 窗口，即可驱动场景中的数字人模型（Unity_Export_Rig 标准人形骨架）做出与视频中人物一致的动作。

## 插件组成

| 文件 | 说明 |
|---|---|
| `Assets/Scripts/MediaPipePosePlayer.cs` | 运行时核心：JSON 解析 + 姿态重定向 + 骨骼驱动 |
| `Assets/Editor/MediaPipePlayerWindow.cs` | 编辑器窗口：拖入 JSON 播放/暂停/进度拖动 |
| `Assets/Scripts/MediaPipeAnimData.cs` | JSON 数据模型（原有文件，本插件复用） |
| `Assets/MediaPipeSamples/sample_检查_unity_anim.json` | 示例动作数据（词汇"检查"，128帧@24fps） |

## 使用方法

1. 菜单 `Tools > MediaPipe 动画播放器` 打开窗口
2. 点选层级里的数字人模型（窗口会自动挂 `MediaPipePosePlayer` 组件）
3. 把 JSON 文件拖入窗口上方的拖拽框（支持项目内 TextAsset 或磁盘任意 .json）
4. 点 `▶ 播放`，即可在 Scene/Game 视图预览；拖动进度条可逐帧检查

> 编辑模式播放会直接摆动骨骼，`⏹ 停止` 或关闭窗口会自动还原静止姿态。
> Play 模式下由组件自行推进，窗口仅做控制。

## JSON 格式要求

与现有 `MediaPipeAnimData` 格式一致（Python 端 video_import 导出）：

```json
{
  "sample_id": "...", "word": "检查", "fps": 24, "total_frames": 128,
  "frames": [
    {
      "frame_index": 0, "timestamp": 0.0, "is_keyframe": false,
      "bone_poses": [
        { "bone_name": "LeftUpperArm", "local_position": [x,y,z], "local_rotation": [x,y,z,w] }
      ],
      "blendshapes": [ { "name": "JawOpen", "weight": 6.0 } ]
    }
  ]
}
```

- 骨骼名使用 Unity HumanBodyBones 命名（Hips/Spine/Chest/UpperChest/Neck/Head/左右 Shoulder/UpperArm/LowerArm/Hand/手指/腿脚）
- `local_position` 会被使用：它是**导出根坐标系下的关节位置**（本插件已数值验证），据此重建动作
- `local_rotation` 不使用（其中绑定了旧骨架的轴向约定，直接套用会动作错乱）
- 无腿部数据时模型下半身保持站立；含 `LeftUpperLeg` 等骨骼时会自动驱动腿部

## 工作原理（为什么动作是合理的）

1. 从每帧关节位置重建各骨段方向向量
2. 加载时对 z（深度）做统一缩放（`depthScale`，默认 0.5），抑制 MediaPipe 深度夸张
3. 用整段样本估计人物的平均躯干轴和前向，建立"数据系 → 模型解剖系"的旋转映射
4. 镜像自动检测（`MirrorMode.Auto`）：自拍镜像视频的左右标签互换，插件通过手部前向投影自动识别并纠正
5. 每根骨骼按"静止姿态参考方向 → 目标方向"做 FromTo 旋转（躯干倾角按盆骨 25% + 脊柱三段分摊；无腿数据时双腿自动保持站立），并做指数平滑

## 常用参数

| 参数 | 说明 |
|---|---|
| `responsiveness` | 跟随速率（默认15）：调小更平滑，调大更跟手 |
| `depthScale` | 深度缩放（默认0.5）：前伸手臂过分向前/身体晃动过大时调小 |
| `mirrorMode` | 左右镜像：Auto 自动检测 / Mirrored 强制镜像 / Normal 不镜像。若发现人物抬左手模型抬右手，切到 Mirrored |
| `hipsLeanShare` | 盆骨承担躯干倾角的比例（默认0.25） |
| `driveFingers` / `driveJaw` | 手指驱动 / 下颌驱动（模型无口型 blendshape 时自动改用 DEF-jaw 骨骼） |
| `rootFollow` | 盆骨位移跟随（默认 None，无腿数据时保持原地更稳） |

## 运行时（打包）播放

给模型上的 `MediaPipePosePlayer` 组件设置 `jsonAsset`（TextAsset）并勾选 `playOnStart`，打包后进入场景即自动循环播放，无需编辑器窗口。

## 常见问题

- **动作整体左右反了**：`MirrorMode` 切换 Mirrored / Normal
- **手臂前伸过头 / 身体晃动大**：调小 `depthScale`（如 0.3~0.4）
- **动作太抖/太肉**：调 `responsiveness`
- **换了新模型**：组件按骨骼名字自动查找，要求模型含 Hips/Spine/Chest/UpperChest/Neck/Head/LeftShoulder... 标准命名；组件校准以"加载时的静止姿态"为参考，请保持模型初始 T/A-Pose
