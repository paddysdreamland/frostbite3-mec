using System;
using System.Linq;
using Sandbox;
using Sandbox.Mapping;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// One of Catalyst's doors: s&amp;box's own <see cref="Door"/> for the hinge and the use key, and running into it, which is how Faith goes
/// through them. The leaf's hinge is where its model's origin is. Sliding lift doors and the ones the story opens stay shut.
/// The game has some open from one side only; here they all open from both. In multiplayer everybody opens their own: the city is not networked.
/// </summary>
[Alias( "Catalyst.CatalystDoor" )]
public sealed class CatalystDoor : Component
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	Door door; BBox leaf; TimeUntil look;

	public static void Hang( GameObject leaf ) => leaf.AddComponent<CatalystDoor>();

	protected override void OnStart()
	{
		leaf = GameObject.GetBounds();
		door = AddComponent<Door>( false ); door.TargetAngle = 95; door.Speed = 220; door.AutoClose = true; door.AutoCloseDelay = 5; door.Enabled = true;
	}

	protected override void OnFixedUpdate()
	{
		if ( !door.IsValid() || !look || door.State != Door.DoorState.Closed ) return;
		look = 0.1f; door.Speed = 220; if ( Scene.Camera is not { } camera || camera.WorldPosition.Distance( leaf.Center ) > 8 * Metre ) { look = 0.5f; return; }
		foreach ( var player in Scene.GetAllComponents<PlayerController>() )
		{
			if ( player.IsProxy ) continue; var at = player.WorldPosition + Vector3.Up * Metre; var to = leaf.ClosestPoint( at ) - at; var pace = player.Velocity.WithZ( 0 );
			// at a run, towards it, and about to touch it
			if ( pace.Length < 4 * Metre || to.Length > 1.2f * Metre || pace.Normal.Dot( (leaf.Center - at).WithZ( 0 ).Normal ) < 0.5f ) continue;
			door.Speed = 500; door.Open( player.GameObject ); return;
		}
	}
}
