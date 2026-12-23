using System;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Rendering;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.Base;

/// <summary>
/// The sun's lens flare: up to five pictures on the line from the sun through the middle of the screen, each by a shader of the
/// game (FlareShader), their sizes and opacities by the time of day's SunFlareComponentData. They are light like any other: they
/// go into the frame before bloom and exposure.
/// </summary>
[Hide]
[Alias( "Catalyst.CatalystFlares", "Frostbite3.MirrorsEdgeCatalyst.CatalystFlares" )]
public sealed class FrostbiteFlares : BasePostProcess
{
	sealed class Look { public Material Material; public FlareShader Shader; public Texture[] Textures; }
	static readonly Dictionary<string, Task<Look>> looks = new( StringComparer.OrdinalIgnoreCase );
	internal static void Clear() { lock ( looks ) looks.Clear(); }

	readonly List<RenderAttributes> pool = new();

	public override void Render()
	{
		int n = 0; if ( !Camera.IsValid() ) return; Sun( ref n ); Lamps( ref n );
	}

	/// <summary>A lamp is just under the glass it shines through; what is this much nearer to the camera, in metres, does not hide it (ours).</summary>
	const float Inside = 0.04f;

	/// <summary>
	/// The nearest lamps that can be seen from here, as many as show; more than so many at once nobody sees apart (ours). A flare's
	/// curves take the distance over its "max" as it is, past 1 too, and only what they give is held to 0 .. 1 (the game's own
	/// way, read in its code by the MEC Cinematic Tool): many come back up past their max, so a city's lamps glow from far away.
	/// </summary>
	void Lamps( ref int n )
	{
		const float metre = MeshSetModelLoader.MetresToUnits; var eye = Camera.WorldPosition; var rect = Camera.ScreenRect; float wide = rect.Height > 0 ? rect.Width / rect.Height : 16 / 9f;
		// light comes into the frame in the city's units and is exposed with it; anywhere else it comes as it would look there
		var level = Scene.GetAllComponents<FrostbiteLevel>().FirstOrDefault(); float scale = level?.UnitScale ?? 1;
		int shown = 0;
		foreach ( var lamp in Scene.GetAllComponents<FrostbiteLamp>().Where( l => l.Flare is not null ).Where( l => Vector3.Dot( l.WorldPosition - eye, Camera.WorldRotation.Forward ) > 0 ).OrderBy( l => l.WorldPosition.DistanceSquared( eye ) ) )
		{
			var at = Camera.PointToScreenNormal( lamp.WorldPosition, out bool behind ); if ( behind || at.x is < -0.1f or > 1.1f || at.y is < -0.1f or > 1.1f ) continue;
			var to = eye - lamp.WorldPosition; float far = to.Length / metre, angle = Vector3.GetAngle( lamp.WorldRotation.Forward, to ) / 180, deep = Vector3.Dot( lamp.WorldPosition - eye, Camera.WorldRotation.Forward );
			float spot = lamp.Flare.Occluder / (2 * MathF.Max( far, 0.1f ) * MathF.Tan( Camera.FieldOfView * MathF.PI / 360 ) / wide);
			bool drew = false;
			foreach ( var e in lamp.Flare.Elements )
			{
				static float Of( System.Numerics.Vector4 curve, float x ) => Math.Clamp( LampFlare.Curve( curve, MathF.Max( x, 0 ) ), 0, 1 ); static Vector4 V( System.Numerics.Vector4 v ) => new( v.X, v.Y, v.Z, v.W );
				float share = Of( e.AlphaAngle, angle ) * Of( e.AlphaFar, far / MathF.Max( e.AlphaFarMost, 0.01f ) ) * lamp.Flare.Dimmer, size = Of( e.SizeAngle, angle ) * Of( e.SizeFar, far / MathF.Max( e.SizeFarMost, 0.01f ) ); if ( share <= 0.004f || size <= 0.004f || Find( lamp.Host, e.Shader ) is not Look look ) continue;
				var a = Next( ref n ); a.Set( "FlareLight", new Vector4( at.x, at.y, wide, spot ) ); a.Set( "FlareShape", new Vector4( e.Wide * size, e.High * size, e.Ray, share ) ); a.Set( "FlareFar", deep - Inside * metre );
				a.Set( "FlareSizeHidden", V( e.SizeHidden ) ); a.Set( "FlareSizeAway", V( e.SizeAway ) ); a.Set( "FlareAlphaHidden", V( e.AlphaHidden ) ); a.Set( "FlareAlphaAway", V( e.AlphaAway ) ); a.Set( "FlareScale", scale ); a.Set( "FlareSunlight", Vector3.Zero );
				Draw( look, a, e.Parameters, n ); drew = true;
			}
			if ( drew && ++shown >= 48 ) break;
		}
	}

	RenderAttributes Next( ref int n ) { if ( pool.Count <= n ) pool.Add( new RenderAttributes() ); return pool[n++]; }

	void Draw( Look look, RenderAttributes a, List<(string Name, float[] Value)> own, int n )
	{
		for ( int i = 0; i < look.Textures.Length; i++ ) if ( look.Textures[i] is { } t ) a.Set( look.Shader.Textures[i].Attribute, t );
		foreach ( var (name, value) in look.Shader.Parameters ) { var v = own?.FirstOrDefault( o => o.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ).Value ?? value; a.Set( "Flare_" + name, new Vector4( v.ElementAtOrDefault( 0 ), v.ElementAtOrDefault( 1 ), v.ElementAtOrDefault( 2 ), v.ElementAtOrDefault( 3 ) ) ); }
		Blit( new BlitMode { Material = look.Material, Attributes = a, RenderStage = Stage.BeforePostProcess, Order = 10 + n }, "Catalyst Flare" );
	}

	void Sun( ref int n )
	{
		if ( Scene.GetAllComponents<FrostbiteLevel>().FirstOrDefault() is not { } level || level.FlareNow is not { } flare ) return;
		var at = Camera.PointToScreenNormal( Camera.WorldPosition + flare.Towards * 100_000, out bool behind );
		if ( behind || at.x is < -0.1f or > 1.1f || at.y is < -0.1f or > 1.1f ) return;
		var rect = Camera.ScreenRect; float wide = rect.Height > 0 ? rect.Width / rect.Height : 16 / 9f;
		// the spot that can be hidden, from radians to shares of the screen's height
		float spot = flare.Spot / (2 * MathF.Tan( Camera.FieldOfView * MathF.PI / 360 ) / wide);

		foreach ( var e in flare.Elements )
		{
			if ( e.Share <= 0.002f || level.FlareLook( e.Shader ) is not Look look ) continue;
			var a = Next( ref n ); a.Set( "FlareFar", 0f );
			a.Set( "FlareLight", new Vector4( at.x, at.y, wide, spot ) );
			a.Set( "FlareShape", new Vector4( e.Size.x, e.Size.y, e.Ray, e.Share ) );
			a.Set( "FlareSizeHidden", e.SizeHidden ); a.Set( "FlareSizeAway", e.SizeAway ); a.Set( "FlareAlphaHidden", e.AlphaHidden ); a.Set( "FlareAlphaAway", e.AlphaAway );
			a.Set( "FlareScale", level.UnitScale ); a.Set( "FlareSunlight", flare.Sunlight );
			Draw( look, a, null, n );
		}
	}

	/// <summary>A flare shader ready to draw with; null while it is being made, and for good when that fails. Main thread.</summary>
	internal static object Find( GameMount mount, string asset )
	{
		Task<Look> making;
		lock ( looks ) if ( !looks.TryGetValue( asset, out making ) ) looks[asset] = making = Make( mount, asset );
		return making.IsCompletedSuccessfully ? making.Result : null;
	}

	static async Task<Look> Make( GameMount mount, string asset )
	{
		try
		{
			var library = await FrostbiteShaders.Library( mount );
			if ( FlareShader.Read( mount.Frostbite, library, asset ) is not { } read ) { Log.Warning( $"Catalyst: {asset} is not in the shader database" ); return null; }
			var shader = await FrostbiteShaders.Own( "mec/flares/" + asset[(asset.LastIndexOf( '/' ) + 1)..].ToLowerInvariant(), read.Text );
			if ( shader is null ) return null;
			return new Look { Shader = read, Material = Material.Create( "catalyst_" + asset[(asset.LastIndexOf( '/' ) + 1)..], shader ), Textures = read.Textures.Select( t => mount.LoadTexture( t.Asset ) ).ToArray() };
		}
		catch ( Exception ex ) { Log.Warning( $"Catalyst: flare {asset}: {ex.Message}" ); return null; }
	}
}

/// <summary>The sun's flare at this moment.</summary>
sealed class FlareValues
{
	public sealed class Element
	{
		public string Shader; public float Share;      // how much of it the time of day shows
		public Vector2 Size; public float Ray;
		public Vector4 SizeHidden, SizeAway, AlphaHidden, AlphaAway;
	}
	public Vector3 Towards, Sunlight; public float Spot;
	public List<Element> Elements = new();
}
