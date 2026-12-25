namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using System;
using System.Linq;
using System.Numerics;
using Frostbite3.Formats;

/// <summary>GameSplineType, the kinds a level's spline can be (flags; the game's table at 0x142901d20).</summary>
[Flags]
public enum GameSplineType { Generic = 0, Pipe = 1, Zipline = 2, Swing = 4, Ladder = 8, Balance = 0x10, SwingAround = 0x20, Assist = 0x40, FreeClimb = 0x80, BalanceAndSwing = 0x14, PipeAndSwingAround = 0x21 }

/// <summary>
/// A line of a layer Faith can use (PamGameSplineEntityData): here the bars she swings on and climbs along under (Swing), the beams she
/// balances on (Balance), bars that are both, the poles she swings round a corner by (SwingAround), and the zip lines (Zipline). The ladders,
/// pipes and free-climb lines are read by <see cref="Levels"/> as climb lines. World space, metres, Y up. The first kinds are all straight, two
/// points each; most zip lines have 11 to 81 points: the cable's sag, in plain segments.
/// </summary>
public sealed class GameSpline
{
	public GameSplineType Type; public Vector3 Start, End, Normal;
	/// <summary>Every point and its normal, and each point's share of the length (NormalizedLengths): what the game counts along a line by.</summary>
	public Vector3[] Points = [], Normals = []; public float[] Shares = [];
	/// <summary>A zip line's own: the last part she cannot get on at, the last part it drops her at (0: it does not), both SHARES of the length in the data; its speed's factor.</summary>
	public float NoAttach, ForceDetach, SpeedMultiplier = 1;
	/// <summary>PamGameSplineData's SplineRadius (metres): a query finds the line within its own radius and this together.</summary>
	public float SplineRadius = 1;
	/// <summary>The two ways out of a corner swing, radians from the normal, about the vertical.</summary>
	public float ExitAngle0, ExitAngle1;
	public bool ExitAtStart, ExitAtEnd;

	/// <summary>The rope that hangs along it (<see cref="GameSplineRope"/>); null: none.</summary>
	public GameSplineRope Rope;

	/// <summary>The line; null for anything else, another kind of spline (unless any kind is asked for: a rope hangs along other kinds too) or a disabled one.</summary>
	public static GameSpline Read( EbxObject o, Matrix4x4 parent, bool any = false )
	{
		if ( o.Type != "PamGameSplineEntityData" || !o.Get<bool>( "Enabled", true ) || o["SplineType"]?.ToString() is not { } kind || !kind.StartsWith( "GameSplineType_" ) ) return null;
		if ( !Enum.TryParse<GameSplineType>( kind["GameSplineType_".Length..], out var type ) || !any && (type & (GameSplineType.Swing | GameSplineType.Balance | GameSplineType.SwingAround | GameSplineType.Zipline)) == 0 ) return null;
		static Vector3 V( object v ) => v is EbxObject p ? new( p.Get<float>( "x" ), p.Get<float>( "y" ), p.Get<float>( "z" ) ) : Vector3.Zero;
		var points = o.List( "LocalPoints" ); if ( points.Count < 2 ) return null; var t = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent;
		var (a, b) = (Vector3.Transform( V( points[0] ), t ), Vector3.Transform( V( points[^1] ), t )); if ( Vector3.Distance( a, b ) < 1e-3f ) return null;
		Vector3 Turned( object v ) { var w = Vector3.TransformNormal( V( v ), t ); return w.LengthSquared() > 1e-8f ? Vector3.Normalize( w ) : Vector3.Zero; }
		var normals = o.List( "Normals" ).Select( Turned ).ToArray();
		return new()
		{
			Type = type, Start = a, End = b, Normal = normals.FirstOrDefault(), SplineRadius = o.Get<float>( "SplineRadius", 1 ),
			ExitAngle0 = o.Get<float>( "ExitAngle0" ), ExitAngle1 = o.Get<float>( "ExitAngle1" ), ExitAtStart = o.Get<bool>( "ExitAtStart", true ), ExitAtEnd = o.Get<bool>( "ExitAtEnd", true ),
			Points = points.Select( x => Vector3.Transform( V( x ), t ) ).ToArray(), Normals = normals, Shares = o.List( "NormalizedLengths" ).Select( x => Convert.ToSingle( x ) ).ToArray(),
			NoAttach = o.Get<float>( "ZiplineNoAttachDistance" ), ForceDetach = o.Get<float>( "ZiplineForceDetachDistance" ), SpeedMultiplier = o.Get<float>( "SpeedMultiplier", 1 ),
		};
	}
}

/// <summary>
/// The rope a level hangs along a line (PamGameSplineRenderEntityData): the cable of every zip line, and a few others. The link of the line's own
/// (0x46524478) names it, mostly in the file that joins the district's layers. It is drawn while the line is enabled (0x14393f1b0). Lengths in metres.
/// </summary>
public sealed class GameSplineRope
{
	/// <summary>The skinned mesh it is made of (201 rings, a joint each).</summary>
	public string Mesh;
	/// <summary>How much of the line stays bare at its two ends; the size of the rope across.</summary>
	public float StartOffset, EndOffset, Scale = 1;
	/// <summary>The field of the line the link starts from.</summary>
	public const int Link = 0x46524478;

	public static GameSplineRope Read( FrostbiteFileSystem fs, EbxObject o )
	{
		if ( o.Type != "PamGameSplineRenderEntityData" ) return null;
		string Named( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } p && fs.EbxByGuid.TryGetValue( p.FileGuid, out var n ) ? n : null;
		var mesh = Named( o["Model"] ) is { } blueprint && fs.ReadEbx( blueprint ) is { } b ? b.Objects.Select( x => Named( x?["Mesh"] ) ).FirstOrDefault( x => x is not null ) : null;
		return mesh is null ? null : new() { Mesh = mesh, StartOffset = o.Get<float>( "StartOffset" ), EndOffset = o.Get<float>( "EndOffset" ), Scale = o.Get<float>( "Scale", 1 ) };
	}
}
