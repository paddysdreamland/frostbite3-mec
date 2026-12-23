using System.Numerics;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

/// <summary>
/// Which way the decoded tangent frame points against the texture itself: T (as the mount decodes it) against dP/du, and
/// cross( N, T ) * sign - what both Catalyst's vertex shaders and s&box compute - against dP/dv. By vertex format.
/// </summary>
static class TangentCheck
{
	public static void Run( FrostbiteFileSystem fs, uint meshSetType )
	{
		var rows = new Dictionary<string, (long Tris, long U, long V, long N, long Degenerate, int Sections, string Sample)>();
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == meshSetType ).OrderBy( r => r.Name ) )
		{
			MeshSet ms; try { ms = MeshSet.Read( fs.Read( r ), r.ResMeta ); } catch { continue; }
			var lod = ms.Lods[0]; byte[] buf = null;
			foreach ( var s in lod.Sections.Where( lod.IsRenderable ) )
			{
				SectionGeometry g;
				try { buf ??= lod.ChunkId != Guid.Empty ? fs.Read( fs.Chunks[lod.ChunkId] ) : lod.InlineData; g = MeshGeometry.Decode( lod, s, buf ); } catch { continue; }
				if ( g.Tangents is null || g.Normals is null || g.TexCoords[0] is null ) continue;
				var key = string.Join( " + ", s.Elements.Where( e => e.Usage is VertexFormats.Tangent or VertexFormats.Binormal or VertexFormats.BinormalSign or VertexFormats.TangentSpace ).Select( e => $"{(e.Usage == VertexFormats.Tangent ? "Tangent" : e.Usage == VertexFormats.Binormal ? "Binormal" : e.Usage == VertexFormats.BinormalSign ? "BinormalSign" : "TangentSpace")}:{VertexFormats.FormatName( e.Format )}" ) );
				var a = rows.GetValueOrDefault( key ); a.Sections++; a.Sample ??= r.Name;
				for ( int i = 0; i + 2 < g.Indices.Length; i += 3 )
				{
					int x = g.Indices[i], y = g.Indices[i + 1], z = g.Indices[i + 2];
					var e1 = g.Positions[y] - g.Positions[x]; var e2 = g.Positions[z] - g.Positions[x];
					var t1 = g.TexCoords[0][y] - g.TexCoords[0][x]; var t2 = g.TexCoords[0][z] - g.TexCoords[0][x];
					float det = t1.X * t2.Y - t2.X * t1.Y;
					if ( MathF.Abs( det ) < 1e-9f ) { a.Degenerate++; continue; }
					var du = (e1 * t2.Y - e2 * t1.Y) / det; var dv = (e2 * t1.X - e1 * t2.X) / det;
					var t = g.Tangents[x]; var T = new Vector3( t.X, t.Y, t.Z ); var n = g.Normals[x];
					a.Tris++;
					if ( Vector3.Dot( T, du ) > 0 ) a.U++;
					if ( Vector3.Dot( Vector3.Cross( n, T ) * t.W, dv ) > 0 ) a.V++;
					if ( Vector3.Dot( Vector3.Cross( e1, e2 ), n ) > 0 ) a.N++;
				}
				rows[key] = a;
			}
		}
		foreach ( var (k, a) in rows.OrderByDescending( x => x.Value.Tris ) )
			Console.WriteLine( $"{k,-44} {a.Sections,6} sections {a.Tris,10} triangles: T along +dP/du {100.0 * a.U / Math.Max( 1, a.Tris ):0.0}%, cross(N,T)*sign along +dP/dv {100.0 * a.V / Math.Max( 1, a.Tris ):0.0}%, normal with winding {100.0 * a.N / Math.Max( 1, a.Tris ):0.0}%  e.g. {a.Sample}" );
	}
}
