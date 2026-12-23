using System;
using System.Linq;
using Sandbox;
using Sandbox.Rendering;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// What somebody sees who is struck by one of Catalyst's enemies: for four tenths of a second the picture goes red from the side the blow came
/// from (Faith_HitEffect_Prefab). It is on the camera of whoever is struck and nowhere else. The game also slows the world down for a moment;
/// that is left out, since nobody plays alone here.
/// </summary>
[Alias( "Catalyst.CatalystStruck" )]
public sealed class CatalystStruck : BasePostProcess
{
	static Material material; static Texture masks; readonly CommandList pass = new( "Catalyst Struck" );
	RealTimeSince since = 100; bool critical; Vector3 from;

	/// <summary>The curves of the prefab's two sequences, in seconds: how much of it there is.</summary>
	static readonly (float At, float Value)[] Blow = [(0, 0), (0.06f, 1), (0.175f, 0.7f), (0.4f, 0)], Worse = [(0, 0), (0.1f, 1), (0.249f, 0.7f), (0.6f, 0)];
	static float Now( (float At, float Value)[] curve, float t ) { for ( int i = 1; i < curve.Length; i++ ) if ( t < curve[i].At ) { float s = (t - curve[i - 1].At) / (curve[i].At - curve[i - 1].At); s = s * s * (3 - 2 * s); return curve[i - 1].Value + (curve[i].Value - curve[i - 1].Value) * s; } return 0; }

	/// <summary>Somebody on this machine has been struck, or somebody else has and there is nothing to show.</summary>
	internal static void Show( CatalystMount host, GameObject who, Vector3 from, bool critical, bool shot = false )
	{
		if ( Application.IsHeadless || !who.IsValid() || who.IsProxy || who.Root.GetComponentInChildren<PlayerController>() is not { } p || !p.IsValid() || p.IsProxy || who.Scene.Camera is not { } camera || !camera.IsValid() ) return;
		var s = camera.GetComponent<CatalystStruck>(); if ( !s.IsValid() ) { s = camera.AddComponent<CatalystStruck>(); s.Flags |= ComponentFlags.NotSaved | ComponentFlags.NotNetworked; }
		masks ??= host?.LoadTexture( "fx/ve/textures/fx_ve_screenmasks" ); s.since = 0; s.critical = critical; s.from = from;
		// a pad shakes with it: the two motors and the time are the game's as well
		if ( shot ) { Input.TriggerHaptics( 0.7f, 0.7f, 0, 0, 250 ); s.shot = 0; s.wags = Game.Random.Float( 20, 50 ); } else Input.TriggerHaptics( 0.8f, 0.4f, 0, 0, 230 );
	}

	/// <summary>
	/// A bullet shakes the view as well, which a blow does not (PamCameraShake): to the sides and over by up to 0.05, ten times a second, and up and
	/// down by as much in a wave that dies away, all within three tenths of a second. Taken as radians, for in degrees nobody would see it.
	/// </summary>
	RealTimeSince shot = 100; float wags; Rotation shaken = Rotation.Identity, left1; const float Shakes = 0.3f, By = 0.05f * 180 / MathF.PI;
	protected override void OnPreRender()
	{
		// what is left of the shake before goes first, unless somebody has turned the camera since
		if ( shaken != Rotation.Identity && WorldRotation.Distance( left1 ) < 0.01f ) WorldRotation *= shaken.Inverse; shaken = Rotation.Identity; if ( shot > Shakes ) return; float t = shot, dies = 1 - t / Shakes;
		shaken = Rotation.From( MathF.Sin( t * wags ) * By * dies, (Sandbox.Utility.Noise.Perlin( t * 10, 3.7f ) * 2 - 1) * By * dies, (Sandbox.Utility.Noise.Perlin( t * 10, 91.3f ) * 2 - 1) * By * dies ); WorldRotation *= shaken; left1 = WorldRotation;
	}

	public override void Render()
	{
		float much = Now( critical ? Worse : Blow, since ); if ( much <= 0.001f ) return; material ??= Material.FromShader( "shaders/mec/struck.shader" ); if ( !material.IsValid() ) return;
		var way = (from - Camera.WorldPosition).WithZ( 0 ).Normal; var seen = Camera.WorldRotation; float left = Vector3.Dot( way, seen.Left.WithZ( 0 ).Normal ), ahead = Vector3.Dot( way, seen.Forward.WithZ( 0 ).Normal );
		Attributes.Set( "Struck", much ); Attributes.Set( "Critical", critical ? 1f : 0f ); Attributes.Set( "StruckFrom", new Vector2( left, ahead ) ); Attributes.Set( "Masked", masks.IsValid() ? 1f : 0f ); if ( masks.IsValid() ) Attributes.Set( "ScreenMasks", masks );
		pass.Reset(); pass.Attributes.GrabFrameTexture( "ColorBuffer" ); pass.Blit( material, Attributes ); InsertCommandList( pass, Stage.AfterPostProcess, 50, "Catalyst Struck" );
	}
}
