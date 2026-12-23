// What each vertex shader output actually holds, read from the vertex shader itself.
//
// The pixel shader only ever sees bare interpolants. Everything the generator knew about them was
// inferred from how they are used, which is how a window hash once received a normal. The vertex
// shader states it outright, so this walks the assignments and tags every output component with where
// it came from.
//
// A deliberately small evaluator, not a second lifter: vertex shaders here are straight-line code, so
// one forward pass over the statements is enough, and anything it cannot name is reported as COMPUTED
// with its source text rather than guessed at.
using System.Globalization;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System;
using System.Text.RegularExpressions;

namespace Frostbite3.ShaderLift;

public class VsOutput
{
    public string Semantic;                     // TEXCOORD3
    public string Register;                     // o4
    public Dictionary<char, string> Tags = new();  // component -> tag
}

/// <summary>What one permutation's vertex shader says its outputs are, keyed by semantic.</summary>
public class VsFacts
{
    static readonly Regex RxPos = new(@"WORLDPOS\((v\d+)\)", RegexOptions.Compiled);
    static readonly Regex RxObjDir = new(@"^COMPUTED:(v\d+)\.xyz \* r\d+\.[xyzw]+$", RegexOptions.Compiled);

    static readonly Regex RxDir = new(@"^(-?)WORLDDIR\((.+?)\)@", RegexOptions.Compiled);
    static readonly Regex RxIn = new(@"^IN:(v\d+)\.([xyzw])$", RegexOptions.Compiled);

    readonly Dictionary<string, VsOutput> outs;
    readonly string position;
    readonly List<string> rows = new();            // semantics of the TBN rows, Frostbite x, y, z
    readonly Dictionary<string, string> packedRow = new();  // semantic to column, when row z sits in .w
    readonly HashSet<string> systemInputs;
    readonly List<string> uvInputs;
    string normalSource, tangentSource, crossSource;

    static (bool neg, string src)? Dir(string tag)
    {
        var m = RxDir.Match(tag ?? "");
        return m.Success ? (m.Groups[1].Length > 0, m.Groups[2].Value) : null;
    }

    VsFacts(List<VsOutput> o, string positionInput, HashSet<string> sysInputs, HashSet<string> turned)
    {
        outs = o.ToDictionary(x => x.Semantic, x => x);
        position = positionInput;
        systemInputs = sysInputs;

        // A TBN row holds one component of three DIFFERENT vectors; a plain world direction holds
        // three components of the same one. Registers come in x, y, z order.
        foreach (var v in o.OrderBy(x => int.Parse(x.Register.Substring(1))))
        {
            if (!v.Tags.TryGetValue('x', out var x) || !v.Tags.TryGetValue('y', out var y) || !v.Tags.TryGetValue('z', out var z)) continue;
            var a = Dir(x); var b = Dir(y); var c = Dir(z);
            if (a == null || b == null || c == null) continue;
            if (a.Value.src == b.Value.src || b.Value.src == c.Value.src || a.Value.src == c.Value.src) continue;
            rows.Add(v.Semantic);
            tangentSource = a.Value.src; crossSource = b.Value.src; normalSource = c.Value.src;
        }
        // Two rows whole and the third spread over the .w of three outputs, in T, B, N order. It frees
        // nothing, it just saves a register once the normal needs its own: SS_WaterPlane_01_TheView.
        if (rows.Count == 2)
        {
            foreach (var v in o.OrderBy(x => int.Parse(x.Register.Substring(1))))
            {
                if (!v.Tags.TryGetValue('w', out var w) || Dir(w) is not { } d) continue;
                string column = d.src == tangentSource ? "vTangentU" : d.src == crossSource ? "vTangentV" : d.src == normalSource ? "vGeoNormal" : null;
                if (column != null) packedRow[v.Semantic] = column;
            }
            if (packedRow.Count != 3) packedRow.Clear();
        }
        if (rows.Count != 3 && packedRow.Count == 0) rows.Clear();

        // No matrix: the one unsigned world direction written out is the normal.
        normalSource ??= o.SelectMany(v => v.Tags.Values).Select(Dir).FirstOrDefault(d => d != null && !d.Value.neg)?.src;

        // An input copied whole into one output is vertex colour, not a texcoord, however low its
        // register: SS_Object_Foliage has colour in v3 and its only UV in v6.
        var whole = o.Select(v => v.Tags.TryGetValue('x', out var x) ? RxIn.Match(x) : Match.Empty)
            .Zip(o, (m, v) => (m, v))
            .Where(p => p.m.Success && p.v.Tags.Count == 4
                        && "xyzw".All(c => p.v.Tags.TryGetValue(c, out var t) && t == "IN:" + p.m.Groups[1].Value + "." + c))
            .Select(p => p.m.Groups[1].Value).ToHashSet();

        uvInputs = o.SelectMany(v => v.Tags.Values).Select(t => RxIn.Match(t)).Where(m => m.Success)
            .Select(m => m.Groups[1].Value).Distinct()
            .Where(v => v != position && !systemInputs.Contains(v) && !whole.Contains(v) && !turned.Contains(v))
            .OrderBy(v => int.Parse(v.Substring(1))).ToList();
    }

    /// <summary>Which row of the TBN this output is, or -1.</summary>
    public int Row(string semantic) => rows.IndexOf(semantic);

    /// <summary>The TBN column this output's .w holds when the third row is packed, or null.</summary>
    public string PackedRowColumn(string semantic) => packedRow.GetValueOrDefault(semantic);

    /// <summary>
    /// The texcoord component a .w holds, or null. Inputs carrying a UV are numbered in declaration
    /// order, so the first is the model's first set and the second its second.
    /// </summary>
    public string UvOfW(string semantic)
    {
        if (!outs.TryGetValue(semantic, out var o) || !o.Tags.TryGetValue('w', out var w)) return null;
        var m = RxIn.Match(w);
        if (!m.Success) return null;
        string input = m.Groups[1].Value, c = m.Groups[2].Value;
        int set = uvInputs.IndexOf(input);
        if (set < 0 || set > 1) return null;

        // .zw of the first attribute is the second set, packed in: SS_DamagedConcrete.
        if (c == "z" || c == "w") return set == 0 ? c : null;
        return set == 0 ? c : c == "x" ? "z" : "w";
    }

    /// <summary>
    /// True when this output's .xy is the .zw of the first texcoord attribute, which packs both UV
    /// sets. Some vertex shaders hand them over swapped, o = v.zwxy: SS_Plaza_AO_main reads its
    /// tiling set from .zw and its AO set from .xy, so a straight copy tiles the AO all over the mesh.
    /// </summary>
    public bool IsSecondSetPair(string semantic)
    {
        if (!outs.TryGetValue(semantic, out var o)) return false;
        if (!o.Tags.TryGetValue('x', out var x) || !o.Tags.TryGetValue('y', out var y)) return false;
        var ux = RxIn.Match(x); var uy = RxIn.Match(y);
        return ux.Success && uy.Success && ux.Groups[2].Value == "z" && uy.Groups[2].Value == "w"
            && ux.Groups[1].Value == uy.Groups[1].Value && uvInputs.IndexOf(ux.Groups[1].Value) == 0;
    }

    public static VsFacts Load(string leaf, string permutation)
    {
        var lines = LiftContext.Inputs.Lines("vs", leaf + "__p" + permutation);
        if (lines == null) return null;
        var o = VsMap.Analyze(lines, out string pos);
        var sys = lines.Select(l => Regex.Match(l, @"^\s*\S+\s+(v\d+)\s*:\s*SV_")).Where(m => m.Success)
            .Select(m => m.Groups[1].Value).ToHashSet();
        // Crowd shaders turn an object about its upright axis only, dot(v.xz, ...) twice, and a direction's y goes
        // through as it is. Taken for a texcoord it moved the real ones down one: SS_DroneNews_01_Crowd read its
        // first UV set where the second says body or rotor, and the whole drone was a spinning propeller.
        var turned = lines.SelectMany(l => Regex.Matches(l, @"\bdot\((v\d+)\.xz, ").Select(m => m.Groups[1].Value)).GroupBy(v => v).Where(g => g.Count() >= 2).Select(g => g.Key).ToHashSet();
        return new VsFacts(o, pos, sys, turned);
    }

    /// <summary>"objpos", "objdir" or null when the vertex shader does not settle it.</summary>
    public string Role(string semantic)
    {
        if (position == null || !outs.TryGetValue(semantic, out var o)) return null;
        if (!o.Tags.TryGetValue('x', out var x) || !o.Tags.TryGetValue('y', out var y) || !o.Tags.TryGetValue('z', out var z)) return null;
        if (x == "IN:" + position + ".x" && y == "IN:" + position + ".y" && z == "IN:" + position + ".z") return "objpos";
        if (x == y && y == z && RxObjDir.IsMatch(x) && !x.Contains(position + ".xyz")) return "objdir";
        if (x.StartsWith("WORLDPOS(") && y.StartsWith("WORLDPOS(") && z.StartsWith("WORLDPOS(")) return "worldpos";

        // sqrt( dot( axis, axis ) ) three times: the length of each instance axis, so its scale.
        if (x == "SCALAR" && y == "SCALAR" && z == "SCALAR") return "scale";

        // The forward path's height fog: colour in xyz, and this exact transmittance in .w.
        if (o.Tags.TryGetValue('w', out var fw) && Regex.IsMatch(fw, @"^COMPUTED:-r\d+\.\w \* 0\.333333343 \+ 1$")) return "fog";

        // 1 - something, in a slot read as a mask: the per-instance fade s&box has no use for.
        if (Regex.IsMatch(x, @"^COMPUTED:1 \+ -r\d+\.\w$")) return "fade";

        // A plain texcoord pair, read through whatever swizzle the pixel shader likes.
        var ux = RxIn.Match(x); var uy = RxIn.Match(y);
        if (ux.Success && uy.Success && ux.Groups[2].Value == "x" && uy.Groups[2].Value == "y"
            && ux.Groups[1].Value == uy.Groups[1].Value && uvInputs.IndexOf(ux.Groups[1].Value) == 0)
            return "uvpair";

        // Three components of one world direction. vTangentU already carries the original's minus
        // (the TBN's first column is -WORLDDIR(tangent)), so a negated tangent is vTangentU itself.
        var dx = Dir(x); var dy = Dir(y); var dz = Dir(z);
        if (dx != null && dy != null && dz != null && dx.Value.src == dy.Value.src && dy.Value.src == dz.Value.src
            && dx.Value.neg == dy.Value.neg && dy.Value.neg == dz.Value.neg)
        {
            string s = dx.Value.src; bool n = dx.Value.neg;
            if (s == normalSource && !n) return "normal";
            if (s == tangentSource && n) return "tangent";
            if (s == crossSource && !n) return "bitangent";
        }

        // Four components of one input, copied through untouched and in order, on something that is
        // not the position. Vertex colour, OR two UV sets packed together; the caller decides,
        // and may only treat it as colour once every UV reading has been ruled out.
        if (o.Tags.TryGetValue('w', out var w))
        {
            var c = Regex.Match(x, @"^IN:(v\d+)\.x$");
            if (c.Success && c.Groups[1].Value != position)
            {
                string v = c.Groups[1].Value;
                if (y == "IN:" + v + ".y" && z == "IN:" + v + ".z" && w == "IN:" + v + ".w")
                    return uvInputs.Count > 0 ? "colour-proven" : "colour";
            }
        }
        return null;
    }
}

public static partial class VsMap
{
    // Each pattern takes 3Dmigoto's spelling and the Catalyst mount writer's (decompiled_mount_vs, 2026-12-14): integer
    // siblings r#i, typed reads asint(r0i.x) / asfloat(..), and integer arithmetic wrapped in asuint(...).
    static readonly Regex RxAssign = new(@"^\s*(r\d+i?|o\d+)\.([xyzw]+) = (.+);\s*$", RegexOptions.Compiled);
    static readonly Regex RxOutDecl = new(@"out\s+\S+\s+(o\d+)\s*:\s*(\w+)", RegexOptions.Compiled);
    static readonly Regex RxInDecl = new(@"^\s*(?:nointerpolation\s+)?\S+\s+(v\d+)\s*:\s*(\w+)", RegexOptions.Compiled);
    static readonly Regex RxToken = new(@"^(-)?(?:\([a-z0-9]+\))*(?:as(?:float|u?int)\()?([rv]\d+i?)\.([xyzw]+)\)?$", RegexOptions.Compiled);
    static readonly Regex RxDot = new(@"^dot\((-)?([rv]\d+i?)\.([xyzw]+), (-)?([rv]\d+i?)\.([xyzw]+)\)$", RegexOptions.Compiled);
    static readonly Regex RxLoad = new(@"\.Load\((?:asu?int\()?(r\d+i?)\.([xyzw])\)?\)", RegexOptions.Compiled);
    static readonly Regex RxOffset = new(@"(?:\(int\d?\)|asint\()(r\d+i?)\.[xyzw]+\)? \+ int\d\(([\d,\s-]+)\)", RegexOptions.Compiled);
    static readonly Regex RxScale = new(@"^(-)?(r\d+i?)\.([xyzw]+) \* (r\d+i?)\.([xyzw])\4?", RegexOptions.Compiled);
    static readonly Regex RxNum = new(@"^-?[\d.]+(e[+-]?\d+)?$", RegexOptions.Compiled);
    static readonly Regex RxInput = new(@"\bv\d+\b", RegexOptions.Compiled);



    /// <param name="position">
    /// The input the instance transform turns into a world position. Read from the temporaries, since
    /// a shader may send that value only to SV_Position, and never to an interpolant.
    /// </param>
    public static List<VsOutput> Analyze(string[] lines, out string position)
    {
        position = null;
        // lines: the vertex shader's decompiled text
        var outs = new Dictionary<string, VsOutput>();
        foreach (var l in lines)
        {
            var d = RxOutDecl.Match(l);
            if (d.Success) outs[d.Groups[1].Value] = new VsOutput { Register = d.Groups[1].Value, Semantic = d.Groups[2].Value };
        }

        var tag = new Dictionary<string, string>();
        string Get(string reg, char c)
        {
            if (reg[0] == 'v') return "IN:" + reg + "." + c;
            return tag.TryGetValue(reg + "." + c, out var t) ? t : "UNSET";
        }
        static string Neg(string t) => t.StartsWith("-") ? t.Substring(1) : "-" + t;

        foreach (var line in lines)
        {
            var m = RxAssign.Match(line);
            if (!m.Success) continue;
            string dst = m.Groups[1].Value, mask = m.Groups[2].Value, rhs = m.Groups[3].Value.Trim();
            var result = new string[mask.Length];

            // r0.xyz = (int3)r0.xxx + int3(2,3,4): consecutive rows of the instance transform.
            var off = RxOffset.Match(rhs);
            var load = RxLoad.Match(rhs);
            var tok = RxToken.Match(rhs);
            var dot = RxDot.Match(rhs);
            var scale = RxScale.Match(rhs);

            for (int k = 0; k < mask.Length; k++)
            {
                if (off.Success && (rhs.StartsWith("(int") || rhs.StartsWith("asuint(asint(")))
                {
                    var o = off.Groups[2].Value.Split(',');
                    result[k] = "ROWIDX:" + (k < o.Length ? o[k].Trim() : "?");
                }
                else if (load.Success)
                    result[k] = "ROW:" + Get(load.Groups[1].Value, load.Groups[2].Value[0]).Replace("ROWIDX:", "");
                else if (tok.Success)
                {
                    string s = tok.Groups[3].Value;
                    char c = s.Length == 1 ? s[0] : k < s.Length ? s[k] : s[0];
                    string t = Get(tok.Groups[2].Value, c);
                    result[k] = tok.Groups[1].Success ? Neg(t) : t;
                }
                else if (dot.Success)
                {
                    string aReg = dot.Groups[2].Value, aS = dot.Groups[3].Value;
                    string bReg = dot.Groups[5].Value, bS = dot.Groups[6].Value;
                    bool neg = dot.Groups[1].Success ^ dot.Groups[4].Success;
                    string row = Get(bReg, bS[0]);
                    if (row.StartsWith("ROW:"))
                    {
                        string src = Get(aReg, aS[0]);
                        string axis = row.Substring(4);
                        bool translated = aS.Length == 4;
                        string baseTag = src.TrimStart('-');
                        if (baseTag.StartsWith("IN:")) baseTag = baseTag.Substring(3).Split('.')[0];
                        else if (baseTag.StartsWith("CROSS")) baseTag = baseTag.Split('.')[0];
                        string value = (translated ? "WORLDPOS(" : "WORLDDIR(") + baseTag + ")@" + axis;
                        result[k] = (neg ^ src.StartsWith("-")) ? "-" + value : value;
                    }
                    else result[k] = aReg == bReg && aS == bS ? "SCALAR" : "COMPUTED:" + rhs;
                }
                else if (scale.Success && Get(scale.Groups[4].Value, scale.Groups[5].Value[0]) == "SCALAR")
                {
                    string s = scale.Groups[3].Value;
                    char c = s.Length == 1 ? s[0] : k < s.Length ? s[k] : s[0];
                    string t = Get(scale.Groups[2].Value, c);
                    result[k] = scale.Groups[1].Success ? Neg(t) : t;
                }
                else if (rhs.StartsWith("rsqrt(") || rhs.StartsWith("sqrt(")) result[k] = "SCALAR";
                else if (RxNum.IsMatch(rhs)) result[k] = "CONST:" + rhs;
                else
                {
                    var used = RxInput.Matches(rhs).Select(x => x.Value).Distinct().ToList();
                    // -v2.yzx * v1.zxy is half of a cross product; the second line completes it.
                    if (used.Count >= 2 && rhs.Contains('*') && !rhs.Contains("external_")) result[k] = "CROSS[" + string.Join(",", used) + "]";
                    else if (rhs.Contains("r") && rhs.Contains('*') && dst[0] == 'r' && Get(dst, mask[k]).StartsWith("CROSS")) result[k] = Get(dst, mask[k]);
                    else result[k] = "COMPUTED:" + rhs;
                }
            }

            for (int k = 0; k < mask.Length; k++)
            {
                // A shader that can cull writes zeros to every output on its discard path. That arm
                // comes last in the text, and must not overwrite what the live path wrote.
                // Temporaries too: that arm zeroes them before copying them out.
                bool zeroed = Regex.IsMatch(result[k], @"^(COMPUTED:(?:float|u?int)\d\(0(,0)*\)|CONST:0)$");
                if (zeroed && tag.ContainsKey(dst + "." + mask[k])) continue;

                tag[dst + "." + mask[k]] = result[k];
                if (position == null)
                {
                    var p = Regex.Match(result[k], @"^-?WORLDPOS\((v\d+)\)");
                    if (p.Success) position = p.Groups[1].Value;
                }
                if (dst[0] == 'o' && outs.TryGetValue(dst, out var o)) o.Tags[mask[k]] = result[k];
            }
        }
        return outs.Values.ToList();
    }

    /// <summary>Which input registers carry position, by what the shader does with them.</summary>
    public static string Short(string tag)
    {
        if (tag.StartsWith("COMPUTED:") || tag.StartsWith("-COMPUTED:"))
        {
            string e = Regex.Replace(tag.Substring(tag.IndexOf(':') + 1), @"\br\d+\.[xyzw]+", "r");
            return "COMPUTED:" + (e.Length > 44 ? e.Substring(0, 44) : e);
        }
        return Regex.Replace(tag, @"v\d+", "vN");
    }

    static readonly Regex RxBind = new(@"^\s*(v\d+)\.([xyzw]+) = (.+?);", RegexOptions.Compiled);

    /// <summary>What the generator bound, reduced to a word.</summary>
    static string Claim(string e, char c, int k)
    {
        if (e.Contains("vPositionFb")) return "worldpos";
        if (e.Contains("vPositionOs")) return "objpos";
        if (e.StartsWith("float3( vTangentU")) return "tbnrow." + "xyz"[k];
        if (e.Contains("vGeoNormal")) return "normal";
        if (e.Contains("vTangentU")) return "tangent";
        if (e.Contains("vTextureCoords")) return "uv." + Regex.Match(e, @"vTextureCoords\.(\w+)").Groups[1].Value;
        if (e.Contains("vColor")) return "colour";
        if (e == "1.0" || e.StartsWith("1.0")) return "one";
        return "other:" + e;
    }

}
