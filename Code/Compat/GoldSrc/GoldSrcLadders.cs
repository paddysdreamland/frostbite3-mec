using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// The compat layer for Half-Life and the other GoldSrc games (s&box's own "hl1" mount and its kin): where a ladder's rungs are.
// Those ladders are flat pictures: a brush with a texture like {LADDER1 on it, a tile with two rungs over 32 pixels. The mount names the material after
// the texture and keeps the texture coordinates on the map's faces, so the rungs can be counted: the picture's rows give how far one is from the next and
// where in the tile they are, the face how large and how high up a tile is drawn. In 355 of Half-Life's 406 ladders that is a rung every 16 units
// (Catalyst's are 24 apart). The columns that are drawn from top to bottom are its side rails. Ladders without such a texture (vents, nets, invisible ones) tell nothing: she climbs them as they are.
// Nothing of the mount is referenced: only the names and the shape of what it puts into the scene. Without it this finds nothing and costs nothing.
static class GoldSrcLadders
{
	/// <summary>The words in the texture's name that make it one.</summary>
	static readonly string[] Names = { "LADDER", "RUNG" };

	sealed class Drawn { public Vertex[] Vertices; public uint[] Indices; }
	static readonly ConditionalWeakTable<Model, Drawn> meshes = new();
	static readonly ConditionalWeakTable<Texture, Tile> tiles = new();

	/// <summary>A picture's rungs, in shares of its height: from one to the next, and the first one's rows (0 at the top); its rails, in shares of its width.</summary>
	sealed record Tile( float Period, float From, float To, (float From, float To)[] Rails );

	static bool IsLadder( Material m ) => m?.Name is { } name && Names.Any( n => name.Contains( n, StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// The rungs drawn on a ladder trigger `box`, seen from the side `normal` points to: their step along `up`, a point on one's upper edge, the plane they are
	/// in; and the side rails (a point in the middle of each, and half its width). False: no such texture there.
	/// </summary>
	public static bool Find( Scene scene, BBox box, Vector3 normal, Vector3 up, out float step, out Vector3 one, out Vector3 plane, out (Vector3 At, float Half)[] rails, out string name )
	{
		step = 0; one = plane = default; rails = null; name = null; float best = 0; var near = box.Grow( 20 );
		foreach ( var (model, material, transform, draw) in Pieces( scene, near ) )
		{
			if ( material.GetTexture( "Color" ) is not { } picture || TileOf( picture ) is not { Period: > 0 } tile ) continue;
			if ( !meshes.TryGetValue( model, out var mesh ) ) meshes.AddOrUpdate( model, mesh = new Drawn { Vertices = model.GetVertices(), Indices = model.GetIndices() } );
			if ( mesh.Vertices is null || mesh.Indices is null ) continue;
			int first = model.GetIndexStart( draw ), count = model.GetIndexCount( draw ), offset = model.GetBaseVertex( draw );
			for ( int i = first; i + 2 < first + count && i + 2 < mesh.Indices.Length; i += 3 )
			{
				long i0 = mesh.Indices[i] + offset, i1 = mesh.Indices[i + 1] + offset, i2 = mesh.Indices[i + 2] + offset; if ( Math.Max( i0, Math.Max( i1, i2 ) ) >= mesh.Vertices.Length ) break;
				var (a, b, c) = (mesh.Vertices[i0], mesh.Vertices[i1], mesh.Vertices[i2]); var (pa, pb, pc) = (transform.PointToWorld( a.Position ), transform.PointToWorld( b.Position ), transform.PointToWorld( c.Position ));
				// a face she looks at, as large as possible within the trigger
				var face = Vector3.Cross( pb - pa, pc - pa ); if ( face.Length < 1e-3f || MathF.Abs( Vector3.Dot( face.Normal, normal ) ) < 0.8f ) continue;
				var bounds = BBox.FromPoints( new[] { pa, pb, pc } ); if ( !near.Overlaps( bounds ) ) continue;
				var lo = Vector3.Max( bounds.Mins, near.Mins ); var hi = Vector3.Min( bounds.Maxs, near.Maxs ); float size = (hi - lo).Length;
				// both sides of a flat ladder: the one towards her
				float ahead = Vector3.Dot( (pa + pb + pc) / 3 - box.Center, normal ); if ( size + 0.1f * ahead <= best ) continue;
				// how the picture's height runs up the face
				var across = Vector3.Cross( up, normal ).Normal; float w1 = Vector3.Dot( pb - pa, across ), u1 = Vector3.Dot( pb - pa, up ), w2 = Vector3.Dot( pc - pa, across ), u2 = Vector3.Dot( pc - pa, up );
				float det = w1 * u2 - w2 * u1; if ( MathF.Abs( det ) < 1e-3f ) continue; float v0 = a.TexCoord0.y, v1 = b.TexCoord0.y - v0, v2 = c.TexCoord0.y - v0;
				float rise = (w1 * v2 - w2 * v1) / det, lean = (u2 * v1 - u1 * v2) / det; if ( MathF.Abs( rise ) < 1e-4f || MathF.Abs( lean ) > 0.1f * MathF.Abs( rise ) ) continue;   // drawn sideways
				best = size + 0.1f * ahead; step = tile.Period / MathF.Abs( rise );
				float edge = rise < 0 ? tile.From : tile.To, at = (edge - v0) / rise;   // the height of one upper edge over the first corner
				at += MathF.Round( (Vector3.Dot( box.Center - pa, up ) - at) / step ) * step; one = pa + up * at; plane = pa; name = material.Name;
				// and its width across it
				float s0 = a.TexCoord0.x, s1 = b.TexCoord0.x - s0, s2 = c.TexCoord0.x - s0, wide = (u2 * s1 - u1 * s2) / det, tilt = (w1 * s2 - w2 * s1) / det;
				rails = MathF.Abs( wide ) < 1e-4f || MathF.Abs( tilt ) > 0.1f * MathF.Abs( wide ) ? null : RailsOn( tile, s0, wide, MathF.Min( 0, MathF.Min( w1, w2 ) ), MathF.Max( 0, MathF.Max( w1, w2 ) ) ).Select( r => (pa + across * (r.From + r.To) / 2, (r.To - r.From) / 2) ).ToArray();
			}
		}
		return best > 0;
	}

	/// <summary>The rails of a picture laid out over a face from `from` to `to` (units across it; the picture's width runs from `start` by `wide` a unit): where each one is.</summary>
	static List<(float From, float To)> RailsOn( Tile tile, float start, float wide, float from, float to )
	{
		var all = new List<(float From, float To)>(); float ua = start + wide * from, ub = start + wide * to; if ( MathF.Abs( ub - ua ) > 16 ) return all;
		for ( int k = (int)MathF.Floor( MathF.Min( ua, ub ) ) - 1; k <= MathF.Max( ua, ub ); k++ )
			foreach ( var r in tile.Rails )
			{
				float x = (k + r.From - start) / wide, y = (k + r.To - start) / wide; if ( x > y ) (x, y) = (y, x); float full = y - x; x = MathF.Max( x, from ); y = MathF.Min( y, to );
				if ( y - x > 0.6f * full ) all.Add( (x, y) );
			}
		all.Sort( ( p, q ) => p.From.CompareTo( q.From ) );
		for ( int i = all.Count - 1; i > 0; i-- ) if ( all[i].From - all[i - 1].To < 0.1f ) { all[i - 1] = (all[i - 1].From, all[i].To); all.RemoveAt( i ); }   // two pictures side by side: one rail
		return all;
	}

	/// <summary>Everything drawn with a ladder's texture near a box: the map's still brushes in their batches, those that can move one by one.</summary>
	static IEnumerable<(Model Model, Material Material, Transform Transform, int Draw)> Pieces( Scene scene, BBox near )
	{
		foreach ( var r in scene.GetAllComponents<AggregateRenderer>() )
		{
			if ( r.Model is not { } model || r.Fragments is not { } parts || model.Materials.FirstOrDefault( IsLadder ) is not { } material ) continue;
			for ( int i = 0; i < parts.Count; i++ ) { var at = r.WorldTransform.ToWorld( parts[i].LocalTransform ); if ( near.Overlaps( parts[i].Bounds.Transform( at ) ) ) yield return (model, material, at, i); }
		}
		foreach ( var r in scene.GetAllComponents<ModelRenderer>() )
		{
			if ( r.Model is not { } model || !near.Overlaps( r.Bounds ) ) continue; var materials = model.Materials;
			for ( int i = 0; i < materials.Length; i++ ) if ( IsLadder( materials[i] ) ) yield return (model, materials[i], r.WorldTransform, i);   // one draw a material, in their order
		}
	}

	/// <summary>
	/// Counts a picture's rungs: per row, how much of its middle third is drawn (a cut-out picture) or how bright it is; the smallest distance after which the rows
	/// repeat; and the first run of rows that stand out from the rest. In a cut-out picture the columns drawn over their whole height are its rails.
	/// </summary>
	static Tile TileOf( Texture picture )
	{
		if ( tiles.TryGetValue( picture, out var known ) ) return known;
		int w = picture.Width, h = picture.Height; var sides = new List<(float From, float To)>(); Tile found = new( 0, 0, 0, null );
		if ( w is > 3 and <= 1024 && h is > 3 and <= 1024 && picture.GetBitmap( 0 )?.GetPixels() is { } px && px.Length >= w * h )
		{
			int x0 = w * 35 / 100, x1 = Math.Max( x0 + 1, w * 65 / 100 ); bool cut = px.Take( w * h ).Any( p => p.a < 0.5f ); var rows = new float[h];
			for ( int y = 0; y < h; y++ ) { float s = 0; for ( int x = x0; x < x1; x++ ) { var p = px[y * w + x]; s += cut ? (p.a > 0.5f ? 1 : 0) : p.r * 0.3f + p.g * 0.59f + p.b * 0.11f; } rows[y] = s / (x1 - x0); }
			if ( cut )
				for ( int x = 0, from = -1; x <= w; x++ )
				{
					bool full = false; if ( x < w ) { int n = 0; for ( int y = 0; y < h; y++ ) if ( px[y * w + x].a > 0.5f ) n++; full = n > 0.95f * h; }
					if ( full && from < 0 ) from = x; else if ( !full && from >= 0 ) { if ( x - from < w / 4 ) sides.Add( ((float)from / w, (float)x / w) ); from = -1; }
				}
			float mean = rows.Average(), all = rows.Sum( v => (v - mean) * (v - mean) );
			if ( all > 1e-4f * h )
			{
				float Alike( int k ) { float s = 0; for ( int y = 0; y < h; y++ ) s += (rows[y] - mean) * (rows[(y + k) % h] - mean); return s / all; }
				int n = 1; for ( int k = h / 6; k > 1; k-- ) if ( Alike( (int)MathF.Round( (float)h / k ) ) > 0.8f ) { n = k; break; }
				// the rungs are the smaller part of the rows; for a cut-out picture what is drawn
				float middle = cut ? 0.5f : (rows.Min() + rows.Max()) / 2; bool bright = cut || rows.Count( v => v > middle ) <= h / 2; bool On( int y ) => rows[((y % h) + h) % h] > middle == bright;
				for ( int y = 0; y < h; y++ ) if ( On( y ) && !On( y - 1 ) ) { int end = y; while ( On( end ) && end < y + h ) end++; found = new Tile( 1f / n, (float)y / h, (float)end / h, sides.ToArray() ); break; }
			}
		}
		tiles.AddOrUpdate( picture, found ); return found;
	}
}

public sealed partial class CatalystFaithMode
{
	static partial void GoldSrcRungs( GameObject ladder, BBox box, Vector3 normal, Vector3 up, ref Rungs rungs )
	{
		if ( rungs.Step <= 0 && GoldSrcLadders.Find( ladder.Scene, box, normal, up, out float step, out var one, out var plane, out var rails, out string name ) ) rungs = new Rungs { Step = step, One = one, Plane = plane, Rails = rails, From = name };
	}
}
