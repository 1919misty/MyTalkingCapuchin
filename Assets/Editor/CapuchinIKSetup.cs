// CapuchinIKSetup.cs  (Assets/Editor/)
// Menu: Tools > Capuchin > Setup IK Rig
// Requires the Animation Rigging package.
//
// Bone names in CAPUCHIN.prefab are generic (Bone.001 ... Bone.033), so the limb
// chains are explicit here. Verified against the prefab hierarchy:
//   Bone.003 -> Bone.005 -> Bone.006 -> Bone.007 -> Bone.008 -> Bone.009 (hand, 3 fingers)
//   Bone.003 -> Bone.004 -> Bone.020 -> Bone.021 (hand, 3 fingers)
//   Bone.003 -> Bone.032 -> Bone.033 -> Bone.033_end
// Two Bone IK needs root -> mid -> tip, where mid is the elbow/knee and tip is the wrist/ankle.

using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations.Rigging;

public static class CapuchinIKSetup
{
    const string PrefabPath = "Assets/CAPUCHIN.prefab";

    struct ChainDef
    {
        public string label, root, mid, tip;
    }

    static readonly ChainDef[] Chains =
    {
        new ChainDef { label = "Hand_A", root = "Bone.006", mid = "Bone.007", tip = "Bone.008" },
        new ChainDef { label = "Hand_B", root = "Bone.003", mid = "Bone.004", tip = "Bone.020" },
    };

    [MenuItem("Tools/Capuchin/Setup IK Rig")]
    public static void Setup()
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
        if (prefab == null) { Debug.LogError("[CapuchinIK] CAPUCHIN.prefab not found at " + PrefabPath); return; }

        var root = PrefabUtility.LoadPrefabContents(PrefabPath);
        try
        {
            Cleanup(root);
            BuildRig(root);
            var saved = PrefabUtility.SaveAsPrefabAsset(root, PrefabPath);
            if (saved == null) Debug.LogError("[CapuchinIK] SaveAsPrefabAsset returned null - rig NOT saved.");
        }
        finally
        {
            PrefabUtility.UnloadPrefabContents(root);
        }
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        // Verify the rig actually persisted on disk
        var check = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
        int ikCount = check != null ? check.GetComponentsInChildren<Transform>(true).Count(t => t.name.StartsWith("IK_Target_")) : 0;
        if (ikCount > 0) Debug.Log($"[CapuchinIK] Saved OK - {ikCount} IK targets found in {PrefabPath}.");
        else Debug.LogError($"[CapuchinIK] Rig was NOT saved into {PrefabPath} (0 IK targets on disk).");
    }

    static Transform FindDeep(Transform t, string name)
    {
        if (t.name == name) return t;
        foreach (Transform c in t)
        {
            var r = FindDeep(c, name);
            if (r != null) return r;
        }
        return null;
    }

    static void Cleanup(GameObject root)
    {
        var toDelete = new List<GameObject>();
        foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
        {
            if (t == root.transform) continue;
            if (t.name == "IK_Rig" || t.name.StartsWith("IK_Target_") || t.name.StartsWith("IK_Hint_"))
                toDelete.Add(t.gameObject);
        }
        foreach (var go in toDelete) Object.DestroyImmediate(go);

        var rb = root.GetComponent<RigBuilder>();
        if (rb != null) Object.DestroyImmediate(rb);
    }

    static void BuildRig(GameObject root)
    {
        // RigBuilder needs an Animator on the same GameObject
        if (root.GetComponent<Animator>() == null)
        {
            var anim = root.AddComponent<Animator>();
            anim.applyRootMotion = false;
            anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        }

        // Bone.003 is arm B's upper arm, but Bone.005 (arm A) and Bone.032 (tail) are parented
        // under it. Move them up to Bone.002 with the same world pose so IK_B only drives arm B.
        var b2 = FindDeep(root.transform, "Bone.002");
        var b3 = FindDeep(root.transform, "Bone.003");
        if (b2 != null && b3 != null)
        {
            foreach (var n in new[] { "Bone.005", "Bone.032" })
            {
                var t = FindDeep(root.transform, n);
                if (t != null && t.parent == b3) t.SetParent(b2, true);
            }
        }

        var rigGO = new GameObject("IK_Rig");
        rigGO.transform.SetParent(root.transform, false);
        rigGO.transform.localPosition = Vector3.zero;
        rigGO.transform.localRotation = Quaternion.identity;
        rigGO.transform.localScale = Vector3.one;
        var rig = rigGO.AddComponent<Rig>();

        var rigBuilder = root.AddComponent<RigBuilder>();
        rigBuilder.layers.Clear();

        var report = new System.Text.StringBuilder("[CapuchinIK] Built IK for:\n");

        foreach (var def in Chains)
        {
            var a = FindDeep(root.transform, def.root);
            var m = FindDeep(root.transform, def.mid);
            var t = FindDeep(root.transform, def.tip);
            if (a == null || m == null || t == null)
            {
                Debug.LogError($"[CapuchinIK] {def.label}: missing bone ({def.root}/{def.mid}/{def.tip})");
                continue;
            }
            if (!m.IsChildOf(a) || !t.IsChildOf(m))
            {
                Debug.LogError($"[CapuchinIK] {def.label}: chain is not root -> mid -> tip ({a.name} -> {m.name} -> {t.name})");
                continue;
            }

            // IK target sits exactly on the wrist/ankle (the tip bone)
            var target = new GameObject($"IK_Target_{def.label}").transform;
            target.SetParent(root.transform, true);
            target.position = t.position;
            target.rotation = t.rotation;

            // Pole hint: put it on the side the elbow/knee already bends toward.
            Vector3 ab = t.position - a.position;
            float len = ab.magnitude;
            float proj = Mathf.Clamp01(Vector3.Dot(m.position - a.position, ab) / Mathf.Max(ab.sqrMagnitude, 1e-6f));
            Vector3 onLine = a.position + ab * proj;
            Vector3 bendDir = m.position - onLine;
            if (bendDir.sqrMagnitude < 1e-6f)
                bendDir = m.forward;
            bendDir.Normalize();

            var hint = new GameObject($"IK_Hint_{def.label}").transform;
            hint.SetParent(root.transform, true);
            hint.position = m.position + bendDir * (len * 0.6f);
            hint.rotation = m.rotation;

            var cGO = new GameObject($"IK_{def.label}");
            cGO.transform.SetParent(rigGO.transform, false);
            var c = cGO.AddComponent<TwoBoneIKConstraint>();
            c.data.root = a;
            c.data.mid = m;
            c.data.tip = t;
            c.data.target = target;
            c.data.hint = hint;
            c.data.targetPositionWeight = 1f;
            c.data.targetRotationWeight = 1f;
            c.data.hintWeight = 1f;
            c.weight = 1f;

            report.AppendLine($"  {def.label}: {a.name} -> {m.name} -> {t.name}  (upper {Vector3.Distance(a.position, m.position):F2}, lower {Vector3.Distance(m.position, t.position):F2})");
            report.AppendLine($"    target at {target.position}, hint at {hint.position}");
        }

        rigBuilder.layers.Add(new RigLayer(rig));
        Debug.Log(report.ToString());
    }
}
