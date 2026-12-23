using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using System.Numerics;
using Frostbite3.Formats;

/// <summary>
/// A volume that kills whoever falls into it (PamKillVolumeEntityData): a box, or an upright prism over an outline. World
/// space, metres, Y up.
/// </summary>
public sealed class KillVolume
{
	public string World;
	public Matrix4x4 Transform; public Vector3 HalfExtents;   // a box, when Outline is null
	public Vector3[] Outline; public float Height;            // from the outline's lowest point up

	// the open world's own: each district's gameplay world. The others belong to missions and stand where only the mission has them.
	static readonly Regex District = new( @"^((anchor|downtown|theview|rezoning)(area\d+)?|construction)$", RegexOptions.IgnoreCase | RegexOptions.Compiled );

	/// <summary>
	/// The kill volumes of a level's districts. The volume sits in a district's gameplay layer and its shapes in the logic
	/// layer; the district's own partition links the two. With the sub-levels free roam has (the level's own load rules,
	/// <see cref="SubLevelTrigger"/>) those are the ones: the train station's floor as well as the districts'.
	/// </summary>
	public static List<KillVolume> Read( FrostbiteFileSystem fs, string level, ISet<string> freeRoam = null )
	{
		var result = new List<KillVolume>();
		var read = new Dictionary<Guid, EbxPartition>();
		EbxObject End( EbxPartition p, object pointer )
		{
			if ( pointer is not EbxPointer q ) return null;
			if ( q.Kind != EbxPointerKind.External ) return p.Resolve( q );
			if ( !read.TryGetValue( q.FileGuid, out var other ) ) read[q.FileGuid] = other = fs.ReadEbx( q.FileGuid );
			return other?.Objects.FirstOrDefault( o => o.InstanceGuid == q.InstanceGuid );
		}

		foreach ( var (name, transform) in Levels.SubWorlds( fs, level ) )
		{
			if ( !(freeRoam?.Contains( name ) ?? District.IsMatch( name[(name.LastIndexOf( '/' ) + 1)..] )) || fs.ReadEbx( name ) is not { } p ) continue;
			foreach ( var link in p.Objects.SelectMany( o => o.List( "LinkConnections" ) ).OfType<EbxObject>() )
			{
				var a = End( p, link["Source"] ); var b = End( p, link["Target"] );
				var (kill, shape) = a?.Type == "PamKillVolumeEntityData" ? (a, b) : (b, a);
				if ( kill?.Type != "PamKillVolumeEntityData" || shape is null || !kill.Get<bool>( "Enabled", true ) || !kill.Get<bool>( "KillPlayer", true ) ) continue;
				if ( shape.Type == "OBBData" )
					result.Add( new() { World = name, Transform = Transforms.LinearTransform( shape.Get<EbxObject>( "Transform" ) ) * transform, HalfExtents = V( shape["HalfExtents"] ) } );
				else if ( shape.Type == "VolumeVectorShapeData" && shape.List( "Points" ) is { Count: >= 3 } points )
					result.Add( new() { World = name, Outline = points.Select( x => Vector3.Transform( V( x ), transform ) ).ToArray(), Height = shape.Get<float>( "Height" ) } );
			}
		}
		return result;
	}

	static Vector3 V( object o ) => o is EbxObject v ? new( v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) ) : Vector3.Zero;

	/// <summary>The outline as triangles seen from above (ear clipping): a physics shape has to be convex, and districts are not.</summary>
	public static List<(Vector3 A, Vector3 B, Vector3 C)> Triangles( Vector3[] outline )
	{
		static float Cross( Vector3 o, Vector3 a, Vector3 b ) => (a.X - o.X) * (b.Z - o.Z) - (a.Z - o.Z) * (b.X - o.X);
		var left = outline.ToList(); var result = new List<(Vector3, Vector3, Vector3)>();
		float area = 0; for ( int i = 0; i < left.Count; i++ ) area += Cross( Vector3.Zero, left[i], left[(i + 1) % left.Count] );
		if ( area < 0 ) left.Reverse();
		while ( left.Count > 3 )
		{
			int ear = -1;
			for ( int i = 0; i < left.Count && ear < 0; i++ )
			{
				var (a, b, c) = (left[(i + left.Count - 1) % left.Count], left[i], left[(i + 1) % left.Count]);
				if ( Cross( a, b, c ) <= 1e-4f ) continue;   // a corner turning inwards
				bool clear = true;
				foreach ( var p in left )
					if ( p != a && p != b && p != c && Cross( a, b, p ) >= 0 && Cross( b, c, p ) >= 0 && Cross( c, a, p ) >= 0 ) { clear = false; break; }
				if ( clear ) ear = i;
			}
			if ( ear < 0 )   // only slivers are left: drop the flattest corner rather than give up
				ear = Enumerable.Range( 0, left.Count ).MinBy( i => MathF.Abs( Cross( left[(i + left.Count - 1) % left.Count], left[i], left[(i + 1) % left.Count] ) ) );
			else
				result.Add( (left[(ear + left.Count - 1) % left.Count], left[ear], left[(ear + 1) % left.Count]) );
			left.RemoveAt( ear );
		}
		if ( left.Count == 3 && MathF.Abs( Cross( left[0], left[1], left[2] ) ) > 1e-4f ) result.Add( (left[0], left[1], left[2]) );
		return result;
	}
}
