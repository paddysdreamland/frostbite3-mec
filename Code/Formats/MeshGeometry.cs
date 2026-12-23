using System;
using System.Collections.Generic;
using System.IO;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: s&box declares Vector2/3/4 in the global namespace, which C# would
// otherwise pick over a top-level using. The readers stay on System.Numerics so the Probe can run them.
using System.Numerics;

/// <summary>Names and sizes of Frostbite vertex usages and formats (Frosty's VertexElementUsage/Format).</summary>
public static class VertexFormats
{
	public const byte Pos = 0x01, BoneIndices = 0x02, BoneIndices2 = 0x03, BoneWeights = 0x04, BoneWeights2 = 0x05,
		Normal = 0x06, Tangent = 0x07, Binormal = 0x08, BinormalSign = 0x09, Color0 = 0x1E, Color1 = 0x1F,
		TexCoord0 = 0x21, TexCoord7 = 0x28, RadiosityTexCoord = 0x2A, SubMaterialIndex = 0x33, TangentSpace = 0x34;

	public const byte Float = 0x01, Float2 = 0x02, Float3 = 0x03, Float4 = 0x04, Half = 0x05, Half2 = 0x06, Half3 = 0x07,
		Half4 = 0x08, Byte4 = 0x0A, Byte4N = 0x0B, UByte4 = 0x0C, UByte4N = 0x0D, Short2N = 0x13, Short4N = 0x15,
		UShort2N = 0x18, UShort4N = 0x19, Int = 0x1A, UInt = 0x20, UByteN = 0x32;

	public static int Size( byte format ) => format switch
	{
		0x00 => 0,
		0x01 => 4, 0x02 => 8, 0x03 => 12, 0x04 => 16,
		0x05 => 2, 0x06 => 4, 0x07 => 6, 0x08 => 8,
		0x32 => 1,
		0x0A or 0x0B or 0x0C or 0x0D => 4,
		0x0E => 2, 0x0F => 4, 0x10 => 6, 0x11 => 8,
		0x12 => 2, 0x13 => 4, 0x14 => 6, 0x15 => 8,
		0x16 => 4, 0x17 => 8, 0x18 => 4, 0x19 => 8,
		0x1A => 4, 0x1B => 8, 0x33 => 12, 0x1C => 16, 0x1D => 4, 0x1E => 8, 0x1F => 16,
		0x20 => 4, 0x21 => 8, 0x34 => 12, 0x22 => 16, 0x23 => 4, 0x24 => 8, 0x25 => 16,
		>= 0x26 and <= 0x31 => 4,
		_ => 0,
	};

	public static string UsageName( byte u ) => u switch
	{
		0x01 => "Pos", 0x02 => "BoneIndices", 0x03 => "BoneIndices2", 0x04 => "BoneWeights", 0x05 => "BoneWeights2",
		0x06 => "Normal", 0x07 => "Tangent", 0x08 => "Binormal", 0x09 => "BinormalSign", 0x1E => "Color0", 0x1F => "Color1",
		>= 0x21 and <= 0x28 => $"TexCoord{u - 0x21}", 0x29 => "DisplacementMapTexCoord", 0x2A => "RadiosityTexCoord",
		0x2B => "VisInfo", 0x33 => "SubMaterialIndex", 0x34 => "TangentSpace", 0x65 => "BlendWeights", 0x64 => "RegionIds",
		_ => $"0x{u:X2}",
	};

	public static string FormatName( byte f ) => f switch
	{
		0x01 => "Float", 0x02 => "Float2", 0x03 => "Float3", 0x04 => "Float4", 0x05 => "Half", 0x06 => "Half2", 0x07 => "Half3",
		0x08 => "Half4", 0x0A => "Byte4", 0x0B => "Byte4N", 0x0C => "UByte4", 0x0D => "UByte4N", 0x13 => "Short2N",
		0x15 => "Short4N", 0x18 => "UShort2N", 0x19 => "UShort4N", 0x1A => "Int", 0x20 => "UInt", 0x32 => "UByteN",
		_ => $"0x{f:X2}",
	};
}

/// <summary>One section's decoded vertices and triangles, in Frostbite space (metres, Y up).</summary>
public class SectionGeometry
{
	public MeshSetSection Section;
	public Vector3[] Positions;
	public Vector3[] Normals;
	public Vector4[] Tangents;   // xyz + bitangent sign
	public Vector2[][] TexCoords = new Vector2[8][];
	public Vector2[] RadiosityUv;  // where a vertex sits in its object's lightmap rectangle, 0..1 (Enlighten), if present
	public uint[] Colors;        // Color0 RGBA8, if present
	public byte[] SubMaterial;    // SubMaterialIndex (array shaders: indexes the material's slice tables), if present
	public byte[][] BoneIndices; // 4 (or 8) per vertex, section-local (index into Section.BoneList)
	public float[][] BoneWeights;
	public int[] Indices;        // section-relative
	public readonly List<string> Skipped = new();
}

public static class MeshGeometry
{
	/// <summary>
	/// Decode one section from its LOD's buffer (chunk or inline data). Each stream is stored as a
	/// contiguous block of VertexCount * stride starting at the section's vertex offset; the index
	/// buffer follows the whole vertex buffer.
	/// </summary>
	public static SectionGeometry Decode( MeshSetLod lod, MeshSetSection s, byte[] buffer )
	{
		int n = (int)s.VertexCount;
		var g = new SectionGeometry { Section = s, Positions = new Vector3[n] };
		var binormalSign = (float[])null;
		var binormals = (Vector3[])null;

		int streamBase = (int)s.VertexOffset;
		for ( int stream = 0; stream < s.StreamStrides.Length; stream++ )
		{
			int stride = s.StreamStrides[stream];
			if ( stride == 0 ) continue;

			foreach ( var e in s.Elements )
			{
				if ( e.Usage == 0 || e.Stream != stream ) continue;
				for ( int v = 0; v < n; v++ )
				{
					int p = streamBase + v * stride + e.Offset;
					switch ( e.Usage )
					{
						case VertexFormats.Pos:
							var pv = Read( buffer, p, e.Format );
							g.Positions[v] = new Vector3( pv.X, pv.Y, pv.Z );
							break;

						case VertexFormats.Normal:
							(g.Normals ??= new Vector3[n])[v] = Xyz( Read( buffer, p, e.Format ) );
							break;

						case VertexFormats.Tangent:
							{
								var t = Read( buffer, p, e.Format );
								(g.Tangents ??= new Vector4[n])[v] = new Vector4( -t.X, -t.Y, -t.Z, 1 );
								break;
							}

						case VertexFormats.Binormal:
							(binormals ??= new Vector3[n])[v] = Xyz( Read( buffer, p, e.Format ) );
							break;

						case VertexFormats.BinormalSign:
							{
								var t = Read( buffer, p, e.Format );
								if ( e.Format is VertexFormats.Half4 or VertexFormats.Float4 )
								{
									(g.Tangents ??= new Vector4[n])[v] = new Vector4( -t.X, -t.Y, -t.Z, 1 );
									(binormalSign ??= new float[n])[v] = t.W;
								}
								else (binormalSign ??= new float[n])[v] = t.X;
								break;
							}

						case >= VertexFormats.TexCoord0 and <= VertexFormats.TexCoord7:
							{
								var t = Read( buffer, p, e.Format ); int set = e.Usage - VertexFormats.TexCoord0;
								(g.TexCoords[set] ??= new Vector2[n])[v] = new Vector2( t.X, t.Y );
								// a four-wide texcoord packs the next set in .zw (the hair's TEXCOORD0: its vertex shader hands .zw on as the
								// opacity map's UV; 2026-12-21, the hair drew as solid cards), unless that set has an element of its own
								if ( e.Format is VertexFormats.Half4 or VertexFormats.Float4 && set < 7 && !s.Elements.Any( x => x.Usage == e.Usage + 1 ) )
									(g.TexCoords[set + 1] ??= new Vector2[n])[v] = new Vector2( t.Z, t.W );
								break;
							}

						case VertexFormats.RadiosityTexCoord:
							{
								var t = Read( buffer, p, e.Format );
								(g.RadiosityUv ??= new Vector2[n])[v] = new Vector2( t.X, t.Y );
								break;
							}

						case VertexFormats.SubMaterialIndex:
							(g.SubMaterial ??= new byte[n])[v] = e.Format is VertexFormats.UByte4 or VertexFormats.UByteN or VertexFormats.UInt or VertexFormats.Int
								? buffer[p] : (byte)Math.Clamp( (int)MathF.Round( Read( buffer, p, e.Format ).X ), 0, 255 );
							break;

						case VertexFormats.Color0:
							(g.Colors ??= new uint[n])[v] = BitConverter.ToUInt32( buffer, p );
							break;

						case VertexFormats.BoneIndices:
						case VertexFormats.BoneIndices2:
							{
								g.BoneIndices ??= new byte[n][];
								var idx = new byte[] { buffer[p], buffer[p + 1], buffer[p + 2], buffer[p + 3] };
								g.BoneIndices[v] = e.Usage == VertexFormats.BoneIndices ? idx : Concat( g.BoneIndices[v], idx );
								break;
							}

						case VertexFormats.BoneWeights:
						case VertexFormats.BoneWeights2:
							{
								g.BoneWeights ??= new float[n][];
								var w = Read( buffer, p, e.Format );
								var wa = new[] { w.X, w.Y, w.Z, w.W };
								g.BoneWeights[v] = e.Usage == VertexFormats.BoneWeights ? wa : Concat( g.BoneWeights[v], wa );
								break;
							}

						default:
							if ( v == 0 ) g.Skipped.Add( e.ToString() );
							break;
					}
				}
			}
			streamBase += stride * n;
		}

		// Bitangent sign: from the packed sign, or from an explicit binormal.
		if ( g.Tangents is not null && g.Normals is not null )
		{
			for ( int v = 0; v < n; v++ )
			{
				float sign = 1;
				if ( binormalSign is not null ) sign = binormalSign[v] < 0 ? -1 : 1;
				else if ( binormals is not null )
				{
					var t = g.Tangents[v];
					sign = Vector3.Dot( Vector3.Cross( g.Normals[v], new Vector3( t.X, t.Y, t.Z ) ), binormals[v] ) < 0 ? -1 : 1;
				}
				g.Tangents[v].W = sign;
			}
		}

		// Indices: 16- or 32-bit, chosen by the LOD's index format.
		int indexSize = IndexSize( lod );
		int count = (int)s.PrimitiveCount * 3;
		g.Indices = new int[count];
		int ip = (int)lod.VertexBufferSize + (int)s.StartIndex * indexSize;
		for ( int i = 0; i < count; i++ )
			g.Indices[i] = indexSize == 2 ? BitConverter.ToUInt16( buffer, ip + i * 2 ) : (int)BitConverter.ToUInt32( buffer, ip + i * 4 );

		return g;
	}

	/// <summary>
	/// Index width. The format value is a RenderFormat enum from the game's type system; rather than
	/// hardcode it, infer the width from the buffer: the furthest index any section reads must fit.
	/// </summary>
	public static int IndexSize( MeshSetLod lod )
	{
		long maxIndex = 0;
		foreach ( var s in lod.Sections )
			maxIndex = Math.Max( maxIndex, s.StartIndex + (long)s.PrimitiveCount * 3 );
		if ( maxIndex == 0 ) return 2;
		return lod.IndexBufferSize >= maxIndex * 4 ? 4 : 2;
	}

	static T[] Concat<T>( T[] a, T[] b )
	{
		if ( a is null ) return b;
		var r = new T[a.Length + b.Length];
		a.CopyTo( r, 0 );
		b.CopyTo( r, a.Length );
		return r;
	}

	static Vector3 Xyz( Vector4 v ) => new( v.X, v.Y, v.Z );

	static float H( byte[] b, int p ) => (float)BitConverter.UInt16BitsToHalf( BitConverter.ToUInt16( b, p ) );

	/// <summary>Read any supported element format as up to four floats.</summary>
	public static Vector4 Read( byte[] b, int p, byte format )
	{
		switch ( format )
		{
			case VertexFormats.Float: return new Vector4( BitConverter.ToSingle( b, p ), 0, 0, 0 );
			case VertexFormats.Float2: return new Vector4( BitConverter.ToSingle( b, p ), BitConverter.ToSingle( b, p + 4 ), 0, 0 );
			case VertexFormats.Float3: return new Vector4( BitConverter.ToSingle( b, p ), BitConverter.ToSingle( b, p + 4 ), BitConverter.ToSingle( b, p + 8 ), 0 );
			case VertexFormats.Float4: return new Vector4( BitConverter.ToSingle( b, p ), BitConverter.ToSingle( b, p + 4 ), BitConverter.ToSingle( b, p + 8 ), BitConverter.ToSingle( b, p + 12 ) );
			case VertexFormats.Half: return new Vector4( H( b, p ), 0, 0, 0 );
			case VertexFormats.Half2: return new Vector4( H( b, p ), H( b, p + 2 ), 0, 0 );
			case VertexFormats.Half3: return new Vector4( H( b, p ), H( b, p + 2 ), H( b, p + 4 ), 0 );
			case VertexFormats.Half4: return new Vector4( H( b, p ), H( b, p + 2 ), H( b, p + 4 ), H( b, p + 6 ) );
			case VertexFormats.UByte4: return new Vector4( b[p], b[p + 1], b[p + 2], b[p + 3] );
			case VertexFormats.UByte4N: return new Vector4( b[p], b[p + 1], b[p + 2], b[p + 3] ) / 255f;
			case VertexFormats.Byte4N: return new Vector4( (sbyte)b[p], (sbyte)b[p + 1], (sbyte)b[p + 2], (sbyte)b[p + 3] ) / 127f;
			case VertexFormats.Short2N:
				return new Vector4( BitConverter.ToInt16( b, p ) / 32767f, BitConverter.ToInt16( b, p + 2 ) / 32767f, 0, 0 );
			case VertexFormats.Short4N:
				return new Vector4( BitConverter.ToInt16( b, p ) / 32767f, BitConverter.ToInt16( b, p + 2 ) / 32767f, BitConverter.ToInt16( b, p + 4 ) / 32767f, BitConverter.ToInt16( b, p + 6 ) / 32767f );
			case VertexFormats.UShort2N:
				return new Vector4( BitConverter.ToUInt16( b, p ) / 65535f, BitConverter.ToUInt16( b, p + 2 ) / 65535f, 0, 0 );
			case VertexFormats.UShort4N:
				return new Vector4( BitConverter.ToUInt16( b, p ) / 65535f, BitConverter.ToUInt16( b, p + 2 ) / 65535f, BitConverter.ToUInt16( b, p + 4 ) / 65535f, BitConverter.ToUInt16( b, p + 6 ) / 65535f );
			default:
				throw new NotSupportedException( $"vertex format {VertexFormats.FormatName( format )}" );
		}
	}
}
