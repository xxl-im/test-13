using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// MediaPipe 动画播放器窗口：把 MediaPipe 导出的 JSON 拖进来即可驱动选中的数字人模型。
/// 支持编辑模式预览与运行时播放（运行时由 MediaPipePosePlayer 组件自身推进）。
/// </summary>
public class MediaPipePlayerWindow : EditorWindow
{
    [MenuItem("Tools/MediaPipe 动画播放器")]
    private static void Open() => GetWindow<MediaPipePlayerWindow>("MediaPipe 播放器");

    private MediaPipePosePlayer _player;
    private GameObject _model;
    private string _fileName;
    private double _lastTick;
    private Vector2 _scroll;
    private GUIStyle _dropStyle;

    private void OnEnable()
    {
        EditorApplication.update += Tick;
        _lastTick = EditorApplication.timeSinceStartup;
        PickFromSelection();
    }

    private void OnDisable()
    {
        EditorApplication.update -= Tick;
        // 编辑模式播放中关闭窗口：还原静止姿态
        if (_player != null && !Application.isPlaying && _player.IsPlaying)
            _player.Stop();
    }

    private void OnSelectionChange()
    {
        PickFromSelection();
        Repaint();
    }

    private void PickFromSelection()
    {
        if (Selection.activeGameObject != null)
        {
            var p = Selection.activeGameObject.GetComponentInParent<MediaPipePosePlayer>(true);
            if (p != null)
            {
                _player = p;
                _model = p.modelRoot != null ? p.modelRoot.gameObject : p.gameObject;
                return;
            }
        }
        if (_player == null)
        {
            foreach (var go in SceneManager.GetActiveScene().GetRootGameObjects())
            {
                var p = go.GetComponentInChildren<MediaPipePosePlayer>(true);
                if (p != null)
                {
                    _player = p;
                    _model = p.modelRoot != null ? p.modelRoot.gameObject : p.gameObject;
                    return;
                }
            }
        }
    }

    private void Tick()
    {
        if (_player == null || !_player.IsPlaying) return;
        if (Application.isPlaying)
        {
            Repaint();   // 运行时由组件 Update 自行推进
            return;
        }
        double now = EditorApplication.timeSinceStartup;
        float dt = (float)(now - _lastTick);
        _lastTick = now;
        if (dt <= 0f) return;
        if (dt > 0.25f) dt = 0.016f;
        _player.ManualUpdate(dt);
        SceneView.RepaintAll();
        Repaint();
    }

    private void OnGUI()
    {
        if (_dropStyle == null)
        {
            _dropStyle = new GUIStyle(GUI.skin.box)
            {
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true,
            };
        }

        _scroll = EditorGUILayout.BeginScrollView(_scroll);

        EditorGUILayout.LabelField("目标模型", EditorStyles.boldLabel);
        EditorGUI.BeginChangeCheck();
        _model = (GameObject)EditorGUILayout.ObjectField(_model, typeof(GameObject), true);
        if (EditorGUI.EndChangeCheck() && _model != null) EnsurePlayer();

        using (new EditorGUILayout.HorizontalScope())
        {
            if (GUILayout.Button("使用当前选中物体")) PickFromSelection();
            if (GUILayout.Button("浏览 JSON..."))
            {
                string p = EditorUtility.OpenFilePanel("选择 MediaPipe JSON", "", "json");
                if (!string.IsNullOrEmpty(p)) LoadFromFile(p);
            }
        }

        EditorGUILayout.Space(4);
        Rect drop = GUILayoutUtility.GetRect(10f, 62f, GUILayout.ExpandWidth(true));
        DrawDropZone(drop);
        EditorGUILayout.Space(4);

        if (_player != null && _player.IsLoaded)
        {
            EditorGUILayout.LabelField("样本", $"{Data.word}  ({_player.SourceName})");
            EditorGUILayout.LabelField("信息", $"{_player.Data.frames.Count}帧 @ {_player.Data.fps}fps, 时长 {_player.Duration:F2}s, 腿部数据={(_player.LegsInData ? "有" : "无")}, 手指数据={(_player.FingersInData ? "有" : "无")}");

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button(_player.IsPlaying ? "⏸ 暂停" : "▶ 播放", GUILayout.Height(28)))
                {
                    if (_player.IsPlaying) _player.Pause();
                    else { _lastTick = EditorApplication.timeSinceStartup; _player.Play(); }
                }
                if (GUILayout.Button("⏹ 停止", GUILayout.Height(28))) _player.Stop();
                if (GUILayout.Button("⟲ 回起点", GUILayout.Height(28))) _player.SetTime(0f);
            }

            float dur = Mathf.Max(_player.Duration, 0.0001f);
            float t = EditorGUILayout.Slider("进度", _player.CurrentTime, 0f, dur);
            if (Mathf.Abs(t - _player.CurrentTime) > 1e-4f) _player.SetTime(t);
            EditorGUILayout.LabelField("当前帧", $"{Mathf.FloorToInt(_player.CurrentTime * _player.Data.fps)} / {_player.Data.frames.Count}");

            EditorGUILayout.Space(4);
            DrawParams();
        }
        else if (_player != null)
        {
            EditorGUILayout.HelpBox("把 MediaPipe 导出的 JSON 拖到上面的框里即可播放。\n（也可以点击“浏览 JSON...”选择文件）", MessageType.Info);
        }
        else
        {
            EditorGUILayout.HelpBox("请先选择目标模型（层级里点选数字人），再把 JSON 拖进来。", MessageType.Warning);
        }

        EditorGUILayout.EndScrollView();
    }

    private MediaPipeAnimData Data => _player != null ? _player.Data : null;

    private void DrawDropZone(Rect rect)
    {
        GUI.Box(rect, _player != null && _player.IsLoaded
            ? $"已加载: {_fileName}\n（拖入新 JSON 可替换）"
            : "把 MediaPipe JSON 文件拖到这里\n（项目内资产或磁盘任意 .json）", _dropStyle);

        Event e = Event.current;
        if (e.type == EventType.DragUpdated && rect.Contains(e.mousePosition))
        {
            DragAndDrop.visualMode = CanAcceptDrag() ? DragAndDropVisualMode.Copy : DragAndDropVisualMode.Rejected;
            Repaint();
            e.Use();
        }
        else if (e.type == EventType.DragPerform && rect.Contains(e.mousePosition))
        {
            if (LoadFromDragData()) DragAndDrop.AcceptDrag();
            e.Use();
        }
        else if (e.type == EventType.MouseDown && rect.Contains(e.mousePosition))
        {
            string p = EditorUtility.OpenFilePanel("选择 MediaPipe JSON", "", "json");
            if (!string.IsNullOrEmpty(p)) LoadFromFile(p);
            e.Use();
        }
    }

    private bool CanAcceptDrag()
    {
        if (DragAndDrop.paths != null)
            foreach (string p in DragAndDrop.paths)
                if (p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
        if (DragAndDrop.objectReferences != null)
            foreach (var o in DragAndDrop.objectReferences)
                if (o is TextAsset) return true;
        return false;
    }

    private bool LoadFromDragData()
    {
        if (DragAndDrop.paths != null && DragAndDrop.paths.Length > 0)
        {
            string p = DragAndDrop.paths[0];
            if (p.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return LoadFromFile(p);
        }
        if (DragAndDrop.objectReferences != null && DragAndDrop.objectReferences.Length > 0)
        {
            var ta = DragAndDrop.objectReferences[0] as TextAsset;
            if (ta != null) return LoadFromAsset(ta);
        }
        return false;
    }

    private bool LoadFromFile(string path)
    {
        if (!File.Exists(path))
        {
            Debug.LogError($"[MediaPipe播放器] 文件不存在: {path}");
            return false;
        }
        _fileName = Path.GetFileName(path);
        return LoadText(File.ReadAllText(path));
    }

    private bool LoadFromAsset(TextAsset ta)
    {
        if (ta == null) return false;
        _fileName = ta.name;
        return LoadText(ta.text);
    }

    private bool LoadText(string text)
    {
        if (_model == null) PickFromSelection();
        EnsurePlayer();
        if (_player == null)
        {
            ShowNotification(new GUIContent("请先选择目标模型"));
            return false;
        }
        return _player.LoadAnimation(text, _fileName);
    }

    private void EnsurePlayer()
    {
        if (_model == null) return;
        var p = _model.GetComponent<MediaPipePosePlayer>();
        if (p == null) p = Undo.AddComponent<MediaPipePosePlayer>(_model);
        if (p.modelRoot == null) p.modelRoot = _model.transform;
        _player = p;
    }

    private void DrawParams()
    {
        var so = new SerializedObject(_player);
        EditorGUILayout.LabelField("常用参数", EditorStyles.boldLabel);
        DrawField(so, "loop");
        DrawField(so, "playbackSpeed");
        DrawField(so, "responsiveness");
        DrawField(so, "hipsLeanShare");
        DrawField(so, "depthScale");
        DrawField(so, "elbowTwist");
        DrawField(so, "driveFingers");
        DrawField(so, "driveJaw");
        DrawField(so, "jawOpenDegrees");
        DrawField(so, "mirrorMode");
        DrawField(so, "rootFollow");
        DrawField(so, "rootFollowGain");
        so.ApplyModifiedProperties();
    }

    private static void DrawField(SerializedObject so, string prop)
    {
        var p = so.FindProperty(prop);
        if (p != null) EditorGUILayout.PropertyField(p, true);
    }
}