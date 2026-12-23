using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>A placed object's rectangle in its zone's lightmap, in texels. Its mesh's RadiosityTexCoord (0..1) spans it.</summary>
public sealed class EnlightenRect
{
	public ulong Id;        // the game's instance id; how it is made is not known, so objects are found by FindObjects
	public float X, Y, W, H;
	public int Area;
	public int Part;        // objects with several rectangles: which one, as the mesh sections number them
	public int Object = -1; // index into the placements given to FindObjects, -1 while unknown
}

/// <summary>
/// One lit area (an Enlighten "system"): its texels in the zone's lightmap, and the surface patches its own geometry
/// offers to others as light sources. Leaves are the patches (about 2.5 m); each merged node stands for a run of
/// earlier nodes, for surfaces far away.
/// </summary>
public sealed class EnlightenArea
{
	public string Guid;
	public EnlightenZone Zone;
	public int X, Y, W, H;
	public Vector3 Min, Max;          // world metres
	public Vector3[] Position = Array.Empty<Vector3>(), Normal = Array.Empty<Vector3>();   // per leaf
	public byte[] Samples = Array.Empty<byte>();     // per leaf: how many surface samples it gathered, its weight in a merge
	public byte[] Children = Array.Empty<byte>();    // per merged node
	public SurfaceColours.Colour[] Surface;   // per leaf, once objects are known
	public int[] LeafTexel;           // zone texel nearest each leaf (-1: none), once objects are known
	public Vector3[] Radiance;        // what each node sends out (radiosity / pi), leaves then merged; null until first computed
	internal int Transport;           // offset of its GESG block
	public int Nodes => Position.Length + Children.Length;

	/// <summary>Fill the merged nodes from the leaves: sample-weighted means, children in index order level by level.</summary>
	public void Merge()
	{
		int leaves = Position.Length, next = 0;
		var weight = new float[Nodes];
		for ( int i = 0; i < leaves; i++ ) weight[i] = MathF.Max( Samples[i], 1 );
		for ( int m = 0; m < Children.Length; m++ )
		{
			var sum = Vector3.Zero; float w = 0;
			for ( int c = 0; c < Children[m] && next < leaves + m; c++, next++ ) { sum += Radiance[next] * weight[next]; w += weight[next]; }
			Radiance[leaves + m] = w > 0 ? sum / w : Vector3.Zero;
			weight[leaves + m] = w;
		}
	}
}

/// <summary>
/// A streaming zone's EnlightenDatabase: the precomputed light transport Catalyst bakes for its static geometry. Format
/// worked out from the data alone (memory: catalyst-enlighten-data) and checked against the game's own baked sky
/// visibility; the solver is ours, after Geomerics' published method, not a copy of theirs.
/// For every lightmap texel it lists the surface patches and sky cells that light it and how strongly:
/// weight = scale / 65536 x (detail / 15)^2, so a texel with nothing but sky above it sums to 1.
/// </summary>
public sealed class EnlightenZone
{
	public const uint ResType = 0x70C5CB3E;
	/// <summary>Sky cells: a cube map's 8x8, 4x4, 2x2 and 1x1 levels (D3D face order) and their mean.</summary>
	public const int SkyCells = 511;

	public string Name;
	public int Width, Height;
	public readonly List<EnlightenRect> Rects = new();
	public EnlightenArea[] Areas = Array.Empty<EnlightenArea>();
	/// <summary>Light at each texel as a white surface would return it (irradiance / pi); W 0 where no object has a texel.</summary>
	public Vector4[] Light;
	/// <summary>Where a texel's light mostly comes from (unit, world, Y up) and, in W, how much it is of one mind: 0 from all around, 1 from one spot.</summary>
	public Vector4[] Direction;
	/// <summary>Texel positions in world metres, once objects are known (W 0: none).</summary>
	public Vector4[] TexelPosition;
	SurfaceColours.Colour[] texelSurface;
	byte[] data;

	int I( int o ) => BitConverter.ToInt32( data, o );
	int U( int o ) => BitConverter.ToUInt16( data, o );
	float F( int o ) => BitConverter.ToSingle( data, o );
	static int Align( int x ) => (x + 15) & ~15;
	string GuidAt( int o ) => Convert.ToHexString( data, o, 16 );

	public static EnlightenZone Read( string name, byte[] d )
	{
		var z = new EnlightenZone { Name = name, data = d };
		z.Width = z.I( 0 ); z.Height = z.I( 4 );
		z.Light = new Vector4[z.Width * z.Height]; z.Direction = new Vector4[z.Width * z.Height];
		int count = z.I( 0x28 ), table = z.I( 0x2c );

		// the patches' positions and facings come after the last transport block, one run per area
		int at = 0;
		for ( int g = 0; g + 8 <= d.Length; g += 4 ) if ( z.Tag( g, 'S', 'G' ) ) at = g;
		z.Areas = new EnlightenArea[count];
		for ( int s = 0; s < count; s++ )
		{
			// the area's entry points at its lightmap block {GUID, width, height, ..., transport} and its geometry block
			// {GUID, offset, 0, size}; an area lit by probes alone has no lightmap block
			int o = table + 0x70 * s, block = z.I( o + 64 ), shape = z.I( o + 80 );
			var a = z.Areas[s] = new EnlightenArea
			{
				Zone = z, Guid = block > 0 ? z.GuidAt( block ) : shape > 0 ? z.GuidAt( shape ) : "", Transport = -1, X = z.I( o + 32 ), Y = z.I( o + 36 ),
				Min = new( z.F( o ), z.F( o + 4 ), z.F( o + 8 ) ), Max = new( z.F( o + 16 ), z.F( o + 20 ), z.F( o + 24 ) ),
			};
			if ( block > 0 )
			{
				a.W = z.I( block + 16 ); a.H = z.I( block + 20 );
				int transport = z.I( block + 48 );
				if ( transport > 0 && transport + 12 <= d.Length && z.Tag( transport, 'S', 'G' ) ) a.Transport = transport;
			}
			if ( shape <= 0 ) continue;
			int geo = z.I( shape + 16 ), end = Math.Min( d.Length - 16, geo + z.I( shape + 24 ) + 64 );
			while ( geo < end && !z.Tag( geo, 'D', 'G' ) ) geo += 4;
			if ( geo >= end ) continue;
			int leaves = z.I( geo + 8 ), merged = z.I( geo + 12 );
			if ( leaves <= 0 ) continue;
			int from = at;
			while ( from + 32 * leaves <= d.Length && !z.IsRun( from, leaves, a ) ) from += 16;
			if ( from + 32 * leaves > d.Length ) continue;   // not found: this area then sends no light
			at = from + 32 * leaves;
			a.Samples = d[(geo + 16)..(geo + 16 + leaves)]; a.Children = d[(geo + 16 + leaves)..(geo + 16 + leaves + merged)];
			a.Position = new Vector3[leaves]; a.Normal = new Vector3[leaves];
			for ( int i = 0; i < leaves; i++ )
			{
				int p = from + 32 * i;
				a.Position[i] = new( z.F( p ), z.F( p + 4 ), z.F( p + 8 ) );
				a.Normal[i] = new( z.F( p + 16 ), z.F( p + 20 ), z.F( p + 24 ) );
			}
		}

		int n = z.I( 0x10 ), ids = z.I( 0x18 );
		for ( int i = 0; i < n; i++ )
		{
			int o = ids + 32 * i, t = z.I( o + 16 );
			for ( int k = 0; k < z.I( o + 8 ); k++, t += 32 )
			{
				var r = new EnlightenRect { Part = k, Id = BitConverter.ToUInt64( d, o ), W = z.F( t ) * z.Width, H = z.F( t + 12 ) * z.Height, X = z.F( t + 16 ) * z.Width, Y = z.F( t + 20 ) * z.Height };
				float cx = r.X + r.W / 2, cy = r.Y + r.H / 2;
				r.Area = Array.FindIndex( z.Areas, a => cx >= a.X && cx < a.X + a.W && cy >= a.Y && cy < a.Y + a.H );
				z.Rects.Add( r );
			}
		}
		return z;
	}

	/// <summary>An Enlighten block's tag: "GE", two letters, and a small version number.</summary>
	bool Tag( int o, char a, char b ) => data[o] == 'G' && data[o + 1] == 'E' && data[o + 2] == a && data[o + 3] == b && (uint)I( o + 4 ) <= 64;

	/// <summary>An area's whole run of patches: every entry well formed, and the ends inside its bounds.</summary>
	bool IsRun( int o, int leaves, EnlightenArea a )
	{
		if ( !IsLeaf( o ) || !IsLeaf( o + 32 * (leaves - 1) ) ) return false;
		foreach ( int p in new[] { o, o + 32 * (leaves / 2), o + 32 * (leaves - 1) } )
			if ( F( p ) < a.Min.X - 3 || F( p + 4 ) < a.Min.Y - 3 || F( p + 8 ) < a.Min.Z - 3 || F( p ) > a.Max.X + 3 || F( p + 4 ) > a.Max.Y + 3 || F( p + 8 ) > a.Max.Z + 3 ) return false;
		for ( int i = 1; i < leaves; i++ ) if ( !IsLeaf( o + 32 * i ) ) return false;
		return true;
	}

	/// <summary>float3 position, 1, float3 unit normal, 0.</summary>
	bool IsLeaf( int o )
	{
		if ( F( o + 12 ) != 1f || I( o + 28 ) != 0 ) return false;
		var n = new Vector3( F( o + 16 ), F( o + 20 ), F( o + 24 ) );
		return MathF.Abs( n.LengthSquared() - 1 ) < 0.02f;
	}

	/// <summary>One transport record's parts: A texels lit by C sources, in B groups that share a direction row and a normal.</summary>
	struct Record
	{
		public int A, B, C, K, Scale, Index, PerSystem, Base, Detail, X, Y, Normal, Systems;
		/// <summary>Texel a's detail value for source c, 0..15.</summary>
		public readonly int DetailAt( byte[] d, int a, int c ) { int v = d[Detail + (a * C + c) / 2]; return (c & 1) == 0 ? v & 15 : v >> 4; }
	}

	int RecordCount( EnlightenArea a ) => a.Transport < 0 ? 0 : I( a.Transport + 8 );

	Record RecordAt( EnlightenArea area, int r )
	{
		int g = area.Transport, e = g + 32 + 16 * r;
		var x = new Record { A = U( e ), B = U( e + 2 ), C = U( e + 4 ), K = I( g + 12 ), Systems = g + 32 + 16 * I( g + 8 ) };
		x.Scale = e + I( e + 12 );   // the offset counts from its own entry
		x.Index = x.Scale + 2 * x.C; x.PerSystem = x.Index + 2 * x.C;
		x.Base = x.Scale + Align( 4 * x.C + 4 * x.K ); x.Detail = x.Base + x.B * x.C;
		x.X = x.Detail + x.A * x.C / 2; x.Y = x.X + 2 * x.A; x.Normal = x.Y + 2 * x.A;
		return x;
	}

	/// <summary>The sky's own entry in an area's list of light sources.</summary>
	bool IsSky( int guid ) => BitConverter.ToUInt64( data, guid ) == 0;

	/// <summary>GUIDs of every area whose light reaches this one, for finding them across the loaded zones.</summary>
	public IEnumerable<string> Sources( EnlightenArea a )
	{
		if ( a.Transport < 0 ) yield break;
		int k = I( a.Transport + 12 ), at = a.Transport + 32 + 16 * I( a.Transport + 8 );
		for ( int i = 0; i < k; i++ ) yield return GuidAt( at + 16 * i );
	}

	/// <summary>
	/// Light every texel of an area into <see cref="Light"/>. <paramref name="sky"/>: radiance of the sky's 511 cells.
	/// <paramref name="find"/>: an area by GUID, null when its zone is not loaded; its patches then count as dark.
	/// </summary>
	public void Solve( EnlightenArea area, Vector3[] sky, Func<string, EnlightenArea> find )
	{
		if ( area.Transport < 0 ) return;
		int k0 = I( area.Transport + 12 ), guids = area.Transport + 32 + 16 * I( area.Transport + 8 );
		var sources = new Vector3[k0][];
		for ( int k = 0; k < k0; k++ )
		{
			int g = guids + 16 * k;
			// a coarse sky (31 cells) is the same cube from its 2x2 level down
			if ( IsSky( g ) ) sources[k] = I( guids + 16 * k0 + 4 * k ) < 100 ? sky[480..] : sky;
			else sources[k] = find( GuidAt( g ) )?.Radiance;
		}

		var send = new Vector3[256]; var bright = new float[256];
		for ( int n = RecordCount( area ), r = 0; r < n; r++ )
		{
			var x = RecordAt( area, r );
			if ( send.Length < x.C ) send = new Vector3[x.C * 2];
			int p = 0;
			for ( int k = 0; k < x.K; k++ )
			{
				var from = sources[k];
				for ( int i = U( x.PerSystem + 2 * k ); i > 0 && p < x.C; i--, p++ )
				{
					int node = U( x.Index + 2 * p );
					send[p] = from is null || node >= from.Length ? Vector3.Zero : from[node] * (U( x.Scale + 2 * p ) / (65536f * 225f));
				}
			}
			for ( ; p < x.C; p++ ) send[p] = Vector3.Zero;
			if ( bright.Length < x.C ) bright = new float[send.Length];
			for ( int c = 0; c < x.C; c++ ) bright[c] = send[c].X * 0.2126f + send[c].Y * 0.7152f + send[c].Z * 0.0722f;
			bool complete = x.A == 4 * x.B;

			int at = x.Detail;
			for ( int a = 0; a < x.A; a++ )
			{
				var sum = Vector3.Zero;
				// the group whose directions this texel shares; only whole records say which, the rest take the nearest in order
				int group = complete ? (a < x.B ? a : (a - x.B) / 3) : Math.Min( a, x.B - 1 );
				int codes = x.Base + group * x.C;
				var toward = Vector3.Zero; float total = 0;
				for ( int c = 0; c < x.C; c += 2 )
				{
					int v = data[at++], lo = v & 15, hi = v >> 4;
					if ( v == 0 ) continue;
					lo *= lo; hi *= hi;
					sum += send[c] * lo + send[c + 1] * hi;
					float bl = bright[c] * lo, bh = bright[c + 1] * hi;
					total += bl + bh;
					if ( group >= 0 ) toward += Directions[data[codes + c]] * bl + Directions[data[codes + c + 1]] * bh;
				}
				int tx = area.X + U( x.X + 2 * a ), ty = area.Y + U( x.Y + 2 * a );
				if ( tx >= Width || ty >= Height ) continue;
				Light[ty * Width + tx] = new Vector4( sum, 1 );
				float length = toward.Length();
				Direction[ty * Width + tx] = length > 1e-9f ? new Vector4( toward / length, MathF.Min( 1, length / total ) ) : default;
			}
		}
	}

	// ------------------------------------------------------------- which object owns which rectangle

	/// <summary>A static object that may own a rectangle: its mesh's lightmap-mapped triangles and where it stands (metres).</summary>
	public sealed class Candidate { public LightmapMesh Mesh; public Matrix4x4 Transform; }

	/// <summary>
	/// Find each rectangle's object. The game matches them by a 64-bit id whose recipe is unknown, so this uses what the
	/// records say: a texel knows the direction of each patch that lights it, and where those patches are, so the right
	/// object is the one whose surface, laid into the rectangle, sees them in those directions. Identical copies of a
	/// mesh differ by where they stand, which is what this measures. Returns how many were found.
	/// </summary>
	public int FindObjects( IReadOnlyList<Candidate> objects, Func<string, EnlightenArea> find, float accept = 0.2f )
	{
		TexelPosition = new Vector4[Width * Height];
		texelSurface = new SurfaceColours.Colour[Width * Height];
		var texelNormal = new Vector3[Width * Height];
		var views = new Dictionary<int, List<(Vector3 Direction, Vector3 Patch, float Weight)>>();
		var whole = new HashSet<int>();   // texels whose record is fully understood, see ReadViews
		foreach ( var area in Areas ) ReadViews( area, find, views, texelNormal, whole );

		var scores = new List<(float Score, EnlightenRect Rect, int Object)>();
		var rasters = new Dictionary<(LightmapMesh, int, int, int), LightmapMesh.Texel[]>();
		LightmapMesh.Texel[] Raster( LightmapMesh mesh, int part, int w, int h )
		{
			if ( !rasters.TryGetValue( (mesh, part, w, h), out var t ) ) rasters[(mesh, part, w, h)] = t = mesh.Rasterise( part, w, h );
			return t;
		}
		const float slack = 0.5f;
		var bounds = objects.Select( o => Enumerable.Range( 0, o.Mesh.Parts ).Select( p => o.Mesh.Bounds( p, o.Transform ) ).ToArray() ).ToArray();
		foreach ( var r in Rects )
		{
			if ( r.Area < 0 || r.W < 0.5f || r.H < 0.5f ) continue;
			var area = Areas[r.Area];
			int w = (int)MathF.Round( r.W ), h = (int)MathF.Round( r.H ), x0 = (int)MathF.Round( r.X ), y0 = (int)MathF.Round( r.Y );
			// the texels that know their sources' directions; a few dozen spread over the rectangle settle it
			var probes = new List<(int X, int Y, List<(Vector3, Vector3, float)> Views, Vector3 Normal)>();
			for ( int y = 0; y < h; y++ ) for ( int x = 0; x < w; x++ )
				if ( x0 + x >= 0 && y0 + y >= 0 && x0 + x < Width && y0 + y < Height && views.TryGetValue( (y0 + y) * Width + x0 + x, out var v ) ) probes.Add( (x, y, v, texelNormal[(y0 + y) * Width + x0 + x]) );
			// records of whole groups are certain; the others only where a small rectangle has too few of those
			if ( probes.Count( p => whole.Contains( (y0 + p.Y) * Width + x0 + p.X ) ) is >= 8 ) probes.RemoveAll( p => !whole.Contains( (y0 + p.Y) * Width + x0 + p.X ) );
			int step = Math.Max( 1, probes.Count / 48 );
			for ( int i = 0; i < objects.Count; i++ )
			{
				var o = objects[i];
				if ( r.Part >= o.Mesh.Parts ) continue;
				var (lo, hi) = bounds[i][r.Part];
				if ( lo.X < area.Min.X - slack || lo.Y < area.Min.Y - slack || lo.Z < area.Min.Z - slack || hi.X > area.Max.X + slack || hi.Y > area.Max.Y + slack || hi.Z > area.Max.Z + slack ) continue;
				var raster = Raster( o.Mesh, r.Part, w, h );
				float sum = 0, total = 0;
				for ( int q = 0; q < probes.Count; q += step )
				{
					var (x, y, v, normal) = probes[q];
					var t = raster[y * w + x];
					float facing = -1;
					if ( t.Covered )
					{
						var p = Vector3.Transform( t.Position, o.Transform );
						facing = Vector3.Dot( Vector3.Normalize( Vector3.TransformNormal( t.Normal, o.Transform ) ), normal );
						foreach ( var (direction, patch, weight) in v )
						{
							var to = patch - p; float d = to.Length();
							if ( d < 1 ) continue;
							// near patches tell copies apart best: a step sideways turns their direction most
							float k = weight / MathF.Max( d, 3 );
							sum += k * Vector3.Dot( to, direction ) / d; total += k;
						}
					}
					sum += 0.02f * facing; total += 0.02f;   // rectangles lit by sky alone have only their facing
				}
				if ( total > 0 ) scores.Add( (sum / total, r, i) );
			}
		}
		// best pairs first, each rectangle and each object once
		var taken = new HashSet<(int, int)>(); int found = 0;
		var ranked = scores.OrderByDescending( s => s.Score ).ToList();
		var sizes = new Dictionary<(LightmapMesh, int), Dictionary<(int, int), int>>();
		static (int, int) Size( EnlightenRect r ) => ((int)MathF.Round( r.W ), (int)MathF.Round( r.H ));
		void Assign( EnlightenRect rect, int index )
		{
			rect.Object = index; taken.Add( (index, rect.Part) ); found++;
			var key = (objects[index].Mesh, rect.Part);
			if ( !sizes.TryGetValue( key, out var count ) ) sizes[key] = count = new();
			count[Size( rect )] = count.GetValueOrDefault( Size( rect ) ) + 1;
		}
		foreach ( var (score, rect, index) in ranked )
			if ( score >= accept && rect.Object < 0 && !taken.Contains( (index, rect.Part) ) ) Assign( rect, index );
		// a mesh always gets the same size of rectangle, so for what is left (in the dark, or lit only from zones that are
		// not loaded) a rectangle of a mesh's usual size in an area that holds one is that mesh, best facing first
		var usual = sizes.ToDictionary( s => s.Key, s => s.Value.OrderByDescending( c => c.Value ).First().Key );
		foreach ( var (_, rect, index) in ranked )
			if ( rect.Object < 0 && !taken.Contains( (index, rect.Part) ) && usual.TryGetValue( (objects[index].Mesh, rect.Part), out var size ) && size == Size( rect ) ) Assign( rect, index );

		foreach ( var rect in Rects )
		{
			if ( rect.Object < 0 ) continue;
			int w = (int)MathF.Round( rect.W ), h = (int)MathF.Round( rect.H ), x0 = (int)MathF.Round( rect.X ), y0 = (int)MathF.Round( rect.Y );
			var raster = Raster( objects[rect.Object].Mesh, rect.Part, w, h );
			for ( int y = 0; y < h; y++ ) for ( int x = 0; x < w; x++ )
				if ( raster[y * w + x].Covered && x0 + x >= 0 && y0 + y >= 0 && x0 + x < Width && y0 + y < Height )
				{
					int at = (y0 + y) * Width + x0 + x;
					TexelPosition[at] = new Vector4( Vector3.Transform( raster[y * w + x].Position, objects[rect.Object].Transform ), 1 );
					texelSurface[at] = objects[rect.Object].Mesh.Surface( raster[y * w + x].Section );
				}
		}
		foreach ( var area in Areas ) MapLeaves( area );
		MixSurfaces( objects );
		TexelPosition = null; texelSurface = null;   // only the patches needed them
		return found;
	}

	/// <summary>Each group's first texel: the directions and positions of the patches that light it, and its normal.</summary>
	void ReadViews( EnlightenArea area, Func<string, EnlightenArea> find, Dictionary<int, List<(Vector3, Vector3, float)>> views, Vector3[] normals, HashSet<int> whole )
	{
		for ( int n = RecordCount( area ), r = 0; r < n; r++ )
		{
			var x = RecordAt( area, r );
			// a whole record holds its groups' first texels first, then their other three each; in the rest the first
			// texels are still mostly the groups' own, which is worth having where there is nothing better
			bool complete = x.A == 4 * x.B;
			var from = new EnlightenArea[x.C]; int p = 0;
			for ( int k = 0; k < x.K; k++ )
			{
				int c = U( x.PerSystem + 2 * k );
				if ( c == 0 ) continue;
				var a = IsSky( x.Systems + 16 * k ) ? null : find( GuidAt( x.Systems + 16 * k ) );
				for ( ; c > 0 && p < x.C; c--, p++ ) from[p] = a;
			}
			for ( int b = 0; b < Math.Min( x.A, x.B ); b++ )
			{
				int tx = area.X + U( x.X + 2 * b ), ty = area.Y + U( x.Y + 2 * b );
				if ( tx >= Width || ty >= Height ) continue;
				var list = new List<(Vector3, Vector3, float)>();
				for ( int c = 0; c < x.C; c++ )
				{
					int v = x.DetailAt( data, b, c ), node = U( x.Index + 2 * c );
					if ( v == 0 || from[c] is not { } a || node >= a.Position.Length ) continue;
					list.Add( (Directions[data[x.Base + b * x.C + c]], a.Position[node], U( x.Scale + 2 * c ) * v * v / (65536f * 225f)) );
				}
				if ( complete ) whole.Add( ty * Width + tx );
				views[ty * Width + tx] = list;
				normals[ty * Width + tx] = new Vector3( data[x.Normal + 4 * b] - 127.5f, data[x.Normal + 4 * b + 1] - 127.5f, data[x.Normal + 4 * b + 2] - 127.5f ) / 127.5f;
			}
		}
	}

	/// <summary>The texel nearest each leaf in its own area: what lights the texel lights the patch.</summary>
	void MapLeaves( EnlightenArea area )
	{
		var texels = new List<(Vector3 P, int I)>();
		for ( int y = area.Y; y < Math.Min( Height, area.Y + area.H ); y++ ) for ( int x = area.X; x < Math.Min( Width, area.X + area.W ); x++ )
		{
			var t = TexelPosition[y * Width + x];
			if ( t.W > 0 ) texels.Add( (new Vector3( t.X, t.Y, t.Z ), y * Width + x) );
		}
		// buckets of 4 m: a leaf is about 2.5 m across
		const float cell = 4;
		static (int, int, int) Key( Vector3 p ) => ((int)MathF.Floor( p.X / cell ), (int)MathF.Floor( p.Y / cell ), (int)MathF.Floor( p.Z / cell ));
		var grid = texels.GroupBy( t => Key( t.P ) ).ToDictionary( g => g.Key, g => g.ToList() );
		area.LeafTexel = new int[area.Position.Length]; area.Surface = new SurfaceColours.Colour[area.Position.Length];
		for ( int i = 0; i < area.LeafTexel.Length; i++ )
		{
			var (kx, ky, kz) = Key( area.Position[i] );
			float best = cell * cell; int hit = -1;
			for ( int dx = -1; dx <= 1; dx++ ) for ( int dy = -1; dy <= 1; dy++ ) for ( int dz = -1; dz <= 1; dz++ )
			{
				if ( !grid.TryGetValue( (kx + dx, ky + dy, kz + dz), out var list ) ) continue;
				foreach ( var (p, index) in list )
				{
					// off the patch's own plane counts double, so a wall's patch does not take the floor's texel
					var to = p - area.Position[i]; float off = Vector3.Dot( to, area.Normal[i] );
					float d = to.LengthSquared() + 3 * off * off;
					if ( d < best ) { best = d; hit = index; }
				}
			}
			area.LeafTexel[i] = hit;
			area.Surface[i] = hit >= 0 ? texelSurface[hit] : new SurfaceColours.Colour( SurfaceColours.Plain, default, default );
		}
	}

	/// <summary>
	/// What each patch is made of, by area: points spread over the objects' triangles, each counted for the patch nearest it.
	/// A thin glowing strip then makes its patch glow by its share of it, not all of it or none.
	/// </summary>
	void MixSurfaces( IReadOnlyList<Candidate> objects )
	{
		const float cell = 3;
		static (int, int, int) Key( Vector3 p ) => ((int)MathF.Floor( p.X / cell ), (int)MathF.Floor( p.Y / cell ), (int)MathF.Floor( p.Z / cell ));
		var sums = Areas.Select( a => new (Vector3 Albedo, Vector3 Emission, Vector3 Windows, float Area)[a.Position.Length] ).ToArray();
		var grids = new Dictionary<(int, int, int), List<int>>[Areas.Length];
		foreach ( var rect in Rects )
		{
			if ( rect.Object < 0 || rect.Area < 0 || Areas[rect.Area].Position.Length == 0 ) continue;
			var area = Areas[rect.Area];
			var grid = grids[rect.Area] ??= Enumerable.Range( 0, area.Position.Length ).GroupBy( i => Key( area.Position[i] ) ).ToDictionary( g => g.Key, g => g.ToList() );
			foreach ( var (p, n, share, section) in objects[rect.Object].Mesh.Samples( rect.Part, objects[rect.Object].Transform ) )
			{
				var (kx, ky, kz) = Key( p );
				float best = cell * cell; int hit = -1;
				for ( int x = -1; x <= 1; x++ ) for ( int y = -1; y <= 1; y++ ) for ( int z = -1; z <= 1; z++ )
					if ( grid.TryGetValue( (kx + x, ky + y, kz + z), out var list ) )
						foreach ( int i in list )
						{
							float d = (area.Position[i] - p).LengthSquared() + (Vector3.Dot( area.Normal[i], n ) < 0.3f ? 4 : 0);
							if ( d < best ) { best = d; hit = i; }
						}
				if ( hit < 0 ) continue;
				var c = objects[rect.Object].Mesh.Surface( section );
				ref var s = ref sums[rect.Area][hit];
				s.Albedo += c.Albedo * share; s.Emission += c.Emission * share; s.Windows += c.Windows * share; s.Area += share;
			}
		}
		for ( int a = 0; a < Areas.Length; a++ )
			for ( int i = 0; i < sums[a].Length; i++ )
				if ( sums[a][i] is { Area: > 0 } s ) Areas[a].Surface[i] = new SurfaceColours.Colour( s.Albedo / s.Area, s.Emission / s.Area, s.Windows / s.Area );
	}

	// ------------------------------------------------------------- directions

	/// <summary>The 256 directions a source byte stands for: a Hammersley sphere, counted backwards. Y up, as the game's world.</summary>
	public static readonly Vector3[] Directions = MakeDirections();

	static Vector3[] MakeDirections()
	{
		var d = new Vector3[256];
		for ( int i = 0; i < 256; i++ )
		{
			float r = 0, f = 0.5f; int v = (256 - i) & 255;
			for ( int b = 0; b < 8; b++, f /= 2 ) if ( (v >> b & 1) != 0 ) r += f;
			float z = 1 - 2 * (r + 1 / 256f), q = MathF.Sqrt( MathF.Max( 0, 1 - z * z ) ), p = MathF.Tau * i / 256;
			d[i] = new Vector3( q * MathF.Cos( p ), q * MathF.Sin( p ), z );
		}
		return d;
	}

	/// <summary>The middle of each sky cell of the cube's finest level (384 of them), Y up.</summary>
	public static readonly Vector3[] SkyDirections = MakeSkyDirections();

	static Vector3[] MakeSkyDirections()
	{
		var d = new Vector3[384];
		for ( int f = 0, i = 0; f < 6; f++ ) for ( int y = 0; y < 8; y++ ) for ( int x = 0; x < 8; x++, i++ )
		{
			float u = (x + 0.5f) / 4 - 1, v = (y + 0.5f) / 4 - 1;
			d[i] = Vector3.Normalize( f switch { 0 => new Vector3( 1, -v, -u ), 1 => new( -1, -v, u ), 2 => new( u, 1, v ), 3 => new( u, -1, -v ), 4 => new( u, -v, 1 ), _ => new( -u, -v, -1 ) } );
		}
		return d;
	}

	/// <summary>All 511 sky cells from the radiance of the finest 384: each coarser cell is the mean of its four.</summary>
	public static Vector3[] BuildSky( Vector3[] finest )
	{
		var s = new Vector3[SkyCells];
		Array.Copy( finest, s, 384 );
		int from = 0, to = 384;
		for ( int n = 4; n >= 1; from = to, to += 6 * n * n, n /= 2 )
			for ( int f = 0; f < 6; f++ ) for ( int y = 0; y < n; y++ ) for ( int x = 0; x < n; x++ )
			{
				int c = from + f * 4 * n * n + 2 * y * 2 * n + 2 * x;
				s[to + f * n * n + y * n + x] = (s[c] + s[c + 1] + s[c + 2 * n] + s[c + 2 * n + 1]) / 4;
			}
		for ( int f = 0; f < 6; f++ ) s[510] += s[504 + f] / 6;
		return s;
	}
}

/// <summary>A mesh's triangles in lightmap space: what its RadiosityTexCoord lays where.</summary>
public sealed class LightmapMesh
{
	public struct Texel { public Vector3 Position, Normal; public int Section; public bool Covered; internal float Distance; }

	readonly List<(int Part, Vector3[] P, Vector3[] N, Vector2[] Uv, int[] I)> parts = new();
	readonly List<SurfaceColours.Colour> surfaces = new();   // per entry of parts
	public SurfaceColours.Colour Surface( int section ) => surfaces[section];
	/// <summary>How many rectangles the mesh uses: sections name theirs by index.</summary>
	public int Parts { get; private set; }
	public bool HasUv => parts.Count > 0;

	/// <summary>From a mesh's first LOD, which is what the game bakes; null when the mesh is not there. <paramref name="colour"/>: a section's surface by material index.</summary>
	public static LightmapMesh Load( FrostbiteFileSystem fs, string mesh, Func<int, SurfaceColours.Colour> colour = null )
	{
		if ( !fs.Res.TryGetValue( mesh, out var res ) ) return null;
		var lod = MeshSet.Read( fs.Read( res ), res.ResMeta ).Lods[0];
		var buffer = lod.ChunkId == Guid.Empty ? lod.InlineData : fs.Read( fs.Chunks[lod.ChunkId] );
		var m = new LightmapMesh();
		foreach ( var section in lod.Sections )
		{
			if ( !lod.IsRenderable( section ) ) continue;
			var g = MeshGeometry.Decode( lod, section, buffer );
			if ( g.RadiosityUv is not null ) { m.parts.Add( (section.LightmapPart, g.Positions, g.Normals, g.RadiosityUv, g.Indices) ); m.Parts = Math.Max( m.Parts, section.LightmapPart + 1 ); m.surfaces.Add( colour?.Invoke( section.MaterialId ) ?? new SurfaceColours.Colour( SurfaceColours.Plain, default, default ) ); }
		}
		return m;
	}

	/// <summary>Points spread evenly over one part's surface, about one per quarter square metre, each with the area it stands for.</summary>
	public IEnumerable<(Vector3 Position, Vector3 Normal, float Area, int Section)> Samples( int part, Matrix4x4 transform )
	{
		const float each = 0.25f;
		for ( int section = 0; section < parts.Count; section++ )
		{
			var (own, P, _, _, I) = parts[section];
			if ( own != part ) continue;
			for ( int t = 0; t + 2 < I.Length; t += 3 )
			{
				Vector3 a = Vector3.Transform( P[I[t]], transform ), b = Vector3.Transform( P[I[t + 1]], transform ), c = Vector3.Transform( P[I[t + 2]], transform );
				var n = Vector3.Cross( b - a, c - a ); float area = n.Length() / 2;
				if ( area < 1e-6f ) continue;
				n /= 2 * area;
				int count = Math.Clamp( (int)MathF.Ceiling( area / each ), 1, 256 );
				for ( int k = 0; k < count; k++ )
				{
					// an even spread: the golden ratio's multiples along one side, steps along the other
					float u = (k + 0.5f) / count, v = k * 0.61803399f % 1;
					if ( count == 1 ) { u = v = 1 / 3f; } else if ( u + v > 1 ) { u = 1 - u; v = 1 - v; }
					yield return (a + (b - a) * u + (c - a) * v, n, area / count, section);
				}
			}
		}
	}

	/// <summary>World bounds of one part's surface.</summary>
	public (Vector3 Min, Vector3 Max) Bounds( int part, Matrix4x4 transform )
	{
		var lo = new Vector3( float.MaxValue ); var hi = new Vector3( float.MinValue );
		foreach ( var (own, P, _, _, _) in parts )
		{
			if ( own != part ) continue;
			foreach ( var p in P ) { var w = Vector3.Transform( p, transform ); lo = Vector3.Min( lo, w ); hi = Vector3.Max( hi, w ); }
		}
		return (lo, hi);
	}

	/// <summary>The surface point under each texel of a w x h rectangle, or the nearest one within a texel of it.</summary>
	public Texel[] Rasterise( int part, int w, int h )
	{
		var o = new Texel[w * h];
		var size = new Vector2( w, h );
		for ( int section = 0; section < parts.Count; section++ )
		{
			var (own, P, N, Uv, I) = parts[section];
			for ( int t = 0; own == part && t + 2 < I.Length; t += 3 )
			{
				int ia = I[t], ib = I[t + 1], ic = I[t + 2];
				Vector2 a = Uv[ia] * size, b = Uv[ib] * size, c = Uv[ic] * size;
				float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
				if ( MathF.Abs( area ) < 1e-9f ) continue;
				int x0 = Math.Max( 0, (int)MathF.Floor( MathF.Min( a.X, MathF.Min( b.X, c.X ) ) - 1 ) ), x1 = Math.Min( w - 1, (int)MathF.Ceiling( MathF.Max( a.X, MathF.Max( b.X, c.X ) ) + 1 ) );
				int y0 = Math.Max( 0, (int)MathF.Floor( MathF.Min( a.Y, MathF.Min( b.Y, c.Y ) ) - 1 ) ), y1 = Math.Min( h - 1, (int)MathF.Ceiling( MathF.Max( a.Y, MathF.Max( b.Y, c.Y ) ) + 1 ) );
				for ( int y = y0; y <= y1; y++ ) for ( int x = x0; x <= x1; x++ )
				{
					var q = new Vector2( x + 0.5f, y + 0.5f );
					float u = ((b.X - q.X) * (c.Y - q.Y) - (c.X - q.X) * (b.Y - q.Y)) / area, v = ((c.X - q.X) * (a.Y - q.Y) - (a.X - q.X) * (c.Y - q.Y)) / area, z = 1 - u - v, d = 0;
					if ( u < 0 || v < 0 || z < 0 )
					{
						u = Math.Clamp( u, 0, 1 ); v = Math.Clamp( v, 0, 1 ); z = Math.Clamp( z, 0, 1 );
						float s = u + v + z; u /= s; v /= s; z /= s;
						d = (a * u + b * v + c * z - q).Length();
					}
					ref var e = ref o[y * w + x];
					if ( d >= 1 || (e.Covered && d >= e.Distance) ) continue;
					var n = N is null ? Vector3.Cross( P[ib] - P[ia], P[ic] - P[ia] ) : N[ia] * u + N[ib] * v + N[ic] * z;
					e = new Texel { Position = P[ia] * u + P[ib] * v + P[ic] * z, Normal = n.LengthSquared() > 1e-12f ? Vector3.Normalize( n ) : Vector3.UnitY, Section = section, Covered = true, Distance = d };
				}
			}
		}
		return o;
	}
}
