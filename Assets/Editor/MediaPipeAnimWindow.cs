using System.IO;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Editor window for loading and playing MediaPipe JSON animations.
/// Open via menu: Window > MediaPipe Animation Player
/// </summary>
public class MediaPipeAnimWindow : EditorWindow
{
    private GameObject _target;
    private MediaPipeAnimationPlayer _player;
    private TextAsset _jsonAsset;
    private string _loadedJsonPath;
    private string _statusMessage = "";

    // Edit Mode playback
    private bool _isPlayingInEditor = false;
    private double _lastEditorTime;
    private Vector2 _scrollPos;

    [MenuItem("Window/MediaPipe Animation Player")]
    public static void ShowWindow()
    {
        var window = GetWindow<MediaPipeAnimWindow>("MediaPipe Anim Player");
        window.minSize = new Vector2(350, 500);
    }

    void OnEnable()
    {
        EditorApplication.update += OnEditorUpdate;
        // Auto-detect target
        AutoFindTarget();
    }

    void OnDisable()
    {
        EditorApplication.update -= OnEditorUpdate;
    }

    void OnEditorUpdate()
    {
        if (!_isPlayingInEditor) return;
        if (_player == null || !_player.IsLoaded) return;

        // In Play Mode, the player's Update() handles playback
        if (Application.isPlaying) return;

        double now = EditorApplication.timeSinceStartup;
        float delta = (float)(now - _lastEditorTime);
        _lastEditorTime = now;

        _player.ManualUpdate(delta);

        // Repaint scene and window
        SceneView.RepaintAll();
        Repaint();
    }

    void OnGUI()
    {
        _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos);

        DrawTargetSection();
        DrawDropArea();
        DrawAnimationInfo();
        DrawControls();

        if (!string.IsNullOrEmpty(_statusMessage))
        {
            EditorGUILayout.HelpBox(_statusMessage, MessageType.Info);
        }

        EditorGUILayout.EndScrollView();
    }

    private void DrawTargetSection()
    {
        EditorGUILayout.LabelField("Target", EditorStyles.boldLabel);

        var newTarget = (GameObject)EditorGUILayout.ObjectField(
            "GameObject", _target, typeof(GameObject), true);

        if (newTarget != _target)
        {
            _target = newTarget;
            if (_target != null)
            {
                _player = _target.GetComponent<MediaPipeAnimationPlayer>();
                if (_player == null)
                {
                    _player = _target.AddComponent<MediaPipeAnimationPlayer>();
                    Debug.Log("[MediaPipeWindow] Added MediaPipeAnimationPlayer component.");
                }
                AutoFindRigRoot();
            }
        }

        if (_player != null && _player.rigRoot == null)
        {
            EditorGUILayout.HelpBox("rigRoot not set. Click below to auto-detect.", MessageType.Warning);
            if (GUILayout.Button("Auto-detect rigRoot"))
                AutoFindRigRoot();
        }
    }

    private void DrawDropArea()
    {
        EditorGUILayout.Space();
        EditorGUILayout.LabelField("JSON File", EditorStyles.boldLabel);

        Rect dropArea = GUILayoutUtility.GetRect(0f, 80f, GUILayout.ExpandWidth(true));
        GUI.Box(dropArea, "");

        // Drop area styling
        var style = new GUIStyle(GUI.skin.label)
        {
            alignment = TextAnchor.MiddleCenter,
            fontSize = 13,
            normal = { textColor = Color.gray }
        };

        string dropLabel = _loadedJsonPath != null
            ? $"Loaded: {Path.GetFileName(_loadedJsonPath)}\n(Drag new file to replace)"
            : "Drag JSON file here\n(or use ObjectField below)";
        GUI.Label(dropArea, dropLabel, style);

        // ObjectField as alternative
        EditorGUILayout.Space(2);
        var newJson = (TextAsset)EditorGUILayout.ObjectField(
            "Or select TextAsset", _jsonAsset, typeof(TextAsset), false);

        if (newJson != _jsonAsset && newJson != null)
        {
            _jsonAsset = newJson;
            LoadJsonText(newJson.text, AssetDatabase.GetAssetPath(newJson));
        }

        // Handle drag and drop
        var evt = Event.current;
        if (evt == null) return;

        if (evt.type == EventType.DragUpdated && dropArea.Contains(evt.mousePosition))
        {
            bool hasJson = false;
            foreach (var path in DragAndDrop.paths)
            {
                if (path.EndsWith(".json"))
                {
                    hasJson = true;
                    break;
                }
            }
            DragAndDrop.visualMode = hasJson ? DragAndDropVisualMode.Copy : DragAndDropVisualMode.Rejected;
            evt.Use();
        }
        else if (evt.type == EventType.DragPerform && dropArea.Contains(evt.mousePosition))
        {
            DragAndDrop.AcceptDrag();
            foreach (var path in DragAndDrop.paths)
            {
                if (path.EndsWith(".json"))
                {
                    string jsonText = File.ReadAllText(path);
                    LoadJsonText(jsonText, path);
                    break;
                }
            }
            evt.Use();
        }
    }

    private void DrawAnimationInfo()
    {
        if (_player == null || !_player.IsLoaded || _player.Data == null) return;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Animation Info", EditorStyles.boldLabel);

        var data = _player.Data;
        EditorGUILayout.LabelField("Sample:", data.sample_id);
        EditorGUILayout.LabelField("Word:", data.word);
        EditorGUILayout.LabelField("FPS:", data.fps.ToString("F1"));
        EditorGUILayout.LabelField("Total Frames:", data.total_frames.ToString());
        float duration = data.total_frames > 1 ? (data.total_frames - 1) / data.fps : 0;
        EditorGUILayout.LabelField("Duration:", $"{duration:F2}s");
        EditorGUILayout.LabelField("Format:", _player.Format.ToString());
    }

    private void DrawControls()
    {
        if (_player == null || !_player.IsLoaded) return;

        EditorGUILayout.Space();
        EditorGUILayout.LabelField("Playback", EditorStyles.boldLabel);

        // Playback buttons
        EditorGUILayout.BeginHorizontal();
        GUI.enabled = !_player.IsPlaying;
        if (GUILayout.Button("Play", GUILayout.Height(30)))
        {
            EnsurePlayerReady();
            _player.Play();
            if (!Application.isPlaying)
            {
                _isPlayingInEditor = true;
                _lastEditorTime = EditorApplication.timeSinceStartup;
            }
        }

        GUI.enabled = _player.IsPlaying;
        if (GUILayout.Button("Pause", GUILayout.Height(30)))
        {
            _player.Pause();
            _isPlayingInEditor = false;
        }
        GUI.enabled = true;

        if (GUILayout.Button("Stop", GUILayout.Height(30)))
        {
            _player.Stop();
            _isPlayingInEditor = false;
            SceneView.RepaintAll();
        }
        EditorGUILayout.EndHorizontal();

        // Toggles
        EditorGUILayout.Space();
        _player.loop = EditorGUILayout.Toggle("Loop", _player.loop);
        _player.applyRotations = EditorGUILayout.Toggle("Apply Rotations", _player.applyRotations);
        _player.applyPositions = EditorGUILayout.Toggle("Apply Positions", _player.applyPositions);
        _player.interpolateFrames = EditorGUILayout.Toggle("Interpolate", _player.interpolateFrames);

        // Speed slider
        EditorGUILayout.Space();
        _player.playbackSpeed = EditorGUILayout.Slider(
            "Speed", _player.playbackSpeed, 0.1f, 3f);

        // Frame scrubber
        EditorGUILayout.Space();
        int currentFrame = Mathf.FloorToInt(_player.CurrentFrameTime);
        EditorGUILayout.LabelField("Frame:", $"{currentFrame} / {_player.Data.total_frames - 1}");

        float frameFloat = EditorGUILayout.Slider(
            _player.CurrentFrameTime, 0, _player.Data.total_frames - 1);

        if (Mathf.Abs(frameFloat - _player.CurrentFrameTime) > 0.01f)
        {
            // User scrubbed - stop playback and set frame
            _player.Pause();
            _isPlayingInEditor = false;
            _player.SetFrame(Mathf.RoundToInt(frameFloat));
            SceneView.RepaintAll();
        }

        // Progress bar
        Rect progressRect = GUILayoutUtility.GetRect(0f, 20f, GUILayout.ExpandWidth(true));
        EditorGUI.ProgressBar(progressRect, _player.GetProgress(),
            $"{_player.GetProgress() * 100:F0}%");
    }

    private void LoadJsonText(string jsonText, string sourcePath)
    {
        EnsurePlayerReady();
        if (_player == null)
        {
            _statusMessage = "No target GameObject with MediaPipeAnimationPlayer.";
            return;
        }

        _player.LoadAnimation(jsonText);
        _loadedJsonPath = sourcePath;
        _isPlayingInEditor = false;

        if (_player.IsLoaded)
        {
            _statusMessage = $"Loaded: {_player.Data.sample_id} ({_player.Data.total_frames} frames, {_player.Format})";
            // Apply first frame
            _player.SetFrame(0);
            SceneView.RepaintAll();
        }
        else
        {
            _statusMessage = "Failed to load animation.";
        }
    }

    private void EnsurePlayerReady()
    {
        if (_target == null) AutoFindTarget();
        if (_target != null && _player == null)
        {
            _player = _target.GetComponent<MediaPipeAnimationPlayer>();
            if (_player == null)
                _player = _target.AddComponent<MediaPipeAnimationPlayer>();
        }
        if (_player != null && _player.rigRoot == null)
            AutoFindRigRoot();
    }

    private void AutoFindTarget()
    {
        // Try to find the model in the scene
        var existing = FindObjectOfType<MediaPipeAnimationPlayer>();
        if (existing != null)
        {
            _target = existing.gameObject;
            _player = existing;
            return;
        }

        // Try to find by common model names
        var candidate = GameObject.Find("test-13(1)");
        if (candidate == null)
        {
            // Try selection
            if (Selection.activeGameObject != null)
                candidate = Selection.activeGameObject;
        }

        if (candidate != null)
        {
            _target = candidate;
            _player = candidate.GetComponent<MediaPipeAnimationPlayer>();
            if (_player == null)
                _player = candidate.AddComponent<MediaPipeAnimationPlayer>();
            AutoFindRigRoot();
        }
    }

    private void AutoFindRigRoot()
    {
        if (_player == null || _target == null) return;
        if (_player.rigRoot != null) return;

        // Search for "rig" (Rigify deform bones) first, then "metarig" as fallback
        var rig = FindChildRecursive(_target.transform, "rig");
        if (rig != null)
        {
            _player.rigRoot = rig;
            Debug.Log($"[MediaPipeWindow] Auto-detected rigRoot: {rig.name}");
        }
        else
        {
            var metarig = FindChildRecursive(_target.transform, "metarig");
            if (metarig != null)
            {
                _player.rigRoot = metarig;
                Debug.Log($"[MediaPipeWindow] Auto-detected rigRoot: {metarig.name}");
            }
            else
            {
                // Fallback: use the target itself
                _player.rigRoot = _target.transform;
                Debug.LogWarning("[MediaPipeWindow] rig/metarig not found, using target root as rigRoot.");
            }
        }
    }

    private Transform FindChildRecursive(Transform parent, string name)
    {
        for (int i = 0; i < parent.childCount; i++)
        {
            var child = parent.GetChild(i);
            if (child.name == name)
                return child;
            var found = FindChildRecursive(child, name);
            if (found != null)
                return found;
        }
        return null;
    }
}
