using System;
using System.Collections.Generic;
using System.Numerics;

namespace Kido.SkinPhysics;

/// Feel of one chain. Frequencies are rad/s, everything else is per second.
public sealed class ChainParams
{
    public float k0 { get; set; }       // spring towards the resting shape at the root
    public float k1 { get; set; }       // the same at the tip
    public float drag { get; set; }     // air resistance (world)
    public float follow { get; set; }   // how fast swing relative to the body dies out
    public float grav { get; set; }     // share of gravity
    public float carry { get; set; }    // share of the body's own motion the strand simply goes along with, 0 = full inertia
    public float lim { get; set; }      // largest bend away from the resting direction in degrees, 0 = free
    public float down { get; set; }     // 0 = hangs in its modelled direction, 1 = hangs straight down whatever the pose it was modelled in
    public float limb { get; set; }     // 1 = the modelled direction belongs to the limb (sleeves), 0 = to the upright body
    public float fold { get; set; }
    public float floor { get; set; } = 1f;  // 0 = the ground does not hold it up (round skirts would crumple when crouching)
    public float r { get; set; }        // thickness for collisions in metres
}

public struct Capsule { public Vector3 A, B; public float R; public bool On; }

/// One strand: node 0 is pinned to a body bone, the last point is only an end point for the last bone.
public sealed class Chain
{
    public string Name;
    public ChainParams P;
    public int Attach;
    public Vector3[] Rest;              // positions in the attach bone's space (rest rotation = identity)
    public Vector3 RestUp;              // world up at rest, in the attach bone's space
    public int ParentChain = -1, ParentNode;    // a branch hangs on a node of another strand
    public int[] Col = Array.Empty<int>();
    public float[][] ColR = Array.Empty<float[]>();
    public float Scale = 1f;
    public Vector3[] Out;               // per point: which way is away from the body it rests on (zero = free), in the attach bone's space

    public bool Linked;
    public bool[] Leg;                  // per collider of the mesh: belongs to a leg (only for skirts with fold > 0)
    public int[] Thighs;
    float legs = 1f;                    // a floor-long skirt lets go of legs that are pulled up all the way, it has no room to go

    void Fold(Capsule[] now)
    {
        if (Leg == null) return;
        float top = 0f; Vector3 down = -Vector3.Transform(RestUp, lastRot);
        foreach (int k in Thighs) { Vector3 d = now[k].B - now[k].A; float l = d.Length(); if (now[k].On && l > 1e-4f) top = MathF.Max(top, MathF.Acos(Math.Clamp(Vector3.Dot(d, down) / l, -1f, 1f)) * 57.3f); }
        float t = Math.Clamp((top - 52f) / 22f, 0f, 1f); legs = 1f - t * t * (3f - 2f * t);
    }
    public float Hold(int collider) => Leg != null && Leg[collider] ? legs : 1f;
    public bool FirstTrial;             // data of the approved OTs-14 trial keeps the feel it was approved with
    public Vector3[] SideAxis;          // per collider: its resting direction, zero = no side
    public Vector3[][] SideDir;         // per collider and point: on which side of it the cloth belongs (attach bone's space)
    public Vector3[] X, Old;
    public Quaternion[] Rot;
    Vector3[] vel, free;
    public static float Tug = 0.9f;
    float[] len;
    Vector3 lastPos; Quaternion lastRot; bool ready;

    public int Bones => Rest.Length - 1;

    public void Init()
    {
        int n = Rest.Length;
        X = new Vector3[n]; Old = new Vector3[n]; vel = new Vector3[n]; free = new Vector3[n]; Rot = new Quaternion[n - 1]; len = new float[n];
        for (int i = 1; i < n; i++) len[i] = (Rest[i] - Rest[i - 1]).Length();
        ready = false;
    }

    public void Reset() => ready = false;

    public bool NeedsSnap(Vector3 pos, float dt) => !ready || dt > 0.25f || (pos - lastPos).Length() > 1.5f;

    public void Snap(Vector3 pos, Quaternion rot)
    {
        for (int i = 0; i < X.Length; i++) { X[i] = pos + Vector3.Transform(Rest[i] * Scale, rot); vel[i] = Vector3.Zero; }
        for (int i = 0; i < Rot.Length; i++) Rot[i] = rot;
        lastPos = pos; lastRot = rot; ready = true; havePrev = false;
    }

    /// Moves the stored state when the coordinate origin is moved.
    public void Shift(Vector3 by)
    {
        if (!ready) return;
        for (int i = 0; i < X.Length; i++) X[i] += by;
        lastPos += by;
    }

    /// One substep of the way from the last frame to this one.
    public void Sub(Vector3 pos, Quaternion rot, float dt, float h, float t, Capsule[] now, Capsule[] before, bool ground, Vector3 gp, Vector3 gn)
        => Step(Vector3.Lerp(lastPos, pos, t), Quaternion.Slerp(lastRot, rot, t), (pos - lastPos) / dt, h, now, before, t, ground, gp, gn);

    public void End(Vector3 pos, Quaternion rot)
    {
        lastPos = pos; lastRot = rot;
        for (int i = 0; i < X.Length; i++)
            if (!Finite(X[i])) { Snap(pos, rot); return; }
        Rotations(rot);
    }

    /// After neighbours pulled on the points: lengths and body contact again, and the correction becomes speed.
    public void Settle(Vector3[] was, float h, Capsule[] now, Capsule[] before, float t)
    {
        Lengths(X, 2);
        for (int i = 1; i < X.Length; i++)
        {
            float l = len[i] * Scale;
            Vector3 x = Keep(X[i - 1], X[i], l, X[i] + Vector3.UnitY * -l);
            if (Collide(i, ref x, now, before, t) | Outside(i, ref x, subPos, subRot)) x = Keep(X[i - 1], x, l, x);
            vel[i] = Calm(vel[i] + (x - was[i]) * (0.8f / h), vel[i], subVel);
            X[i] = x;
        }
    }

    Vector3[] acc, dir; float[] lam, diag, jit;

    /// Moves the points so that all pieces have their length again, all at once and with equal give and take (tridiagonal solve).
    void Lengths(Vector3[] x, int rounds)
    {
        int n = x.Length;
        for (int it = 0; it < rounds; it++)
        {
            float worst = 0f;
            for (int i = 1; i < n; i++)
            {
                Vector3 d = x[i] - x[i - 1]; float m = d.Length(), c = m - len[i] * Scale;
                dir[i] = m > 1e-6f ? d / m : -Vector3.UnitY; lam[i] = -c; worst = MathF.Max(worst, MathF.Abs(c));
                float a = i == 1 ? 1f : 2.0001f;
                if (i > 1) { float o = -Vector3.Dot(dir[i], dir[i - 1]), q = o / diag[i - 1]; a -= q * o; lam[i] -= q * lam[i - 1]; }
                diag[i] = a;
            }
            if (worst < 1e-6f) return;
            for (int i = n - 1; i >= 1; i--)
            {
                if (i < n - 1) lam[i] += Vector3.Dot(dir[i], dir[i + 1]) * lam[i + 1];
                lam[i] /= diag[i];
            }
            for (int i = 1; i < n; i++) x[i] += dir[i] * lam[i] - (i < n - 1 ? dir[i + 1] * lam[i + 1] : Vector3.Zero);
        }
    }

    /// Every force acts on both ends of a piece, so the strand cannot gain energy by itself and comes to rest.
    void Step2(Vector3 pos, Quaternion rot, Vector3 pinVel, float h, Capsule[] now, Capsule[] before, float t, bool ground, Vector3 gp, Vector3 gn)
    {
        int n = X.Length; subPos = pos; subRot = rot; subVel = pinVel;
        Fold(now);
        if (acc == null) { acc = new Vector3[n]; dir = new Vector3[n + 1]; lam = new float[n + 1]; diag = new float[n + 1]; jit = new float[n]; }
        Array.Copy(X, Old, n); ground &= P.floor > 0f;
        X[0] = pos + Vector3.Transform(Rest[0] * Scale, rot);
        Quaternion upright = P.limb > 0f ? rot : Quaternion.Normalize(FromTo(Vector3.Transform(RestUp, rot), Vector3.UnitY) * rot);
        float air = MathF.Exp(-P.drag * h), lying = Math.Clamp((0.6f - Vector3.Transform(RestUp, rot).Y) / 0.4f, 0f, 1f),   // lying down, strands rest on body and ground and settle quickly
            body = 1f - MathF.Exp(-(P.follow + 12f * lying) * h);
        Vector3 omega = AngularVelocity(rot, h), pinStep = X[0] - Old[0];
        for (int i = 1; i < n; i++)
        {
            Vector3 along = (pinStep + Vector3.Cross(omega * h, X[i] - X[0])) * P.carry;
            X[i] += along; Old[i] += along; acc[i] = Vector3.Zero;
        }
        for (int i = 1; i < n; i++)
        {
            float l = len[i] * Scale, f = n <= 2 ? 0f : (i - 1) / (float)(n - 2), w = P.k0 + (P.k1 - P.k0) * MathF.Sqrt(f);
            Vector3 off = (Rest[i] - Rest[i - 1]) * Scale, hang = Vector3.Transform(off, upright) / MathF.Max(l, 1e-5f);
            if (P.down > 0f) { hang = Vector3.Lerp(hang, -Vector3.UnitY, P.down); float hl = hang.Length(); hang = hl > 1e-4f ? hang / hl : -Vector3.UnitY; }
            // the weight of everything below pulls along this piece; at rest all of it is in balance whatever the modelled shape
            Vector3 g = hang * (9.81f * P.grav * (n - i));
            Vector3 s = (X[i - 1] + Vector3.Transform(off, rot) - X[i]) * (w * w / (1f + 2f * h * w + 2f * h * h * w * w));
            acc[i] += g + s; if (i > 1) acc[i - 1] -= g + s;
        }
        for (int i = 1; i < n; i++)
        {
            Vector3 v = vel[i], carried = (pinVel + Vector3.Cross(omega, X[i] - pos)) * (1f - P.carry);
            v = (v + (carried - v) * body) * air + acc[i] * h;
            float speed = v.Length(); if (speed > 25f) v *= 25f / speed;
            X[i] += v * h;
        }
        Middles(now, before, t);
        Lengths(X, 3);
        Array.Copy(X, free, n);
        for (int i = 1; i < n; i++)
        {
            float l = len[i] * Scale; Vector3 x = Keep(X[i - 1], X[i], l, X[i - 1] - Vector3.UnitY * l);
            bool touched = false; int most = 0;
            if (P.lim > 0f) x = Limit(X[i - 1], x, l, Vector3.Transform((Rest[i] - Rest[i - 1]) * Scale, rot), P.lim);
            for (int pass = 0; pass < 2; pass++)
            {
                bool hit = Collide(i, ref x, now, before, t); if (Outside(i, ref x, pos, rot)) { hit = true; hits++; }
                if (ground)
                {
                    float d = Vector3.Dot(x - gp, gn) - P.r - 0.004f;
                    if (d < 0f && d > -1.2f) { x -= gn * d; hit = true; hits = 2; }
                }
                if (!hit) break;
                most = Math.Max(most, hits); touched = true; x = Keep(X[i - 1], x, l, x);
            }
            Vector3 nv = (x - Old[i]) / h, fv = (free[i] - Old[i]) / h, own = pinVel * (1f - P.carry);
            if ((x - free[i]).LengthSquared() > 1e-12f) nv = Calm(nv, fv, own);
            if (touched) nv = Vector3.Lerp(nv, own, 1f - MathF.Exp((most > 1 ? -120f : Linked ? -30f : -20f) * h));      // held between two things: no speed left
            // speed that keeps turning round from one moment to the next is trembling, not swinging
            Vector3 was = vel[i] - own, rel = nv - own;
            jit[i] = Vector3.Dot(was, rel) < 0f && rel.LengthSquared() > 0.0025f ? MathF.Min(jit[i] + 0.2f, 1f) : jit[i] * MathF.Exp(-1.5f * h);
            nv -= rel * (1f - MathF.Exp(-150f * jit[i] * h));
            subVel = own; vel[i] = nv; X[i] = x;
        }
    }

    void Step(Vector3 pos, Quaternion rot, Vector3 pinVel, float h, Capsule[] now, Capsule[] before, float t, bool ground, Vector3 gp, Vector3 gn)
    {
        if (!FirstTrial) { Step2(pos, rot, pinVel, h, now, before, t, ground, gp, gn); return; }
        int n = X.Length; subPos = pos; subRot = rot; subVel = pinVel;
        Array.Copy(X, Old, n);
        X[0] = pos + Vector3.Transform(Rest[0] * Scale, rot);
        // Every piece hangs in its resting direction as seen with the body upright, so standing still changes nothing
        // and leaning or raising an arm lets it fall towards the ground.
        Quaternion upright = P.limb > 0f ? rot : Quaternion.Normalize(FromTo(Vector3.Transform(RestUp, rot), Vector3.UnitY) * rot);
        Quaternion frame = rot;
        float air = MathF.Exp(-P.drag * h), body = 1f - MathF.Exp(-P.follow * h);
        Vector3 omega = AngularVelocity(rot, h), pinStep = X[0] - Old[0];
        for (int i = 1; i < n; i++)
        {
            Vector3 along = (pinStep + Vector3.Cross(omega * h, X[i] - X[0])) * P.carry;
            X[i] += along; Old[i] += along;
        }
        for (int i = 1; i < n; i++)
        {
            float l = len[i] * Scale, f = n <= 2 ? 0f : (i - 1) / (float)(n - 2);
            float w = P.k0 + (P.k1 - P.k0) * MathF.Sqrt(f);
            Vector3 off = (Rest[i] - Rest[i - 1]) * Scale;
            Vector3 target = X[i - 1] + Vector3.Transform(off, frame);
            Vector3 hang = Vector3.Transform(off, upright) / MathF.Max(l, 1e-5f);
            if (P.down > 0f) { hang = Vector3.Lerp(hang, -Vector3.UnitY, P.down); float hl = hang.Length(); hang = hl > 1e-4f ? hang / hl : -Vector3.UnitY; }
            Vector3 v = vel[i];
            Vector3 carried = (pinVel + Vector3.Cross(omega, X[i] - pos)) * (1f - P.carry);
            v += (carried - v) * body;
            v *= air;
            v += hang * (9.81f * P.grav * h);
            v += (target - X[i]) * (h * w * w) / (1f + h * w + h * h * w * w);
            float speed = v.Length();
            if (speed > 25f) v *= 25f / speed;
            Vector3 x = X[i] + v * h;
            free[i] = x - hang * (9.81f * P.grav * h * h);      // the pull along the strand itself is not passed on, it would straighten the resting shape
            x = Keep(X[i - 1], x, l, target);
            if (!FirstTrial)
            {   // only the pull of gravity along the piece is left out; leaving out all of it made long strands float
                Vector3 u = (x - X[i - 1]) / l;
                free[i] += (hang - u * Vector3.Dot(hang, u)) * (9.81f * P.grav * h * h);
            }
            if (!FirstTrial) free[i] -= x;      // from here on only what the length did, not what the body did
            if (P.lim > 0f) x = Limit(X[i - 1], x, l, Vector3.Transform(off, rot), P.lim);
            if (Outside(i, ref x, pos, rot)) x = Keep(X[i - 1], x, l, target);
            bool touched = false;
            for (int pass = 0; pass < 2; pass++)
            {
                bool hit = Collide(i, ref x, now, before, t) | Outside(i, ref x, pos, rot);
                if (ground)
                {
                    float d = Vector3.Dot(x - gp, gn) - P.r - 0.004f;
                    if (d < 0f && d > -1.2f) { x -= gn * d; hit = true; }
                }
                if (!hit) break;
                touched = true;
                x = Keep(X[i - 1], x, l, target);
            }
            Vector3 nv = (x - Old[i]) / h;
            if (touched && !FirstTrial) nv = Calm(nv, v, pinVel);
            if (touched) nv = Vector3.Lerp(nv, FirstTrial ? carried : pinVel, 1f - MathF.Exp(-(FirstTrial ? 9f : 14f) * h));      // rubbing on the body
            vel[i] = nv;
            X[i] = x;
            // next piece rests relative to how this one points now
            frame = Quaternion.Normalize(FromTo(target - X[i - 1], x - X[i - 1]) * frame);
        }
        // the length correction of a child also tugs its parent back (Mueller et al. 2012), otherwise long strands whip
        for (int i = 1; i < n - 1; i++)
        {
            Vector3 tug = (FirstTrial ? free[i + 1] - X[i + 1] : free[i + 1]) / h * Tug;
            float m = tug.Length();
            vel[i] += m > 12f ? tug * (12f / m) : tug;
        }
    }

    Quaternion prevRot = Quaternion.Identity; bool havePrev;
    Vector3 AngularVelocity(Quaternion rot, float h)
    {
        if (!havePrev) { prevRot = rot; havePrev = true; return Vector3.Zero; }
        Quaternion d = Quaternion.Normalize(rot * Quaternion.Inverse(prevRot)); prevRot = rot;
        if (d.W < 0f) d = Quaternion.Negate(d);
        Vector3 axis = new(d.X, d.Y, d.Z); float s = axis.Length();
        if (s < 1e-6f) return Vector3.Zero;
        return axis * (2f * MathF.Atan2(s, d.W) / (s * h));
    }

    /// Being pushed out of something may turn a movement, not add to it.
    static Vector3 Calm(Vector3 after, Vector3 before, Vector3 body)
    {
        Vector3 d = after - body; float a = d.Length(), b = (before - body).Length() + 0.01f;
        return a > b ? body + d * (b / a) : after;
    }

    int hits;
    Vector3 subVel;
    Vector3 subPos; Quaternion subRot;
    /// Pieces lying on the body may swing away from it or along it, never into it.
    bool Outside(int i, ref Vector3 x, Vector3 pos, Quaternion rot)
    {
        if (Out == null || Out[i] == Vector3.Zero) return false;
        Vector3 n = Vector3.Transform(Out[i], rot);
        float d = Vector3.Dot(x - pos - Vector3.Transform(Rest[i] * Scale, rot), n);
        if (d >= -0.002f) return false;
        x -= n * (d + 0.002f);
        return true;
    }

    /// The middle of a piece must stay outside too, otherwise a knee pokes through between two points. Both ends give way alike.
    void Middles(Capsule[] now, Capsule[] before, float t)
    {
        int n = X.Length - 1;
        for (int k = 0; k < Col.Length; k++)
        {
            ref Capsule c = ref now[Col[k]];
            if (!c.On || ColR[k].Length < n * 2) continue;
            Vector3 a = c.A, b = c.B;
            if (before[Col[k]].On) { a = Vector3.Lerp(before[Col[k]].A, a, t); b = Vector3.Lerp(before[Col[k]].B, b, t); }
            Vector3 ab = b - a; float q = ab.LengthSquared();
            for (int i = 1; i <= n; i++)
            {
                Vector3 mid = (X[i] + X[i - 1]) * 0.5f; float r = ColR[k][n + i - 1] * Scale * Hold(Col[k]), u = q < 1e-9f ? 0f : Math.Clamp(Vector3.Dot(mid - a, ab) / q, 0f, 1f);
                Vector3 d = mid - a - ab * u; float m = d.Length();
                if (m >= r || m < 1e-5f) continue;
                d *= MathF.Min(r - m, 0.02f) * 0.7f / m; X[i] += d; if (i > 1) X[i - 1] += d;
            }
        }
    }

    bool Collide(int i, ref Vector3 x, Capsule[] now, Capsule[] before, float t)
    {
        bool hit = false; int n = X.Length - 1; hits = 0; Vector3 first = default, sum = default; int count = 0;
        for (int k = 0; k < Col.Length; k++)
        {
            ref Capsule c = ref now[Col[k]];
            if (!c.On) continue;
            Vector3 a = c.A, b = c.B;
            if (before[Col[k]].On) { a = Vector3.Lerp(before[Col[k]].A, a, t); b = Vector3.Lerp(before[Col[k]].B, b, t); }
            Vector3 ab = b - a; float q = ab.LengthSquared();
            float u = q < 1e-9f ? 0f : Math.Clamp(Vector3.Dot(x - a, ab) / q, 0f, 1f);
            bool sided = SideAxis != null && SideAxis[k] != Vector3.Zero && q > 1e-9f; Quaternion turn = default;
            if (sided) { Vector3 rest = Vector3.Transform(SideAxis[k], subRot); turn = Quaternion.Normalize(FromTo(rest, ab) * subRot); }
            Vector3 p = a + ab * u, d = x - p; float r = ColR[k][i - 1] * Scale * Hold(Col[k]), m = d.Length();
            if (m < r && sided && u > SideFrom) { d = Side(d, Vector3.Transform(SideDir[k][i - 1], turn), r); m = d.Length(); }
            if (m < r) { if (hits == 0) { first = d; hits = 1; } else if (Vector3.Dot(first, d) < 0f) hits = 2; Vector3 o = m > 1e-5f ? p + d * (r / m) : p + Vector3.UnitY * r; if (FirstTrial) x = o; else { sum += o - x; count++; } hit = true; }
        }
        if (count > 0) x += sum / count;         // all at once: between two things a point comes to rest in the middle
        return hit;
    }

    public static void Even(Chain a, int i, Chain b, int j, float share)
    {
        Vector3 d = (b.vel[j] - a.vel[i]) * share; a.vel[i] += d; b.vel[j] -= d;
    }

    public bool SideOf(int collider, int point, Vector3 ab, out Vector3 side)
    {
        side = default;
        if (SideAxis == null) return false;
        int k = Array.IndexOf(Col, collider);
        if (k < 0 || SideAxis[k] == Vector3.Zero) return false;
        side = Vector3.Transform(Vector3.Transform(SideDir[k][point - 1], subRot), FromTo(Vector3.Transform(SideAxis[k], subRot), ab));
        return true;
    }

    public static float SideFrom = 9f;
    /// Cloth pushed halfway through a leg goes back out on the side it came from.
    static Vector3 Side(Vector3 d, Vector3 s, float r)
    {
        float k = Vector3.Dot(d, s);
        return k >= 0f ? d : d + s * (MathF.Min(-k, 0.03f) + 0.1f * r);
    }

    static Vector3 Keep(Vector3 from, Vector3 x, float l, Vector3 fallback)
    {
        Vector3 d = x - from; float m = d.Length();
        if (m < 1e-5f) { d = fallback - from; m = MathF.Max(d.Length(), 1e-5f); }
        return from + d * (l / m);
    }

    static Vector3 Limit(Vector3 from, Vector3 x, float l, Vector3 rest, float degrees)
    {
        Vector3 a = Vector3.Normalize(rest), b = (x - from) / l;
        float c = Math.Clamp(Vector3.Dot(a, b), -1f, 1f), ang = MathF.Acos(c), max = degrees * MathF.PI / 180f;
        if (ang <= max) return x;
        Vector3 side = b - a * c; float m = side.Length();
        if (m < 1e-5f) return from + a * l;
        return from + (a * MathF.Cos(max) + side / m * MathF.Sin(max)) * l;
    }

    void Rotations(Quaternion rot)
    {
        Quaternion r = rot;
        for (int i = 0; i < Rot.Length; i++)
        {
            r = Quaternion.Normalize(FromTo(Vector3.Transform(Rest[i + 1] - Rest[i], r), X[i + 1] - X[i]) * r);
            Rot[i] = r;
        }
    }

    public static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-8f || lb < 1e-8f) return Quaternion.Identity;
        a /= la; b /= lb;
        float d = Vector3.Dot(a, b);
        if (d < -0.99999f)
        {
            Vector3 ax = Vector3.Cross(MathF.Abs(a.X) < 0.8f ? Vector3.UnitX : Vector3.UnitY, a);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(ax), MathF.PI);
        }
        Vector3 c = Vector3.Cross(a, b);
        return Quaternion.Normalize(new Quaternion(c, 1f + d));
    }

    public static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// Two points of neighbouring strands in one piece of cloth.
public struct Link { public int A, I, B, J; public float Length; public int[] Col; public float[] ColR; }

/// All strands of one mesh. Branches follow their parent strand, wide cloth is held together by links.
public sealed class Rig
{
    public Chain[] Chains;
    public Link[] Links = Array.Empty<Link>();
    readonly Vector3[][] was;

    public Rig(Chain[] chains, Link[] links)
    {
        Chains = chains; Links = links; was = new Vector3[chains.Length][];
        foreach (Link l in links) { chains[l.A].Linked = true; chains[l.B].Linked = true; }
        for (int k = 0; k < chains.Length; k++) if (chains[k].Linked) was[k] = new Vector3[chains[k].X.Length];
    }

    /// pos and rot: this frame's pose of the body bone each strand hangs on (ignored for branches).
    public void Tick(Vector3[] pos, Quaternion[] rot, float dt, int steps, Capsule[] now, Capsule[] before, bool ground, Vector3 gp, Vector3 gn)
    {
        if (dt <= 0f) return;
        foreach (Vector3 p in pos) if (!Chain.Finite(p)) return;
        bool snap = false;
        for (int k = 0; k < Chains.Length; k++) if (Chains[k].ParentChain < 0 && Chains[k].NeedsSnap(pos[k], dt)) snap = true;
        if (snap)
        {
            for (int k = 0; k < Chains.Length; k++) { Follow(k, pos, rot); Chains[k].Snap(pos[k], rot[k]); }
            return;
        }
        float h = dt / steps;
        for (int s = 1; s <= steps; s++)
        {
            float t = s / (float)steps;
            for (int k = 0; k < Chains.Length; k++) if (Chains[k].ParentChain < 0) Chains[k].Sub(pos[k], rot[k], dt, h, t, now, before, ground, gp, gn);
            if (Links.Length > 0) Hold(h, t, now, before);
        }
        for (int k = 0; k < Chains.Length; k++)
        {
            Chain c = Chains[k];
            if (c.ParentChain >= 0)
            {
                Follow(k, pos, rot);
                if (c.NeedsSnap(pos[k], dt)) { c.Snap(pos[k], rot[k]); continue; }
                for (int s = 1; s <= steps; s++) c.Sub(pos[k], rot[k], dt, h, s / (float)steps, now, before, ground, gp, gn);
            }
            c.End(pos[k], rot[k]);
        }
    }

    /// A branch sees its parent node as if it were the body bone moved along with that node. Parents come first in the list.
    void Follow(int k, Vector3[] pos, Quaternion[] rot)
    {
        Chain c = Chains[k];
        if (c.ParentChain < 0) return;
        Chain p = Chains[c.ParentChain];
        rot[k] = p.Rot[c.ParentNode];
        pos[k] = p.X[c.ParentNode] - Vector3.Transform(p.Rest[c.ParentNode] * p.Scale, rot[k]);
    }

    public static float Smooth = 20f;
    public static bool LinkSide = false;

    void Hold(float h, float t, Capsule[] now, Capsule[] before)
    {
        for (int k = 0; k < Chains.Length; k++) if (was[k] != null) Array.Copy(Chains[k].X, was[k], was[k].Length);
        for (int pass = 0; pass < 5; pass++)
            foreach (ref Link l in Links.AsSpan())
            {
                ref Vector3 a = ref Chains[l.A].X[l.I]; ref Vector3 b = ref Chains[l.B].X[l.J];
                Vector3 d = b - a; float m = d.Length(), rest = l.Length * Chains[l.A].Scale, want = Math.Clamp(m, rest * 0.6f, rest * 1.06f);
                if (m > 1e-5f && want != m) { d *= (m - want) / m * 0.5f; a += d; b -= d; }
                if (pass < 3) continue;
                for (int k = 0; k < l.Col.Length; k++)
                {
                    ref Capsule c = ref now[l.Col[k]];
                    if (!c.On) continue;
                    Vector3 ca = c.A, cb = c.B;
                    if (before[l.Col[k]].On) { ca = Vector3.Lerp(before[l.Col[k]].A, ca, t); cb = Vector3.Lerp(before[l.Col[k]].B, cb, t); }
                    Vector3 ab = cb - ca, mid = (a + b) * 0.5f; float q = ab.LengthSquared(), u = q < 1e-9f ? 0f : Math.Clamp(Vector3.Dot(mid - ca, ab) / q, 0f, 1f);
                    d = mid - ca - ab * u; m = d.Length(); float r = l.ColR[k] * Chains[l.A].Scale * Chains[l.A].Hold(l.Col[k]);
                    if (LinkSide && m < 1.6f * r && Chains[l.A].SideOf(l.Col[k], l.I, ab, out Vector3 sa) && Chains[l.B].SideOf(l.Col[k], l.J, ab, out Vector3 sb))
                    {   // a leg between two strands: the cloth between them goes back in front of (or behind) it
                        Vector3 so = sa + sb; float sl = so.Length(), dt = sl > 0.3f ? Vector3.Dot(d, so) / sl : 1f;
                        if (dt < 0.2f * r) { d = so * (MathF.Min(r - dt, 0.03f) / sl); a += d; b += d; continue; }
                    }
                    if (m < r && m > 1e-5f) { d *= MathF.Min(r - m, 0.04f) / m; a += d; b += d; }
                }
            }
        for (int k = 0; k < Chains.Length; k++) if (was[k] != null) Chains[k].Settle(was[k], h, now, before, t);
        // cloth is stiff against neighbours moving differently, that is what stops it from fluttering
        float even = 0.5f * (1f - MathF.Exp(-Smooth * h));
        foreach (ref Link l in Links.AsSpan()) Chain.Even(Chains[l.A], l.I, Chains[l.B], l.J, even);
    }
}
