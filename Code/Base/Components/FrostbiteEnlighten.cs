using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.Base;

/// <summary>
/// Catalyst's indirect light for the zones a <see cref="CatalystLevel"/> has loaded: each zone's own light transport
/// (<see cref="EnlightenZone"/>, read from the player's install), lit by the sky the level shows, by what the sun and the
/// lamps reach, by surfaces that glow, and by what all of these pass on to each other in their own colours. Solved on a worker thread a zone at a time, over and over, each
/// round starting from the last: light spreads one bounce further per round, as in the game, and follows the time of day.
///
/// Results go into one shared atlas texture; a table texture says which rectangle belongs to which object, and an object
/// carries its row in its tint (mec/lightmap.slangh has the shader's half, and why the tint).
/// What the game does not bake (parts that can move, the few objects not matched to their rectangle, the player) is lit by
/// probes around the camera (<see cref="FrostbiteProbes"/>); beyond those, such an object takes one value, the light on the
/// surfaces around it.
/// </summary>
public sealed class FrostbiteEnlighten
{
	const int AtlasWidth = 4096, AtlasHeight = 2048, TableWidth = 512, TableHeight = 256;

	/// <summary>Scales what surfaces pass on; 1 is their own colours as they are.</summary>
	public float Bounce = 1;
	/// <summary>Lamps, and lights that only ever fed the game's bounce light, light the surfaces they reach.</summary>
	public bool Lamps = true;
	/// <summary>Signs, lamps and lit windows light their surroundings.</summary>
	public bool Glow = true;
	/// <summary>The share of windows lit now.</summary>
	public float LitWindows = 1;
	/// <summary>What a sign's own value comes to on screen (CatalystLevel sets the shaders to the same): what lights the street is what is seen to glow.</summary>
	public float EmissiveScale = 0.003f;
	/// <summary>How much normal maps catch of the direction light comes from.</summary>
	public float Detail = 1;
	/// <summary>Let sunlit surfaces light their surroundings.</summary>
	public bool SunBounce = true;

	/// <summary>A placed light as the bounce sees it. Positions and reach in metres, Y up.</summary>
	sealed class Lamp
	{
		public string Bundle;
		public SysVec3 Position, Toward, Colour, Now;   // Colour at full, Now with its time-of-day group applied
		public float Radius, Inner = 0, Outer = -1;     // cone cosines; -1: all around
		public int Group;
	}

	/// <summary>One lamp on one patch: how much of it arrives if nothing is in between, and whether something is.</summary>
	struct Beam { public Lamp Lamp; public int Area, Leaf; public float Share; public byte Seen; }   // Seen: 0 not looked yet, 1 blocked, 2 clear

	sealed class Zone
	{
		public EnlightenZone Data;
		public List<EnlightenZone.Candidate> Objects;              // with their meshes; let go once matched
		public int ObjectCount;
		public List<SysVec3> Centres;                              // per placement, world metres
		public int[] Candidate;                                    // per placement: its index in Objects, or -1
		public Dictionary<int, ModelRenderer> Renderers = new();   // by placement
		public Dictionary<int, int> Ids;                           // placement -> its first row in the table
		public List<(int Texel, (int Texel, float Weight)[] Around)> Loose = new();   // unbaked objects: their texel below the map, and what it averages
		public int Height;                                         // of the slot: the map and the rows for loose objects
		public (int X, int Y)? Slot;                               // in the atlas
		public bool Placed;                                        // objects matched to rectangles
		public Half[] Pixels; public bool Dirty;
		public int[] Fill;                                         // texel -> the texel it copies, for the rims around each chart
		public SysVec3[][] Direct;                                 // per area, per leaf: lamp light, refilled every round
		public byte[][] Sunlit;                                    // per area, per leaf: 0 unknown, 1 shade, 2 sun
		public Beam[] Beams = Array.Empty<Beam>();                 // lamps that can reach its patches
		public HashSet<Lamp> Known = new();                        // lamps already looked at for Beams
		public int NextBeam;                                       // where TraceLamps goes on
		public Dictionary<(int, int, int), List<(EnlightenArea Area, int Leaf)>> Grid;   // patches by 4 m cell
		public Half[] Toward;                                      // directions, packed like Pixels
	}

	/// <summary>The mount to read from; a code hotload brings a new one.</summary>
	public GameMount Mount;
	/// <summary>Every bundle that is wanted has been read; new zones are only matched up then.</summary>
	public bool Settled;
	readonly Scene scene;
	readonly Dictionary<string, Zone> zones = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>A copy to go through: zones come in from the workers meanwhile.</summary>
	Zone[] All { get { lock ( gate ) return zones.Values.ToArray(); } }
	readonly Dictionary<string, EnlightenArea> areas = new();      // every loaded area by GUID, read by the worker
	readonly Dictionary<string, LightmapMesh> meshes = new( StringComparer.OrdinalIgnoreCase );
	readonly object gate = new();
	Texture atlas, toward, table;
	readonly List<Lamp> lamps = new();
	SurfaceColours colours; GameMount coloursOf;
	readonly FrostbiteProbes probes;
	int patchSets, solvedSets = -1;   // counts changes in which patches are there, so probes look theirs up again
	float[] rows = new float[TableWidth * TableHeight * 4];
	int nextId = 1, highestId; bool rowsDirty;
	bool working, disposed;
	int sunZone, sunArea, sunLeaf;

	// what the next round lights with, set by the level
	SysVec3 sunColor, sunDirection, flat;
	Func<int, float> groupNow;

	public int Zones => zones.Count;
	public int ObjectsLit { get; private set; }
	public int Objects { get; private set; }
	public float RoundMilliseconds { get; private set; }
	public int LampCount => lamps.Count;
	public int Probes => probes.Traced;

	public FrostbiteEnlighten( GameMount mount, Scene scene ) { Mount = mount; this.scene = scene; probes = new FrostbiteProbes( scene ); }

	/// <summary>The zone's light data for a bundle: .../X_zs_zs_109 is lit by .../X_zs_radiosity/zone_109. Null when it has none.</summary>
	static string RadiosityOf( FrostbiteFileSystem fs, string bundle )
	{
		var name = Regex.Replace( bundle, @"_zs_zs_(\d+)$", "_zs_radiosity/zone_$1", RegexOptions.IgnoreCase );
		return name != bundle && fs.Res.TryGetValue( name, out var r ) && r.ResType == EnlightenZone.ResType ? name : null;
	}

	/// <summary>
	/// Read a bundle's light data and the meshes of its static objects; worker thread. False where the bundle has none.
	/// </summary>
	public bool Load( string bundle, IReadOnlyList<Placement> placements )
	{
		var fs = Mount.Frostbite;
		if ( RadiosityOf( fs, bundle ) is not { } name ) return false;
		EnlightenZone data;
		try { data = EnlightenZone.Read( name, fs.Read( fs.Res[name] ) ); }
		catch ( Exception ex ) { Log.Warning( $"Catalyst: light data {name}: {ex.Message}" ); return false; }
		if ( data.Width <= 0 || data.Height <= 0 ) return false;   // a zone with nothing baked

		var zone = new Zone { Data = data, Objects = new() };
		zone.Candidate = new int[placements.Count]; zone.Centres = new( placements.Count );
		for ( int i = 0; i < placements.Count; i++ )
		{
			zone.Candidate[i] = -1;
			zone.Centres.Add( placements[i].Transform.Translation );
			var mesh = Blueprints.Resolve( fs, placements[i].Blueprint )?.MeshName ?? placements[i].Mesh;
			if ( mesh is null || MeshOf( mesh ) is not { } m ) continue;
			zone.Candidate[i] = zone.Objects.Count;
			zone.Objects.Add( new EnlightenZone.Candidate { Mesh = m, Transform = placements[i].Transform } );
		}
		zone.Sunlit = data.Areas.Select( a => new byte[a.Position.Length] ).ToArray();
		lock ( gate )
		{
			zones[bundle] = zone;
			foreach ( var a in data.Areas ) if ( a.Guid.Length > 0 ) areas[a.Guid] = a;
		}
		return true;
	}

	/// <summary>A mesh the game bakes light for (its EnlightenType is Static); null for the rest, which probes light.</summary>
	LightmapMesh MeshOf( string mesh )
	{
		lock ( meshes ) if ( meshes.TryGetValue( mesh, out var known ) ) return known;
		LightmapMesh m = null;
		var ebx = Mount.Frostbite.ReadEbx( mesh );
		if ( ebx?.Root.Get<EbxEnum>( "EnlightenType" ).Name == "EnlightenType_Static" )
		{
			SurfaceColours c;
			lock ( meshes ) { if ( colours is null || coloursOf != Mount ) { colours = new SurfaceColours( Mount.Frostbite ); coloursOf = Mount; } c = colours; }
			m = LightmapMesh.Load( Mount.Frostbite, mesh, material => c.Of( Mount.Materials.Resolve( ebx, material ) ) );
			if ( m is { HasUv: false } ) m = null;
		}
		lock ( meshes ) meshes[mesh] = m;
		return m;
	}

	/// <summary>A bundle's lights. <paramref name="colour"/>: a light's colour in s&box units, as the lamp itself is spawned.</summary>
	public void AddLamps( string bundle, IEnumerable<LightPlacement> lights, Func<LightPlacement, SysVec3> colour )
	{
		lock ( gate )
			foreach ( var l in lights )
			{
				if ( !l.AffectRadiosity ) continue;
				var lamp = new Lamp { Bundle = bundle, Position = l.Transform.Translation, Colour = colour( l ) * l.RadiosityColorScale, Radius = MathF.Max( l.AttenuationRadius, 0.01f ), Group = l.Group };
				if ( l.Kind != LightKind.Sphere )
				{
					// spot and rect lights shine along minus their forward axis; full angles
					lamp.Toward = -SysVec3.Normalize( new SysVec3( l.Transform.M31, l.Transform.M32, l.Transform.M33 ) );
					float outer = l.Kind == LightKind.Rect && l.RectangularShape ? 89 : Math.Clamp( l.OuterAngle * 0.5f, 0, 89 );
					lamp.Outer = MathF.Cos( outer * MathF.PI / 180 );
					lamp.Inner = MathF.Cos( Math.Clamp( l.InnerAngle * 0.5f, 0, outer ) * MathF.PI / 180 );
				}
				lamps.Add( lamp );
			}
	}

	/// <summary>A placement now has its renderer.</summary>
	public void Spawned( string bundle, int number, ModelRenderer renderer )
	{
		if ( number < 0 || !zones.TryGetValue( bundle, out var zone ) ) return;
		zone.Renderers[number] = renderer;
		Tag( zone, number );
	}

	/// <summary>Give an object its row number, as its tint.</summary>
	static void Tag( Zone zone, int number )
	{
		if ( zone.Ids is null || !zone.Ids.TryGetValue( number, out int id ) || !zone.Renderers.TryGetValue( number, out var r ) || !r.IsValid() ) return;
		r.Tint = new Color( (id >> 16 & 255) / 255f, (id >> 8 & 255) / 255f, (id & 255) / 255f );
	}

	public void Unload( string bundle )
	{
		lock ( gate )
		{
			var gone = lamps.Where( l => l.Bundle == bundle ).ToHashSet();
			if ( gone.Count > 0 )
			{
				lamps.RemoveAll( gone.Contains );
				// replaced, not edited: the worker may be reading the old array
				foreach ( var z in zones.Values ) { z.Known.ExceptWith( gone ); z.Beams = z.Beams.Where( b => !gone.Contains( b.Lamp ) ).ToArray(); z.NextBeam = 0; }
			}
			if ( !zones.Remove( bundle, out var zone ) ) return;
			patchSets++;
			foreach ( var a in zone.Data.Areas ) if ( areas.TryGetValue( a.Guid, out var now ) && now == a ) areas.Remove( a.Guid );
			zone.Slot = null;
		}
	}

	/// <summary>
	/// Once a frame, from the level. <paramref name="skyRadiance"/>: the sky's 384 finest cells (<see cref="EnlightenZone.SkyDirections"/>).
	/// </summary>
	/// <paramref name="flat"/>: the sky's mean, for where nothing better is known. <paramref name="groupNow"/>: a light group's strength at this hour.
	public void Update( Func<SysVec3[]> skyRadiance, SysVec3 sunDirection, SysVec3 sunColor, SysVec3 flat, Func<int, float> groupNow, bool enabled )
	{
		if ( atlas is null )
		{
			atlas = Texture.Create( AtlasWidth, AtlasHeight, ImageFormat.RGBA16161616F ).WithName( "catalyst_lightmap" ).WithDynamicUsage().WithData( new byte[AtlasWidth * AtlasHeight * 8] ).Finish();
			toward = Texture.Create( AtlasWidth, AtlasHeight, ImageFormat.RGBA16161616F ).WithName( "catalyst_lightmap_toward" ).WithDynamicUsage().WithData( new byte[AtlasWidth * AtlasHeight * 8] ).Finish();
			table = Texture.Create( TableWidth, TableHeight, ImageFormat.RGBA32323232F ).WithName( "catalyst_lightmap_rects" ).WithDynamicUsage().WithData( new byte[TableWidth * TableHeight * 16] ).Finish();
		}

		Upload();
		scene.RenderAttributes.Set( "CatalystLightmap_Atlas", atlas );
		scene.RenderAttributes.Set( "CatalystLightmap_Toward", toward );
		scene.RenderAttributes.Set( "CatalystLightmap_Detail", Detail );
		scene.RenderAttributes.Set( "CatalystLightmap_Rects", table );
		scene.RenderAttributes.Set( "CatalystLightmap_Info", new Vector4( TableWidth, 1f / AtlasWidth, 1f / AtlasHeight, enabled ? highestId + 1 : 0 ) );
		// rays a frame, at 1-2 microseconds each: lamps first, whatever they leave to the probes, the sun always a share
		int rays = 1600;
		if ( enabled && Lamps ) rays = TraceLamps( rays );
		probes.Update( scene.Camera?.WorldPosition ?? default, Math.Max( rays, 256 ), enabled && zones.Count > 0 );
		if ( !enabled || zones.Count == 0 ) return;

		this.sunDirection = sunDirection; this.sunColor = sunColor; this.flat = flat; this.groupNow = groupNow;
		if ( SunBounce && sunDirection.Y > 0 ) TraceSun( 400 );
		if ( !working ) _ = Round( skyRadiance );
	}

	// ------------------------------------------------------------- solving

	async Task Round( Func<SysVec3[]> skyRadiance )
	{
		working = true;
		try
		{
			Zone[] list; Dictionary<string, EnlightenArea> known; Lamp[] lit;
			lock ( gate ) { list = zones.Values.ToArray(); known = new( areas ); lit = lamps.ToArray(); }
			foreach ( var l in lit ) l.Now = Lamps ? l.Colour * (groupNow?.Invoke( l.Group ) ?? 1) : SysVec3.Zero;
			EnlightenArea Find( string guid ) => known.GetValueOrDefault( guid );
			var started = RealTime.Now;

			// objects first: a new zone needs its neighbours' patches too, so wait until this round sees them all
			if ( Settled ) foreach ( var zone in list.Where( z => !z.Placed ) )
			{
				if ( disposed ) return;
				try
				{
					await Background.Run( () => { zone.Data.FindObjects( zone.Objects, Find ); Rims( zone ); FindLoose( zone ); Arrange( zone ); } );
					if ( disposed ) return;
					patchSets++;
					Place( zone );
					zone.ObjectCount = zone.Objects.Count; zone.Objects = null;
				}
				catch ( Exception ex )
				{
					// this zone keeps the flat ambient; the others go on
					Log.Warning( $"Catalyst: indirect light for {zone.Data.Name}: {ex.Message}" );
					Unload( zones.FirstOrDefault( z => z.Value == zone ).Key ?? "" );
				}
			}

			// the meshes were only for telling objects apart; which ones are not baked at all is worth remembering
			if ( list.All( z => z.Placed ) ) lock ( meshes ) foreach ( var name in meshes.Where( m => m.Value is not null ).Select( m => m.Key ).ToList() ) meshes.Remove( name );

			var cells = await Background.Run( () => EnlightenZone.BuildSky( skyRadiance() ) );
			var sun = sunColor; var look = new Look( Bounce, Glow ? EmissiveScale : 0, Glow ? EmissiveScale * LitWindows : 0 ); bool bounceSun = SunBounce && sunDirection.Y > 0; var toSun = sunDirection;
			foreach ( var zone in list.Where( z => z.Placed ) )
			{
				if ( disposed ) return;
				await Background.Run( () =>
				{
					FindBeams( zone, lit );
					foreach ( var area in zone.Data.Areas ) zone.Data.Solve( area, cells, Find );
					Reflect( zone, look, bounceSun ? sun : SysVec3.Zero, toSun );
					Pack( zone );
				} );
				zone.Dirty = true;
			}
			if ( disposed ) return;
			var placed = list.Where( z => z.Placed ).ToArray(); int sets = patchSets; var mean = flat;
			await Background.Run( () => probes.Solve( cells, mean, ( p, n ) => Nearest( placed, p, n ), sets != solvedSets ) );
			solvedSets = sets;
			RoundMilliseconds = (float)((RealTime.Now - started) * 1000);
			await GameTask.DelaySeconds( 1 );   // the sky moves slowly, and a worker should not run hot for it
		}
		catch ( Exception ex ) { Log.Warning( ex, "Catalyst: indirect light" ); await GameTask.DelaySeconds( 5 ); }
		finally { working = false; }
	}

	readonly record struct Look( float Bounce, float Glow, float Windows );

	/// <summary>
	/// What each patch sends out: its colour's share of all the light on it - its own texel's, the sun's where it is in the
	/// sun, the lamps' that reach it - and what it gives off itself.
	/// </summary>
	static void Reflect( Zone zone, Look look, SysVec3 sun, SysVec3 toSun )
	{
		var light = zone.Data.Light;
		var direct = zone.Direct ??= zone.Data.Areas.Select( a => new SysVec3[a.Position.Length] ).ToArray();
		foreach ( var d in direct ) Array.Clear( d );
		foreach ( var b in zone.Beams ) if ( b.Seen == 2 ) direct[b.Area][b.Leaf] += b.Lamp.Now * b.Share;
		for ( int s = 0; s < zone.Data.Areas.Length; s++ )
		{
			var a = zone.Data.Areas[s];
			if ( a.Position.Length == 0 ) continue;
			// a patch without a texel of its own takes its area's mean
			var mean = SysVec3.Zero; int n = 0;
			foreach ( int t in a.LeafTexel ?? Array.Empty<int>() ) if ( t >= 0 ) { mean += new SysVec3( light[t].X, light[t].Y, light[t].Z ); n++; }
			if ( n > 0 ) mean /= n;
			var radiance = a.Radiance is null ? new SysVec3[a.Nodes] : a.Radiance;
			for ( int i = 0; i < a.Position.Length; i++ )
			{
				int t = a.LeafTexel is null ? -1 : a.LeafTexel[i];
				var e = t >= 0 ? new SysVec3( light[t].X, light[t].Y, light[t].Z ) : mean;
				if ( zone.Sunlit[s][i] == 2 ) e += sun * MathF.Max( 0, SysVec3.Dot( a.Normal[i], toSun ) );
				e += direct[s][i];
				var surface = a.Surface is null ? new SurfaceColours.Colour( SurfaceColours.Plain, default, default ) : a.Surface[i];
				radiance[i] = e * surface.Albedo * look.Bounce + surface.Emission * look.Glow + surface.Windows * look.Windows;
			}
			a.Radiance = radiance;
			a.Merge();
		}
	}

	const float PatchCell = 4;
	static (int, int, int) CellOf( SysVec3 p ) => ((int)MathF.Floor( p.X / PatchCell ), (int)MathF.Floor( p.Y / PatchCell ), (int)MathF.Floor( p.Z / PatchCell ));

	/// <summary>The zone's patches by place, for probes and lamps to find.</summary>
	static void Arrange( Zone zone )
	{
		var grid = new Dictionary<(int, int, int), List<(EnlightenArea, int)>>();
		foreach ( var a in zone.Data.Areas )
			for ( int i = 0; i < a.Position.Length; i++ )
			{
				var key = CellOf( a.Position[i] );
				if ( !grid.TryGetValue( key, out var list ) ) grid[key] = list = new();
				list.Add( (a, i) );
			}
		zone.Grid = grid;
	}

	/// <summary>The patch nearest a point on a surface, facing about the same way; null where no zone has one within a few metres.</summary>
	static (EnlightenArea, int) Nearest( Zone[] placed, SysVec3 p, SysVec3 n )
	{
		var (kx, ky, kz) = CellOf( p );
		float best = 5 * 5; (EnlightenArea, int) hit = default;
		foreach ( var zone in placed )
			for ( int x = -1; x <= 1; x++ ) for ( int y = -1; y <= 1; y++ ) for ( int z = -1; z <= 1; z++ )
			{
				if ( zone.Grid is null || !zone.Grid.TryGetValue( (kx + x, ky + y, kz + z), out var list ) ) continue;
				foreach ( var (a, i) in list )
				{
					float facing = SysVec3.Dot( a.Normal[i], n );
					if ( facing < 0.2f ) continue;
					float d = (a.Position[i] - p).LengthSquared() + 4 * (1 - facing);
					if ( d < best ) { best = d; hit = (a, i); }
				}
			}
		return hit;
	}

	/// <summary>
	/// Which patches of a zone new lamps could light, and by how much with nothing in the way: s&box's own falloff and
	/// cone for a lamp of this reach, so that the bounce goes with what the lamp visibly does.
	/// </summary>
	void FindBeams( Zone zone, Lamp[] all )
	{
		var fresh = all.Where( l => !zone.Known.Contains( l ) ).ToList();
		if ( fresh.Count == 0 ) return;
		var found = new List<Beam>();
		const float u = 10000f / (MeshSetModelLoader.MetresToUnits * MeshSetModelLoader.MetresToUnits);   // falloff 1 at 100 units
		foreach ( var l in fresh )
			for ( int s = 0; s < zone.Data.Areas.Length; s++ )
			{
				var a = zone.Data.Areas[s];
				if ( (SysVec3.Clamp( l.Position, a.Min, a.Max ) - l.Position).LengthSquared() > l.Radius * l.Radius ) continue;
				for ( int i = 0; i < a.Position.Length; i++ )
				{
					var to = l.Position - a.Position[i]; float d2 = to.LengthSquared();
					if ( d2 > l.Radius * l.Radius || d2 < 1e-4f ) continue;
					to /= MathF.Sqrt( d2 );
					float share = SysVec3.Dot( a.Normal[i], to );
					if ( share <= 0 ) continue;
					share *= Math.Clamp( u / d2 - u / (l.Radius * l.Radius), 0, 1 );
					if ( l.Outer > -1 ) share *= Math.Clamp( (SysVec3.Dot( l.Toward, -to ) - l.Outer) / MathF.Max( 0.01f, l.Inner - l.Outer ), 0, 1 );
					if ( share > 0.002f ) found.Add( new Beam { Lamp = l, Area = s, Leaf = i, Share = share } );
				}
			}
		lock ( gate )
		{
			foreach ( var l in fresh ) zone.Known.Add( l );
			if ( found.Count > 0 ) { zone.Beams = zone.Beams.Concat( found.Where( b => lamps.Contains( b.Lamp ) ) ).ToArray(); zone.NextBeam = 0; }   // from the start: one looked at during the copy would be lost
		}
	}

	/// <summary>Is a lamp in sight of a patch it could light? Both stand still, so once is enough. Returns the rays left over.</summary>
	int TraceLamps( int budget )
	{
		foreach ( var zone in All )
		{
			var beams = zone.Beams;
			while ( budget > 0 && zone.NextBeam < beams.Length )
			{
				ref var b = ref beams[zone.NextBeam++];
				if ( b.Seen != 0 ) continue;
				var a = zone.Data.Areas[b.Area];
				var from = a.Position[b.Leaf] + a.Normal[b.Leaf] * 0.1f; var to = b.Lamp.Position;
				float length = (to - from).Length();
				// stop short of the lamp: it usually sits inside its own fitting
				to = from + (to - from) * MathF.Max( 0, 1 - 0.5f / MathF.Max( length, 0.5f ) );
				var tr = scene.Trace.Ray( MeshSetModelLoader.ToSbox( from ) * MeshSetModelLoader.MetresToUnits, MeshSetModelLoader.ToSbox( to ) * MeshSetModelLoader.MetresToUnits ).IgnoreDynamic().IgnoreKeyframed().Run();
				b.Seen = (byte)(tr.Hit ? 1 : 2);
				budget--;
			}
			if ( budget <= 0 ) break;
		}
		return budget;
	}

	/// <summary>
	/// A few patches a frame: is the sun in sight? Against the collision the level spawns. The game knows this from
	/// precomputed visibility, which is not decoded.
	/// </summary>
	void TraceSun( int budget )
	{
		var list = All.Where( z => z.Placed ).ToList();
		if ( list.Count == 0 ) return;
		var dir = MeshSetModelLoader.ToSbox( sunDirection ).Normal;
		for ( int guard = 0; budget > 0 && guard < 4096; guard++ )
		{
			if ( sunZone >= list.Count ) { sunZone = 0; sunArea = 0; sunLeaf = 0; }
			var z = list[sunZone];
			if ( sunArea >= z.Data.Areas.Length ) { sunZone++; sunArea = 0; sunLeaf = 0; continue; }
			var a = z.Data.Areas[sunArea];
			if ( sunLeaf >= a.Position.Length ) { sunArea++; sunLeaf = 0; continue; }
			int i = sunLeaf++;
			if ( SysVec3.Dot( a.Normal[i], sunDirection ) <= 0 ) { z.Sunlit[sunArea][i] = 1; continue; }
			var from = MeshSetModelLoader.ToSbox( a.Position[i] + a.Normal[i] * 0.15f ) * MeshSetModelLoader.MetresToUnits;
			var tr = scene.Trace.Ray( from, from + dir * 40000 ).IgnoreDynamic().IgnoreKeyframed().Run();
			z.Sunlit[sunArea][i] = (byte)(tr.Hit ? 1 : 2);
			budget--;
		}
	}

	// ------------------------------------------------------------- atlas and table

	/// <summary>Rows for a zone's matched objects, and a place in the atlas.</summary>
	void Place( Zone zone )
	{
		lock ( gate ) if ( !zones.ContainsValue( zone ) ) return;
		zone.Slot = FindSlot( zone.Data.Width, zone.Height );
		if ( zone.Slot is null ) Log.Warning( $"Catalyst: no room in the light map for {zone.Data.Name} ({zone.Data.Width}x{zone.Height})" );
		zone.Ids = new();
		if ( zone.Slot is { } at )
		{
			int Take( int count )
			{
				if ( nextId + count >= TableWidth * TableHeight ) nextId = 1;   // around again: the oldest zones are long gone
				int id = nextId; nextId += count; highestId = Math.Max( highestId, nextId - 1 );
				return id;
			}
			void Row( int id, float x, float y, float w, float h ) { int o = id * 4; rows[o] = at.X + x; rows[o + 1] = at.Y + y; rows[o + 2] = w; rows[o + 3] = h; }

			var rects = zone.Data.Rects.Where( r => r.Object >= 0 ).GroupBy( r => r.Object ).ToDictionary( g => g.Key, g => g.ToList() );
			int loose = 0;
			for ( int p = 0; p < zone.Candidate.Length; p++ )
			{
				if ( zone.Candidate[p] >= 0 && rects.TryGetValue( zone.Candidate[p], out var own ) )
				{
					int parts = own.Max( r => r.Part ) + 1, id = Take( parts );
					for ( int k = 0; k < parts; k++ ) rows[(id + k) * 4 + 2] = 0;
					foreach ( var r in own ) Row( id + r.Part, r.X, r.Y, r.W, r.H );
					zone.Ids[p] = id;
					continue;
				}
				// one texel for the whole object: every vertex lands in its middle, whichever part it names
				int texel = zone.Loose[loose++].Texel, one = Take( 4 );
				for ( int k = 0; k < 4; k++ ) Row( one + k, texel % zone.Data.Width + 0.5f, texel / zone.Data.Width + 0.5f, 1e-4f, 1e-4f );
				zone.Ids[p] = one;
			}
		}
		rowsDirty = true;
		zone.Placed = true;
		ObjectsLit = All.Where( z => z.Placed ).Sum( z => z.Data.Rects.Where( r => r.Object >= 0 ).Select( r => r.Object ).Distinct().Count() ); Objects = All.Sum( z => z.Objects?.Count ?? z.ObjectCount );
		foreach ( var number in zone.Ids.Keys ) Tag( zone, number );
	}

	/// <summary>The first free spot on an 8-texel grid, lowest first.</summary>
	(int X, int Y)? FindSlot( int w, int h )
	{
		const int gap = 2;
		var used = All.Where( z => z.Slot is not null ).Select( z => (z.Slot.Value.X, z.Slot.Value.Y, W: z.Data.Width + gap, H: z.Height + gap) ).ToList();
		for ( int y = 0; y + h <= AtlasHeight; y += 8 )
			for ( int x = 0; x + w <= AtlasWidth; )
			{
				int next = -1;
				foreach ( var u in used )
					if ( x < u.X + u.W && x + w + gap > u.X && y < u.Y + u.H && y + h + gap > u.Y ) { next = Math.Max( next, u.X + u.W ); }
				if ( next < 0 ) return (x, y);
				x = (next + 7) & ~7;
			}
		return null;
	}

	/// <summary>
	/// Texels no surface owns take their nearest neighbour's light, two texels out, so that filtering at a chart's edge does
	/// not mix in black. Which copies which never changes, so it is worked out once.
	/// </summary>
	static void Rims( Zone zone )
	{
		var d = zone.Data; int w = d.Width, h = d.Height;
		// after a first solve, W says which texels the records cover
		foreach ( var a in d.Areas ) d.Solve( a, new SysVec3[EnlightenZone.SkyCells], _ => null );
		var from = new int[w * h]; Array.Fill( from, -1 );
		for ( int i = 0; i < from.Length; i++ ) if ( d.Light[i].W > 0 ) from[i] = i;
		for ( int pass = 0; pass < 2; pass++ )
		{
			var next = from.ToArray();
			for ( int y = 0; y < h; y++ ) for ( int x = 0; x < w; x++ )
			{
				if ( from[y * w + x] >= 0 ) continue;
				for ( int k = 0; k < 8; k++ )
				{
					int nx = x + (k switch { 0 or 4 or 5 => -1, 1 or 6 or 7 => 1, _ => 0 }), ny = y + (k switch { 2 or 4 or 6 => -1, 3 or 5 or 7 => 1, _ => 0 });
					if ( nx < 0 || ny < 0 || nx >= w || ny >= h || from[ny * w + nx] < 0 ) continue;
					next[y * w + x] = from[ny * w + nx]; break;
				}
			}
			from = next;
		}
		zone.Fill = from;
	}

	/// <summary>
	/// Objects without a rectangle: a texel each, in rows added below the zone's map, and the lit texels around them it
	/// averages - those of the nearest patches, weighted by closeness.
	/// </summary>
	static void FindLoose( Zone zone )
	{
		var d = zone.Data;
		zone.Loose.Clear();
		var matched = d.Rects.Where( r => r.Object >= 0 ).Select( r => r.Object ).ToHashSet();
		var patches = d.Areas.SelectMany( a => a.LeafTexel is null ? Enumerable.Empty<(SysVec3, int)>() : a.Position.Select( ( p, i ) => (p, a.LeafTexel[i]) ).Where( x => x.Item2 >= 0 ) ).ToList();
		const float cell = 8;
		static (int, int, int) Key( SysVec3 p ) => ((int)MathF.Floor( p.X / cell ), (int)MathF.Floor( p.Y / cell ), (int)MathF.Floor( p.Z / cell ));
		var grid = patches.GroupBy( p => Key( p.Item1 ) ).ToDictionary( g => g.Key, g => g.ToList() );
		for ( int p = 0; p < zone.Candidate.Length; p++ )
		{
			if ( zone.Candidate[p] >= 0 && matched.Contains( zone.Candidate[p] ) ) continue;
			var c = zone.Centres[p]; var (kx, ky, kz) = Key( c );
			var near = new List<(int Texel, float D)>();
			for ( int reach = 1; reach <= 3 && near.Count < 4; reach++ )
			{
				near.Clear();
				for ( int x = -reach; x <= reach; x++ ) for ( int y = -reach; y <= reach; y++ ) for ( int z = -reach; z <= reach; z++ )
					if ( grid.TryGetValue( (kx + x, ky + y, kz + z), out var list ) ) foreach ( var (at, texel) in list ) near.Add( (texel, (at - c).LengthSquared()) );
			}
			var around = near.OrderBy( n => n.D ).Take( 8 ).Select( n => (n.Texel, Weight: 1 / (n.D + 1)) ).ToArray();
			float sum = around.Sum( n => n.Weight );
			zone.Loose.Add( (d.Width * d.Height + zone.Loose.Count, around.Select( n => (n.Texel, n.Weight / sum) ).ToArray()) );
		}
		zone.Height = d.Height + (zone.Loose.Count + d.Width - 1) / d.Width;
	}

	static void Pack( Zone zone )
	{
		var light = zone.Data.Light; var px = zone.Pixels ??= new Half[zone.Data.Width * zone.Height * 4];
		var way = zone.Data.Direction; var to = zone.Toward ??= new Half[px.Length];
		lock ( px )
		{
			// with no patch anywhere near, the zone's mean
			var mean = SysVec3.Zero; int lit = 0;
			foreach ( var l in light ) if ( l.W > 0 ) { mean += new SysVec3( l.X, l.Y, l.Z ); lit++; }
			if ( lit > 0 ) mean /= lit;
			foreach ( var (texel, around) in zone.Loose )
			{
				var e = around.Length == 0 ? mean : SysVec3.Zero;
				foreach ( var (from, weight) in around ) e += new SysVec3( light[from].X, light[from].Y, light[from].Z ) * weight;
				px[4 * texel] = (Half)e.X; px[4 * texel + 1] = (Half)e.Y; px[4 * texel + 2] = (Half)e.Z; px[4 * texel + 3] = (Half)1f;
			}
			for ( int i = 0; i < light.Length; i++ )
			{
				int f = zone.Fill[i]; var l = f < 0 ? default : light[f];
				var w = f < 0 ? default : way[f];   // Y up to Z up, and 0..1 as the shader expects it
				to[4 * i] = (Half)(w.Z * 0.5f + 0.5f); to[4 * i + 1] = (Half)(w.X * 0.5f + 0.5f); to[4 * i + 2] = (Half)(w.Y * 0.5f + 0.5f); to[4 * i + 3] = (Half)w.W;
				px[4 * i] = (Half)l.X; px[4 * i + 1] = (Half)l.Y; px[4 * i + 2] = (Half)l.Z; px[4 * i + 3] = (Half)1f;
			}
		}
	}

	/// <summary>Main thread: at most one zone's pixels a frame.</summary>
	void Upload()
	{
		if ( rowsDirty ) { rowsDirty = false; table.Update<float>( rows.AsSpan(), 0, 0, TableWidth, TableHeight ); }
		foreach ( var zone in All )
		{
			if ( !zone.Dirty || zone.Slot is not { } at || zone.Pixels is null ) continue;
			zone.Dirty = false;
			lock ( zone.Pixels )
			{
				atlas.Update<Half>( zone.Pixels.AsSpan(), at.X, at.Y, zone.Data.Width, zone.Height );
				toward.Update<Half>( zone.Toward.AsSpan(), at.X, at.Y, zone.Data.Width, zone.Height );
			}
			break;
		}
	}

	public void Dispose()
	{
		disposed = true;
		scene.RenderAttributes.Set( "CatalystLightmap_Info", Vector4.Zero );
		probes.Dispose();
		atlas?.Dispose(); toward?.Dispose(); table?.Dispose(); atlas = toward = table = null;
		// nothing of a closed city stays behind, whoever still remembers this object
		lock ( gate ) { zones.Clear(); areas.Clear(); lamps.Clear(); }
		lock ( meshes ) meshes.Clear();
		colours = null; coloursOf = null; groupNow = null; rows = Array.Empty<float>(); Mount = null;
	}
}
