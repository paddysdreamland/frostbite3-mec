using System;
using System.IO;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// One of the city's people as something to spawn: stands about and plays what the standing crowds play, by itself. Tagged "npc",
/// so that Sandbox lists it under NPCs; it has no mind of its own. Catalyst's crowds have no collision, but
/// something spawned has to be picked up and removed again, so it gets a capsule that stays upright.
/// </summary>
public sealed class CrowdPersonLoader : ResourceLoader<CatalystMount>
{
	readonly string blueprint;
	readonly BlueprintModelLoader modelLoader;

	public CrowdPersonLoader( string blueprint, BlueprintModelLoader modelLoader )
	{
		this.blueprint = blueprint; this.modelLoader = modelLoader;
		Tags.Add( "npc" );
	}

	/// <summary>The crowd's outfits: characters/male/midcaste_crowd/..., and the few-triangle pedestrians for far off.</summary>
	public static bool Handles( string blueprint ) => blueprint.StartsWith( "characters/", StringComparison.OrdinalIgnoreCase )
		&& (blueprint.Contains( "_crowd/", StringComparison.OrdinalIgnoreCase ) || blueprint.Contains( "/pedestrian/", StringComparison.OrdinalIgnoreCase ));

	/// <summary>Catalyst's name for it in words. Men and women share some, so women's say so.</summary>
	static string Title( string blueprint )
	{
		var words = blueprint[(blueprint.LastIndexOf( '/' ) + 1)..].Split( '_', StringSplitOptions.RemoveEmptyEntries ).Select( w => char.ToUpperInvariant( w[0] ) + w[1..] );
		string title = string.Join( ' ', words );
		return blueprint.Contains( "/female/", StringComparison.OrdinalIgnoreCase ) && !title.Contains( "female", StringComparison.OrdinalIgnoreCase ) ? title + " (Female)" : title;
	}

	protected override async Task<object> LoadAsync()
	{
		if ( await modelLoader.GetOrCreate() is not Model { IsError: false } model ) throw new InvalidDataException( $"{blueprint}: model failed to build" );
		var standing = Crowds.StandingClips( Host.Frostbite, blueprint );
		var clips = Enumerable.Range( 0, model.AnimationCount ).Select( i => Host.CrowdClips.Find( model.GetAnimationName( i ) ) ).Where( c => c is { Speed: <= 0 } ).ToList();
		var clip = clips.FirstOrDefault( c => standing.Contains( c.Controller ) ) ?? clips.FirstOrDefault();
		string title = Title( blueprint );

		var builder = new PrefabBuilder().WithName( Path ).WithMetadata( "Title", title ).WithMetadata( "Group", Host.Title ).WithMetadata( "PreviewModel", modelLoader.Path );
		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false;
			var go = new GameObject( true, title ) { NetworkMode = NetworkMode.Object };
			// on the spot and looking ahead, wherever the clip has it stand
			var figure = new GameObject( go, true, "figure" );
			if ( clip is not null )
			{
				var turn = Rotation.LookAt( MeshSetModelLoader.ToSbox( clip.Facing ), Vector3.Up ).Inverse;
				figure.LocalRotation = turn; figure.LocalPosition = turn * MeshSetModelLoader.ToSbox( clip.Middle ) * -MeshSetModelLoader.MetresToUnits;
			}
			var renderer = figure.AddComponent<SkinnedModelRenderer>();
			renderer.UseAnimGraph = false;
			renderer.Model = model;
			renderer.RenderType = ModelRenderer.ShadowRenderType.Off;      // the models bring a soft shadow of their own, see CatalystCrowds
			if ( clip is not null ) { renderer.Sequence.Name = clip.Name; go.AddComponent<CatalystCrowdPerson>(); }

			float height = model.Bounds.Maxs.z - MeshSetModelLoader.Reach, radius = 0.25f * MeshSetModelLoader.MetresToUnits;
			var capsule = go.AddComponent<CapsuleCollider>();
			capsule.Radius = radius; capsule.Start = Vector3.Up * radius; capsule.End = Vector3.Up * MathF.Max( radius, height - radius );
			var body = go.AddComponent<Rigidbody>();
			body.Locking = new PhysicsLock { Pitch = true, Roll = true };
			body.AngularDamping = 10;
			body.MassOverride = 75;
		}
		return builder.Create();
	}
}

/// <summary>Starts a spawned person somewhere in its animation, so that a group of them doesn't move as one.</summary>
[Title( "Catalyst Crowd Person" ), Category( "Catalyst" ), Icon( "person" )]
[Alias( "Catalyst.CrowdPerson" )]
public sealed class CatalystCrowdPerson : Component
{
	bool started;

	protected override void OnUpdate()
	{
		if ( started || GetComponentInChildren<SkinnedModelRenderer>() is not { } renderer || !renderer.SceneModel.IsValid() ) return;
		// from its id, so that everyone in the game sees the same
		float length = renderer.Sequence.Duration;
		if ( length > 0 ) renderer.Sequence.Time = new Random( Id.GetHashCode() ).NextSingle() * length;
		started = true;
	}
}
