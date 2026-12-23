// The decompiled body as structured statements, plus a small expression parser.
//
// 3Dmigoto's output is regular enough that a line parser suffices: one assignment per line, with
// structured if/else/while. Everything downstream works per COMPONENT, because a register is
// routinely shared - r0.x can hold smoothness while r0.yz holds a UV - and treating a register as
// one value would drag the lighting back in through its neighbours.
using System.Globalization;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System;
using System.Text.RegularExpressions;

namespace Frostbite3.ShaderLift;

public enum Kind { Assign, If, While, Break, Continue, Discard, IfDiscard, IfBreak, IfContinue, Return, Raw }

/// <summary>
/// What counts as a register. 3Dmigoto's output has r#/o# only; the Catalyst mount's DXBC writer (decompiled_mount,
/// 2026-12-14) adds integer siblings r#i (uint4: components holding integer bits, kept out of float variables so the
/// compiler can't flush them as denormals) and a few helpers declared at the top of main: vf/vi/vu (a value split
/// across float and integer registers), sinv/cosv (sincos), ua/ub (udiv), idxN_c (a matrix-array index copied before
/// it was overwritten). They are registers for slicing: values flow through them.
/// </summary>
public static class Regs
{
    public const string Names = @"r\d+i?|o\d+|vf|vi|vu|sinv|cosv|ua|ub|idx\d+_[xyzw]";
}

public class Stmt
{
    public Kind Kind;
    public string Reg;              // r0 / o1 / a role register
    public string Mask = "";        // xyz
    public string Rhs;              // assignment right-hand side, or the condition
    public string Text;             // the original line, trimmed
    public int Line;
    public List<Stmt> Then = new();
    public List<Stmt> Else = new();
    public bool Keep;
    public bool Zeroed;             // lighting-only value: emitted as a literal 0 if still read
    public bool InLoop;
    public Expr Ast;
    public bool Synthetic;          // inserted by the role resolver, not part of the original
}

public static class Parser
{
    static readonly Regex RxAssign = new(@"^(" + Regs.Names + @")(?:\.([xyzw]+))?\s*=\s*(.+);$", RegexOptions.Compiled);
    static readonly Regex RxIfBlock = new(@"^if \((.*)\) \{$", RegexOptions.Compiled);
    static readonly Regex RxIfOne = new(@"^if \((.*)\) (discard|break|continue);$", RegexOptions.Compiled);
    static readonly Regex RxSinCos = new(@"^sincos\(([^,]+), ([^,]+), ([^,]+)\);$", RegexOptions.Compiled);

    /// <summary>Whether two register operands share a component.</summary>
    static bool Overlaps(string a, string b)
    {
        var x = a.Split('.');
        var y = b.Split('.');
        return x[0] == y[0] && (x.Length < 2 || y.Length < 2 || x[1].Intersect(y[1]).Any());
    }

    public static List<Stmt> Parse(IList<string> lines)
    {
        int i = 0;
        return ParseBlock(Unrolled(lines), ref i, false);
    }

    static readonly Regex RxCount = new(@"^r\d+i?\.[xyzw] = \(asint\(r\d+i?\.[xyzw]\) >= (\d+)\) \? 0xffffffff : 0u;$", RegexOptions.Compiled);

    /// <summary>
    /// Loops are lights or shadow cascades to the slicer, and cut. Seven shaders have one of their own: octaves of the game's noise
    /// volume, two or three of them, always as many. Those are written out, so that they are ordinary statements.
    /// </summary>
    static IList<string> Unrolled(IList<string> lines)
    {
        if (!lines.Any(l => l.Contains("perlinNoiseVolume"))) return lines;
        var all = new List<string>();
        for (int i = 0; i < lines.Count; i++)
        {
            int end = i, depth = 0;
            if (lines[i].Trim() == "while (true) {")
            {
                do { string t = lines[end].Trim(); if (t.EndsWith("{")) depth++; if (t.StartsWith("}")) depth--; end++; } while (depth > 0 && end < lines.Count);
                var body = lines.Skip(i + 1).Take(end - i - 2).ToList();
                if (body.Count > 3 && body.Any(l => l.Contains("perlinNoiseVolume")) && RxCount.Match(body[0].Trim()) is { Success: true } m && body[1].Trim().EndsWith("break;") && !body.Skip(2).Any(l => l.Contains("{") || l.Contains("break;")) && int.Parse(m.Groups[1].Value) is <= 8 and var times)
                {
                    for (int n = 0; n < times; n++) all.AddRange(body.Skip(2));
                    i = end - 1; continue;
                }
            }
            all.Add(lines[i]);
        }
        return all;
    }

    static List<Stmt> ParseBlock(IList<string> lines, ref int i, bool inLoop)
    {
        var list = new List<Stmt>();
        while (i < lines.Count)
        {
            string t = lines[i].Trim();
            int ln = i;
            if (t.Length == 0) { i++; continue; }
            if (t == "}" || t == "} else {") return list;

            Match m;
            if (t == "while (true) {")
            {
                i++;
                var s = new Stmt { Kind = Kind.While, Line = ln, Text = t, InLoop = true };
                s.Then = ParseBlock(lines, ref i, true);
                i++; // closing brace
                list.Add(s);
                continue;
            }
            if ((m = RxIfBlock.Match(t)).Success)
            {
                i++;
                var s = new Stmt { Kind = Kind.If, Rhs = m.Groups[1].Value, Line = ln, Text = t, InLoop = inLoop };
                s.Then = ParseBlock(lines, ref i, inLoop);
                if (i < lines.Count && lines[i].Trim() == "} else {")
                {
                    i++;
                    s.Else = ParseBlock(lines, ref i, inLoop);
                }
                i++; // closing brace
                list.Add(s);
                continue;
            }
            if ((m = RxIfOne.Match(t)).Success)
            {
                string w = m.Groups[2].Value;
                list.Add(new Stmt
                {
                    Kind = w == "discard" ? Kind.IfDiscard : w == "break" ? Kind.IfBreak : Kind.IfContinue,
                    Rhs = m.Groups[1].Value, Line = ln, Text = t, InLoop = inLoop
                });
                i++;
                continue;
            }
            if (t == "discard;") { list.Add(new Stmt { Kind = Kind.Discard, Line = ln, Text = t, InLoop = inLoop }); i++; continue; }
            if (t == "break;") { list.Add(new Stmt { Kind = Kind.Break, Line = ln, Text = t, InLoop = inLoop }); i++; continue; }
            if (t == "continue;") { list.Add(new Stmt { Kind = Kind.Continue, Line = ln, Text = t, InLoop = inLoop }); i++; continue; }
            if (t == "return;") { list.Add(new Stmt { Kind = Kind.Return, Line = ln, Text = t, InLoop = inLoop }); i++; continue; }
            if ((m = RxSinCos.Match(t)).Success)
            {
                // The one statement in the corpus with no '=', so every rotating UV in the 24
                // shaders that use it lost its rotation and read its cosine as zero. Split into
                // two assignments. The input is often also an output - sincos(r0.x, r0.x, r1.x) -
                // so whichever output overwrites it has to go second.
                string input = m.Groups[1].Value, sine = m.Groups[2].Value, cosine = m.Groups[3].Value;
                var first = (name: "cos", dest: cosine);
                var second = (name: "sin", dest: sine);
                if (Overlaps(cosine, input)) (first, second) = (second, first);
                if (Overlaps(first.dest, input))
                    throw new InvalidOperationException("sincos overwrites its input with both outputs: " + t);
                foreach (var (name, dest) in new[] { first, second })
                {
                    var a = RxAssign.Match(dest + " = " + name + "(" + input + ");");
                    var s = new Stmt
                    {
                        Kind = Kind.Assign, Reg = a.Groups[1].Value,
                        Mask = a.Groups[2].Success ? a.Groups[2].Value : "xyzw",
                        Rhs = a.Groups[3].Value, Line = ln, Text = a.Value, InLoop = inLoop
                    };
                    s.Ast = new ExprParser(s.Rhs).Parse();
                    list.Add(s);
                }
                i++;
                continue;
            }
            if ((m = RxAssign.Match(t)).Success)
            {
                var s = new Stmt
                {
                    Kind = Kind.Assign, Reg = m.Groups[1].Value,
                    Mask = m.Groups[2].Success ? m.Groups[2].Value : "xyzw",
                    Rhs = m.Groups[3].Value, Line = ln, Text = t, InLoop = inLoop
                };
                try { s.Ast = new ExprParser(s.Rhs).Parse(); } catch { s.Ast = null; }
                list.Add(s);
                i++;
                continue;
            }
            list.Add(new Stmt { Kind = Kind.Raw, Line = ln, Text = t, InLoop = inLoop });
            i++;
        }
        return list;
    }
}

public static class Reads
{
    static readonly Regex RxOperand = new(@"(?<![\w.])(" + Regs.Names + @"|v\d+)(?:\.([xyzw]+))?(?![\w(])", RegexOptions.Compiled);
    static readonly HashSet<string> Horizontal = new() { "dot", "length", "distance", "normalize", "cross", "reflect", "refract" };

    /// <summary>Every register component this right-hand side needs for destination index k.</summary>
    public static IEnumerable<string> Of(string rhs, int k, int destLen)
    {
        // Mark which character positions sit inside something that reads all components: a
        // horizontal function, or the argument list / index of a resource access.
        var flat = new bool[rhs.Length];
        var stack = new Stack<bool>();
        bool inHorizontal = false;
        for (int p = 0; p < rhs.Length; p++)
        {
            char c = rhs[p];
            if (c == '(' || c == '[')
            {
                stack.Push(inHorizontal);
                string fn = WordBefore(rhs, p);
                if (c == '[' || Horizontal.Contains(fn) || fn.StartsWith("Sample") || fn == "Load")
                    inHorizontal = true;
            }
            else if (c == ')' || c == ']')
            {
                inHorizontal = stack.Count > 0 && stack.Pop();
            }
            flat[p] = inHorizontal;
        }

        foreach (Match m in RxOperand.Matches(rhs))
        {
            string reg = m.Groups[1].Value;
            string swz = m.Groups[2].Success ? m.Groups[2].Value : "xyzw";
            if (flat[m.Index] || (swz.Length != destLen && swz.Length != 1))
            {
                foreach (char c in swz) yield return reg + "." + c;
            }
            else if (swz.Length == 1) yield return reg + "." + swz[0];
            else yield return reg + "." + swz[k];
        }
    }

    public static IEnumerable<string> AllOf(string rhs)
    {
        foreach (Match m in RxOperand.Matches(rhs))
        {
            string reg = m.Groups[1].Value;
            string swz = m.Groups[2].Success ? m.Groups[2].Value : "xyzw";
            foreach (char c in swz) yield return reg + "." + c;
        }
    }

    static string WordBefore(string s, int p)
    {
        int b = p;
        while (b > 0 && (char.IsLetterOrDigit(s[b - 1]) || s[b - 1] == '_')) b--;
        return s.Substring(b, p - b);
    }
}

// ---- expression tree, used only to decide whether a value folds to zero ---------------------------

public abstract class Expr { }
public class Num : Expr { public double V; }
public class Reg : Expr { public string Name; public string Swz; }       // r0.xy, v2.w
public class Sym : Expr { public string Text; }                          // external_X.xyz, cameraPos
public class Call : Expr { public string Name; public List<Expr> Args = new(); }
public class Bin : Expr { public string Op; public Expr A, B; }
public class Un : Expr { public string Op; public Expr A; }
public class Tern : Expr { public Expr C, A, B; }
public class Opaque : Expr { public List<Expr> Parts = new(); public string Source; public string Swz; } // resource access

public class ExprParser
{
    readonly List<string> toks = new();
    int p;

    public ExprParser(string s)
    {
        foreach (Match m in Regex.Matches(s, @"0x[0-9a-fA-F]+u?|\d+\.\d*(?:e[-+]?\d+)?|\d+(?:e[-+]?\d+)?u?|\.\d+|[A-Za-z_]\w*|<<|>>|<=|>=|==|!=|&&|\|\||[-+*/%?:(),.\[\]<>!~&|^]"))
            toks.Add(m.Value);
    }

    string Peek => p < toks.Count ? toks[p] : null;
    string Next() => toks[p++];
    void Expect(string t) { if (Next() != t) throw new Exception("expected " + t); }

    public Expr Parse()
    {
        var e = Ternary();
        if (p != toks.Count) throw new Exception("trailing tokens");
        return e;
    }

    Expr Ternary()
    {
        var c = Level(0);
        if (Peek == "?")
        {
            Next();
            var a = Ternary();
            Expect(":");
            var b = Ternary();
            return new Tern { C = c, A = a, B = b };
        }
        return c;
    }

    static readonly string[][] Levels =
    {
        new[]{"||"}, new[]{"&&"}, new[]{"|"}, new[]{"^"}, new[]{"&"}, new[]{"==","!="},
        new[]{"<",">","<=",">="}, new[]{"<<",">>"}, new[]{"+","-"}, new[]{"*","/","%"}
    };

    Expr Level(int l)
    {
        if (l == Levels.Length) return Unary();
        var a = Level(l + 1);
        while (Peek != null && Levels[l].Contains(Peek))
        {
            string op = Next();
            var b = Level(l + 1);
            a = new Bin { Op = op, A = a, B = b };
        }
        return a;
    }

    Expr Unary()
    {
        if (Peek == "-" || Peek == "!" || Peek == "~" || Peek == "+")
        {
            string op = Next();
            return new Un { Op = op, A = Unary() };
        }
        // cast: (uint)x  (int2)x
        if (Peek == "(" && p + 2 < toks.Count && Regex.IsMatch(toks[p + 1], @"^(u?int[234]?|float[234]?|bool)$") && toks[p + 2] == ")")
        {
            p += 3;
            return new Un { Op = "cast", A = Unary() };
        }
        return Postfix();
    }

    Expr Postfix()
    {
        Expr e = Primary();
        while (true)
        {
            if (Peek == ".")
            {
                Next();
                string name = Next();
                if (Peek == "(")
                {
                    // method: tex.Sample(s, uv).xyz - a resource read
                    var o = new Opaque { Source = Describe(e) + "." + name };
                    Next();
                    while (Peek != ")") { o.Parts.Add(Ternary()); if (Peek == ",") Next(); }
                    Next();
                    e = o;
                }
                else if (e is Reg r) { r.Swz = name; }
                else if (e is Sym s) { s.Text += "." + name; }
                else if (e is Opaque q) { q.Swz = name; }
                else e = new Un { Op = "swz", A = e };
            }
            else if (Peek == "[")
            {
                Next();
                var idx = Ternary();
                Expect("]");
                e = new Opaque { Source = Describe(e) + "[]", Parts = { idx } };
            }
            else break;
        }
        return e;
    }

    static string Describe(Expr e) => e is Sym s ? s.Text : e is Opaque o ? o.Source : e is Reg r ? r.Name : "?";

    Expr Primary()
    {
        string t = Next();
        if (t == "(")
        {
            var e = Ternary();
            Expect(")");
            return e;
        }
        if (t.StartsWith("0x")) return new Num { V = Convert.ToUInt32(t.TrimEnd('u').Substring(2), 16) };   // the mount writer's masks: 0xffffffff
        if (char.IsDigit(t[0]) || t[0] == '.') return new Num { V = double.Parse(t.TrimEnd('u'), System.Globalization.CultureInfo.InvariantCulture) };
        if (Regex.IsMatch(t, @"^(" + Regs.Names + @"|v\d+)$")) return new Reg { Name = t, Swz = "xyzw" };
        if (Peek == "(")
        {
            Next();
            var c = new Call { Name = t };
            while (Peek != ")") { c.Args.Add(Ternary()); if (Peek == ",") Next(); }
            Next();
            return c;
        }
        return new Sym { Text = t };
    }
}
