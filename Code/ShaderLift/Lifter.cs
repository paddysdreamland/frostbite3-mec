// Decides what each output of a decompiled shader means, and assembles the port.
//
// Three shapes of Frostbite pixel shader reach here:
//
//   gbuffer  four render targets. Writes the material and stops, so the outputs ARE the roles.
//   decal    three render targets, each premultiplied by coverage or multiplicative.
//   forward  transparent surfaces have no G-buffer pass. The material is prepared in one fixed
//            block just before the lighting, and that block is what the anchors below find.
using System.Globalization;
using System.Linq;
using System.Collections.Generic;
using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Frostbite3.ShaderLift;

public enum Family { GBuffer, DecalLerp, DecalMultiply, Forward, ForwardGlass, ForwardSimple, Unlit }

public class Plan
{
    public Family Family;
    public HashSet<string> Live = new();
    public bool HasNormal, HasEmission, Translucent, Blended, Alpha, Additive, Premultiplied;
    public bool Array;
    public string DebugTable;
    public string Metal, Smoothness, Roughness, Albedo, F0, Coverage, Transmission, Opacity, Emission;
    public List<string> RenderStates = new();
}

public static class Lifter
{
    const string NormalReg = "r99", AlbedoReg = "r98", F0Reg = "r97", RolesReg = "r96";

    public static Lifted Lift(Source s, Harvest h)
    {
        var flat = Interpolants.Walk(s.Body).ToList();
        // The folders keep Frostbite's spelling; the file name is the lower case every vmat names.
        int cut = s.FrostbitePath.LastIndexOf('/');
        string rel = s.FrostbitePath.Substring(0, cut + 1) + s.FrostbitePath.Substring(cut + 1).ToLowerInvariant()
            + (s.Companion != null ? "_pass" : "") + ".shader";
        var r = new Lifted { Src = s, RelPath = rel, Total = flat.Count };
        if (s.Companion != null)
            r.Facts.Add("Second pass of " + s.Leaf + " (permutation " + s.Permutation + "), drawn by the loader over the same mesh slot as the main shader. Frostbite renders this material twice; this is the other draw.");

        Plan plan;
        bool writesO3 = flat.Any(x => x.Reg == "o3");

        if (s.Outputs == 4 && writesO3) plan = PlanGBuffer(s, r);
        else if (s.Outputs == 3) plan = PlanDecal(s, r);
        else plan = PlanForward(s, r);

        if (plan == null) return null;
        r.Family = plan.Family.ToString();
        return Assemble(s, h, r, plan);
    }

    // ---- gbuffer --------------------------------------------------------------------------------

    static Plan PlanGBuffer(Source s, Lifted r)
    {
        var p = new Plan { Family = Family.GBuffer };
        var flat = Interpolants.Walk(s.Body).ToList();

        CaptureGBufferNormal(s, p, r);

        // The translucent shading class repurposes o2: a class id packed with translucency in x,
        // and 1 - translucency in y. Read as metallic it would make every leaf a mirror.
        p.Translucent = flat.Any(x => x.Rhs != null && x.Reg == "o0" && x.Rhs.Contains("0.333333343"))
                     || flat.Any(x => x.Rhs != null && x.Reg == "o2" && Regex.IsMatch(x.Rhs, @"0\.3725490|0\.1215686|0\.0039215"));
        if (p.Translucent) r.Facts.Add("Translucent shading class: o2.y is 1 - translucency here, not metallic.");

        foreach (string c in new[] { "o1.x", "o1.y", "o1.z", "o0.z", "o2.y", "o2.z" }) p.Live.Add(c);

        var sl = new Slicer();
        sl.Fold(s.Body);
        p.HasEmission = !(sl.IsZero("o3.x") && sl.IsZero("o3.y") && sl.IsZero("o3.z"));
        if (p.HasEmission) foreach (string c in new[] { "o3.x", "o3.y", "o3.z" }) p.Live.Add(c);

        p.Albedo = "o1.xyz";
        p.Smoothness = "o0.z";
        p.Metal = p.Translucent ? null : "o2.y";
        p.F0 = "lerp( Frostbite_ReflectanceToF0( o2.z ).xxx, m.Albedo, m.Metalness )";
        // the lighting pass multiplies this whole target by the diffuse colour (see LiftContext.GlowAsDrawn)
        if (p.HasEmission) p.Emission = !LiftContext.GlowAsDrawn ? "o3.xyz" : p.Translucent ? "o3.xyz * o1.xyz" : "o3.xyz * o1.xyz * saturate( 1.0 - o2.y )";
        return p;
    }

    static void CaptureGBufferNormal(Source s, Plan p, Lifted r)
    {
        var flat = Interpolants.Walk(s.Body).ToList();
        var anchor = flat.FirstOrDefault(x => x.Rhs != null && x.Rhs.Contains("texture_normalBasisCubemapTexture.Sample"));
        if (anchor != null)
        {
            var m = Regex.Match(anchor.Rhs, @"Sample\(sampler\d+_s, ([rv]\d+)\.xyz\)");
            if (m.Success)
            {
                InsertBefore(s.Body, anchor, new Stmt { Kind = Kind.Assign, Reg = NormalReg, Mask = "xyz", Rhs = m.Groups[1].Value + ".xyz", Synthetic = true });
                foreach (char c in "xyz") p.Live.Add(NormalReg + "." + c);
                p.HasNormal = true;
                return;
            }
        }

        // Decals read the basis index back from the G-buffer instead. The three transforms name
        // the world normal's components as operands, so take them from there.
        var ms = flat.Where(x => x.Rhs != null && x.Rhs.Contains("normalBasisTransforms[")).ToList();
        if (ms.Count >= 3)
        {
            string Operand(string column)
            {
                var st = ms.First(x => x.Rhs.Contains(column));
                return Regex.Match(st.Rhs, column + @" \* ([rv]\d+\.[xyzw])").Groups[1].Value;
            }
            string ox = Operand("_m00_m10"), oy = Operand("_m01_m11"), oz = Operand("_m02_m12");
            if (ox != "" && oy != "" && oz != "")
            {
                InsertBefore(s.Body, ms[0], new Stmt { Kind = Kind.Assign, Reg = NormalReg, Mask = "xyz", Rhs = "float3(" + ox + ", " + oy + ", " + oz + ")", Synthetic = true });
                foreach (char c in "xyz") p.Live.Add(NormalReg + "." + c);
                p.HasNormal = true;
            }
        }
    }

    // ---- decals ---------------------------------------------------------------------------------

    static Plan PlanDecal(Source s, Lifted r)
    {
        var flat = Interpolants.Walk(s.Body).ToList();
        // o1.rgb = coverage * (colour - 1) + 1, however the compiler wrote the constant: float3(1,1,1)
        // for an .xyz write, float4(1,1,1,0) when coverage goes out in .w of the same statement.
        // SS_Vw_WaterSplashWall_01 is the float4 case; read as a lerp, dividing by coverage blew its
        // albedo and metalness up at the mask edges and drew the wet patch as black blocks.
        bool multiply = flat.Any(x => x.Reg == "o1" && x.Rhs != null
            && (x.Rhs.Contains("float3(1,1,1)") || Regex.IsMatch(x.Rhs, @"\+ float4\(1,1,1,[^)]*\)$")));

        // Coverage fixed at 1 cannot be a lerp, because blending would simply replace what is under
        // it. These colour decals write constants to the other G-buffer targets too, which only
        // works if Frostbite masks them, and in the game they tint what is behind them. Blend state
        // is not in the bytecode, so that behaviour is the evidence. An emissive decal is left out:
        // multiplying can only darken, and those are there to glow.
        bool literalCoverage = flat.Any(x => x.Reg == "o1" && x.Mask == "w" && x.Rhs?.Trim() == "1");
        // The same in one statement, where the colour is baked in: o1.xyzw = float4(1.18779838,0.381326109,0.00273169996,1),
        // ss_ColorDecal_01_Orange. No surface reflects 1.19 of the light, so it can only be a factor, and the family has an
        // _Opaque member for covering. Decals that also glow in a second pass stay as they are.
        if (!literalCoverage && flat.Any(x => x.Reg == "o1" && x.Mask == "xyzw" && x.Rhs != null && Regex.IsMatch(x.Rhs, @"^float4\((-?[\d.e-]+,\s*){3}1\)$"))
            && !LiftContext.LinesOrEmpty("list", "_companions.csv").Any(l => l.StartsWith(s.Leaf + ",", StringComparison.Ordinal)))
            literalCoverage = true;
        bool emits = flat.Any(x => x.Reg == "o3" && x.Rhs != null && !Regex.IsMatch(x.Rhs, @"^(0|float\d\(0(,0)*\))$"));
        if (literalCoverage && !emits)
        {
            multiply = true;
            r.Flags.Add("multiply blend inferred from fixed coverage: blend state is not in the bytecode");
        }

        var p = new Plan { Family = multiply ? Family.DecalMultiply : Family.DecalLerp };
        if (multiply)
        {
            // o1.rgb is 1 where coverage is 0 - a G-buffer multiply. s&box cannot touch a G-buffer
            // after the fact, but multiplying the framebuffer tints the diffuse the same way.
            foreach (char c in "xyz") p.Live.Add("o1." + c);
            p.Blended = true;
            p.RenderStates.Add("RenderState( BlendEnable, true );");
            p.RenderStates.Add("RenderState( SrcBlend, DEST_COLOR );");
            p.RenderStates.Add("RenderState( DstBlend, ZERO );");
            r.Facts.Add("Multiplicative G-buffer decal: its albedo tint is applied to the framebuffer. The edits to");
            r.Facts.Add("smoothness and metallic that it also makes have nothing to write to in s&box.");
            return p;
        }

        // o1.rgb, o0.z and o2.yz are all premultiplied by coverage, and coverage is o1.w.
        CaptureGBufferNormal(s, p, r);
        foreach (string c in new[] { "o1.x", "o1.y", "o1.z", "o1.w", "o0.z", "o2.y", "o2.z" }) p.Live.Add(c);
        p.Blended = true;
        p.Alpha = true;
        p.Opacity = "o1.w";
        p.Albedo = "o1.xyz / max( o1.w, 0.0001 )";
        p.Smoothness = "o0.z / max( o1.w, 0.0001 )";
        p.Metal = "o2.y / max( o1.w, 0.0001 )";
        p.F0 = "lerp( Frostbite_ReflectanceToF0( o2.z / max( o1.w, 0.0001 ) ).xxx, m.Albedo, m.Metalness )";
        r.Facts.Add("G-buffer decal, premultiplied by coverage: drawn as an alpha-blended lit surface.");
        return p;
    }

    // ---- forward --------------------------------------------------------------------------------

    static readonly Regex RxF0Dot = new(@"^dot\(([^,]+), float3\(0\.330000013,0\.330000013,0\.330000013\)\)$", RegexOptions.Compiled);

    /// <summary>
    /// A forward shader has no G-buffer to say which register is what, and the arithmetic that
    /// prepares the material folds differently per shader. How the lighting CONSUMES each value does
    /// not vary, so the roles are read from their consumers:
    ///
    ///   FG table        .SampleLevel( s, rX.xy, 0 )          rX.y is roughness squared
    ///   specular occl.  dot( F0, 0.33 )                      names the F0 register
    ///   FG combine      rK.x * F0 + rK.y                     names it when the dot was folded away
    ///   composition     lit * D, first after the light loop  D is the diffuse colour
    ///
    /// D is albedo * ( 1 - metal ), already. Handing s&box Albedo = D, Metalness = 0 and an explicit
    /// F0 is the identical shading equation, so metal never has to be separated back out.
    /// </summary>
    static Plan PlanForward(Source s, Lifted r)
    {
        var flat = Interpolants.Walk(s.Body).ToList();
        var top = s.Body;

        var fg = flat.FirstOrDefault(x => x.Rhs != null && x.Rhs.Contains("texture_forwardShadingPreIntegratedFG.Sample"));
        // The additive list is checked here too. SS_Object_EmissiveTransparentDecal_Animated's forward
        // pass carries a lit term, but it draws over a surface that has already been lit, so what
        // it adds is its emission. Planned as lit, it would paint an opaque card.
        if (fg == null || IsAdditive(s)) return PlanUnlit(s, r);

        var p = new Plan { Family = Family.Forward };
        var fgTop = TopLevelOf(top, fg);
        int fgAt = top.IndexOf(fgTop);

        // ---- roughness squared: the FG table's v coordinate
        var coord = Regex.Match(fg.Rhs, @"SampleLevel\(sampler\d+_s, (r\d+)\.xy");
        if (coord.Success)
        {
            InsertBefore(s.Body, fgTop, Synthetic(RolesReg, "y", coord.Groups[1].Value + ".y"));
            p.Live.Add(RolesReg + ".y");
            p.Roughness = "sqrt( max( " + RolesReg + ".y, 0.0 ) )";
        }
        else r.Flags.Add("FG table is not sampled from a register; roughness left at its default");

        // ---- F0
        var dot = flat.FirstOrDefault(x => x.Kind == Kind.Assign && RxF0Dot.IsMatch(x.Rhs));
        if (dot != null)
        {
            string op = RxF0Dot.Match(dot.Rhs).Groups[1].Value;
            InsertBefore(s.Body, TopLevelOf(top, dot), Synthetic(F0Reg, "xyz", op));
            foreach (char c in "xyz") p.Live.Add(F0Reg + "." + c);
            p.F0 = F0Reg + ".xyz";
        }
        else
        {
            // The FG combine, rK.a * F0 + rK.b, where a and b are wherever the table's two results
            // landed: r5.xy in one shader, r5.zw or r5.yw in the next.
            if (fg.Reg != null && fg.Mask.Length >= 2)
            {
                string k = fg.Reg, ca = fg.Mask[0].ToString(), cb = fg.Mask[1].ToString();
                foreach (var st in flat)
                {
                    if (st.Rhs == null || st == fg) continue;
                    var m = Regex.Match(st.Rhs, @"^" + k + @"\." + ca + @"+ \* (\S+) \+ " + k + @"\." + cb + @"+$");
                    if (!m.Success) m = Regex.Match(st.Rhs, @"^(\S+) \* " + k + @"\." + ca + @"+ \+ " + k + @"\." + cb + @"+$");
                    if (!m.Success) continue;
                    string f0 = m.Groups[1].Value;
                    if (Regex.IsMatch(f0, @"^[\d.]+$"))
                    {
                        p.F0 = "float3( " + f0 + ", " + f0 + ", " + f0 + " )";
                        r.Facts.Add("F0 is folded into the FG combine as the literal " + f0 + ".");
                    }
                    else
                    {
                        InsertBefore(s.Body, TopLevelOf(top, st), Synthetic(F0Reg, "xyz", f0.Contains('.') && f0.Split('.')[1].Length == 1 ? f0 + f0.Split('.')[1] + f0.Split('.')[1] : f0));
                        foreach (char c in "xyz") p.Live.Add(F0Reg + "." + c);
                        p.F0 = F0Reg + ".xyz";
                    }
                    break;
                }
            }
        }

        // ---- the diffuse colour: what the lit result is multiplied by, past the last light loop
        int lastLoop = top.FindLastIndex(x => x.Kind == Kind.While);
        int from = Math.Max(lastLoop, top.IndexOf(fgTop)) + 1;
        var sl = NewSlicer(s, true);
        Stmt at = null; string diffuse = null;
        for (int i = 0; i < top.Count && at == null; i++)
        {
            var st = top[i];
            if (i >= from && st.Kind == Kind.Assign && st.Mask.Length == 3)
            {
                var m = Regex.Match(st.Rhs, @"^(\S+(?:\([^)]*\))?) \* (\S+(?:\([^)]*\))?)$");
                if (m.Success)
                {
                    string oa = m.Groups[1].Value, ob = m.Groups[2].Value;
                    bool za = OperandZero(sl, oa), zb = OperandZero(sl, ob);
                    if (za != zb && !IsSplat(za ? ob : oa))
                    {
                        at = st;
                        diffuse = za ? m.Groups[2].Value : m.Groups[1].Value;
                    }
                }
            }
            sl.Fold(new List<Stmt> { st });
        }

        if (at != null)
        {
            InsertBefore(s.Body, at, Synthetic(AlbedoReg, "xyz", diffuse));
            foreach (char c in "xyz") p.Live.Add(AlbedoReg + "." + c);
            p.Albedo = AlbedoReg + ".xyz";
        }
        else
        {
            // Nothing multiplies the lighting: the diffuse colour folded away because it is black.
            p.Albedo = "float3( 0.0, 0.0, 0.0 )";
            r.Facts.Add("No diffuse lobe: nothing multiplies the lit result, so the original's diffuse colour is black.");
        }

        if (p.F0 == null)
        {
            p.Family = Family.ForwardSimple;
            r.Flags.Add("diffuse-only source permutation: metallic and reflectance are not in it, so this reads as a dielectric");
        }

        CaptureForwardNormal(s, p, r);
        CaptureForwardOutputs(s, p, r);
        return p;
    }

    /// <summary>r1.www is a scalar lighting term. A colour never arrives as a splat.</summary>
    static bool IsSplat(string operand)
    {
        int dot = operand.LastIndexOf('.');
        if (dot < 0 || !Regex.IsMatch(operand.Substring(dot + 1), @"^[xyzw]{3}$")) return false;
        return operand.Substring(dot + 1).Distinct().Count() < 3;
    }

    /// <summary>
    /// A lit forward shader carries Frostbite's fog in TEXCOORD0, unless that slot went to the
    /// position (the cheap forward path has no fog interpolant). s&box applies its own.
    /// </summary>
    static Slicer NewSlicer(Source s, bool lit)
    {
        var sl = new Slicer();
        if (lit && Interpolants.Infer(s.Body).PositionReg != "v1") sl.ZeroRegs.Add("v1");
        return sl;
    }

    static bool OperandZero(Slicer sl, string operand)
    {
        var m = Regex.Match(operand, @"^(r\d+)\.([xyzw]+)$");
        return m.Success && m.Groups[2].Value.All(c => sl.IsZero(m.Groups[1].Value + "." + c));
    }

    static Stmt TopLevelOf(List<Stmt> top, Stmt inner)
    {
        foreach (var s in top)
            if (s == inner || Interpolants.Walk(new List<Stmt> { s }).Contains(inner)) return s;
        return inner;
    }

    static void CaptureForwardNormal(Source s, Plan p, Lifted r)
    {
        var flat = Interpolants.Walk(s.Body).ToList();

        var top = s.Body;

        // Enlighten's directional lookup takes the shaded normal scaled by a half, and it is the
        // one statement every lightmapped forward shader has that says "this is N".
        var st = top.FirstOrDefault(x => x.Kind == Kind.Assign && Regex.IsMatch(x.Rhs, @"^float[34]\(0\.5,0\.5,0\.5(,0\.5)?\) \* ([rv]\d+)\.xyzw?$"));
        string operand = null;
        if (st != null) operand = Regex.Match(st.Rhs, @"([rv]\d+)\.xyzw?$").Groups[1].Value;
        else
        {
            // Without a lightmap there is no such statement, but the FG table's other coordinate
            // is N.V, and the view vector is the one register derived from the camera.
            var view = new HashSet<string>();
            foreach (var x in top)
            {
                if (x.Kind != Kind.Assign || x.Rhs == null) continue;
                if (x.Rhs.Contains("cameraPos")) view.Add(x.Reg);
                else if (Regex.IsMatch(x.Rhs, @"^(r\d+)\.xyz \* \1\.www$") && view.Contains(x.Rhs.Split('.')[0])) view.Add(x.Reg);
            }

            var fg = flat.FirstOrDefault(x => x.Rhs != null && x.Rhs.Contains("texture_forwardShadingPreIntegratedFG.Sample"));
            int end = fg != null ? top.IndexOf(TopLevelOf(top, fg)) : top.Count;
            for (int i = Math.Min(end, top.Count) - 1; i >= 0 && st == null; i--)
            {
                var x = top[i];
                if (x.Kind != Kind.Assign) continue;
                var m = Regex.Match(x.Rhs, @"dot\((r\d+)\.xyz, (r\d+)\.xyz\)");
                if (!m.Success || m.Groups[1].Value == m.Groups[2].Value) continue;
                string a = m.Groups[1].Value, b = m.Groups[2].Value;
                if (view.Contains(a) == view.Contains(b)) continue;
                st = x;
                operand = view.Contains(a) ? b : a;
            }
        }

        // The vertex normal, when nothing perturbs it, reaches the lighting directly.
        if (st == null)
        {
            var n = top.FirstOrDefault(x => x.Kind == Kind.Assign && x.Rhs != null && Regex.IsMatch(x.Rhs, @"^(v\d+)\.xyz$"));
            if (n != null) { st = n; operand = Regex.Match(n.Rhs, @"^(v\d+)").Groups[1].Value; }
        }

        if (st == null) { r.Flags.Add("no shaded normal found; using the vertex normal"); return; }
        InsertBefore(s.Body, st, Synthetic(NormalReg, "xyz", operand + ".xyz"));
        foreach (char c in "xyz") p.Live.Add(NormalReg + "." + c);
        p.HasNormal = true;
    }

    static void CaptureForwardOutputs(Source s, Plan p, Lifted r)
    {
        var flat = Interpolants.Walk(s.Body).ToList();
        var top = s.Body;
        string scale = null;

        // ---- glass: o1 is a dual-source destination multiplier rather than Frostbite's OIT weights
        var o1 = flat.LastOrDefault(x => x.Reg == "o1" && x.Mask == "xyz" && x.Rhs != null);
        if (o1 != null && Regex.IsMatch(o1.Rhs, @"^saturate\("))
        {
            var m = Regex.Match(o1.Rhs, @"(r\d+)\.www");
            if (m.Success)
            {
                string reg = m.Groups[1].Value;
                int at = top.IndexOf(o1);
                for (int i = at - 1; i >= 0; i--)
                {
                    var st = top[i];
                    if (st.Kind != Kind.Assign || st.Reg != reg || !st.Mask.Contains('w')) continue;
                    var one = Regex.Match(st.Rhs, @"^1 \+ -(r\d+\.w)$");
                    if (one.Success)
                    {
                        InsertBefore(s.Body, st, Synthetic(RolesReg, "z", one.Groups[1].Value));
                        p.Live.Add(RolesReg + ".z");
                        p.Coverage = RolesReg + ".z";
                    }
                    break;
                }
            }
            foreach (char c in "xyz") p.Live.Add("o1." + c);
            p.Transmission = "o1.xyz";
            p.Family = Family.ForwardGlass;

            // Premultiplied, because Frostbite_ShadeGlass leaves the common part of the transmission
            // to the blend unit. Without this, S_TRANSLUCENT's SRC_ALPHA would scale specular by it.
            p.RenderStates.Add("RenderState( BlendEnable, true );");
            p.RenderStates.Add("RenderState( SrcBlend, ONE );");
            p.RenderStates.Add("RenderState( DstBlend, INV_SRC_ALPHA );");
            p.RenderStates.Add("RenderState( SrcBlendAlpha, ONE );");
            p.RenderStates.Add("RenderState( DstBlendAlpha, INV_SRC_ALPHA );");
            p.RenderStates.Add("RenderState( BlendOpAlpha, ADD );");
            if (p.Coverage == null) r.Flags.Add("glass coverage anchor not found");
        }
        else
        {
            // Frostbite's forward blend is premultiplied: ONE, INV_SRC_ALPHA, with the whole of
            // ( lit + emission ) multiplied by coverage in the shader. That multiply is the one
            // statement scaling a colour register by a repeated swizzle of another, like
            // r0.xyz * r7.yxy. Capturing it lets emission be un-premultiplied below.
            int lastLoop = top.FindLastIndex(x => x.Kind == Kind.While);
            for (int i = top.Count - 1; i > lastLoop && scale == null; i--)
            {
                var st = top[i];
                if (st.Kind != Kind.Assign || st.Mask != "xyz") continue;
                var mm = Regex.Match(st.Rhs, @"^(\S+) \* (\S+)$");
                if (!mm.Success) continue;
                string self = st.Reg + ".xyz";
                string other = mm.Groups[1].Value == self ? mm.Groups[2].Value : mm.Groups[2].Value == self ? mm.Groups[1].Value : null;
                var rg = other != null ? Regex.Match(other, @"^([rv]\d+)\.([xyzw])") : Match.Empty;
                if (rg.Success && rg.Groups[1].Value != st.Reg && IsSplat(other))
                {
                    scale = rg.Groups[1].Value + "." + other.Split('.')[1][1];
                    InsertBefore(s.Body, st, Synthetic(RolesReg, "w", scale));
                    p.Live.Add(RolesReg + ".w");
                }
            }

            // o0.w, as the blend reads it: a constant 1 is opaque, a constant 0 is additive.
            var a = flat.LastOrDefault(x => x.Reg == "o0" && x.Mask.Contains('w') && x.Rhs != null);
            string literal = a == null ? "1" : Regex.Match(a.Rhs, @"^([01])$").Groups[1].Value;
            if (a != null && literal == "" && Regex.IsMatch(a.Rhs, @"^float\d\("))
                literal = a.Rhs.TrimEnd(')').Split(',').Last().Trim();

            if (literal == "")
            {
                p.Live.Add("o0.w");
                p.Opacity = "o0.w";
                p.Alpha = true;
                p.Blended = true;
            }
            else if (literal == "0")
            {
                p.Blended = true;
                p.Additive = true;
                p.Opacity = scale != null ? RolesReg + ".w" : null;
                p.RenderStates.Add("RenderState( BlendEnable, true );");
                p.RenderStates.Add("RenderState( SrcBlend, SRC_ALPHA );");
                p.RenderStates.Add("RenderState( DstBlend, ONE );");
                r.Facts.Add("Additive: o0.w is a constant 0, so the original's premultiplied blend adds it to the background.");
            }
        }

        // ---- whatever survives on o0.rgb with the lighting folded to zero is emission
        var sl = NewSlicer(s, true);
        sl.Fold(s.Body);
        if (!(sl.IsZero("o0.x") && sl.IsZero("o0.y") && sl.IsZero("o0.z")))
        {
            foreach (char c in "xyz") p.Live.Add("o0." + c);
            p.HasEmission = true;
            p.Emission = scale != null ? "o0.xyz / max( " + RolesReg + ".w, 0.0001 )" : "o0.xyz";
        }
    }

    static HashSet<string> s_additiveEmissive;
    static HashSet<string> AdditiveEmissiveSet => s_additiveEmissive ??= LiftContext.LinesOrEmpty("list", "_additive_emissive.txt")
        .Select(x => x.Trim()).Where(x => x.Length > 0).ToHashSet();

    /// <summary>Forget the side lists read so far, for a run against different inputs.</summary>
    public static void ResetInputs() => s_additiveEmissive = null;

    static Plan PlanUnlit(Source s, Lifted r)
    {
        var p = new Plan { Family = Family.Unlit };
        foreach (char c in "xyz") p.Live.Add("o0." + c);
        p.Emission = "o0.xyz";
        p.HasEmission = true;
        r.Facts.Add("Reads no lighting in any path, so its output is emission.");

        // These write (0,0,0,1) to all three G-buffer targets and do their work in a forward emissive
        // pass. That zero pass only leaves the surface alone under an additive blend; drawn any other
        // way it paints a black card, and ss_decal_caustics did. The blend mode itself is not in the
        // harvest, so this is inferred, and it is why _additive_emissive.txt lists them by name.
        if (IsAdditive(s))
        {
            p.Blended = true;
            p.Additive = true;
            p.RenderStates.Add("RenderState( BlendEnable, true );");
            p.RenderStates.Add("RenderState( SrcBlend, ONE );");
            p.RenderStates.Add("RenderState( DstBlend, ONE );");
            r.Facts.Add(s.Companion == "emissive"
                ? "Second pass, drawn over the same mesh slot as the G-buffer shader: only its emission is kept, because the surface under it is already lit by that pass."
                : "Additive emissive decal: the G-buffer pass writes zeros, so all of its look is this pass.");
            return p;
        }

        var writes = Interpolants.Walk(s.Body).Where(x => x.Kind == Kind.Assign && x.Reg != null && x.Reg[0] == 'o').ToList();

        // Every output is a constant zero: SS_Invisible_01, SS_InvisibleAsFug, SS_RVOArrow_01. These
        // are the draw-nothing states a Runner Vision switch swaps out of, as their names say, and
        // a zero only draws nothing under a blend. Opaque, it is a black card.
        if (writes.Count > 0 && writes.All(x => RxZeroLiteral.IsMatch(x.Rhs)))
        {
            p.Blended = true;
            p.Additive = true;
            p.RenderStates.Add("RenderState( BlendEnable, true );");
            p.RenderStates.Add("RenderState( SrcBlend, ONE );");
            p.RenderStates.Add("RenderState( DstBlend, ONE );");
            r.Facts.Add("Writes only zeros, so it draws nothing: an additive blend keeps it that way.");
            return p;
        }

        // An alpha the shader computes, as in SS_Dash_01's colour * a, a. Forcing it to 1 paints
        // everything the alpha was hiding as black. The blend mode is not in the harvest, so
        // premultiplied is inferred; it is the form the output is already in, and at a = 0 it
        // agrees with additive, which is the other thing it could be.
        if (writes.Any(x => x.Reg == "o0" && x.Mask.Contains('w') && !RxConstantAlpha.IsMatch(x.Rhs)))
        {
            p.Blended = true;
            p.Premultiplied = true;
            p.Live.Add("o0.w");
            p.RenderStates.Add("RenderState( BlendEnable, true );");
            p.RenderStates.Add("RenderState( SrcBlend, ONE );");
            p.RenderStates.Add("RenderState( DstBlend, INV_SRC_ALPHA );");
            r.Flags.Add("premultiplied blend inferred from a computed alpha: blend state is not in the harvest");
        }
        return p;
    }

    /// <summary>Whole-look emissive decals by name, and the emissive second pass of a split material.</summary>
    static bool IsAdditive(Source s) => s.Companion == "emissive" || (s.Companion == null && AdditiveEmissiveSet.Contains(s.Leaf));

    static readonly Regex RxZeroLiteral = new(@"^(0|float\d\(0(,\s*0)*\))$", RegexOptions.Compiled);
    static readonly Regex RxConstantAlpha = new(@"^(-?[\d.]+(e-?\d+)?|float4\((-?[\d.]+(e-?\d+)?,\s*){3}-?[\d.]+(e-?\d+)?\))$", RegexOptions.Compiled);

    static Stmt Synthetic(string reg, string mask, string rhs) =>
        new() { Kind = Kind.Assign, Reg = reg, Mask = mask, Rhs = rhs, Synthetic = true, Ast = new ExprParser(rhs).Parse() };

    static bool InsertBefore(List<Stmt> list, Stmt anchor, Stmt add)
    {
        int i = list.IndexOf(anchor);
        if (i >= 0) { list.Insert(i, add); return true; }
        foreach (var s in list)
            if (InsertBefore(s.Then, anchor, add) || InsertBefore(s.Else, anchor, add)) return true;
        return false;
    }

    static bool InsertAfter(List<Stmt> list, Stmt anchor, Stmt add)
    {
        int i = list.IndexOf(anchor);
        if (i >= 0) { list.Insert(i + 1, add); return true; }
        foreach (var s in list)
            if (InsertAfter(s.Then, anchor, add) || InsertAfter(s.Else, anchor, add)) return true;
        return false;
    }

    // ---- assembly -------------------------------------------------------------------------------

    static Lifted Assemble(Source s, Harvest h, Lifted r, Plan p)
    {
        var slicer = NewSlicer(s, p.Family is Family.Forward or Family.ForwardGlass or Family.ForwardSimple);
        foreach (var st in Interpolants.Walk(s.Body)) { st.Keep = false; st.Zeroed = false; }
        foreach (var st in Interpolants.Walk(s.Body)) if (st.Synthetic && st.Ast == null) st.Ast = new ExprParser(st.Rhs).Parse();
        slicer.Fold(s.Body);

        r.Roots = new HashSet<string>(p.Live);
        r.Fog = slicer.ZeroRegs;
        Slicer.Back(s.Body, new HashSet<string>(p.Live));

        var kept = Interpolants.Walk(s.Body).Where(x => x.Keep).ToList();
        r.Kept = kept.Count(x => !x.Synthetic);

        var ip = Interpolants.Infer(s.Body);
        foreach (var k in kept.Where(x => x.Synthetic && x.Reg == NormalReg))
        {
            var m = Regex.Match(k.Rhs, @"^(v\d+)\.xyz$");
            if (m.Success) ip.NormalReg = m.Groups[1].Value;
        }

        bool forward = p.Family is Family.Forward or Family.ForwardGlass or Family.ForwardSimple or Family.Unlit;
        var bindings = Bind(s, ip, kept, r, forward, out bool secondUv, out bool colourUsed);


        var words = new HashSet<string>();
        foreach (var k in kept)
            if (k.Rhs != null && !k.Zeroed)
                foreach (Match m in Regex.Matches(k.Rhs, @"\b(external_\w+|texture_\w+|sampler\d+_s)\b")) words.Add(m.Value);

        var (parms, texs, samps) = Emit.Declarations(s, h, words, r.Flags);
        r.Textures = texs.ToList(); r.Params = parms.ToList();
        // a pass that reads a slice table without sampling an array (SS_BuildingBackdrop's emissive pass) still needs the tables
        p.Array = texs.Any(t => t.Array) || parms.Any(q => q.IsArray && q.Name.EndsWith("Slice"));
        p.DebugTable = parms.Where(q => q.IsArray && q.Name.EndsWith("Slice")).Select(q => q.Name)
            .FirstOrDefault(n => n.StartsWith("Diffuse") || n.StartsWith("TextureSlice") || n.StartsWith("Texture_"));

        // Format detection reads swizzles, so it needs the body before array reads are rewritten.
        var rawBody = new StringBuilder();
        Emit.Body(rawBody, s.Body, "\t\t", t => t);

        var arrays = texs.Where(t => t.Array).ToList();
        var tables = parms.Where(q => q.IsArray && q.Name.EndsWith("Slice")).Select(q => q.Name).ToList();

        Func<string, string> extra = t => t;
        if (p.Array)
        {
            foreach (var a in arrays.Where(a => Overlays.IndexParameter(a) == null && !LiftContext.RuntimeArrays))
                r.Flags.Add("array `" + a.Name + "` has no loader slot, so it draws its first slice");

            extra = t =>
            {
                foreach (var a in arrays)
                {
                    string local = Overlays.ArrayLocal(a.Name);
                    if (LiftContext.RuntimeArrays)
                    {
                        string any = @"\bg_t" + Regex.Escape(a.Name) + @"\.Sample\((g_sSampler\d+), ((?:[^(),]|\((?:[^()]|\([^()]*\))*\))+)\)";
                        t = Regex.Replace(t, any, "Me_SampleSlice( $1, " + local + ", $2, " + Overlays.RuntimeSrgb(a) + " )");
                        continue;
                    }
                    // the coordinate is r6.xzw from 3Dmigoto, or an expression such as float3(r6.x, r6.z, asfloat(r6i.w)) from the
                    // mount writer when a component is integer-typed: any argument with balanced parentheses
                    string rx = @"\bg_t" + Regex.Escape(a.Name) + @"\.Sample\((g_sSampler\d+), ((?:[^(),]|\((?:[^()]|\([^()]*\))*\))+)\)";   // no top-level comma: Sample with an offset is left alone, as before
                    if (Overlays.IndexParameter(a) == null)
                        t = Regex.Replace(t, rx, "g_t" + a.Name + ".Sample($1, ($2).xy)");
                    else if (Overlays.IsDiffuse(a))
                        t = Regex.Replace(t, rx, "Me_SampleDiffuse( $1, " + local + ", $2 )");
                    else if (TextureFormats.IsSrgbArray(a))
                        t = Regex.Replace(t, rx, "Me_SampleSrgb( $1, " + local + ", g_t" + a.Name + ", $2 )");
                    else
                        t = Regex.Replace(t, rx, "Me_Sample( $1, " + local + ", g_t" + a.Name + ", $2 )");
                }
                // 3Dmigoto: Slice[r0.y].x; the mount writer: Slice[asint(r0i.y)].x (integer register, typed read)
                return Regex.Replace(t, @"\b(\w+Slice)\[(?:asu?int\()?(r\d+i?\.\w)\)?\]\.x", "Frostbite_ArraySlice( Me${1}03, Me${1}47, (uint)$2 )");
            };
        }

        var body = new StringBuilder();
        Emit.Body(body, s.Body, "\t\t", extra);
        string bodyText = body.ToString();

        // A renamed parameter has to change in the math too. Left alone, the body still compiles for
        // a name s&box declares, reading the ENGINE's value: FogColor became its global fog colour.
        foreach (var q in parms.Where(q => q.Name != q.Key && !char.IsDigit(q.Key[0])))
            bodyText = Regex.Replace(bodyText, @"(?<![\w.])" + Regex.Escape(q.Key) + @"\b", q.Name);

        // The live screen reads through its bound flag and decodes: the video frames arrive as
        // gamma-encoded bytes with no sRGB view, and unbound it is empty, as Frostbite's T_Black is.
        bodyText = Regex.Replace(bodyText, @"\bg_tg_lmsAlbedoTexture\.Sample\((g_sSampler\d+), ([^)]*)\)",
            "Frostbite_LmsSample( g_tg_lmsAlbedoTexture, $1, $2, g_flFbLmsBound )");

        // Soft edges compare a surface's linear depth with the scene's, both in metres. Frostbite
        // linearises device depth with projectionKxKyKzKw; s&box's Depth class gives both values
        // directly, so the original's two-line divide collapses onto the second line.
        bodyText = Regex.Replace(bodyText, @"\bg_tdepthBufferTexture\.Sample\(g_sSampler\d+, [^)]*\)\.x",
            "( Depth::GetLinear( i.vPositionSs.xy ) / FB_UNITS_PER_METRE )");
        bodyText = Regex.Replace(bodyText, @"\bprojectionKxKyKzKw\.w / r\d+\.\w",
            "( Depth::Linearize( Depth::Normalize( i.vPositionSs.z ) ) / FB_UNITS_PER_METRE )");
        if (bodyText.Contains("projectionKxKyKzKw.xy"))
            r.Flags.Add("projectionKxKyKzKw.xy has no s&box equivalent here and reads as zero");

        // Window emissive is pre-exposure in Frostbite, reaching the low thousands by design, and
        // s&box tonemaps m.Emission with no exposure hook. See g_flEmissiveScale in SS_BuildingArray.
        // So is every other emissive that passes through Frostbite's exposureMultipliers, which the
        // port replaces with 1.0. Measured across the project's materials: median intensity 50, p90
        // 550, maximum 2,000,000. Leaving those unscaled is what blew every emissive out to white.
        bool windows = Regex.IsMatch(bodyText, @"\bToD_Windows\b")
            || Regex.IsMatch(bodyText, @"\bexposureMultipliers\b");
        if (windows && p.Emission != null)
        {
            p.Emission = "( " + p.Emission + " ) * g_flEmissiveScale";
            r.Facts.Add("Emissive is pre-exposure, so it carries the same g_flEmissiveScale as SS_BuildingArray.");
        }

        foreach (Match m in Regex.Matches(bodyText, @"\b(g_tlightMap\w+|g_tforwardShading\w+|g_toutdoorLight\w+|g_tnormalBasis\w+|instanceVectorBuffer|normalBasisTransforms|dxVectorBufferOffsets|lightMapBlendParams|outdoorLight\w+|forwardShading\w+)\b"))
            r.Flags.Add("engine symbol in body: " + m.Value);

        var dist = s.Distortion != null ? Distortion(s.Distortion, h, r, s, bindings) : null;
        if (dist != null)
        {
            foreach (var t in dist.Texs)
            {
                var same = texs.FirstOrDefault(x => x.Name == t.Name);
                if (same == null) texs.Add(t);
                else if (!string.Equals(same.Asset, t.Asset, StringComparison.OrdinalIgnoreCase))
                    r.Flags.Add("distortion pass reads `" + t.Name + "` as " + (t.Asset ?? "(none)") + ", the main pass as " + (same.Asset ?? "(none)") + "; the main pass's binding is used");
            }
            foreach (var q in dist.Parms) if (!parms.Any(x => x.Key == q.Key)) parms.Add(q);
            r.Facts.Add("Distortion pass (permutation " + s.Distortion.Permutation + ") merged in. Frostbite writes its offset to a distortion buffer and bends the finished image by it after the transparent pass; here the shader bends the frame-buffer copy behind its own surface, so the water's own highlights are not bent.");
            r.Flags.Add("distortionMaxValue, the engine's clamp on the offset, is not applied; its value is not in the data");

            // Written opaque: the bent copy replaces the screen behind the surface. An earlier version
            // blended it in by the pass's weight to keep transparents behind the water visible (the copy
            // is taken before the transparent pass and holds none), and that kept a second, unrefracted
            // image under the bent one wherever the weight was below 1. The user rejected it 2026-11-22.
            // ONE / INV_SRC_ALPHA with alpha 1 is a straight write.
            p.RenderStates.Add("RenderState( BlendEnable, true );");
            p.RenderStates.Add("RenderState( SrcBlend, ONE );");
            p.RenderStates.Add("RenderState( DstBlend, INV_SRC_ALPHA );");
            r.Flags.Add("the frame-buffer copy holds no transparents, so a transparent surface behind the water (SS_Vw_WaterSplash_01 behind the waterfalls) is replaced by the bent opaque scene");
        }
        string allText = bodyText + (dist?.Body ?? "");

        var sb = new StringBuilder();
        Header(sb, s, r, p);
        string extraCommon = p.Array ? Overlays.ArrayCommon : null;
        // a TransparentEdge core (Source.Mode "edgecore"): the opaque, alpha-tested half; its edges are the "edge" companion
        bool blendedPass = (p.Blended || p.Family == Family.ForwardGlass) && s.Mode != "edgecore";
        bool alphaTest = !blendedPass && Regex.IsMatch(bodyText, @"\bdiscard\b");
        Emit.Preamble(sb, s.Leaf, blendedPass ? "1" : "0", secondUv, extraCommon, alphaTest);
        r.Translucent = blendedPass; r.AlphaTest = alphaTest;

        sb.AppendLine("#if ( PROGRAM == VFX_PROGRAM_PS )");
        if (Emit.EngineFeature(blendedPass, alphaTest) is { } feature)
            sb.AppendLine("\tStaticCombo( S_" + feature + ", F_" + feature + ", Sys( ALL ) );");
        // S_TRANSLUCENT would otherwise set SRC_ALPHA / INV_SRC_ALPHA from inside sbox/pixel.slangh.
        if (p.RenderStates.Count > 0) sb.AppendLine("\t#define BLEND_MODE_ALREADY_SET 1");
        bool lit = LiftContext.Lightmap && p.Family != Family.Unlit && p.Family != Family.DecalMultiply;
        if (lit) sb.AppendLine("\t#include \"shaders/mec/lightmap.slangh\"");   // before the engine's lighting, whose ambient it replaces
        sb.AppendLine("\t#include \"sbox/pixel.slangh\"");
        if (LiftContext.CatalystFog && FogMode(p) != 0)   // opaque shaders stay as they were (and in s&box's shader cache): the fog pass covers them
        {
            // the mount: how this shader's output takes Catalyst's fog (catalyst_fog.hlsl), then the fog itself
            sb.AppendLine("\t#define CATALYST_FOG_MODE " + FogMode(p) + "   // " + FogModeName(FogMode(p)));
            sb.AppendLine("\t#include \"shaders/frostbite/catalyst_fog.hlsl\"");
        }
        sb.AppendLine("\t#include \"shaders/frostbite/object.hlsl\"");
        if (p.Family == Family.ForwardGlass || dist != null) sb.AppendLine("\t#include \"shaders/frostbite/glass.hlsl\"");
        sb.AppendLine();

        bool doubleSided = s.Signature.Values.Any(v => v.Contains("SV_IsFrontFace"));
        sb.AppendLine(doubleSided ? "\tRenderState( CullMode, NONE );" : "\tRenderState( CullMode, F_RENDER_BACKFACES ? NONE : DEFAULT );");
        foreach (var rs in p.RenderStates) sb.AppendLine("\t" + rs);

        // The default writes depth, so the nearest glass drawn would hide every other translucent
        // surface behind it. S_TRANSLUCENT only sets the blend, not this.
        if (blendedPass) sb.AppendLine("\tRenderState( DepthWriteEnable, false );");
        if (p.Family == Family.ForwardGlass || dist != null) sb.AppendLine("\tBoolAttribute( bWantsFBCopyTexture, true );");
        sb.AppendLine();

        Emit.OriginalInterface(sb, s.Leaf);
        Emit.Resources(sb, texs, samps, parms, rawBody.ToString() + (dist?.Raw ?? ""), r.Flags, null, r.Src.Leaf);
        if (dist != null)
        {
            sb.AppendLine("\t// The distortion pass's own samplers, under their own names: slot numbers mean different");
            sb.AppendLine("\t// states in different permutations.");
            foreach (var sp in dist.Samps)
                sb.AppendLine("\tSamplerState g_sSamplerD" + sp.Slot + " < Filter( " + sp.Filter + " ); AddressU( " + sp.U + " ); AddressV( " + sp.V + " ); >;");
            sb.AppendLine();
        }
        if (windows && p.Emission != null) sb.AppendLine("\tfloat g_flEmissiveScale < Attribute( \"MeEmissiveExposureScale\" ); Default( " + (LiftContext.GlowAsDrawn ? "0.0262" : "0.003") + " ); >;\n");
        bool steadyGlow = LiftContext.GlowAsDrawn && Regex.IsMatch(allText, @"\bexposureMultipliers\.\w*w");
        if (steadyGlow)
        {
            sb.AppendLine("\t// exposureMultipliers.w: one over the exposure, in Catalyst's units. A view without one (a reflection capture) takes the middle of the hour's range.");
            sb.AppendLine("\tfloat g_flCatalystUnit < Attribute( \"CatalystUnit\" ); Default( 0.0262 ); >;");
            sb.AppendLine("\tfloat g_flCatalystUsualExposure < Attribute( \"CatalystUsualExposure\" ); Default( 1.0 ); >;");
            sb.AppendLine("\tfloat Catalyst_WithoutExposure() { return rcp( g_flToneMapScalarLinear > 0.0 && g_flToneMapScalarLinear != 1.0 ? g_flToneMapScalarLinear * g_flCatalystUnit : g_flCatalystUsualExposure ); }");
            sb.AppendLine();
        }
        if (p.Array) sb.Append(Overlays.ArrayPs(arrays, tables));

        sb.AppendLine("\t[shader( \"pixel\" )] float4 MainPs( PixelInput i ) : SV_Target0");
        sb.AppendLine("\t{");
        if (lit) sb.AppendLine("\t\tCatalystLightmap_Begin( i.vLightmapUV, i.vNormalWs );");
        sb.AppendLine("\t\tMaterial m = Material::Init( i );");
        sb.AppendLine();
        bool usesPos = bindings.Any(b => b.Contains("vPositionFb"));
        bool usesCam = allText.Contains("cameraPos");
        bool usesTangent = bindings.Any(b => b.Contains("vTangent"));
        Emit.Frame(sb, usesPos, usesCam, usesTangent);
        sb.AppendLine();

        var locals = new List<string>();
        if (Regex.IsMatch(allText, @"\bexposureMultipliers\b")) locals.Add(steadyGlow ? "float4 exposureMultipliers = float4( 1.0, 1.0, 1.0, Catalyst_WithoutExposure() );    // s&box owns exposure" : "float4 exposureMultipliers = 1.0;    // s&box owns exposure");
        if (dist != null && dist.Body.Contains("projectionKxKyKzKw.xy"))
            locals.Add("float4 projectionKxKyKzKw = float4( g_matViewToProjection[0][0], g_matViewToProjection[1][1], 0, 0 );    // the projection's x and y scale");
        else if (Regex.IsMatch(allText, @"\bprojectionKxKyKzKw\b")) locals.Add("float4 projectionKxKyKzKw = 0.0;    // the depth divide is replaced below");
        if (Regex.IsMatch(allText, @"\bdistortionMaxValue\b"))
            locals.Add("float4 distortionMaxValue = float4( 1, 1, 1, 1 );    // engine clamp and encoding scale: not in the data, so no clamp, and the encoding cancels");
        if (Regex.IsMatch(allText, @"\bviewSettings\b")) locals.Add("float4 viewSettings = 1.0;            // the original's front-face sign");
        if (Regex.IsMatch(allText, @"\btime\b")) locals.Add("float3 time = g_flTime;");
        if (Regex.IsMatch(allText, @"\bscreenSize\b")) locals.Add("float4 screenSize = float4( g_vViewportSize, g_vInvViewportSize );");
        foreach (var l in locals) sb.AppendLine("\t\t" + l);
        if (locals.Count > 0) sb.AppendLine();

        sb.AppendLine("\t\t// Interpolants, as the original's vertex shader packed them.");
        foreach (var b in bindings) sb.AppendLine("\t\t" + b);
        sb.AppendLine();

        if (p.Array)
        {
            foreach (var a in arrays.Where(a => LiftContext.RuntimeArrays || Overlays.IndexParameter(a) != null))
                sb.AppendLine("\t\tTexture2DArray " + Overlays.ArrayLocal(a.Name) + " = Bindless::GetTexture2DArray( Frostbite_ArrayIndex( " + (LiftContext.RuntimeArrays ? Overlays.RuntimeIndex(a) : Overlays.IndexParameter(a)) + " ) );");
            sb.AppendLine();
        }

        var regs = Regex.Matches(bodyText, @"\br(\d+)\b").Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(n => n).ToList();
        var outs = Regex.Matches(bodyText, @"\bo(\d)\b").Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(n => n).ToList();
        if (regs.Count > 0) sb.AppendLine("\t\tfloat4 " + string.Join(", ", regs.Select(n => "r" + n + " = 0")) + ";");
        if (outs.Count > 0) sb.AppendLine("\t\tfloat4 " + string.Join(", ", outs.Select(n => "o" + n + " = 0")) + ";");
        // Frostbite array parameters, declared one material parameter per element (Emit.Resources): the array again
        foreach (var ap in parms.Where(q => q.IsArray && !q.Name.EndsWith("Slice") && Regex.IsMatch(bodyText + (dist?.Body ?? ""), @"\b" + Regex.Escape(q.Name) + @"\[")))
            sb.AppendLine("\t\t" + ap.Type + " " + ap.Name + "[" + ap.Count + "] = { " + string.Join(", ", Enumerable.Range(0, ap.Count).Select(i => ap.Name + "_" + i)) + " };");
        // the mount writer's integer siblings and helpers (see Regs.Names)
        var iregs = Regex.Matches(bodyText, @"\br(\d+)i\b").Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(n => n).ToList();
        if (iregs.Count > 0) sb.AppendLine("\t\tuint4 " + string.Join(", ", iregs.Select(n => "r" + n + "i = 0")) + ";   // integer bits");
        if (Regex.IsMatch(bodyText, @"\b(sinv|cosv)\b")) sb.AppendLine("\t\tfloat4 sinv = 0, cosv = 0;");
        if (Regex.IsMatch(bodyText, @"\b(ua|ub)\b")) sb.AppendLine("\t\tuint4 ua = 0, ub = 0;");
        if (Regex.IsMatch(bodyText, @"\b(vf|vi|vu)\b")) sb.AppendLine("\t\tfloat4 vf = 0; int4 vi = 0; uint4 vu = 0;");
        foreach (var idx in Regex.Matches(bodyText, @"\bidx\d+_[xyzw]\b").Select(m => m.Value).Distinct()) sb.AppendLine("\t\tint " + idx + " = 0;");
        sb.AppendLine();
        sb.AppendLine("\t\t// ---- Frostbite's own math, sliced to what reaches the material outputs ------------------");
        sb.Append(bodyText);
        sb.AppendLine("\t\t// ---- end of Frostbite's math ------------------------------------------------------------");
        sb.AppendLine();

        if (dist != null)
        {
            sb.AppendLine("\t\t// ---- Distortion pass, permutation " + s.Distortion.Permutation + ": the original's own math, under d_ names ------------");
            // What the distortion part reads that the main pass may not have declared: the tangent frame (a glass main
            // pass needs only the normal - SS_Fishtank_Glass) and the mount writer's scratch helpers.
            {
                string distText = string.Join("\n", dist.Bindings) + "\n" + dist.Body, soFar = sb.ToString();
                if (Regex.IsMatch(distText, @"\bvTangent[UV]\b") && !soFar.Contains("float3 vTangentU ="))
                {
                    sb.AppendLine("\t\tfloat3 vTangentU = normalize( i.vTangentUWs );");
                    sb.AppendLine("\t\tfloat3 vTangentV = -normalize( i.vTangentVWs );");
                }
                if (Regex.IsMatch(distText, @"\b(sinv|cosv)\b") && !soFar.Contains("float4 sinv = 0")) sb.AppendLine("\t\tfloat4 sinv = 0, cosv = 0;");
                if (Regex.IsMatch(distText, @"\b(ua|ub)\b") && !soFar.Contains("uint4 ua = 0")) sb.AppendLine("\t\tuint4 ua = 0, ub = 0;");
                if (Regex.IsMatch(distText, @"\b(vf|vi|vu)\b") && !soFar.Contains("float4 vf = 0")) sb.AppendLine("\t\tfloat4 vf = 0; int4 vi = 0; uint4 vu = 0;");
                foreach (var idx in Regex.Matches(distText, @"\bidx\d+_[xyzw]\b").Select(m => m.Value).Distinct())
                    if (!soFar.Contains("int " + idx + " = 0")) sb.AppendLine("\t\tint " + idx + " = 0;");
            }
            foreach (var b in dist.Bindings) sb.AppendLine("\t\t" + b);
            var dregs = Regex.Matches(dist.Body, @"\bd_r(\d+)\b").Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(n => n).ToList();
            if (dregs.Count > 0) sb.AppendLine("\t\tfloat4 " + string.Join(", ", dregs.Select(n => "d_r" + n + " = 0")) + ";");
            // the mount writer's integer siblings (r0i), renamed with the rest
            var diregs = Regex.Matches(dist.Body, @"\bd_r(\d+)i\b").Select(m => int.Parse(m.Groups[1].Value)).Distinct().OrderBy(n => n).ToList();
            if (diregs.Count > 0) sb.AppendLine("\t\tuint4 " + string.Join(", ", diregs.Select(n => "d_r" + n + "i = 0")) + ";");
            sb.AppendLine("\t\tfloat4 d_o0 = 0;");
            sb.Append(dist.Body);
            sb.AppendLine("\t\t// Frostbite blends (offset + 0.5) * w over a buffer cleared to 0.5, so what it applies is offset * w.");
            sb.AppendLine("\t\tfloat2 vRefractOffset = d_o0.xy - 0.5 * d_o0.w;");
            sb.AppendLine("\t\t// ---- end of the distortion pass --------------------------------------------------------");
            sb.AppendLine();
        }

        var hand = new StringBuilder();
        Handoff(hand, p);
        string handText = hand.ToString();
        if (dist != null)
        {
            // The last return is the shader's own result; the one before it is the tools view.
            int at = handText.LastIndexOf("\t\treturn ", StringComparison.Ordinal);
            int semi = handText.IndexOf(';', at);
            string expr = handText.Substring(at + "\t\treturn ".Length, semi - at - "\t\treturn ".Length);
            handText = handText.Substring(0, at)
                + "\t\tfloat4 vSurface = " + expr + ";\n"
                + "\t\t// The bent scene behind the water, then the water over it: Frostbite's transparent pass and\n"
                + "\t\t// its distortion pass, except that the water is not itself bent. The bent copy REPLACES what\n"
                + "\t\t// is behind: Frostbite resamples the finished image at the offset, already scaled by the\n"
                + "\t\t// pass's weight, and never blends the unbent image back in. Weighting the copy by d_o0.w and\n"
                + "\t\t// letting the screen keep the rest left a second, unrefracted image under the bent one.\n"
                + "\t\tfloat3 vBehind = g_tFrameBufferCopyTexture.SampleLevel( g_sBilinearMirror, Frostbite_GlassScreenUv( i.vPositionSs ) + vRefractOffset * g_vFrameBufferCopyInvSizeAndUvScale.zw, 0 ).rgb;\n"
                + "\t\treturn float4( vSurface.rgb * vSurface.a + vBehind * ( 1.0 - vSurface.a ), 1.0 );"
                + handText.Substring(semi + 1);
        }
        sb.Append(handText);

        sb.AppendLine("\t}");
        sb.AppendLine("#endif");

        r.Text = Emit.WithVertexColour(sb.ToString());
        return r;
    }

    sealed class DistortionPart
    {
        public List<string> Bindings;
        public string Body, Raw;
        public List<Param> Parms;
        public List<Tex> Texs;
        public List<Samp> Samps;
    }

    /// <summary>
    /// A distortion pass, sliced to the offset it writes and renamed so it can sit beside the main pass.
    /// </summary>
    /// <remarks>
    /// Kept roots are o0.xy and o0.w: the encoded offset and its weight. Registers, interpolants and
    /// outputs take a d_ prefix and samplers a D, because both passes number them independently. The
    /// depth test samples the scene at the BENT position, so its read keeps its own coordinates rather
    /// than taking the pixel's own depth as the main pass's soft-edge replacement does.
    /// </remarks>
    static DistortionPart Distortion(Source d, Harvest h, Lifted r, Source main, List<string> mainBindings)
    {
        // Not lit: a distortion pass writes an offset, not a colour, so it has no fog to zero. The lit
        // slicer zeroes v1 whenever it is not the position, which in SS_Anc_RunningWaterWall_01 - where
        // v1 is the pass's only interpolant, carrying UV, view depth and fade - folded the whole pass to
        // nothing. The two water shaders before it had position in v1, so it never showed.
        var slicer = NewSlicer(d, false);
        foreach (var st in Interpolants.Walk(d.Body)) { st.Keep = false; st.Zeroed = false; }
        slicer.Fold(d.Body);
        Slicer.Back(d.Body, new HashSet<string> { "o0.x", "o0.y", "o0.w" });

        var kept = Interpolants.Walk(d.Body).Where(x => x.Keep).ToList();
        var ip = Interpolants.Infer(d.Body);
        var bindings = Bind(d, ip, kept, r, true, out _, out _);

        var words = new HashSet<string>();
        foreach (var k in kept)
            if (k.Rhs != null && !k.Zeroed)
                foreach (Match m in Regex.Matches(k.Rhs, @"\b(external_\w+|texture_\w+|sampler\d+_s)\b")) words.Add(m.Value);
        var (parms, texs, samps) = Emit.Declarations(d, h, words, r.Flags);

        var raw = new StringBuilder();
        Emit.Body(raw, d.Body, "\t\t", t => t);
        string text = raw.ToString();
        foreach (var q in parms.Where(q => q.Name != q.Key && !char.IsDigit(q.Key[0])))
            text = Regex.Replace(text, @"(?<![\w.])" + Regex.Escape(q.Key) + @"\b", q.Name);
        text = Regex.Replace(text, @"\bg_tdepthBufferTexture\.Sample\(g_sSampler\d+, ([^)]*)\)\.x",
            "( Depth::GetLinear( ( $1 ) * g_vViewportSize ) / FB_UNITS_PER_METRE )");

        // Two interpolant .w components the generic binder cannot place, read off the vertex shader:
        // one copies the clip w, which is the view depth the offset divides by and the depth test
        // compares; the other is 1 - transparentCurve(distance), the engine's distance fade for
        // transparents, which s&box does not have and so is 1. Bound as a fade and as a UV they
        // stopped the bend shrinking with distance and broke the depth test.
        //
        // The clip w is matched on any single component: SS_Anc_RunningWaterWall_01 keeps it in o1.z,
        // with its UV in o1.xy and the fade in o1.w.
        //
        // A distortion pass has no fog, so a register the binder called fog is one it could not place.
        // Its plain vertex-input passthroughs take the main pass's binding for the same VS expression:
        // the two passes share vertex inputs, and the main pass has the evidence this one lacks.
        var vsLines = LiftContext.Inputs.Lines("vs", d.Leaf + "__p" + d.Permutation);
        if (vsLines != null)
        {
            var vs = vsLines.Select(l => l.Trim()).ToList();
            int clipAt = vs.FindIndex(l => Regex.IsMatch(l, @"^o0\.w = (.+);$"));
            string clipW = clipAt < 0 ? null : Regex.Match(vs[clipAt], @"^o0\.w = (.+);$").Groups[1].Value;
            bool fadeCurve = vs.Any(l => l.Contains("transparentCurve"));

            // Equal text is not equal value: registers are reused. SS_WaterStream_01 writes o0.w and
            // o3.z both from r0.x, but r0.x is a TBN component by the second, so a line only carries the
            // clip w if nothing writes that register component between it and o0.w.
            bool SameAsClipW(int at)
            {
                var reg = Regex.Match(clipW ?? "", @"^(r\d+)\.([xyzw])$");
                if (!reg.Success) return false;
                for (int k = Math.Min(at, clipAt) + 1; k < Math.Max(at, clipAt); k++)
                {
                    var w = Regex.Match(vs[k], @"^(r\d+)\.([xyzw]+) =");
                    if (w.Success && w.Groups[1].Value == reg.Groups[1].Value && w.Groups[2].Value.Contains(reg.Groups[2].Value)) return false;
                }
                return true;
            }

            var mainVsLines = LiftContext.Inputs.Lines("vs", main.Leaf + "__p" + main.Permutation);
            var mainVs = mainVsLines != null
                ? mainVsLines.Select(l => Regex.Match(l.Trim(), @"^o([1-9])\.([xyzw]+) = (v\d+\.[xyzw]+);$")).Where(m => m.Success).ToList()
                : new List<Match>();
            var unplaced = bindings.Where(b => b.Contains("// fog inscatter")).Select(b => Regex.Match(b, @"^float4 (v\d+) ").Groups[1].Value).ToHashSet();

            for (int li = 0; li < vs.Count; li++)
            {
                var m = Regex.Match(vs[li], @"^o([1-9])\.([xyzw]+) = (.+);$");
                if (!m.Success) continue;
                string v = "v" + m.Groups[1].Value, comp = m.Groups[2].Value, rhs = m.Groups[3].Value, value = null;
                if (comp.Length == 1 && clipW != null && rhs == clipW && SameAsClipW(li))
                    value = "( Depth::Linearize( Depth::Normalize( i.vPositionSs.z ) ) / FB_UNITS_PER_METRE );   // the clip w: view depth in metres";
                else if (comp == "w" && fadeCurve && Regex.IsMatch(rhs, @"^1 \+ -r\d+\.x$"))
                    value = "1.0;   // 1 - transparentCurve(distance): Frostbite's distance fade for transparents, which s&box does not have";
                else if (unplaced.Contains(v))
                {
                    var same = mainVs.FirstOrDefault(x => x.Groups[3].Value == rhs && x.Groups[2].Value.Length == comp.Length);
                    string prefix = same == null ? null : "v" + same.Groups[1].Value + "." + same.Groups[2].Value + " = ";
                    string mb = prefix == null ? null : mainBindings.FirstOrDefault(b => b.StartsWith(prefix));
                    if (mb != null)
                        value = mb.Substring(prefix.Length).TrimEnd().TrimEnd(';') + ";   // a vertex input copied through, bound as the main pass binds the same copy";
                }
                if (value == null) continue;
                if (unplaced.Contains(v))
                    bindings = bindings.Select(b => b.StartsWith("float4 " + v + " ") ? "float4 " + v + " = 0;" : b).ToList();
                bindings.RemoveAll(b => Regex.IsMatch(b, @"^" + v + @"\.(" + comp + @"|xyzw) ="));
                int decl = bindings.FindIndex(b => b.StartsWith("float4 " + v + " "));
                if (decl < 0) { bindings.Add("float4 " + v + " = 0;"); decl = bindings.Count - 1; }
                bindings.Insert(decl + 1, v + "." + comp + " = " + value);
            }
        }

        static string Rename(string t) => Regex.Replace(Regex.Replace(t, @"\b([rvo])(\d+)(i?)\b", "d_$1$2$3"), @"\bg_sSampler(\d+)\b", "g_sSamplerD$1");
        return new DistortionPart
        {
            Bindings = bindings.Select(Rename).ToList(),
            Body = Rename(text),
            Raw = raw.ToString(),
            Parms = parms, Texs = texs, Samps = samps,
        };
    }


    /// <summary>
    /// How a shader's output takes Catalyst's fog in the mount (LiftContext.CatalystFog): 0 opaque - the fog pass does it;
    /// 1 blended - colour x transmittance + in-scatter (glass too: the source is fogged before the transmission split, the
    /// original's order); 2 additive - x transmittance only, adding fog colour would brighten; 3 multiply - toward 1;
    /// 4 premultiplied - the in-scatter weighted by coverage.
    /// </summary>
    static int FogMode(Plan p) =>
        p.Family == Family.ForwardGlass ? 1 :
        p.Family == Family.DecalMultiply ? 3 :
        !p.Blended ? 0 :
        p.Additive ? 2 :
        p.Premultiplied ? 4 : 1;

    static string FogModeName(int mode) => mode switch
    {
        0 => "opaque: the mount's fog pass fogs it", 1 => "blended: fogs itself", 2 => "additive: dimmed by the fog only",
        3 => "multiply: toward 1 by the fog", _ => "premultiplied: in-scatter by coverage",
    };

    /// <summary>An output wrapped in the mount's fog, where the shading helpers would not have fogged it themselves.</summary>
    static string Fogged(Plan p, string expr) => LiftContext.CatalystFog && FogMode(p) != 0 ? "CatalystFog_Apply( m.WorldPosition, " + expr + " )" : expr;
    static void Handoff(StringBuilder sb, Plan p)
    {
        if (p.Family == Family.DecalMultiply)
        {
            sb.AppendLine("\t\treturn " + Fogged(p, "float4( o1.xyz, 1.0 )") + ";");
            return;
        }
        if (p.Family == Family.Unlit)
        {
            // p.Emission rather than o0.xyz: it carries g_flEmissiveScale where the original went
            // through exposureMultipliers. Returning o0 directly declared the scale and never used
            // it, so this family drew raw intensities in the hundreds beside everything else's 0.003.
            sb.AppendLine("\t\treturn " + Fogged(p, "float4( " + p.Emission + ", " + (p.Premultiplied ? "o0.w" : "1.0") + " )") + ";");
            return;
        }

        if (p.Albedo != null) sb.AppendLine("\t\tm.Albedo = " + p.Albedo + ";");
        sb.AppendLine(p.HasNormal ? "\t\tm.Normal = normalize( " + NormalReg + ".zxy );   // Frostbite (x,y,z) -> Source (z,x,y)" : "\t\tm.Normal = vGeoNormal;");
        if (p.Smoothness != null) sb.AppendLine("\t\tm.Roughness = Frostbite_RoughnessMirrorSafe( " + p.Smoothness + " );");
        if (p.Roughness != null) sb.AppendLine("\t\tm.Roughness = max( " + p.Roughness + ", 0.02 );   // the FG table reads roughness squared; floor as Frostbite_RoughnessMirrorSafe");
        if (p.Metal != null) sb.AppendLine("\t\tm.Metalness = " + p.Metal + ";");
        if (p.Translucent) sb.AppendLine("\t\tm.Transmission = m.Albedo * ( 1.0 - o2.y );");
        if (p.Emission != null) sb.AppendLine("\t\tm.Emission = " + p.Emission + ";");
        if (p.Opacity != null) sb.AppendLine("\t\tm.Opacity = saturate( " + p.Opacity + " );");
        sb.AppendLine();
        sb.AppendLine("\t\tm.WorldTangentU = i.vTangentUWs;");
        sb.AppendLine("\t\tm.WorldTangentV = i.vTangentVWs;");
        sb.AppendLine("\t\tm.TextureCoords = i.vTextureCoords.xy;");
        sb.AppendLine();
        if (p.DebugTable != null)
        {
            sb.AppendLine("\t\t// Port-only: see fb_texture_arrays_debug.");
            sb.AppendLine("\t\tif ( g_bDebugSlices )");
            sb.AppendLine("\t\t{");
            sb.AppendLine("\t\t\tif ( !MeTextureArraysBound )");
            sb.AppendLine("\t\t\t\treturn float4( 0.1, 0.0, 0.1, 1.0 );");
            sb.AppendLine();
            sb.AppendLine("\t\t\treturn float4( Frostbite_DebugSliceColour( Frostbite_ArraySlice( Me" + p.DebugTable + "03, Me" + p.DebugTable + "47, Frostbite_SubMaterialIndex( i.vColor ) ) ), 1.0 );");
            sb.AppendLine("\t\t}");
            sb.AppendLine();
        }
        if (p.F0 == null)
        {
            sb.AppendLine("\t\treturn " + Fogged(p, "ShadingModelStandard::Shade( m )") + ";");
            return;
        }
        sb.AppendLine("\t\tif ( ToolsVis::WantsToolsVis() )");
        sb.AppendLine("\t\t\treturn ShadingModelStandard::Shade( m );");
        sb.AppendLine();
        if (p.Family == Family.ForwardGlass && p.Coverage != null)
            sb.AppendLine("\t\treturn Frostbite_ShadeGlass( m, " + p.F0 + ", " + p.Coverage + ", " + p.Transmission + ", Frostbite_GlassScreenUv( i.vPositionSs ) );");
        else
            sb.AppendLine("\t\treturn Frostbite_ShadeWithF0( m, " + p.F0 + " );");
    }

    static void Header(StringBuilder sb, Source s, Lifted r, Plan p)
    {
        sb.AppendLine("//=========================================================================================================");
        sb.AppendLine("// " + s.Leaf);
        sb.AppendLine("//");
        sb.AppendLine("// GENERATED by ShaderLift from the compiled Frostbite original. Do not hand-edit: change the tool.");
        sb.AppendLine("//");
        sb.AppendLine("//   source       " + s.FrostbitePath);
        sb.AppendLine("//   permutation  " + s.Permutation + " (" + s.Mode + "), decompiled with 3Dmigoto cmd_Decompiler");
        sb.AppendLine("//   kept         " + r.Kept + " of " + r.Total + " statements; the rest is Frostbite engine, not material");
        sb.AppendLine("//");
        sb.AppendLine("// Cut at the handoff: Enlighten, sky visibility, the instance buffer, fog, the light loops and the");
        sb.AppendLine("// G-buffer normal encoding. Engine inputs fold to zero, so what survives is the material's own.");
        if (r.Facts.Count > 0) sb.AppendLine("//");
        foreach (var f in r.Facts) sb.AppendLine("// " + f);
        var flags = r.Flags.Distinct().ToList();
        if (flags.Count > 0)
        {
            sb.AppendLine("//");
            sb.AppendLine("// NEEDS REVIEW:");
            foreach (var f in flags) sb.AppendLine("//   - " + f);
        }
        sb.AppendLine("//=========================================================================================================");
        sb.AppendLine();
    }

    /// <summary>
    /// What each interpolant holds. There is no vertex shader bytecode to consult, so this comes
    /// from how the pixel shader uses each one, and the original's packing does vary per shader.
    /// </summary>
    static List<string> Bind(Source s, Interpolants ip, List<Stmt> kept, Lifted r, bool forward, out bool secondUv, out bool colour)
    {
        secondUv = false;
        colour = false;
        var swizzles = new Dictionary<string, HashSet<string>>();
        foreach (var k in kept)
        {
            if (k.Rhs == null || k.Zeroed) continue;
            foreach (Match m in Regex.Matches(k.Rhs, @"(?<![\w.])(v\d+)(?:\.([xyzw]+))?"))
            {
                string reg = m.Groups[1].Value;
                if (!swizzles.TryGetValue(reg, out var set)) swizzles[reg] = set = new();
                set.Add(m.Groups[2].Success ? m.Groups[2].Value : "xyzw");
            }
        }

        string evidence = string.Join("\n", kept.Where(k => k.Rhs != null && !k.Zeroed).Select(k => k.Rhs));
        var vs = VsFacts.Load(s.Leaf, s.Permutation.ToString());

        var lines = new List<string>();
        var regs = swizzles.Keys.OrderBy(x => int.Parse(x.Substring(1))).ToList();
        HashSet<char> Comps(string reg) => swizzles[reg].SelectMany(z => z).ToHashSet();

        // v1 is fog in the lit forward paths, but only by habit: the emissive passes keep world
        // position or vertex colour there, so the vertex shader's word goes first.
        bool IsFog(string v)
        {
            if (!forward || ip.PositionReg == v) return false;
            string role = vs?.Role(s.Signature.GetValueOrDefault(v, ":").Split(':')[1]);
            return role == "fog" || (v == "v1" && role == null);
        }

        // The position's .w is usually a fade, but a decal keeps its first U there and its V in the next
        // register's .w. Leaving it out read every dirt mask at U = 0: one column, so a flat tone over the
        // whole quad, which DirtStrength turned into a dark square.
        bool PositionWIsUv(string v) => vs?.UvOfW(s.Signature.GetValueOrDefault(v, ":").Split(':')[1]) != null;

        // a texcoord pair packed into the free .w of two neighbouring interpolants
        var wRegs = regs.Where(v => swizzles[v].Any(q => q.Contains('w') && !q.Contains('z'))
                                    && !s.Signature.GetValueOrDefault(v, "").StartsWith("uint")
                                    && !IsFog(v) && (v != ip.PositionReg || PositionWIsUv(v))).ToList();

        var rowAxes = new[] { "y", "z", "x" }; // Frostbite x,y,z, as Source components

        foreach (string v in regs)
        {
            string sig = s.Signature.GetValueOrDefault(v, "float4:");
            var comps = Comps(v);

            if (sig.Contains("SV_IsFrontFace")) { lines.Add("uint4 " + v + " = i.vFrontFacing ? 1 : 0;"); continue; }
            if (sig.Contains("SV_Position")) { lines.Add("float4 " + v + " = i.vPositionSs;"); continue; }
            if (sig.StartsWith("uint")) { lines.Add("uint4 " + v + " = (uint)round( saturate( i.vColor.r ) * 255.0 );   // SubMaterialIndex, raw in vertex colour red"); continue; }

            if (IsFog(v))
            {
                lines.Add("float4 " + v + " = 0;   // fog inscatter and extinction: Shade applies s&box's own");
                continue;
            }

            lines.Add("float4 " + v + " = 0;");

            int row = ip.Rows != null ? Array.IndexOf(ip.Rows, v) : -1;
            bool xyzRead = comps.Overlaps("xyz");
            string sem = sig.Substring(sig.IndexOf(':') + 1);
            string vsRole = vs?.Role(sem);

            // Settled by the vertex shader, ahead of anything inferred from use. Object space is
            // Frostbite's axes, and metres, so it gets the same treatment as vPositionFb.
            if (xyzRead && vsRole == "objpos")
            {
                lines.Add(v + ".xyz = i.vPositionOs.yzx / FB_UNITS_PER_METRE;");
            }
            else if (xyzRead && vsRole == "objdir")
            {
                // The object-space normal, which s&box decodes and does not hand over. Rebuilt from
                // the object position's derivatives, so it is the face normal: what these shaders
                // use it for, finding which way a flat wall runs. The world pair settles its sign.
                lines.Add("float3 vObjectNormal = cross( ddx( i.vPositionOs ), ddy( i.vPositionOs ) );");
                lines.Add("vObjectNormal *= sign( dot( cross( ddx( m.WorldPosition ), ddy( m.WorldPosition ) ), vGeoNormal ) );");
                lines.Add(v + ".xyz = normalize( vObjectNormal ).yzx;");
            }
            else if (xyzRead && vsRole == "worldpos" && row < 0 && v != ip.PositionReg)
            {
                lines.Add(v + ".xyz = vPositionFb;");
            }
            else if (xyzRead && vsRole == "scale")
            {
                // The instance's scale. Not available here, but world and object triangle areas
                // differ by exactly its square, which holds on any surface angle. One number, so a
                // non-uniformly scaled instance gets its average: the original has one per axis.
                lines.Add(v + ".xyz = sqrt( length( cross( ddx( m.WorldPosition ), ddy( m.WorldPosition ) ) ) / max( length( cross( ddx( i.vPositionOs ), ddy( i.vPositionOs ) ) ), 0.00000001 ) ).xxx;");
                r.Flags.Add(v + " is the instance scale, read as uniform");
            }
            else if (xyzRead && vsRole == "fade")
            {
                lines.Add(v + ".x = 1.0;   // per-instance fade: s&box owns LOD fade");
            }
            else if (xyzRead && row < 0 && (vs?.Row(sem) ?? -1) >= 0)
            {
                // A TBN row the pixel shader never reads as a matrix, so nothing in it marks the
                // statement Infer looks for: hair reads only the third column, as .z.
                string a = rowAxes[vs.Row(sem)];
                lines.Add(v + ".xyz = float3( vTangentU." + a + ", vTangentV." + a + ", vGeoNormal." + a + " );");
            }
            else if (xyzRead && row < 0 && vsRole == "normal") lines.Add(v + ".xyz = vGeoNormal.yzx;");
            else if (xyzRead && row < 0 && vsRole == "tangent") lines.Add(v + ".xyz = vTangentU.yzx;");
            else if (xyzRead && row < 0 && vsRole == "bitangent") lines.Add(v + ".xyz = vTangentV.yzx;");
            else if (row >= 0 && xyzRead)
            {
                string a = rowAxes[row];
                lines.Add(v + ".xyz = float3( vTangentU." + a + ", vTangentV." + a + ", vGeoNormal." + a + " );");
            }
            else if (vs != null && vs.IsSecondSetPair(sem))
            {
                // The vertex shader swaps the packed sets, so .xy here is the model's second set.
                lines.Add(v + ".xy = i.vTextureCoords.zw;");
                if (comps.Contains('z')) lines.Add(v + ".zw = i.vTextureCoords.xy;");
                secondUv = true;
            }
            else if (v == ip.PositionReg)
            {
                lines.Add(v + ".xyz = vPositionFb;");
                if (comps.Contains('w') && forward && !PositionWIsUv(v))
                    lines.Add(v + ".w = 1.0;   // per-instance fade: s&box owns LOD fade");
            }
            else if (v == ip.NormalReg && xyzRead) lines.Add(v + ".xyz = vGeoNormal.yzx;");
            else if (xyzRead)
            {
                var z = swizzles[v];
                bool worldTiled = z.Any(q => q == "xz" || q == "zy" || q == "xzxy");
                bool looksUv = z.Any(q => q == "xy" || q == "xyxy" || q == "zw") && !z.Contains("xyz");
                if (looksUv)
                {
                    lines.Add(v + ".xy = i.vTextureCoords.xy;");
                    if (comps.Contains('z')) { lines.Add(v + ".zw = i.vTextureCoords.zw;"); secondUv = true; }
                }
                else if (Regex.IsMatch(evidence, @"abs\(" + v + @"\.xyz\) /"))
                {
                    // The window hash: abs( position ) / _BuildingFloorHeight. SS_BuildingArray proved
                    // this is object space, because a world-space seed would change when a building moves.
                    lines.Add(v + ".xyz = i.vPositionOs.yzx / FB_UNITS_PER_METRE;");
                }
                else if (vsRole == "uvpair")
                {
                    // After looksUv, which already handles the common reads: this is for [y], [yx]
                    // and the like. The first UV input, by the vertex shader's own word.
                    lines.Add(v + ".xy = i.vTextureCoords.xy;");
                }
                else if (vsRole == "colour-proven")
                {
                    // Whole, and a separate attribute carries the UVs, so this one cannot be a
                    // packed texcoord pair.
                    colour = true;
                    lines.Add(v + ".xyz = " + Emit.VertexColour + ".xyz;"); if (comps.Contains('w')) lines.Add(v + ".w = " + Emit.VertexColour + ".a;");
                }
                else if (worldTiled) lines.Add(v + ".xyz = vPositionFb;");
                else if (Regex.IsMatch(evidence, @"dot\(r\d+\.[xyzw]{3}, " + v + @"\.xyz\)") && z.Contains("zyx"))
                {
                    lines.Add(v + ".xyz = vTangentU.yzx;");
                    r.Flags.Add(v + " assumed to be the world tangent, from how it is used");
                }
                else if (z.Contains("zx") || z.Contains("xyz"))
                {
                    // A normal is a claim that needs evidence. Falling back to it silently is what
                    // would have fed SS_BuildingArray's window hash a normal instead of a position.
                    bool proven = Regex.IsMatch(evidence, @"abs\(" + v + @"\.zx\)|float2\(-1,1\) \* " + v + @"\.zx|\+ -?" + v + @"\.xyz\b|^" + v + @"\.xyz$|\(" + v + @"\.xyz, " + v + @"\.xyz\)", RegexOptions.Multiline);
                    lines.Add(v + ".xyz = vGeoNormal.yzx;");
                    if (!proven) r.Flags.Add("interpolant " + v + " read as [" + string.Join(" ", z) + "] bound to the normal WITHOUT evidence");
                }
                else if (z.All(q => q.All(c => c == 'z')))
                {
                    colour = true;
                    lines.Add(v + ".z = " + Emit.VertexColour + ".z;");
                    r.Flags.Add(v + ".z assumed to be vertex colour blue (a 0-1 mask, and there is no vertex shader to confirm it)");
                }
                else if (vsRole == "colour" && z.All(q => q is "xy" or "yx"))
                {
                    // The same whole-float4 passthrough, but read only as a coordinate PAIR, and the
                    // vertex shader carries no other texcoord for the material's textures to use. That
                    // is the packed UV attribute (set one in .xy, set two in .zw), not colour.
                    // SS_Rotate reads it as [yx] and turns it about (0.5, 0.5) to spin its fan: bound
                    // to colour, every pixel sampled one point, so the surface was one flat tone that
                    // strobed as the rotation carried that point across the texture. A single channel
                    // (v1.x, v1.y) is still a blend mask and stays colour - seven shaders read it so.
                    lines.Add(v + ".xy = i.vTextureCoords.xy;");
                    r.Flags.Add(v + " read as [" + string.Join(" ", z) + "]: the packed UV attribute, the vertex shader's only texcoord");
                }
                else if (vsRole == "colour" && z.All(q => q is "zw" or "wz"))
                {
                    // The second set of that packed attribute, read on its own.
                    lines.Add(v + ".zw = i.vTextureCoords.zw;");
                    secondUv = true;
                    r.Flags.Add(v + " read as [" + string.Join(" ", z) + "]: the packed attribute's second UV set, the vertex shader's only texcoord");
                }
                else if (vsRole == "colour")
                {
                    // Last, and only for what is otherwise unresolved. A whole float4 passed through
                    // is NOT proof of colour: Frostbite also packs two UV sets into one attribute,
                    // which is what the looksUv test above is for.
                    colour = true;
                    lines.Add(v + ".xyz = " + Emit.VertexColour + ".xyz;"); if (comps.Contains('w')) lines.Add(v + ".w = " + Emit.VertexColour + ".a;");
                    r.Flags.Add(v + " read as vertex colour: a float4 passthrough no other reading fits");
                }
                else r.Flags.Add("unresolved interpolant " + v + " read as [" + string.Join(" ", z) + "]");
            }

            // Frostbite z of the TBN, packed into .w across three outputs: looks like a UV, is not one.
            if (vs?.PackedRowColumn(sem) is { } packedColumn)
            {
                lines.Add(v + ".w = " + packedColumn + "." + rowAxes[2] + ";");
                continue;
            }

            string wUv = wRegs.Contains(v) ? vs?.UvOfW(sem) : null;

            // .zw is only proven to be the second set when .xy of the same attribute is in use too.
            // Read alone it could be either, and the first set is what these have always drawn with.
            if ((wUv == "z" || wUv == "w") && wRegs.Count >= 2 && wRegs.IndexOf(v) < 2
                && !wRegs.Any(q => vs.UvOfW(s.Signature.GetValueOrDefault(q, ":").Split(':')[1]) is "x" or "y"))
            {
                wUv = null;
                r.Flags.Add(v + ".w is .zw of a UV attribute with no .xy in use; kept on the first set");
            }

            if (wUv != null)
            {
                lines.Add(v + ".w = i.vTextureCoords." + wUv + ";");
                if (wUv == "z" || wUv == "w") secondUv = true;
            }
            else if (wRegs.Contains(v) && wRegs.Count < 2 && vsRole == "colour-proven" && lines.Contains(v + ".zw = i.vTextureCoords.zw;"))
            {
                // the second set's V, bound just above with the rest of the pair: no mesh of the eight shaders
                // that come here has vertex colour
            }
            else if (wRegs.Contains(v) && wRegs.Count < 2 && vsRole == "colour-proven")
            {
                colour = true;
                lines.Add(v + ".w = " + Emit.VertexColour + ".w;");
            }
            else if (wRegs.Contains(v))
            {
                int idx = wRegs.IndexOf(v);
                if (wRegs.Count < 2) r.Flags.Add("lone .w interpolant " + v);
                else if (idx == 0) lines.Add(v + ".w = i.vTextureCoords.x;");
                else if (idx == 1) lines.Add(v + ".w = i.vTextureCoords.y;");
                else r.Flags.Add("third .w interpolant " + v);
            }
        }
        return lines;
    }
}

public static class Overlays
{
    // The port's array plumbing. None of this is Frostbite: a vmat cannot name a Texture2DArray, so
    // FrostbiteTextureArrays.cs builds the arrays at load and hands them over as bindless indices.
    // The names here are the loader's, so nothing about it changes per shader.
    public const string ArrayCommon = @"
	#define PORT_ARRAYS ""Port,10/Texture Arrays,0/0""
";

    /// <summary>The loader's parameter for a texture slot, or null if it has no such slot.</summary>
    public static string IndexParameter(string texture) => texture switch
    {
        "Diffuse" => "MeDiffuseArrayIndex",
        "Normal" => "MeNormalArrayIndex",
        "RSM" => "MeRSMArrayIndex",
        "_InteriorRoom" => "MeInteriorArrayIndex",
        "_BlindsTexture" => "MeBlindsArrayIndex",
        _ => null,
    };

    /// <summary>
    /// The same for a whole slot. Arrays baked under Frostbite's auto-names (Texture2, Texture) say
    /// nothing through the slot name, so their asset is the only record of what they hold.
    /// SS_BuildingBackdrop_StaticEmissive_Array's mask has no slot of its own and takes the RSM one.
    /// </summary>
    public static string IndexParameter(Tex t)
    {
        string asset = (t.Asset ?? "").ToLowerInvariant();
        return IndexParameter(t.Name)
            ?? (asset.EndsWith("_d_array") ? "MeDiffuseArrayIndex"
              : asset.EndsWith("_mask_array") ? "MeRSMArrayIndex"
              : null);
    }

    public static bool IsDiffuse(Tex t) => IndexParameter(t) == "MeDiffuseArrayIndex";

    /// <summary>The mount's two parameters for an array slot (LiftContext.RuntimeArrays): its bindless index, and 1 where its texels are sRGB.</summary>
    public static string RuntimeIndex(Tex t) => "Me" + t.Name.TrimStart('_') + "ArrayIndex";
    public static string RuntimeSrgb(Tex t) => "Me" + t.Name.TrimStart('_') + "ArraySrgb";

    public static string ArrayLocal(string texture) => "t" + texture.TrimStart('_') + "Array";

    public static string ArrayPs(List<Tex> arrays, List<string> tables)
    {
        var sb = new System.Text.StringBuilder();
        if (LiftContext.RuntimeArrays)
            foreach (var a in arrays)
            {
                sb.AppendLine("\tfloat " + RuntimeIndex(a) + " < UiGroup( PORT_ARRAYS ); Default1( 0.0 ); >;");
                sb.AppendLine("\tfloat " + RuntimeSrgb(a) + " < UiGroup( PORT_ARRAYS ); Default1( 0.0 ); >;");
            }
        else foreach (var a in arrays.Where(a => IndexParameter(a) != null))
            sb.AppendLine("\tfloat " + IndexParameter(a) + " < UiGroup( PORT_ARRAYS ); Default1( 0.0 ); >;");
        sb.AppendLine();
        sb.AppendLine("\tbool MeTextureArraysBound < UiGroup( PORT_ARRAYS ); Default( 0 ); >;");
        sb.AppendLine();
        sb.AppendLine("\t// Development aid, off unless fb_texture_arrays_debug turns it on.");
        sb.AppendLine("\tbool g_bDebugSlices < Attribute( \"MeDebugArraySlices\" ); Default( 0 ); >;");
        sb.AppendLine();
        if (tables.Count > 0)
        {
            sb.AppendLine("\t// Frostbite's slice tables, float4[8] there and split in two here because a material parameter");
            sb.AppendLine("\t// cannot be wider than one float4. FrostbiteTextureArrays reads the whole table and halves it.");
            foreach (var t in tables)
            {
                sb.AppendLine("\tfloat4 Me" + t + "03 < UiGroup( PORT_ARRAYS ); Default4( 0.0, 0.0, 0.0, 0.0 ); >;");
                sb.AppendLine("\tfloat4 Me" + t + "47 < UiGroup( PORT_ARRAYS ); Default4( 0.0, 0.0, 0.0, 0.0 ); >;");
            }
            sb.AppendLine();
        }
        if (LiftContext.RuntimeArrays) { sb.Append(Helpers.Substring(0, Helpers.IndexOf("	// The 2D inputs are a real fallback"))); sb.Append(RuntimeHelper); return sb.ToString(); }
        sb.Append(Helpers);
        var diffuse = arrays.FirstOrDefault(IsDiffuse);
        if (diffuse != null) sb.Append(DiffuseHelper.Replace("g_tDiffuse", "g_t" + diffuse.Name));
        return sb.ToString();
    }

    const string Helpers = @"	// Frostbite's uint interpolant came through the export as a vertex-colour layer named
	// SubMaterialIndex, so it arrives as COLOR0 with the index raw in R, as UNORM8.
	uint Frostbite_SubMaterialIndex( float4 vColor )
	{
		return (uint)round( saturate( vColor.r ) * 255.0 );
	}

	float Frostbite_ArraySlice( float4 vLow, float4 vHigh, uint nIndex )
	{
		nIndex = min( nIndex, 7u );
		return nIndex < 4u ? vLow[ nIndex ] : vHigh[ nIndex - 4u ];
	}

	// A negative index is an out-of-bounds descriptor read, and a material the loader has not
	// reached yet is perfectly ordinary. The C# side guards the same thing.
	uint Frostbite_ArrayIndex( float flIndex )
	{
		return (uint)max( (int)flIndex, 0 );
	}

	// The 2D inputs are a real fallback: a material whose arrays have not finished building renders
	// from its first slice rather than black.
	float4 Me_Sample( SamplerState s, Texture2DArray tArray, Texture2D tFlat, float3 vUV )
	{
		return MeTextureArraysBound ? tArray.Sample( s, vUV ) : Tex2DS( tFlat, s, vUV.xy );
	}

	// For the non-diffuse arrays Frostbite stores as sRGB, TA_Interior and TA_WinBlind. The array is
	// raw pixels with no sRGB view, so read through Me_Sample they come out more than twice too
	// bright. The 2D input is declared Srgb and the hardware has already done it.
	float4 Me_SampleSrgb( SamplerState s, Texture2DArray tArray, Texture2D tFlat, float3 vUV )
	{
		if ( !MeTextureArraysBound )
			return Tex2DS( tFlat, s, vUV.xy );

		float4 vSample = tArray.Sample( s, vUV );
		return float4( SrgbGammaToLinear( vSample.rgb ), vSample.a );
	}

";

    const string RuntimeHelper = @"	// One slice of an array the mount built from the game's texture. The array has no sRGB view, so what the game stored
	// as sRGB is decoded here; flSrgb comes from the texture's own format.
	float4 Me_SampleSlice( SamplerState s, Texture2DArray tArray, float3 vUV, float flSrgb )
	{
		if ( !MeTextureArraysBound )
			return float4( 0.5, 0.5, 0.5, 1.0 );

		float4 vSample = tArray.Sample( s, vUV );
		return flSrgb > 0.5 ? float4( SrgbGammaToLinear( vSample.rgb ), vSample.a ) : vSample;
	}

";

    const string DiffuseHelper = @"	// SrgbGammaToLinear on the array path only: the array is raw pixels with no sRGB view, while the
	// 2D input is declared Srgb and the hardware has already done it.
	float4 Me_SampleDiffuse( SamplerState s, Texture2DArray tArray, float3 vUV )
	{
		if ( !MeTextureArraysBound )
			return Tex2DS( g_tDiffuse, s, vUV.xy );

		float4 vSample = tArray.Sample( s, vUV );
		return float4( SrgbGammaToLinear( vSample.rgb ), vSample.a );
	}

";
}