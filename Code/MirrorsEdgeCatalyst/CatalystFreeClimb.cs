using System;
using System.Collections.Generic;
using Sandbox;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// A zone's free-climb lines (PamGameSplineEntityData of GameSplineType_FreeClimb: the climbing modules' rungs), s&amp;box world units,
/// registered while enabled, so they come and go with the zone. The game's movement queries look them up by a sphere (0x142f12190 ->
/// 0x142f13980: the spline system's nearest FreeClimb spline, type mask 0x80); <see cref="Nearest"/> is that lookup for straight lines.
/// </summary>
[Alias( "Catalyst.CatalystFreeClimb" )]
public sealed class CatalystFreeClimb : Component
{
	static readonly List<CatalystFreeClimb> live = new();
	readonly List<(Vector3 A, Vector3 B, float Radius)> lines = new();
	BBox bounds; bool any; float widest;

	/// <summary>`splineRadius`: the data's, metres; most rungs of the city carry 0.</summary>
	public void Add( Vector3 a, Vector3 b, float splineRadius = 0 )
	{
		float r = splineRadius * MeshSetModelLoader.MetresToUnits; widest = Math.Max( widest, r ); lines.Add( (a, b, r) ); var box = BBox.FromPoints( new[] { a, b } );
		bounds = any ? bounds.AddBBox( box ) : box; any = true;
	}

	/// <summary>
	/// Lines saved with a scene (a hand-made test scene's rungs, such as the Faith course's): their ends in turn, A then B, local to this object;
	/// the levels' lines are added from their data instead (<see cref="Add"/>).
	/// </summary>
	[Property] public List<Vector3> SavedEnds { get; set; } = new();

	protected override void OnEnabled()
	{
		if ( SavedEnds is { Count: >= 2 } && !any ) for ( int i = 0; i + 1 < SavedEnds.Count; i += 2 ) Add( WorldTransform.PointToWorld( SavedEnds[i] ), WorldTransform.PointToWorld( SavedEnds[i + 1] ) );
		if ( !live.Contains( this ) ) live.Add( this );
	}
	protected override void OnDisabled() => live.Remove( this );
	protected override void OnDestroy() => live.Remove( this );

	/// <summary>
	/// The nearest point of any live free-climb line within `radius` and the line's own SplineRadius of `centre`: the point, the line's ends, and where along it (0..1).
	/// </summary>
	public static (Vector3 Point, Vector3 A, Vector3 B, float T)? Nearest( Vector3 centre, float radius )
	{
		(Vector3, Vector3, Vector3, float)? best = null; float bestD = float.MaxValue;
		foreach ( var z in live )
		{
			if ( !z.any || !z.bounds.Grow( radius + z.widest ).Contains( centre ) ) continue;
			foreach ( var (a, b, own) in z.lines )
			{
				var ab = b - a; float len2 = ab.LengthSquared; if ( len2 < 1e-6f ) continue;
				float t = Math.Clamp( Vector3.Dot( centre - a, ab ) / len2, 0, 1 ); var p = a + ab * t; float d = (p - centre).Length;
				if ( d <= radius + own && d < bestD ) { bestD = d; best = (p, a, b, t); }
			}
		}
		return best;
	}
}
