using System;
using Sandbox;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// One of Catalyst's doors: the use key opens and shuts it, and so does running into it, which is how Faith goes through them. The leaf's
/// hinge is where its model's origin is. Sliding lift doors and the ones the story opens stay shut. The game has some open from one side
/// only; here they all open from both.
///
/// The swing is the mount's own and not s&amp;box's Door component: that one opens on the host alone, and every player has a city of their
/// own that the host knows nothing of, so for whoever had joined no door opened (2026-12-23). Each machine swings its own leaf here, and
/// tells the others which one it was by where it hangs, the one thing that is the same for everybody.
/// </summary>
[Alias( "Catalyst.CatalystDoor" )]
public sealed class CatalystDoor : Component, Component.IPressable
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	// ours: the swing in degrees, how fast at a push and at a run in degrees a second, and how long it stays open in seconds
	const float Swing = 95, Push = 220, Barge = 500, StaysOpen = 5;

	Transform shut, hangs;   // the leaf when shut: in its parent, and in the world
	BBox leaf; TimeUntil look; TimeSince used;
	bool open; float side = 1, speed = Push, along;   // along: 0 shut, 1 open

	public static void Hang( GameObject leaf ) => leaf.AddComponent<CatalystDoor>();

	protected override void OnStart()
	{
		leaf = GameObject.GetBounds(); shut = LocalTransform; hangs = WorldTransform;
	}

	bool Rests => along == (open ? 1 : 0);

	bool IPressable.CanPress( IPressable.Event e ) => Rests;
	bool IPressable.Press( IPressable.Event e )
	{
		if ( !Rests || !e.Source.IsValid() ) return false;
		Use( !open, e.Source.WorldPosition, Push ); return true;
	}
	IPressable.Tooltip? IPressable.GetTooltip( IPressable.Event e ) => new IPressable.Tooltip( open ? "Close" : "Open", "touch_app", "" );

	/// <summary>Open or shut it for everybody; it opens away from whoever stands at <paramref name="from"/>.</summary>
	void Use( bool opens, Vector3 from, float pace ) =>
		Used( hangs.Position, hangs.Rotation, opens, Vector3.Dot( from - hangs.Position, hangs.Rotation.Forward ) > 0 ? -1 : 1, pace );

	/// <summary>On every machine: the leaf that hangs there. Where that part of the city isn't loaded there is none, and it is shut again by the time it could be seen.</summary>
	[Rpc.Broadcast( NetFlags.Reliable )]
	static void Used( Vector3 at, Rotation turned, bool opens, float way, float pace )
	{
		if ( Game.ActiveScene is not { } scene ) return;
		foreach ( var door in scene.GetAllComponents<CatalystDoor>() )
			if ( door.hangs.Position.Distance( at ) < 1 && door.hangs.Rotation.Distance( turned ) < 2 ) { door.Goes( opens, way, pace ); return; }
	}

	void Goes( bool opens, float way, float pace )
	{
		if ( open == opens ) return;
		if ( opens && along == 0 ) side = way < 0 ? -1 : 1;
		open = opens; speed = Math.Clamp( pace, Push, Barge ); used = 0;
	}

	protected override void OnFixedUpdate()
	{
		if ( !Rests )
		{
			along = Math.Clamp( along + (open ? 1 : -1) * speed / Swing * Time.Delta, 0, 1 );
			LocalTransform = shut.WithRotation( Rotation.FromAxis( Vector3.Up, side * Swing * along * along * (3 - 2 * along) ) * shut.Rotation );
			return;
		}
		// each machine shuts its own again: nobody has to be told
		if ( open ) { if ( used > StaysOpen ) Goes( false, side, Push ); return; }

		if ( !look ) return;
		look = 0.1f; if ( Scene.Camera is not { } camera || camera.WorldPosition.Distance( leaf.Center ) > 8 * Metre ) { look = 0.5f; return; }
		foreach ( var player in Scene.GetAllComponents<PlayerController>() )
		{
			if ( player.IsProxy ) continue; var at = player.WorldPosition + Vector3.Up * Metre; var to = leaf.ClosestPoint( at ) - at; var pace = (player.GetComponent<CatalystFaithMode>() is { Active: true } faith ? faith.Pace : player.Velocity).WithZ( 0 );
			// at a run, towards it, and about to touch it
			if ( pace.Length < 4 * Metre || to.Length > 1.2f * Metre || pace.Normal.Dot( (leaf.Center - at).WithZ( 0 ).Normal ) < 0.5f ) continue;
			Use( true, player.WorldPosition, Barge ); return;
		}
	}
}
