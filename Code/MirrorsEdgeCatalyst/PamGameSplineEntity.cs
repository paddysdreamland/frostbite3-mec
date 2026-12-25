using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// A line Faith can use (PamGameSplineEntityData, traced 2026-12-24; C:/FrostbitePort/reference/faith_map/splines/SPLINE_MAP.md 10): a pole she
/// swings round a corner by (SwingAround), a bar she swings on or climbs along under (Swing), a beam she balances on (Balance), a bar that
/// is both (BalanceAndSwing), or a zip line (Zipline: SPLINE_MAP.md 13), which she rides from its first point to its last. Ladders, pipes and free-climb lines have their own holders (CatalystRails, CatalystFreeClimb). Its points and
/// normals are the game's: metres, along the game's own axes, which are the GameObject's left (X), up (Y) and forward (Z).
/// </summary>
public sealed class PamGameSplineEntity : Component
{
	[Property] public GameSplineType SplineType { get; set; } = GameSplineType.Swing;
	/// <summary>The line's points (two; a zip line's sagging cable has more: plain segments, nothing is smoothed).</summary>
	[Property] public List<Vector3> LocalPoints { get; set; } = new() { Vector3.Zero, new( 0, 0, 2 ) };
	/// <summary>The normal at each point: of a corner's pole the way out of the corner, half between its two sides.</summary>
	[Property] public List<Vector3> Normals { get; set; } = new() { new( 0, 1, 0 ), new( 0, 1, 0 ) };
	/// <summary>How much further than a query's own reach the line is found, metres; within it of a swing or a beam she neither vaults nor hangs.</summary>
	[Property] public float SplineRadius { get; set; } = 1;
	/// <summary>The two ways out of a corner swing, radians from the normal about the vertical (the game's own turning sense: X towards Z).</summary>
	[Property] public float ExitAngle0 { get; set; } = 2.356f;
	[Property] public float ExitAngle1 { get; set; } = -2.356f;
	[Property] public bool ExitAtStart { get; set; } = true;
	/// <summary>A zip line: off, and she hits what is at its end instead of dropping off before it.</summary>
	[Property] public bool ExitAtEnd { get; set; } = true;
	/// <summary>Each point's share of the line's length; empty: worked out from the points.</summary>
	[Property] public List<float> NormalizedLengths { get; set; } = new();
	/// <summary>A zip line's last part she cannot get on at any more, as a share of its length (the game's data has it so, whatever its name says).</summary>
	[Property] public float ZiplineNoAttachDistance { get; set; }
	/// <summary>A zip line's last part it drops her at, a share of its length as well; 0: it does not.</summary>
	[Property] public float ZiplineForceDetachDistance { get; set; }
	/// <summary>How much faster or slower than usual a zip line takes her (0.7 to 1.25 in the game).</summary>
	[Property] public float SpeedMultiplier { get; set; } = 1;

	static readonly List<PamGameSplineEntity> live = new();
	protected override void OnEnabled() { if ( !live.Contains( this ) ) live.Add( this ); }
	protected override void OnDisabled() => live.Remove( this );
	protected override void OnDestroy() => live.Remove( this );

	CatalystRails.Line line; Transform lineAt; int lineOf;
	/// <summary>The line in the scene now (s&amp;box units); null while it has none.</summary>
	public CatalystRails.Line Line
	{
		get
		{
			if ( LocalPoints is not { Count: >= 2 } ) return null; var t = WorldTransform; int of = HashCode.Combine( LocalPoints[0], LocalPoints[^1], LocalPoints[LocalPoints.Count / 2], Normals is { Count: > 0 } ? Normals[0] : default, SplineType, HashCode.Combine( ExitAtStart, ExitAtEnd, LocalPoints.Count ), SplineRadius );
			if ( line is not null && lineOf == of && lineAt == t ) return line;
			static Vector3 Axes( Vector3 v ) => new( v.z, v.x, v.y );   // the game's X, Y, Z: the GameObject's left, up, forward
			var a = t.PointToWorld( Axes( LocalPoints[0] ) * MeshSetModelLoader.MetresToUnits ); var b = t.PointToWorld( Axes( LocalPoints[^1] ) * MeshSetModelLoader.MetresToUnits );
			if ( (b - a).Length < 0.01f ) return null; var along = (b - a).Normal;
			var n = Normals is { Count: > 0 } ? t.Rotation * Axes( Normals[0] ) : Vector3.Up; n -= along * n.Dot( along ); n = n.Length > 1e-3f ? n.Normal : Vector3.Up;
			line = new CatalystRails.Line( a, b, n, false, ExitAtStart, ExitAtEnd ) { Spline = this, Radius = SplineRadius * MeshSetModelLoader.MetresToUnits, Path = SplineType == GameSplineType.Zipline ? GamePath.Of( LocalPoints.Select( p => t.PointToWorld( Axes( p ) * MeshSetModelLoader.MetresToUnits ) ).ToArray(), (Normals ?? new()).Select( x => t.Rotation * Axes( x ) ).ToArray(), NormalizedLengths ) : null }; lineAt = t; lineOf = of; return line;
		}
	}

	/// <summary>
	/// The nearest line of the kinds asked for within `radius` and its own SplineRadius of `centre` (the registry's query, 0x143912870: the nearest
	/// wins; the spline's own part 0x143942230); `skip` = her active line.
	/// </summary>
	public static CatalystRails.Hit? Nearest( Scene scene, Vector3 centre, float radius, GameSplineType kinds, PamGameSplineEntity skip = null )
	{
		CatalystRails.Hit? best = null; float bestD = float.MaxValue;
		foreach ( var z in live )
		{
			if ( !z.IsValid() || z.Scene != scene || z == skip || (z.SplineType & kinds) == 0 || z.Line is not { } l ) continue;
			float reach = radius + z.SplineRadius * MeshSetModelLoader.MetresToUnits; float t, d; Vector3 p;
			if ( l.Path is { } path ) { if ( !path.Bounds.Grow( reach ).Contains( centre ) ) continue; (t, p, d) = path.Nearest( centre ); }
			else { var ab = l.B - l.A; t = Vector3.Dot( centre - l.A, ab ) / ab.LengthSquared; p = l.A + ab * Math.Clamp( t, 0, 1 ); d = (p - centre).Length; }
			if ( d <= reach && d < bestD ) { bestD = d; best = new CatalystRails.Hit( l, t, p, d ); }
		}
		return best;
	}

	/// <summary>One of a level's lines as a component under its zone: at the line's first point, along the world's axes.</summary>
	internal static PamGameSplineEntity Put( GameObject parent, GameSpline s )
	{
		var go = new GameObject( parent, true, s.Type.ToString() ) { NetworkMode = NetworkMode.Never, WorldTransform = new Transform( MeshSetModelLoader.ToSbox( s.Start ) * MeshSetModelLoader.MetresToUnits ) };
		static Vector3 V( System.Numerics.Vector3 v ) => new( v.X, v.Y, v.Z );
		var c = go.AddComponent<PamGameSplineEntity>( false );
		(c.SplineType, c.LocalPoints, c.Normals, c.SplineRadius) = (s.Type, new() { Vector3.Zero, V( s.End - s.Start ) }, new() { V( s.Normal ), V( s.Normal ) }, s.SplineRadius);
		(c.ExitAngle0, c.ExitAngle1, c.ExitAtStart, c.ExitAtEnd) = (s.ExitAngle0, s.ExitAngle1, s.ExitAtStart, s.ExitAtEnd);
		if ( s.Type == GameSplineType.Zipline ) (c.LocalPoints, c.Normals, c.NormalizedLengths, c.ZiplineNoAttachDistance, c.ZiplineForceDetachDistance, c.SpeedMultiplier) = (s.Points.Select( p => V( p - s.Start ) ).ToList(), s.Normals.Select( V ).ToList(), s.Shares.ToList(), s.NoAttach, s.ForceDetach, s.SpeedMultiplier);
		c.Enabled = true; return c;
	}
}

/// <summary>
/// A line of more than one piece in the scene (s&box units), as the game takes one (read 2026-12-25: nearest point 0x1432fbd10, point 0x1432fc810,
/// tangent 0x1432fc170, normal 0x1432fc5c0): straight from point to point; a place on it is its share of the length, by the points' own shares.
/// </summary>
public sealed class GamePath
{
	Vector3[] points, normals; float[] shares;
	public float Length { get; private set; }
	public BBox Bounds { get; private set; }

	public static GamePath Of( Vector3[] points, Vector3[] normals, IReadOnlyList<float> shares )
	{
		var g = new GamePath { points = points, normals = normals }; var along = new float[points.Length]; for ( int i = 1; i < points.Length; i++ ) along[i] = along[i - 1] + (points[i] - points[i - 1]).Length;
		g.Length = along[^1]; if ( g.Length < 0.01f ) return null; g.Bounds = BBox.FromPoints( points );
		g.shares = shares is { } s && s.Count == points.Length && s[^1] > 0 ? s.ToArray() : along.Select( a => a / g.Length ).ToArray(); return g;
	}

	/// <summary>The piece a share lies in, and how far into it.</summary>
	(int Piece, float Into) Find( float t )
	{
		t = Math.Clamp( t, 0, 1 ); for ( int i = 0; i + 1 < shares.Length; i++ ) if ( t <= shares[i + 1] ) return (i, shares[i + 1] > shares[i] ? Math.Clamp( (t - shares[i]) / (shares[i + 1] - shares[i]), 0, 1 ) : 0);
		return (points.Length - 2, 1);
	}
	public Vector3 At( float t ) { var (i, u) = Find( t ); return Vector3.Lerp( points[i], points[i + 1], u ); }
	public Vector3 TangentAt( float t ) { var (i, _) = Find( t ); return (points[i + 1] - points[i]).Normal; }
	public Vector3 NormalAt( float t )
	{
		if ( normals.Length != points.Length ) return Vector3.Up; var (i, u) = Find( t ); var n = Vector3.Slerp( normals[i], normals[i + 1], u ); return n.Length > 1e-3f ? n.Normal : Vector3.Up;
	}
	/// <summary>The point of it nearest to a place: its share of the length, itself, how far.</summary>
	public (float T, Vector3 Point, float Distance) Nearest( Vector3 place )
	{
		float best = float.MaxValue, t = 0; Vector3 at = points[0];
		for ( int i = 0; i + 1 < points.Length; i++ )
		{
			var ab = points[i + 1] - points[i]; float l = ab.LengthSquared; if ( l < 1e-8f ) continue; float u = Math.Clamp( Vector3.Dot( place - points[i], ab ) / l, 0, 1 ); var p = points[i] + ab * u; float d = (p - place).LengthSquared;
			if ( d < best ) { best = d; at = p; t = shares[i] + (shares[i + 1] - shares[i]) * u; }
		}
		return (t, at, MathF.Sqrt( best ));
	}
}
