using System;
using System.Runtime.CompilerServices;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// What is under a player's feet, asked as the game asks it: with a ray onto the shapes that are there for rays. A player
/// stands on collision, which is coarser, and s&amp;box goes by that. A roof can be one piece of concrete to stand on and have
/// gravel, concrete and a grating to walk over.
/// </summary>
[Alias( "Catalyst.CatalystFootsteps" )]
public sealed class CatalystFootsteps : GameObjectSystem<CatalystFootsteps>
{
	// alive as long as the model
	static readonly ConditionalWeakTable<Model, RaycastSkin> skins = new();

	internal static void Remember( Model model, RaycastSkin skin ) { if ( model is not null && skin is not null ) skins.AddOrUpdate( model, skin ); }

	/// <summary>From a little above the feet to a little below them, in units: a step of a stair up, and down through the game's boxes that smooth stairs.</summary>
	const float Above = 12, Below = 24;

	sealed class Step { public Vector3 Feet; public GameObject Ground; public Surface Surface; }
	readonly ConditionalWeakTable<PlayerController, Step> steps = new();

	public CatalystFootsteps( Scene scene ) : base( scene )
	{
		// after the player has looked for the ground, before its feet make a sound
		Listen( Stage.FinishFixedUpdate, 10, Tick, "Catalyst.Footsteps" );
	}

	static bool Ours( Surface surface ) => surface?.ResourcePath?.StartsWith( $"mount://{CatalystMount.MountIdent}/surfaces/", StringComparison.OrdinalIgnoreCase ) == true;

	void Tick()
	{
		foreach ( var player in Scene.GetAllComponents<PlayerController>() )
		{
			if ( !player.GroundObject.IsValid() || !Ours( player.GroundSurface ) ) continue;
			var step = steps.GetOrCreateValue( player ); var feet = player.WorldPosition;
			if ( step.Surface is null || step.Ground != player.GroundObject || step.Feet.Distance( feet ) > 1 )
			{
				step.Feet = feet; step.Ground = player.GroundObject;
				step.Surface = Under( player, out _ ) ?? player.GroundSurface;
			}
			player.GroundSurface = step.Surface;
		}
	}

	/// <summary>The surface a ray finds under a player. Null when there is nothing there but what they stand on the edge of.</summary>
	static Surface Under( PlayerController player, out GameObject on )
	{
		var feet = player.WorldPosition; var up = player.WorldRotation.Up;
		var from = feet + up * Above; var to = feet - up * Below; float near = Above / (Above + Below);
		Surface best = null; float least = float.MaxValue; GameObject found = null;

		void Look( GameObject thing, Surface hit, float at )
		{
			if ( !thing.IsValid() ) return;
			if ( thing.GetComponent<ModelCollider>()?.Model is { } model && skins.TryGetValue( model, out var skin ) )
			{
				var place = thing.WorldTransform;
				if ( skin.Meet( ToFrostbite( place.PointToLocal( from ) ), ToFrostbite( place.PointToLocal( to ) ), near ) is not { } met || MathF.Abs( met.At - near ) >= least ) return;
				least = MathF.Abs( met.At - near ); found = thing;
				best = Mounted?.GetSurface( met.Material );
			}
			// an invisible box without a material of its own covers things that have one
			else if ( Ours( hit ) && MathF.Abs( at - near ) < least && !(thing.GetComponent<BoxCollider>().IsValid() && hit.ResourcePath.EndsWith( "/material_0.surface" )) )
			{
				least = MathF.Abs( at - near ); found = thing; best = hit;
			}
		}

		foreach ( var hit in player.Scene.Trace.Ray( from, to ).IgnoreGameObjectHierarchy( player.GameObject ).RunAll() ) if ( hit.Hit ) Look( hit.GameObject, hit.Surface, hit.Fraction );
		Look( player.GroundObject, null, 0 );
		on = found;
		return best;
	}

	static CatalystMount Mounted => Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) as CatalystMount;

	static System.Numerics.Vector3 ToFrostbite( Vector3 v ) => new System.Numerics.Vector3( v.y, v.z, v.x ) / MeshSetModelLoader.MetresToUnits;

	/// <summary>For reports: what the players here stand on, and what their steps go by.</summary>
	[ConCmd( "mec_ground" )]
	public static void Report()
	{
		foreach ( var player in Game.ActiveScene?.GetAllComponents<PlayerController>() ?? [] )
		{
			var surface = Under( player, out var on );
			Log.Info( $"{player.GameObject.Name} at {player.WorldPosition}: stands on {player.GroundObject?.Name ?? "nothing"}, steps on {on?.Name ?? "the same"}, {surface?.ResourceName ?? player.GroundSurface?.ResourceName}, {(surface ?? player.GroundSurface)?.SoundCollection.FootLeft?.ResourceName}" );
		}
	}
}
