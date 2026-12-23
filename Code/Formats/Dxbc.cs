using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Frostbite3.Formats;

/// <summary>
/// A compiled D3D shader (DXBC container): its chunks, resource definitions (RDEF), input/output signatures and the
/// Shader Model 4/5 token stream (SHDR/SHEX) decoded into instructions. Written from the public token format
/// (d3d11TokenizedProgramFormat.hpp); verified against Microsoft's own disassembler (D3DDisassemble) in the probe.
/// First stage of the player-side shader port: bytecode -> instructions -> HLSL -> Slang.
/// </summary>
public sealed class Dxbc
{
	public enum ProgramType { Pixel = 0, Vertex = 1, Geometry = 2, Hull = 3, Domain = 4, Compute = 5 }

	public ProgramType Program;
	public int Major, Minor;
	public readonly Dictionary<string, byte[]> Chunks = new();
	public Rdef Resources;
	public List<SignatureElement> Inputs = new(), Outputs = new(), PatchConstants = new();
	public List<Instruction> Instructions = new();

	public static Dxbc Read( ReadOnlySpan<byte> data )
	{
		if ( data.Length < 32 || data[0] != 'D' || data[1] != 'X' || data[2] != 'B' || data[3] != 'C' ) throw new InvalidDataException( "not a DXBC container" );
		var d = new Dxbc();
		int count = BitConverter.ToInt32( data[28..] );
		for ( int i = 0; i < count; i++ )
		{
			int at = BitConverter.ToInt32( data[(32 + i * 4)..] );
			string fourcc = Encoding.ASCII.GetString( data.Slice( at, 4 ) );
			int size = BitConverter.ToInt32( data[(at + 4)..] );
			d.Chunks[fourcc] = data.Slice( at + 8, size ).ToArray();
		}
		if ( d.Chunks.TryGetValue( "RDEF", out var rdef ) ) d.Resources = Rdef.Read( rdef );
		if ( d.Chunks.TryGetValue( "ISGN", out var i1 ) || d.Chunks.TryGetValue( "ISG1", out i1 ) ) d.Inputs = SignatureElement.Read( i1, false );
		if ( d.Chunks.TryGetValue( "OSGN", out var o1 ) ) d.Outputs = SignatureElement.Read( o1, false );
		else if ( d.Chunks.TryGetValue( "OSG5", out o1 ) ) d.Outputs = SignatureElement.Read( o1, true );
		if ( d.Chunks.TryGetValue( "PCSG", out var p1 ) ) d.PatchConstants = SignatureElement.Read( p1, false );
		if ( d.Chunks.TryGetValue( "SHEX", out var code ) || d.Chunks.TryGetValue( "SHDR", out code ) ) d.Decode( code );
		return d;
	}

	void Decode( byte[] code )
	{
		var t = new uint[code.Length / 4];
		Buffer.BlockCopy( code, 0, t, 0, t.Length * 4 );
		Minor = (int)(t[0] & 0xF); Major = (int)((t[0] >> 4) & 0xF); Program = (ProgramType)(t[0] >> 16);
		int length = (int)Math.Min( t[1], (uint)t.Length );
		int at = 2;
		while ( at < length )
		{
			var ins = Instruction.Decode( t, at, length );
			Instructions.Add( ins );
			at += Math.Max( ins.Length, 1 );
		}
	}

	// ---------------------------------------------------------------- signatures

	public sealed class SignatureElement
	{
		public string SemanticName;
		public uint SemanticIndex, SystemValue, ComponentType, Register, Stream;
		public byte Mask, ReadWriteMask;

		public static List<SignatureElement> Read( byte[] c, bool withStream )
		{
			var list = new List<SignatureElement>();
			int count = BitConverter.ToInt32( c, 0 );
			int stride = withStream ? 28 : 24;
			for ( int i = 0; i < count; i++ )
			{
				int at = 8 + i * stride;
				var e = new SignatureElement();
				if ( withStream ) { e.Stream = BitConverter.ToUInt32( c, at ); at += 4; }
				e.SemanticName = CString( c, BitConverter.ToInt32( c, at ) );
				e.SemanticIndex = BitConverter.ToUInt32( c, at + 4 );
				e.SystemValue = BitConverter.ToUInt32( c, at + 8 );
				e.ComponentType = BitConverter.ToUInt32( c, at + 12 );
				e.Register = BitConverter.ToUInt32( c, at + 16 );
				e.Mask = c[at + 20];
				e.ReadWriteMask = c[at + 21];
				list.Add( e );
			}
			return list;
		}
	}

	// ---------------------------------------------------------------- resource definitions

	public sealed class Rdef
	{
		public List<Binding> Bindings = new();
		public List<ConstantBuffer> ConstantBuffers = new();
		public string Creator;

		public sealed class Binding { public string Name; public uint Type, ReturnType, Dimension, Samples, BindPoint, BindCount, Flags; }
		public sealed class ConstantBuffer { public string Name; public uint Size, Flags, Type; public List<Variable> Variables = new(); }
		public sealed class Variable { public string Name; public uint Offset, Size, Flags; public VarType Type; }
		public sealed class VarType
		{
			public ushort Class, Type, Rows, Columns, Elements;
			public string Name;
			public List<(string Name, uint Offset, VarType Type)> Members = new();
		}

		public static Rdef Read( byte[] c )
		{
			var r = new Rdef();
			uint cbCount = U( c, 0 ), cbAt = U( c, 4 ), bindCount = U( c, 8 ), bindAt = U( c, 12 );
			uint target = U( c, 16 );
			bool sm5 = ((target >> 8) & 0xFF) >= 5;    // target: minor byte, major byte, program type
			r.Creator = CString( c, (int)U( c, 24 ) );
			for ( int i = 0; i < bindCount; i++ )
			{
				int at = (int)bindAt + i * 32;
				r.Bindings.Add( new Binding
				{
					Name = CString( c, (int)U( c, at ) ), Type = U( c, at + 4 ), ReturnType = U( c, at + 8 ), Dimension = U( c, at + 12 ),
					Samples = U( c, at + 16 ), BindPoint = U( c, at + 20 ), BindCount = U( c, at + 24 ), Flags = U( c, at + 28 ),
				} );
			}
			for ( int i = 0; i < cbCount; i++ )
			{
				int at = (int)cbAt + i * 24;
				var cb = new ConstantBuffer { Name = CString( c, (int)U( c, at ) ), Size = U( c, at + 12 ), Flags = U( c, at + 16 ), Type = U( c, at + 20 ) };
				uint varCount = U( c, at + 4 ), varAt = U( c, at + 8 );
				int varStride = sm5 ? 40 : 24;
				for ( int v = 0; v < varCount; v++ )
				{
					int va = (int)varAt + v * varStride;
					cb.Variables.Add( new Variable { Name = CString( c, (int)U( c, va ) ), Offset = U( c, va + 4 ), Size = U( c, va + 8 ), Flags = U( c, va + 12 ), Type = ReadType( c, (int)U( c, va + 16 ), sm5 ) } );
				}
				r.ConstantBuffers.Add( cb );
			}
			return r;
		}

		static VarType ReadType( byte[] c, int at, bool sm5 )
		{
			var t = new VarType
			{
				Class = BitConverter.ToUInt16( c, at ), Type = BitConverter.ToUInt16( c, at + 2 ), Rows = BitConverter.ToUInt16( c, at + 4 ),
				Columns = BitConverter.ToUInt16( c, at + 6 ), Elements = BitConverter.ToUInt16( c, at + 8 ),
			};
			int members = BitConverter.ToUInt16( c, at + 10 ), membersAt = (int)U( c, at + 12 );
			if ( sm5 && at + 36 <= c.Length ) { uint nameAt = U( c, at + 32 ); if ( nameAt != 0 ) t.Name = CString( c, (int)nameAt ); }
			for ( int m = 0; m < members; m++ )
			{
				int ma = membersAt + m * 12;
				t.Members.Add( (CString( c, (int)U( c, ma ) ), U( c, ma + 8 ), ReadType( c, (int)U( c, ma + 4 ), sm5 )) );
			}
			return t;
		}
	}

	static uint U( byte[] c, int at ) => BitConverter.ToUInt32( c, at );
	static string CString( byte[] c, int at )
	{
		if ( at <= 0 || at >= c.Length ) return "";
		int end = at; while ( end < c.Length && c[end] != 0 ) end++;
		return Encoding.ASCII.GetString( c, at, end - at );
	}

	// ---------------------------------------------------------------- instructions

	public enum OperandType
	{
		Temp = 0, Input = 1, Output = 2, IndexableTemp = 3, Immediate32 = 4, Immediate64 = 5, Sampler = 6, Resource = 7,
		ConstantBuffer = 8, ImmediateConstantBuffer = 9, Label = 10, InputPrimitiveId = 11, OutputDepth = 12, Null = 13,
		Rasterizer = 14, OutputCoverageMask = 15, Stream = 16, FunctionBody = 17, FunctionTable = 18, Interface = 19,
		FunctionInput = 20, FunctionOutput = 21, OutputControlPointId = 22, InputForkInstanceId = 23, InputJoinInstanceId = 24,
		InputControlPoint = 25, OutputControlPoint = 26, InputPatchConstant = 27, InputDomainPoint = 28, ThisPointer = 29,
		UnorderedAccessView = 30, ThreadGroupSharedMemory = 31, InputThreadId = 32, InputThreadGroupId = 33,
		InputThreadIdInGroup = 34, InputCoverageMask = 35, InputThreadIdInGroupFlattened = 36, InputGsInstanceId = 37,
		OutputDepthGreaterEqual = 38, OutputDepthLessEqual = 39, CycleCounter = 40, OutputStencilRef = 41,
		InnerCoverage = 42,
	}

	public sealed class Operand
	{
		public OperandType Type;
		public int Components;          // 0, 1, 4 (N treated as 4)
		public int SelectionMode;       // 0 mask, 1 swizzle, 2 select1
		public int Mask = 0xF;          // write mask
		public int[] Swizzle = { 0, 1, 2, 3 };
		public int Modifier;            // 1 neg, 2 abs, 3 abs+neg
		public int MinPrecision;
		public bool NonUniform;
		public readonly List<(long Immediate, Operand Relative)> Indices = new();
		public uint[] Values;           // immediates (raw bits)
	}

	public sealed class Instruction
	{
		public int Opcode;
		public uint Token;              // the opcode token, for opcode-specific control bits
		public int Length;              // in dwords
		public bool Extended;
		public bool Saturate => ((Token >> 13) & 1) != 0;
		public bool TestNonZero => ((Token >> 18) & 1) != 0;
		public int PreciseMask => (int)((Token >> 19) & 0xF);
		public int[] SampleOffsets;     // aoffimmi u, v, w
		public int ResourceDimension = -1;  // from an extended token
		public int[] ResourceReturn;        // from an extended token (4 types)
		public int ResourceStride;
		public readonly List<Operand> Operands = new();
		public uint[] Extra = Array.Empty<uint>();   // trailing dwords of declarations
		public uint[] CustomData;                    // customdata payload (immediate constant buffer etc.)
		public int CustomDataClass;

		public string Name => Opcode < Names.Length ? Names[Opcode] : $"op{Opcode}";

		public static Instruction Decode( uint[] t, int at, int end )
		{
			uint token = t[at];
			var ins = new Instruction { Opcode = (int)(token & 0x7FF), Token = token };
			if ( ins.Opcode == OpCustomData )
			{
				ins.CustomDataClass = (int)(token >> 11);
				ins.Length = (int)t[at + 1];
				ins.CustomData = t.AsSpan( at + 2, Math.Max( 0, ins.Length - 2 ) ).ToArray();
				return ins;
			}
			ins.Length = (int)((token >> 24) & 0x7F);
			int stop = Math.Min( at + ins.Length, end );
			int p = at + 1;
			bool extended = (token & 0x80000000) != 0;
			ins.Extended = extended;
			while ( extended && p < stop )
			{
				uint ext = t[p++];
				extended = (ext & 0x80000000) != 0;
				switch ( ext & 0x3F )
				{
					case 1: ins.SampleOffsets = new[] { Signed4( ext >> 9 ), Signed4( ext >> 13 ), Signed4( ext >> 17 ) }; break;
					case 2: ins.ResourceDimension = (int)((ext >> 6) & 0x1F); ins.ResourceStride = (int)((ext >> 11) & 0xFFF); break;
					case 3: ins.ResourceReturn = new[] { (int)((ext >> 6) & 0xF), (int)((ext >> 10) & 0xF), (int)((ext >> 14) & 0xF), (int)((ext >> 18) & 0xF) }; break;
				}
			}

			// Ordinary instructions are all operands (each self-describing); declarations have a fixed count followed
			// by raw dwords. interface_call (fcall) has its function index dword first.
			if ( ins.Opcode == 120 && p < stop ) ins.Extra = new[] { t[p++] };
			int operandCount = DeclarationOperands( ins.Opcode );
			for ( int i = 0; (operandCount < 0 || i < operandCount) && p < stop; i++ )
				ins.Operands.Add( ReadOperand( t, ref p ) );
			if ( ins.Opcode == 120 ) { if ( p < stop ) throw new InvalidDataException( "fcall trailing data" ); return ins; }
			if ( p < stop ) ins.Extra = t.AsSpan( p, stop - p ).ToArray();
			return ins;
		}

		static int Signed4( uint v ) { int x = (int)(v & 0xF); return x >= 8 ? x - 16 : x; }

		static Operand ReadOperand( uint[] t, ref int p )
		{
			uint token = t[p++];
			var o = new Operand { Type = (OperandType)((token >> 12) & 0xFF) };
			int comps = (int)(token & 3);
			o.Components = comps switch { 0 => 0, 1 => 1, _ => 4 };
			if ( comps == 2 )
			{
				o.SelectionMode = (int)((token >> 2) & 3);
				switch ( o.SelectionMode )
				{
					case 0: o.Mask = (int)((token >> 4) & 0xF); break;
					case 1: o.Swizzle = new[] { (int)((token >> 4) & 3), (int)((token >> 6) & 3), (int)((token >> 8) & 3), (int)((token >> 10) & 3) }; break;
					case 2: int c = (int)((token >> 4) & 3); o.Swizzle = new[] { c, c, c, c }; break;
				}
			}
			bool extended = (token & 0x80000000) != 0;
			while ( extended )
			{
				uint ext = t[p++];
				extended = (ext & 0x80000000) != 0;
				if ( (ext & 0x3F) == 1 ) { o.Modifier = (int)((ext >> 6) & 0xFF); o.MinPrecision = (int)((ext >> 14) & 7); o.NonUniform = ((ext >> 17) & 1) != 0; }
			}
			if ( o.Type == OperandType.Immediate32 || o.Type == OperandType.Immediate64 )
			{
				int words = (o.Components == 4 ? 4 : 1) * (o.Type == OperandType.Immediate64 ? 2 : 1);
				o.Values = t.AsSpan( p, words ).ToArray();
				p += words;
				return o;
			}
			int dims = (int)((token >> 20) & 3);
			for ( int d = 0; d < dims; d++ )
			{
				int rep = (int)((token >> (22 + d * 3)) & 7);
				long imm = 0; Operand rel = null;
				switch ( rep )
				{
					case 0: imm = t[p++]; break;
					case 1: imm = (long)(((ulong)t[p] << 32) | t[p + 1]); p += 2; break;
					case 2: rel = ReadOperand( t, ref p ); break;
					case 3: imm = t[p++]; rel = ReadOperand( t, ref p ); break;
					case 4: imm = (long)(((ulong)t[p] << 32) | t[p + 1]); p += 2; rel = ReadOperand( t, ref p ); break;
				}
				o.Indices.Add( (imm, rel) );
			}
			return o;
		}
	}

	public const int OpCustomData = 53;

	/// <summary>Operands of a declaration (the rest of it is raw dwords); -1 for an ordinary instruction (all operands).</summary>
	static int DeclarationOperands( int op ) => op switch
	{
		88 or 89 or 90 or 91 or (>= 95 and <= 103) or 143 or (>= 156 and <= 162) => 1,
		92 or 93 or 94 or 104 or 105 or 106 or (>= 113 and <= 116) or (>= 144 and <= 155) or 206 => 0,
		_ => -1,
	};

	public static readonly string[] Names =
	{
		"add", "and", "break", "breakc", "call", "callc", "case", "continue", "continuec", "cut",                       // 0
		"default", "deriv_rtx", "deriv_rty", "discard", "div", "dp2", "dp3", "dp4", "else", "emit",                   // 10
		"emit_then_cut", "endif", "endloop", "endswitch", "eq", "exp", "frc", "ftoi", "ftou", "ge",                   // 20
		"iadd", "if", "ieq", "ige", "ilt", "imad", "imax", "imin", "imul", "ine",                                     // 30
		"ineg", "ishl", "ishr", "itof", "label", "ld", "ld_ms", "log", "loop", "lt",                                  // 40
		"mad", "min", "max", "customdata", "mov", "movc", "mul", "ne", "nop", "not",                                  // 50
		"or", "resinfo", "ret", "retc", "round_ne", "round_ni", "round_pi", "round_z", "rsq", "sample",               // 60
		"sample_c", "sample_c_lz", "sample_l", "sample_d", "sample_b", "sqrt", "switch", "sincos", "udiv", "ult",     // 70
		"uge", "umul", "umad", "umax", "umin", "ushr", "utof", "xor", "dcl_resource", "dcl_constantbuffer",           // 80
		"dcl_sampler", "dcl_indexrange", "dcl_outputtopology", "dcl_inputprimitive", "dcl_maxout", "dcl_input",       // 90
		"dcl_input_sgv", "dcl_input_siv", "dcl_input_ps", "dcl_input_ps_sgv",                                        // 96
		"dcl_input_ps_siv", "dcl_output", "dcl_output_sgv", "dcl_output_siv", "dcl_temps", "dcl_indexableTemp",       // 100
		"dcl_globalFlags", "reserved0", "lod", "gather4", "sample_pos", "sample_info", "reserved1", "hs_decls",       // 106
		"hs_control_point_phase", "hs_fork_phase", "hs_join_phase", "emit_stream", "cut_stream", "emit_then_cut_stream", // 114
		"fcall", "bufinfo", "deriv_rtx_coarse", "deriv_rtx_fine", "deriv_rty_coarse", "deriv_rty_fine",             // 120
		"gather4_c", "gather4_po", "gather4_po_c", "rcp", "f32tof16", "f16tof32", "uaddc", "usubb", "countbits",     // 126
		"firstbit_hi", "firstbit_lo", "firstbit_shi", "ubfe", "ibfe", "bfi", "bfrev", "swapc", "dcl_stream",          // 135
		"dcl_function_body", "dcl_function_table", "dcl_interface", "dcl_input_control_point_count",                 // 144
		"dcl_output_control_point_count", "dcl_tessellator_domain", "dcl_tessellator_partitioning",                  // 148
		"dcl_tessellator_output_primitive", "dcl_hs_max_tessfactor", "dcl_hs_fork_phase_instance_count",            // 151
		"dcl_hs_join_phase_instance_count", "dcl_thread_group", "dcl_uav_typed", "dcl_uav_raw", "dcl_uav_structured", // 154
		"dcl_tgsm_raw", "dcl_tgsm_structured", "dcl_resource_raw", "dcl_resource_structured", "ld_uav_typed",         // 159
		"store_uav_typed", "ld_raw", "store_raw", "ld_structured", "store_structured", "atomic_and", "atomic_or",    // 164
		"atomic_xor", "atomic_cmp_store", "atomic_iadd", "atomic_imax", "atomic_imin", "atomic_umax", "atomic_umin", // 171
		"imm_atomic_alloc", "imm_atomic_consume", "imm_atomic_iadd", "imm_atomic_and", "imm_atomic_or",              // 178
		"imm_atomic_xor", "imm_atomic_exch", "imm_atomic_cmp_exch", "imm_atomic_imax", "imm_atomic_imin",            // 183
		"imm_atomic_umax", "imm_atomic_umin", "sync", "dadd", "dmax", "dmin", "dmul", "deq", "dge", "dlt", "dne",    // 188
		"dmov", "dmovc", "dtof", "ftod", "eval_snapped", "eval_sample_index", "eval_centroid", "dcl_gsinstances",   // 199
		"abort", "debug_break",                                                                                       // 207
	};
}
