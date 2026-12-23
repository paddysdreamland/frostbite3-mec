using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.Base;

/// <summary>
/// Light for what moves - the player, their weapon, loose props: a grid of probes around the camera, handed to s&amp;box as
/// one of its own indirect light volumes, so that every material takes it. The game has probes of its own for this; their
/// format is not decoded, so these are ours: each looks once along 64 rays to see which surface patch or bit of sky lies
/// there, and from then on only their light is added up again. Probes keep to world positions, so walking costs only the
/// new ones at the edge.
/// </summary>
sealed class FrostbiteProbes
{
	const int CountX = 24, CountY = 24, CountZ = 8, Density = 9, Rays = 64, Light = 8, Depth = 16;
	const float Step = 1024f / Density;        // units; what a density of 9 comes to (about 3 m)
	const float Reach = 2400;                  // units a ray looks

	sealed class Probe
	{
		public (SysVec3 Position, SysVec3 Normal)[] Hit = new (SysVec3, SysVec3)[Rays];   // metres
		public float[] Distance = new float[Rays];                                        // units; Reach: the sky
		public (EnlightenArea Area, int Leaf)[] Source;                                   // per ray, null area: nothing known there
		public bool Traced, Inside;
	}

	readonly Scene scene;
	readonly Dictionary<Vector3Int, Probe> probes = new();
	readonly List<Vector3Int> wanted = new();
	Vector3Int origin = new( int.MinValue, 0, 0 );
	GameObject holder; IndirectLightVolume volume;
	Texture irradiance, distance, state;
	// written by the worker, shown by the main thread, then written again: these are megabytes, and new ones every round
	// would have the garbage collector stop the game for seconds at a time
	readonly byte[] light = new byte[CountX * Light * CountY * Light * CountZ * 8], depth = new byte[CountX * Depth * CountY * Depth * CountZ * 8], active = new byte[CountX * CountY * CountZ * 8];
	Vector3Int readyOrigin, depthOrigin = new( int.MinValue, 0, 0 ); int depthTraced = -1; bool depthChanged;
	volatile bool ready;

	static readonly Vector3[] Directions = Enumerable.Range( 0, Rays ).Select( i =>
	{
		float z = 1 - (2 * i + 1f) / Rays, r = MathF.Sqrt( 1 - z * z ), a = i * 2.39996323f;
		return new Vector3( r * MathF.Cos( a ), r * MathF.Sin( a ), z );
	} ).ToArray();

	// the nearest of the sky's cells for each ray, and each texel's share of each ray
	static readonly int[] SkyCell = Directions.Select( d => { var y = new SysVec3( d.y, d.z, d.x ); int best = 0; for ( int i = 1; i < EnlightenZone.SkyDirections.Length; i++ ) if ( SysVec3.Dot( EnlightenZone.SkyDirections[i], y ) > SysVec3.Dot( EnlightenZone.SkyDirections[best], y ) ) best = i; return best; } ).ToArray();
	static readonly float[] LightWeights = Weights( Light, 1 ), DepthWeights = Weights( Depth, 12 );

	/// <summary>The engine reads a texel's light for the normal opposite to the direction it stands for, and distances likewise.</summary>
	static float[] Weights( int size, float power )
	{
		var w = new float[size * size * Rays];
		for ( int y = 0; y < size; y++ ) for ( int x = 0; x < size; x++ )
		{
			float ox = (x + 0.5f) / size * 2 - 1, oy = (y + 0.5f) / size * 2 - 1, z = 1 - MathF.Abs( ox ) - MathF.Abs( oy );
			var d = new Vector3( ox, oy, z );
			if ( z < 0 ) d = new Vector3( (1 - MathF.Abs( oy )) * (ox >= 0 ? 1 : -1), (1 - MathF.Abs( ox )) * (oy >= 0 ? 1 : -1), z );
			d = -d.Normal;
			int at = (y * size + x) * Rays; float sum = 0;
			for ( int r = 0; r < Rays; r++ ) { float k = MathF.Pow( MathF.Max( 0, Vector3.Dot( d, Directions[r] ) ), power ); w[at + r] = k; sum += k; }
			for ( int r = 0; r < Rays; r++ ) w[at + r] /= sum;
		}
		return w;
	}

	public FrostbiteProbes( Scene scene ) => this.scene = scene;

	public int Traced { get { lock ( probes ) return probes.Values.Count( p => p.Traced ); } }

	/// <summary>Main thread, once a frame: follow the camera, look along some rays, show what the worker finished.</summary>
	public int Update( Vector3 camera, int budget, bool enabled )
	{
		if ( !enabled ) { if ( volume.IsValid() ) volume.Enabled = false; return budget; }
		Show();

		var centre = new Vector3Int( (int)MathF.Round( camera.x / Step ), (int)MathF.Round( camera.y / Step ), (int)MathF.Round( camera.z / Step ) );
		var o = centre - new Vector3Int( CountX / 2, CountY / 2, CountZ / 2 );
		if ( origin.x == int.MinValue || Math.Abs( o.x - origin.x ) > 3 || Math.Abs( o.y - origin.y ) > 3 || Math.Abs( o.z - origin.z ) > 1 )
		{
			origin = o;
			lock ( probes )
			{
				wanted.Clear();
				for ( int z = 0; z < CountZ; z++ ) for ( int y = 0; y < CountY; y++ ) for ( int x = 0; x < CountX; x++ )
				{
					var key = o + new Vector3Int( x, y, z );
					if ( !probes.ContainsKey( key ) ) wanted.Add( key );
				}
				wanted.Sort( ( a, b ) => ((Vector3)(b - centre)).LengthSquared.CompareTo( ((Vector3)(a - centre)).LengthSquared ) );   // nearest last, taken from the end
				foreach ( var far in probes.Keys.Where( k => Math.Abs( k.x - centre.x ) > CountX || Math.Abs( k.y - centre.y ) > CountY || Math.Abs( k.z - centre.z ) > 2 * CountZ ).ToList() ) probes.Remove( far );
			}
		}

		while ( budget > 0 && wanted.Count > 0 )
		{
			var key = wanted[^1]; wanted.RemoveAt( wanted.Count - 1 );
			var from = new Vector3( key.x, key.y, key.z ) * Step;
			var p = new Probe(); int inside = 0;
			for ( int r = 0; r < Rays; r++ )
			{
				var tr = scene.Trace.Ray( from, from + Directions[r] * Reach ).IgnoreDynamic().IgnoreKeyframed().Run();
				if ( tr.StartedSolid ) { p.Inside = true; break; }
				p.Distance[r] = tr.Hit ? tr.Distance : Reach;
				if ( !tr.Hit ) continue;
				if ( Vector3.Dot( tr.Normal, Directions[r] ) > 0 ) inside++;
				p.Hit[r] = (ToFrostbite( tr.HitPosition ), new SysVec3( tr.Normal.y, tr.Normal.z, tr.Normal.x ));
			}
			p.Inside |= inside > Rays / 3;
			p.Traced = true;
			lock ( probes ) probes[key] = p;
			budget -= Rays;
		}
		return budget;
	}

	static SysVec3 ToFrostbite( Vector3 v ) => new SysVec3( v.y, v.z, v.x ) / MeshSetModelLoader.MetresToUnits;

	/// <summary>Worker thread, once a round: add up the light at every probe of the grid. <paramref name="nearest"/> finds the patch at a point.</summary>
	public void Solve( SysVec3[] sky, SysVec3 fallback, Func<SysVec3, SysVec3, (EnlightenArea, int)> nearest, bool patchesChanged )
	{
		var o = origin;
		if ( o.x == int.MinValue || ready ) return;
		int traced = Traced;
		depthChanged = o != depthOrigin || traced != depthTraced;   // distances stay as they are while the same probes stand there
		depthOrigin = o; depthTraced = traced;
		int lw = CountX * Light, lh = CountY * Light, dw = CountX * Depth, dh = CountY * Depth;
		float far = Step * MathF.Sqrt( 3 );   // distances are stored as shares of a cell's diagonal
		var from = new SysVec3[Rays]; var d = new float[Rays];
		for ( int z = 0; z < CountZ; z++ ) for ( int y = 0; y < CountY; y++ ) for ( int x = 0; x < CountX; x++ )
		{
			Probe p; lock ( probes ) probes.TryGetValue( o + new Vector3Int( x, y, z ), out p );
			int s = ((z * CountY + y) * CountX + x) * 4;
			Put( active, s + 3, p is { Inside: true } ? 0f : 1f );
			if ( p is { Inside: true } ) continue;
			if ( p is not null && (p.Source is null || patchesChanged) )
			{
				var source = new (EnlightenArea, int)[Rays];
				for ( int r = 0; r < Rays; r++ ) if ( p.Distance[r] < Reach ) source[r] = nearest( p.Hit[r].Position, p.Hit[r].Normal );
				p.Source = source;
			}
			for ( int r = 0; r < Rays; r++ )
			{
				if ( p is null ) { from[r] = fallback; d[r] = 1; continue; }   // not looked around yet
				d[r] = MathF.Min( p.Distance[r] / far, 1 );
				from[r] = p.Distance[r] >= Reach ? sky[SkyCell[r]] : p.Source[r] is { Area: { Radiance: { } sent } } q ? sent[q.Leaf] : fallback * 0.4f;
			}
			for ( int ty = 0; ty < Light; ty++ ) for ( int tx = 0; tx < Light; tx++ )
			{
				var sum = SysVec3.Zero; int w = (ty * Light + tx) * Rays;
				for ( int r = 0; r < Rays; r++ ) sum += from[r] * LightWeights[w + r];
				int t = ((z * lh + y * Light + ty) * lw + x * Light + tx) * 4;
				Put( light, t, sum.X ); Put( light, t + 1, sum.Y ); Put( light, t + 2, sum.Z ); Put( light, t + 3, 1 );
			}
			if ( depthChanged ) for ( int ty = 0; ty < Depth; ty++ ) for ( int tx = 0; tx < Depth; tx++ )
			{
				float mean = 0, square = 0; int w = (ty * Depth + tx) * Rays;
				for ( int r = 0; r < Rays; r++ ) { float k = DepthWeights[w + r]; mean += d[r] * k; square += d[r] * d[r] * k; }
				int t = ((z * dh + y * Depth + ty) * dw + x * Depth + tx) * 4;
				Put( depth, t, mean ); Put( depth, t + 1, MathF.Sqrt( MathF.Max( 0, square - mean * mean ) ) );
			}
		}
		readyOrigin = o;
		ready = true;
	}

	/// <summary>Main thread: the new light and the volume's place change together.</summary>
	void Show()
	{
		if ( !ready ) return;
		irradiance ??= Texture.CreateVolume( CountX * Light, CountY * Light, CountZ, ImageFormat.RGBA16161616F ).WithName( "catalyst_probe_light" ).WithDynamicUsage().Finish();
		distance ??= Texture.CreateVolume( CountX * Depth, CountY * Depth, CountZ, ImageFormat.RGBA16161616F ).WithName( "catalyst_probe_distance" ).WithDynamicUsage().Finish();
		state ??= Texture.CreateVolume( CountX, CountY, CountZ, ImageFormat.RGBA16161616F ).WithName( "catalyst_probe_state" ).WithDynamicUsage().Finish();
		irradiance.Update3D( light, 0, 0, 0, CountX * Light, CountY * Light, CountZ );
		if ( depthChanged ) distance.Update3D( depth, 0, 0, 0, CountX * Depth, CountY * Depth, CountZ );
		state.Update3D( active, 0, 0, 0, CountX, CountY, CountZ );
		if ( !volume.IsValid() )
		{
			holder = new GameObject( scene, true, "Catalyst probes" ) { NetworkMode = NetworkMode.Never, Flags = GameObjectFlags.NotSaved };
			volume = holder.AddComponent<IndirectLightVolume>( false );
			// a hair short of whole steps: the count is rounded up
			volume.Bounds = new BBox( Vector3.Zero, new Vector3( CountX - 1, CountY - 1, CountZ - 1 ) * Step - 0.01f );
			volume.ProbeDensity = Density;
			volume.BakeVersion = 1;
			volume.BlendDistance = 2 * Step;
			volume.IrradianceTexture = irradiance; volume.DistanceTexture = distance; volume.RelocationTexture = state;
		}
		var at = new Vector3( readyOrigin.x, readyOrigin.y, readyOrigin.z ) * Step;
		if ( holder.WorldPosition != at ) holder.WorldPosition = at;
		volume.Enabled = true;
		ready = false;
	}

	/// <summary>Value <paramref name="i"/> of a half-float texture's bytes.</summary>
	static void Put( byte[] to, int i, float v ) => BitConverter.TryWriteBytes( to.AsSpan( 2 * i, 2 ), (Half)v );

	public void Dispose()
	{
		if ( holder.IsValid() ) holder.Destroy();
		irradiance?.Dispose(); distance?.Dispose(); state?.Dispose();
		irradiance = distance = state = null;
	}
}
