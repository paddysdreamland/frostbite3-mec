using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Catalyst has two falls, each with animations and a death of its own (the user, 2026-12-18; the tables are its animation package's, the
// heights its AI expression's). Whoever goes over an edge of their own accord drops: a loop, then a landing by how far down the floor was when
// they went (Falling Node, Land Node), and only the landing from six metres on is their death (Loco_LandDeadlyHardLightSeq has
// Query.Damage.DeathFall). Whoever is struck over it stumbles: they tip over it as they already fall, then a loop and a landing of their own
// (Offbalance, Melee Falling and Melee Landing Node), and die in the air as soon as they have fallen farther in the loop than their kind can take
// (AI.MeleeFalling.Kill). Where the floor they are sent to lies that far down already, the tip is the one that does not end well and the loop
// begins with their death, or they land as the doomed do (AI.StumbleOffBalance.WillDie, AI.StumbleFalling.WillDie, AI.StumbleLanding.WillDie).
public sealed partial class CatalystEnemy
{
	/// <summary>How it falls: of its own accord, or sent over the edge by a stumble or by its own blow.</summary>
	enum Falls { No, Drops, Sent }
	Falls fall; string fellWay; float deep, fellFrom, loopFrom; bool tipping, doomed, landsDoomed; TimeUntil tipOver;

	/// <summary>
	/// How far one who is sent over an edge falls before it is the end of them, in metres, by Ai.Archetype: a Sentinel six, a Protector and a Shock Protector
	/// four, everybody else 2.56 (AI.MeleeFalling.Kill and AI.StumbleOffBalance.WillDie in AIExpressionSceneOp's expression).
	/// </summary>
	static float Takes( int archetype ) => archetype switch { 0 => 6, 2 or 3 => 4, _ => 2.56f };

	/// <summary>Ai.Archetype, as its customization writes it; without one that of the first of its family (ours).</summary>
	int Archetype => kind?.Archetype ?? family switch { "Sentinel" => 0, "Enforcer" => 1, _ => 2 };

	/// <summary>How far down the floor is under a place, in metres; null if there is none within fifty.</summary>
	float? Depth( Vector3 at ) => Clear( Scene.Trace.Ray( at + Vector3.Up * 0.1f * Metre, at - Vector3.Up * 50 * Metre ), "npc", "player" ).Run() is { Hit: true, StartedSolid: false } floor ? (at.z - floor.EndPosition.z) / Metre : null;

	/// <summary>
	/// How fast a fall's loop plays: so that it lasts the fall, 0.32 seconds at 1.56 times its speed, 0.725 at 0.68 (Ai.Fall.PlaybackRate). The game
	/// times the fall by its own gravity (Character.GravityY); here it is s&amp;box's, which it falls by.
	/// </summary>
	float LoopRate( float metres ) => MathF.Sqrt( 2 * metres * Metre / MathF.Max( Scene.PhysicsWorld.Gravity.Length, 1 ) ).Remap( 0.32f, 0.725f, 1.56f, 0.68f );

	/// <summary>What a table of the animation package has for it now. A struck one goes backwards or not (Ai.Stumble.Direction), one that drops is steered somewhere.</summary>
	MotionClip Chosen( string table, bool dies = false, float metres = 0 )
	{
		var flat = drop.WithZ( 0 ); float steering = flat.Length > 1 ? MathF.Atan2( Vector3.Dot( flat, WorldRotation.Left ), Vector3.Dot( flat, WorldRotation.Forward ) ) : 0;
		return EnemyClips.Falls( table, state => state switch
		{
			"Ai.Archetype" => Archetype,
			"Ai.Stumble.Direction" => fellWay == "Bwd" ? 0 : 1,
			"AI.StumbleOffBalance.WillDie" or "AI.StumbleFalling.WillDie" or "AI.StumbleLanding.WillDie" => dies ? 1 : 0,
			"Ai.CopyDistanceToFloor" => metres,
			"CL_Game.RelativeSteering" => steering,
			_ => 0,
		} ) is { } name ? clips.GetValueOrDefault( name ) : null;
	}

	/// <summary>It has gone over an edge of its own accord. How far down the floor is now is what its landing goes by (Ai.CopyDistanceToFloor); none, and it is as far as the table goes.</summary>
	void Drop()
	{
		if ( fall != Falls.No ) return;
		fall = Falls.Drops; fellFrom = WorldPosition.z; deep = Depth( WorldPosition ) ?? 10; fellWay = null; tipping = doomed = landsDoomed = false;
		Done(); Abandon(); Play( Chosen( EnemyClips.Drops ) ?? Find( "Falling_Off_Ledge_Fwd_Light_Falling" ), false, LoopRate( deep ) );
	}

	/// <summary>
	/// A stumble has taken it over an edge, already falling: it tips over it as it falls, in the version for the drop that is there
	/// (Ai.OffBalanceDatabase; the floor the game looks for a metre ahead, AI.PredictedFloor, is the one under the edge here), and goes into the loop
	/// only where the game does (Ai_EndBranch). Not before: the game leaves the tip for nothing else, not even the ground (Offbalance Node).
	/// False if there is no such animation.
	/// </summary>
	bool Tip( string way, Vector3 at )
	{
		fellWay = way; float? down = Depth( at ); bool dies = down is { } metres && metres > Takes( Archetype );
		if ( Chosen( EnemyClips.Tips, dies ) is not { } tip ) return false;
		fall = Falls.Sent; tipping = true; fellFrom = at.z; deep = down ?? 10; Play( tip, true );
		// the one that does not end well says so at its very beginning (AI.StumbleFalling.WillDie), before where one who is struck comes into it
		doomed = dies; landsDoomed = false;
		tipOver = tip.Moments.Where( m => m.Name == "Leave" ).Select( m => m.At ).DefaultIfEmpty( tip.Duration ).Min();
		return true;
	}

	/// <summary>A blow of its own, or a stumble with no tip, has taken it over an edge: straight into the fall.</summary>
	void Sent( string way, Vector3 at )
	{
		fall = Falls.Sent; fellWay = way; fellFrom = at.z; deep = Depth( at ) ?? 10; tipping = doomed = landsDoomed = false; Plunge();
	}

	/// <summary>
	/// The loop of one who has been sent. The game counts the fall from where it begins (AI.MeleeFalling.StartPosition) and times it by the drop still
	/// to come (AI.PredictedFloorYDistanceCached); both are taken as the loop node is entered. That of the doomed begins with their death
	/// (Query.Damage.DeathFall), and has them land as the doomed do (AI.StumbleLanding.WillDie).
	/// </summary>
	void Plunge()
	{
		tipping = false; loopFrom = WorldPosition.z; var loop = Chosen( EnemyClips.Plunges, doomed ) ?? Find( $"Falling_Off_Ledge_{fellWay}_Light_Falling" ); if ( loop is null ) return;
		landsDoomed = loop.Moments.Any( m => m.Name == "AI.StumbleLanding.WillDie" ); Play( loop, false, LoopRate( Depth( WorldPosition ) ?? deep ) );
		if ( loop.Moments.Any( m => m.Name == "Query.Damage.DeathFall" && m.At < 0.05f ) ) Bump( float.MaxValue );
	}

	/// <summary>Every moment in the air. The tip goes into the loop; once in it, a struck one dies as soon as it has fallen farther than its kind can take (AI.MeleeFalling.Kill).</summary>
	void Airborne()
	{
		if ( fall != Falls.Sent || Health < 1 ) return;
		if ( tipping ) { if ( tipOver ) Plunge(); return; }
		if ( (loopFrom - WorldPosition.z) / Metre > Takes( Archetype ) ) Bump( float.MaxValue );
	}

	/// <summary>On the ground again: the landing of its fall. Those that begin with death (Query.Damage.DeathFall) are dealt with as it plays them.</summary>
	void Land()
	{
		// Down before its tip is over, it plays that out on the ground; then the game passes through the loop (and whatever that does at its very
		// beginning) straight into the landing (Melee Falling Node, AI.HasFloor).
		if ( tipping ) { if ( !tipOver ) return; Plunge(); if ( !this.IsValid() || Health < 1 ) return; }
		var was = fall; fall = Falls.No; if ( was == Falls.No ) return;
		var lands = was == Falls.Drops ? Chosen( EnemyClips.Lands, metres: deep ) : Chosen( EnemyClips.Hits, landsDoomed ) ?? Find( $"Falling_Off_Ledge_{fellWay}_Light_Land" );
		Act( lands, WorldRotation.Yaw() );
	}
}
