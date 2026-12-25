using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The s&box layer: Faith put somewhere else by others, and her capsule where it is already inside something. In the game her drivers place her by her clips and only some of them sweep; how
// its collision gets her out again is not read. Here every step is swept from where she is, and a sweep that starts inside something goes nowhere.
public sealed partial class CatalystFaithMode
{
	/// <summary>Where her last step took her.</summary>
	Vector3? placeLeft;

	/// <summary>
	/// Something else has moved her since (a teleporter, a script, another player's physics). The game works out her speed from where she was a step ago, and
	/// its moves remember places: what moved her is not her speed, and further than a metre off she begins anew there, as fast as she was.
	/// </summary>
	partial void LayerBeforeStep()
	{
		if ( placeLeft is not { } left || WorldPosition is var here && here == left ) return;
		if ( here.Distance( left ) < Metre ) { if ( lastPlace is { } was ) lastPlace = was + (here - left); return; }
		var speed = velocity.WithZ( 0 ); Begin(); velocity = speed; stepNote = "put elsewhere";
	}

	partial void LayerSweep( ref SceneTrace sweep ) { if ( letGo.IsValid() ) sweep = sweep.IgnoreGameObjectHierarchy( letGo ); }
	partial void LayerLeftBar( Vector3 place ) => LetGo( place );
	/// <summary>
	/// s&box's sweeps end up to 0.03 units inside what they hit near some edges (a tilted normal; a manhole of Half-Life's c2a5b, 2026-12-24), and the
	/// next one from there goes nowhere: from a little further off it then, by up to 0.16 units.
	/// </summary>
	partial void LayerInside( ref Vector3 at, Vector3 left, ref SceneTraceResult sweep )
	{
		var away = lastHit ?? -left.WithZ( 0 ).Normal;
		for ( float off = 0.04f; off <= 0.16f; off += 0.04f )
		{
			var from = at + away * off; var tr = Sweep( from, from + left ).Run(); if ( tr.StartedSolid ) continue;
			at = from; sweep = tr; return;
		}
	}

	partial void LayerFits( Vector3 place, ref bool fits ) => fits = !Sweep( place, place + Vector3.Up * 0.01f ).Run().StartedSolid;

	/// <summary>
	/// If her capsule is already inside something (it should never be: no sweep sets her inside), lift her out by up to her step height, else
	/// back to the last place she stood free.
	/// </summary>
	partial void LayerBeforeSweeps( ref Vector3 here )
	{
		if ( letGo.IsValid() ) LetGo( here, letGo );
		if ( Sweep( here, here + Vector3.Up * 0.01f ).Run().StartedSolid ) { here = Free( here ); WorldPosition = here; stepNote = "freed"; }
		else lastFree = here;
	}

	/// <summary>
	/// What she let go of while her standing shape still reaches into it: she hangs with her hands on the bar, so her head end lies in the bar's own
	/// collision, and nothing sweeps her there while its drivers place her. She passes through it until she is clear of it. How the
	/// game's collision treats this is not read.
	/// </summary>
	GameObject letGo;
	void LetGo( Vector3 at, GameObject only = null )
	{
		letGo = null; var tr = Sweep( at, at + Vector3.Up * 0.01f ).Run();
		if ( tr.StartedSolid && tr.GameObject.IsValid() && (only is null || tr.GameObject == only) ) letGo = tr.GameObject;
	}

	Vector3? lastFree;
	Vector3 Free( Vector3 at )
	{
		// first her crouched capsule where she is (ours): a move that ended under a low ceiling crouches there, as the game's
		// MovementSystem.CanNotStand ways do, rather than going back to where she last stood free (the user's 'teleported back', 2026-12-22)
		if ( !low )
		{
			low = true;
			if ( !Sweep( at, at + Vector3.Up * 0.01f ).Run().StartedSolid ) { if ( !airborne && ducks == Ducks.None ) { ducks = Ducks.Crouch; slideToCrouchTick = -1; } stepNote = "freed crouched"; return at; }
			low = false;
		}
		for ( float h = 0.02f; h <= 0.24f; h += 0.02f ) { var p = at + Vector3.Up * h * Metre; if ( !Sweep( p, p + Vector3.Up * 0.01f ).Run().StartedSolid ) return p; }
		// then out sideways (2026-12-21: letting go of a shelf left her capsule 6 cm into the shelf under her hands; the last free place was from
		// before the climb, 2.3 m lower): eight ways round, 2 cm steps, up to 0.32 m
		for ( float d = 0.02f; d <= 0.32f; d += 0.02f )
			for ( int k = 0; k < 8; k++ ) { var p = at + Rotation.FromYaw( k * 45 ).Forward * d * Metre; if ( !Sweep( p, p + Vector3.Up * 0.01f ).Run().StartedSolid ) return p; }
		return lastFree ?? at;
	}
}
