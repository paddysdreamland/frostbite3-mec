using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// Where the game's own people walk: PathfindingBlobAsset, made with NavPower. The level is cut into pieces, each a list of flat
/// convex areas with their corners, and at every edge which area lies beyond it. The areas keep a walker's width from walls already.
/// There are two copies of everything, for two sizes of pointer; the smaller one is read.
/// </summary>
public sealed class NavigationMesh
{
	public sealed class Piece
	{
		public Vector3 Min, Max;
		public readonly List<Vector3> Corners = new(); public readonly List<int> Triangles = new(); public int Areas;
	}
	public readonly List<Piece> Pieces = new();
	/// <summary>The walker it was made for, in metres.</summary>
	public float Radius, Height, Step;
	public int Areas => Pieces.Sum( p => p.Areas );

	const int Image = 24, Set = 12, Graph = 0x144, Area = 0x38, Edge = 24;

	/// <summary>A level's, or null when it has none.</summary>
	public static NavigationMesh Read( FrostbiteFileSystem fs, string level )
	{
		if ( !fs.Ebx.ContainsKey( level + "_pathfindingblobs" ) || fs.ReadEbx( level + "_pathfindingblobs" )?.Root?.List( "Blobs" ).OfType<EbxObject>().FirstOrDefault() is not { } blob || blob["BlobId"] is not Guid id || !fs.Chunks.TryGetValue( id, out var chunk ) ) return null;
		var d = fs.Read( chunk ); var mesh = new NavigationMesh();
		uint U( int at ) => BinaryPrimitives.ReadUInt32BigEndian( d.AsSpan( at ) ); float F( int at ) => BinaryPrimitives.ReadSingleBigEndian( d.AsSpan( at ) ); Vector3 V( int at ) => new( F( at ), F( at + 4 ), F( at + 8 ) );
		for ( int image = 0; image + Image <= d.Length; image += Image + (int)U( image + 8 ) )
		{
			if ( U( image ) != 0xFFFFFFFF || U( image + 4 ) != 2 ) throw new InvalidOperationException( $"navigation mesh: no piece at {image:X}" );
			int graph = image + Image + 12 + Set; if ( U( image + 8 ) < Graph ) continue;      // some are empty
			int at = graph + Graph, end = at + (int)U( graph + 8 );
			(mesh.Radius, mesh.Step, mesh.Height) = (F( graph + 0x20 ), F( graph + 0x24 ), F( graph + 0x28 ));
			var piece = new Piece { Min = V( graph + 0x2C ), Max = V( graph + 0x38 ) };
			while ( at < end )
			{
				int corners = (int)(U( at + 0x28 ) & 127), first = piece.Corners.Count; at += Area;
				for ( int i = 0; i < corners; i++, at += Edge ) piece.Corners.Add( V( at + 4 ) );
				piece.Areas++;
				for ( int i = 1; i + 1 < corners; i++ )
				{
					// all of them looking up
					var across = Vector3.Cross( piece.Corners[first + i] - piece.Corners[first], piece.Corners[first + i + 1] - piece.Corners[first] );
					piece.Triangles.Add( first ); piece.Triangles.Add( first + (across.Y > 0 ? i : i + 1) ); piece.Triangles.Add( first + (across.Y > 0 ? i + 1 : i) );
				}
			}
			mesh.Pieces.Add( piece );
		}
		return mesh;
	}
}
