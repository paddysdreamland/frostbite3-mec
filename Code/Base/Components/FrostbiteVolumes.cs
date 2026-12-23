using System;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Rendering;

namespace Frostbite3.Base;

/// <summary>
/// The lit haze of the city on a camera: 656 glowing balls round lamps, over courtyards and above the skyline (SimpleVolumetricsEntityData). The game draws
/// each over everything else that is there, as bright as the haze is thick between the eye and whatever is behind it; up to sixty-four at a time, and so
/// does this, in one pass. See mec/volumes.shader for how thick that is.
/// </summary>
[Hide]
[Alias( "Catalyst.CatalystVolumes", "Frostbite3.MirrorsEdgeCatalyst.CatalystVolumes" )]
public sealed class FrostbiteVolumes : BasePostProcess
{
	const float Metre = MeshSetModelLoader.MetresToUnits; const int Most = 64;
	static Material material; readonly RenderAttributes look = new(); readonly GpuBuffer<Vector4>[] frames = new GpuBuffer<Vector4>[3]; int frame;
	readonly Vector4[] packed = new Vector4[Most * 2]; readonly List<(float Seen, Vector4 Where, Vector4 Glows)> found = new();

	/// <summary>How many were drawn in the last picture.</summary>
	public int Shown { get; private set; }

	public override void Render()
	{
		Shown = 0; if ( Scene.GetAllComponents<FrostbiteLevel>().FirstOrDefault() is not { Volumetrics: true, VolumetricsStrength: > 0, Balls.Count: > 0 } level || !Camera.IsValid() ) return;
		var eye = Camera.WorldPosition; var ahead = Camera.WorldRotation.Forward; float wide = Camera.ScreenRect.Height > 0 ? Camera.ScreenRect.Width / Camera.ScreenRect.Height : 16 / 9f;
		// the half angle from the middle of the picture to its corner; what lies wholly outside that cone is left out
		float up = MathF.Tan( Camera.FieldOfView * MathF.PI / 360 ) / wide, corner = MathF.Atan( up * MathF.Sqrt( 1 + wide * wide ) ); found.Clear();
		foreach ( var all in level.Balls.Values ) foreach ( var b in all )
		{
			float on = level.GroupNow( b.Group ); if ( on <= 0.003f ) continue; var at = b.Carrier is { } rides ? rides.Place( b.Transform ) : b.Transform;
			var to = MeshSetModelLoader.ToSbox( new System.Numerics.Vector3( at.M41, at.M42, at.M43 ) ) * Metre - eye; float far = to.Length / Metre;
			if ( far > b.Radius && MathF.Acos( Math.Clamp( Vector3.Dot( to / (far * Metre), ahead ), -1, 1 ) ) > corner + MathF.Asin( b.Radius / far ) ) continue;
			if ( b.Fades > 0 ) on *= Math.Clamp( far / b.Fades, 0, 1 ); var emission = b.Emission;
			// the club's haze: on at night, coloured by its timeline, its strength the music's beat through clampf
			if ( b.Drive is { } d ) { if ( !d.Running( level.Clock ) ) continue; emission = (d.ColourAt( Time.Now ) ?? b.Colour) * (b.Strength * d.Factor( level.Beat( d ) )); }
			var glow = emission * (on * level.UnitScale * level.VolumetricsStrength); float seen = MathF.Max( glow.X, MathF.Max( glow.Y, glow.Z ) ) * MathF.Min( 1, b.Radius / MathF.Max( far, 0.1f ) );
			if ( seen > 1e-7f ) found.Add( (seen, new Vector4( to.x, to.y, to.z, b.Radius * Metre ), new Vector4( glow.X, glow.Y, glow.Z, b.Exponent )) );
		}
		if ( found.Count == 0 ) return; if ( found.Count > Most ) found.Sort( ( a, b ) => b.Seen.CompareTo( a.Seen ) );
		Shown = Math.Min( found.Count, Most ); for ( int i = 0; i < Shown; i++ ) (packed[i * 2], packed[i * 2 + 1]) = (found[i].Where, found[i].Glows);
		material ??= Material.FromShader( "shaders/mec/volumes.shader" ); if ( !material.IsValid() ) return;
		// a picture before this one may still be reading its own
		frame = (frame + 1) % frames.Length; var buffer = frames[frame] ??= new GpuBuffer<Vector4>( packed.Length, GpuBuffer.UsageFlags.Structured, "Catalyst haze" ); buffer.SetData( packed.AsSpan( 0, Shown * 2 ) );
		look.Set( "HazeBalls", buffer ); look.Set( "HazeCount", Shown );
		Blit( new BlitMode { Material = material, Attributes = look, RenderStage = Stage.AfterTransparent, Order = 100 }, "Catalyst Haze" );
	}

	protected override void OnDestroy() { for ( int i = 0; i < frames.Length; i++ ) { frames[i]?.Dispose(); frames[i] = null; } base.OnDestroy(); }
}
