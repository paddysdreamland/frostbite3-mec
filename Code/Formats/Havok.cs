using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>An object of a Havok file. This class itself stands for the ones the mount has no use for.</summary>
public class HkObject
{
	public string ClassName;
}

/// <summary>hknpShape, the base of every collision shape.</summary>
public class HkShape : HkObject
{
	public ushort Flags;
	/// <summary>The collision surface is the shape grown outward by this much.</summary>
	public float ConvexRadius;
	/// <summary>Frostbite's: the part it belongs to in the low 16 bits, above them its entry in the resource's material table.</summary>
	public ulong UserData;
}

/// <summary>hknpConvexPolytopeShape: a convex hull.</summary>
public class HkConvexPolytope : HkShape
{
	public Vector4[] Vertices = Array.Empty<Vector4>();
	/// <summary>normal . x + w = 0, one per face.</summary>
	public Vector4[] Planes = Array.Empty<Vector4>();
	/// <summary>Four bytes per face: the second is its number of corners, the last two where they start in <see cref="Indices"/>.</summary>
	public byte[][] Faces = Array.Empty<byte[]>();
	public byte[] Indices = Array.Empty<byte>();
}

/// <summary>hknpCapsuleShape: from A to B, the radius in w. Havok keeps it as a hull as well.</summary>
public class HkCapsule : HkConvexPolytope
{
	public Vector4 A, B;
}

/// <summary>
/// hknpCompressedMeshShape: the skin of an object, for what asks with a ray - footsteps, bullets. Its triangles and
/// quadrilaterals each have a physics material, as an entry of the resource's table.
/// </summary>
public class HkCompressedMesh : HkShape
{
	/// <summary>Three or four corners.</summary>
	public readonly List<(Vector3[] Corners, int Material)> Faces = new();
}

/// <summary>hknpStaticCompoundShape: other shapes, each placed.</summary>
public class HkStaticCompound : HkShape
{
	public readonly List<HkCompoundInstance> Instances = new();
}

/// <summary>hknpShapeInstance.</summary>
public class HkCompoundInstance
{
	/// <summary>Right, up, forward and translation, for points multiplied from the left as Frostbite does.</summary>
	public Vector3 Row0, Row1, Row2, Translation;
	/// <summary>The fourth word of each row, which Havok uses for flags and tags.</summary>
	public uint W0, W1, W2, W3;
	public Vector3 Scale;
	public uint ScaleW;
	public HkObject Shape;

	public Vector3 TransformPoint( Vector3 p ) => p.X * Row0 + p.Y * Row1 + p.Z * Row2 + Translation;

	/// <summary>Negative where the placement mirrors its shape.</summary>
	public float Determinant => Vector3.Dot( Row0, Vector3.Cross( Row1, Row2 ) ) * Scale.X * Scale.Y * Scale.Z;
}

/// <summary>
/// A Havok 2013.3 packfile: 64 bytes of header, a 64-byte entry per section, and the sections - class names, types (empty
/// here) and data. Objects lie in the data section as the engine has them in memory, with their pointers blank; tables say
/// where each one leads. "Local" links go from a field to plain data (arrays, strings), "global" ones from a field to
/// another object, and "virtual" ones name an object's class.
///
/// Frostbite takes the local and the global table out of the file and puts them, one after the other, behind its last
/// packfile. The section entry still has room for both: there it keeps how long the local table is and how long both are.
/// Worked out from the game's files and Havok's published container layout (2026-12-16).
/// </summary>
sealed class HavokPackfile
{
	const uint Magic0 = 0x57E0E057, Magic1 = 0x10C0C010;
	const int HeaderSize = 64, SectionSize = 64, SectionTag = 20;

	readonly byte[] file;
	readonly int data;                                   // where the data section starts; every offset below counts from it
	readonly int localSize, linkSize;                    // of the tables kept outside: local alone, and both
	readonly Dictionary<int, string> classes = new();    // object -> its class
	readonly Dictionary<int, int> links = new();         // field -> what it points to

	/// <summary>Where the file ends in the buffer.</summary>
	public int End { get; }
	/// <summary>Bytes per pointer: the game keeps every file twice, for 32 and for 64 bits.</summary>
	public int PointerSize { get; }
	/// <summary>The object the file is about.</summary>
	public int Root { get; }
	public IEnumerable<string> ClassNames => classes.Values;

	public HavokPackfile( byte[] buffer, int start )
	{
		file = buffer;
		if ( BitConverter.ToUInt32( file, start ) != Magic0 || BitConverter.ToUInt32( file, start + 4 ) != Magic1 )
			throw new InvalidDataException( $"no Havok packfile at 0x{start:X}" );
		PointerSize = file[start + 16];
		int sections = BitConverter.ToInt32( file, start + 20 );
		int rootSection = BitConverter.ToInt32( file, start + 24 );
		Root = BitConverter.ToInt32( file, start + 28 );

		int names = -1, dataEntry = -1;
		int entry = start + HeaderSize + BitConverter.ToUInt16( file, start + 62 );   // some headers carry an extension
		for ( int s = 0; s < sections; s++, entry += SectionSize )
		{
			switch ( Text( entry ) )
			{
				case "__classnames__": names = start + BitConverter.ToInt32( file, entry + SectionTag ); break;
				case "__data__" when s == rootSection: dataEntry = entry + SectionTag; break;
			}
		}
		if ( names < 0 || dataEntry < 0 ) throw new InvalidDataException( "Havok packfile without class names or data" );

		data = start + BitConverter.ToInt32( file, dataEntry );
		linkSize = BitConverter.ToInt32( file, dataEntry + 4 );
		localSize = BitConverter.ToInt32( file, dataEntry + 8 );
		int virtuals = BitConverter.ToInt32( file, dataEntry + 12 ), virtualsEnd = BitConverter.ToInt32( file, dataEntry + 16 );
		End = data + BitConverter.ToInt32( file, dataEntry + 24 );

		// object, section of its class name, where the name stands in that section; filled up with -1
		for ( int at = data + virtuals; at + 12 <= data + virtualsEnd; at += 12 )
			if ( BitConverter.ToInt32( file, at ) is >= 0 and var obj )
				classes[obj] = Text( names + BitConverter.ToInt32( file, at + 8 ) );
	}

	/// <summary>Read the two tables Frostbite keeps outside the file.</summary>
	public void ReadLinks( int at )
	{
		int local = at + localSize, end = at + linkSize;
		for ( ; at + 8 <= local; at += 8 )                       // field, target
			if ( BitConverter.ToInt32( file, at ) is >= 0 and var field ) links[field] = BitConverter.ToInt32( file, at + 4 );
		for ( at = local; at + 12 <= end; at += 12 )             // field, section, target
			if ( BitConverter.ToInt32( file, at ) is >= 0 and var field ) links[field] = BitConverter.ToInt32( file, at + 8 );
	}

	string Text( int at )
	{
		int end = at;
		while ( file[end] is not (0 or 0xFF) ) end++;
		return Encoding.ASCII.GetString( file, at, end - at );
	}

	/// <summary>An object's class, or null where none starts.</summary>
	public string ClassOf( int obj ) => classes.GetValueOrDefault( obj );

	/// <summary>What a pointer field leads to, or -1.</summary>
	public int Follow( int field ) => links.GetValueOrDefault( field, -1 );

	/// <summary>An hkArray: pointer, count, capacity.</summary>
	public (int First, int Count) Array( int field ) => Follow( field ) is >= 0 and var first ? (first, Int( field + PointerSize )) : (0, 0);

	/// <summary>An hkRelArray: count, and the distance from the field to the first element.</summary>
	public (int First, int Count) RelativeArray( int field ) => (field + UShort( field + 2 ), UShort( field ));

	public int Int( int at ) => BitConverter.ToInt32( file, data + at );
	public uint UInt( int at ) => BitConverter.ToUInt32( file, data + at );
	public ushort UShort( int at ) => BitConverter.ToUInt16( file, data + at );
	public ulong ULong( int at ) => BitConverter.ToUInt64( file, data + at );
	public float Float( int at ) => BitConverter.ToSingle( file, data + at );
	public Vector3 Vector3( int at ) => new( Float( at ), Float( at + 4 ), Float( at + 8 ) );
	public Vector4 Vector4( int at ) => new( Float( at ), Float( at + 4 ), Float( at + 8 ), Float( at + 12 ) );
	public byte[] Bytes( int at, int count ) => file.AsSpan( data + at, count ).ToArray();
}

/// <summary>
/// A HavokPhysicsData resource: what Frostbite keeps beside the collision (how many parts, their bounds, their physics
/// materials), then the collision itself as a Havok packfile, once for 32-bit and once for 64-bit machines. The 64-bit one
/// is read, from its root: hkRootLevelContainer, in it Frostbite's HavokPhysicsContainer, in that the shapes.
/// </summary>
public class HavokPhysicsData
{
	public int PartCount;
	public readonly List<Vector3> PartTranslations = new();
	/// <summary>Per part, which entry of <see cref="MaterialTable"/> it has.</summary>
	public readonly List<byte> MaterialIndices = new();
	public readonly List<uint> MaterialTable = new();
	/// <summary>The container's shapes; RigidBodyData's root shape indices count in this list.</summary>
	public readonly List<HkObject> TopLevelShapes = new();
	/// <summary>The class of every object in the file.</summary>
	public string[] ClassNames = System.Array.Empty<string>();

	HavokPackfile hk;
	readonly Dictionary<int, HkObject> read = new();   // shapes share children

	public static HavokPhysicsData Read( byte[] data )
	{
		var h = new HavokPhysicsData();
		h.ReadResource( data );
		h.hk = null; h.read.Clear();
		return h;
	}

	void ReadResource( byte[] d )
	{
		PartCount = BitConverter.ToInt32( d, 0 );
		// five lists, each a count and a 64-bit position in the resource
		(int Count, int At) List( int n ) => (BitConverter.ToInt32( d, 4 + n * 12 ), (int)BitConverter.ToInt64( d, 8 + n * 12 ));
		var (parts, partsAt) = List( 0 );
		for ( int i = 0; i < parts; i++ )
			PartTranslations.Add( new Vector3( BitConverter.ToSingle( d, partsAt + i * 16 ), BitConverter.ToSingle( d, partsAt + i * 16 + 4 ), BitConverter.ToSingle( d, partsAt + i * 16 + 8 ) ) );
		// list 1: the parts' bounds
		var (indices, indicesAt) = List( 2 );
		MaterialIndices.AddRange( d.AsSpan( indicesAt, indices ).ToArray() );
		var (materials, materialsAt) = List( 3 );
		for ( int i = 0; i < materials; i++ ) MaterialTable.Add( BitConverter.ToUInt32( d, materialsAt + i * 4 ) );
		var (last, lastAt) = List( 4 );   // two bytes each, meaning unknown; the collision comes after them

		var narrow = new HavokPackfile( d, (lastAt + last * 2 + 15) & ~15 );
		hk = new HavokPackfile( d, narrow.End );
		if ( hk.PointerSize != 8 ) throw new InvalidDataException( $"second Havok packfile has {hk.PointerSize}-byte pointers" );
		// behind both: how long each one's link tables are, then the tables
		hk.ReadLinks( hk.End + 8 + BitConverter.ToInt32( d, hk.End ) );
		ClassNames = hk.ClassNames.ToArray();

		// the root lists its contents by name, class name and object
		var (variants, variantCount) = hk.Array( hk.Root );
		for ( int i = 0; i < variantCount; i++ )
		{
			int container = hk.Follow( variants + i * 24 + 16 );
			if ( container < 0 || hk.ClassOf( container ) != "HavokPhysicsContainer" ) continue;
			var (shapes, shapeCount) = hk.Array( container + 0x10 );
			for ( int k = 0; k < shapeCount; k++ ) TopLevelShapes.Add( Object( hk.Follow( shapes + k * 8 ) ) );
		}
	}

	HkObject Object( int at )
	{
		if ( at < 0 || hk.ClassOf( at ) is not { } name ) return null;
		if ( read.TryGetValue( at, out var known ) ) return known;
		HkObject o = name switch
		{
			"hknpConvexPolytopeShape" => new HkConvexPolytope(),
			"hknpCapsuleShape" => new HkCapsule { A = hk.Vector4( at + 0x50 ), B = hk.Vector4( at + 0x60 ) },
			"hknpStaticCompoundShape" => new HkStaticCompound(),
			"hknpCompressedMeshShape" => new HkCompressedMesh(),
			_ when name.StartsWith( "hknp" ) && name.EndsWith( "Shape" ) => new HkShape(),
			_ => new HkObject(),
		};
		read[at] = o;
		o.ClassName = name;
		if ( o is HkShape shape )
		{
			shape.Flags = hk.UShort( at + 0x10 );
			shape.ConvexRadius = hk.Float( at + 0x14 );
			shape.UserData = hk.ULong( at + 0x18 );
		}
		if ( o is HkConvexPolytope hull )
		{
			hull.Vertices = Elements( at + 0x30, 16, hk.Vector4 );
			hull.Planes = Elements( at + 0x40, 16, hk.Vector4 );
			hull.Faces = Elements( at + 0x44, 4, x => hk.Bytes( x, 4 ) );
			var (first, count) = hk.RelativeArray( at + 0x48 );
			hull.Indices = hk.Bytes( first, count );
		}
		if ( o is HkCompressedMesh mesh )
			for ( int field = at + 0x20; field < at + 0xA0; field += 8 )
				if ( hk.Follow( field ) is >= 0 and var to && hk.ClassOf( to ) == "hknpCompressedMeshShapeData" ) { ReadMesh( mesh, to ); break; }
		if ( o is HkStaticCompound compound )
		{
			var (first, count) = hk.Array( at + 0x60 );
			for ( int i = 0; i < count; i++ ) compound.Instances.Add( Instance( first + i * 128 ) );
		}
		return o;
	}

	/// <summary>
	/// The mesh is in sections. A corner is one byte: below the section's own number of vertices it is one of those, 11, 11 and
	/// 10 bits from the section's corner; above, one that sections share, 21, 21 and 22 bits across the whole mesh. Materials
	/// come in runs of faces. Worked out from the game's files (2026-11).
	/// </summary>
	void ReadMesh( HkCompressedMesh mesh, int at )
	{
		var low = hk.Vector3( at + 0x20 ); var high = hk.Vector3( at + 0x30 ); var size = high - low;
		var (sections, sectionCount) = hk.Array( at + 0x50 ); var (faces, faceCount) = hk.Array( at + 0x60 ); var (sharedList, sharedListCount) = hk.Array( at + 0x70 );
		var (packed, packedCount) = hk.Array( at + 0x80 ); var (shared, sharedCount) = hk.Array( at + 0x90 ); var (runs, runCount) = hk.Array( at + 0xA0 ); int run = 0;
		for ( int s = 0; s < sectionCount; s++ )
		{
			int section = sections + s * 0x60; var corner = hk.Vector3( section + 0x30 ); var scale = hk.Vector3( section + 0x3C );
			int firstPacked = hk.Int( section + 0x48 ); uint own = hk.UInt( section + 0x4C ), many = hk.UInt( section + 0x50 );
			int ownCount = (int)(own & 0xFF), firstShared = (int)(own >> 8), count = (int)(many & 0xFF), first = (int)(many >> 8);
			var materials = new int[count];
			// the runs stand in the sections' order, each saying where in its section it begins
			for ( int covered = 0; covered < count && run < runCount; run++ )
			{
				int r = runs + run * 4; var b = hk.Bytes( r, 4 ); int length = b[3];
				for ( int i = b[2]; i < b[2] + length && i < count; i++ ) materials[i] = b[0];
				covered += length; if ( length == 0 ) break;
			}
			Vector3? Corner( int i )
			{
				if ( i < ownCount )
				{
					if ( firstPacked + i >= packedCount ) return null;
					uint v = hk.UInt( packed + (firstPacked + i) * 4 );
					return corner + new Vector3( v & 0x7FF, v >> 11 & 0x7FF, v >> 22 ) * scale;
				}
				if ( firstShared + i - ownCount is var at2 && at2 >= sharedListCount ) return null;
				int which = hk.UShort( sharedList + (firstShared + i - ownCount) * 2 ); if ( which >= sharedCount ) return null;
				ulong w = hk.ULong( shared + which * 8 );
				return low + new Vector3( (w & 0x1FFFFF) / (float)0x1FFFFF, (w >> 21 & 0x1FFFFF) / (float)0x1FFFFF, (w >> 42) / (float)0x3FFFFF ) * size;
			}
			for ( int f = 0; f < count && first + f < faceCount; f++ )
			{
				var b = hk.Bytes( faces + (first + f) * 4, 4 ); var all = new List<Vector3>();
				for ( int k = 0; k < (b[2] == b[3] ? 3 : 4); k++ ) if ( Corner( b[k] ) is { } p ) all.Add( p );
				if ( all.Count >= 3 ) mesh.Faces.Add( (all.ToArray(), materials[f]) );
			}
		}
	}

	T[] Elements<T>( int field, int size, Func<int, T> one )
	{
		var (first, count) = hk.RelativeArray( field );
		var all = new T[count];
		for ( int i = 0; i < count; i++ ) all[i] = one( first + i * size );
		return all;
	}

	/// <summary>A 4x4 transform, a scale and a pointer, in 128 bytes.</summary>
	HkCompoundInstance Instance( int at ) => new()
	{
		Row0 = hk.Vector3( at ), W0 = hk.UInt( at + 12 ),
		Row1 = hk.Vector3( at + 16 ), W1 = hk.UInt( at + 28 ),
		Row2 = hk.Vector3( at + 32 ), W2 = hk.UInt( at + 44 ),
		Translation = hk.Vector3( at + 48 ), W3 = hk.UInt( at + 60 ),
		Scale = hk.Vector3( at + 64 ), ScaleW = hk.UInt( at + 76 ),
		Shape = Object( hk.Follow( at + 80 ) ),
	};
}
