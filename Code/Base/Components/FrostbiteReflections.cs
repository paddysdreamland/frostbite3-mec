using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Rendering;

namespace Frostbite3.Base;

/// <summary>
/// Catalyst's own reflection volumes. The level's layers say where they are, where each one looks from, how far it sees and
/// how it fades; the pictures are not in the install (BakedTexture is empty on all of them), the game takes them while it
/// runs, and so does this: one cube face a frame, nearest volume first, again when the light has changed.
///
/// Local volumes are small, see only a few metres and are see-through where they saw the sky. Behind them stands the
/// district's "distant" volume, which sees the skyline and the sky, dimmed by how much sky a surface gets
/// (UseSkyVisibilityAsAO) - here by the light map. That mix happens in the surface shaders: mec/lightmap.slangh.
///
/// Until the district's volume has its picture, and where there is none, a picture of the sky alone stands in for it (ours):
/// screen-space reflections never hit the sky, so without one water is black wherever it mirrors it (user report 2026-12-15).
/// </summary>
sealed class FrostbiteReflections : IDisposable
{
	const int Size = 128, Mips = 7;
	const float Reach = 120 * MeshSetModelLoader.MetresToUnits;   // no captures for volumes farther than this from the camera

	sealed class Volume
	{
		public ReflectionVolume Data;
		public string Bundle;
		public Vector3 Eye;          // where it looks from
		public Rotation Rotation;
		public BBox Box;             // around the eye, in its own axes
		public Texture Cube;         // null until the first capture is complete
		public EnvmapProbe Probe;
		public Vector3 Sun;          // the light it was taken in
		public float Distance;
	}

	readonly Scene scene;
	readonly GameObject root;
	readonly List<Volume> volumes = new();
	readonly CameraComponent camera;
	readonly FrostbiteCapture capture;
	Texture work, nothing;
	Volume current, backdrop; int face;
	readonly Volume sky = new() { Data = new ReflectionVolume { Distant = true, CaptureSky = true }, Rotation = Rotation.Identity };
	const string SkyTag = "skybox";   // what SkyBox2D carries, and what a camera has to ask for to get any sky
	bool disposed;

	public int Count => volumes.Count;
	public int Taken => volumes.Count( v => v.Cube is not null );

	public FrostbiteReflections( Scene scene, GameObject parent )
	{
		this.scene = scene;
		root = new GameObject( parent, true, "reflections" ) { NetworkMode = NetworkMode.Never };
		var eye = new GameObject( root, true, "capture camera" ) { NetworkMode = NetworkMode.Never };
		camera = eye.AddComponent<CameraComponent>( false );
		camera.IsMainCamera = false; camera.Priority = -200; camera.FieldOfView = 90; camera.DisableAntiAliasing = true;
		camera.BackgroundColor = Color.Black;
		foreach ( var tag in new[] { "player", "viewmodel", "ui" } ) camera.RenderExcludeTags.Add( tag );
		capture = eye.AddComponent<FrostbiteCapture>();
		camera.RenderTarget = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA16161616F ).Create( "catalyst_capture_view" );
		work = Texture.CreateCube( Size, Size ).WithUAVBinding().WithFormat( ImageFormat.RGBA16161616F ).WithName( "catalyst_capture_work" ).Finish();

		// Everywhere: a volume that saw nothing, so that the backdrop shows where no local one is
		nothing = Texture.CreateCube( 4, 4 ).WithFormat( ImageFormat.RGBA16161616F ).WithData( new byte[4 * 4 * 6 * 8] ).WithName( "catalyst_nothing" ).Finish();
		MakeProbe( "backdrop", Vector3.Zero, Rotation.Identity, BBox.FromPositionAndSize( 0, 4_000_000 ), 0, 0, nothing );
	}

	/// <summary>The volumes of a bundle, in world space.</summary>
	public void Add( string bundle, IEnumerable<ReflectionVolume> found )
	{
		foreach ( var r in found )
		{
			var m = r.Transform;
			// the transform's rows carry half the box's size
			var right = MeshSetModelLoader.ToSbox( new( m.M11, m.M12, m.M13 ) ); var up = MeshSetModelLoader.ToSbox( new( m.M21, m.M22, m.M23 ) ); var forward = MeshSetModelLoader.ToSbox( new( m.M31, m.M32, m.M33 ) );
			// s&box's axes are forward, left and up: Frostbite's right is its left after the change of axes
			var half = new Vector3( forward.Length, right.Length, up.Length ) * MeshSetModelLoader.MetresToUnits;
			if ( half.x <= 0 || half.y <= 0 || half.z <= 0 ) continue;
			var rotation = Rotation.LookAt( forward.Normal, up.Normal );
			// metres along the box's own axes
			var offset = new Vector3( r.LocalOffset.Z, r.LocalOffset.X, r.LocalOffset.Y ) * MeshSetModelLoader.MetresToUnits;
			var grow = new Vector3( r.Expand * MeshSetModelLoader.MetresToUnits );
			volumes.Add( new Volume
			{
				Data = r, Bundle = bundle, Rotation = rotation,
				Eye = MeshSetModelLoader.ToSbox( m.Translation ) * MeshSetModelLoader.MetresToUnits + rotation * offset,
				Box = new BBox( -half - grow - offset, half + grow - offset ),
			} );
		}
	}

	public void Unload( string bundle )
	{
		foreach ( var v in volumes.Where( v => v.Bundle == bundle ).ToList() ) Remove( v );
	}

	void Remove( Volume v )
	{
		if ( current == v ) Stop();
		if ( backdrop == v ) Show( sky );
		if ( v.Probe.IsValid() ) v.Probe.GameObject.Destroy();
		v.Cube?.Dispose(); v.Cube = null;
		volumes.Remove( v );
	}

	/// <summary>Make a volume's picture the one behind all others.</summary>
	void Show( Volume v )
	{
		backdrop = v.Cube is null ? null : v;
		if ( backdrop is not null ) scene.RenderAttributes.Set( "CatalystReflections_Distant", v.Cube );
		scene.RenderAttributes.Set( "CatalystReflections_On", backdrop is null ? 0f : 1f );
	}

	void Stop() { current = null; face = 0; camera.Enabled = false; capture.Job = null; }

	/// <summary>Every frame: pick the backdrop, and move the capture on by one face. <paramref name="settled"/>: the surroundings stand.</summary>
	public void Update( Vector3 at, float far, Vector3 toSun, bool settled )
	{
		if ( disposed ) return;

		// the smallest distant volume around the camera is the district's; its picture goes to every surface
		var district = volumes.Where( v => v.Data.Distant && Inside( v, at ) ).MinBy( v => v.Box.Volume );
		var behind = district?.Cube is not null ? district : sky;
		if ( behind != backdrop && behind.Cube is not null ) Show( behind );

		if ( current is not null )
		{
			if ( !capture.Done ) return;   // the face asked for has not been drawn yet
			if ( ++face < 6 ) { Aim(); return; }
			Finish( current, toSun );
			Stop();
		}
		// the sky alone needs nothing to stand: at once, and again every two degrees of sun
		if ( sky.Cube is null || (backdrop == sky && Vector3.Dot( sky.Sun, toSun ) < 0.9994f) )
		{
			sky.Eye = at; skyFar = far;
			current = sky; face = 0;
			Aim();
			return;
		}
		if ( !settled ) return;

		foreach ( var v in volumes ) v.Distance = v.Data.Distant ? (v == district ? -1 : float.MaxValue) : v.Box.ClosestPoint( v.Rotation.Inverse * (at - v.Eye) ).Distance( v.Rotation.Inverse * (at - v.Eye) );
		// what has no picture yet, then what was taken in a light that is five degrees gone
		var next = volumes.Where( v => v.Distance < Reach && v.Cube is null ).MinBy( v => v.Distance )
			?? volumes.Where( v => v.Distance < Reach && Vector3.Dot( v.Sun, toSun ) < 0.996f ).MinBy( v => v.Distance );
		if ( next is null ) return;
		current = next; face = 0;
		Aim();
	}

	static bool Inside( Volume v, Vector3 at ) => v.Box.Contains( v.Rotation.Inverse * (at - v.Eye) );

	// which way each cube face looks, and its up, in the cube's own space
	static readonly (Vector3 Forward, Vector3 Up)[] Faces =
	{
		(new( 1, 0, 0 ), new( 0, 0, 1 )), (new( -1, 0, 0 ), new( 0, 0, 1 )), (new( 0, 1, 0 ), new( 0, 0, 1 )),
		(new( 0, -1, 0 ), new( 0, 0, 1 )), (new( 0, 0, 1 ), new( 1, 0, 0 )), (new( 0, 0, -1 ), new( 1, 0, 0 )),
	};

	void Aim()
	{
		var v = current; var look = Rotation.LookAt( Faces[face].Forward, Faces[face].Up );
		camera.WorldPosition = v.Eye;
		camera.WorldRotation = v.Rotation * look;
		camera.ZNear = 1;
		camera.ZFar = v == sky ? skyFar : MathF.Max( v.Data.CaptureDistance * MeshSetModelLoader.MetresToUnits, 16 );
		if ( v == sky ) camera.RenderTags.Add( SkyTag ); else camera.RenderTags.Remove( SkyTag );   // a tag asked for leaves out all that lacks it
		capture.Job = new FrostbiteCapture.Face
		{
			Work = work, Number = face, Right = look.Right, Up = look.Up,
			KeepSky = v.Data.CaptureSky, Fade = v.Data.CaptureFade * MeshSetModelLoader.MetresToUnits,
			Result = face < 5 ? null : v.Cube ?? (made ??= Texture.CreateCube( Size, Size ).WithUAVBinding().WithMips( Mips ).WithFormat( ImageFormat.RGBA16161616F ).WithName( "catalyst_reflection" ).Finish()),
		};
		camera.Enabled = true;
	}
	Texture made; float skyFar;

	void Finish( Volume v, Vector3 toSun )
	{
		v.Sun = toSun;
		if ( v.Cube is null ) { v.Cube = made; made = null; }
		if ( v.Data.Distant || v.Probe.IsValid() ) return;
		// Catalyst gives its volumes no order; small ones are set inside large ones, so the smaller goes on top (ours)
		int priority = 1 + (int)Math.Clamp( 90 - 10 * MathF.Log2( MathF.Cbrt( v.Box.Volume ) / 37.5f ), 0, 98 );
		float fade = v.Data.Fade * MeshSetModelLoader.MetresToUnits;
		// s&box centres a fade on the box's side, Catalyst fades inwards from it
		v.Probe = MakeProbe( "volume", v.Eye, v.Rotation, new BBox( v.Box.Mins + fade * 0.5f, v.Box.Maxs - fade * 0.5f ), fade * 0.5f, priority, v.Cube );
	}

	EnvmapProbe MakeProbe( string name, Vector3 position, Rotation rotation, BBox box, float feather, int priority, Texture cube )
	{
		var go = new GameObject( root, true, name ) { NetworkMode = NetworkMode.Never, WorldPosition = position, WorldRotation = rotation };
		var probe = go.AddComponent<EnvmapProbe>( false );
		probe.Mode = EnvmapProbe.EnvmapProbeMode.CustomTexture;
		probe.Projection = SceneCubemap.ProjectionMode.Box;
		probe.Bounds = box; probe.Feathering = feather; probe.Priority = priority; probe.Texture = cube;
		probe.Enabled = true;
		return probe;
	}

	public void Dispose()
	{
		disposed = true;
		foreach ( var v in volumes.ToList() ) Remove( v );
		scene.RenderAttributes.Set( "CatalystReflections_On", 0f );
		sky.Cube?.Dispose(); sky.Cube = null;
		if ( root.IsValid() ) root.Destroy();
		work?.Dispose(); made?.Dispose(); nothing?.Dispose(); work = made = nothing = null; current = backdrop = null;
	}
}

/// <summary>On the capture camera: takes the frame before any post-processing into a cube face, and after the sixth blurs the cube.</summary>
[Hide]
[Alias( "Catalyst.CatalystCapture", "Frostbite3.MirrorsEdgeCatalyst.CatalystCapture" )]
public sealed class FrostbiteCapture : BasePostProcess
{
	internal sealed class Face { public Texture Work, Result; public int Number; public Vector3 Right, Up; public bool KeepSky; public float Fade; public bool Drawn; }

	Face job;
	internal Face Job { get => job; set { job = value; age = 0; } }
	int age;
	/// <summary>The face asked for is in the cube.</summary>
	internal bool Done => job is { Drawn: true };

	static ComputeShader compute;
	Texture slice;
	CommandList pass;

	public override void Render()
	{
		if ( job is null || job.Drawn || !job.Work.IsValid() ) return;
		if ( age++ == 0 ) return;   // the first frame after a move may still hold the last place's visibility and shadows

		compute ??= new ComputeShader( "shaders/mec/capture_cs" );
		int size = job.Work.Width;
		slice ??= Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA16161616F ).Create( "catalyst_capture_slice" );
		pass ??= new CommandList( "Catalyst Reflection Capture" );
		pass.Reset();
		pass.Attributes.GrabFrameTexture( "ColorBuffer" );
		Attributes.Set( "KeepSky", job.KeepSky ? 1f : 0f );
		Attributes.Set( "FadeDistance", job.Fade );
		pass.SetRenderTarget( RenderTarget.From( slice ) );
		pass.Blit( Material.FromShader( "shaders/mec/capture.shader" ), Attributes );
		pass.ClearRenderTarget();

		pass.Attributes.Set( "Pass", 0 );
		pass.Attributes.Set( "Face", job.Number );
		pass.Attributes.Set( "Size", size );
		pass.Attributes.Set( "FaceRight", job.Right );
		pass.Attributes.Set( "FaceUp", job.Up );
		pass.Attributes.Set( "Slice", slice );
		pass.Attributes.Set( "Output", job.Work, 0 );
		pass.DispatchCompute( compute, size, size, 1 );
		if ( job.Result is not null )
		{
			pass.Attributes.Set( "Pass", 1 );
			pass.Attributes.Set( "Work", job.Work );
			for ( int mip = 0; mip < job.Result.Mips; mip++ )
			{
				pass.Attributes.Set( "Size", Math.Max( 1, size >> mip ) );
				pass.Attributes.Set( "Level", (float)mip );
				pass.Attributes.Set( "Output", job.Result, mip );
				pass.DispatchCompute( compute, Math.Max( 1, size >> mip ), Math.Max( 1, size >> mip ), 6 );
			}
		}
		InsertCommandList( pass, Stage.AfterTransparent, 10000, "Catalyst Reflection Capture" );
		job.Drawn = true;
	}

	protected override void OnDestroy()
	{
		slice?.Dispose(); slice = null;
		base.OnDestroy();
	}
}
