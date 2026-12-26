using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace Kido.SkinPhysics;

public sealed class ChainDef
{
    public string name { get; set; }
    public string kind { get; set; }
    public int attach { get; set; }
    public string attachName { get; set; }
    public int first { get; set; }
    public int count { get; set; }
    public ChainParams @params { get; set; }
    public float[] up { get; set; }
    public float[][] rest { get; set; }
    public float[][] col { get; set; }      // [collider, clearance per point..., clearance per middle...]
    public float[][] away { get; set; }     // per point 1..count: direction away from the body, or empty
    public float[][] side { get; set; }     // [index in col, resting direction of that collider xyz, side xyz per point...]
    public int parentChain { get; set; } = -1;
    public int parentNode { get; set; }
}

public sealed class ColliderDef
{
    public string name { get; set; }
    public int bone { get; set; }
    public string on { get; set; }
    public int bone2 { get; set; } = -1;    // the second end sits on another bone (between the legs)
    public string on2 { get; set; }
    public float[] a { get; set; }
    public float[] b { get; set; }
    public float r { get; set; }
}

public sealed class PartDef
{
    public string id { get; set; }
    public int vertexCount { get; set; }
    public uint hash { get; set; }
    public int boneCount { get; set; }
    public string weights { get; set; }
    public string[] nodes { get; set; }
    public List<ChainDef> chains { get; set; }
    public List<ColliderDef> colliderBones { get; set; }
    public float[][] links { get; set; }    // [strand, point, strand, point, length, collider, clearance, ...]
    public string Folder; public bool Trial;

    public Chain[] MakeChains()
    {
        var list = new Chain[chains.Count];
        for (int k = 0; k < list.Length; k++)
        {
            ChainDef d = chains[k];
            var c = new Chain { Name = d.name, P = d.@params, Attach = d.attach, ParentChain = d.parentChain, ParentNode = d.parentNode, Out = d.away == null || d.away.Length == 0 ? null : Array.ConvertAll(d.away, v => v.Length == 3 ? V(v) : Vector3.Zero), Rest = Array.ConvertAll(d.rest, V), RestUp = Vector3.Normalize(V(d.up)) };
            c.Col = Array.ConvertAll(d.col, x => (int)x[0]);
            c.ColR = Array.ConvertAll(d.col, x => x[1..]);
            if (d.side != null && d.side.Length > 0)
            {
                c.SideAxis = new Vector3[c.Col.Length]; c.SideDir = new Vector3[c.Col.Length][];
                foreach (float[] s in d.side)
                {
                    int z = (int)s[0]; c.SideAxis[z] = new Vector3(s[1], s[2], s[3]); c.SideDir[z] = new Vector3[(s.Length - 4) / 3];
                    for (int i = 0; i < c.SideDir[z].Length; i++) c.SideDir[z][i] = new Vector3(s[4 + i * 3], s[5 + i * 3], s[6 + i * 3]);
                }
            }
            if (c.P.fold > 0f)
            {
                c.Leg = colliderBones.ConvertAll(x => x.name.StartsWith("thigh") || x.name.StartsWith("calf") || x.name.StartsWith("legs")).ToArray();
                c.Thighs = new[] { colliderBones.FindIndex(x => x.name == "thighLa"), colliderBones.FindIndex(x => x.name == "thighRa") };
            }
            c.FirstTrial = Trial;
            c.Init();
            list[k] = c;
        }
        return list;
    }

    public Rig MakeRig()
    {
        var l = links == null ? Array.Empty<Link>() : Array.ConvertAll(links, x =>
        {
            var k = new Link { A = (int)x[0], I = (int)x[1], B = (int)x[2], J = (int)x[3], Length = x[4], Col = new int[(x.Length - 5) / 2], ColR = new float[(x.Length - 5) / 2] };
            for (int i = 0; i < k.Col.Length; i++) { k.Col[i] = (int)x[5 + i * 2]; k.ColR[i] = x[6 + i * 2]; }
            return k;
        });
        return new Rig(MakeChains(), l);
    }

    public static Vector3 V(float[] a) => new(a[0], a[1], a[2]);
}

public sealed class CharacterFile
{
    public int version { get; set; }
    public string character { get; set; }
    public List<PartDef> parts { get; set; }

    public static CharacterFile Read(string path)
    {
        var f = JsonSerializer.Deserialize<CharacterFile>(File.ReadAllText(path)) ?? throw new InvalidDataException("empty file");
        if (f.version != 1 && f.version != 2) throw new InvalidDataException("unknown data version " + f.version);
        foreach (PartDef p in f.parts) { p.Folder = Path.GetDirectoryName(path); p.Trial = f.version == 1; }
        return f;
    }
}

public struct VertexWeights { public int Vertex; public ushort B0, B1, B2, B3; public float W0, W1, W2, W3; }

public static class WeightFile
{
    public static VertexWeights[] Read(string path, int vertexCount, int boneCount)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        if (new string(r.ReadChars(4)) != "KPW1") throw new InvalidDataException("not a weight file");
        if (r.ReadInt32() != vertexCount) throw new InvalidDataException("vertex count differs");
        var a = new VertexWeights[r.ReadInt32()];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = new VertexWeights { Vertex = r.ReadInt32(), B0 = r.ReadUInt16(), B1 = r.ReadUInt16(), B2 = r.ReadUInt16(), B3 = r.ReadUInt16(), W0 = r.ReadSingle(), W1 = r.ReadSingle(), W2 = r.ReadSingle(), W3 = r.ReadSingle() };
            if (a[i].Vertex < 0 || a[i].Vertex >= vertexCount || Math.Max(Math.Max(a[i].B0, a[i].B1), Math.Max(a[i].B2, a[i].B3)) >= boneCount) throw new InvalidDataException("index out of range");
        }
        return a;
    }

    /// Order-dependent hash of the vertex positions: the data only fits the exact mesh it was made for.
    public static uint Hash(ReadOnlySpan<uint> words)
    {
        uint h = 2166136261;
        foreach (uint w in words) h = unchecked((h ^ w) * 16777619);
        return h;
    }
}
