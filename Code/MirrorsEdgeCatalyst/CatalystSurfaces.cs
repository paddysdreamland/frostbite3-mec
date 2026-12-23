using System;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// One of the game's physics materials as a surface: its friction and bounce, and the footsteps Faith has on it. What the
/// game has no counterpart for here (impacts, bullet holes, weight) comes from the engine's surface of the same kind.
/// </summary>
public class SurfaceLoader( PhysicsMaterial material ) : ResourceLoader<CatalystMount>
{
	protected override object Load()
	{
		var (kind, audio) = Kind( material.Sound );
		string basePath = $"surfaces/{kind}.surface";
		var like = GameResource.Load<Surface>( basePath ) ?? GameResource.Load<Surface>( "surfaces/default.surface" );
		var sounds = like.SoundCollection;
		if ( Host.LoadFootstep( "run", material.Sound ) is { } run ) sounds.FootLeft = sounds.FootRight = run;
		if ( Host.LoadFootstep( "land", material.Sound ) is { } land ) sounds.FootLand = land;
		if ( Host.LoadFootstep( "launch", material.Sound ) is { } launch ) sounds.FootLaunch = launch;

		return new Surface
		{
			Description = $"Physics material {material.Index}, sound {material.Sound}",
			BaseSurface = basePath,
			AudioSurface = audio,
			Friction = material.Friction ?? like.Friction,
			Elasticity = material.Restitution ?? like.Elasticity,
			Density = like.Density,
			RollingResistance = like.RollingResistance,
			BounceThreshold = like.BounceThreshold,
			FluidLinearDrag = like.FluidLinearDrag,
			FluidAngularDrag = like.FluidAngularDrag,
			ScrapeEffects = like.ScrapeEffects,
			PrefabCollection = like.PrefabCollection,
			SoundCollection = sounds,
		};
	}

	/// <summary>The game's number for how a floor sounds; for one of s&amp;box's own the one that comes nearest.</summary>
	internal static int Number( Surface ground )
	{
		if ( ground?.Description is { } told && told.LastIndexOf( "sound " ) is >= 0 and var at && int.TryParse( told[(at + 6)..], out int n ) ) return n; string name = ground?.ResourceName ?? "";
		return name.Contains( "metal" ) ? 20 : name.Contains( "wood" ) ? 50 : name.Contains( "glass" ) ? 10 : name.Contains( "plastic" ) ? 30 : name.Contains( "fabric" ) || name.Contains( "carpet" ) ? 40 : name.Contains( "water" ) ? 60 : name.Contains( "dirt" ) || name.Contains( "grass" ) || name.Contains( "gravel" ) ? 5 : 0;
	}

	/// <summary>The game's number for the material itself; 0, which is none in particular, for anything that is not from the game.</summary>
	internal static int Material( Surface what ) => what?.Description is { } told && told.StartsWith( "Physics material " ) && int.TryParse( told["Physics material ".Length..].Split( ',' )[0], out int n ) ? n : 0;

	/// <summary>The sound numbers go by tens; which is which is told by the footsteps they have.</summary>
	static (string, AudioSurface) Kind( int sound ) => sound switch
	{
		4 => ("ceramic", AudioSurface.Marble),
		5 => ("dirt", AudioSurface.Gravel),
		6 => ("default", AudioSurface.Asphalt),
		>= 10 and < 20 => ("glass", AudioSurface.Glass),
		21 => ("metal.sheet", AudioSurface.Metal),
		>= 20 and < 30 => ("metal", AudioSurface.Metal),
		32 or 34 => ("plastic.sheet", AudioSurface.Curtain),    // tarpaulin, bin bags
		>= 30 and < 40 => ("plastic", AudioSurface.Generic),
		>= 40 and < 50 => ("fabric", AudioSurface.Fabric),
		>= 50 and < 60 => ("wood", AudioSurface.Wood),
		60 => ("water", AudioSurface.Water),
		_ => ("default", AudioSurface.Concrete),
	};
}

/// <summary>
/// Faith's footstep for one sound number, as loud as the game has it beside the others. Her footstep patch (faith_footplant, 76 dB) has
/// EnableHdr off on both its outputs, Gain 0 and MinDistance 2: the game's mix plays her steps as they are recorded, not in the HDR window
/// (read 2026-12-22). Before, ours: a quarter of that, for the 76 dB taken as a level under everything else (steps boomed in most mounts,
/// user report 2026-12-16).
/// </summary>
public class FootstepLoader( string movement, int sound ) : ResourceLoader<CatalystMount>
{
	/// <summary>The user's trim on her steps: 1 is as the game plays them (the recordings as they are, times the patch's own level for the material).</summary>
	[ConVar( "mec_footstep_volume", Saved = true, Help = "Trim on Faith's footsteps over the game's own mix: 1 is the game's" )]
	public static float Share { get => share; set { share = value; Refresh(); } }
	/// <summary>Every step made so far at its volume again: her trim, its level for the material, and the mount's master volume (mec_volume).</summary>
	internal static void Refresh() { lock ( made ) foreach ( var (step, level) in made ) step.Volume = share * level * SoundLevels.Master; }
	static float share = 1;
	static readonly List<(SoundEvent Step, float Level)> made = new();
	internal static void Clear() { lock ( made ) made.Clear(); }

	internal static (string[] Waves, float[] Levels) Table( FaithFootsteps m, string movement ) => movement switch { "run" => (m.Run, m.RunLevel), "walk" => (m.Walk, m.WalkLevel), "land" => (m.Land, m.LandLevel), _ => (m.Launch, m.LaunchLevel) };

	protected override object Load()
	{
		var (waves, levels) = Table( Host.Footsteps, movement );
		var wave = Host.LoadSound( waves[sound] ) ?? throw new System.IO.InvalidDataException( $"no {movement} step for sound {sound}" );
		float level = sound < levels.Length ? levels[sound] : 1;
		var step = new SoundEvent { Sounds = wave.Sounds, SelectionMode = SoundEvent.SoundSelectionMode.Random, Volume = share * level * SoundLevels.Master };
		lock ( made ) made.Add( (step, level) );
		return step;
	}
}
