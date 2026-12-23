// Engine-zero folding and per-component liveness: what is left of a Frostbite pixel shader once
// everything the engine does is taken away.
//
// ZERO FOLD. Enlighten, the SH probes and the light loops all feed the same outputs the material
// writes to - o3 in the G-buffer, o0 in forward. Rather than recognising each lighting construct,
// treat every engine source as the constant 0 and let the arithmetic run: lm * albedo folds to 0,
// lm + emissive folds to emissive. Whatever survives on those outputs is, by construction, what the
// material contributes on its own. The rule needs no knowledge of lighting beyond the list of
// engine sources, which is why it also works on shaders nobody has read.
//
// LIVENESS. Ordinary backward data flow, per component. A statement is kept if it writes a component
// something later reads; its reads become live. Conditionals merge both arms. A value folded to zero
// reads nothing, which is what cuts the lighting's whole input tree away.
using System.Globalization;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System;
using System.Text.RegularExpressions;

namespace Frostbite3.ShaderLift;

public static class Engine
{
    // Resources only the engine binds. A read of any of these is a lighting input.
    static readonly string[] Sources =
    {
        "texture_lightMap", "texture_forwardShading", "texture_outdoorLight", "texture_lightProbe",
        "texture_lightShaftTexture", "texture_horizonScattering", "texture_fogSky", "texture_normalBasis", "texture_acosLUT",
        "texture_transmittance", "texture_aerialPerspective", "texture_bestFitNormal",
        "texture_iesLookup", "texture_localIBL", "texture_sky", "texture_ambient",
        "instanceVectorBuffer", "buffer_", "normalBasisTransforms",
    };

    // Constants only the engine sets. Scaling by one of these is lighting, not material.
    static readonly string[] Constants =
    {
        "lightMapBlendParams", "outdoorLight", "forwardShading", "lightProbe", "fog", "mieG",
        "rayleigh", "heightFog", "miePolarization", "light0Dir", "light1Dir", "transparentCurve",
        "transparentStartAndSlopeAndClamp",
    };

    public static bool IsSource(string s) => Sources.Any(p => s.StartsWith(p, StringComparison.Ordinal));
    public static bool IsConstant(string s) => Constants.Any(p => s.StartsWith(p, StringComparison.Ordinal));
}

public class Slicer
{
    public Dictionary<string, bool> Zero = new();

    // interpolants that carry engine data, not material data
    public HashSet<string> ZeroRegs = new();

    public bool IsZero(string key) => Zero.TryGetValue(key, out bool z) && z;

    // ---- zero fold ------------------------------------------------------------------------------

    public void Fold(List<Stmt> list, bool loopsAreLighting = true)
    {
        foreach (var s in list)
        {
            switch (s.Kind)
            {
                case Kind.Assign:
                {
                    bool all = true;
                    var results = new bool[s.Mask.Length];
                    for (int k = 0; k < s.Mask.Length; k++)
                    {
                        results[k] = s.Ast != null && ZeroOf(s.Ast, k, s.Mask.Length);
                        all &= results[k];
                    }
                    for (int k = 0; k < s.Mask.Length; k++) Zero[s.Reg + "." + s.Mask[k]] = results[k];
                    s.Zeroed = all;
                    break;
                }
                case Kind.If:
                {
                    var before = new Dictionary<string, bool>(Zero);
                    Fold(s.Then, loopsAreLighting);
                    var afterThen = Zero;
                    Zero = new Dictionary<string, bool>(before);
                    Fold(s.Else, loopsAreLighting);
                    var afterElse = Zero;
                    var merged = new Dictionary<string, bool>();
                    foreach (var k in afterThen.Keys.Union(afterElse.Keys))
                    {
                        afterThen.TryGetValue(k, out bool a);
                        afterElse.TryGetValue(k, out bool b);
                        merged[k] = a && b;
                    }
                    Zero = merged;
                    break;
                }
                case Kind.While:
                    // A loop is a light or shadow-cascade walk. Nothing a material computes lives
                    // in one, so everything it writes is lighting.
                    MarkAll(s.Then);
                    break;
            }
        }
    }

    void MarkAll(List<Stmt> list)
    {
        foreach (var s in list)
        {
            if (s.Kind == Kind.Assign)
            {
                s.Zeroed = true;
                foreach (char c in s.Mask) Zero[s.Reg + "." + c] = true;
            }
            MarkAll(s.Then);
            MarkAll(s.Else);
        }
    }

    bool ZeroOf(Expr e, int k, int n)
    {
        switch (e)
        {
            case Num v:
                return v.V == 0;
            case Reg r:
            {
                if (r.Name[0] == 'v') return ZeroRegs.Contains(r.Name);
                char c = r.Swz.Length == 1 ? r.Swz[0] : k < r.Swz.Length ? r.Swz[k] : r.Swz[0];
                return IsZero(r.Name + "." + c);
            }
            case Sym s:
                return Engine.IsConstant(s.Text) || Engine.IsSource(s.Text);
            case Opaque o:
                // An indexed constant parses as an access too: lightProbeShL2[4].xyz is lighting.
                return Engine.IsSource(o.Source) || Engine.IsConstant(o.Source);
            case Un u:
                return u.Op == "-" || u.Op == "cast" || u.Op == "swz" ? ZeroOf(u.A, k, n) : false;
            case Bin b:
                switch (b.Op)
                {
                    case "*": return ZeroOf(b.A, k, n) || ZeroOf(b.B, k, n);
                    case "/": return ZeroOf(b.A, k, n);
                    case "+":
                    case "-": return ZeroOf(b.A, k, n) && ZeroOf(b.B, k, n);
                    default: return false;
                }
            case Tern t:
                return ZeroOf(t.A, k, n) && ZeroOf(t.B, k, n);
            case Call c:
                switch (c.Name)
                {
                    case "saturate":
                    case "sqrt":
                    case "abs":
                    
                        return ZeroOf(c.Args[0], k, n);
                    case "max":
                    case "min":
                        return ZeroOf(c.Args[0], k, n) && ZeroOf(c.Args[1], k, n);
                    case "dot":
                        return AllZero(c.Args[0]) || AllZero(c.Args[1]);
                    case "mad":
                        return (ZeroOf(c.Args[0], k, n) || ZeroOf(c.Args[1], k, n)) && ZeroOf(c.Args[2], k, n);
                    case "float2":
                    case "float3":
                    case "float4":
                        return k < c.Args.Count && ZeroOf(c.Args[k], 0, 1);
                    default:
                        return false;
                }
            default:
                return false;
        }
    }

    bool AllZero(Expr e)
    {
        if (e is Reg r) return r.Name[0] == 'v' ? ZeroRegs.Contains(r.Name) : r.Swz.All(c => IsZero(r.Name + "." + c));
        return ZeroOf(e, 0, 1);
    }

    // ---- liveness -------------------------------------------------------------------------------

    public static HashSet<string> Back(List<Stmt> list, HashSet<string> live)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var s = list[i];
            switch (s.Kind)
            {
                case Kind.Assign:
                {
                    var needed = new List<int>();
                    for (int k = 0; k < s.Mask.Length; k++)
                        if (live.Contains(s.Reg + "." + s.Mask[k])) needed.Add(k);

                    foreach (char c in s.Mask) live.Remove(s.Reg + "." + c);

                    if (needed.Count > 0)
                    {
                        s.Keep = true;
                        if (!s.Zeroed)
                            foreach (int k in needed)
                                foreach (string rd in Reads.Of(s.Rhs, k, s.Mask.Length))
                                    live.Add(rd);
                    }
                    break;
                }
                case Kind.If:
                {
                    var a = Back(s.Then, new HashSet<string>(live));
                    var b = Back(s.Else, new HashSet<string>(live));
                    bool used = s.Then.Any(Kept) || s.Else.Any(Kept);
                    live.UnionWith(a);
                    live.UnionWith(b);
                    if (used)
                    {
                        s.Keep = true;
                        foreach (string rd in Reads.AllOf(s.Rhs)) live.Add(rd);
                    }
                    break;
                }
                case Kind.While:
                {
                    // Reached only if a root was computed inside a loop, which the fold forbids
                    // for lighting. Run to a fixpoint so anything that does land here is correct.
                    int size;
                    do
                    {
                        size = live.Count;
                        live.UnionWith(Back(s.Then, new HashSet<string>(live)));
                    } while (live.Count != size);
                    s.Keep = s.Then.Any(Kept);
                    break;
                }
                case Kind.IfDiscard:
                    s.Keep = true;
                    foreach (string rd in Reads.AllOf(s.Rhs)) live.Add(rd);
                    break;
                case Kind.Discard:
                    s.Keep = true;
                    break;
            }
        }
        return live;
    }

    static bool Kept(Stmt s) => s.Keep;
}

public class Interpolants
{
    public string[] Rows;                                 // TBN rows, Frostbite world x,y,z
    public string NormalReg;                              // used directly as the world normal
    public string PositionReg;
    public Dictionary<string, string> Assignments = new();

    // The register's swizzle varies with allocation: dot(r4.yzw, v4.xyz) is the same statement.
    static readonly Regex RxDot = new(@"^dot\((r\d+\.[xyzw]{3}), (v\d+)\.xyz\)$", RegexOptions.Compiled);

    // The same transform written out longhand: x * row0 + y * row1 + z * row2.
    static readonly Regex RxRowTerm = new(@"(?:r\d+\.([xyz])\1\1 \* (v\d+)\.xyz|(v\d+)\.xyz \* r\d+\.([xyz])\4\4)", RegexOptions.Compiled);
    static readonly Regex RxCam = new(@"cameraPos\.xyz \+ -(v\d+)\.xyz|-cameraPos\.xyz \+ (v\d+)\.xyz|(v\d+)\.xyz \+ -cameraPos\.xyz", RegexOptions.Compiled);

    public static IEnumerable<Stmt> Walk(List<Stmt> list)
    {
        foreach (var s in list)
        {
            yield return s;
            foreach (var x in Walk(s.Then)) yield return x;
            foreach (var x in Walk(s.Else)) yield return x;
        }
    }

    public static Interpolants Infer(List<Stmt> body)
    {
        var ip = new Interpolants();
        var flat = Walk(body).ToList();

        for (int i = 0; i + 2 < flat.Count && ip.Rows == null; i++)
        {
            var a = flat[i]; var b = flat[i + 1]; var c = flat[i + 2];
            if (a.Kind != Kind.Assign || b.Kind != Kind.Assign || c.Kind != Kind.Assign) continue;
            var ma = RxDot.Match(a.Rhs); var mb = RxDot.Match(b.Rhs); var mc = RxDot.Match(c.Rhs);
            if (ma.Success && mb.Success && mc.Success
                && ma.Groups[1].Value == mb.Groups[1].Value && mb.Groups[1].Value == mc.Groups[1].Value
                && a.Mask == "x" && b.Mask == "y" && c.Mask == "z")
                ip.Rows = new[] { ma.Groups[2].Value, mb.Groups[2].Value, mc.Groups[2].Value };
        }

        for (int i = 0; i + 2 < flat.Count && ip.Rows == null; i++)
        {
            var rows = new Dictionary<string, string>();
            for (int k = i; k < i + 3; k++)
            {
                if (flat[k].Kind != Kind.Assign || flat[k].Mask.Length != 3) break;
                var t = RxRowTerm.Match(flat[k].Rhs);
                if (!t.Success) break;
                rows[t.Groups[1].Success ? t.Groups[1].Value : t.Groups[4].Value] = t.Groups[2].Success ? t.Groups[2].Value : t.Groups[3].Value;
            }
            if (rows.Count == 3 && rows.Values.Distinct().Count() == 3 && rows.ContainsKey("x") && rows.ContainsKey("y") && rows.ContainsKey("z"))
                ip.Rows = new[] { rows["x"], rows["y"], rows["z"] };
        }

        foreach (var s in flat)
        {
            if (s.Rhs == null) continue;
            var m = RxCam.Match(s.Rhs);
            if (m.Success)
            {
                ip.PositionReg = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                break;
            }
        }
        return ip;
    }
}
