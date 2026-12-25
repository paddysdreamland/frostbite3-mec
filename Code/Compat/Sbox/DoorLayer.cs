using System;
using Sandbox;

using Frostbite3.MirrorsEdgeCatalyst.Data;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The s&box layer: Catalyst's doors for players who are not Faith. The use key opens one as hers does, with the door's half of that move alone:
// nobody is taken to the door or held by it. Running into one barges it. What this adds to the game's doors is all here: an open one can be shut
// with the use key too (the game's own shutting, which there only missions ask for), and one that is barged lets them through while it flies open.
public sealed partial class PamAntDrivenMeshPartsEntity : Component.IPressable
{
	/// <summary>Ours: how fast somebody runs into it to barge it, metres a second, and how long before they would touch it that begins.</summary>
	const float BargeSpeed = 4, BargeAhead = 0.12f;

	/// <summary>Faith opens doors herself (CatalystFaith.Doors.cs).</summary>
	static bool IsFaith( Component who ) => who.IsValid() && who.GetComponent<CatalystFaithMode>() is { Active: true };

	bool Shuts => State == States.IsOpen && Works;
	bool IPressable.CanPress( IPressable.Event e ) => !IsFaith( e.Source ) && (Shuts || e.Source.IsValid() && Opens( e.Source.WorldPosition, out _ ));
	bool IPressable.Press( IPressable.Event e )
	{
		if ( !e.Source.IsValid() || IsFaith( e.Source ) ) return false;
		if ( Shuts ) { ForceClose(); return true; }
		if ( !Opens( e.Source.WorldPosition, out bool left ) || MoveFor( left, AntDoor.Use ) is not { } move ) return false;
		Do( move, move.Stirs ); return true;   // from where her hand is on it: before that it waits for her
	}
	IPressable.Tooltip? IPressable.GetTooltip( IPressable.Event e ) => IsFaith( e.Source ) ? null : new IPressable.Tooltip( Shuts ? "Close" : "Open", "touch_app", "" );

	partial void LayerStep()
	{
		if ( State != States.IsClosed || Data is null ) return;
		foreach ( var player in Scene.GetAllComponents<PlayerController>() )
		{
			if ( player.IsProxy || IsFaith( player ) ) continue;
			var pace = player.Velocity.WithZ( 0 ); if ( pace.Length < BargeSpeed * Metre ) continue;
			// the way they run meets the leaf that soon (the shut leaf lies along the space's right, 1.13 m long and 2.5 m high)
			var at = Space.PointToLocal( player.WorldPosition ); var way = Space.Rotation.Inverse * pace; if ( at.z < -Metre || at.z > 2 * Metre || at.x * way.x >= 0 ) continue;
			float touches = (MathF.Abs( at.x ) - player.BodyRadius) / MathF.Abs( way.x ), along = at.y + way.y * MathF.Max( touches, 0 );
			if ( touches > BargeAhead || along > 0 || along < -1.13f * Metre || MathF.Abs( way.x ) < 0.5f * pace.Length ) continue;
			if ( Opens( player.WorldPosition, out bool left ) && MoveFor( left, AntDoor.Barge ) is { } move ) { Do( move, move.Swings ); return; }
		}
	}

	bool letsThrough;
	partial void LayerMoves( bool begins )
	{
		bool lets = begins && move?.Pair is not null && move.Name.Contains( "Barge" ); if ( lets == letsThrough ) return; letsThrough = lets;
		foreach ( var c in GetComponents<Collider>() ) c.IsTrigger = lets;
	}
}
