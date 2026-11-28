using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

[InitializeOnLoad]
internal static class MediaPipeHandTools
{
    private const string Menu = "Window/MediaPipe 手部修正/";
    private const string Payload = "Assets/Editor/MediaPipeHandFix/MediaPipeAnimationPlayer.cs.txt";
    private const string InstalledV1 = "1f4bbf34fbff33b4ba3384fd68b54074434b4fe13f75a6479d2947c1b68b24c2";
    private static readonly string[] Digits = { "Thumb", "Index", "Middle", "Ring", "Little" };
    private static readonly Color[] Ink = { new Color(1,.65f,.08f), new Color(0,.85f,1),
        new Color(.45f,1,.15f), new Color(1,.3f,.7f), new Color(.7f,.5f,1) };
    private static Transform hand;
    private static Transform[,] joints;
    private static SceneView view;
    private static float radius;
    private static string side;

    static MediaPipeHandTools()
    {
        SceneView.duringSceneGui += Draw;
        EditorApplication.update += Follow;
    }

    private static string Digest(string path)
    {
        string source = File.ReadAllText(path).Replace("\r\n","\n");
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(source))).Replace("-","").ToLowerInvariant();
    }

    [MenuItem(Menu + "应用播放器更新")]
    private static void Install()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode)
        { EditorUtility.DisplayDialog("手部修正", "请先退出运行模式。", "确定"); return; }
        try
        {
            string path = null;
            foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
                if (script.GetClass() == typeof(MediaPipeAnimationPlayer))
                { path = AssetDatabase.GetAssetPath(script); break; }
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal))
                throw new IOException("找不到工程里的 MediaPipeAnimationPlayer.cs。");
            string oldHash = Digest(path), newHash = Digest(Payload);
            if (oldHash == newHash) { EditorUtility.DisplayDialog("手部修正", "已经是本版。", "确定"); return; }
            if (oldHash != InstalledV1) throw new IOException("工程里的播放器和上一版不一致。已保留本地修改。");
            string dir = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "MediaPipeScriptBackups",
                                      "hands-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string temporary = Path.Combine(dir, "update.tmp");
            File.Copy(Payload, temporary);
            File.Replace(temporary, Path.GetFullPath(path), Path.Combine(dir, "MediaPipeAnimationPlayer.cs"));
            Debug.Log("[MediaPipe Hands] 已更新，旧版备份：" + dir);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        }
        catch (Exception e) { EditorUtility.DisplayDialog("播放器更新",e.Message,"确定"); }
    }

    [MenuItem(Menu + "左手特写")]
    private static void Left() { Begin("Left"); }
    [MenuItem(Menu + "右手特写")]
    private static void Right() { Begin("Right"); }
    [MenuItem(Menu + "关闭手部特写")]
    private static void End() { hand = null; joints = null; view = null; SceneView.RepaintAll(); }

    private static void Begin(string which)
    {
        var selected = Selection.activeGameObject;
        var player = selected != null ? selected.GetComponentInParent<MediaPipeAnimationPlayer>(true) : null;
        if (player == null && selected != null) player = selected.GetComponentInChildren<MediaPipeAnimationPlayer>(true);
        if (player == null || player.rigRoot == null)
        { EditorUtility.DisplayDialog("手部特写","请先在 Hierarchy 选中挂有播放器、已设置 Rig Root 的数字人。","确定"); return; }
        var bones = new Dictionary<string,Transform>();
        foreach (Transform t in player.rigRoot.GetComponentsInChildren<Transform>(true))
            if (!bones.ContainsKey(t.name)) bones.Add(t.name,t);
        Transform Find(string name)
        {
            Transform b;
            string mapped = MediaPipeBoneMapping.MapBoneName(name, player.Format);
            if (mapped != null && bones.TryGetValue(mapped,out b)) return b;
            if (bones.TryGetValue(name,out b)) return b;
            var anim = player.rigRoot.GetComponentInParent<Animator>();
            HumanBodyBones id;
            if (anim != null && anim.avatar != null && anim.avatar.isValid && anim.isHuman &&
                Enum.TryParse(name,out id) && id != HumanBodyBones.LastBone) return anim.GetBoneTransform(id);
            return null;
        }
        var w = Find(which + "Hand");
        var m = Find(which + "MiddleProximal");
        if (w == null || m == null) { EditorUtility.DisplayDialog("手部特写","找不到手腕或中指根骨。","确定"); return; }
        joints = new Transform[5,4];
        var levels = new[] {"Proximal", "Intermediate", "Distal", "Tip"};
        for (int f=0; f<5; f++)
            for (int j=0; j<4; j++) joints[f,j] = Find(which + Digits[f] + levels[j]);
        hand=w; side=which;
        radius=Mathf.Max(.01f,Vector3.Distance(w.position,m.position) * 2.5f);
        view=SceneView.lastActiveSceneView ?? EditorWindow.GetWindow<SceneView>();
        view.pivot = m.position; view.size = radius; view.Focus(); view.Repaint();
    }

    private static void Follow()
    {
        if (hand == null || view == null || joints == null || joints[2,0] == null) return;
        Vector3 center = Vector3.Lerp(hand.position,joints[2,0].position,.88f);
        if ((center - view.pivot).sqrMagnitude > 1e-10f) { view.pivot = center; view.Repaint(); }
    }

    private static void Draw(SceneView scene)
    {
        if (scene != view || hand == null || joints == null) return;
        var oldTest=Handles.zTest; var oldColor=Handles.color;
        try
        {
            Handles.zTest=CompareFunction.Always;
            for (int f=0; f<5; f++)
            {
                Handles.color=Ink[f];
                Transform previous=hand;
                for (int j=0; j<4; j++)
                {
                    var current=joints[f,j];
                    if (current==null) break;
                    Handles.DrawAAPolyLine(3f,previous.position,current.position);
                    Handles.SphereHandleCap(0,current.position,Quaternion.identity,radius*.022f,EventType.Repaint);
                    previous=current;
                }
                var mid=joints[f,1]; var distal=joints[f,2];
                if (mid!=null && distal!=null && joints[f,3]==null)
                {
                    // This mesh has no Tip bones. Show the final joint's rotation with a dotted axis.
                    Vector3 local = RestAxis(distal,mid);
                    Handles.DrawDottedLine(distal.position,distal.position + distal.rotation*local,3f);
                }
            }
        }
        finally { Handles.color=oldColor; Handles.zTest=oldTest; }
        Handles.BeginGUI();
        GUI.Box(new Rect(8,8,350,25),(side=="Left"?"左手":"右手")+"　拇橙　食青　中绿　环粉　小紫");
        Handles.EndGUI();
    }

    private static Vector3 RestAxis(Transform distal, Transform mid)
    {
        if (distal.childCount == 1) return Quaternion.Inverse(distal.rotation) * (distal.GetChild(0).position-distal.position);
        var prefabTip=PrefabUtility.GetCorrespondingObjectFromOriginalSource(distal);
        var prefabMid=PrefabUtility.GetCorrespondingObjectFromOriginalSource(mid);
        if (prefabTip == null || prefabMid == null) return Vector3.zero;
        return Quaternion.Inverse(prefabTip.rotation) * (prefabTip.position-prefabMid.position)*.7f;
    }
}
