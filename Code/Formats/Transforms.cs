using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>Frostbite's transform types as matrices.</summary>
public static class Transforms
{
	/// <summary>Frostbite LinearTransform (rows right, up, forward, trans) as a row-vector matrix.</summary>
	public static Matrix4x4 LinearTransform( EbxObject t )
	{
		if ( t is null ) return Matrix4x4.Identity;
		static Vector3 V( EbxObject v ) => v is null ? Vector3.Zero : new Vector3( v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) );
		var r = V( t.Get<EbxObject>( "right" ) );
		var u = V( t.Get<EbxObject>( "up" ) );
		var f = V( t.Get<EbxObject>( "forward" ) );
		var tr = V( t.Get<EbxObject>( "trans" ) );
		return new Matrix4x4( r.X, r.Y, r.Z, 0, u.X, u.Y, u.Z, 0, f.X, f.Y, f.Z, 0, tr.X, tr.Y, tr.Z, 1 );
	}
}
