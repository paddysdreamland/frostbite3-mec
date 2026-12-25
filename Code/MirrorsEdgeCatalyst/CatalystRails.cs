using System;
using System.Collections.Generic;
using Sandbox;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// A zone's ladders and pipes (PamGameSplineEntityData of GameSplineType_Ladder 8 / Pipe 1), s&amp;box world units, registered while enabled
/// so they come and go with the zone: what Faith's spline queries find (MovementSplineQueryFilter / Processor, 0x142f28b50 -> registry
/// 0x143912870 -> search 0x142f13980; C:/FrostbitePort/reference/faith_map/splines/SPLINE_MAP.md).
/// Every ladder and pipe in the city is one straight vertical line from its first point (the bottom, t 0) to its last (the top, t 1); t is
/// the normalised length along it (the data's NormalizedLengths). A query finds a line whose nearest point is no further than the query's
/// radius and the line's own SplineRadius together (the spline object's vtable +0x48, 0x143942230 -> 0x1432fbd10, read 2026-12-24).
/// </summary>
[Alias( "Catalyst.CatalystRails" )]
public sealed class CatalystRails : Component
{
	/// <summary>One line: bottom A, top B, the normal (away from the wall, the side she climbs on), pipe or ladder, the exits it allows.</summary>
	public sealed record Line( Vector3 A, Vector3 B, Vector3 Normal, bool Pipe, bool ExitAtStart, bool ExitAtEnd )
	{
		public float Length => Path?.Length ?? (B - A).Length;
		public Vector3 At( float t ) => Path?.At( t ) ?? A + (B - A) * t;
		/// <summary>A zip line's points (GamePath); null: straight from A to B.</summary>
		public GamePath Path { get; init; }
		/// <summary>The tangent (vt +0x30): bottom to top.</summary>
		public Vector3 Tangent => (B - A).Normal;
		/// <summary>The spline component it is the line of (a corner's pole, a bar, a beam: PamGameSplineEntity); null for the ladders and pipes.</summary>
		public PamGameSplineEntity Spline { get; init; }
		/// <summary>The data's SplineRadius, s&amp;box units: how much further than a query's own reach the line is found.</summary>
		public float Radius { get; init; } = MeshSetModelLoader.MetresToUnits;

		/// <summary>The line as a query round `centre` finds it: within `radius` and its own; else null.</summary>
		public Hit? Near( Vector3 centre, float radius )
		{
			var ab = B - A; float len2 = ab.LengthSquared; if ( len2 < 1e-6f ) return null;
			float t = Vector3.Dot( centre - A, ab ) / len2; var p = A + ab * Math.Clamp( t, 0, 1 ); float d = (p - centre).Length;
			return d <= radius + Radius ? new Hit( this, t, p, d ) : null;
		}
	}

	static readonly List<CatalystRails> live = new();
	readonly List<Line> lines = new();
	BBox bounds; bool any; float widest;

	public void Add( Vector3 a, Vector3 b, Vector3 normal, bool pipe, bool exitAtStart = true, bool exitAtEnd = true, float splineRadius = 1 )
	{
		var up = (b - a).Normal; normal = (normal - up * normal.Dot( up )).Normal;   // the normal at right angles to the line
		float r = splineRadius * MeshSetModelLoader.MetresToUnits; widest = Math.Max( widest, r );
		lines.Add( new Line( a, b, normal, pipe, exitAtStart, exitAtEnd ) { Radius = r } ); var box = BBox.FromPoints( new[] { a, b } );
		bounds = any ? bounds.AddBBox( box ) : box; any = true;
	}

	/// <summary>Lines saved with a scene (the Faith course): per line A, B, then the normal, local to this object; <see cref="SavedPipes"/> says which are pipes.</summary>
	[Property] public List<Vector3> SavedLines { get; set; } = new();
	[Property] public List<bool> SavedPipes { get; set; } = new();
	/// <summary>Per saved line: whether it allows the exit at its start / its end (the data's ExitAtStart / ExitAtEnd; true when missing).</summary>
	[Property] public List<bool> SavedExitAtStart { get; set; } = new();
	[Property] public List<bool> SavedExitAtEnd { get; set; } = new();

	protected override void OnEnabled()
	{
		if ( SavedLines is { Count: >= 3 } && !any )
			for ( int i = 0, k = 0; i + 2 < SavedLines.Count; i += 3, k++ )
				Add( WorldTransform.PointToWorld( SavedLines[i] ), WorldTransform.PointToWorld( SavedLines[i + 1] ), WorldRotation * SavedLines[i + 2], k < SavedPipes.Count && SavedPipes[k],
					k >= SavedExitAtStart.Count || SavedExitAtStart[k], k >= SavedExitAtEnd.Count || SavedExitAtEnd[k] );
		if ( !live.Contains( this ) ) live.Add( this );
	}
	protected override void OnDisabled() => live.Remove( this );
	protected override void OnDestroy() => live.Remove( this );

	/// <summary>A hit: the line, t of the nearest point unclamped (past an end below 0 or above 1), the nearest point on the segment, its distance.</summary>
	public readonly record struct Hit( Line Line, float T, Vector3 Point, float Distance );

	/// <summary>The nearest line within `radius` and its own SplineRadius of `centre` (the registry query: nearest wins), of the kinds asked for; `skip` = her active line.</summary>
	public static Hit? Nearest( Vector3 centre, float radius, bool ladders, bool pipes, Line skip = null )
	{
		Hit? best = null; float bestD = float.MaxValue;
		foreach ( var z in live )
		{
			if ( !z.any || !z.bounds.Grow( radius + z.widest ).Contains( centre ) ) continue;
			foreach ( var l in z.lines )
			{
				if ( l == skip || (l.Pipe ? !pipes : !ladders) ) continue;
				if ( l.Near( centre, radius ) is { } hit && hit.Distance < bestD ) { bestD = hit.Distance; best = hit; }
			}
		}
		return best;
	}
}
