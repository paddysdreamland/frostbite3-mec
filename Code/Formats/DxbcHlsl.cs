using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Frostbite3.Formats;

/// <summary>
/// Decoded DXBC (vertex and pixel shaders) as HLSL, one statement per instruction, in the spirit of 3DMigoto's
/// decompiler: registers stay registers (r#, v#, o#), constant buffer reads take the RDEF variable names, textures and
/// samplers keep theirs. Unlike 3DMigoto, values keep their exact bits: integer and bitwise instructions read and
/// write through asint/asuint/asfloat, comparisons produce the 0xFFFFFFFF masks the hardware does, so the HLSL can be
/// recompiled to the same instructions (that is how the probe checks it).
/// Our own code, from the public token format; no game code.
/// </summary>
public sealed class DxbcHlsl
{
	readonly Dxbc d;
	readonly StringBuilder sb = new();
	int indent = 1;
	const string C = "xyzw";
	static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

	// names
	readonly Dictionary<int, string> cbNames = new(), textures = new(), samplers = new();
	readonly Dictionary<int, Dxbc.Rdef.ConstantBuffer> cbuffers = new();
	readonly Dictionary<int, int> textureDims = new();
	readonly HashSet<int> integerTextures = new();   // uint/sint resources: results keep their bits
	// signature element per (register, component): name and component within it
	readonly Dictionary<(int Reg, int Comp), (string Name, int Comp)> inputs = new(), outputs = new();
	readonly HashSet<int> dynamicCb = new();
	public readonly List<string> Warnings = new();
	readonly HashSet<int> rawCb = new(), rawCbNeeded = new();
	bool needsBfe;
	bool usesSinCos, usesUdiv, usesSplit;
	const string HelperMarker = "//@helpers";
	const string BfeHelpers =
		"uint bfe_u( uint w, uint o, uint s ) { w &= 31; o &= 31; if ( w == 0 ) return 0; if ( w + o < 32 ) return ( s << ( 32 - ( w + o ) ) ) >> ( 32 - w ); return s >> o; }\n" +
		"int bfe_i( uint w, uint o, int s ) { w &= 31; o &= 31; if ( w == 0 ) return 0; if ( w + o < 32 ) return ( s << ( 32 - ( w + o ) ) ) >> ( 32 - w ); return s >> o; }\n\n";

	DxbcHlsl( Dxbc d ) { this.d = d; }

	public static string Write( Dxbc d, out List<string> warnings )
	{
		var w = new DxbcHlsl( d );
		var text = w.Emit();
		// a dynamic read the variable names can't express: declare those cbuffers as raw float4 arrays and write again
		if ( w.rawCbNeeded.Count > 0 )
		{
			var raw = new HashSet<int>( w.rawCbNeeded );
			w = new DxbcHlsl( d );
			w.rawCb.UnionWith( raw );
			text = w.Emit();
		}
		warnings = w.Warnings;
		return text;
	}

	string Emit()
	{
		if ( d.Program is not (Dxbc.ProgramType.Pixel or Dxbc.ProgramType.Vertex) ) throw new NotSupportedException( $"{d.Program} shaders are not handled yet" );
		foreach ( var ins in d.Instructions )
		{
			if ( ins.Opcode == 89 && ((ins.Token >> 11) & 1) != 0 ) dynamicCb.Add( (int)ins.Operands[0].Indices[0].Immediate );
			if ( ins.Opcode == 88 ) textureDims[(int)ins.Operands[0].Indices[0].Immediate] = (int)((ins.Token >> 11) & 0x1F);
		}
		var head = new StringBuilder();
		Declarations( head );
		var main = new StringBuilder();
		Signature( main );
		sb.Clear();
		Body();
		return (needsBfe ? BfeHelpers : "") + head.ToString() + main + sb + "}\n";
	}

	// ------------------------------------------------------------------ declarations

	void Declarations( StringBuilder h )
	{
		var r = d.Resources;
		if ( r is null ) return;
		var structs = new StringBuilder();
		foreach ( var b in r.Bindings.Where( b => b.Type == 0 ) )
		{
			var cb = r.ConstantBuffers.FirstOrDefault( c => c.Name == b.Name );
			if ( cb is null ) continue;
			cbNames[(int)b.BindPoint] = Ident( cb.Name );
			cbuffers[(int)b.BindPoint] = cb;
			h.Append( $"cbuffer {Ident( cb.Name )} : register(b{b.BindPoint})\n{{\n" );
			if ( rawCb.Contains( (int)b.BindPoint ) ) { h.Append( $"  float4 cb{b.BindPoint}[{Math.Max( 1, (cb.Size + 15) / 16 )}];   // read with dynamic indices that the variables can't express\n}}\n\n" ); continue; }
			foreach ( var v in cb.Variables )
			{
				string comp = v.Offset % 16 == 0 ? "" : "." + C[(int)(v.Offset % 16) / 4];
				h.Append( $"  {TypeName( v.Type, v.Name, structs )} : packoffset(c{v.Offset / 16}{comp});\n" );
			}
			h.Append( "}\n\n" );
		}
		foreach ( var b in r.Bindings )
		{
			string name = Ident( b.Name );
			switch ( b.Type )
			{
				case 3:
					samplers[(int)b.BindPoint] = name + "_s";
					h.Append( $"{((b.Flags & 2) != 0 ? "SamplerComparisonState" : "SamplerState")} {name}_s : register(s{b.BindPoint});\n" );
					break;
				case 2:
				{
					textures[(int)b.BindPoint] = name;
					if ( b.ReturnType is 3 or 4 ) integerTextures.Add( (int)b.BindPoint );
					int comps = (int)((b.Flags >> 2) & 3) + 1;
					string ret = b.ReturnType switch { 3 => "int", 4 => "uint", _ => "float" } + (comps > 1 ? comps.ToString() : "");
					string kind = b.Dimension switch { 1 => "Buffer", 2 => "Texture1D", 3 => "Texture1DArray", 4 => "Texture2D", 5 => "Texture2DArray", 6 => "Texture2DMS", 7 => "Texture2DMSArray", 8 => "Texture3D", 9 => "TextureCube", 10 => "TextureCubeArray", _ => "Buffer" };
					h.Append( $"{kind}<{ret}> {name} : register(t{b.BindPoint});\n" );
					break;
				}
				case 5:   // structured buffer: elements as uint arrays of the stride, so any layout reads back bit-exact
				{
					textures[(int)b.BindPoint] = name;
					uint words = Math.Max( 1, b.Samples / 4 );
					if ( !structs.ToString().Contains( $"struct words{words}\n" ) ) structs.Append( $"struct words{words}\n{{\n  uint v[{words}];\n}};\n\n" );
					h.Append( $"StructuredBuffer<words{words}> {name} : register(t{b.BindPoint});\n" );
					break;
				}
			}
		}
		h.Insert( 0, structs.ToString() );
		h.Append( '\n' );
		// immediate constant buffer
		var icb = d.Instructions.FirstOrDefault( i => i.Opcode == Dxbc.OpCustomData && i.CustomDataClass == 3 );
		if ( icb is not null )
		{
			h.Append( "static const float4 icb[] = {\n" );
			for ( int i = 0; i + 3 < icb.CustomData.Length; i += 4 )
				h.Append( "  float4(" ).Append( string.Join( ", ", icb.CustomData.Skip( i ).Take( 4 ).Select( u => FloatOrBits( u ) ) ) ).Append( i + 4 < icb.CustomData.Length ? "),\n" : ")\n" );
			h.Append( "};\n\n" );
		}
	}

	static string TypeName( Dxbc.Rdef.VarType t, string name, StringBuilder structs )
	{
		string arr = t.Elements > 0 ? $"[{t.Elements}]" : "";
		string baseType = t.Type switch { 1 => "bool", 2 => "int", 19 => "uint", 39 => "double", _ => "float" };
		switch ( t.Class )
		{
			case 0: return $"{baseType} {Ident( name )}{arr}";
			case 1: return $"{baseType}{t.Columns} {Ident( name )}{arr}";
			case 2: return $"row_major {baseType}{t.Rows}x{t.Columns} {Ident( name )}{arr}";
			case 3: return $"{baseType}{t.Rows}x{t.Columns} {Ident( name )}{arr}";
			case 5:
			{
				string sname = "struct_" + Ident( string.IsNullOrEmpty( t.Name ) ? name : t.Name );
				if ( !structs.ToString().Contains( $"struct {sname}\n" ) )
				{
					var body = new StringBuilder( $"struct {sname}\n{{\n" );
					foreach ( var (mn, _, mt) in t.Members ) body.Append( $"  {TypeName( mt, mn, structs )};\n" );
					body.Append( "};\n\n" );
					structs.Append( body );
				}
				return $"{sname} {Ident( name )}{arr}";
			}
			default: return $"float4 {Ident( name )}{arr}";
		}
	}

	static string Ident( string s )
	{
		var sb = new StringBuilder();
		foreach ( var ch in s ) sb.Append( char.IsLetterOrDigit( ch ) || ch == '_' ? ch : '_' );
		if ( sb.Length == 0 || char.IsDigit( sb[0] ) ) sb.Insert( 0, '_' );
		return sb.ToString();
	}

	void Signature( StringBuilder m )
	{
		var p = new List<string>();
		void Elements( List<Dxbc.SignatureElement> list, bool output, Dictionary<(int, int), (string, int)> map )
		{
			var used = new Dictionary<int, int>();
			foreach ( var e in list.OrderBy( e => e.Register ).ThenBy( e => e.Mask ) )
			{
				string type = e.ComponentType switch { 1 => "uint", 2 => "int", _ => "float" };
				int first = 0; while ( first < 4 && ((e.Mask >> first) & 1) == 0 ) first++;
				int last = 3; while ( last > 0 && ((e.Mask >> last) & 1) == 0 ) last--;
				int count = Math.Max( 1, last - first + 1 );
				string sem = e.SemanticName + e.SemanticIndex.ToString( Inv );
				string name;
				if ( e.SystemValue == 0 && e.SemanticName.Equals( "SV_Depth", StringComparison.OrdinalIgnoreCase ) ) name = "oDepth";
				else if ( e.Register == 0xFFFFFFFF ) name = output ? "oSpecial" + p.Count : "vSpecial" + p.Count;
				else
				{
					int n = used.GetValueOrDefault( (int)e.Register );
					used[(int)e.Register] = n + 1;
					name = (n == 0 ? (output ? "o" : "v") : (output ? "o" : "v") + new string( '_', n )) + e.Register;
				}
				for ( int c = first; c <= last; c++ ) map[((int)e.Register, c)] = (name, c - first);
				p.Add( $"  {(output ? "out " : "")}{type}{(count > 1 ? count.ToString() : "")} {name} : {sem}" );
			}
		}
		Elements( d.Inputs, false, inputs );
		Elements( d.Outputs, true, outputs );
		m.Append( "void main(\n" ).Append( string.Join( ",\n", p ) ).Append( ")\n{\n" );
	}

	// ------------------------------------------------------------------ body

	void Line( string s ) { sb.Append( ' ', indent * 2 ).Append( s ).Append( '\n' ); }

	// ---- register classes, per value
	// A value holding integer bits lives in an integer sibling (r0i.x, uint4) and is read as float through asfloat;
	// float values live in r0 (float4). Keeping integer values in float variables (3DMigoto's way) lets the compiler
	// treat small integers as denormal floats and flush them to zero: it deleted a whole f16 unpack that way (found by
	// recompiling, 2026-12-14). Classed per value, not per register: the compiler reuses a component for a float and
	// later an int, so each write is a definition, the definitions reaching a read are tied together (reaching
	// definitions over if/loop/switch, loop back-edges included), and each tied group ("web") lives in one class.
	// Indexable temps (x#) are classed whole.
	bool recording;
	readonly Dictionary<(int Ins, long Reg, int Comp), int> defIds = new();
	readonly List<int> parent = new();
	readonly HashSet<int> bitsDefs = new();
	HashSet<int> bitsRoots = new();
	readonly Dictionary<(int Ins, Dxbc.Operand Op, int Comp), int> readDefs = new();
	Dictionary<(long, int), HashSet<int>> state = new();
	bool dead;
	readonly Stack<Frame> frames = new();
	readonly Dictionary<int, Dictionary<(long, int), HashSet<int>>> backEdges = new();

	sealed class Frame
	{
		public char Kind;                     // i(f), l(oop), s(witch)
		public Dictionary<(long, int), HashSet<int>> Entry, ThenEnd;
		public bool EntryDead, ThenDead, HasElse;
		public int LoopIndex;
		public readonly List<Dictionary<(long, int), HashSet<int>>> Breaks = new(), Continues = new();
	}

	static long Key( Dxbc.Operand o ) => o.Type switch
	{
		Dxbc.OperandType.Temp => o.Indices[0].Immediate,
		Dxbc.OperandType.IndexableTemp => 1_000_000 + o.Indices[0].Immediate,
		_ => -1,
	};

	static (long, int) Slot( Dxbc.Operand o, int comp ) => (Key( o ), o.Type == Dxbc.OperandType.IndexableTemp ? -1 : comp);

	/// <summary>Source component at a destination position (swizzle, or the position itself for a mask).</summary>
	static int SourceComp( Dxbc.Operand o, int position ) => o.Components == 4 ? (o.SelectionMode == 0 ? position : o.Swizzle[position]) : 0;

	int Def( (int, long, int) k ) { if ( !defIds.TryGetValue( k, out var id ) ) { id = parent.Count; parent.Add( id ); defIds[k] = id; } return id; }
	int Find( int x ) { while ( parent[x] != x ) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
	void Union( int a, int b ) { a = Find( a ); b = Find( b ); if ( a != b ) parent[b] = a; }
	bool BitsDef( int id ) => bitsRoots.Contains( Find( id ) );

	/// <summary>The definitions reaching a temp slot now (indexable temps: one shared definition).</summary>
	HashSet<int> Reaching( Dxbc.Operand o, int comp )
	{
		var slot = Slot( o, comp );
		if ( o.Type == Dxbc.OperandType.IndexableTemp ) return new() { Def( (-1, slot.Item1, -1) ) };
		if ( !dead && state.TryGetValue( slot, out var s ) && s.Count > 0 ) return s;
		return new() { Def( (-1, slot.Item1, slot.Item2) ) };   // read before any write: the slot's initial value
	}

	void RecordRead( Dxbc.Operand o, int comp )
	{
		var defs = Reaching( o, comp );
		int first = defs.First();
		foreach ( var x in defs ) Union( first, x );
		readDefs[(current, o, comp)] = first;
	}

	void RecordWrite( Dxbc.Operand dst, int comp, bool isInt )
	{
		var slot = Slot( dst, comp );
		int id = dst.Type == Dxbc.OperandType.IndexableTemp ? Def( (-1, slot.Item1, -1) ) : Def( (current, slot.Item1, slot.Item2) );
		if ( isInt ) bitsDefs.Add( id );
		if ( dst.Type == Dxbc.OperandType.Temp ) state[slot] = new() { id };
	}

	bool IsBitsRead( Dxbc.Operand o, int comp ) => readDefs.TryGetValue( (current, o, comp), out var id ) && BitsDef( id );
	bool IsBitsWrite( Dxbc.Operand dst, int comp )
	{
		var slot = Slot( dst, comp );
		var key = dst.Type == Dxbc.OperandType.IndexableTemp ? (-1, slot.Item1, -1) : (current, slot.Item1, slot.Item2);
		return defIds.TryGetValue( key, out var id ) && BitsDef( id );
	}

	static Dictionary<(long, int), HashSet<int>> Clone( Dictionary<(long, int), HashSet<int>> s ) =>
		s.ToDictionary( kv => kv.Key, kv => new HashSet<int>( kv.Value ) );

	static Dictionary<(long, int), HashSet<int>> Merge( IEnumerable<Dictionary<(long, int), HashSet<int>>> states )
	{
		var m = new Dictionary<(long, int), HashSet<int>>();
		foreach ( var s in states )
			foreach ( var (k, v) in s )
			{
				if ( !m.TryGetValue( k, out var set ) ) m[k] = set = new();
				set.UnionWith( v );
			}
		return m;
	}

	/// <summary>Reaching-definition bookkeeping for structured flow, after an instruction's reads and writes.</summary>
	void Flow( Dxbc.Instruction ins )
	{
		Frame Innermost( params char[] kinds ) => frames.FirstOrDefault( f => kinds.Contains( f.Kind ) );
		switch ( ins.Opcode )
		{
			case 31: frames.Push( new Frame { Kind = 'i', Entry = Clone( state ), EntryDead = dead } ); break;
			case 18:
				if ( frames.TryPeek( out var fe ) && fe.Kind == 'i' ) { fe.HasElse = true; fe.ThenEnd = Clone( state ); fe.ThenDead = dead; state = Clone( fe.Entry ); dead = fe.EntryDead; }
				break;
			case 21:
				if ( frames.TryPeek( out var fi ) && fi.Kind == 'i' )
				{
					frames.Pop();
					var other = fi.HasElse ? (fi.ThenEnd, fi.ThenDead) : (fi.Entry, fi.EntryDead);
					var live = new List<Dictionary<(long, int), HashSet<int>>>();
					if ( !dead ) live.Add( state );
					if ( !other.Item2 ) live.Add( other.Item1 );
					dead = live.Count == 0;
					state = Merge( live );
				}
				break;
			case 48:
				frames.Push( new Frame { Kind = 'l', LoopIndex = current } );
				if ( backEdges.TryGetValue( current, out var back ) ) state = Merge( new[] { state, back } );
				break;
			case 22:
				if ( Innermost( 'l' ) is { } fl )
				{
					while ( frames.Count > 0 && frames.Peek() != fl ) frames.Pop();
					frames.Pop();
					var backs = new List<Dictionary<(long, int), HashSet<int>>>( fl.Continues );
					if ( !dead ) backs.Add( state );
					if ( backEdges.TryGetValue( fl.LoopIndex, out var old ) ) backs.Add( old );
					backEdges[fl.LoopIndex] = Merge( backs );
					dead = fl.Breaks.Count == 0;
					state = Merge( fl.Breaks );
				}
				break;
			case 2: if ( Innermost( 'l', 's' ) is { } fb && !dead ) fb.Breaks.Add( Clone( state ) ); dead = true; break;
			case 3: if ( Innermost( 'l', 's' ) is { } fc && !dead ) fc.Breaks.Add( Clone( state ) ); break;
			case 7: if ( Innermost( 'l' ) is { } fn && !dead ) fn.Continues.Add( Clone( state ) ); dead = true; break;
			case 8: if ( Innermost( 'l' ) is { } fd && !dead ) fd.Continues.Add( Clone( state ) ); break;
			case 62: dead = true; break;
			case 76: frames.Push( new Frame { Kind = 's', Entry = Clone( state ), EntryDead = dead } ); dead = true; break;
			case 6: case 10:
				if ( frames.TryPeek( out var fs ) && fs.Kind == 's' )
				{
					var live = new List<Dictionary<(long, int), HashSet<int>>> { fs.Entry };
					if ( !dead ) live.Add( state );
					state = Merge( live ); dead = fs.EntryDead;
				}
				break;
			case 23:
				if ( frames.TryPeek( out var fw ) && fw.Kind == 's' )
				{
					frames.Pop();
					var live = new List<Dictionary<(long, int), HashSet<int>>>( fw.Breaks );
					if ( !dead ) live.Add( state );
					dead = live.Count == 0;
					state = Merge( live );
				}
				break;
		}
	}

	void Classify()
	{
		var saved = sb.ToString();
		recording = true;
		// repeat until the loop back-edges stop growing, so reads at a loop's top see the body's definitions
		for ( int pass = 0, before = -1; pass < 8; pass++ )
		{
			state = new(); dead = false; frames.Clear();
			Run();
			int size = backEdges.Values.Sum( s => s.Values.Sum( v => v.Count ) );
			if ( size == before ) break;
			before = size;
		}
		recording = false;
		bitsRoots = bitsDefs.Select( Find ).ToHashSet();
		indent = 1;
		sb.Clear().Append( saved );
	}

	/// <summary>The name holding a temp component in its class: r3 (float) or r3i (integer bits).</summary>
	static string TempName( Dxbc.Operand o, bool isBits ) =>
		o.Type == Dxbc.OperandType.IndexableTemp ? $"x{o.Indices[0].Immediate}" : $"r{o.Indices[0].Immediate}{(isBits ? "i" : "")}";

	void Run()
	{
		for ( current = 0; current < d.Instructions.Count; current++ )
		{
			var ins = d.Instructions[current];
			if ( ins.Opcode == Dxbc.OpCustomData || IsDeclaration( ins.Opcode ) ) continue;
			if ( !recording ) foreach ( var ((si, sc), x) in saved ) if ( si == current ) Line( $"idx{si}_{C[sc]} = {Read( x, T.I, 1 << sc )};" );
			try { Instruction( ins ); if ( recording ) Flow( ins ); }
			catch ( Exception ex ) { if ( recording ) Flow( ins ); if ( !recording ) { Warnings.Add( $"{ins.Name}: {ex.Message}" ); Line( $"// unhandled: {DxbcText.Line( ins )}" ); } }
		}
	}

	void Body()
	{
		Classify();
		var temps = d.Instructions.FirstOrDefault( i => i.Opcode == 104 );
		if ( temps is not null && temps.Extra[0] > 0 )
		{
			// components read before any write were undefined in the original: zero
			var all = Enumerable.Range( 0, (int)temps.Extra[0] ).ToList();
			var intRegs = defIds.Where( kv => kv.Key.Reg < 1_000_000 && BitsDef( kv.Value ) ).Select( kv => (int)kv.Key.Reg ).ToHashSet();
			var floats = all;
			var ints = all.Where( intRegs.Contains ).ToList();
			if ( floats.Count > 0 ) Line( "float4 " + string.Join( ",", floats.Select( i => "r" + i + "=0" ) ) + ";" );
			if ( ints.Count > 0 ) Line( "uint4 " + string.Join( ",", ints.Select( i => "r" + i + "i=0" ) ) + ";   // components holding integer bits" );
		}
		foreach ( var (si, sc) in saved.Keys ) Line( $"int idx{si}_{C[sc]} = 0;" );
		Line( HelperMarker );   // filled in once the body is written (what it needs is only known then)
		foreach ( var x in d.Instructions.Where( i => i.Opcode == 105 ) ) Line( $"{(defIds.TryGetValue( (-1, 1_000_000 + x.Extra[0], -1), out var xd ) && BitsDef( xd ) ? "uint4" : "float4")} x{x.Extra[0]}[{x.Extra[1]}];" );
		// outputs read back before every component is written (allowed in the bytecode, not in HLSL) start at zero
		foreach ( var name in outputs.Values.Select( v => v.Name ).Distinct().Where( n => n != "oDepth" && d.Instructions.Any( i => i.Operands.Skip( 1 ).Any( op => op.Type == Dxbc.OperandType.Output && outputs.TryGetValue( ((int)op.Indices[0].Immediate, 0), out var e ) && e.Name == n ) ) ) )
			Line( $"{name} = 0;" );
		Line( "" );
		Run();
		var helpers = new List<string>();
		if ( usesSinCos ) helpers.Add( "float4 sinv=0, cosv=0;" );
		if ( usesUdiv ) helpers.Add( "uint4 ua=0, ub=0;" );
		if ( usesSplit ) helpers.Add( "float4 vf=0; int4 vi=0; uint4 vu=0;   // values split across float and integer registers" );
		var text = sb.ToString();
		int at = text.IndexOf( HelperMarker, StringComparison.Ordinal );
		if ( at >= 0 )
		{
			int lineStart = text.LastIndexOf( '\n', at ) + 1, lineEnd = text.IndexOf( '\n', at ) + 1;
			text = text[..lineStart] + string.Concat( helpers.Select( h => "  " + h + "\n" ) ) + text[lineEnd..];
			sb.Clear().Append( text );
		}
	}

	/// <summary>Write an expression of type t to a destination, converting to the destination's storage.</summary>
	void Assign( Dxbc.Instruction ins, Dxbc.Operand dst, string expr, T t )
	{
		if ( dst.Type == Dxbc.OperandType.Null ) return;
		var comps = Enumerable.Range( 0, 4 ).Where( i => ((dst.Mask >> i) & 1) != 0 ).ToList();
		if ( recording ) { if ( Key( dst ) >= 0 ) foreach ( var c in comps ) RecordWrite( dst, c, t != T.F && !ins.Saturate ); return; }
		if ( ins.Saturate ) expr = t == T.F ? $"saturate({expr})" : $"saturate(asfloat({expr}))";
		if ( ins.Saturate ) t = T.F;
		static string Convert( string e, T from, T to ) => from == to ? e : to switch { T.F => $"asfloat({e})", T.U => $"asuint({e})", _ => $"asint({e})" };

		if ( Key( dst ) < 0 )
		{
			Line( $"{Dest( dst )} = {Convert( expr, t, OutputType( dst ) )};" );
			return;
		}
		string where = dst.Type == Dxbc.OperandType.IndexableTemp ? $"[{Index( dst.Indices[1] )}]" : "";
		var groups = comps.Select( ( c, k ) => (Comp: c, Pos: k, Bits: IsBitsWrite( dst, c )) ).GroupBy( g => g.Bits ).ToList();
		if ( groups.Count == 1 )
		{
			bool b = groups[0].Key;
			Line( $"{TempName( dst, b )}{where}.{Comps( dst.Mask )} = {Convert( expr, t, b ? T.U : T.F )};" );
			return;
		}
		// some components float, some integer bits: evaluate once, then distribute
		string type = (t switch { T.F => "float", T.I => "int", _ => "uint" }) + comps.Count;
		// (helpers declared once at the top keep every statement a plain assignment: no blocks)
		string v = t switch { T.F => "vf", T.I => "vi", _ => "vu" };
		usesSplit = true;
		Line( $"{v}.{string.Concat( comps.Select( ( _, k ) => C[k] ) )} = {expr};" );
		foreach ( var g in groups )
			Line( $"{TempName( dst, g.Key )}{where}.{string.Concat( g.Select( x => C[x.Comp] ) )} = {Convert( v + "." + string.Concat( g.Select( x => C[x.Pos] ) ), t, g.Key ? T.U : T.F )};" );
	}

	/// <summary>Whether writing one operand can change what the other reads: the same register, components aside.</summary>
	static bool SameRegister( Dxbc.Operand a, Dxbc.Operand b ) => a.Type != Dxbc.OperandType.Null && a.Type == b.Type && a.Indices.Count > 0 && b.Indices.Count > 0 && a.Indices[0].Immediate == b.Indices[0].Immediate;

	T OutputType( Dxbc.Operand dst )
	{
		if ( dst.Type != Dxbc.OperandType.Output ) return T.F;
		var e = d.Outputs.FirstOrDefault( x => x.Register == dst.Indices[0].Immediate );
		return e?.ComponentType switch { 1 => T.U, 2 => T.I, _ => T.F };
	}

	static Dxbc.Operand WithMask( Dxbc.Operand o, int mask )
	{
		var c = new Dxbc.Operand { Type = o.Type, Components = o.Components, SelectionMode = 0, Mask = mask, Modifier = o.Modifier };
		c.Indices.AddRange( o.Indices );
		return c;
	}

	static bool IsDeclaration( int op ) => op is (>= 88 and <= 106) or (>= 143 and <= 162) or 206;

	enum T { F, I, U }

	void Instruction( Dxbc.Instruction ins )
	{
		var o = ins.Operands;
		int op = ins.Opcode;
		string Src( int i, T t, int mask ) => Read( o[i], t, mask );
		int M() => o[0].Mask;
		void Set( string expr, T t = T.F, int dst = 0 ) => Assign( ins, o[dst], expr, t );
		// untyped copies (mov, movc): copy in the destination's class; link register classes; integer-looking immediates are bits
		T CopyClass( params int[] sources )
		{
			var positions = Enumerable.Range( 0, 4 ).Where( i => ((o[0].Mask >> i) & 1) != 0 ).ToList();
			if ( recording && Key( o[0] ) >= 0 )
			{
				foreach ( var s in sources )
					foreach ( var p in positions )
					{
						int dstDef = o[0].Type == Dxbc.OperandType.IndexableTemp ? Def( (-1, Key( o[0] ), -1) ) : Def( (current, Key( o[0] ), p) );
						if ( Key( o[s] ) >= 0 ) foreach ( var sd in Reaching( o[s], SourceComp( o[s], p ) ) ) Union( dstDef, sd );
						if ( o[s].Type == Dxbc.OperandType.Immediate32 && IntLike( o[s].Values[o[s].Values.Length == 1 ? 0 : p] ) ) bitsDefs.Add( dstDef );
						// integer-typed sources (uint/int inputs such as SubMaterialIndex, integer constants) copy integer bits
						if ( IntegerSource( o[s] ) ) bitsDefs.Add( dstDef );
					}
			}
			if ( Key( o[0] ) < 0 ) return OutputType( o[0] );
			// all-float destination: copy as floats; any integer component: copy the bits (exact for both classes)
			return positions.All( p => !IsBitsWrite( o[0], p ) ) ? T.F : T.U;
		}
		string F( int i ) => Src( i, T.F, M() );
		string I( int i ) => Src( i, T.I, M() );
		string U( int i ) => Src( i, T.U, M() );
		string Cmp( string c ) => $"({c}) ? {Mask( "0xffffffff", Count( M() ) )} : {Mask( "0", Count( M() ) )}";

		switch ( op )
		{
			// ---- float arithmetic (operand order as 3DMigoto prints it)
			case 0: Set( $"{F( 2 )} + {F( 1 )}" ); break;                        // add
			case 56: Set( $"{F( 2 )} * {F( 1 )}" ); break;                       // mul
			case 50: Set( $"{F( 1 )} * {F( 2 )} + {F( 3 )}" ); break;            // mad
			case 14: Set( $"{F( 1 )} / {F( 2 )}" ); break;                       // div
			case 51: Set( $"min({F( 2 )}, {F( 1 )})" ); break;
			case 52: Set( $"max({F( 2 )}, {F( 1 )})" ); break;
			case 15: case 16: case 17:                                            // dp2/3/4
			{
				int n = op - 13;
				keepBroadcast = true;
				string da = Read( o[1], T.F, (1 << n) - 1 ), db = Read( o[2], T.F, (1 << n) - 1 );
				keepBroadcast = false;
				Set( $"dot({da}, {db})" );
				break;
			}
			case 75: Set( $"sqrt({F( 1 )})" ); break;
			case 68: Set( $"rsqrt({F( 1 )})" ); break;
			case 129: Set( $"rcp({F( 1 )})" ); break;
			case 25: Set( $"exp2({F( 1 )})" ); break;
			case 47: Set( $"log2({F( 1 )})" ); break;
			case 26: Set( $"frac({F( 1 )})" ); break;
			case 64: Set( $"round({F( 1 )})" ); break;
			case 65: Set( $"floor({F( 1 )})" ); break;
			case 66: Set( $"ceil({F( 1 )})" ); break;
			case 67: Set( $"trunc({F( 1 )})" ); break;
			case 11: Set( $"ddx({F( 1 )})" ); break;
			case 12: Set( $"ddy({F( 1 )})" ); break;
			case 122: Set( $"ddx_coarse({F( 1 )})" ); break;
			case 123: Set( $"ddx_fine({F( 1 )})" ); break;
			case 124: Set( $"ddy_coarse({F( 1 )})" ); break;
			case 125: Set( $"ddy_fine({F( 1 )})" ); break;
			case 54: { var c = CopyClass( 1 ); Set( Read( o[1], c, M(), typeless: true ), c ); break; }        // mov
			case 55: { var c = CopyClass( 2, 3 ); bareBool = true; string cond = Read( o[1], T.U, M() ); bareBool = false; Set( $"{cond} ? {Read( o[2], c, M(), typeless: true )} : {Read( o[3], c, M(), typeless: true )}", c ); break; }   // movc
			case 77:                                                               // sincos: sin -> dst0, cos -> dst1
			{
				// straight into the destinations wherever the first write leaves the source alone (see udiv for why)
				if ( !SameRegister( o[0], o[2] ) ) { Set( $"sin({Src( 2, T.F, o[0].Mask )})", T.F, 0 ); Set( $"cos({Src( 2, T.F, o[1].Mask )})", T.F, 1 ); break; }
				if ( !SameRegister( o[1], o[2] ) ) { Set( $"cos({Src( 2, T.F, o[1].Mask )})", T.F, 1 ); Set( $"sin({Src( 2, T.F, o[0].Mask )})", T.F, 0 ); break; }
				string src = Read( o[2], T.F, 0xF );
				usesSinCos = true;
				Line( $"sincos({src}, sinv, cosv);" );
				Assign( ins, o[0], "sinv." + Comps( o[0].Mask ), T.F );
				Assign( ins, o[1], "cosv." + Comps( o[1].Mask ), T.F );
				break;
			}
			// ---- comparisons (float, int, uint): 0xFFFFFFFF masks
			case 49: Set( Cmp( $"{F( 1 )} < {F( 2 )}" ), T.U ); break;
			case 29: Set( Cmp( $"{F( 1 )} >= {F( 2 )}" ), T.U ); break;
			case 24: Set( Cmp( $"{F( 1 )} == {F( 2 )}" ), T.U ); break;
			case 57: Set( Cmp( $"{F( 1 )} != {F( 2 )}" ), T.U ); break;
			case 34: Set( Cmp( $"{I( 1 )} < {I( 2 )}" ), T.U ); break;
			case 33: Set( Cmp( $"{I( 1 )} >= {I( 2 )}" ), T.U ); break;
			case 32: Set( Cmp( $"{I( 1 )} == {I( 2 )}" ), T.U ); break;
			case 39: Set( Cmp( $"{I( 1 )} != {I( 2 )}" ), T.U ); break;
			case 79: Set( Cmp( $"{U( 1 )} < {U( 2 )}" ), T.U ); break;
			case 80: Set( Cmp( $"{U( 1 )} >= {U( 2 )}" ), T.U ); break;
			// ---- integer / bitwise
			case 30: Set( $"{I( 1 )} + {I( 2 )}", T.I ); break;
			case 35: Set( $"{I( 1 )} * {I( 2 )} + {I( 3 )}", T.I ); break;
			case 82: Set( $"{U( 1 )} * {U( 2 )} + {U( 3 )}", T.U ); break;
			case 38: o0Null( ins ); Set( $"{Src( 2, T.I, o[1].Mask )} * {Src( 3, T.I, o[1].Mask )}", T.I, 1 ); break;   // imul: hi (null), lo
			case 81: o0Null( ins ); Set( $"{Src( 2, T.U, o[1].Mask )} * {Src( 3, T.U, o[1].Mask )}", T.U, 1 ); break;   // umul
			case 78:                                                                                                       // udiv: quotient, remainder
			{
				// Straight into the destination, without temporaries: with ua and ub written again for each division, s&box's
				// compiler kept only the last write, and every earlier remainder came out undefined - no room in
				// SS_BuildingArray was ever lit (2026-12-15). Only a division whose first result overwrites its own input needs them.
				if ( !SameRegister( o[0], o[2] ) && !SameRegister( o[0], o[3] ) || o[1].Type == Dxbc.OperandType.Null )
				{
					Set( $"{Src( 2, T.U, o[0].Mask )} / {Src( 3, T.U, o[0].Mask )}", T.U, 0 );
					Set( $"{Src( 2, T.U, o[1].Mask )} % {Src( 3, T.U, o[1].Mask )}", T.U, 1 );
					break;
				}
				usesUdiv = true;
				Line( $"ua = {Read( o[2], T.U, 0xF )};" );
				Line( $"ub = {Read( o[3], T.U, 0xF )};" );
				Assign( ins, o[0], $"(ua / ub).{Comps( o[0].Mask )}", T.U );
				Assign( ins, o[1], $"(ua % ub).{Comps( o[1].Mask )}", T.U );
				break;
			}
			case 36: Set( $"max({I( 1 )}, {I( 2 )})", T.I ); break;
			case 37: Set( $"min({I( 1 )}, {I( 2 )})", T.I ); break;
			case 83: Set( $"max({U( 1 )}, {U( 2 )})", T.U ); break;
			case 84: Set( $"min({U( 1 )}, {U( 2 )})", T.U ); break;
			case 40: Set( $"-{I( 1 )}", T.I ); break;
			case 1: Set( $"{U( 1 )} & {U( 2 )}", T.U ); break;
			case 60: Set( $"{U( 1 )} | {U( 2 )}", T.U ); break;
			case 87: Set( $"{U( 1 )} ^ {U( 2 )}", T.U ); break;
			case 59: Set( $"~{U( 1 )}", T.U ); break;
			case 41: Set( $"{I( 1 )} << ({U( 2 )} & 31)", T.I ); break;
			case 42: Set( $"{I( 1 )} >> ({U( 2 )} & 31)", T.I ); break;
			case 85: Set( $"{U( 1 )} >> ({U( 2 )} & 31)", T.U ); break;
			case 134: Set( $"countbits({U( 1 )})", T.U ); break;
			case 135: Set( $"firstbithigh({U( 1 )})", T.U ); break;
			case 136: Set( $"firstbitlow({U( 1 )})", T.U ); break;
			case 137: Set( $"firstbithigh({I( 1 )})", T.I ); break;
			case 141: Set( $"reversebits({U( 1 )})", T.U ); break;
			case 130: Set( $"f32tof16({F( 1 )})", T.U ); break;
			case 131: Set( $"f16tof32({U( 1 )})" ); break;
			// ---- conversions
			case 27: Set( $"({Typed( "int", M() )}){F( 1 )}", T.I ); break;           // ftoi
			case 28: Set( $"({Typed( "uint", M() )}){F( 1 )}", T.U ); break;          // ftou
			case 43: Set( $"({Typed( "float", M() )}){I( 1 )}" ); break;              // itof
			case 86: Set( $"({Typed( "float", M() )}){U( 1 )}" ); break;              // utof
			// ---- flow
			case 31: Line( $"if ({Cond( ins, o[0] )}) {{" ); indent++; break;
			case 18: indent--; Line( "} else {" ); indent++; break;
			case 21: indent--; Line( "}" ); break;
			case 48: Line( "while (true) {" ); indent++; break;
			case 22: indent--; Line( "}" ); break;
			case 2: Line( "break;" ); break;
			case 3: Line( $"if ({Cond( ins, o[0] )}) break;" ); break;
			case 7: Line( "continue;" ); break;
			case 8: Line( $"if ({Cond( ins, o[0] )}) continue;" ); break;
			case 13: Line( $"if ({Cond( ins, o[0] )}) discard;" ); break;
			case 62: Line( "return;" ); break;
			case 63: Line( $"if ({Cond( ins, o[0] )}) return;" ); break;
			case 76: Line( $"switch ({Read( o[0], T.I, 1 )}) {{" ); indent++; break;
			case 6: indent--; Line( $"case {(int)o[0].Values[0]}:" ); indent++; break;
			case 10: indent--; Line( "default:" ); indent++; break;
			case 23: indent--; Line( "}" ); break;
			case 58: break;                                                             // nop
			// ---- resources
			case 69: case 70: case 71: case 72: case 73: case 74: case 109: case 126: case 127: case 128:
				Sample( ins ); break;
			case 45: Load( ins ); break;
			case 167:                                                                   // ld_structured: index, byte offset, buffer
			{
				int t = (int)o[3].Indices[0].Immediate;
				string buf = textures.GetValueOrDefault( t, $"t{t}" );
				string idx = Read( o[1], T.U, 1 );
				string word = o[2].Type == Dxbc.OperandType.Immediate32 ? (o[2].Values[0] / 4).ToString( Inv ) : $"({Read( o[2], T.U, 1 )} >> 2)";
				var comps = Enumerable.Range( 0, 4 ).Where( i => ((o[0].Mask >> i) & 1) != 0 ).Select( i => o[3].Swizzle[i] ).ToList();
				string Word( int c ) => $"{buf}[{idx}].v[{word}{(c > 0 ? " + " + c : "")}]";
				string v = comps.Count == 1 ? Word( comps[0] ) : $"uint{comps.Count}({string.Join( ", ", comps.Select( Word ) )})";
				Assign( ins, o[0], v, T.U );
				break;
			}
			case 138: case 139:                                                         // ubfe / ibfe: width, offset, value (per component)
				foreach ( var c in Enumerable.Range( 0, 4 ).Where( i => ((o[0].Mask >> i) & 1) != 0 ) )
					Assign( ins, WithMask( o[0], 1 << c ), $"{(op == 138 ? "bfe_u" : "bfe_i")}({Read( o[1], T.U, 1 << c )}, {Read( o[2], T.U, 1 << c )}, {Read( o[3], op == 138 ? T.U : T.I, 1 << c )})", op == 138 ? T.U : T.I );
				needsBfe = true;
				break;
			default: throw new NotSupportedException( "no HLSL for this instruction" );
		}
	}

	static void o0Null( Dxbc.Instruction ins ) { if ( ins.Operands[0].Type != Dxbc.OperandType.Null ) throw new NotSupportedException( "high 32 bits of a multiply" ); }
	static string Sat( Dxbc.Instruction ins, string e ) => ins.Saturate ? $"saturate({e})" : e;
	static string Pad( string e ) => $"({e})";

	string Cond( Dxbc.Instruction ins, Dxbc.Operand c ) { bareBool = true; var r = Read( c, T.U, 1 ); bareBool = false; return $"{r} {(ins.TestNonZero ? "!=" : "==")} 0"; }

	void Sample( Dxbc.Instruction ins )
	{
		var o = ins.Operands;
		int op = ins.Opcode;
		var res = o[2]; var smp = o[3];
		int t = (int)res.Indices[0].Immediate, s = (int)smp.Indices[0].Immediate;
		int dim = ins.ResourceDimension >= 0 ? ins.ResourceDimension : textureDims.GetValueOrDefault( t, 3 );
		int coords = dim switch { 1 => 1, 2 => 1, 3 => 2, 5 => 3, 6 => 3, 7 => 2, 8 => 3, 10 => 4, _ => 2 };
		int offs = dim switch { 2 or 7 => 1, 5 => 3, _ => 2 };
		string tex = textures.GetValueOrDefault( t, $"t{t}" ), sam = samplers.GetValueOrDefault( s, $"s{s}" );
		string uv = Read( o[1], T.F, (1 << coords) - 1 );
		string offset = ins.SampleOffsets is { } so ? $", int{(offs > 1 ? offs.ToString() : "")}({string.Join( ",", so.Take( offs ) )})" : "";
		string call = op switch
		{
			69 => $"Sample({sam}, {uv}{offset})",
			72 => $"SampleLevel({sam}, {uv}, {Read( o[4], T.F, 1 )}{offset})",
			74 => $"SampleBias({sam}, {uv}, {Read( o[4], T.F, 1 )}{offset})",
			73 => $"SampleGrad({sam}, {uv}, {Read( o[4], T.F, (1 << offs) - 1 )}, {Read( o[5], T.F, (1 << offs) - 1 )}{offset})",
			70 => $"SampleCmp({sam}, {uv}, {Read( o[4], T.F, 1 )}{offset})",
			71 => $"SampleCmpLevelZero({sam}, {uv}, {Read( o[4], T.F, 1 )}{offset})",
			109 => $"{Gather( smp )}({sam}, {uv}{offset})",
			126 => $"GatherCmp({sam}, {uv}, {Read( o[4], T.F, 1 )}{offset})",
			_ => throw new NotSupportedException( "gather4 with programmable offsets" ),
		};
		Assign( ins, o[0], $"{tex}.{call}.{ResultSwizzle( res, o[0].Mask )}", integerTextures.Contains( t ) ? T.U : T.F );
	}

	static string Gather( Dxbc.Operand sampler ) => sampler.Swizzle[0] switch { 1 => "GatherGreen", 2 => "GatherBlue", 3 => "GatherAlpha", _ => "Gather" };

	void Load( Dxbc.Instruction ins )
	{
		var o = ins.Operands;
		var res = o[2];
		int t = (int)res.Indices[0].Immediate;
		int dim = ins.ResourceDimension >= 0 ? ins.ResourceDimension : textureDims.GetValueOrDefault( t, 3 );
		string tex = textures.GetValueOrDefault( t, $"t{t}" );
		string addr = dim switch
		{
			1 => Read( o[1], T.I, 1 ),
			2 => $"int2({Read( o[1], T.I, 1 )}, {Comp( o[1], 3, T.I )})",
			3 or 7 => $"int3({Read( o[1], T.I, 3 )}, {Comp( o[1], 3, T.I )})",
			5 or 8 => $"int4({Read( o[1], T.I, 7 )}, {Comp( o[1], 3, T.I )})",
			_ => throw new NotSupportedException( "ld of this dimension" ),
		};
		string offset = ins.SampleOffsets is { } so && dim != 1 ? $", int{(dim == 5 ? 3 : dim is 2 or 7 ? 1 : 2)}({string.Join( ",", so.Take( dim == 5 ? 3 : dim is 2 or 7 ? 1 : 2 ) )})" : "";
		Assign( ins, o[0], $"{tex}.Load({addr}{offset}).{ResultSwizzle( res, o[0].Mask )}", integerTextures.Contains( t ) ? T.U : T.F );
	}

	/// <summary>The resource's swizzle at the destination's components (sample/ld results).</summary>
	static string ResultSwizzle( Dxbc.Operand res, int dstMask ) =>
		string.Concat( Enumerable.Range( 0, 4 ).Where( i => ((dstMask >> i) & 1) != 0 ).Select( i => C[res.Swizzle[i]] ) );

	// ------------------------------------------------------------------ operands

	static int Count( int mask ) => Enumerable.Range( 0, 4 ).Count( i => ((mask >> i) & 1) != 0 );
	static string Comps( int mask ) => string.Concat( Enumerable.Range( 0, 4 ).Where( i => ((mask >> i) & 1) != 0 ).Select( i => C[i] ) );
	static string Typed( string t, int mask ) { int n = Count( mask ); return n > 1 ? t + n : t; }
	static string Mask( string v, int n ) => n > 1 ? $"uint{n}({string.Join( ",", Enumerable.Repeat( v, n ) )})" : (v == "0" ? "0u" : v);

	string Dest( Dxbc.Operand o )
	{
		switch ( o.Type )
		{
			case Dxbc.OperandType.Temp: return $"r{o.Indices[0].Immediate}.{Comps( o.Mask )}";
			case Dxbc.OperandType.IndexableTemp: return $"x{o.Indices[0].Immediate}[{Index( o.Indices[1] )}].{Comps( o.Mask )}";
			case Dxbc.OperandType.OutputDepth: case Dxbc.OperandType.OutputDepthGreaterEqual: case Dxbc.OperandType.OutputDepthLessEqual: return "oDepth";
			case Dxbc.OperandType.Output:
			{
				int reg = (int)o.Indices[0].Immediate;
				var parts = Enumerable.Range( 0, 4 ).Where( i => ((o.Mask >> i) & 1) != 0 ).Select( i => outputs.TryGetValue( (reg, i), out var e ) ? e : ($"o{reg}", i) ).ToList();
				if ( parts.Select( p => p.Item1 ).Distinct().Count() != 1 ) throw new NotSupportedException( "write across two output elements" );
				return $"{parts[0].Item1}.{string.Concat( parts.Select( p => C[p.Item2] ) )}";
			}
			default: throw new NotSupportedException( $"destination {o.Type}" );
		}
	}

	string Index( (long Immediate, Dxbc.Operand Relative) ix ) =>
		ix.Relative is null ? ix.Immediate.ToString( Inv ) : ix.Immediate == 0 ? Read( ix.Relative, T.I, 1 ) : $"{Read( ix.Relative, T.I, 1 )} + {ix.Immediate}";

	/// <summary>One component of an operand (by position in its swizzle), typed.</summary>
	string Comp( Dxbc.Operand o, int position, T t ) => Read( o, t, 1 << position );

	/// <summary>
	/// An operand read at the components a destination mask selects (component-wise instructions), typed: float reads are
	/// plain, int/uint reads go through asint/asuint. Immediates become literals of the type.
	/// </summary>
	string Read( Dxbc.Operand o, T t, int mask, bool typeless = false )
	{
		var positions = Enumerable.Range( 0, 4 ).Where( i => ((mask >> i) & 1) != 0 ).ToList();
		if ( positions.Count == 0 ) positions.Add( 0 );
		int n = positions.Count;
		string body;

		if ( o.Type == Dxbc.OperandType.Immediate32 )
		{
			var vals = positions.Select( p => o.Values.Length == 1 ? o.Values[0] : o.Values[p] ).ToList();
			string Lit( uint v ) => t switch
			{
				T.I => ((int)v).ToString( Inv ),
				T.U => v > 10000 ? $"0x{v:x}" : v.ToString( Inv ),
				_ => typeless ? FloatOrBits( v ) : Float( v ),
			};
			string type = t switch { T.I => "int", T.U => "uint", _ => "float" };
			body = n == 1 ? Lit( vals[0] ) : $"{type}{n}({string.Join( ",", vals.Select( Lit ) )})";
			return Modify( body, o.Modifier, t );
		}

		var sw = positions.Select( p => o.Components == 4 ? (o.SelectionMode == 0 ? p : o.Swizzle[p]) : 0 ).ToList();
		switch ( o.Type )
		{
			case Dxbc.OperandType.Temp:
			case Dxbc.OperandType.IndexableTemp:
				return Modify( TempRead( o, sw, t ), o.Modifier, t );
			case Dxbc.OperandType.Input:
			{
				int reg = (int)o.Indices[0].Immediate;
				var parts = sw.Select( s => inputs.TryGetValue( (reg, s), out var e ) ? e : ($"v{reg}", s) ).ToList();
				body = parts.Select( p => p.Item1 ).Distinct().Count() == 1
					? $"{parts[0].Item1}.{string.Concat( parts.Select( p => C[p.Item2] ) )}"
					: $"float{n}({string.Join( ", ", parts.Select( p => $"{p.Item1}.{C[p.Item2]}" ) )})";
				// integer inputs (SV_InstanceID etc.) are already typed
				if ( d.Inputs.FirstOrDefault( e => e.Register == reg ) is { ComponentType: 1 or 2 } && t == T.F ) body = $"asfloat({body})";
				else if ( d.Inputs.FirstOrDefault( e => e.Register == reg ) is { ComponentType: 1 or 2 } ) return Modify( t == T.I ? $"(int{(n > 1 ? n.ToString() : "")}){body}" : $"(uint{(n > 1 ? n.ToString() : "")}){body}", o.Modifier, t );
				break;
			}
			case Dxbc.OperandType.ConstantBuffer:
				body = ConstantRead( o, sw, out bool isBool );
				// HLSL bools in a cbuffer: no asuint/asint; cast (nonzero tests read the same)
				// as a condition (if, movc), a bool reads as itself: "Edge != 0", "Active ? a : b"
				if ( isBool && bareBool && t == T.U ) return Modify( ConstantRead( o, sw.Take( 1 ).ToList(), out _ ), o.Modifier, t );
				if ( isBool ) return Modify( t switch { T.I => $"(int{(n > 1 ? n.ToString() : "")}){body}", T.U => $"(uint{(n > 1 ? n.ToString() : "")}){body}", _ => $"asfloat((uint{(n > 1 ? n.ToString() : "")}){body})" }, o.Modifier, t );
				break;
			case Dxbc.OperandType.Output:
			{
				int oreg = (int)o.Indices[0].Immediate;
				var oparts = sw.Select( s => outputs.TryGetValue( (oreg, s), out var e ) ? e : ($"o{oreg}", s) ).ToList();
				body = oparts.Select( p => p.Item1 ).Distinct().Count() == 1
					? $"{oparts[0].Item1}.{string.Concat( oparts.Select( p => C[p.Item2] ) )}"
					: $"float{n}({string.Join( ", ", oparts.Select( p => $"{p.Item1}.{C[p.Item2]}" ) )})";
				break;
			}
			case Dxbc.OperandType.ImmediateConstantBuffer: body = $"icb[{Index( o.Indices[0] )}].{string.Concat( sw.Select( s => C[s] ) )}"; break;
			case Dxbc.OperandType.InputPrimitiveId: body = "vPrim"; break;
			case Dxbc.OperandType.InputCoverageMask: body = "vCoverage"; break;
			default: throw new NotSupportedException( $"source {o.Type}" );
		}
		if ( t == T.I ) body = $"asint({body})";
		else if ( t == T.U ) body = $"asuint({body})";
		return Modify( body, o.Modifier, t );
	}

	/// <summary>Temp components in their classes (r3 float, r3i integer bits), converted to t; mixed classes as a constructor.</summary>
	string TempRead( Dxbc.Operand o, List<int> sw, T t )
	{
		string where = o.Type == Dxbc.OperandType.IndexableTemp ? $"[{Index( o.Indices[1] )}]" : "";
		static string Conv( string e, bool isBits, T t ) => isBits
			? t switch { T.F => $"asfloat({e})", T.I => $"asint({e})", _ => e }
			: t switch { T.F => e, T.I => $"asint({e})", _ => $"asuint({e})" };
		if ( recording ) { foreach ( var s in sw ) RecordRead( o, s ); return "0"; }
		var classes = sw.Select( s => IsBitsRead( o, s ) ).ToList();
		if ( classes.Distinct().Count() == 1 )
			return Conv( $"{TempName( o, classes[0] )}{where}.{string.Concat( sw.Select( s => C[s] ) )}", classes[0], t );
		string type = (t switch { T.F => "float", T.I => "int", _ => "uint" }) + sw.Count;
		return $"{type}({string.Join( ", ", sw.Select( ( s, k ) => Conv( $"{TempName( o, classes[k] )}{where}.{C[s]}", classes[k], t ) ) )})";
	}

	static string Modify( string body, int modifier, T t ) => modifier switch
	{
		1 => "-" + body,
		2 => $"abs({body})",
		3 => $"-abs({body})",
		_ => body,
	};

	/// <summary>A constant buffer read by RDEF variable names: per component, the variable covering it.</summary>
	string ConstantRead( Dxbc.Operand o, List<int> sw, out bool isBool )
	{
		isBool = false;
		int slot = (int)o.Indices[0].Immediate;
		var (imm, rel) = o.Indices[1];
		string cbName = cbNames.GetValueOrDefault( slot, $"cb{slot}" );
		if ( !cbuffers.TryGetValue( slot, out var cb ) ) throw new NotSupportedException( $"cb{slot} has no RDEF" );
		string Raw() => $"cb{slot}[{(rel is null ? imm.ToString( Inv ) : imm == 0 ? Read( rel, T.I, 1 ) : $"{Read( rel, T.I, 1 )} + {imm}")}].{string.Concat( sw.Select( s => C[s] ) )}";
		if ( rawCb.Contains( slot ) ) return Raw();

		if ( rel is not null )
		{
			// dynamic index: the variable is the array covering the base register
			long bytes = imm * 16;
			// a variable starting mid-register (vc_pad at c24.y) covers only the rest of that register, not the next one:
			// SS_SkyCity_TheRip_BrokenWindows indexes the array at c25 right after such a pad
			var v = cb.Variables.FirstOrDefault( x => bytes >= x.Offset && bytes < x.Offset + Math.Max( x.Size, 16 - x.Offset % 16 ) ) ?? cb.Variables.LastOrDefault( x => x.Offset <= bytes );
			if ( v is null ) throw new NotSupportedException( "dynamic cb index outside any variable" );
			int regsPerElement = RegistersPerElement( v.Type );
			long baseReg = v.Offset / 16;
			string idx = Read( rel, T.I, 1 );
			long within = imm - baseReg;
			// names can't express it: not an array, components past a short element, or a struct: raw cbuffer
			bool nameable = v.Type.Elements > 0 && (v.Type.Class is 2 or 3 || (v.Type.Class is 0 or 1 && sw.All( s => s < Math.Max( 1, (int)v.Type.Columns ) )));
			if ( !nameable ) { rawCbNeeded.Add( slot ); return Raw(); }
			if ( v.Type.Class is 0 or 1 && regsPerElement == 1 )
				return $"{Ident( v.Name )}[{idx}{(within != 0 ? " + " + within : "")}].{string.Concat( sw.Select( s => C[s] ) )}";
			// matrices: when the index register is (element x registers-per-element) from the multiply the compiler put
			// right before, index the array by the element and name the column (or row) - exactly what it compiled from
			if ( within >= 0 && within < regsPerElement && Multiplicand( rel, regsPerElement ) is { } element0 && v.Type.Class is 2 or 3 )
			{
				string mat = $"{Ident( v.Name )}[{element0}]";
				return $"{mat}.{string.Concat( sw.Select( s => v.Type.Class == 3 ? $"_m{s}{within}" : $"_m{within}{s}" ) )}";
			}
			// otherwise: register = (idx + within); element = /regs, column (or row) = %regs
			string reg = within != 0 ? $"({idx} + {within})" : idx;
			string element = $"{Ident( v.Name )}[{reg} / {regsPerElement}]";
			string pick = v.Type.Class == 3 ? $"transpose({element})[{reg} % {regsPerElement}]" : $"{element}[{reg} % {regsPerElement}]";
			return $"{pick}.{string.Concat( sw.Select( s => C[s] ) )}";
		}

		var parts = new List<(string Var, string Comp)>();
		foreach ( var s in sw )
		{
			long byteOffset = imm * 16 + s * 4;
			var v = cb.Variables.FirstOrDefault( x => byteOffset >= x.Offset && byteOffset < x.Offset + x.Size );
			if ( v is null ) { parts.Add( ($"{cbName}_unnamed", C[s].ToString()) ); continue; }
			parts.Add( Element( v, byteOffset - v.Offset ) );
		}
		if ( parts.Any( p => p.Var.EndsWith( "_unnamed" ) ) ) throw new NotSupportedException( "cb read outside every variable" );
		isBool = sw.All( s => cb.Variables.FirstOrDefault( x => imm * 16 + s * 4 >= x.Offset && imm * 16 + s * 4 < x.Offset + x.Size )?.Type.Type == 1 );
		if ( parts.Select( p => p.Var ).Distinct().Count() == 1 )
		{
			var (var0, _) = parts[0];
			// scalar: bare (promotes in arithmetic, as 3Dmigoto writes it); broadcast only where an intrinsic needs a vector
			if ( parts[0].Comp == "" ) return parts.Count == 1 || !keepBroadcast ? var0 : $"{var0}.{new string( 'x', parts.Count )}";
			if ( parts[0].Comp.StartsWith( "_m" ) ) return $"{var0}.{string.Concat( parts.Select( p => p.Comp ) )}";
			return $"{var0}.{string.Concat( parts.Select( p => p.Comp ) )}";
		}
		return $"float{parts.Count}({string.Join( ", ", parts.Select( p => p.Comp == "" ? p.Var : $"{p.Var}.{p.Comp}" ) )})";
	}

	/// <summary>
	/// If the temp component used as an index was last written by "imul null, it, x, l(stride)" (or ishl by log2), x as an
	/// int expression; null otherwise. Searches back from the current instruction to the nearest write.
	/// </summary>
	string Multiplicand( Dxbc.Operand index, int stride )
	{
		if ( index.Type != Dxbc.OperandType.Temp ) return null;
		long reg = index.Indices[0].Immediate;
		int comp = index.Components == 4 ? (index.SelectionMode == 0 ? 0 : index.Swizzle[0]) : 0;
		for ( int i = current - 1; i >= 0; i-- )
		{
			var ins = d.Instructions[i];
			if ( ins.Opcode is 31 or 18 or 21 or 48 or 22 ) return null;     // don't look across flow
			int di = ins.Opcode == 38 ? 1 : 0;
			if ( ins.Operands.Count <= di ) continue;
			var dst = ins.Operands[di];
			if ( dst.Type != Dxbc.OperandType.Temp || dst.Indices[0].Immediate != reg || ((dst.Mask >> comp) & 1) == 0 ) continue;
			if ( IsDeclaration( ins.Opcode ) ) continue;
			Dxbc.Operand x = null;
			if ( ins.Opcode == 38 && ins.Operands[0].Type == Dxbc.OperandType.Null )
			{
				var (a, b) = (ins.Operands[2], ins.Operands[3]);
				if ( b.Type == Dxbc.OperandType.Immediate32 && b.Values[b.Values.Length == 1 ? 0 : comp] == stride ) x = a;
				else if ( a.Type == Dxbc.OperandType.Immediate32 && a.Values[a.Values.Length == 1 ? 0 : comp] == stride ) x = b;
			}
			else if ( ins.Opcode == 41 && ins.Operands[2].Type == Dxbc.OperandType.Immediate32 && (1u << (int)ins.Operands[2].Values[0]) == stride )
				x = ins.Operands[1];
			if ( x is null ) return null;
			// the multiplicand must still hold the same value at the read
			if ( x.Type == Dxbc.OperandType.Temp )
			{
				int xc = x.Components == 4 ? (x.SelectionMode == 0 ? comp : x.Swizzle[comp]) : 0;
				for ( int j = i + 1; j < current; j++ )
					foreach ( var w in d.Instructions[j].Operands.Take( d.Instructions[j].Opcode is 38 or 81 or 77 or 78 ? 2 : 1 ) )
						if ( w.Type == Dxbc.OperandType.Temp && w.Indices[0].Immediate == x.Indices[0].Immediate && ((w.Mask >> xc) & 1) != 0 )
						{
							// overwritten since: keep a copy taken just before the multiply
							saved[(i, comp)] = x;
							return $"idx{i}_{C[comp]}";
						}
			}
			else if ( x.Type != Dxbc.OperandType.Input && x.Type != Dxbc.OperandType.ConstantBuffer ) return null;
			return Read( x, T.I, 1 << comp );
		}
		return null;
	}

	/// <summary>Whether an operand is integer-typed at its source: a uint/int input element, or an int/uint/bool constant.</summary>
	bool IntegerSource( Dxbc.Operand o )
	{
		if ( o.Type == Dxbc.OperandType.Input ) return d.Inputs.Any( e => e.Register == o.Indices[0].Immediate && e.ComponentType is 1 or 2 );
		if ( o.Type == Dxbc.OperandType.InputPrimitiveId || o.Type == Dxbc.OperandType.InputCoverageMask ) return true;
		if ( o.Type == Dxbc.OperandType.ConstantBuffer && o.Indices.Count > 1 && o.Indices[1].Relative is null && cbuffers.TryGetValue( (int)o.Indices[0].Immediate, out var cb ) )
		{
			long at = o.Indices[1].Immediate * 16;
			return cb.Variables.Any( v => at >= v.Offset && at < v.Offset + Math.Max( v.Size, 16 ) && v.Type.Type is 1 or 2 or 19 );
		}
		return false;
	}

	int current;
	bool keepBroadcast, bareBool;
	readonly Dictionary<(int Ins, int Comp), Dxbc.Operand> saved = new();   // multiplicands copied before an imul

	static int RegistersPerElement( Dxbc.Rdef.VarType t ) => t.Class switch
	{
		2 => t.Rows,           // row_major: a register per row
		3 => t.Columns,        // column_major: a register per column
		5 => Math.Max( 1, (int)((StructSize( t ) + 15) / 16) ),
		_ => 1,
	};

	static long StructSize( Dxbc.Rdef.VarType t ) => t.Members.Count == 0 ? 16 : t.Members.Max( m => m.Offset + 16 );

	/// <summary>Which element/component of a variable a byte offset falls in: ("name[i]", "xyzw" letter) or matrix _mRC.</summary>
	static (string Var, string Comp) Element( Dxbc.Rdef.Variable v, long rel )
	{
		var t = v.Type;
		string name = Ident( v.Name );
		int regs = RegistersPerElement( t );
		long reg = rel / 16; int comp = (int)(rel % 16) / 4;
		if ( t.Elements > 0 ) { name += $"[{reg / regs}]"; reg %= regs; }
		switch ( t.Class )
		{
			case 0: return (name, "");
			case 1: return (name, C[comp].ToString());
			case 2: return (name, $"_m{reg}{comp}");            // row_major: register = row
			case 3: return (name, $"_m{comp}{reg}");            // column_major: register = column
			default: return (name, C[comp].ToString());
		}
	}

	static string Float( uint bits )
	{
		float f = BitConverter.Int32BitsToSingle( (int)bits );
		if ( float.IsNaN( f ) || float.IsInfinity( f ) || ((bits >> 23) & 0xFF) == 0 && bits != 0 && bits != 0x80000000 ) return $"asfloat(0x{bits:x8})";
		if ( bits == 0x80000000 ) return "-0.0";
		// printf("%.9g") as 3Dmigoto writes it (exact for a float, and what ShaderLift's patterns expect: 0.333333343)
		string s = f.ToString( "G9", Inv );
		int e = s.IndexOf( 'E' );
		if ( e >= 0 ) s = s[..e] + "e" + s[e + 1] + s[(e + 2)..].PadLeft( 3, '0' );
		return s;
	}

	static bool IntLike( uint bits ) { uint exp = (bits >> 23) & 0xFF; return bits != 0 && bits != 0x80000000 && (exp == 0 || exp == 0xFF); }

	/// <summary>Untyped immediates (mov, movc): integer-looking bit patterns stay bits.</summary>
	static string FloatOrBits( uint bits )
	{
		uint exp = (bits >> 23) & 0xFF;
		if ( bits != 0 && bits != 0x80000000 && (exp == 0 || exp == 0xFF) ) return $"asfloat(0x{bits:x8})";
		return Float( bits );
	}
}
