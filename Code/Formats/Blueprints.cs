using System;
using System.Collections.Generic;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>What an ObjectBlueprint places: its mesh and its physics body.</summary>
public class BlueprintInfo
{
	public string Name;
	public string MeshName;            // mesh EBX name, also its MeshSet res name; null for a thing that is only collision
	public string HavokAsset;          // HavokAsset EBX name, null without physics
	public int CollisionRootShapeIndex;
	public int RaycastRootShapeIndex;  // what footsteps and bullets hit
	public string MotionType;          // RigidBodyMotionType_Fixed, _Dynamic, _Keyframed ...
	public float Mass;
	public uint MaterialPacked;
	public bool IsFixed => MotionType is null || MotionType.EndsWith( "_Fixed", StringComparison.Ordinal );
}

/// <summary>One convex piece of collision, in Frostbite object space (metres, Y up).</summary>
public class CollisionHull
{
	public Vector3[] Points;
	public string SourceClass;
	public bool Inflated;   // grown by its convex radius
	public int MaterialEntry;   // in the resource's material table
}

public static class Blueprints
{
	/// <summary>
	/// Resolve an ObjectBlueprint (or a ClothObjectBlueprint, which is one with cloth for a mesh): Object -> StaticModelEntityData { Mesh, PhysicsData }, and the
	/// RigidBodyData the game queries (AddToSpatialQueryManager), which names the Havok asset and
	/// the root shape. Null when the blueprint places neither a mesh nor fixed collision by itself (a PhysicsProxyEntityData:
	/// the invisible floor step of the central city).
	/// </summary>
	public static BlueprintInfo Resolve( FrostbiteFileSystem fs, string blueprint )
	{
		var p = fs.ReadEbx( blueprint );
		if ( p?.Root?.Type is not ("ObjectBlueprint" or "ClothObjectBlueprint") ) return null;
		var entity = p.Resolve( p.Root["Object"] );
		string meshName = null;
		if ( entity is null || ((entity["Mesh"] is not EbxPointer { Kind: EbxPointerKind.External } mesh || !fs.EbxByGuid.TryGetValue( mesh.FileGuid, out meshName )) && entity.Type != "PhysicsProxyEntityData") ) return null;

		var info = new BlueprintInfo { Name = blueprint, MeshName = meshName };

		EbxObject body = null;
		foreach ( var o in p.Objects )
			if ( o.Type == "RigidBodyData" && o.Get<bool>( "AddToSpatialQueryManager" ) ) { body = o; break; }
		if ( body is null )
			foreach ( var o in p.Objects )
				if ( o.Type == "RigidBodyData" ) { body = o; break; }

		var physics = p.Resolve( entity["PhysicsData"] );
		var assetPtr = body?["Asset"] ?? physics?["Asset"];
		if ( assetPtr is EbxPointer { Kind: EbxPointerKind.External } asset && fs.EbxByGuid.TryGetValue( asset.FileGuid, out var assetName ) )
		{
			info.HavokAsset = assetName;
			info.CollisionRootShapeIndex = body is null ? 0 : Convert.ToInt32( body["CollisionRootShapeIndex"] );   // a byte: asked for as an int it was always 0
			info.RaycastRootShapeIndex = body is null ? 0 : Convert.ToInt32( body["RaycastRootShapeIndex"] );
			info.MotionType = body?.Get<EbxEnum>( "MotionType" ).Name;
			info.Mass = body?.Get<float>( "Mass" ) ?? 0;
			if ( info.Mass <= 0 ) info.Mass = physics?.Get<float>( "Mass" ) ?? 0;
			info.MaterialPacked = body?.Get<EbxObject>( "Material" )?.Get<uint>( "Packed" ) ?? 0;
		}
		return meshName is null && (info.HavokAsset is null || !info.IsFixed) ? null : info;   // the ragdolls' bodies are proxies too
	}

	public static HavokPhysicsData ReadHavok( FrostbiteFileSystem fs, string havokAsset )
	{
		var p = fs.ReadEbx( havokAsset );
		if ( p?.Root?["Resource"] is not EbxResourceRef rr || !fs.ResByRid.TryGetValue( rr.ResRid, out var res ) ) return null;
		return HavokPhysicsData.Read( fs.Read( res ) );
	}
}

public static class CollisionBuilder
{
	public class Result
	{
		public readonly List<CollisionHull> Hulls = new();
		public readonly Dictionary<string, int> Unsupported = new();
		public int Inflated;
	}

	/// <summary>Collect the hulls under one shape, composing compound instance transforms.</summary>
	public static Result Build( HkObject root )
	{
		var r = new Result();
		Collect( root, Matrix4x4.Identity, r, 0 );
		return r;
	}

	static void Collect( HkObject shape, Matrix4x4 transform, Result r, int depth )
	{
		if ( shape is null || depth > 8 ) return;
		switch ( shape )
		{
			case HkCapsule cap:
				r.Hulls.Add( new CollisionHull { Points = Capsule( cap, transform ), SourceClass = cap.ClassName, MaterialEntry = (int)(cap.UserData >> 16) } );
				break;
			case HkConvexPolytope poly:
				{
					var points = Polytope( poly, out bool inflated );
					if ( points.Length >= 4 )
						foreach ( var part in Cut( points ) )
							r.Hulls.Add( new CollisionHull { Points = Array.ConvertAll( part, p => Vector3.Transform( p, transform ) ), SourceClass = poly.ClassName, Inflated = inflated, MaterialEntry = (int)(poly.UserData >> 16) } );
					if ( inflated ) r.Inflated++;
					break;
				}
			case HkStaticCompound comp:
				foreach ( var inst in comp.Instances )
				{
					// scale, then rotation rows and translation: a negative scale mirrors, as in the game
					var m = new Matrix4x4(
						inst.Row0.X, inst.Row0.Y, inst.Row0.Z, 0,
						inst.Row1.X, inst.Row1.Y, inst.Row1.Z, 0,
						inst.Row2.X, inst.Row2.Y, inst.Row2.Z, 0,
						inst.Translation.X, inst.Translation.Y, inst.Translation.Z, 1 );
					var child = Matrix4x4.CreateScale( inst.Scale ) * m * transform;
					Collect( inst.Shape, child, r, depth + 1 );
				}
				break;
			default:
				r.Unsupported[shape.ClassName] = r.Unsupported.GetValueOrDefault( shape.ClassName ) + 1;
				break;
		}
	}

	/// <summary>
	/// A hull's surface is its vertices grown outward by the convex radius (Havok stores them shrunk).
	/// Each vertex moves to where its own faces meet once each face is pushed out by the radius: the
	/// least-squares solution of n_i . x = r - w_i over the faces touching it (planes are n.x + w = 0).
	/// That is the grown polytope's corner, so the point count stays Havok's own.
	///
	/// The first version pushed every vertex along EVERY face normal: correct shape, but 1,006 hulls
	/// went past 255 points (one to 22,540) and s&amp;box dropped them - aircon07_b and friends had no
	/// collision at all (user report 2026-12-14).
	///
	/// A flat panel's vertices touch two opposite faces and have no single corner; those vertices get
	/// one point per touching face instead, which is what gives the panel its thickness.
	/// </summary>
	static Vector3[] Polytope( HkConvexPolytope s, out bool inflated )
	{
		var points = new List<Vector3>( s.Vertices.Length + 8 );
		float radius = s.ConvexRadius;
		inflated = radius > 0;
		var planes = new List<(Vector3 N, float W)>();
		foreach ( var pl in s.Planes )
		{
			var n = new Vector3( pl.X, pl.Y, pl.Z );
			float len = n.Length();
			if ( len > 0.7f ) planes.Add( (n / len, pl.W / len) );
		}

		foreach ( var v4 in s.Vertices )
		{
			var v = new Vector3( v4.X, v4.Y, v4.Z );
			if ( !inflated || planes.Count == 0 ) { points.Add( v ); continue; }

			// the faces this vertex lies on
			var incident = new List<(Vector3 N, float W)>();
			float tolerance = 1e-3f + 1e-4f * v.Length();
			foreach ( var p in planes )
				if ( MathF.Abs( Vector3.Dot( p.N, v ) + p.W ) < tolerance ) incident.Add( p );
			if ( incident.Count == 0 ) { points.Add( v ); continue; }

			if ( SolveCorner( incident, radius, v, out var corner ) )
				points.Add( corner );
			else
				foreach ( var p in incident ) points.Add( v + p.N * radius );
		}
		return Dedupe( points );
	}

	/// <summary>
	/// s&amp;box's hulls have at most 127 edges, and one with more is dropped without a word: the discs of the heli pads (some 200
	/// edges), the climbing pipes, parts of five buildings (user report 2026-12-16; measured: a prism of 42 sides is kept, one of
	/// 43 is not). Counted as if every face were a triangle, since s&amp;box finds more faces on an uneven hull than Havok lists: going by
	/// Havok's, 13 more pieces were lost.
	/// </summary>
	const int MostEdges = 126;

	/// <summary>A hull as it is, or cut in halves until every part has few enough edges. Together the parts are the same solid.</summary>
	static List<Vector3[]> Cut( Vector3[] points )
	{
		var done = new List<Vector3[]>(); var todo = new Stack<(Vector3[] Points, int Depth)>(); todo.Push( (points, 0) );
		while ( todo.Count > 0 )
		{
			var (hull, depth) = todo.Pop();
			if ( depth > 5 || Edges( hull ) <= MostEdges ) { done.Add( hull ); continue; }
			// the way that leaves the least: a round bar lengthwise, not into slices as round as before
			List<Vector3[]> best = null; int least = int.MaxValue;
			foreach ( var axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ } )
			{
				var halves = Halves( hull, axis ); if ( halves.Count < 2 ) continue;
				int most = halves.Max( h => h.Length );
				if ( most < least ) { least = most; best = halves; }
			}
			if ( best is null ) { done.Add( hull ); continue; }
			foreach ( var half in best ) todo.Push( (half, depth + 1) );
		}
		return done;
	}

	static float Near( Vector3[] points )
	{
		var low = points[0]; var high = points[0];
		foreach ( var p in points ) { low = Vector3.Min( low, p ); high = Vector3.Max( high, p ); }
		return MathF.Min( 1e-3f + 1e-4f * Vector3.Distance( low, high ), 4e-3f );
	}

	/// <summary>How many edges a hull has at most: corners + faces - edges = 2, with nothing but triangles.</summary>
	static int Edges( Vector3[] points ) => 3 * points.Length - 6;

	static List<Vector3[]> Halves( Vector3[] points, Vector3 axis )
	{
		float low = float.MaxValue, high = float.MinValue, near = Near( points );
		foreach ( var p in points ) { float d = Vector3.Dot( axis, p ); low = MathF.Min( low, d ); high = MathF.Max( high, d ); }
		float at = (low + high) / 2; var halves = new List<Vector3[]>();
		if ( high - low < near * 4 ) return halves;
		var above = new List<Vector3>(); var below = new List<Vector3>(); var across = new List<Vector3>();
		foreach ( var p in points ) { float d = Vector3.Dot( axis, p ) - at; if ( d > 1e-5f ) above.Add( p ); else if ( d < -1e-5f ) below.Add( p ); else across.Add( p ); }
		// every edge that is cut runs between two such points, and all lines between them are inside: the outline of where they cross is the section
		foreach ( var a in above )
			foreach ( var b in below )
			{
				float da = Vector3.Dot( axis, a ) - at, db = Vector3.Dot( axis, b ) - at;
				across.Add( a + (b - a) * (da / (da - db)) );
			}
		var section = Outline( across, axis, 2e-4f );
		foreach ( var side in new[] { above, below } ) { side.AddRange( section ); halves.Add( Dedupe( side ) ); }
		return halves;
	}

	/// <summary>The corners of the convex outline of points in a plane across an axis; what stands out by less than a hair is left out.</summary>
	static List<Vector3> Outline( List<Vector3> points, Vector3 axis, float hair )
	{
		var u = axis.X > 0.5f ? Vector3.UnitY : Vector3.UnitX; var v = Vector3.Cross( axis, u );
		var flat = points.ConvertAll( p => (X: Vector3.Dot( p, u ), Y: Vector3.Dot( p, v ), P: p) ); flat.Sort( ( a, b ) => a.X != b.X ? a.X.CompareTo( b.X ) : a.Y.CompareTo( b.Y ) );
		var outline = new List<(float X, float Y, Vector3 P)>();
		for ( int half = 0; half < 2; half++ )
		{
			var chain = new List<(float X, float Y, Vector3 P)>();
			foreach ( var p in flat )
			{
				while ( chain.Count > 1 )
				{
					var a = chain[^2]; var b = chain[^1]; float dx = p.X - a.X, dy = p.Y - a.Y;
					if ( dx * (b.Y - a.Y) - dy * (b.X - a.X) < 0 ) break;      // b stands out to the right
					chain.RemoveAt( chain.Count - 1 );
				}
				chain.Add( p );
			}
			chain.RemoveAt( chain.Count - 1 );                  // the other half begins with it
			outline.AddRange( chain );
			flat.Reverse();
		}

		// A hair's breadth does not make a corner. Each one left out is held against the line that replaces it, not only the
		// last: one at a time, a round edge wore down by half a metre.
		var result = new List<Vector3>();
		for ( int from = 0; from < outline.Count; )
		{
			result.Add( outline[from].P ); int to = from + 1;
			while ( to < outline.Count )
			{
				var a = outline[from]; var b = outline[(to + 1) % outline.Count]; float dx = b.X - a.X, dy = b.Y - a.Y, length = MathF.Sqrt( dx * dx + dy * dy ); bool fits = length > 1e-6f;
				for ( int i = from + 1; fits && i <= to; i++ ) fits = MathF.Abs( dx * (outline[i].Y - a.Y) - dy * (outline[i].X - a.X) ) < hair * length;
				if ( !fits ) break;
				to++;
			}
			from = to;
		}
		return result;
	}

	/// <summary>
	/// Least squares for n_i . x = r - w_i. Fails (returns false) when the faces do not pin a point:
	/// fewer than three independent normals, or opposite normals as on a flat panel.
	/// </summary>
	static bool SolveCorner( List<(Vector3 N, float W)> faces, float radius, Vector3 original, out Vector3 corner )
	{
		corner = original;
		if ( faces.Count < 3 ) return false;
		for ( int i = 0; i < faces.Count; i++ )
			for ( int j = i + 1; j < faces.Count; j++ )
				if ( Vector3.Dot( faces[i].N, faces[j].N ) < -0.9f ) return false; // flat panel

		// A^T A x = A^T b, 3x3
		float a00 = 0, a01 = 0, a02 = 0, a11 = 0, a12 = 0, a22 = 0;
		var rhs = Vector3.Zero;
		foreach ( var (n, w) in faces )
		{
			a00 += n.X * n.X; a01 += n.X * n.Y; a02 += n.X * n.Z;
			a11 += n.Y * n.Y; a12 += n.Y * n.Z; a22 += n.Z * n.Z;
			rhs += n * (radius - w);
		}
		float det = a00 * (a11 * a22 - a12 * a12) - a01 * (a01 * a22 - a12 * a02) + a02 * (a01 * a12 - a11 * a02);
		if ( MathF.Abs( det ) < 1e-6f ) return false;
		var c0 = new Vector3( a11 * a22 - a12 * a12, a02 * a12 - a01 * a22, a01 * a12 - a02 * a11 );
		var c1 = new Vector3( a02 * a12 - a01 * a22, a00 * a22 - a02 * a02, a01 * a02 - a00 * a12 );
		var c2 = new Vector3( a01 * a12 - a02 * a11, a01 * a02 - a00 * a12, a00 * a11 - a01 * a01 );
		corner = new Vector3( Vector3.Dot( c0, rhs ), Vector3.Dot( c1, rhs ), Vector3.Dot( c2, rhs ) ) / det;
		// a near-degenerate system can throw the corner far away; the true corner is within a few radii
		if ( Vector3.Distance( corner, original ) > radius * 8 + 1e-3f ) { corner = original; return false; }
		return true;
	}

	/// <summary>A capsule as a hull: two rings and two caps around the A-B segment.</summary>
	static Vector3[] Capsule( HkCapsule c, Matrix4x4 transform )
	{
		var a = new Vector3( c.A.X, c.A.Y, c.A.Z );
		var b = new Vector3( c.B.X, c.B.Y, c.B.Z );
		float radius = c.A.W;
		var axis = b - a;
		var dir = axis.LengthSquared() > 1e-8f ? Vector3.Normalize( axis ) : Vector3.UnitY;
		var side = Vector3.Normalize( Vector3.Cross( dir, MathF.Abs( dir.Y ) < 0.9f ? Vector3.UnitY : Vector3.UnitX ) );
		var up = Vector3.Cross( dir, side );
		var points = new List<Vector3>();
		const int ring = 12;
		foreach ( var (centre, sign) in new[] { (a, -1f), (b, 1f) } )
			for ( int lat = 0; lat <= 3; lat++ )
			{
				float phi = lat / 3f * MathF.PI / 2;
				float rr = radius * MathF.Cos( phi ), along = radius * MathF.Sin( phi ) * sign;
				for ( int i = 0; i < ring; i++ )
				{
					float t = i * MathF.Tau / ring;
					points.Add( Vector3.Transform( centre + dir * along + (side * MathF.Cos( t ) + up * MathF.Sin( t )) * rr, transform ) );
				}
			}
		return Dedupe( points );
	}

	static Vector3[] Dedupe( List<Vector3> points )
	{
		var seen = new HashSet<(int, int, int)>();
		var result = new List<Vector3>( points.Count );
		foreach ( var p in points )
			if ( seen.Add( ((int)MathF.Round( p.X * 1000 ), (int)MathF.Round( p.Y * 1000 ), (int)MathF.Round( p.Z * 1000 )) ) )
				result.Add( p );
		return result.ToArray();
	}
}
