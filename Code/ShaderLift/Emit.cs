// Turns a sliced Frostbite body into an s&box .shader.
//
// The body stays Frostbite's own register code, in Frostbite's own frame: inputs are converted to
// Frostbite axes and metres on the way in, and the world normal is converted back on the way out.
// Nothing between those two lines is altered, so any statement here can be checked against the
// decompile, and every world-space constant keeps the value the bytecode has.
using System.Linq;
using System.Collections.Generic;
using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Frostbite3.ShaderLift;

public class Csv
{
    public List<string> Header = new();
    public List<string[]> Rows = new();

    public static Csv Parse(IReadOnlyList<string> lines)
    {
        var csv = new Csv();
        if (lines == null || lines.Count == 0) return csv;
        csv.Header = Split(lines[0]);
        for (int i = 1; i < lines.Count; i++)
            if (lines[i].Length > 0) csv.Rows.Add(Split(lines[i]).ToArray());
        return csv;
    }

    static List<string> Split(string line)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else quoted = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { parts.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        parts.Add(sb.ToString());
        return parts;
    }

    public int Col(string n) => Header.IndexOf(n);
}

public class Harvest
{
    public Dictionary<string, List<string[]>> Externals, TexConsts, Samplers;
    public Dictionary<string, string> PermSig = new();
    public int eSig, eKind, eName, eDef, tSig, tSlot, tName, sSig, sSlot, sFilter, sU, sV, sW;

    public Harvest()
    {
        Csv Table(string name) => Csv.Parse(LiftContext.Inputs.Lines("harvest", name) ?? throw new InvalidOperationException("no harvest table " + name));
        var perms = Table("permutations.csv");
        int a = perms.Col("shader"), b = perms.Col("permutation"), c = perms.Col("psSigId");
        foreach (var r in perms.Rows) PermSig[r[a] + "|" + r[b]] = r[c];

        Dictionary<string, List<string[]>> Index(Csv csv)
        {
            int col = csv.Col("shader");
            var d = new Dictionary<string, List<string[]>>();
            foreach (var r in csv.Rows)
            {
                
                if (!d.TryGetValue(r[col], out var l)) d[r[col]] = l = new();
                l.Add(r);
            }
            return d;
        }

        var e = Table("externals.csv");
        Externals = Index(e); eSig = e.Col("psSigId"); eKind = e.Col("kind"); eName = e.Col("name"); eDef = e.Col("defaultValue");
        var t = Table("textureconstants.csv");
        TexConsts = Index(t); tSig = t.Col("psSigId"); tSlot = t.Col("slot"); tName = t.Col("name");
        var s = Table("samplers.csv");
        Samplers = Index(s); sSig = s.Col("psSigId"); sSlot = s.Col("slot"); sFilter = s.Col("filter"); sU = s.Col("addressU"); sV = s.Col("addressV"); sW = s.Col("addressW");
    }
}

public class Param { public string Name, Key, Type; public bool IsBool, IsArray; public int Count; public string Default; }
public class Tex { public string Name; public int Reg; public bool Array, Volume; public string Asset; }
public class Samp { public int Slot; public string Filter = "ANISO", U = "WRAP", V = "WRAP", W = "WRAP"; }

public class Lifted
{
    public Source Src;
    public string Text;
    public string RelPath;
    public string Family;
    public int Kept, Total;
    public List<string> Flags = new();
    public List<string> Facts = new();
    public HashSet<string> Roots, Fog;

    /// <summary>What the shader declares for a material to set, for a loader binding one at runtime: every texture slot
    /// (with its baked default asset) and every parameter, under the names the .shader uses.</summary>
    public List<Tex> Textures = new();
    public List<Param> Params = new();

    /// <summary>What the shader declares to the engine: drawn after the opaque scene over what is behind it, or alpha tested.</summary>
    public bool Translucent, AlphaTest;
}

public static class Emit
{
    static readonly Regex RxExternal = new(@"^\s*(float[234]?|bool)\s+external_(\w+)(\[\d+\])?\s*:\s*packoffset", RegexOptions.Compiled);
    static readonly Regex RxTexture = new(@"^\s*(Texture2D|Texture2DArray|Texture3D)<[^>]+>\s+texture_(\w+)\s*:\s*register\(t(\d+)\)", RegexOptions.Compiled);

    public const string AssetsRoot = @"C:\Users\Paddy\OneDrive\Documents\s&box projects\me_glass\Assets";

    // ---- the frame change ---------------------------------------------------------------------

    /// <summary>
    /// The block every shader opens with. FrostEdLib.ToSourcePosition maps Frostbite (x,y,z) to
    /// Source (z,x,y) * 37.5, a pure rotation, so the inverse is (y,z,x) / 37.5.
    /// </summary>
    public static void Frame(StringBuilder sb, bool position, bool camera, bool tangent)
    {
        sb.AppendLine("\t\t// Frostbite frame. Everything below runs in Frostbite's axes and metres, so the body is");
        sb.AppendLine("\t\t// the original's and its constants mean what they meant there. The exporter maps");
        sb.AppendLine("\t\t// (x,y,z) -> (z,x,y) * 37.5; these are the inverse. V is negated because Source's tangent");
        sb.AppendLine("\t\t// space points the other way - TransformNormal makes the same flip.");
        if (tangent)
        {
            sb.AppendLine("\t\tfloat3 vTangentU = normalize( i.vTangentUWs );");
            sb.AppendLine("\t\tfloat3 vTangentV = -normalize( i.vTangentVWs );");
        }
        sb.AppendLine("\t\tfloat3 vGeoNormal = normalize( i.vNormalWs );");
        if (position) sb.AppendLine("\t\tfloat3 vPositionFb = ( m.WorldPosition / FB_UNITS_PER_METRE ).yzx;");
        if (camera) sb.AppendLine("\t\tfloat3 cameraPos = ( g_vCameraPositionWs.xyz / FB_UNITS_PER_METRE ).yzx;");
    }

    // ---- resources ----------------------------------------------------------------------------

    public static (List<Param>, List<Tex>, List<Samp>) Declarations(Source s, Harvest h, HashSet<string> liveText, List<string> flags)
    {
        var parms = new List<Param>();
        var texs = new List<Tex>();
        foreach (string line in s.Lines)
        {
            var m = RxExternal.Match(line);
            if (m.Success)
            {
                string n = m.Groups[2].Value;
                if (!liveText.Contains("external_" + n)) continue;
                // Frostbite's name, except where s&box's headers already own it. g_ because the
                // material tools strip that prefix, so a vmat's FogColor still finds this slot.
                string safe = char.IsDigit(n[0]) ? "_" + n : ReservedNames.Contains(n) ? "g_" + n : n;
                parms.Add(new Param { Name = safe, Key = n, Type = m.Groups[1].Value, IsBool = m.Groups[1].Value == "bool", IsArray = m.Groups[3].Success, Count = m.Groups[3].Success ? int.Parse(m.Groups[3].Value.Trim('[', ']')) : 1 });
                continue;
            }
            m = RxTexture.Match(line);
            if (m.Success)
            {
                string n = m.Groups[2].Value;
                if (!liveText.Contains("texture_" + n)) continue;
                // The engine's depth buffer, not a material input. Lifter reads s&box's instead.
                if (n == "depthBufferTexture") continue;
                texs.Add(new Tex { Name = n, Reg = int.Parse(m.Groups[3].Value), Array = m.Groups[1].Value == "Texture2DArray", Volume = m.Groups[1].Value == "Texture3D" });
            }
        }

        h.PermSig.TryGetValue(s.FrostbitePath + "|" + s.Permutation, out string sig);
        if (sig == null) flags.Add("no psSigId in the harvest for this permutation; defaults may be missing");

        if (h.Externals.TryGetValue(s.FrostbitePath, out var ext))
            foreach (var p in parms)
            {
                var row = ext.FirstOrDefault(r => r[h.eSig] == sig && r[h.eKind] == "value" && r[h.eName] == p.Key)
                       ?? ext.FirstOrDefault(r => r[h.eKind] == "value" && r[h.eName] == p.Key);
                if (row != null) p.Default = row[h.eDef];
            }

        if (h.TexConsts.TryGetValue(s.FrostbitePath, out var tc))
            foreach (var t in texs)
            {
                var row = tc.FirstOrDefault(r => r[h.tSig] == sig && r[h.tSlot] == t.Reg.ToString());
                if (row != null) t.Asset = row[h.tName];
            }

        var samps = new List<Samp>();
        var slots = new SortedSet<int>();
        foreach (string w in liveText)
        {
            var m = Regex.Match(w, @"^sampler(\d+)_s$");
            if (m.Success) slots.Add(int.Parse(m.Groups[1].Value));
        }
        foreach (int slot in slots)
        {
            var sp = new Samp { Slot = slot };
            if (h.Samplers.TryGetValue(s.FrostbitePath, out var sr))
            {
                var row = sr.FirstOrDefault(r => r[h.sSig] == sig && r[h.sSlot] == slot.ToString());
                if (row != null)
                {
                    sp.Filter = MapFilter(row[h.sFilter]);
                    sp.U = MapAddress(row[h.sU]);
                    sp.V = MapAddress(row[h.sV]);
                    if (h.sW >= 0) sp.W = MapAddress(row[h.sW]);
                }
                else flags.Add("sampler s" + slot + " has no harvested state; assumed ANISO/WRAP");
            }
            samps.Add(sp);
        }
        return (parms, texs, samps);
    }

    static string MapFilter(string f)
    {
        if (f == null) return "ANISO";
        if (f.Contains("ANISOTROPIC")) return "ANISO";
        if (f == "MIN_MAG_MIP_POINT") return "POINT";
        if (f == "MIN_MAG_MIP_LINEAR") return "TRILINEAR";
        if (f == "MIN_MAG_LINEAR_MIP_POINT") return "BILINEAR";
        return "ANISO";
    }

    static string MapAddress(string a)
    {
        if (a == null) return "WRAP";
        if (a.StartsWith("CLAMP")) return "CLAMP";
        if (a.StartsWith("MIRROR")) return "MIRROR";
        if (a.StartsWith("BORDER")) return "BORDER";
        return "WRAP";
    }

    static bool LooksColour(string name)
    {
        string n = name.ToLowerInvariant();
        return n.Contains("diffuse") || n.Contains("albedo") || n.Contains("color") || n.Contains("colour") || n.Contains("emissive");
    }

    // The material compiler reads DefaultFile into a 64-byte buffer. A longer path is cut at 63
    // characters with no error at the shader, so it only shows up when a material leaves that slot
    // unset and its compile fails on a texture name that exists nowhere. Measured on 26.11.03a:
    // seven of seven failing paths were exactly 63 long, while a vmat's own texture paths are
    // not limited.
    public const int DefaultFileMax = 63;

    // Parameter names s&box's own headers declare. FogColor is ambiguous inside Fog.hlsl and Blink
    // is a function in ToolsVis.hlsl, so a shader keeping either name does not compile.
    static readonly HashSet<string> ReservedNames = new() { "FogColor", "Blink" };
    public const string DefaultAliasFolder = "textures/fb/";

    /// <summary>Short path -> the Frostbite path it is a copy of. Written to lifted/default_aliases.txt.</summary>
    public static readonly SortedDictionary<string, string> DefaultAliases = new(StringComparer.Ordinal);

    static string FitDefault(string rel, List<string> flags)
    {
        if (rel.Length <= DefaultFileMax) return rel;
        string alias = DefaultAliasFolder + rel.Substring(rel.LastIndexOf('/') + 1);
        if (alias.Length > DefaultFileMax || (DefaultAliases.TryGetValue(alias, out var other) && other != rel))
            throw new InvalidOperationException("no short path for baked default " + rel);
        DefaultAliases[alias] = rel;
        flags.Add("baked default `" + rel + "` is past the DefaultFile limit; read through `" + alias + "`");
        return alias;
    }

    static string TexDefault(Tex t, List<string> flags)
    {
        if (t.Asset != null)
        {
            string rel = t.Asset.ToLowerInvariant() + ".png";
            if (LiftContext.Inputs.AssetExists(rel)) return FitDefault(rel, flags);
            // An array exists on disk as its slices, so a baked TA_ default resolves to slice 0.
            string slice = t.Asset.ToLowerInvariant() + "_000.png";
            if (LiftContext.Inputs.AssetExists(slice)) return FitDefault(slice, flags);
            flags.Add("baked default `" + t.Asset + "` for slot `" + t.Name + "` has no png in Assets; substituted a neutral default");
        }
        string n = t.Name.ToLowerInvariant();
        if (n.Contains("normal")) return "_corepbr/textures/t_default_n.png";
        if (n.Contains("rsm") || n.Contains("rst")) return "_corepbr/textures/t_default_rsm.png";
        if (n.Contains("emissive")) return "levels/lookdev_level/textures/black.png";
        return "_corepbr/textures/t_default_d.png";
    }

    /// <summary>Compression and channels from the slot; colour space from Frostbite's own texture data.</summary>
    static (string channel, string format, bool srgb, string why) Format(Tex t, string body, HashSet<string> point, string shaderLeaf)
    {
        var f = FormatByName(t, body, point);
        var d = TextureFormats.Decide(shaderLeaf, t);
        if (d.srgb == null) return f;
        return (f.channel, f.format, d.srgb.Value, f.why + ", " + d.why);
    }

    /// <summary>Channels come from the swizzles actually read; the format policy from the hand ports.</summary>
    static (string channel, string format, bool srgb, string why) FormatByName(Tex t, string body, HashSet<string> point)
    {
        var used = new HashSet<char>();
        foreach (Match m in Regex.Matches(body, @"\bg_t" + Regex.Escape(t.Name) + @"\.Sample\w*\([^;]*?\)\.([xyzw]+)"))
            foreach (char c in m.Groups[1].Value) used.Add(c);

        string n = t.Name.ToLowerInvariant();
        string asset = (t.Asset ?? "").ToLowerInvariant();

        if (n.Contains("normal") && !used.Contains('z'))
            return ("RG", "ATI2N", false, "normal map");
        if (n.Contains("normal"))
            return ("RGBA", "BC7", false, "normal map, stored Z read");

        // A point-filtered slot is the only real evidence of a small lookup: T_Default_Noise is 8x8
        // and block compression destroys it. Matching "noise" in a name instead forced full-size
        // dirt masks to uncompressed, and this project is VRAM-bound.
        var sampler = Regex.Match(body, @"\bg_t" + Regex.Escape(t.Name) + @"\.Sample\w*\((g_sSampler\d+)");
        if (sampler.Success && point.Contains(sampler.Groups[1].Value))
            return ("RGBA", "RGBA8888", false, "point-filtered lookup, must not be block compressed");

        // Compression only. Colour space comes from TextureFormats: 82 of 90 emissive-named textures are sRGB,
        // so this false stands only for a slot Frostbite's data says nothing about.
        if (n.Contains("emissive"))
            return ("RGBA", "BC7", false, "emissive");
        if (n.Contains("rsm") || n.Contains("rst"))
            return used.Contains('w') ? ("RGBA", "DXT5", false, "reflectance/smoothness/metallic plus alpha") : ("RGB", "DXT1", false, "reflectance/smoothness/metallic");

        // From SS_BuildingArray. The window lookup is a gradient, which block compression bands.
        if (n == "window_light_and_colour_cube")
            return ("RGBA", "RGBA8888", true, "window colour lookup, must not be block compressed");
        if (n == "_interiorroom" || n == "_blindstexture")
            return ("RGBA", "BC7", true, "colour, as SS_BuildingArray declares it");

        // MatOpt's atlased diffuse. Only this exact form: a _D suffix on an ASSET is not evidence by
        // itself, because T_Default_Noise_D carries one and that map's encoding is unresolved.
        // The exception is a whole array named as diffuse: the slot is an auto-name, so the asset is
        // all there is, and the array path decodes it as colour regardless.
        if (n == "_d" || n.EndsWith("_d") || asset.EndsWith("_d_array"))
            return used.Contains('w') ? ("RGBA", "DXT5", true, "colour, alpha read") : ("RGB", "DXT1", true, "colour");

        if (LooksColour(t.Name))
            return used.Contains('w') ? ("RGBA", "DXT5", true, "colour, alpha read") : ("RGB", "DXT1", true, "colour");
        return ("RGBA", "BC7", false, "data map");
    }

    static string Suffix(string name, HashSet<string> taken)
    {
        string n = name.ToLowerInvariant();
        string s = n.Contains("diffuse") ? "d" : n.Contains("normaldetail") ? "nd" : n.Contains("normal") ? "n"
                 : n.Contains("rsm") ? "rsm" : n.Contains("emissive") ? "e" : n.Contains("mask") ? "m"
                 : new string(name.Where(char.IsUpper).Select(char.ToLowerInvariant).ToArray());
        if (s.Length == 0) s = n.Substring(0, Math.Min(3, n.Length));
        string r = s;
        for (int i = 2; !taken.Add(r); i++) r = s + i;
        return r;
    }

    static string Declare(Param p)
    {
        var nums = Regex.Matches(p.Default ?? "", @"-?\d+(\.\d+)?([eE][-+]?\d+)?").Select(m => m.Value).ToList();
        string N(int i) => i < nums.Count ? nums[i] : "0";
        if (p.IsBool)
            return "bool   " + p.Name + " < UiGroup( \"BoolParameters,2/,0/0\" ); Default( " + (N(0) == "1" ? "1" : "0") + " ); >;";
        // Frostbite sets these globally from time of day. Here FrostbiteTimeOfDay writes them to the
        // scene's render attributes, and a material parameter would ignore that and stay at default.
        if (p.Name.StartsWith("ToD_"))
            return "float4 " + p.Name + " < Attribute( \"" + p.Name + "\" ); Default4( 1, 1, 1, 1 ); >;";

        return p.Type switch
        {
            "float2" => "float2 " + p.Name + " < UiGroup( \"VectorParameters,0/ShaderParameterType_Vec2,0/0\" ); Default2( " + N(0) + ", " + N(1) + " ); >;",
            "float3" => "float3 " + p.Name + (LooksColour(p.Name) ? " < UiType( Color ); UiGroup( \"VectorParameters,0/ShaderParameterType_Color,0/0\" );" : " < UiGroup( \"VectorParameters,0/ShaderParameterType_Vec3,0/0\" );") + " Default3( " + N(0) + ", " + N(1) + ", " + N(2) + " ); >;",
            "float4" => "float4 " + p.Name + (LooksColour(p.Name) ? " < UiType( Color ); UiGroup( \"VectorParameters,0/ShaderParameterType_Color,0/0\" );" : " < UiGroup( \"VectorParameters,0/ShaderParameterType_Vec4,0/0\" );") + " Default4( " + N(0) + ", " + N(1) + ", " + N(2) + ", " + N(3) + " ); >;",
            _ => "float  " + p.Name + " < UiGroup( \"VectorParameters,0/ShaderParameterType_Scalar,0/0\" ); Default1( " + N(0) + " ); >;",
        };
    }

    // ---- statements ---------------------------------------------------------------------------

    public static string Rewrite(string t)
    {
        // Frostbite parameter names can open with a digit (2UVTiling); an HLSL identifier cannot.
        t = Regex.Replace(t, @"\bexternal_(\d\w*)", "_$1");
        t = Regex.Replace(t, @"\bexternal_(\w+)", "$1");
        t = Regex.Replace(t, @"\btexture_(\w+)", "g_t$1");
        t = Regex.Replace(t, @"\bsampler(\d+)_s\b", "g_sSampler$1");
        t = Regex.Replace(t, @"\bcmp\(", "-(");
        return t;
    }

    public static void Body(StringBuilder sb, List<Stmt> list, string indent, Func<string, string> extra)
    {
        foreach (var s in list)
        {
            if (!s.Keep) continue;
            switch (s.Kind)
            {
                case Kind.Assign:
                {
                    string dest = s.Reg + "." + s.Mask;
                    if (s.Zeroed) { sb.AppendLine(indent + dest + " = 0;"); break; }
                    sb.AppendLine(indent + dest + " = " + extra(Rewrite(s.Rhs)) + ";");
                    break;
                }
                case Kind.If:
                    sb.AppendLine(indent + "if (" + extra(Rewrite(s.Rhs)) + ") {");
                    Body(sb, s.Then, indent + "  ", extra);
                    if (s.Else.Any(x => x.Keep))
                    {
                        sb.AppendLine(indent + "} else {");
                        Body(sb, s.Else, indent + "  ", extra);
                    }
                    sb.AppendLine(indent + "}");
                    break;
                case Kind.IfDiscard:
                    sb.AppendLine(indent + "if (" + extra(Rewrite(s.Rhs)) + ") discard;");
                    break;
                case Kind.Discard:
                    sb.AppendLine(indent + "discard;");
                    break;
            }
        }
    }

    // ---- the file around the body ---------------------------------------------------------------

    public static void OriginalInterface(StringBuilder sb, string leaf)
    {
        sb.AppendLine("\t//-----------------------------------------------------------------------------------------");
        sb.AppendLine("\t// ORIGINAL INTERFACE - verbatim from the Frostbite shader dump.");
        sb.AppendLine("\t//");
        sb.AppendLine("\t// Recorded in full so this file works as a Catalyst modding reference: everything the graph");
        sb.AppendLine("\t// declared is listed, including anything this port hardcodes or leaves out.");
        sb.AppendLine("\t//");
        var dump = LiftContext.Inputs.Lines("dump", leaf);
        if (dump != null)
        {
            bool on = false, inValues = false;
            foreach (string line in dump)
            {
                if (line.Contains("permutation pair(s)")) on = true;
                if (!on) continue;
                if (line.StartsWith("Value parameters")) inValues = true;
                else if (inValues && line.Trim().Length == 0) break;
                sb.AppendLine(("\t//   " + line.TrimEnd()).TrimEnd());
            }
        }
        else sb.AppendLine("\t//   (shaderdump not found)");
        sb.AppendLine("\t//-----------------------------------------------------------------------------------------");
        sb.AppendLine();
    }

    /// <summary>The engine feature this shader blends or cuts out under (LiftContext.EngineFeatures), or null: F_ and S_ + this.</summary>
    public static string EngineFeature(bool blended, bool alphaTest) =>
        !LiftContext.EngineFeatures ? null : alphaTest ? "ALPHA_TEST" : blended ? "TRANSLUCENT" : null;

    public static void Preamble(StringBuilder sb, string leaf, string translucent, bool secondUv, string extraCommon, bool alphaTest = false)
    {
        // Borealis standalone module (engine 26.12+): no HEADER/FEATURES/MODES/COMMON/VS/PS blocks.
        // The old common/*.hlsl library is gone; sbox/*.slangh replaces it under the same API names.
        // Layout follows the engine's own translation of Source 1's VertexLitGeneric.
        sb.AppendLine("// HEADER: Description = \"Mirror's Edge Catalyst " + leaf + "\";");
        sb.AppendLine();
        sb.AppendLine("#include \"sbox/pass.slangh\"");
        sb.AppendLine();
        sb.AppendLine("Mode( Forward );");
        // Bare Depth never runs this shader's pixel code, so a discard cannot cut holes in the
        // depth pass and shadows fall as if the surface were solid. Engine foliage does this.
        sb.AppendLine(alphaTest ? "Mode( Depth, S_MODE_DEPTH );" : "Mode( Depth );");
        sb.AppendLine("Mode( ToolsShadingComplexity, \"tools_shading_complexity.shader\" );");
        sb.AppendLine();
        // What common/features.hlsl declared: rendering, texture filtering and additive blend.
        sb.AppendLine("#include \"sbox/common_features.slangh\"");
        string feature = EngineFeature(translucent == "1", alphaTest);   // its combo is declared in the pixel stage
        if (feature != null) sb.AppendLine("Feature( F_" + feature + ", 0..1, \"Translucent\" );");
        sb.AppendLine();
        foreach (var (combo, value) in new[] { ("ALPHA_TEST", alphaTest ? "1" : "0"), ("TRANSLUCENT", translucent) })
        {
            if (combo == feature) continue;
            sb.AppendLine("#ifndef S_" + combo);
            sb.AppendLine("#define S_" + combo + " " + value);
            sb.AppendLine("#endif");
        }
        sb.AppendLine();
        // Opts into the restored area-light path (me_glass Tools/EnginePatches). Must precede
        // sbox/pixel.slangh; inert without the engine patch.
        sb.AppendLine("// Area lights: Tools/EnginePatches hooks the engine lighting into AreaLights/AreaLighting.hlsl when this is");
        sb.AppendLine("// defined. Must come before sbox/pixel.slangh is included.");
        sb.AppendLine("#define ME_AREA_LIGHTS 1");
        sb.AppendLine();
        sb.AppendLine("#include \"sbox/shared.slangh\"");
        sb.AppendLine("#include \"sbox/procedural.slangh\"");
        sb.AppendLine();
        sb.AppendLine("#define S_UV2 1");
        if (extraCommon != null) sb.Append(Unindent(extraCommon));
        sb.AppendLine();
        sb.AppendLine("struct VertexInput");
        sb.AppendLine("{");
        sb.AppendLine("\t#include \"sbox/common_vertex_input.slangh\"");
        sb.AppendLine("\tfloat4 vColor : COLOR0 < Semantic( Color ); >;");
        sb.AppendLine("};");
        sb.AppendLine();
        sb.AppendLine("struct PixelInput");
        sb.AppendLine("{");
        sb.AppendLine("\t#include \"sbox/common_pixel_input.slangh\"");
        sb.AppendLine("\tfloat3 vPositionOs : TEXCOORD14;");
        sb.AppendLine("\tfloat3 vNormalOs : TEXCOORD15;");
        sb.AppendLine("\tfloat4 vTangentUOs_flTangentVSign : TANGENT\t< Semantic( TangentU_SignV ); >;");
        sb.AppendLine("\tfloat4 vColor : COLOR0;");
        sb.AppendLine("\tfloat4 vTintColor : COLOR1;");
        sb.AppendLine("\t#if ( PROGRAM == VFX_PROGRAM_PS )");
        sb.AppendLine("\t\tbool vFrontFacing : SV_IsFrontFace;");
        sb.AppendLine("\t#endif");
        sb.AppendLine("};");
        sb.AppendLine();
        sb.AppendLine("#if ( PROGRAM == VFX_PROGRAM_VS )");
        sb.AppendLine("\t#include \"sbox/vertex.slangh\"");
        if (LiftContext.Lightmap) sb.AppendLine("\t#include \"shaders/mec/lightmap.slangh\"");
        sb.AppendLine();
        sb.AppendLine("\t[shader( \"vertex\" )] PixelInput MainVs( VertexInput v )");
        sb.AppendLine("\t{");
        sb.AppendLine("\t\tPixelInput i = ProcessVertex( v );");
        sb.AppendLine("\t\ti.vPositionOs = v.vPositionOs.xyz;");
        sb.AppendLine("\t\ti.vColor = v.vColor;");
        if (secondUv) sb.AppendLine("\t\ti.vTextureCoords.zw = v.vTexCoord2.xy;");
        sb.AppendLine();
        sb.AppendLine("\t\tExtraShaderData_t extraShaderData = GetExtraPerInstanceShaderData( v.nInstanceTransformID );");
        sb.AppendLine("\t\ti.vTintColor = extraShaderData.vTint;");
        if (LiftContext.Lightmap)
        {
            sb.AppendLine("\t\tCatalystLightmap_Vertex( v.vColor, i.vTintColor, i.vVertexColor, i.vLightmapUV );");
            sb.AppendLine("\t\ti.vColor = float4( v.vColor.r, 0, 0, 1 );   // green, blue and alpha carried the light map position");
        }
        sb.AppendLine();
        sb.AppendLine("\t\tVS_DecodeObjectSpaceNormalAndTangent( v, i.vNormalOs, i.vTangentUOs_flTangentVSign );");
        sb.AppendLine("\t\treturn FinalizeVertex( i );");
        sb.AppendLine("\t}");
        sb.AppendLine("#endif");
        sb.AppendLine();
    }

    /// <summary>
    /// Where the pixel shader finds the mesh's own vertex colour. In the mount COLOR0 is taken, by the sub-material index and the
    /// light map position, so there the colour comes in the stream s&box has for vertex paint (see WithVertexColour).
    /// </summary>
    public static string VertexColour => LiftContext.Lightmap ? "i.vPaint" : "i.vColor";

    /// <summary>Add that stream to a finished shader that reads it, and leave every other shader's text alone.</summary>
    public static string WithVertexColour(string text)
    {
        if (!LiftContext.Lightmap || !text.Contains("i.vPaint")) return text;
        static string After(string t, string line, string more)
        {
            int at = t.IndexOf(line, StringComparison.Ordinal);
            if (at < 0) throw new InvalidOperationException("no place for the vertex colour after: " + line.Trim());
            int end = t.IndexOf('\n', at) + 1;
            return t.Insert(end, more);
        }
        text = After(text, "\tfloat4 vColor : COLOR0 < Semantic( Color ); >;", "\tfloat4 vPaint : TEXCOORD4 < Semantic( VertexPaintBlendParams ); >;   // the mesh's own vertex colour\n");
        text = After(text, "\tfloat4 vColor : COLOR0;", "\tfloat4 vPaint : COLOR2;\n");
        return After(text, "\t\ti.vColor = v.vColor;", "\t\ti.vPaint = v.vPaint;\n");
    }

    /// <summary>extraCommon was written for inside a COMMON block, one tab deep; modules are top level.</summary>
    static string Unindent(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"(?m)^\t", "");

    /// <summary>The runtime-filled live screen slot of the LMS shaders.</summary>
    public const string LmsTexture = "g_lmsAlbedoTexture";

    public static void Resources(StringBuilder sb, List<Tex> texs, List<Samp> samps, List<Param> parms, string bodyText, List<string> flags, string representative, string shaderLeaf)
    {
        // the third axis too where a volume is sampled (the game's AddressW: a noise volume scrolled by time, as SS_UX_GridLeak's, went past 1
        // after ~200 s and stopped moving without it - user 2026-12-22, "gridleaks flash in and out after a while"); 2D-only shaders keep
        // their text (and their compiled cache)
        bool volume = texs.Any(t => t.Volume);
        foreach (var s in samps)
            sb.AppendLine("\tSamplerState g_sSampler" + s.Slot + " < Filter( " + s.Filter + " ); AddressU( " + s.U + " ); AddressV( " + s.V + " );" + (volume ? " AddressW( " + s.W + " );" : "") + " >;");
        if (samps.Count > 0) sb.AppendLine();

        var point = samps.Where(x => x.Filter == "POINT").Select(x => "g_sSampler" + x.Slot).ToHashSet();

        // The live screen. Frostbite fills it at runtime from a LinearMediaBillboardFeed - the video
        // ads and broadcasts - through a slot every feed names by the same code, so it is no
        // material's to set. The loader sets it per object instead; unset it reads as empty, which
        // is the T_Black fallback the screens carry. See FrostbiteLinearMedia.
        if (texs.RemoveAll(t => t.Name == LmsTexture) > 0)
        {
            sb.AppendLine("\t// Live screen (LMS): set per object by FrostbiteLinearMedia from the video its channel plays.");
            sb.AppendLine("\tTexture2D g_t" + LmsTexture + " < Attribute( \"FbLmsAlbedo\" ); SrgbRead( False ); >;");
            sb.AppendLine("\tfloat g_flFbLmsBound < Attribute( \"FbLmsBound\" ); Default( 0 ); >;");
            sb.AppendLine();
        }

        // Volume textures: engine data, not material inputs - the destruction volume's distance field, noise volumes.
        // Named after Frostbite's slot so a loader can bind one; unbound it reads as zero.
        var volumes = texs.Where(t => t.Volume).ToList();
        if (texs.RemoveAll(t => t.Volume) > 0)
        {
            foreach (var t in volumes) sb.AppendLine("\tTexture3D g_t" + t.Name + " < Attribute( \"Fb" + t.Name + "\" ); SrgbRead( False ); >;");
            sb.AppendLine();
        }

        foreach (var t in texs) { var c = TextureFormats.Decide(shaderLeaf, t).conflict; if (c != null) flags.Add("colour space " + c); }
        var taken = new HashSet<string>();
        foreach (var t in texs)
        {
            var f = Format(t, bodyText, point, shaderLeaf);
            string file = TexDefault(t, flags);
            string origin = DefaultAliases.TryGetValue(file, out var real) ? " // Frostbite default: " + real : "";

            // Frostbite marks sRGB per texture, so its grey stays 0.5 in any slot. s&box marks it per
            // slot, and these detail layers double their input, so 128 through an sRGB slot comes out
            // at 0.43 instead of 1.0 and everything under it goes dark. 188 is the same 0.5 in sRGB.
            if (f.srgb && file.EndsWith("t_default_gray128linear.png"))
            {
                origin = " // Frostbite default: " + file + ", 0.5 re-encoded for this sRGB slot";
                file = "textures/fb/t_default_gray128srgb.png";
            }
            sb.AppendLine("\tCreateInputTexture2D( " + t.Name + ", " + (f.srgb ? "Srgb" : "Linear") + ", 8, \"None\", \"_" + Suffix(t.Name, taken)
                + "\", \"TextureParameters,1/,0/0\", DefaultFile( \"" + file + "\" ) );" + origin);
        }
        if (texs.Count > 0) sb.AppendLine();
        foreach (var t in texs)
        {
            var f = Format(t, bodyText, point, shaderLeaf);
            sb.AppendLine("\tTexture2D g_t" + t.Name + " < Channel( " + f.channel + ", Box( " + t.Name + " ), " + (f.srgb ? "Srgb" : "Linear") + " ); OutputFormat( " + f.format
                + " ); SrgbRead( " + (f.srgb ? "True" : "False") + " ); >;  // " + f.why);
        }
        if (texs.Count > 0) sb.AppendLine();

        var rep = texs.FirstOrDefault(t => t.Name == "Diffuse") ?? texs.FirstOrDefault(t => LooksColour(t.Name)) ?? texs.FirstOrDefault();
        if (rep != null)
        {
            sb.AppendLine("\tTextureAttribute( LightSim_DiffuseAlbedoTexture, g_t" + rep.Name + " )");
            sb.AppendLine("\tTextureAttribute( RepresentativeTexture, g_t" + rep.Name + " )");
            sb.AppendLine();
        }

        foreach (var p in parms.Where(p => !p.IsArray))
            sb.AppendLine("\t" + Declare(p));
        // A Frostbite array parameter (float4 X[8]) other than a slice table: a material parameter holds one value, so one
        // per element, X_0 .. X_7, gathered back into X[] at the top of the pixel shader (Emit.ArrayLocals).
        foreach (var p in parms.Where(p => p.IsArray && !p.Name.EndsWith("Slice")))
            for (int i = 0; i < p.Count; i++)
                sb.AppendLine("\t" + Declare(new Param { Name = p.Name + "_" + i, Key = p.Key + "_" + i, Type = p.Type, IsBool = p.IsBool }));
        if (parms.Count > 0) sb.AppendLine();
    }
}
