using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// An EAClothData resource: the cloth of a flag, a tarp, a ribbon. A simulation mesh of few points, which of them are fixed,
/// what holds them together, and for every vertex of the render mesh the simulation triangles it follows. Worked out from
/// the game's files (2026-11-08); in all 57 the vertices are the game mesh's own, level by level and in its order.
/// </summary>
public sealed class ClothData
{
	/// <summary>One render vertex: where it rests, and up to four simulation triangles with their weights.</summary>
	public struct Binding { public Vector3 Position, Normal, Tangent; public int T0, T1, T2, T3; public float W0, W1, W2, W3; }

	/// <summary>Art-directed for each asset: -9.8 on characters, -0.25 to -200 on props. World space.</summary>
	public Vector3 Gravity;
	/// <summary>Two settings that belong together: 7 and 7 on flags, 7 and 0.5 on tarps. Read as drag and lift by their pattern; no name says so.</summary>
	public float Drag, Lift;
	public Vector3[] Points;
	/// <summary>0 for a fixed point, up to 1 for a free one.</summary>
	public float[] Freedom;
	/// <summary>Structure, shear and fold constraints, one after the other.</summary>
	public (int A, int B, float Length)[] Links;
	/// <summary>How far a point may get from a fixed one.</summary>
	public (int Point, int Anchor, float Most)[] Tethers;
	public int[] Triangles;
	/// <summary>For the most detailed render mesh.</summary>
	public Binding[] Vertices;

	/// <summary>The bone of each triangle: one each, or one for a few neighbours where there are more than a vertex can name.</summary>
	public int[] BoneOf;
	/// <summary>Where each bone is at rest.</summary>
	public Vector3[] BoneCentres;
	public const int MostBones = 255;

	/// <summary>For a character's cloth, how the body carries each point (mAnchorSkinningData): skeleton bone indices and weights, point by
	/// point. Null for a prop.</summary>
	public int[][] SkinBones; public float[][] SkinWeights;

	/// <summary>
	/// For a character's cloth (2026-12-18), read from what the game's member names call them and from their values: <see cref="Freedom"/> is
	/// then ClothInverseMasses (0 or 1), and the two painted maps that a prop's Freedom is read from are mAnchorConstraints (<see cref="Reach"/>:
	/// how far a point may get from where the body carries it, 0 at the fixed points and a few millimetres at the roots of a runner's loose
	/// strands) and mAnchorPlaneConstraints (<see cref="Behind"/>: how far behind the body's surface there, along the point's normal, 0 round
	/// the waist of a coat). Taken as metres, the unit the hairs' maps come out in (Plastic's: 0.33 at 19 cm from the root); the unit is ours.
	/// Null for a prop, whose settings have no anchor at all (fields 0x20 and 0x48 are 0 on every prop).
	/// </summary>
	public float[] Reach, Behind;
	/// <summary>Each point's normal at rest (mAuthoredAnchorNormals): on a character, out from the body (580 of 648 on Rebecca's coat).</summary>
	public Vector3[] Normals;
	/// <summary>A character cloth's pull back to where the body carries a point, a share each step: settings field 0x20 (0 on every prop,
	/// 0.003-0.08 on characters, Rebecca 0.01) times the point's own (mPerVertexAnchorSprings, 1.0 in all seen). The reading and the step it
	/// applies to (ours, 120 a second) are not the game's word.</summary>
	public float AnchorSpring; public float[] Springs;
	/// <summary>The body's capsules the cloth keeps out of (mAuthoredColliders): on a skeleton bone, at rest in the model's space.</summary>
	public Collider[] Colliders;
	/// <summary>How thick each point is against the colliders (mClothPointRadii, one for every free point: 1-3 cm).</summary>
	public float[] Radii;
	/// <summary>A capsule round a bone, thicker at one end: type 2 in the file (two radii, then half its length), type 1 with one radius. Its
	/// axis is the record's third row (down a shin, along a foot, across the pelvis); the first end, A, is the one against that axis.</summary>
	public struct Collider { public int Bone; public Vector3 Centre, Axis; public float Half, RadiusA, RadiusB; }

	// from the ClothEntityData that uses it
	public float WindScale, ActivationRadius, BlendOutDistance;

	/// <summary>The cloth a ClothObjectBlueprint names; null for anything else.</summary>
	public static ClothData Read( FrostbiteFileSystem fs, string blueprint )
	{
		if ( fs.ReadEbx( blueprint ) is not { Root.Type: "ClothObjectBlueprint" } p || p.Resolve( p.Root["Object"] ) is not { } entity ) return null;
		if ( entity["Cloth"] is not EbxPointer { Kind: EbxPointerKind.External } asset || fs.ReadEbx( asset.FileGuid )?.Root?["HavokClothResource"] is not EbxResourceRef resource || !fs.ResByRid.TryGetValue( resource.ResRid, out var res ) ) return null;
		var cloth = Parse( fs.Read( res ) );
		// a value for each quality setting: the best
		static float Best( EbxObject o, string field ) => o[field] is EbxObject q ? q.Get<float>( "Ultra" ) : 0;
		cloth.WindScale = entity.Get<float>( "WindScale" ); cloth.ActivationRadius = Best( entity, "ActivationRadius" ); cloth.BlendOutDistance = Best( entity, "SmoothBlendOutDistance" );
		return cloth;
	}

	/// <summary>The file is packed without gaps, so it is walked from the front; arrays are filled up to whole fours.</summary>
	static ClothData Parse( byte[] b )
	{
		uint U( int at ) => BitConverter.ToUInt32( b, at );
		float F( int at ) => BitConverter.ToSingle( b, at );
		int S( int at ) => BitConverter.ToUInt16( b, at );
		Vector3 V( int at ) => new( F( at ), F( at + 4 ), F( at + 8 ) );
		static int Fours( int n ) => (n + 3) & ~3;

		var d = new ClothData { Gravity = V( 0x2C ), Drag = F( 0x50 ), Lift = F( 0x54 ), AnchorSpring = Math.Clamp( F( 0x20 ), 0, 1 ) };
		int o = 12; while ( !(U( o ) == 3 && U( o + 8 ) == 0 && U( o + 12 ) == 1) ) o++;
		int n = (int)U( o + 4 );
		d.Points = new Vector3[n];
		for ( int i = 0; i < n; i++ ) d.Points[i] = V( o + 16 + i * 16 );
		o += 16 + n * 16;
		d.Normals = new Vector3[n];                            // the points' normals
		for ( int i = 0; i < n && i < (int)U( o + 4 ); i++ ) { var normal = V( o + 16 + i * 16 ); d.Normals[i] = normal.LengthSquared() > 1e-8f ? Vector3.Normalize( normal ) : Vector3.UnitY; }
		o += 16 + (int)U( o + 4 ) * 16;

		var links = new List<(int, int, float)>();
		while ( U( o ) == 2 && U( o + 8 ) == 2 )
		{
			int count = (int)U( o + 4 );
			for ( int i = 0, at = o + 12; i < count; i++, at += 8 ) if ( S( at ) < n && S( at + 2 ) < n && S( at ) != S( at + 2 ) ) links.Add( (S( at ), S( at + 2 ), F( at + 4 )) );
			o += 12 + count * 8;
		}
		d.Links = links.ToArray();

		if ( U( o ) != 1 ) throw new FormatException( $"cloth: no point weights at 0x{o:X}" );
		d.Freedom = new float[n];
		var reach = new float[n]; var behind = new float[n];
		for ( int i = 0; i < n; i++ ) { reach[i] = Math.Max( F( o + 8 + i * 4 ), 0 ); d.Freedom[i] = Math.Min( reach[i], 1 ); }
		o += 8 + Fours( n ) * 4;
		if ( U( o ) == 1 ) { for ( int i = 0; i < n && i < (int)U( o + 4 ); i++ ) behind[i] = Math.Max( F( o + 8 + i * 4 ), 0 ); o += 8 + Fours( (int)U( o + 4 ) ) * 4; }

		var tethers = new List<(int, int, float)>();
		if ( U( o ) == 4 )
		{
			o += 4; int count = (int)U( o + 4 );
			for ( int i = 0, at = o + 12; i < count; i++, at += 8 ) if ( S( at ) < n && S( at + 2 ) < n ) tethers.Add( (S( at ), S( at + 2 ), F( at + 4 )) );
			o += 12 + Fours( count ) * 8;
		}
		d.Tethers = tethers.ToArray();

		if ( !(U( o ) == 2 && U( o + 4 ) == 0 && U( o + 8 ) == n) ) throw new FormatException( $"cloth: no point order at 0x{o:X}" );
		o += 12 + n * 2;
		if ( !(U( o ) == 1 && U( o + 4 ) == 2) ) throw new FormatException( $"cloth: no triangles at 0x{o:X}" );
		int triangles = S( o + 8 );
		d.Triangles = new int[triangles * 3];
		for ( int t = 0; t < triangles; t++ ) for ( int k = 0; k < 3; k++ ) d.Triangles[t * 3 + k] = S( o + 18 + t * 8 + k * 2 );
		o += 18 + triangles * 8; int afterTriangles = o;

		// a character's cloth: how the body carries each point (mAnchorSkinningData, 2026-12-18). The skeleton bones it names (u16, as many as
		// its highest joint number + 1) stand just before (2, influences, points); then the joint numbers (u16) and the weights (f32), point by
		// point, each point's weights summing to 1. Rebecca's coat: 26 bones (Spine2, shoulders, armpits ...), six a point; hair: Head alone.
		for ( int p = o; p + 12 < b.Length; p++ )
		{
			if ( U( p ) != 2 || U( p + 8 ) != n || U( p + 4 ) is < 1 or > 8 ) continue;
			int k = (int)U( p + 4 ), idx = p + 12, wts = idx + n * k * 2; if ( wts + (long)n * k * 4 > b.Length ) continue;
			bool fits = true; int most = 0;
			for ( int i = 0; i < n && fits; i++ )
			{
				float sum = 0;
				for ( int j = 0; j < k; j++ ) { float w = F( wts + (i * k + j) * 4 ); if ( !(w >= 0 && w <= 1.001f) ) fits = false; sum += w; most = Math.Max( most, S( idx + (i * k + j) * 2 ) ); }
				if ( MathF.Abs( sum - 1 ) > 0.01f ) fits = false;
			}
			if ( !fits || p - 2 * (most + 1) < o ) continue;
			var joints = Enumerable.Range( 0, most + 1 ).Select( j => S( p - 2 * (most + 1) + 2 * j ) ).ToArray();
			d.SkinBones = new int[n][]; d.SkinWeights = new float[n][];
			for ( int i = 0; i < n; i++ )
			{
				var bones = new List<int>(); var weights = new List<float>();
				for ( int j = 0; j < k; j++ ) { float w = F( wts + (i * k + j) * 4 ); if ( w > 0 ) { bones.Add( joints[S( idx + (i * k + j) * 2 )] ); weights.Add( w ); } }
				d.SkinBones[i] = bones.ToArray(); d.SkinWeights[i] = weights.ToArray();
			}
			Anchored( afterTriangles, p, p + 12 + n * k * 6 );
			break;
		}

		// blocks that are not understood (colliders, per-point radii, distances to the fixed points, anchor springs), then the render meshes, the
		// most detailed first
		for ( ; o + 24 < b.Length; o++ )
		{
			if ( b[o] != 1 || !(U( o ) == 1 && U( o + 4 ) == 1 && U( o + 8 ) == 1 && U( o + 16 ) == 1) ) continue;
			int vertices = (int)U( o + 12 );
			if ( vertices < 2 || vertices > 1 << 20 ) continue;
			// 72 bytes each; the two tarps and the hair that have more to say about a vertex say it at its end
			for ( int size = 72; size <= 88; size += 4 ) if ( Bind( o + 84, vertices, size ) is { } bound ) { d.Vertices = bound; d.MakeBones(); if ( d.Reach is null ) d.HoldLoose(); return d; }
		}
		throw new FormatException( "cloth: no render vertices" );

		// what holds a character's cloth to its body: its masses (ClothInverseMasses: one 0 or 1 a point, with no header of their own, between the
		// triangles and the skinning; found by content: zero only where the anchor map is nearly so, in all 58 files), then after the skinning
		// the colliders (5, count, 3; records; a skeleton bone each), the free points' radii, the distances to the fixed points and the springs
		void Anchored( int from, int to, int at )
		{
			for ( int q = from; q + n * 4 <= to; q++ )
			{
				int zeros = 0, ones = 0; bool fits = true;
				for ( int i = 0; i < n && fits; i++ ) { uint u = U( q + i * 4 ); if ( u == 0 ) { zeros++; fits = reach[i] < 0.02f; } else if ( u == 0x3F800000 ) { ones++; fits = reach[i] > 0; } else fits = false; }
				if ( !fits || zeros == 0 || ones == 0 ) continue;
				for ( int i = 0; i < n; i++ ) d.Freedom[i] = F( q + i * 4 );
				d.Reach = reach; d.Behind = behind; break;
			}
			if ( d.Reach is null || at + 12 > b.Length || U( at ) != 5 || U( at + 4 ) > 256 ) return;
			int count = (int)U( at + 4 ); var colliders = new List<Collider>(); at += 12;
			for ( int c = 0; c < count; c++ )
			{
				int type = (int)U( at ); if ( type is not (1 or 2) || at + 84 > b.Length ) return;
				var axis = V( at + 44 ); var centre = V( at + 60 ); float s0 = F( at + 72 ), s1 = F( at + 76 ), s2 = type == 2 ? F( at + 80 ) : 0;
				if ( axis.LengthSquared() < 1e-4f || !(s0 > 0 && s0 < 2 && s1 >= 0 && s1 < 2 && s2 >= 0 && s2 < 2) ) return;
				colliders.Add( type == 2 ? new() { Centre = centre, Axis = Vector3.Normalize( axis ), RadiusA = s0, RadiusB = s1, Half = s2 } : new() { Centre = centre, Axis = Vector3.Normalize( axis ), RadiusA = s0, RadiusB = s0, Half = s1 } );
				at += 72 + (type == 2 ? 12 : 8);
			}
			var all = colliders.ToArray(); for ( int c = 0; c < count; c++ ) all[c].Bone = (int)U( at + c * 4 );
			d.Colliders = all; at += count * 4;
			// radii, one for each free point in turn (as many as there are, filled up to whole fours)
			if ( U( at ) != 1 ) return;
			int radii = (int)U( at + 4 ), free = d.Freedom.Count( x => x > 0 ); var r = Enumerable.Range( 0, Math.Min( radii, free ) ).Select( i => F( at + 8 + i * 4 ) ).ToArray();
			if ( radii < free || r.Any( x => !(x >= 0 && x < 0.5f) ) ) return;          // the padding after them is not checked
			d.Radii = new float[n]; for ( int i = 0, j = 0; i < n; i++ ) if ( d.Freedom[i] > 0 ) d.Radii[i] = r[j++];
			at += 8 + radii * 4;
			if ( U( at ) == 1 && U( at + 4 ) >= n ) at += 8 + (int)U( at + 4 ) * 4;               // mFixedPointDistances
			if ( U( at ) == 1 && U( at + 4 ) >= n ) { var springs = Enumerable.Range( 0, n ).Select( i => F( at + 8 + i * 4 ) ).ToArray(); if ( springs.All( x => x >= 0 && x <= 10 ) ) d.Springs = springs; }
		}

		Binding[] Bind( int at, int count, int size )
		{
			if ( at + (long)count * size > b.Length ) return null;
			var all = new Binding[count];
			for ( int i = 0; i < count; i++, at += size )
			{
				var v = all[i] = new Binding
				{
					Position = V( at ), Normal = V( at + 12 ), Tangent = V( at + 56 ),
					T0 = (int)U( at + 24 ), T1 = (int)U( at + 28 ), T2 = (int)U( at + 32 ), T3 = (int)U( at + 36 ), W0 = F( at + 40 ), W1 = F( at + 44 ), W2 = F( at + 48 ), W3 = F( at + 52 ),
				};
				if ( MathF.Abs( v.W0 + v.W1 + v.W2 + v.W3 - 1 ) > 0.02f || (uint)v.T0 >= triangles || (uint)v.T1 >= triangles || (uint)v.T2 >= triangles || (uint)v.T3 >= triangles ) return null;
			}
			return all;
		}
	}

	void MakeBones()
	{
		int triangles = Triangles.Length / 3; BoneOf = new int[triangles];
		// who has an edge in common
		var edges = new Dictionary<(int, int), List<int>>();
		for ( int t = 0; t < triangles; t++ )
			for ( int k = 0; k < 3; k++ )
			{
				int a = Triangles[t * 3 + k], b = Triangles[t * 3 + (k + 1) % 3]; var edge = a < b ? (a, b) : (b, a);
				if ( !edges.TryGetValue( edge, out var along ) ) edges[edge] = along = new();
				along.Add( t );
			}
		int bones = triangles;
		for ( int each = 1; ; each++ )
		{
			Array.Fill( BoneOf, -1 ); bones = 0;
			for ( int first = 0; first < triangles; first++ )
			{
				if ( BoneOf[first] >= 0 ) continue;
				var near = new Queue<int>(); near.Enqueue( first ); int size = 0;
				while ( near.Count > 0 && size < each )
				{
					int t = near.Dequeue(); if ( BoneOf[t] >= 0 ) continue;
					BoneOf[t] = bones; size++;
					for ( int k = 0; k < 3; k++ ) { int a = Triangles[t * 3 + k], b = Triangles[t * 3 + (k + 1) % 3]; foreach ( int other in edges[a < b ? (a, b) : (b, a)] ) if ( BoneOf[other] < 0 ) near.Enqueue( other ); }
				}
				bones++;
			}
			if ( bones <= MostBones ) break;
			if ( each < 64 ) continue;
			// hair: hundreds of separate strands
			for ( int t = 0; t < triangles; t++ ) BoneOf[t] = (int)((long)BoneOf[t] * MostBones / bones);
			bones = MostBones; break;
		}
		BoneCentres = new Vector3[bones]; var count = new int[bones];
		for ( int t = 0; t < triangles; t++ ) { BoneCentres[BoneOf[t]] += Centre( Points, t ); count[BoneOf[t]]++; }
		for ( int b = 0; b < bones; b++ ) BoneCentres[b] /= count[b];
	}


	/// <summary>
	/// A group of points that no link or tether ties to a fixed point would fall away for ever (four strands of a runner's hair, held in the
	/// game by something not decoded, likely its anchor springs): its heaviest points (the least free, within 0.01 of the least) are held.
	/// Ours.
	/// </summary>
	void HoldLoose()
	{
		int n = Points.Length; var up = Enumerable.Range( 0, n ).ToArray();
		int Find( int x ) { while ( up[x] != x ) x = up[x] = up[up[x]]; return x; }
		foreach ( var (a, b, _) in Links ) up[Find( a )] = Find( b );
		foreach ( var (p, a, _) in Tethers ) up[Find( p )] = Find( a );
		foreach ( var group in Enumerable.Range( 0, n ).GroupBy( Find ) )
		{
			if ( group.Any( i => Freedom[i] <= 0 ) ) continue;
			float least = group.Min( i => Freedom[i] );
			foreach ( int i in group ) if ( Freedom[i] <= least + 0.01f ) Freedom[i] = 0;
		}
	}
	internal Vector3 Centre( Vector3[] p, int t ) => (p[Triangles[t * 3]] + p[Triangles[t * 3 + 1]] + p[Triangles[t * 3 + 2]]) / 3;

	/// <summary>The bones that move a render vertex, and how much each does.</summary>
	public void Skin( int vertex, Span<int> bones, Span<float> weights )
	{
		bones.Clear(); weights.Clear(); ref var v = ref Vertices[vertex]; int used = 0;
		for ( int i = 0; i < 4; i++ )
		{
			float w = i switch { 0 => v.W0, 1 => v.W1, 2 => v.W2, _ => v.W3 }; if ( w <= 0 ) continue;
			int bone = BoneOf[i switch { 0 => v.T0, 1 => v.T1, 2 => v.T2, _ => v.T3 }], at = 0;
			while ( at < used && bones[at] != bone ) at++;
			if ( at == used ) bones[used++] = bone;
			weights[at] += w;
		}
	}
}

/// <summary>
/// One hanging piece of cloth. The numbers are the asset's; the solver is ours, Catalyst's being engine code: points that move
/// by their own momentum, put back in their constraints a few times a step, with the wind on every triangle. The render vertices
/// follow the triangles as if those were bones, with the game's own weights. In the game such a bone can shear; here it has a
/// place and a rotation, as s&amp;box's do, which is the same within a millimetre, for cloth hardly stretches (measured on all
/// the props). Space of the object, Frostbite axes, metres; nothing of the engine is used.
/// </summary>
public sealed class ClothSimulation
{
	/// <summary>Steps a second, rounds over the constraints in each, and the share of its speed a point loses in one. Ours.</summary>
	const float Rate = 120;
	const int Rounds = 8, MostSteps = 6;
	const float Loss = 0.004f;

	public readonly ClothData Data;
	/// <summary>Where each bone is and how it is turned from its place at rest, once Pose has been called.</summary>
	public readonly Vector3[] Centres; public readonly Quaternion[] Turns;
	readonly Vector3[] now, before, push, shown;
	readonly Quaternion[] rest;                            // of each triangle, the other way round
	readonly float[] parts;                                // triangles in each bone
	readonly float[] weight;                               // for each point one over its part of the cloth: what is twice as large is twice as heavy
	float left;
	/// <summary>Where the fixed points are to be now, for cloth on a character: the body moves them. Null: where they rest. Eased in from
	/// where they were over the steps of one advance.</summary>
	public Vector3[] Anchors; Vector3[] anchoredWere; Vector3[] anchorNow;
	/// <summary>For cloth on a character: each point's normal where the body has it now (its anchor plane), and the body's capsules now, both in
	/// the cloth's space. Null: none.</summary>
	public Vector3[] Normals; public Capsule[] Capsules;
	public struct Capsule { public Vector3 A, B; public float RadiusA, RadiusB; }

	public ClothSimulation( ClothData data )
	{
		Data = data;
		now = data.Points.ToArray(); before = data.Points.ToArray(); shown = data.Points.ToArray(); push = new Vector3[now.Length];
		int triangles = data.Triangles.Length / 3;
		rest = new Quaternion[triangles]; Centres = new Vector3[data.BoneCentres.Length]; Turns = new Quaternion[Centres.Length]; parts = new float[Centres.Length];
		for ( int t = 0; t < triangles; t++ )
		{
			rest[t] = Quaternion.Conjugate( Frame( t, data.Points ) ); parts[data.BoneOf[t]]++;
		}
		weight = new float[now.Length];
		for ( int t = 0; t < data.Triangles.Length; t += 3 )
		{
			int a = data.Triangles[t], b = data.Triangles[t + 1], c = data.Triangles[t + 2]; float third = Vector3.Cross( data.Points[b] - data.Points[a], data.Points[c] - data.Points[a] ).Length() / 6;
			weight[a] += third; weight[b] += third; weight[c] += third;
		}
		for ( int i = 0; i < weight.Length; i++ ) weight[i] = weight[i] > 1e-8f ? 1 / weight[i] : 0;
	}

	/// <summary>How a triangle lies: its normal, and the middle between two of its edges.</summary>
	Quaternion Frame( int t, Vector3[] p )
	{
		var o = p[Data.Triangles[t * 3]]; var a = p[Data.Triangles[t * 3 + 1]] - o; var b = p[Data.Triangles[t * 3 + 2]] - o; var z = Vector3.Cross( a, b );
		if ( z.LengthSquared() < 1e-20f ) return Quaternion.Identity;
		z = Vector3.Normalize( z ); var x = Vector3.Normalize( Vector3.Normalize( a ) + Vector3.Normalize( b ) ); var y = Vector3.Cross( z, x );
		return Quaternion.Normalize( Quaternion.CreateFromRotationMatrix( new( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1 ) ) );
	}

	/// <summary>The object was moved or turned: what hangs free stays behind for a moment.</summary>
	public void Moved( Matrix4x4 oldToNew )
	{
		for ( int i = 0; i < now.Length; i++ )
		{
			if ( Data.Freedom[i] <= 0 ) continue;
			now[i] = Vector3.Transform( now[i], oldToNew ); before[i] = Vector3.Transform( before[i], oldToNew );
		}
	}

	public void Reset() { Data.Points.CopyTo( now, 0 ); Data.Points.CopyTo( before, 0 ); left = 0; }
	/// <summary>Every point put somewhere at rest, at once: a character's cloth where the body has it, not in the pose it was made in.</summary>
	public void Place( Vector3[] at ) { at.CopyTo( now, 0 ); at.CopyTo( before, 0 ); if ( Anchors is not null ) { anchoredWere = at.ToArray(); } left = 0; }

	/// <summary>Let time pass, with gravity and wind in the object's own space.</summary>
	public void Advance( float seconds, Vector3 gravity, in ClothAir air )
	{
		left = MathF.Min( left + seconds, MostSteps / Rate ); int steps = (int)(left * Rate), step = 0;
		if ( Anchors is not null ) { anchoredWere ??= Anchors.ToArray(); anchorNow ??= new Vector3[Anchors.Length]; }
		while ( left >= 1 / Rate )
		{
			left -= 1 / Rate; step++;
			if ( Anchors is not null ) for ( int i = 0; i < Anchors.Length; i++ ) anchorNow[i] = Vector3.Lerp( anchoredWere[i], Anchors[i], step / (float)Math.Max( 1, steps ) );
			Step( 1 / Rate, gravity, air, left );
		}
		if ( Anchors is not null && steps > 0 ) Array.Copy( Anchors, anchoredWere, Anchors.Length );
	}

	void Step( float dt, Vector3 gravity, in ClothAir air, float ago )
	{
		var tri = Data.Triangles; var free = Data.Freedom;
		// Drag is a pull toward the speed of the air, and stronger than this it would throw a point past it and back, harder every
		// step: the banners of Sky City, 85 metres tall with a drag of 100, flew apart
		float drag = MathF.Min( Data.Drag, 0.5f / dt ), lift = MathF.Min( Data.Lift, 0.5f / dt );
		Array.Clear( push );
		for ( int t = 0; t < tri.Length; t += 3 )
		{
			int a = tri[t], b = tri[t + 1], c = tri[t + 2];
			var normal = Vector3.Cross( now[b] - now[a], now[c] - now[a] ); float twice = normal.Length();
			if ( twice < 1e-6f ) continue;
			normal /= twice;
			var past = air.At( (now[a] + now[b] + now[c]) / 3, ago ) - (now[a] - before[a] + now[b] - before[b] + now[c] - before[c]) / (3 * dt);   // how the air goes by
			var across = normal * Vector3.Dot( normal, past );
			var force = (across * drag + (past - across) * lift) * (twice / 6);
			push[a] += force; push[b] += force; push[c] += force;
		}
		for ( int i = 0; i < now.Length; i++ )
		{
			if ( free[i] <= 0 ) { now[i] = before[i] = anchorNow is not null ? anchorNow[i] : Data.Points[i]; continue; }
			var speed = (now[i] - before[i]) * (1 - Loss);
			before[i] = now[i]; now[i] += speed + (gravity + push[i] * weight[i]) * (dt * dt);
		}
		for ( int round = 0; round < Rounds; round++ )
		{
			foreach ( var (a, b, length) in Data.Links )
			{
				float wa = free[a], wb = free[b];
				if ( wa + wb <= 0 ) continue;
				var apart = now[b] - now[a]; float far = apart.Length();
				if ( far < 1e-6f ) continue;
				apart *= (far - length) / (far * (wa + wb));
				now[a] += apart * wa; now[b] -= apart * wb;
			}
			foreach ( var (point, anchor, most) in Data.Tethers )
			{
				if ( free[point] <= 0 ) continue;
				var apart = now[point] - now[anchor]; float far = apart.Length();
				if ( far > most ) now[point] = now[anchor] + apart * (most / far);
			}
			if ( anchorNow is not null && Data.Reach is not null ) Hold();
		}
		// a character's cloth: pulled a little back to where the body carries it, every step
		if ( anchorNow is not null && Data.Reach is not null && Data.AnchorSpring > 0 )
			for ( int i = 0; i < now.Length; i++ ) if ( free[i] > 0 ) now[i] += (anchorNow[i] - now[i]) * MathF.Min( Data.AnchorSpring * (Data.Springs?[i] ?? 1), 1 );
	}

	/// <summary>
	/// A character's cloth kept with the body, every round: out of the body's capsules, not further behind the body's surface than its anchor
	/// plane allows, and no further from where the body carries it than its reach. The maps are the game's; that they are hard limits, and their
	/// order, are ours.
	/// </summary>
	void Hold()
	{
		var free = Data.Freedom; var reach = Data.Reach; var behind = Data.Behind; var radii = Data.Radii; var capsules = Capsules; var normals = Normals;
		// a sphere round each capsule, so that a point far from it costs one test
		int many = capsules?.Length ?? 0; Span<Vector4> round = stackalloc Vector4[many];
		for ( int c = 0; c < many; c++ ) { ref readonly var k = ref capsules[c]; float r = Vector3.Distance( k.A, k.B ) / 2 + MathF.Max( k.RadiusA, k.RadiusB ) + 0.05f; round[c] = new Vector4( (k.A + k.B) / 2, r * r ); }
		for ( int i = 0; i < now.Length; i++ )
		{
			if ( free[i] <= 0 ) continue;
			var p = now[i]; float thick = radii?[i] ?? 0.01f;
			for ( int c = 0; c < many; c++ ) if ( Vector3.DistanceSquared( p, new Vector3( round[c].X, round[c].Y, round[c].Z ) ) < round[c].W ) p = Out( p, capsules[c], thick );
			var home = anchorNow[i];
			if ( behind is not null && normals is not null ) { float h = Vector3.Dot( p - home, normals[i] ); if ( h < -behind[i] ) p -= normals[i] * (h + behind[i]); }
			var away = p - home; float far = away.Length();
			if ( far > reach[i] ) p = home + (far > 1e-6f ? away * (reach[i] / far) : Vector3.Zero);
			now[i] = p;
		}
	}

	/// <summary>A point pushed out of a capsule whose radius runs from one end to the other, to its surface plus the point's own thickness.</summary>
	static Vector3 Out( Vector3 p, in Capsule c, float thick )
	{
		var ab = c.B - c.A; float t = Math.Clamp( Vector3.Dot( p - c.A, ab ) / MathF.Max( ab.LengthSquared(), 1e-8f ), 0, 1 );
		var on = c.A + ab * t; float r = c.RadiusA + (c.RadiusB - c.RadiusA) * t + thick;
		var d = p - on; float far = d.LengthSquared();
		if ( far >= r * r || far < 1e-12f ) return p;
		return on + d * (r / MathF.Sqrt( far ));
	}

	/// <summary>Where the bones are now; <paramref name="share"/> below 1 blends toward the pose at rest.</summary>
	public void Pose( float share )
	{
		float between = left * Rate;                        // of the way from the last step to this one
		for ( int i = 0; i < shown.Length; i++ ) shown[i] = Vector3.Lerp( Data.Points[i], Vector3.Lerp( before[i], now[i], between ), share );
		Array.Clear( Centres ); Array.Clear( Turns );
		for ( int t = 0; t < rest.Length; t++ )
		{
			int bone = Data.BoneOf[t]; var turn = Frame( t, shown ) * rest[t];
			Centres[bone] += Data.Centre( shown, t );
			Turns[bone] += Quaternion.Dot( Turns[bone], turn ) < 0 ? -turn : turn;       // of neighbours, the middle
		}
		for ( int i = 0; i < Centres.Length; i++ ) { Centres[i] /= parts[i]; Turns[i] = Turns[i].LengthSquared() > 1e-8f ? Quaternion.Normalize( Turns[i] ) : Quaternion.Identity; }
	}
}

/// <summary>The wind round one object, in the object's space: an even stream with eddies that travel along it.</summary>
public struct ClothAir
{
	public Vector3 Stream, Aside, Up;                      // the stream; its eddies to the side and upwards, at their strongest
	public Vector3 Along;                                  // radians a metre down the stream
	public float Phase, Speed;                             // radians now, and a second
	/// <summary>Fans and vents near by, in the object's space, their strength what this cloth feels of it now. May be null.</summary>
	public LocalWind[] Near;
	public float Time;

	/// <summary>The eddies of a fan's stream, radians a metre and a second. Ours: the game has a number for how strong (MicroVariation), the rest is engine code.</summary>
	const float Eddy = 8, Flutter = 20;

	public readonly Vector3 At( Vector3 p, float ago )
	{
		float t = Vector3.Dot( p, Along ) - Phase + Speed * ago;
		var wind = Stream + Aside * (0.6f * MathF.Sin( t ) + 0.4f * MathF.Sin( t * 2.7f + 1.7f )) + Up * (0.6f * MathF.Sin( t * 1.3f + 0.6f ) + 0.4f * MathF.Sin( t * 3.1f ));
		if ( Near is null ) return wind;
		foreach ( ref readonly var fan in Near.AsSpan() )
		{
			var away = p - fan.Position; float far = away.Length();
			if ( far >= fan.Reach || far < 1e-4f ) continue;
			away /= far; float share = Edge( far, fan.Inner, fan.Reach, fan.Hardness );
			if ( fan.Direction != Vector3.Zero )
			{
				float angle = MathF.Acos( Math.Clamp( Vector3.Dot( away, fan.Direction ), -1, 1 ) );
				if ( angle >= fan.OuterAngle ) continue;
				share *= Edge( angle, fan.InnerAngle, fan.OuterAngle, fan.Hardness );
			}
			wind += away * (fan.Strength * share);
			// what makes a ribbon in front of a fan flutter: eddies that run out with the stream, across it
			float small = far * Eddy - (Time - ago) * Flutter; var side = Vector3.Cross( away, MathF.Abs( away.Y ) < 0.9f ? Vector3.UnitY : Vector3.UnitX );
			wind += (side * (0.7f * MathF.Sin( small ) + 0.5f * MathF.Sin( small * 2.3f + 2 )) + Vector3.Cross( away, side ) * (0.8f * MathF.Sin( small * 1.3f + 1 ) + 0.5f * MathF.Sin( small * 2.9f ))) * (fan.Strength * share * (1 + fan.MicroVariation));
		}
		return wind;
	}

	/// <summary>All of it up to the inner border, none at the outer; the harder, the later it begins to fade.</summary>
	static float Edge( float at, float inner, float outer, float hardness ) => outer <= inner ? 1 : Math.Clamp( (1 - Math.Clamp( (at - inner) / (outer - inner), 0, 1 )) / MathF.Max( 1 - hardness, 0.02f ), 0, 1 );

	/// <summary>A fan as one piece of cloth feels it at a moment: in its space, scaled by its WindScale.</summary>
	public static LocalWind Felt( in LocalWind fan, double time, float scale, Matrix4x4 toLocal, float size )
	{
		var f = fan; f.Position = Vector3.Transform( fan.Position, toLocal ); f.Inner *= size; f.Reach *= size;
		if ( fan.Direction != Vector3.Zero ) f.Direction = Vector3.Normalize( Vector3.TransformNormal( fan.Direction, toLocal ) );
		float gust = fan.VariationRate > 0 ? MathF.Min( fan.Variation, 1 ) * (float)(0.6 * Math.Sin( time * fan.VariationRate * Math.Tau ) + 0.4 * Math.Sin( time * fan.VariationRate * Math.Tau * 2.3 + 1.3 )) : 0;
		f.Strength *= scale * (1 + gust);
		return f;
	}
}

/// <summary>The city's wind: the WindComponentData of the visual environment that lies under all the others.</summary>
public sealed class ClothWind
{
	public float Strength = 4, Direction = 30, Variation = 0.8f, VariationRate = 5, Turbulence = 3, TurbulenceScale = 5;

	public static ClothWind Read( FrostbiteFileSystem fs, string level )
	{
		var wind = new ClothWind(); int lowest = int.MaxValue;
		string folder = level[..(level.LastIndexOf( '/' ) + 1)] + fs.Profile.VisualEnvironmentFolder;
		foreach ( var name in fs.EbxRootType.Where( x => x.Value == "VisualEnvironmentBlueprint" && x.Key.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) ).Select( x => x.Key ).OrderBy( x => x, StringComparer.Ordinal ) )
		{
			var p = fs.ReadEbx( name );
			if ( p?.Objects.FirstOrDefault( o => o.Type == "WindComponentData" ) is not { } w || p.Objects.FirstOrDefault( o => o.Type == "VisualEnvironmentEntityData" )?["Priority"] is not { } priority ) continue;
			if ( Convert.ToInt32( priority ) >= lowest || w.Get<float>( "WindStrength" ) <= 0 ) continue;
			lowest = Convert.ToInt32( priority );
			wind = new() { Strength = w.Get<float>( "WindStrength" ), Direction = w.Get<float>( "WindDirection" ), Variation = w.Get<float>( "WindVariationMultiplier" ), VariationRate = w.Get<float>( "WindVariationRateMultiplier" ),
				Turbulence = w.Get<float>( "TurbulenceMultiplier" ), TurbulenceScale = w.Get<float>( "TurbulenceScale" ) };
		}
		return wind;
	}

	/// <summary>
	/// The wind at a moment for an object with a WindScale, where <paramref name="toLocal"/> turns world directions into its own and
	/// <paramref name="place"/> is where it stands. How strong, whence, how gusty and how large the eddies: the environment's numbers.
	/// The shapes of the gusts and the eddies are ours; Frostbite's are in the engine.
	/// </summary>
	public ClothAir At( double time, Vector3 place, float scale, Matrix4x4 toLocal )
	{
		var (sin, cos) = MathF.SinCos( Direction * MathF.PI / 180 );         // from +Z towards +X, as node facings are; not confirmed for wind
		var along = new Vector3( sin, 0, cos ); float far = Vector3.Dot( place, along ) + Vector3.Dot( place, new Vector3( cos, 0, -sin ) ) * 0.3f;
		double t = time * 0.1 * VariationRate - far * 0.05;                  // a gust reaches one flag after the other
		float gust = 1 + Variation * 0.5f * (0.6f * (float)Math.Sin( t ) + 0.4f * (float)Math.Sin( t * 2.3 + 1.3 )), eddy = Strength * Turbulence * scale * 0.5f * gust;
		float wave = MathF.Tau / MathF.Max( TurbulenceScale, 0.5f ), speed = wave * Strength;
		Vector3 Local( Vector3 v ) => Vector3.TransformNormal( v, toLocal );
		return new() { Stream = Local( along * (Strength * gust * scale) ), Aside = Local( new Vector3( cos, 0, -sin ) * eddy ), Up = Local( Vector3.UnitY * (eddy * 0.4f) ), Along = Local( along ) * wave, Speed = speed, Phase = (float)((time * speed - far * wave) % (Math.Tau * 10)) };
	}
}

/// <summary>
/// How a character's cloth (Rebecca's coat, Plastic's hair) hangs on the body: by the game's own anchor skinning (mAnchorSkinningData,
/// read with the cloth: bones and weights for every point), which holds its fixed points and places all of it to begin with. Where a cloth has
/// none that fits, each point is skinned like the body vertex nearest to it instead (ours).
/// </summary>
public static class ClothAnchors
{
	/// <summary>For each point of the cloth: the skeleton bones and weights of the body vertex nearest to it. They hold the fixed points; the free
	/// ones only start out from there.</summary>
	public static (int[] Bones, float[] Weights)[] Bind( FrostbiteFileSystem fs, ClothData cloth, IEnumerable<string> bodyMeshes, Skeleton skeleton )
	{
		var made = new (int[], float[])[cloth.Points.Length];
		// the game's own, where the cloth has it and it fits the skeleton
		if ( cloth.SkinBones is { } own && cloth.SkinWeights is { } weighs && own.All( x => x.All( b => b >= 0 && b < skeleton.Bones.Length ) ) )
		{
			for ( int i = 0; i < made.Length; i++ ) made[i] = (own[i], weighs[i]);
			return made;
		}
		// a face bone is the head's for this: a collar must not blink with the eyelids
		int head = Array.IndexOf( skeleton.Bones, "Head" ), face = Array.IndexOf( skeleton.Bones, "Face" );
		bool Facial( int b ) { for ( int up = b; up >= 0; up = skeleton.Parents[up] ) if ( up == face ) return true; return false; }
		var verts = new List<(Vector3 At, int[] Bones, float[] Weights)>();
		foreach ( var mesh in bodyMeshes )
		{
			if ( !fs.Res.TryGetValue( mesh, out var res ) ) continue;
			var lod = MeshSet.Read( fs.Read( res ), res.ResMeta ).Lods[0]; if ( lod.Type != MeshType.Skinned || !Skeletons.Fits( skeleton, lod ) ) continue;
			var buffer = lod.ChunkId == Guid.Empty ? lod.InlineData : fs.Read( fs.Chunks[lod.ChunkId] );
			foreach ( var section in lod.Sections.Where( lod.IsRenderable ) )
			{
				var g = MeshGeometry.Decode( lod, section, buffer ); if ( g.BoneIndices is null || g.BoneWeights is null ) continue;
				for ( int v = 0; v < g.Positions.Length; v++ )
				{
					var bones = new List<int>(); var weights = new List<float>();
					for ( int k = 0; k < g.BoneWeights[v].Length && k < g.BoneIndices[v].Length; k++ )
					{
						if ( g.BoneWeights[v][k] <= 0 ) continue; int b = lod.BoneOf( section, g.BoneIndices[v][k] );
						if ( b >= 0 && b < skeleton.Bones.Length ) { bones.Add( face >= 0 && head >= 0 && Facial( b ) ? head : b ); weights.Add( g.BoneWeights[v][k] ); }
					}
					if ( bones.Count > 0 ) { float sum = weights.Sum(); verts.Add( (g.Positions[v], bones.ToArray(), weights.Select( w => w / sum ).ToArray()) ); }
				}
			}
		}
		if ( verts.Count == 0 ) return made;
		for ( int i = 0; i < cloth.Points.Length; i++ )
		{
			// every point: the fixed ones are held there, the free ones start there (where the body has the cloth now, not at rest)
			int best = 0; float nearest = float.MaxValue; var p = cloth.Points[i];
			for ( int v = 0; v < verts.Count; v++ ) { float d = Vector3.DistanceSquared( verts[v].At, p ); if ( d < nearest ) { nearest = d; best = v; } }
			made[i] = (verts[best].Bones, verts[best].Weights);
		}
		return made;
	}
}
