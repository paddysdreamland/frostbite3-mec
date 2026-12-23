using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;
using Frostbite3.Formats;

/// <summary>
/// One of a level's own rules for which sub-levels free roam has loaded (PamSubLevelLoadTriggersComponent.LoadTriggers, on the
/// level's root partition): an outline on the ground (X, Z), with a height above the outline's own Y when AreaHeight is not 0,
/// and a small program over story flags (a MathEntityAssembly) that says whether the sub-level belongs to the story's state.
/// SP_MainCity has 86 of them: the districts and their areas, the train station and its props before and after the raid, the
/// far-away Shard, the Bauble whole, falling and in ruins, the people's sets, the missions' stages. World metres, Y up.
/// </summary>
public sealed class SubLevelTrigger
{
	public string Path;                       // the sub-level's bundle, lower case
	public Vector2[] Area = [];               // X, Z; none: everywhere
	public float Bottom, Height;              // Height 0: no limit up or down
	public readonly List<(string Op, int Result, int A, int B)> Program = new();

	public static List<SubLevelTrigger> Read( FrostbiteFileSystem fs, string level )
	{
		var list = new List<SubLevelTrigger>();
		var p = fs.ReadEbx( level );
		if ( p?.Objects.FirstOrDefault( o => o?.Type == "PamSubLevelLoadTriggersComponent" ) is not { } component ) return list;
		foreach ( var t in component.List( "LoadTriggers" ).OfType<EbxObject>() )
		{
			if ( t.Get<string>( "SubLevelPath" ) is not { Length: > 0 } path ) continue;
			var area = t.List( "Area" ).OfType<EbxObject>().ToList();
			var made = new SubLevelTrigger
			{
				Path = path.ToLowerInvariant(),
				Area = area.Select( v => new Vector2( F( v["x"] ), F( v["z"] ) ) ).ToArray(),
				Bottom = area.Count > 0 ? F( area[0]["y"] ) : 0,
				Height = F( t["AreaHeight"] ),
			};
			if ( t["Assembly"] is EbxObject assembly )
				foreach ( var i in assembly.List( "Instructions" ).OfType<EbxObject>() )
					made.Program.Add( (i["Code"] is EbxEnum code ? code.Name ?? "" : i["Code"]?.ToString() ?? "", I( i["Result"] ), I( i["Param1"] ), I( i["Param2"] )) );
			list.Add( made );
		}
		return list;
	}

	static float F( object v ) => v is null ? 0 : Convert.ToSingle( v );
	static int I( object v ) => v is null ? 0 : Convert.ToInt32( v );

	/// <summary>
	/// Whether the program says yes for these story flags (by the hash the program reads them by); null for an instruction it does
	/// not know. The ones the level uses: constants, inputs, the integer comparisons, and, or, not, return.
	/// </summary>
	public bool? Run( Func<int, int> flag )
	{
		var r = new int[16];
		foreach ( var (op, result, a, b) in Program )
		{
			if ( result is < 0 or >= 16 ) return null;
			int A( int i ) => i is >= 0 and < 16 ? r[i] : 0;
			switch ( op.Replace( "MathOpCode_", "" ) )
			{
				case "ConstB": case "ConstI": r[result] = a; break;
				case "InputB": case "InputI": r[result] = flag( a ); break;
				case "EqI": case "EqB": r[result] = A( a ) == A( b ) ? 1 : 0; break;
				case "NotEqI": case "NotEqB": r[result] = A( a ) != A( b ) ? 1 : 0; break;
				case "GreaterI": r[result] = A( a ) > A( b ) ? 1 : 0; break;
				case "GreaterEqI": r[result] = A( a ) >= A( b ) ? 1 : 0; break;
				case "LessI": r[result] = A( a ) < A( b ) ? 1 : 0; break;
				case "LessEqI": r[result] = A( a ) <= A( b ) ? 1 : 0; break;
				case "AndB": r[result] = A( a ) != 0 && A( b ) != 0 ? 1 : 0; break;
				case "OrB": r[result] = A( a ) != 0 || A( b ) != 0 ? 1 : 0; break;
				case "NotB": r[result] = A( a ) == 0 ? 1 : 0; break;
				case "Return": return r[result] != 0;
				default: return null;
			}
		}
		return null;
	}

	/// <summary>Whether a place lies in the outline (and within its height); everywhere when there is none.</summary>
	public bool Inside( Vector3 at ) => Area.Length < 3 || Within( at ) && Contains( new Vector2( at.X, at.Z ) );

	/// <summary>Whether a place is no farther than this many metres from the outline: what is loaded stays while one walks along its edge.</summary>
	public bool Near( Vector3 at, float metres )
	{
		if ( Inside( at ) ) return true;
		if ( Height > 0 && (at.Y < Bottom - metres || at.Y > Bottom + Height + metres) ) return false;
		var q = new Vector2( at.X, at.Z );
		for ( int i = 0, j = Area.Length - 1; i < Area.Length; j = i++ )
		{
			var (a, b) = (Area[j], Area[i]); var ab = b - a; float t = ab.LengthSquared() > 0 ? Math.Clamp( Vector2.Dot( q - a, ab ) / ab.LengthSquared(), 0, 1 ) : 0;
			if ( Vector2.Distance( q, a + ab * t ) <= metres ) return true;
		}
		return false;
	}

	bool Within( Vector3 at ) => Height <= 0 || at.Y >= Bottom && at.Y <= Bottom + Height;

	bool Contains( Vector2 q )
	{
		bool inside = false;
		for ( int i = 0, j = Area.Length - 1; i < Area.Length; j = i++ )
			if ( (Area[i].Y > q.Y) != (Area[j].Y > q.Y) && q.X < (Area[j].X - Area[i].X) * (q.Y - Area[i].Y) / (Area[j].Y - Area[i].Y) + Area[i].X ) inside = !inside;
		return inside;
	}
}
