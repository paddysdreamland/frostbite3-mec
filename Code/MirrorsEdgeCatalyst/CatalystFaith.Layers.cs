using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Where other worlds than Catalyst's join on. The files beside this one are Faith as the game has her; what s&box needs on top (things that move under
// her, ladders that are triggers, capsules that end up inside something) is a layer over them in Code/Compat/Sbox, and what one other mount needs
// (Half-Life's ladder textures) a small one of its own beside it (Code/Compat/GoldSrc). They are parts of this class that fill in the methods below:
// a method nobody fills in is not called, so without Code/Compat Faith still builds, with the game's rules alone. The rules here ask nothing about
// s&box or a mount, they are only handed facts: a line, a floor, a place.
public sealed partial class CatalystFaithMode
{
	/// <summary>What she takes hold of (<see cref="LayerHolds"/>).</summary>
	enum Holding { Ledge, NextLedge, Obstacle, Wall }

	/// <summary>The mode starts anew.</summary>
	partial void LayerReset();
	/// <summary>A step begins: she is where others may have put her since the last one.</summary>
	partial void LayerBeforeStep();
	/// <summary>Before her own way this step. Not null: the step is this, and her own way is left out.</summary>
	partial void LayerBeforeMove( float dt, ref Vector3? instead );
	/// <summary>Her own way this step (units a second), before it is swept.</summary>
	partial void LayerWish( float dt, ref Vector3 wish );
	/// <summary>After the step: she is where it took her.</summary>
	partial void LayerAfterMove();

	/// <summary>She takes hold of a ledge, reaches for the next one, vaults an obstacle or runs on a wall: the thing and the collider it is on.</summary>
	partial void LayerHolds( Holding what, GameObject thing, Collider shape );
	/// <summary>Her hands are on the ledge she reached for.</summary>
	partial void LayerReached();
	/// <summary>From the ledge she hangs on she goes over it (the heave's vault).</summary>
	partial void LayerOverLedge();
	/// <summary>She lands: her velocity along the floor (metres a second).</summary>
	partial void LayerLands( ref Vector3 flat );

	/// <summary>What her capsule found under her, swept from `from` by `way`.</summary>
	partial void LayerFloor( Vector3 from, Vector3 way, ref SceneTraceResult floor );
	/// <summary>A sweep of her capsule about to be made.</summary>
	partial void LayerSweep( ref SceneTrace sweep );
	/// <summary>Before her step is swept from where she is; it may be put right.</summary>
	partial void LayerBeforeSweeps( ref Vector3 here );
	/// <summary>A sweep of her step from `at` by `left` started inside something (<see cref="lastHit"/>: what the one before it met); another may take its place.</summary>
	partial void LayerInside( ref Vector3 at, Vector3 left, ref SceneTraceResult sweep );
	/// <summary>A driver puts her somewhere without a sweep of its own: whether there is room for her.</summary>
	partial void LayerFits( Vector3 place, ref bool fits );
	/// <summary>A driver on a ladder or pipe put her from `from` to `to` this step.</summary>
	partial void LayerPlaced( Vector3 from, Vector3 to );
	/// <summary>Where she is shown, `part` of the way from the step before the last to the last.</summary>
	partial void LayerShown( float part, ref Vector3 place );
	/// <summary>She lets go of a bar, hanging or standing at `place`, or of a zip line.</summary>
	partial void LayerLeftBar( Vector3 place );

	/// <summary>The nearest ladder or pipe line to a query's centre (s&amp;box units): Catalyst's own if it has one, nearer ones from elsewhere may take its place.</summary>
	partial void LayerLine( Vector3 centre, float radius, bool ladders, bool pipes, CatalystRails.Line skip, ref CatalystRails.Hit? hit );
	/// <summary>Her third-person pose after the game's own foot placement (<see cref="modelFeet"/>).</summary>
	partial void LayerFeet( float dt );

	/// <summary>The spline queries' nearest ladder or pipe.</summary>
	CatalystRails.Hit? NearestLine( Vector3 centre, float radius, bool ladders, bool pipes, CatalystRails.Line skip )
	{
		var hit = CatalystRails.Nearest( centre, radius, ladders, pipes, skip ); LayerLine( centre, radius, ladders, pipes, skip, ref hit ); return hit;
	}
}
