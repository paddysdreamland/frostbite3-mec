using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>One of the game's physics materials. They have numbers and no names.</summary>
public sealed class PhysicsMaterial
{
	public int Index;
	/// <summary>Null where the game leaves it at its default.</summary>
	public float? Friction, Restitution;
	/// <summary>How much sound the surface throws back (AudioRaycastMaterialPropertySoundData.ReflectionCoefficient; 0 where none is given).</summary>
	public float Reflection;
	/// <summary>What it sounds like: 10-19 are kinds of glass, 20-29 of metal, 50-59 of wood.</summary>
	public int Sound;
}

/// <summary>
/// The level's material grid: what the number on a piece of collision means - its friction, its bounce and its sound number, which a
/// game's footsteps go by (Catalyst's: MirrorsEdgeCatalyst.Data.FaithFootsteps).
/// </summary>
public sealed class PhysicsMaterials
{
	public readonly Dictionary<int, PhysicsMaterial> All = new();

	public static int Number( uint packed ) => (int)(packed >> 16 & 0x7F);

	public static PhysicsMaterials Read( FrostbiteFileSystem fs, string level = null )
	{
		level ??= fs.Profile.MainLevel; var result = new PhysicsMaterials();
		if ( fs.ReadEbx( level + "/materialgrid_win32" ) is { Root: { } root } grid )
		{
			var kinds = root.List( "MaterialProperties" ).OfType<EbxObject>().ToList(); int number = 0;
			foreach ( var entry in root.List( "MaterialIndexMap" ) )
			{
				var material = new PhysicsMaterial { Index = number }; int kind = Convert.ToInt32( entry );
				if ( kind < kinds.Count )
					foreach ( var p in kinds[kind].List( "PhysicsMaterialProperties" ).Select( grid.Resolve ) )
						switch ( p?.Type )
						{
							case "MaterialPropertyPhysicsData": material.Friction = p.Get<float>( "DynamicFriction" ); material.Restitution = p.Get<float>( "Restitution" ); break;
							case "MaterialPropertySoundData": material.Sound = (int)MathF.Round( Convert.ToSingle( p["MaterialSoundId"] ) ); break;
							case "AudioRaycastMaterialPropertySoundData": material.Reflection = p.Get<float>( "ReflectionCoefficient" ); break;
						}
				result.All[number++] = material;
			}
		}

		return result;
	}

	/// <summary>
	/// The material of every hull. A shape says which entry of the object's table it has. But what footsteps hit is another shape,
	/// a skin of the object where it has one, and that can be finer: gravel lies on roofs that are concrete to the touch. Where the
	/// two differ, a hull gets what most of its top side has.
	/// </summary>
	public static int[] Of( HavokPhysicsData havok, List<CollisionHull> hulls, RaycastSkin skin )
	{
		int Entry( int i ) => i >= 0 && i < havok.MaterialTable.Count ? Number( havok.MaterialTable[i] ) : 0;
		var own = hulls.Select( h => Entry( h.MaterialEntry ) ).ToArray();
		if ( skin is null ) return own;
		var kinds = skin.Faces.Select( f => f.Material ).ToArray();
		if ( kinds.Distinct().Count() == 1 && own.All( m => m == kinds[0] ) ) return own;
		var bounds = skin.Faces.Select( f => (Low: f.Corners.Aggregate( Vector3.Min ), High: f.Corners.Aggregate( Vector3.Max )) ).ToArray();

		for ( int h = 0; h < hulls.Count; h++ )
		{
			var low = hulls[h].Points.Aggregate( Vector3.Min ); var high = hulls[h].Points.Aggregate( Vector3.Max );
			var votes = new Dictionary<int, int>(); float nearest = float.MaxValue;
			for ( int i = 0; i < 9; i++ )
			{
				var p = new Vector3( low.X + (high.X - low.X) * (i % 3 + 0.5f) / 3, high.Y, low.Z + (high.Z - low.Z) * (i / 3 + 0.5f) / 3 );
				float best = float.MaxValue; int kind = 0;
				for ( int f = 0; f < kinds.Length; f++ )
				{
					if ( Vector3.Distance( p, Vector3.Clamp( p, bounds[f].Low, bounds[f].High ) ) >= best ) continue;
					float d = Distance( p, skin.Faces[f].Corners );
					if ( d < best ) { best = d; kind = kinds[f]; }
				}
				votes[kind] = votes.GetValueOrDefault( kind ) + 1; nearest = MathF.Min( nearest, best );
			}
			if ( nearest < 1 ) own[h] = votes.MaxBy( v => v.Value ).Key;     // further off the skin says nothing about it
		}
		return own;
	}

	internal static float Distance( Vector3 p, Vector3[] corners )
	{
		float best = Triangle( p, corners[0], corners[1], corners[2] );
		return corners.Length > 3 ? MathF.Min( best, Triangle( p, corners[0], corners[2], corners[3] ) ) : best;
	}

	/// <summary>From a point to a triangle: straight down onto it, or to the nearest of its sides.</summary>
	static float Triangle( Vector3 p, Vector3 a, Vector3 b, Vector3 c )
	{
		static float Side( Vector3 p, Vector3 a, Vector3 b ) { var ab = b - a; return Vector3.Distance( p, a + ab * Math.Clamp( Vector3.Dot( p - a, ab ) / MathF.Max( ab.LengthSquared(), 1e-12f ), 0, 1 ) ); }
		var n = Vector3.Cross( b - a, c - a );
		if ( n.LengthSquared() > 1e-12f && Vector3.Dot( Vector3.Cross( b - a, p - a ), n ) >= 0 && Vector3.Dot( Vector3.Cross( c - b, p - b ), n ) >= 0 && Vector3.Dot( Vector3.Cross( a - c, p - c ), n ) >= 0 )
			return MathF.Abs( Vector3.Dot( p - a, Vector3.Normalize( n ) ) );
		return MathF.Min( Side( p, a, b ), MathF.Min( Side( p, b, c ), Side( p, c, a ) ) );
	}
}

/// <summary>
/// What rays hit on an object that has a shape of its own for them: its footsteps and bullet holes. Frostbite object space,
/// the materials by their numbers. Some eight hundred objects have one mesh for it, two hundred have several, placed.
/// </summary>
public sealed class RaycastSkin
{
	public readonly List<(Vector3[] Corners, int Material)> Faces = new();
	Vector3[] low, high;

	/// <summary>Null where rays hit the same shape that bodies do.</summary>
	public static RaycastSkin Read( HavokPhysicsData havok, BlueprintInfo info )
	{
		if ( havok is null || info.RaycastRootShapeIndex == info.CollisionRootShapeIndex || info.RaycastRootShapeIndex >= havok.TopLevelShapes.Count ) return null;
		var skin = new RaycastSkin();
		skin.Collect( havok, havok.TopLevelShapes[info.RaycastRootShapeIndex], p => p, 0 );
		if ( skin.Faces.Count == 0 ) return null;
		skin.low = skin.Faces.Select( f => f.Corners.Aggregate( Vector3.Min ) ).ToArray(); skin.high = skin.Faces.Select( f => f.Corners.Aggregate( Vector3.Max ) ).ToArray();
		return skin;
	}

	void Collect( HavokPhysicsData havok, HkObject shape, Func<Vector3, Vector3> placed, int depth )
	{
		if ( depth > 8 ) return;
		if ( shape is HkCompressedMesh mesh )
			foreach ( var (corners, entry) in mesh.Faces ) Faces.Add( (Array.ConvertAll( corners, p => placed( p ) ), entry < havok.MaterialTable.Count ? PhysicsMaterials.Number( havok.MaterialTable[entry] ) : 0) );
		else if ( shape is HkStaticCompound compound )
			foreach ( var part in compound.Instances ) Collect( havok, part.Shape, p => placed( part.TransformPoint( p * part.Scale ) ), depth + 1 );
	}

	/// <summary>
	/// The face that a line meets nearest to a share of its way (0 at its start, 1 at its end): where, and its material. Null where it meets none.
	/// </summary>
	public (float At, int Material)? Meet( Vector3 from, Vector3 to, float near )
	{
		var min = Vector3.Min( from, to ) - new Vector3( 0.001f ); var max = Vector3.Max( from, to ) + new Vector3( 0.001f ); var way = to - from;
		(float At, int Material)? best = null;
		for ( int i = 0; i < low.Length; i++ )
		{
			var l = low[i]; var h = high[i];
			if ( l.X > max.X || h.X < min.X || l.Y > max.Y || h.Y < min.Y || l.Z > max.Z || h.Z < min.Z ) continue;
			var c = Faces[i].Corners;
			for ( int k = 2; k < c.Length; k++ )
				if ( Cross( from, way, c[0], c[k - 1], c[k] ) is { } at && (best is null || MathF.Abs( at - near ) < MathF.Abs( best.Value.At - near )) ) best = (at, Faces[i].Material);
		}
		return best;
	}

	/// <summary>Where a line goes through a triangle, from either side.</summary>
	static float? Cross( Vector3 from, Vector3 way, Vector3 a, Vector3 b, Vector3 c )
	{
		var ab = b - a; var ac = c - a; var p = Vector3.Cross( way, ac ); float det = Vector3.Dot( ab, p );
		if ( MathF.Abs( det ) < 1e-9f ) return null;
		var s = from - a; float u = Vector3.Dot( s, p ) / det; if ( u < -1e-4f || u > 1.0001f ) return null;
		var q = Vector3.Cross( s, ab ); float v = Vector3.Dot( way, q ) / det; if ( v < -1e-4f || u + v > 1.0001f ) return null;
		float t = Vector3.Dot( ac, q ) / det; return t < 0 || t > 1 ? null : t;
	}
}
