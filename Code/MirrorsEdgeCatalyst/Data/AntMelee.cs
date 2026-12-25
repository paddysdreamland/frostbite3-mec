using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;
using Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// A paired attack (CharacterInteractionControllerAsset, COMBAT_MAP 2b): the struck one's half is the master's, Faith's the slave's, read by
/// <see cref="AntSequences.Pairs"/> as {Key}_Master and {Key}_Slave. Times in ticks of the pair.
/// </summary>
public sealed class AntPair
{
	public string Name; public string Key => Name.Replace( '.', '_' );
	/// <summary>
	/// AlignmentStartTime / EndTime / MaxDuration / MinDuration. The controller (0x142d03bf0, its driver's times set by 0x142d03ba0, read
	/// 2026-12-25): from the tick the slave joins it is brought onto its place against the master until AlignmentStartTime (<see cref="AlignedBy"/>),
	/// then held there until AlignmentEndTime. Before that date the mount took the two for the beginning and the end of the bringing.
	/// </summary>
	public float AlignStart, AlignEnd, AlignMax, AlignMin;
	/// <summary>The alignment driver's LockingMode: 0 the slave is let go once it is on its place, else it is held there until AlignmentEndTime (1 as it was then, 3 again and again; 0x142d03bf0).</summary>
	public int Locking;
	/// <summary>The tick it is on its place at, for the tick it joined at: AlignmentStartTime, no sooner than MinDuration after it and no later than MaxDuration.</summary>
	public float AlignedBy( float joined )
	{
		float by = MathF.Max( joined, AlignStart ); if ( by - joined < AlignMin ) return MathF.Min( joined + AlignMin, AlignEnd );
		return by - joined > AlignMax ? joined + AlignMax : by;
	}
	/// <summary>The tick the slave is let go at, for the tick it joined at.</summary>
	public float HeldUntil( float joined ) => Locking == 0 ? AlignedBy( joined ) : AlignEnd;
	/// <summary>The master's TicksToTargetIn window (Disarm.TicksToTargetTuner: 30 ticks to target is its start, 10 its end); -1 none.</summary>
	public float InFrom = -1, InTo = -1;
	/// <summary>The master's ComboIn window: where a chained hit comes in (MeleeComboTuner has no signal: its start); -1 none.</summary>
	public float ComboInFrom = -1, ComboInTo = -1;
	/// <summary>The master's ways out: ComboOut, MeleeHitOut, ComboFail, Ai_EndBranch ..., ticks (the enemy's attack nodes leave by them).</summary>
	public readonly List<(string Branch, float From, float To)> MasterOut = new();
	public bool MasterOpen( string branch, float tick ) => MasterOut.Any( w => w.Branch == branch && tick >= w.From && tick <= w.To );
	public float MasterLength, SlaveLength;
	/// <summary>Where the slave's trajectory is at AlignEnd against the master's: metres ahead of and to the left of its facing, and the turn (degrees, + left).</summary>
	public float RelAhead, RelLeft, RelYaw;
	/// <summary>
	/// The slave's way through the pair, a tick at a time, in the space the pair was made in: its trajectory (s&amp;box metres), its facing (the
	/// trajectory's yaw + 90, degrees) and the facing of the first frame of the clip that plays then (what the pose is drawn against).
	/// </summary>
	public (float X, float Y, float Z, float Facing, float Base)[] SlavePath;
	/// <summary>The master's way through it in the same space: where the pair lies in the world is taken from its place there now.</summary>
	public (float X, float Y, float Z, float Facing, float Base)[] MasterPath;

	/// <summary>The tick it is entered at, for so many ticks to target (signal 30 -> the window's start, 10 -> its end, clamped).</summary>
	public float Entry( float ticksToTarget ) => InFrom < 0 ? 0 : InFrom + (InTo - InFrom) * Math.Clamp( (30 - ticksToTarget) / (30 - 10), 0, 1 );

	/// <param name="rig">what the master is: "Enemy", or "PropsCommon" for a door</param>
	public static AntPair Read( AntPackage p, AntPackage.Item ci, Func<string, string, AntClip> clips, string rig = "Enemy" )
	{
		if ( !ci.Valid || ci.TypeName != "CharacterInteractionControllerAsset" ) return null;
		var master = p.Find( ci.Guid( "MasterControllerAsset" ) ); var slaves = ci.Guids( "SlaveControllerAsset" ); if ( !master.Valid || slaves.Length != 1 ) return null; var slave = p.Find( slaves[0] );
		var pair = new AntPair { Name = ci.String( "__name" ), AlignStart = ci.Number( "AlignmentStartTime" ), AlignEnd = ci.Number( "AlignmentEndTime" ), AlignMax = ci.Number( "AlignmentMaxDuration" ), AlignMin = ci.Number( "AlignmentMinDuration" ), Locking = p.Find( ci.Guid( "AlignmentDriver" ) ).Int( "LockingMode" ), MasterLength = master.Float( "Length" ), SlaveLength = slave.Float( "Length" ) };
		foreach ( var t in AntSequences.TagsOf( p, master ) )
		{
			if ( t.Type == "BranchInWindowTag" && t.Branch == "TicksToTargetIn" ) (pair.InFrom, pair.InTo) = (t.At, t.At + t.Lasts);
			else if ( t.Type == "BranchInWindowTag" && t.Branch == "ComboIn" ) (pair.ComboInFrom, pair.ComboInTo) = (t.At, t.At + t.Lasts);
			else if ( t.Type.EndsWith( "BranchOutPointTag" ) && t.Branch != "" ) pair.MasterOut.Add( (t.Branch, t.At, t.At + t.Lasts) );
		}
		var m = Way( p, master, pair.Key + "_Master", n => clips( n, rig ), pair.AlignEnd, out pair.MasterPath );
		var s = Way( p, slave, pair.Key + "_Slave", n => clips( n, "Faith" ), pair.AlignEnd, out pair.SlavePath );
		if ( m is { } a && s is { } b )
		{
			float face = (a.Yaw + 90) * MathF.PI / 180; var d = b.Position - a.Position;
			pair.RelAhead = d.X * MathF.Cos( face ) + d.Y * MathF.Sin( face ); pair.RelLeft = -d.X * MathF.Sin( face ) + d.Y * MathF.Cos( face );
			float turn = b.Yaw - a.Yaw; while ( turn > 180 ) turn -= 360; while ( turn < -180 ) turn += 360; pair.RelYaw = turn;
		}
		return pair;
	}

	/// <summary>
	/// An actor's way through its sequence, a tick at a time, in the space the pair was made in, and where it is at <paramref name="tick"/>
	/// (s&amp;box metres, the trajectory's yaw). Its own TrajectoryState says it, a place and a turn for every tick from TrajStartTick to
	/// TrajEndTick; past those its clips' motion goes on from there. The clips' own places are no measure: many were made about another spot
	/// (the door's kick has her at the hinge, 57 of the 160 takedowns' halves lie up to 2.7 m or half a turn off; read 2026-12-25).
	/// </summary>
	static (Vector3 Position, float Yaw)? Way( AntPackage p, AntPackage.Item actor, string name, Func<string, AntClip> clips, float tick, out (float X, float Y, float Z, float Facing, float Base)[] way )
	{
		var cuts = AntSequences.ActorCuts( p, actor, name ); int n = Math.Max( 2, (int)MathF.Ceiling( actor.Float( "Length" ) ) + 1 ); way = new (float, float, float, float, float)[n];
		var own = new (Vector3 Position, float Yaw, float BaseYaw)?[n]; for ( int t = 0; t < n; t++ ) own[t] = AntSequences.TrajectoryAt( cuts, t, clips );
		var made = actor.Ref( "TrajectoryState" ); float[] x = made.Valid ? made.Floats( "TrajX" ) : [], y = made.Valid ? made.Floats( "TrajY" ) : [], z = made.Valid ? made.Floats( "TrajZ" ) : [], turn = made.Valid ? made.Floats( "TrajAngles" ) : [];
		int first = made.Valid ? made.Int( "TrajStartTick" ) : 0, count = Math.Min( Math.Min( x.Length, y.Length ), Math.Min( z.Length, turn.Length ) ); bool any = false;
		for ( int t = 0; t < n; t++ )
		{
			if ( count == 0 ) { if ( own[t] is { } o ) { way[t] = (o.Position.X, o.Position.Y, o.Position.Z, o.Yaw + 90, o.BaseYaw + 90); any = true; } continue; }
			int k = Math.Clamp( t - first, 0, count - 1 ), at = Math.Min( k + first, n - 1 ); float yaw = turn[k] * 180 / MathF.PI; var place = new Vector3( z[k], x[k], y[k] ); any = true;
			if ( at != t && own[t] is { } now && own[at] is { } then )
			{
				float by = (yaw - then.Yaw) * MathF.PI / 180; var d = now.Position - then.Position;
				place += new Vector3( d.X * MathF.Cos( by ) - d.Y * MathF.Sin( by ), d.X * MathF.Sin( by ) + d.Y * MathF.Cos( by ), d.Z ); yaw += now.Yaw - then.Yaw;
			}
			way[t] = (place.X, place.Y, place.Z, yaw + 90, yaw + 90 + (own[t] is { } q ? q.BaseYaw - q.Yaw : 0));
		}
		if ( !any ) return null; var e = way[Math.Clamp( (int)MathF.Round( tick ), 0, n - 1 )]; return (new Vector3( e.X, e.Y, e.Z ), e.Facing - 90);
	}
}

/// <summary>
/// The way from a melee table to a pair (COMBAT_MAP 2c): a table (its rows' assets), a chooser (its policy and entries), a tagging wrapper, or a
/// pair. Policies: 0 IntegerChooserPolicy (the entry is the state's value; clamped: INFERRED, the base ANT policy is not read), 1
/// PamIntegerChooserPolicy (0x142f394d0: the value is the pick, then it steps by AutoIncrementSetting and wraps by IndexingMode, written back),
/// 2 random (by RandomChooserEntry weights; uniform draw INFERRED), 3 signal (the first entry whose true signals are all true and false ones
/// false: order INFERRED).
/// </summary>
public sealed class AntPick
{
	public string Name, Pair; public AntChoices Table; public readonly List<AntPick> Rows = new();
	public int Policy = -1; public string State; public int Increment, Indexing;
	public readonly List<(AntPick Node, float Weight, string[] True, string[] False)> Entries = new();

	public static AntPick Read( AntPackage p, AntPackage.Item it, Dictionary<Guid, AntPick> seen, int depth = 0 )
	{
		if ( !it.Valid || depth > 16 ) return null; var id = it.Guid( "__guid" ); if ( id != default && seen.TryGetValue( id, out var known ) ) return known;
		var n = new AntPick { Name = it.String( "__name" ) }; if ( id != default ) seen[id] = n;
		switch ( it.TypeName )
		{
			case "CharacterInteractionControllerAsset": n.Pair = n.Name; return n;
			case "ContextDatabaseChooserWrapperAsset": return Read( p, p.Find( it.Guid( "ContextDatabaseAsset" ) ), seen, depth + 1 );
			case "TaggingControllerAsset": return Read( p, p.Find( it.Guid( "SubjectControllerAsset" ) ), seen, depth + 1 );
			case "ContextDatabaseAsset":
				n.Table = AntChoices.Read( p, n.Name ); if ( n.Table is null ) return null;
				foreach ( var g in n.Table.RowAssets ) n.Rows.Add( Read( p, p.Find( g ), seen, depth + 1 ) );
				return n;
			case "ChooserControllerAsset":
				var pol = p.Find( it.Guid( "PolicyAsset" ) );
				n.Policy = pol.TypeName switch { "IntegerChooserPolicyAsset" => 0, "PamIntegerChooserPolicyAsset" => 1, "RandomChooserPolicyAsset" => 2, "SignalChooserPolicyAsset" => 3, _ => -1 };
				if ( p.Find( pol.Guid( "IntegerValueAsset" ) ) is { Valid: true } iv ) n.State = iv.String( "__name" );
				if ( n.Policy == 1 ) { n.Increment = pol.Int( "AutoIncrementSetting" ); n.Indexing = pol.Int( "IndexingMode" ); }
				foreach ( var e in it.Guids( "EntryAssetList" ).Select( p.Find ).Where( e => e.Valid ) )
				{
					Guid cg = default; for ( var up = e; up.Valid && cg == default; up = up.Base ) cg = up.Guid( "ControllerAsset" );
					string[] Names( string f ) => e.Guids( f ).Select( p.Find ).Where( x => x.Valid ).Select( x => x.String( "__name" ) ).ToArray();
					n.Entries.Add( (Read( p, p.Find( cg ), seen, depth + 1 ), e.TypeName == "RandomChooserEntryAsset" ? e.Float( "Weight" ) : 1, Names( "TrueSignals" ), Names( "FalseSignals" )) );
				}
				return n;
			default: return null;
		}
	}

	/// <summary>Down to a pair, for the states as they are; null where nothing fits.</summary>
	public string Choose( Func<string, float> state, Action<string, int> write, Random random, int depth = 0 )
	{
		if ( depth > 16 ) return null; if ( Pair is not null ) return Pair;
		if ( Table is not null ) return Table.PickGameRow( state ) is int r and >= 0 && r < Rows.Count ? Rows[r]?.Choose( state, write, random, depth + 1 ) : null;
		if ( Entries.Count == 0 ) return null; int k = -1;
		switch ( Policy )
		{
			case 0: k = Math.Clamp( (int)state( State ), 0, Entries.Count - 1 ); break;
			case 1:
				int v = (int)state( State ), n = Entries.Count, next = v + (Increment == 1 ? 1 : Increment == 2 ? -1 : 0);
				if ( Indexing == 0 ) { k = (int)((uint)v % (uint)n); next = (int)((uint)next % (uint)n); } else { k = Math.Clamp( v, 0, n - 1 ); next = Math.Clamp( next, 0, n - 1 ); }
				if ( next != v ) write( State, next ); break;
			case 2: { float sum = Entries.Sum( e => MathF.Max( e.Weight, 0 ) ), x = (float)random.NextDouble() * sum; for ( k = 0; k < Entries.Count - 1 && (x -= MathF.Max( Entries[k].Weight, 0 )) > 0; k++ ) { } break; }
			case 3: k = Entries.FindIndex( e => e.True.All( t => state( t ) != 0 ) && e.False.All( f => state( f ) == 0 ) ); break;
			default: k = 0; break;
		}
		return k >= 0 ? Entries[k].Node?.Choose( state, write, random, depth + 1 ) : null;
	}

	/// <summary>Every pair it can come to.</summary>
	public IEnumerable<string> AllPairs( HashSet<AntPick> been = null )
	{
		been ??= new(); if ( !been.Add( this ) ) yield break; if ( Pair is not null ) { yield return Pair; yield break; }
		foreach ( var r in Rows.Where( r => r is not null ) ) foreach ( var x in r.AllPairs( been ) ) yield return x;
		foreach ( var e in Entries.Where( e => e.Node is not null ) ) foreach ( var x in e.Node.AllPairs( been ) ) yield return x;
	}

	/// <summary>The three melee tables the enemies' attack nodes play (FlowAttack / Combo / MoveAttack Node), by Faith's attack kind 0 / 1 / 2.</summary>
	public static readonly string[] Roots = { "Melee_FlowAttackTypeOfEnemy", "Melee_MoveAttackTypeOfEnemy", "Melee_ComboAttackTypeOfEnemy" };
	public static AntPick[] ReadRoots( AntPackage p ) { var seen = new Dictionary<Guid, AntPick>(); return Roots.Select( r => Read( p, p.Find( "ContextDatabaseAsset", r ), seen ) ).ToArray(); }
}

