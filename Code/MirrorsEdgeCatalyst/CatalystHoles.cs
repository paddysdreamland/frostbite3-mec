using System;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// What a bullet leaves in a wall: a hole that glows blue at first and cools down within a moment, and the crack of it. Which belongs to which
/// wall, how large they are and how they glow is in the game's material grid. s&amp;box draws them as decals of its own, and takes the oldest away.
/// </summary>
[Alias( "Catalyst.CatalystHoles" )]
public sealed class CatalystHoles : GameObjectSystem<CatalystHoles>
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	sealed class Look { public BulletHole What; public Texture Colour, Glow, Normal; }
	static readonly Dictionary<string, Task<BulletHole>> read = new(); static readonly Dictionary<string, Look> looks = new(); static Task<ImpactEffects> grid; static CatalystMount of;
	readonly List<(Decal On, DecalDefinition How, BulletHole What, float At)> hot = new();

	public CatalystHoles( Scene scene ) : base( scene ) => Listen( Stage.FinishUpdate, 12, Cool, "CatalystHoles" );
	internal static void Clear() { read.Clear(); looks.Clear(); grid = null; of = null; }

	/// <summary>So that the first shot has its hole as well.</summary>
	internal void Ready( CatalystMount host, int bullet )
	{
		if ( of != host ) { Clear(); of = host; } var fs = host.Frostbite; grid ??= Background.Run( () => { var g = new ImpactEffects( fs ); foreach ( int wall in new[] { 0, 2, 7 } ) { g.Marks( bullet, wall ); g.Sounds( bullet, wall ); } return g; } );
	}

	/// <summary>A bullet has struck something that is nobody.</summary>
	internal void Put( CatalystMount host, int bullet, int wall, SceneTraceResult hit )
	{
		if ( Application.IsHeadless || host?.Frostbite is not { } fs ) return; Ready( host, bullet ); if ( !grid.IsCompletedSuccessfully ) return; var g = grid.Result; var at = hit.HitPosition;
		var heard = g.Sounds( bullet, wall ); if ( heard.Length == 0 ) heard = g.Sounds( bullet, 0 ); foreach ( var sound in heard.Take( 1 ) ) Scene.GetSystem<FrostbiteOneShots>()?.Play( host, sound, SoundGraph.Start, () => at );
		if ( at.Distance( Sound.Listener.Position ) > 60 * Metre ) return; var marks = g.Marks( bullet, wall ); if ( marks.Length == 0 ) marks = g.Marks( bullet, 0 ); if ( marks.Length == 0 ) return; string mark = marks[0];
		if ( !read.TryGetValue( mark, out var job ) ) read[mark] = job = Background.Run( () => BulletHole.Read( fs, mark ) ); if ( !job.IsCompletedSuccessfully || job.Result is not { } what ) return;
		if ( !looks.TryGetValue( mark, out var look ) )
		{
			Texture Make( byte[] d, int w ) => d is null ? null : Texture.Create( w, w ).WithData( d ).WithMips().Finish(); looks[mark] = look = new() { What = what, Colour = Make( what.Colour, what.Width ), Glow = Make( what.Glow, what.GlowWidth ), Normal = Make( what.Normal, what.NormalWidth ) };
		}
		// each has a look of its own, since each cools down by itself
		float size = (what.Size + Game.Random.Float( -what.SizeSpread, what.SizeSpread )) * Metre; var how = new DecalDefinition { ColorTexture = look.Colour, NormalTexture = look.Normal, EmissiveTexture = look.Glow, EmissionEnergy = 0, Width = size, Height = size, Tint = Color.White };
		var go = new GameObject( hit.GameObject.IsValid() ? hit.GameObject : null, true, "bullet hole" ) { NetworkMode = NetworkMode.Never, WorldPosition = at + hit.Normal * 2, WorldRotation = Rotation.LookAt( -hit.Normal ) * Rotation.FromRoll( Game.Random.Float( 360 ) ) }; go.WorldScale = 1; go.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		var d = go.AddComponent<Decal>(); d.Decals = [how]; d.Depth = 6; d.Transient = true; if ( look.Glow is not null ) hot.Add( (d, how, what, Time.Now) );
	}

	/// <summary>The glow goes out evenly.</summary>
	void Cool()
	{
		if ( hot.Count == 0 ) return; float unit = CatalystEffects.Light;
		for ( int i = hot.Count - 1; i >= 0; i-- )
		{
			var (on, how, what, since) = hot[i]; float left = 1 - (Time.Now - since) / what.GlowFor; if ( !on.IsValid() ) { hot.RemoveAt( i ); continue; }
			how.EmissionEnergy = MathF.Max( left, 0 ) * what.Bright * unit; if ( left <= 0 ) { how.EmissiveTexture = null; hot.RemoveAt( i ); }
		}
	}
}
