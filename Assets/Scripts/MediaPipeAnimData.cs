using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// JSON data model for MediaPipe animation export.
/// Supports two formats: Unity HumanBodyBones naming and Blender Rigify naming.
/// </summary>

[Serializable]
public class MediaPipeAnimData
{
    public string sample_id;
    public string word;
    public float fps;
    public int total_frames;
    public List<MediaPipeAnimFrame> frames;
}

[Serializable]
public class MediaPipeAnimFrame
{
    public int frame_index;
    public float timestamp;
    public bool is_keyframe;
    public List<MediaPipeBonePose> bone_poses;
    public List<MediaPipeBlendshape> blendshapes;
}

[Serializable]
public class MediaPipeBonePose
{
    public string bone_name;
    // Format 1 (Unity): local_position [x,y,z], local_rotation [x,y,z,w]
    public float[] local_position;
    public float[] local_rotation;
    // Format 2 (Blender): location [x,y,z], rotation_quaternion [w,x,y,z], rotation_euler [x,y,z] radians
    public float[] location;
    public float[] rotation_quaternion;
    public float[] rotation_euler;

    public bool HasRotation => local_rotation != null || rotation_quaternion != null || rotation_euler != null;
    public bool HasPosition => local_position != null || location != null;
}

[Serializable]
public class MediaPipeBlendshape
{
    public string name;
    public float weight;
}

/// <summary>
/// Animation format type, auto-detected from JSON content.
/// </summary>
public enum MediaPipeFormat
{
    Unity,      // HumanBodyBones names, local_rotation [x,y,z,w]
    Blender     // Rigify control bone names, rotation_quaternion [w,x,y,z]
}

/// <summary>
/// Static bone name mappings from JSON bone names to model bone names.
/// The model uses Blender Rigify deform bone naming.
/// </summary>
public static class MediaPipeBoneMapping
{
    // Format 1: Unity HumanBodyBones -> DEF-/ORG- deform bone names (bound to SkinnedMeshRenderer)
    private static readonly Dictionary<string, string> UnityMap = new Dictionary<string, string>
    {
        {"Hips", "ORG-spine"},
        {"Spine", "ORG-spine.001"},
        {"Chest", "ORG-spine.002"},
        {"UpperChest", "ORG-spine.003"},
        {"Neck", "DEF-spine.004"},
        {"Head", "DEF-spine.006"},
        {"LeftShoulder", "DEF-shoulder.L"},
        {"RightShoulder", "DEF-shoulder.R"},
        {"LeftUpperArm", "DEF-upper_arm.L"},
        {"RightUpperArm", "DEF-upper_arm.R"},
        {"LeftLowerArm", "DEF-forearm.L"},
        {"RightLowerArm", "DEF-forearm.R"},
        {"LeftHand", "DEF-hand.L"},
        {"RightHand", "DEF-hand.R"},
        {"LeftUpperLeg", "ORG-thigh.L"},
        {"RightUpperLeg", "ORG-thigh.R"},
        {"LeftLowerLeg", "ORG-shin.L"},
        {"RightLowerLeg", "ORG-shin.R"},
        {"LeftFoot", "ORG-foot.L"},
        {"RightFoot", "ORG-foot.R"},
        {"LeftToes", "ORG-toe.L"},
        {"RightToes", "ORG-toe.R"},
        // Left fingers
        {"LeftThumbProximal", "DEF-thumb.01.L"},
        {"LeftThumbIntermediate", "DEF-thumb.02.L"},
        {"LeftThumbDistal", "DEF-thumb.03.L"},
        {"LeftIndexProximal", "DEF-f_index.01.L"},
        {"LeftIndexIntermediate", "DEF-f_index.02.L"},
        {"LeftIndexDistal", "DEF-f_index.03.L"},
        {"LeftMiddleProximal", "DEF-f_middle.01.L"},
        {"LeftMiddleIntermediate", "DEF-f_middle.02.L"},
        {"LeftMiddleDistal", "DEF-f_middle.03.L"},
        {"LeftRingProximal", "DEF-f_ring.01.L"},
        {"LeftRingIntermediate", "DEF-f_ring.02.L"},
        {"LeftRingDistal", "DEF-f_ring.03.L"},
        {"LeftLittleProximal", "DEF-f_pinky.01.L"},
        {"LeftLittleIntermediate", "DEF-f_pinky.02.L"},
        {"LeftLittleDistal", "DEF-f_pinky.03.L"},
        // Right fingers
        {"RightThumbProximal", "DEF-thumb.01.R"},
        {"RightThumbIntermediate", "DEF-thumb.02.R"},
        {"RightThumbDistal", "DEF-thumb.03.R"},
        {"RightIndexProximal", "DEF-f_index.01.R"},
        {"RightIndexIntermediate", "DEF-f_index.02.R"},
        {"RightIndexDistal", "DEF-f_index.03.R"},
        {"RightMiddleProximal", "DEF-f_middle.01.R"},
        {"RightMiddleIntermediate", "DEF-f_middle.02.R"},
        {"RightMiddleDistal", "DEF-f_middle.03.R"},
        {"RightRingProximal", "DEF-f_ring.01.R"},
        {"RightRingIntermediate", "DEF-f_ring.02.R"},
        {"RightRingDistal", "DEF-f_ring.03.R"},
        {"RightLittleProximal", "DEF-f_pinky.01.R"},
        {"RightLittleIntermediate", "DEF-f_pinky.02.R"},
        {"RightLittleDistal", "DEF-f_pinky.03.R"},
    };

    // Format 2: Blender Rigify control bones -> DEF- deform bone names
    private static readonly Dictionary<string, string> BlenderMap = new Dictionary<string, string>
    {
        {"MCH-ROT-head", "DEF-spine.006"},
        {"MCH-ROT-neck", "DEF-spine.004"},
        {"ORG-upper_arm.R", "DEF-upper_arm.R"},
        {"ORG-forearm.R", "DEF-forearm.R"},
        {"ORG-hand.R", "DEF-hand.R"},
        {"ORG-upper_arm.L", "DEF-upper_arm.L"},
        {"ORG-forearm.L", "DEF-forearm.L"},
        {"ORG-hand.L", "DEF-hand.L"},
        // Left fingers: _master -> .01, _drv -> .02
        {"thumb.01_master.L", "DEF-thumb.01.L"},
        {"thumb.02_drv.L", "DEF-thumb.02.L"},
        {"f_index.01_master.L", "DEF-f_index.01.L"},
        {"f_index.02_drv.L", "DEF-f_index.02.L"},
        {"f_middle.01_master.L", "DEF-f_middle.01.L"},
        {"f_middle.02_drv.L", "DEF-f_middle.02.L"},
        {"f_ring.01_master.L", "DEF-f_ring.01.L"},
        {"f_ring.02_drv.L", "DEF-f_ring.02.L"},
        {"f_pinky.01_master.L", "DEF-f_pinky.01.L"},
        {"f_pinky.02_drv.L", "DEF-f_pinky.02.L"},
        // Right fingers
        {"thumb.01_master.R", "DEF-thumb.01.R"},
        {"thumb.02_drv.R", "DEF-thumb.02.R"},
        {"f_index.01_master.R", "DEF-f_index.01.R"},
        {"f_index.02_drv.R", "DEF-f_index.02.R"},
        {"f_middle.01_master.R", "DEF-f_middle.01.R"},
        {"f_middle.02_drv.R", "DEF-f_middle.02.R"},
        {"f_ring.01_master.R", "DEF-f_ring.01.R"},
        {"f_ring.02_drv.R", "DEF-f_ring.02.R"},
        {"f_pinky.01_master.R", "DEF-f_pinky.01.R"},
        {"f_pinky.02_drv.R", "DEF-f_pinky.02.R"},
        {"jaw_master", "DEF-jaw"},
    };

    // Blendshape name mapping: JSON name -> model blendshape name
    private static readonly Dictionary<string, string> BlendshapeMap = new Dictionary<string, string>
    {
        {"JawOpen", "open_mouth"},
    };

    /// <summary>
    /// Map a JSON bone name to the model's bone name.
    /// Returns null for bones that should be skipped (IK targets, etc).
    /// </summary>
    public static string MapBoneName(string jsonBoneName, MediaPipeFormat format)
    {
        var map = format == MediaPipeFormat.Unity ? UnityMap : BlenderMap;
        if (map.TryGetValue(jsonBoneName, out var modelBoneName))
            return modelBoneName;
        return null;
    }

    /// <summary>
    /// Map a JSON blendshape name to the model's blendshape name.
    /// Falls back to the original name if no mapping exists.
    /// </summary>
    public static string MapBlendshapeName(string jsonName)
    {
        if (BlendshapeMap.TryGetValue(jsonName, out var modelName))
            return modelName;
        return jsonName;
    }

    /// <summary>
    /// Detect the JSON format from the first frame's bone pose data.
    /// </summary>
    public static MediaPipeFormat DetectFormat(MediaPipeAnimData data)
    {
        if (data?.frames == null || data.frames.Count == 0)
            return MediaPipeFormat.Unity;

        var firstFrame = data.frames[0];
        if (firstFrame?.bone_poses == null || firstFrame.bone_poses.Count == 0)
            return MediaPipeFormat.Unity;

        var firstPose = firstFrame.bone_poses[0];
        if (firstPose.rotation_quaternion != null || firstPose.rotation_euler != null || firstPose.location != null)
            return MediaPipeFormat.Blender;
        return MediaPipeFormat.Unity;
    }
}
