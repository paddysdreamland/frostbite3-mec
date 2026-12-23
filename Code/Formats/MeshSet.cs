using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: s&box declares Vector2/3/4 in the global namespace, which C# would
// otherwise pick over a top-level using. The readers stay on System.Numerics so the Probe can run them.
using System.Numerics;

public enum MeshType : uint { Rigid = 0, Skinned = 1, Composite = 2 }

public enum MeshSubsetCategory { Opaque = 0, Transparent = 1, TransparentDecal = 2, ZOnly = 3, Shadow = 4 }

public struct VertexElement
{
	public byte Usage, Format, Offset, Stream;
	public override string ToString() => $"{VertexFormats.UsageName( Usage )}:{VertexFormats.FormatName( Format )}@{Stream}+{Offset}";
}

public class MeshSetSection
{
	public int Index;
	public string MaterialName;
	public int MaterialId;
	public int LightmapPart;   // Enlighten: which of the object's lightmap rectangles this section uses
	public uint PrimitiveCount, StartIndex, VertexOffset, VertexCount;
	public byte VertexStride, PrimitiveType, BonesPerVertex;
	public ushort[] BoneList = Array.Empty<ushort>();
	/// <summary>Declaration 0 (Catalyst stores two; the first is the one the exporters read).</summary>
	public VertexElement[] Elements = Array.Empty<VertexElement>();
	public byte[] StreamStrides = new byte[8];
}

public class MeshSetLod
{
	public MeshType Type;
	public uint Flags;
	public int IndexFormat;
	public uint IndexBufferSize, VertexBufferSize;
	public Guid ChunkId;
	public byte[] InlineData;
	public string Name, ShortName;
	public readonly List<MeshSetSection> Sections = new();
	public readonly List<byte>[] Categories = new List<byte>[5];
	/// <summary>A skinned mesh's bones: where each is in its skeleton, and the djb2 hash of its lower-case name (<see cref="Skeletons"/>).</summary>
	public uint[] BoneIndices = Array.Empty<uint>(), BoneHashes = Array.Empty<uint>();

	/// <summary>
	/// The bone in the skeleton that a vertex of a skinned section names, or -1. Usually by its place in the section's list. Crowd
	/// meshes name the bone itself: their lists are the merged pieces' lists end to end, with repeats, and no vertex goes by them
	/// (measured 2026-12-16: 8 to 12 cm from vertex to bone that way, 30 to 48 through the list).
	/// </summary>
	public int BoneOf( MeshSetSection s, int index )
	{
		namesBones ??= Sections.Any( x => x.BoneList.Distinct().Count() < x.BoneList.Length );
		return namesBones.Value ? index : index < s.BoneList.Length ? s.BoneList[index] : -1;
	}
	bool? namesBones;

	public bool IsInCategory( MeshSetSection s, MeshSubsetCategory c ) => Categories[(int)c].Contains( (byte)s.Index );

	/// <summary>Same predicate as Frosty's FBX exporter: has triangles and is drawn opaque, transparent or as a decal.</summary>
	public bool IsRenderable( MeshSetSection s ) => s.PrimitiveCount > 0 &&
		(IsInCategory( s, MeshSubsetCategory.Opaque ) || IsInCategory( s, MeshSubsetCategory.Transparent ) || IsInCategory( s, MeshSubsetCategory.TransparentDecal ));
}

/// <summary>
/// Catalyst's MeshSet resource (res type 0x49B156D4): bounding box, up to six LODs, and per LOD the
/// sections with their vertex declarations. Geometry lives in the LOD's chunk (or inline, after the
/// header, when the chunk id is empty): vertex buffer first, index buffer after it.
/// Layout follows Frosty's MeshSet reader on its MirrorsEdgeCatalyst branches.
/// </summary>
public class MeshSet
{
	public const int MaxLods = 6;

	public Vector3 BoundsMin, BoundsMax;
	public string FullName, Name;
	public MeshType Type;
	public uint Flags;
	public readonly List<MeshSetLod> Lods = new();

	byte[] d;
	int pos;

	long I64() { var v = BitConverter.ToInt64( d, pos ); pos += 8; return v; }
	uint U32() { var v = BitConverter.ToUInt32( d, pos ); pos += 4; return v; }
	int I32() { var v = BitConverter.ToInt32( d, pos ); pos += 4; return v; }
	ushort U16() { var v = BitConverter.ToUInt16( d, pos ); pos += 2; return v; }
	byte U8() => d[pos++];
	Vector3 Vec3() { var v = new Vector3( BitConverter.ToSingle( d, pos ), BitConverter.ToSingle( d, pos + 4 ), BitConverter.ToSingle( d, pos + 8 ) ); pos += 16; return v; }
	void Pad( int a ) { while ( pos % a != 0 ) pos++; }

	string CString( long offset )
	{
		int p = (int)offset, start = p;
		while ( d[p] != 0 ) p++;
		return Encoding.ASCII.GetString( d, start, p - start );
	}

	public static MeshSet Read( byte[] data, byte[] resMeta )
	{
		var m = new MeshSet { d = data };
		m.Parse( resMeta );
		m.d = null;
		return m;
	}

	void Parse( byte[] resMeta )
	{
		BoundsMin = Vec3();
		BoundsMax = Vec3();
		var lodOffsets = new long[MaxLods];
		for ( int i = 0; i < MaxLods; i++ ) lodOffsets[i] = I64();
		I64();
		long fullNameOffset = I64();
		long nameOffset = I64();
		U32(); // name hash
		Type = (MeshType)U32();
		pos += MaxLods * 2 * 2; // lod fade distance factors
		Flags = U32();
		int lodCount = U16();
		U16(); // total section count
		Pad( 16 );

		for ( int i = 0; i < lodCount; i++ )
		{
			pos = (int)lodOffsets[i];
			Lods.Add( ReadLod() );
		}

		FullName = CString( fullNameOffset );
		Name = CString( nameOffset );

		// LODs without a chunk keep their buffers inline; resMeta gives where.
		uint inlineOffset = resMeta is { Length: >= 8 } ? BitConverter.ToUInt32( resMeta, 0 ) : 0;
		uint inlineSize = resMeta is { Length: >= 8 } ? BitConverter.ToUInt32( resMeta, 4 ) : 0;
		if ( inlineOffset != 0 && inlineSize != 0 )
		{
			pos = (int)inlineOffset;
			foreach ( var lod in Lods )
			{
				if ( lod.ChunkId != Guid.Empty ) continue;
				int size = (int)(lod.VertexBufferSize + lod.IndexBufferSize);
				lod.InlineData = d.AsSpan( pos, size ).ToArray();
				pos += size;
				Pad( 16 );
			}
		}
	}

	MeshSetLod ReadLod()
	{
		var lod = new MeshSetLod { Type = (MeshType)U32() };
		U32(); // max instances
		uint sectionCount = U32();
		long sectionOffset = I64();

		for ( int i = 0; i < 5; i++ )
		{
			int count = I32();
			long offset = I64();
			lod.Categories[i] = new List<byte>( d.AsSpan( (int)offset, count ).ToArray() );
		}

		lod.Flags = U32();
		lod.IndexFormat = I32();
		lod.IndexBufferSize = U32();
		lod.VertexBufferSize = U32();
		I32(); // adjacency buffer size
		lod.ChunkId = new Guid( d.AsSpan( pos, 16 ) );
		pos += 16;
		U32(); // inline data offset (unused: resMeta is authoritative)
		I64(); // adjacency buffer offset
		I64(); // shader debug name
		long nameOffset = I64();
		long shortNameOffset = I64();
		U32(); // name hash
		I64();

		uint bonePartCount = U32();
		long boneOffset = 0, hashOffset = 0;
		if ( lod.Type >= MeshType.Skinned )
		{
			boneOffset = I64();
			hashOffset = I64();
			if ( lod.Type == MeshType.Composite ) I64();
		}

		if ( lod.Type == MeshType.Skinned && boneOffset != 0 )
		{
			lod.BoneIndices = new uint[bonePartCount];
			for ( int i = 0; i < bonePartCount; i++ ) lod.BoneIndices[i] = BitConverter.ToUInt32( d, (int)boneOffset + i * 4 );
			if ( hashOffset != 0 )
			{
				lod.BoneHashes = new uint[bonePartCount];
				for ( int i = 0; i < bonePartCount; i++ ) lod.BoneHashes[i] = BitConverter.ToUInt32( d, (int)hashOffset + i * 4 );
			}
		}

		lod.Name = CString( nameOffset );
		lod.ShortName = CString( shortNameOffset );

		pos = (int)sectionOffset;
		for ( int i = 0; i < sectionCount; i++ )
			lod.Sections.Add( ReadSection( i ) );
		return lod;
	}

	/// <summary>Categories list sections by their position within the LOD.</summary>
	MeshSetSection ReadSection( int localIndex )
	{
		var s = new MeshSetSection { Index = localIndex };
		I64(); I64(); // runtime pointers
		long nameOffset = I64();
		s.MaterialId = I32();
		s.LightmapPart = I32(); // which of the object's lightmap rectangles its RadiosityTexCoord spans
		s.PrimitiveCount = U32();
		s.StartIndex = U32();
		s.VertexOffset = U32();
		s.VertexCount = U32();
		s.VertexStride = U8();
		s.PrimitiveType = U8();
		U8(); U8(); // bones per vertex / bone count (superseded below)
		U32(); U32(); U32();
		s.BonesPerVertex = U8();
		int boneCount = U16();
		U8();
		long boneListOffset = I64();

		for ( int decl = 0; decl < 2; decl++ )
		{
			var elements = new VertexElement[16];
			for ( int i = 0; i < 16; i++ )
				elements[i] = new VertexElement { Usage = U8(), Format = U8(), Offset = U8(), Stream = U8() };
			var strides = new byte[8];
			for ( int i = 0; i < 8; i++ ) { strides[i] = U8(); U8(); }
			int elementCount = U8();
			U8(); // stream count
			pos += 2;
			if ( decl == 0 )
			{
				s.Elements = elements[..Math.Min( elementCount, 16 )];
				s.StreamStrides = strides;
			}
		}

		pos += 6 * 4; // texcoord ratios
		pos += 36;    // unknown block

		s.BoneList = new ushort[boneCount];
		for ( int i = 0; i < boneCount; i++ ) s.BoneList[i] = BitConverter.ToUInt16( d, (int)boneListOffset + i * 2 );
		s.MaterialName = CString( nameOffset );
		return s;
	}
}
