using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Diz.Skinning;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using NQ = System.Numerics.Quaternion;
using NV = System.Numerics.Vector3;

namespace Kido.SkinPhysics;

/// Hair and cloth movement for the GF2 skins. The skin bundles stay as they are: when the game puts on a mesh this plugin has data for,
/// the renderer gets a copy of that mesh with extra bones, and the bones are moved here every frame. Without the plugin the skins look as before.
[BepInPlugin("com.gf2.skinpack", "kido-GF2SkinPhysics", "1.4.0")]
public sealed class Plugin : BasePlugin
{
    internal static ManualLogSource L;
    internal static ConfigEntry<bool> On;
    internal static ConfigEntry<float> Distance;

    public override void Load()
    {
        L = Log;
        On = Config.Bind("General", "Enabled", true, "물리효과 켜기/끄기 (게임 중 바로 적용). Hair and cloth physics on/off, takes effect at once.");
        Distance = Config.Bind("General", "Distance", 35f, new ConfigDescription("카메라에서 이 거리(m)보다 먼 캐릭터는 물리효과를 쉽니다. Characters farther than this many metres are not simulated.", new AcceptableValueRange<float>(5f, 100f)));
        Outfits.Load(Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? "", "data"));
        var harmony = new Harmony("com.gf2.skinpack");
        harmony.Patch(AccessTools.Method(typeof(Skin), nameof(Skin.ApplySkin)), postfix: new HarmonyMethod(typeof(Outfits), nameof(Outfits.ApplySkinPostfix)));
        ClassInjector.RegisterTypeInIl2Cpp<Ticker>();
        var go = new GameObject("GF2SkinPhysics") { hideFlags = HideFlags.HideAndDontSave };
        UnityEngine.Object.DontDestroyOnLoad(go);
        go.AddComponent<Ticker>();
        On.SettingChanged += (_, _) => L.LogInfo("physics " + (On.Value ? "on" : "off") + ".");
        L.LogInfo("ready, physics " + (On.Value ? "on" : "off") + ".");
    }
}

public sealed class Ticker : MonoBehaviour
{
    public Ticker(IntPtr p) : base(p) { }
    void LateUpdate() => Outfits.Tick(Time.deltaTime);
}

static class Outfits
{
    static readonly List<PartDef> defs = new();
    static readonly Dictionary<int, (PartDef Def, Mesh Mesh)> made = new();     // original mesh id -> copy with the extra bones
    static readonly Dictionary<int, PartDef> copies = new();                    // id of a copy -> its data
    static readonly List<Worn> worn = new();
    static readonly HashSet<string> told = new();

    /// One renderer on one character.
    sealed class Worn
    {
        public PartDef Def;
        public SkinnedMeshRenderer Renderer;
        public Transform[] Body;            // the bones the game gave it
        public Transform[] Nodes;           // ours, same order as Def.nodes
        public Chain[] Chains;
        public Rig Rig;
        public NV[] Pos; public NQ[] Rot;
        public Capsule[] Now, Before;
        public NV Origin;                   // simulation runs near zero, far from the map centre floats get coarse
        public bool Asleep = true;
        public NV Pos0; public NQ Rot0;
        public Transform Middle;
        public bool Long;
    }

    internal static void Load(string dir)
    {
        if (!Directory.Exists(dir)) { Plugin.L.LogWarning("no data folder at " + dir); return; }
        foreach (string f in Directory.GetFiles(dir, "*.json"))
        {
            try { defs.AddRange(CharacterFile.Read(f).parts); }
            catch (Exception e) { Plugin.L.LogError($"could not read {Path.GetFileName(f)}: {e.Message}"); }
        }
        Plugin.L.LogInfo($"{defs.Count} part(s) with physics data.");
    }

    internal static void ApplySkinPostfix(Skin __instance)
    {
        try { Dress(__instance?._skinnedMeshRenderer); }
        catch (Exception e) { Tell("dress", "putting physics on failed: " + e); }
    }

    static void Dress(SkinnedMeshRenderer r)
    {
        if (r == null) return;
        Mesh mesh = r.sharedMesh;
        if (mesh == null) return;
        int id = mesh.GetInstanceID();
        
        PartDef def; Mesh copy;
        if (copies.TryGetValue(id, out def)) copy = mesh;
        else if (made.TryGetValue(id, out var m) && m.Mesh != null && m.Def.vertexCount == mesh.vertexCount) (def, copy) = m;
        else
        {
            def = Find(mesh);
            if (def == null) return;
            copy = Extend(mesh, def);
            made[id] = (def, copy);
            copies[copy.GetInstanceID()] = def;
        }
        var bones = r.bones;
        if (bones == null || bones.Length < def.boneCount) return;
        var body = new Transform[def.boneCount];
        for (int i = 0; i < body.Length; i++) body[i] = bones[i];
        foreach (ChainDef c in def.chains)
            if (body[c.attach] == null) { Tell(def.id + "attach", $"{def.id}: bone {c.attachName} is missing, left without physics."); return; }

        Worn w = worn.Find(x => x.Renderer != null && x.Renderer.Pointer == r.Pointer);
        bool same = w != null && w.Def == def;
        if (same) foreach (ChainDef c in def.chains) if (w.Nodes[c.first] == null || w.Body[c.attach] == null || w.Body[c.attach].Pointer != body[c.attach].Pointer) same = false;
        if (!same)
        {
            if (w != null) { Remove(w); worn.Remove(w); }
            w = Make(def, r, body);
            worn.Add(w);
            Tell(def.id, $"{def.id}: physics on ({def.chains.Count} chains, {def.nodes.Length} bones).", false);
        }
        var all = new Il2CppReferenceArray<Transform>(body.Length + w.Nodes.Length);
        for (int i = 0; i < body.Length; i++) all[i] = body[i];
        for (int i = 0; i < w.Nodes.Length; i++) all[body.Length + i] = w.Nodes[i];
        r.sharedMesh = copy;
        r.bones = all;
        if (!same)
        {
            Bounds b = r.localBounds; b.Expand(0.8f); r.localBounds = b;       // swinging hair must not be culled early
        }
    }

    static PartDef Find(Mesh mesh)
    {
        int n = mesh.vertexCount;
        if (!defs.Exists(d => d.vertexCount == n) || !mesh.isReadable) return null;
        Vector3[] v = mesh.vertices;
        uint h = WeightFile.Hash(MemoryMarshal.Cast<Vector3, uint>(v.AsSpan()));
        PartDef def = defs.Find(d => d.vertexCount == n && d.hash == h);
        if (def == null) Tell("mesh" + n, $"a mesh with {n} vertices looks like {defs.Find(d => d.vertexCount == n).id} but its shape differs; it stays without physics until the data is rebuilt.");
        else if (mesh.bindposes.Length != def.boneCount) { Tell("bind" + n, $"{def.id}: bone count differs, left without physics."); return null; }
        return def;
    }

    static Mesh Extend(Mesh src, PartDef def)
    {
        var mesh = UnityEngine.Object.Instantiate(src);
        mesh.name = src.name + "_physics";
        mesh.hideFlags = HideFlags.HideAndDontSave;
        Matrix4x4[] old = src.bindposes;
        var bind = new Matrix4x4[def.boneCount + def.nodes.Length];
        Array.Copy(old, bind, old.Length);
        foreach (ChainDef c in def.chains)
            for (int i = 0; i < c.count; i++)
                bind[def.boneCount + c.first + i] = Matrix4x4.Translate(-new Vector3(c.rest[i][0], c.rest[i][1], c.rest[i][2])) * old[c.attach];
        BoneWeight[] bw = src.boneWeights;
        foreach (VertexWeights x in WeightFile.Read(Path.Combine(def.Folder, def.weights), def.vertexCount, bind.Length))
            bw[x.Vertex] = new BoneWeight { boneIndex0 = x.B0, boneIndex1 = x.B1, boneIndex2 = x.B2, boneIndex3 = x.B3, weight0 = x.W0, weight1 = x.W1, weight2 = x.W2, weight3 = x.W3 };
        mesh.bindposes = bind;
        mesh.boneWeights = bw;
        return mesh;
    }

    static Worn Make(PartDef def, SkinnedMeshRenderer r, Transform[] body)
    {
        var w = new Worn { Def = def, Renderer = r, Body = body, Nodes = new Transform[def.nodes.Length], Rig = def.MakeRig(), Pos = new NV[def.chains.Count], Rot = new NQ[def.chains.Count], Now = new Capsule[def.colliderBones.Count], Before = new Capsule[def.colliderBones.Count] };
        w.Chains = w.Rig.Chains;
        int layer = r.gameObject.layer;
        foreach (ChainDef c in def.chains)
        {
            Transform parent = body[c.attach]; float[] from = null;
            if (c.parentChain >= 0) { ChainDef p = def.chains[c.parentChain]; parent = w.Nodes[p.first + c.parentNode]; from = p.rest[c.parentNode]; }
            for (int i = 0; i < c.count; i++)
            {
                var go = new GameObject(def.nodes[c.first + i]) { layer = layer };
                Transform t = go.transform;
                t.SetParent(parent, false);
                float[] a = c.rest[i], b = i > 0 ? c.rest[i - 1] : from;
                t.localPosition = b == null ? new Vector3(a[0], a[1], a[2]) : new Vector3(a[0] - b[0], a[1] - b[1], a[2] - b[2]);
                t.localRotation = Quaternion.identity;
                w.Nodes[c.first + i] = t;
                parent = t;
            }
            if (c.kind is "long hair" or "sheet") w.Long = true;
        }
        w.Middle = body[def.chains[0].attach];
        return w;
    }

    static void Remove(Worn w)
    {
        foreach (ChainDef c in w.Def.chains)
            if (w.Nodes[c.first] != null) UnityEngine.Object.Destroy(w.Nodes[c.first].gameObject);
    }

    // ───────────── every frame ─────────────

    internal static void Tick(float dt)
    {
        if (worn.Count == 0) return;
        Camera cam = Camera.main;
        bool on = Plugin.On.Value; float far = Plugin.Distance.Value;
        for (int k = worn.Count - 1; k >= 0; k--)
        {
            Worn w = worn[k];
            try
            {
                if (w.Renderer == null || w.Middle == null) { Remove(w); worn.RemoveAt(k); continue; }
                bool run = on && dt > 0f && w.Renderer.enabled && w.Renderer.gameObject.activeInHierarchy && w.Renderer.isVisible;
                if (run && cam != null) run = (cam.transform.position - w.Middle.position).sqrMagnitude < far * far;
                if (!run) { if (!w.Asleep && (dt > 0f || !on)) Rest(w); continue; }
                Move(w, dt);
            }
            catch (Exception e) { Tell("tick" + w.Def.id, $"{w.Def.id}: stopped after an error: {e}"); Remove(w); worn.RemoveAt(k); }
        }
    }

    static void Rest(Worn w)
    {
        foreach (Transform t in w.Nodes) if (t != null) t.localRotation = Quaternion.identity;
        foreach (Chain c in w.Chains) c.Reset();
        for (int i = 0; i < w.Before.Length; i++) w.Before[i].On = false;
        w.Asleep = true;
    }

    static void Move(Worn w, float dt)
    {
        NV mid = N(w.Middle.position);
        if (w.Asleep) { w.Origin = mid; w.Asleep = false; }
        else if ((mid - w.Origin).LengthSquared() > 400f)
        {
            NV by = w.Origin - mid; w.Origin = mid;
            foreach (Chain c in w.Chains) c.Shift(by);
            for (int i = 0; i < w.Now.Length; i++) { w.Now[i].A += by; w.Now[i].B += by; }
        }
        Array.Copy(w.Now, w.Before, w.Now.Length);
        for (int i = 0; i < w.Now.Length; i++)
        {
            ColliderDef d = w.Def.colliderBones[i];
            Transform t = d.bone < 0 ? null : w.Body[d.bone];
            if (t == null) { w.Now[i].On = false; continue; }
            w.Now[i].A = N(t.TransformPoint(new Vector3(d.a[0], d.a[1], d.a[2]))) - w.Origin;
            if (d.bone2 >= 0) { t = w.Body[d.bone2]; if (t == null) { w.Now[i].On = false; continue; } }
            w.Now[i].B = N(t.TransformPoint(new Vector3(d.b[0], d.b[1], d.b[2]))) - w.Origin;
            w.Now[i].On = true;
        }
        bool ground = false; NV gp = default, gn = NV.UnitY;
        if (w.Long)
        {
            // terrain and detailed level colliders only, never the player's own
            if (Physics.Raycast(w.Middle.position + Vector3.up * 0.3f, Vector3.down, out RaycastHit hit, 2.6f, (1 << 11) | (1 << 12)) && hit.normal.y > 0.6f)
            { ground = true; gp = N(hit.point) - w.Origin; gn = N(hit.normal); }
        }
        int steps = Math.Clamp((int)MathF.Ceiling(dt * 100f), 1, 8);
        for (int k = 0; k < w.Chains.Length; k++)
        {
            Chain c = w.Chains[k];
            Transform a = w.Body[c.Attach];
            if (k > 0 && w.Chains[k - 1].Attach == c.Attach) { w.Pos[k] = w.Pos0; w.Rot[k] = w.Rot0; c.Scale = w.Chains[k - 1].Scale; continue; }
            w.Rot0 = w.Rot[k] = N(a.rotation); w.Pos0 = w.Pos[k] = N(a.position) - w.Origin;
            c.Scale = MathF.Max(0.01f, MathF.Abs(a.lossyScale.x));
        }
        w.Rig.Tick(w.Pos, w.Rot, dt, steps, w.Now, w.Before, ground, gp, gn);
        for (int k = 0; k < w.Chains.Length; k++)
        {
            Chain c = w.Chains[k]; ChainDef d = w.Def.chains[k];
            NQ up = w.Rot[k];
            for (int i = 0; i < c.Bones; i++)
            {
                NQ q = NQ.Normalize(NQ.Inverse(up) * c.Rot[i]); up = c.Rot[i];
                w.Nodes[d.first + i].localRotation = new Quaternion(q.X, q.Y, q.Z, q.W);
            }
        }
    }

    static NV N(Vector3 v) => new(v.x, v.y, v.z);
    static NQ N(Quaternion q) => new(q.x, q.y, q.z, q.w);

    static void Tell(string key, string text, bool warn = true)
    {
        if (!told.Add(key)) return;
        if (warn) Plugin.L.LogWarning(text); else Plugin.L.LogInfo(text);
    }
}
