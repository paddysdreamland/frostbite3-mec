using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Frostbite3.Formats;

/// <summary>
/// Decoded DXBC instructions as text in the style of Microsoft's disassembler (fxc /dumpbin, D3DDisassemble), so the
/// decoder can be checked against it line by line. Instruction lines only; the comment header is not reproduced.
/// </summary>
public static class DxbcText
{
	static readonly string[] Dimensions = { "unknown", "buffer", "texture1d", "texture2d", "texture2dms", "texture3d", "texturecube", "texture1darray", "texture2darray", "texture2dmsarray", "texturecubearray", "raw_buffer", "structured_buffer" };
	static readonly string[] ReturnTypes = { "", "unorm", "snorm", "sint", "uint", "float", "mixed", "double", "continued", "unused" };
	static readonly string[] Interpolation = { "", "constant", "linear", "linear centroid", "linear noperspective", "linear noperspective centroid", "linear sample", "linear noperspective sample" };
	static readonly string[] SystemValues = { "undefined", "position", "clip_distance", "cull_distance", "rendertarget_array_index", "viewport_array_index", "vertex_id", "primitive_id", "instance_id", "is_front_face", "sampleIndex",
		"finalQuadUeq0EdgeTessFactor", "finalQuadVeq0EdgeTessFactor", "finalQuadUeq1EdgeTessFactor", "finalQuadVeq1EdgeTessFactor", "finalQuadUInsideTessFactor", "finalQuadVInsideTessFactor",
		"finalTriUeq0EdgeTessFactor", "finalTriVeq0EdgeTessFactor", "finalTriWeq0EdgeTessFactor", "finalTriInsideTessFactor", "finalLineDetailTessFactor", "finalLineDensityTessFactor" };
	const string Comp = "xyzw";

	// opcodes whose immediates are integers
	static readonly HashSet<int> IntegerOps = new()
	{
		1, 30, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 45, 46, 59, 60, 76, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87,
		6, 61, 132, 133, 134, 135, 136, 137, 138, 139, 140, 141, 165, 167, 163, 164, 166, 168,
	};

	public static string Listing( Dxbc d )
	{
		var sb = new StringBuilder();
		string stage = d.Program switch { Dxbc.ProgramType.Pixel => "ps", Dxbc.ProgramType.Vertex => "vs", Dxbc.ProgramType.Geometry => "gs", Dxbc.ProgramType.Hull => "hs", Dxbc.ProgramType.Domain => "ds", _ => "cs" };
		sb.Append( $"{stage}_{d.Major}_{d.Minor}\n" );
		foreach ( var ins in d.Instructions ) { var line = Line( ins ); if ( line is not null ) sb.Append( line ).Append( '\n' ); }
		return sb.ToString();
	}

	public static string Line( Dxbc.Instruction ins )
	{
		int op = ins.Opcode;
		uint tk = ins.Token;
		var ops = ins.Operands;
		var kind = BitwiseOps.Contains( op ) ? ImmKind.Bits : IntegerOps.Contains( op ) ? ImmKind.Int : Typeless.Contains( op ) ? ImmKind.Typeless : ImmKind.Float;
		string O( int i ) => i < ops.Count ? Operand( ops[i], kind ) : "?";
		string All( int from = 0 ) => string.Join( ", ", ops.Skip( from ).Select( o => Operand( o, kind ) ) );

		switch ( op )
		{
			case Dxbc.OpCustomData: return ins.CustomDataClass == 3 ? "dcl_immediateConstantBuffer" : null;
			case 106:
			{
				var flags = new List<string>();
				string[] names = { "refactoringAllowed", "enableDoublePrecisionFloatOps", "forceEarlyDepthStencil", "enableRawAndStructuredBuffers", "skipOptimization", "enableMinimumPrecision", "enable11_1DoubleExtensions", "enable11_1ShaderExtensions" };
				for ( int b = 0; b < names.Length; b++ ) if ( ((tk >> (11 + b)) & 1) != 0 ) flags.Add( names[b] );
				return "dcl_globalFlags " + string.Join( " | ", flags );
			}
			case 89: return $"dcl_constantbuffer {Operand( ops[0], ImmKind.Int ).Replace( "cb", "CB" ).Split( '.' )[0]}, {(((tk >> 11) & 1) != 0 ? "dynamicIndexed" : "immediateIndexed")}";
			case 88:
			{
				int dim = (int)((tk >> 11) & 0x1F);
				string ms = dim is 4 or 9 ? $"({(tk >> 16) & 0x7F})" : "";
				uint rt = ins.Extra.Length > 0 ? ins.Extra[0] : 0;
				return $"dcl_resource_{Dimensions[dim]}{ms} ({Ret( rt )}) {O( 0 )}";
			}
			case 90: return $"dcl_sampler {O( 0 )}, {((tk >> 11) & 0xF) switch { 1 => "mode_comparison", 2 => "mode_mono", _ => "mode_default" }}";
			case 104: return $"dcl_temps {ins.Extra[0]}";
			case 105: return $"dcl_indexableTemp x{ins.Extra[0]}[{ins.Extra[1]}], {ins.Extra[2]}";
			case 98: return $"dcl_input_ps {Interpolation[(tk >> 11) & 0xF]} {O( 0 )}";
			case 99: case 100: return $"{ins.Name} {Interpolation[(tk >> 11) & 0xF]} {O( 0 )}, {Sv( ins.Extra )}";
			case 96: case 97: case 102: case 103: return $"{ins.Name} {O( 0 )}, {Sv( ins.Extra )}";
			case 91: return $"dcl_indexrange {O( 0 )} {ins.Extra[0]}";
			case 94: return $"dcl_maxout {ins.Extra[0]}";
			case 155: return $"dcl_thread_group {ins.Extra[0]}, {ins.Extra[1]}, {ins.Extra[2]}";
			case 161: return $"dcl_resource_raw {O( 0 )}";
			case 162: return $"dcl_resource_structured {O( 0 )}, {ins.Extra[0]}";
			case 157: return $"dcl_uav_raw {O( 0 )}";
			case 158: return $"dcl_uav_structured {O( 0 )}, {ins.Extra[0]}";
			case 156: return $"dcl_uav_typed_{Dimensions[(tk >> 11) & 0x1F]} ({Ret( ins.Extra.Length > 0 ? ins.Extra[0] : 0 )}) {O( 0 )}";
			case 159: return $"dcl_tgsm_raw {O( 0 )}, {ins.Extra[0]}";
			case 160: return $"dcl_tgsm_structured {O( 0 )}, {ins.Extra[0]}, {ins.Extra[1]}";
		}

		var name = new StringBuilder( ins.Name );
		// conditional forms
		if ( op is 3 or 5 or 8 or 13 or 31 or 63 ) name.Append( ins.TestNonZero ? "_nz" : "_z" );
		if ( op == 61 ) { int rt = (int)((tk >> 11) & 3); if ( rt == 1 ) name.Append( "_rcpFloat" ); else if ( rt == 2 ) name.Append( "_uint" ); }
		if ( op == 111 && ((tk >> 11) & 1) != 0 ) name.Append( "_uint" );
		// MS order: _aoffimmi, _indexable, then (offsets), (dimension), (return types)
		if ( ins.SampleOffsets is not null ) name.Append( "_aoffimmi" );
		if ( ins.ResourceDimension >= 0 ) name.Append( "_indexable" );
		if ( ins.SampleOffsets is { } off ) name.Append( $"({off[0]},{off[1]},{off[2]})" );
		if ( ins.ResourceDimension >= 0 )
		{
			name.Append( '(' ).Append( Dimensions[ins.ResourceDimension] );
			if ( ins.ResourceDimension == 12 ) name.Append( ", stride=" ).Append( ins.ResourceStride );
			name.Append( ')' );
		}
		if ( ins.ResourceReturn is { } rr ) name.Append( '(' ).Append( string.Join( ",", rr.Select( r => ReturnTypes[r] ) ) ).Append( ')' );
		if ( ins.Saturate ) name.Append( "_sat" );
		if ( ins.PreciseMask != 0 && op != 31 ) name.Append( " [precise" ).Append( ins.PreciseMask == 0xF ? "" : "(" + Mask( ins.PreciseMask ) + ")" ).Append( ']' );
		return ops.Count == 0 ? name.ToString() : $"{name} {All()}";
	}

	static string Sv( uint[] extra ) => extra.Length > 0 && extra[0] < SystemValues.Length ? SystemValues[extra[0]] : $"sv{(extra.Length > 0 ? extra[0] : 0)}";
	static string Ret( uint token ) => string.Join( ",", Enumerable.Range( 0, 4 ).Select( i => ReturnTypes[Math.Min( (token >> (i * 4)) & 0xF, 9u )] ) );
	static string Mask( int m ) => string.Concat( Enumerable.Range( 0, 4 ).Where( i => ((m >> i) & 1) != 0 ).Select( i => Comp[i] ) );

	public enum ImmKind { Float, Int, Typeless, Bits }
	// mov-like opcodes: no type, so each immediate prints by its bit pattern (MS joins those without spaces)
	static readonly HashSet<int> Typeless = new() { 54, 55, 142, 199, 200, 3, 8, 13, 31, 63 };
	// bitwise opcodes print their immediates in hex
	static readonly HashSet<int> BitwiseOps = new();   // (bitwise ops follow the integer rule: hex above 10000)

	public static string Operand( Dxbc.Operand o, ImmKind kind )
	{
		string body;
		if ( o.Type == Dxbc.OperandType.Immediate32 )
			body = "l(" + string.Join( kind == ImmKind.Typeless ? "," : ", ", o.Values.Select( v => Immediate( v, kind ) ) ) + ")";
		else
		{
			string reg = o.Type switch
			{
				Dxbc.OperandType.Temp => "r", Dxbc.OperandType.Input => "v", Dxbc.OperandType.Output => "o", Dxbc.OperandType.IndexableTemp => "x",
				Dxbc.OperandType.Sampler => "s", Dxbc.OperandType.Resource => "t", Dxbc.OperandType.ConstantBuffer => "cb", Dxbc.OperandType.ImmediateConstantBuffer => "icb",
				Dxbc.OperandType.Label => "l", Dxbc.OperandType.InputPrimitiveId => "vPrim", Dxbc.OperandType.OutputDepth => "oDepth", Dxbc.OperandType.Null => "null",
				Dxbc.OperandType.OutputCoverageMask => "oMask", Dxbc.OperandType.Stream => "m", Dxbc.OperandType.UnorderedAccessView => "u", Dxbc.OperandType.ThreadGroupSharedMemory => "g",
				Dxbc.OperandType.InputThreadId => "vThreadID", Dxbc.OperandType.InputThreadGroupId => "vThreadGroupID", Dxbc.OperandType.InputThreadIdInGroup => "vThreadIDInGroup",
				Dxbc.OperandType.InputCoverageMask => "vCoverage", Dxbc.OperandType.InputThreadIdInGroupFlattened => "vThreadIDInGroupFlattened", Dxbc.OperandType.InputGsInstanceId => "vGSInstanceID",
				Dxbc.OperandType.OutputDepthGreaterEqual => "oDepthGE", Dxbc.OperandType.OutputDepthLessEqual => "oDepthLE", Dxbc.OperandType.InputDomainPoint => "vDomain",
				Dxbc.OperandType.OutputControlPointId => "vOutputControlPointID", Dxbc.OperandType.InputForkInstanceId => "vForkInstanceID", Dxbc.OperandType.InputJoinInstanceId => "vJoinInstanceID",
				Dxbc.OperandType.InputControlPoint => "vicp", Dxbc.OperandType.OutputControlPoint => "vocp", Dxbc.OperandType.InputPatchConstant => "vpc", Dxbc.OperandType.OutputStencilRef => "oStencilRef",
				Dxbc.OperandType.InnerCoverage => "vInnerCoverage",
				_ => $"?{(int)o.Type}",
			};
			var sb = new StringBuilder( reg );
			for ( int i = 0; i < o.Indices.Count; i++ )
			{
				var (imm, rel) = o.Indices[i];
				// the first index of a plain register is its number; the rest (and icb's) are bracketed
				bool bracket = i > 0 || o.Type is Dxbc.OperandType.ImmediateConstantBuffer || rel is not null;
				if ( !bracket ) { sb.Append( imm ); continue; }
				sb.Append( '[' );
				if ( rel is not null ) sb.Append( Operand( rel, ImmKind.Int ) ).Append( " + " ).Append( imm );
				else sb.Append( imm );
				sb.Append( ']' );
			}
			body = sb.ToString();
			if ( o.Components == 4 )
			{
				body += o.SelectionMode switch
				{
					0 => o.Mask == 0 ? "" : "." + Mask( o.Mask ),
					1 => "." + string.Concat( o.Swizzle.Select( s => Comp[s] ) ),
					_ => "." + Comp[o.Swizzle[0]],
				};
			}
		}
		return o.Modifier switch { 1 => "-" + body, 2 => "|" + body + "|", 3 => "-|" + body + "|", _ => body };
	}

	public static string Immediate( uint bits, ImmKind kind )
	{
		var inv = CultureInfo.InvariantCulture;
		int i = (int)bits;
		// integers: decimal when small, else 8-digit hex; bitwise ops always hex (0 stays "0")
		string Int() => bits == 0 ? "0" : kind == ImmKind.Bits || i > 10000 || i < -10000 ? $"0x{bits:x8}" : i.ToString( inv );
		if ( kind is ImmKind.Int or ImmKind.Bits ) return Int();
		uint exp = (bits >> 23) & 0xFF;
		// untyped: zero/denormal and inf/nan bit patterns read as integers, except -0
		if ( kind == ImmKind.Typeless && bits != 0x80000000 && (exp == 0 || exp == 0xFF) ) return Int();
		float f = BitConverter.Int32BitsToSingle( i );
		if ( float.IsPositiveInfinity( f ) ) return "1.#INF00";
		if ( float.IsNegativeInfinity( f ) ) return "-1.#INF00";
		if ( float.IsNaN( f ) ) return (bits >> 31) != 0 ? "-1.#QNAN0" : "1.#QNAN0";
		return f.ToString( "F6", inv );
	}
}
