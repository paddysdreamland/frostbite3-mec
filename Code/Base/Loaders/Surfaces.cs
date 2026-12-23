using System;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.Base;

/// <summary>A SoundWaveAsset as a sound event: one of its variations at random, as the game plays them.</summary>
public class SoundWaveLoader( string wave ) : ResourceLoader<GameMount>
{
	protected override object Load() => Make( Host, wave );

	internal static SoundEvent Make( GameMount host, string wave )
	{
		var files = new List<SoundFile>();
		if ( !Application.IsDedicatedServer )
			foreach ( var samples in Sounds.Read( host.Frostbite, wave ) )
			{
				var bytes = new byte[samples.Data.Length * 2];
				for ( int i = 0; i < samples.Data.Length; i++ ) { bytes[i * 2] = (byte)samples.Data[i]; bytes[i * 2 + 1] = (byte)(samples.Data[i] >> 8); }
				files.Add( SoundFile.FromPcm( $"mount://{host.Ident}/{wave}_{files.Count:00}.vsnd", bytes, new() { Channels = samples.Channels, Rate = (uint)samples.Rate, Bits = 16 } ) );
			}
		return new SoundEvent { Sounds = files, SelectionMode = SoundEvent.SoundSelectionMode.Random };
	}
}

/// <summary>A part of an enemy's ragdoll: s&amp;box's flesh, for what is heard and seen of it, with the grip and bounce the game gives the part (MeshSetModelLoader.Flesh).</summary>
public class RagdollSurfaceLoader( float friction, float restitution ) : ResourceLoader<GameMount>
{
	// Our "nothing" for a sound s&box would otherwise fill in (user, 2026-12-19): a few samples of silence, at no volume. An event without any sound
	// still made it log "Couldn't play scrape sound" for every scrape.
	static SoundEvent quiet;
	SoundEvent Quiet => quiet ??= new SoundEvent { Sounds = new() { SoundFile.FromPcm( $"mount://{Host.Ident}/sounds/catalyst_silence.vsnd", new byte[128], new() { Channels = 1, Rate = 44100, Bits = 16 } ) }, Volume = 0 };
	protected override object Load()
	{
		var like = GameResource.Load<Surface>( "surfaces/flesh.surface" ) ?? GameResource.Load<Surface>( "surfaces/default.surface" );
		return new Surface
		{
			Description = $"Catalyst ragdoll, friction {friction}, restitution {restitution}", BaseSurface = "surfaces/flesh.surface", AudioSurface = like.AudioSurface,
			Friction = friction, Elasticity = restitution, Density = like.Density, RollingResistance = like.RollingResistance, BounceThreshold = like.BounceThreshold,
			FluidLinearDrag = like.FluidLinearDrag, FluidAngularDrag = like.FluidAngularDrag, ScrapeEffects = like.ScrapeEffects, PrefabCollection = like.PrefabCollection,
			// nothing of s&box's heard when a part hits or scrapes something (user, 2026-12-19): sounds that play nothing, so that flesh's, the base
			// surface's (impact-melee-flesh), are not taken in their place. The thud when a body comes to rest is the mount's own (CatalystCorpse).
			SoundCollection = new() { ImpactHard = Quiet, ImpactSoft = Quiet, ScrapeRough = Quiet, ScrapeSmooth = Quiet },
		};
	}
}
