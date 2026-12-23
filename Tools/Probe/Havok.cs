using System.Numerics;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

static class HavokCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		var sw = System.Diagnostics.Stopwatch.StartNew();
		int assets = 0, parsed = 0, failed = 0, noRes = 0;
		var classes = new Dictionary<string, int>();
		var errors = new List<string>();
		var children = new List<(string Asset, HkCompoundInstance Inst, HkConvexPolytope Shape)>();
		var topPolys = new List<(string Asset, HkConvexPolytope Shape)>();

		foreach ( var (name, entry) in fs.Ebx )
		{
			if ( !name.EndsWith( "_physics_win32", StringComparison.OrdinalIgnoreCase ) ) continue;
			var ebx = EbxReader.Read( fs.Read( entry ) );
			if ( ebx.Root?.Type != "HavokAsset" ) continue;
			assets++;
			if ( ebx.Root["Resource"] is not EbxResourceRef rr || !fs.ResByRid.TryGetValue( rr.ResRid, out var res ) ) { noRes++; continue; }
			HavokPhysicsData h;
			try { h = HavokPhysicsData.Read( fs.Read( res ) ); parsed++; }
			catch ( Exception ex ) { failed++; if ( errors.Count < 8 ) errors.Add( $"{name}: {ex.GetType().Name} {ex.Message}" ); continue; }
			foreach ( var top in h.TopLevelShapes )
			{
				Count( classes, top?.ClassName ?? "(null)" );
				if ( top is HkStaticCompound c )
					foreach ( var inst in c.Instances )
					{
						Count( classes, "  child " + (inst.Shape?.ClassName ?? "(null)") );
						if ( inst.Shape is HkConvexPolytope p && p is not HkCapsule ) children.Add( (name, inst, p) );
					}
				else if ( top is HkConvexPolytope p && p is not HkCapsule ) topPolys.Add( (name, p) );
			}
		}
		Console.WriteLine( $"HavokAssets {assets}: parsed {parsed}, failed {failed}, no res {noRes} in {sw.ElapsedMilliseconds} ms" );
		foreach ( var e in errors ) Console.WriteLine( "  " + e );
		foreach ( var c in classes.OrderByDescending( c => c.Value ) ) Console.WriteLine( $"  {c.Value,7} {c.Key}" );

		// ---- flags ----
		bool FrostyMirror( HkShape s ) => ((s.Flags >> 8) & 0x10) != 0;
		Console.WriteLine( $"\ncompound children (polytopes): {children.Count}; top-level polytopes {topPolys.Count}" );
		Console.WriteLine( $"  Frosty mirror flag set: children {children.Count( c => FrostyMirror( c.Shape ) )}, top-level {topPolys.Count( t => FrostyMirror( t.Shape ) )}" );
		Console.WriteLine( $"  negative determinant (rotation x scale): {children.Count( c => c.Inst.Determinant < 0 )}; any negative scale: {children.Count( c => c.Inst.Scale.X < 0 || c.Inst.Scale.Y < 0 || c.Inst.Scale.Z < 0 )}" );
		Console.WriteLine( "  shape Flags values: " + string.Join( ", ", children.Select( c => c.Shape ).Concat( topPolys.Select( t => t.Shape ) ).GroupBy( s => s.Flags ).OrderByDescending( g => g.Count() ).Take( 10 ).Select( g => $"0x{g.Key:X4} x{g.Count()}" ) ) );
		foreach ( var (label, sel) in new (string, Func<HkCompoundInstance, uint>)[] { ("W0", i => i.W0), ("W1", i => i.W1), ("W2", i => i.W2), ("W3", i => i.W3), ("ScaleW", i => i.ScaleW) } )
			Console.WriteLine( $"  instance {label}: " + string.Join( ", ", children.GroupBy( c => sel( c.Inst ) ).OrderByDescending( g => g.Count() ).Take( 8 ).Select( g => $"0x{g.Key:X8} x{g.Count()}" ) ) );

		// ---- thickness vs convex radius ----
		static float Thickness( HkConvexPolytope s )
		{
			if ( s.Vertices.Length == 0 ) return 0;
			float best = float.MaxValue;
			foreach ( var pl in s.Planes )
			{
				var n = new Vector3( pl.X, pl.Y, pl.Z );
				if ( n.LengthSquared() < 0.5f ) continue;
				float lo = float.MaxValue, hi = float.MinValue;
				foreach ( var v in s.Vertices ) { float t = Vector3.Dot( n, new Vector3( v.X, v.Y, v.Z ) ); lo = MathF.Min( lo, t ); hi = MathF.Max( hi, t ); }
				best = MathF.Min( best, hi - lo );
			}
			return best == float.MaxValue ? 0 : best;
		}
		var all = children.Select( c => c.Shape ).Concat( topPolys.Select( t => t.Shape ) ).ToList();
		int flat = all.Count( s => Thickness( s ) < 0.001f );
		int thinnerThanRadius = all.Count( s => Thickness( s ) < 2 * s.ConvexRadius );
		Console.WriteLine( $"\nhulls {all.Count}: flat (<1 mm) {flat}; thinner than 2x convex radius {thinnerThanRadius}" );
		Console.WriteLine( "  convex radius: " + string.Join( ", ", all.GroupBy( s => MathF.Round( s.ConvexRadius, 3 ) ).OrderByDescending( g => g.Count() ).Take( 6 ).Select( g => $"{g.Key} x{g.Count()}" ) ) );
		Console.WriteLine( $"  flat hulls with Frosty mirror flag: {all.Count( s => Thickness( s ) < 0.001f && FrostyMirror( s ) )} of {flat}; non-flat with flag: {all.Count( s => Thickness( s ) >= 0.001f && FrostyMirror( s ) )} of {all.Count - flat}" );
		Console.WriteLine( "  vertex counts of flat hulls: " + string.Join( ", ", all.Where( s => Thickness( s ) < 0.001f ).GroupBy( s => s.Vertices.Length ).OrderByDescending( g => g.Count() ).Take( 6 ).Select( g => $"{g.Key}v x{g.Count()}" ) ) );

		// ---- fit against the render mesh: mirrored or not? ----
		var meshTris = new Dictionary<string, List<(Vector3, Vector3, Vector3)>>();
		List<(Vector3, Vector3, Vector3)> Tris( string asset )
		{
			if ( meshTris.TryGetValue( asset, out var t ) ) return t;
			t = null;
			var meshName = asset[..^"_physics_win32".Length] + "_mesh";
			if ( fs.Res.TryGetValue( meshName, out var r ) && r.ResType == 0x49B156D4 )
			{
				var ms = MeshSet.Read( fs.Read( r ), r.ResMeta );
				var lod = ms.Lods[0];
				var buf = lod.ChunkId == Guid.Empty ? lod.InlineData : fs.Read( fs.Chunks[lod.ChunkId] );
				t = new();
				foreach ( var s in lod.Sections.Where( lod.IsRenderable ) )
				{
					var g = MeshGeometry.Decode( lod, s, buf );
					for ( int i = 0; i < g.Indices.Length; i += 3 ) t.Add( (g.Positions[g.Indices[i]], g.Positions[g.Indices[i + 1]], g.Positions[g.Indices[i + 2]]) );
				}
				if ( t.Count > 30000 ) t = null;
			}
			meshTris[asset] = t;
			return t;
		}

		foreach ( var group in new[] { ("FLAGGED", children.Where( c => FrostyMirror( c.Shape ) ).ToList()), ("control (unflagged)", children.Where( c => !FrostyMirror( c.Shape ) ).ToList()) } )
		{
			int plainWins = 0, mirrorWins = 0, ties = 0, measured = 0;
			double plainSum = 0, mirrorSum = 0;
			var rng = new Random( 5 );
			foreach ( var (asset, inst, shape) in group.Item2.OrderBy( _ => rng.Next() ).Take( 1500 ) )
			{
				var tris = Tris( asset );
				if ( tris == null || shape.Vertices.Length == 0 ) continue;
				float Fit( bool mirror )
				{
					double sum = 0;
					foreach ( var v in shape.Vertices )
					{
						var local = new Vector3( mirror ? -v.X : v.X, v.Y, v.Z ) * inst.Scale;
						sum += Nearest( inst.TransformPoint( local ), tris );
					}
					return (float)(sum / shape.Vertices.Length);
				}
				float plain = Fit( false ), mirrored = Fit( true );
				measured++; plainSum += plain; mirrorSum += mirrored;
				if ( MathF.Abs( plain - mirrored ) < 0.01f ) ties++;
				else if ( plain < mirrored ) plainWins++; else mirrorWins++;
			}
			Console.WriteLine( $"\nfit {group.Item1}: {measured} hulls measured; unmirrored closer {plainWins}, mirrored closer {mirrorWins}, within 1 cm {ties}; mean vertex-to-mesh {plainSum / Math.Max( 1, measured ):F3} m plain vs {mirrorSum / Math.Max( 1, measured ):F3} m mirrored" );
		}
	}

	static void Count( Dictionary<string, int> d, string k ) => d[k] = d.GetValueOrDefault( k ) + 1;

	static float Nearest( Vector3 p, List<(Vector3 A, Vector3 B, Vector3 C)> tris )
	{
		float best = float.MaxValue;
		foreach ( var (a, b, c) in tris ) best = MathF.Min( best, PointTriangle( p, a, b, c ) );
		return best;
	}

	// Ericson, Real-Time Collision Detection 5.1.5
	static float PointTriangle( Vector3 p, Vector3 a, Vector3 b, Vector3 c )
	{
		var ab = b - a; var ac = c - a; var ap = p - a;
		float d1 = Vector3.Dot( ab, ap ), d2 = Vector3.Dot( ac, ap );
		if ( d1 <= 0 && d2 <= 0 ) return (p - a).Length();
		var bp = p - b; float d3 = Vector3.Dot( ab, bp ), d4 = Vector3.Dot( ac, bp );
		if ( d3 >= 0 && d4 <= d3 ) return (p - b).Length();
		float vc = d1 * d4 - d3 * d2;
		if ( vc <= 0 && d1 >= 0 && d3 <= 0 ) return (p - (a + ab * (d1 / (d1 - d3)))).Length();
		var cp = p - c; float d5 = Vector3.Dot( ab, cp ), d6 = Vector3.Dot( ac, cp );
		if ( d6 >= 0 && d5 <= d6 ) return (p - c).Length();
		float vb = d5 * d2 - d1 * d6;
		if ( vb <= 0 && d2 >= 0 && d6 <= 0 ) return (p - (a + ac * (d2 / (d2 - d6)))).Length();
		float va = d3 * d6 - d5 * d4;
		if ( va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0 ) return (p - (b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6))))).Length();
		float denom = 1f / (va + vb + vc);
		return (p - (a + ab * (vb * denom) + ac * (vc * denom))).Length();
	}
}

static class GroupCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		int groups = 0, failed = 0, placements = 0, flagged = 0, negDet = 0, negScale = 0;
		var tops = new Dictionary<string, int>();
		var childClasses = new Dictionary<string, int>();
		var flaggedClasses = new Dictionary<string, int>();
		var w0 = new Dictionary<uint, int>();
		var w0Flagged = new Dictionary<uint, int>();
		var flagValues = new Dictionary<ushort, int>();
		var examples = new List<string>();
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == 0x91043F65 && r.Name.EndsWith( "staticmodelgroup_physics_win32" ) ) )
		{
			HavokPhysicsData h;
			try { h = HavokPhysicsData.Read( fs.Read( r ) ); groups++; }
			catch ( Exception ex ) { failed++; Console.WriteLine( $"  {r.Name}: {ex.Message}" ); continue; }
			foreach ( var top in h.TopLevelShapes )
			{
				tops[top?.ClassName ?? "(null)"] = tops.GetValueOrDefault( top?.ClassName ?? "(null)" ) + 1;
				if ( top is not HkStaticCompound c ) continue;
				foreach ( var inst in c.Instances )
				{
					placements++;
					var shape = inst.Shape as HkShape;
					var cls = inst.Shape?.ClassName ?? "(null)";
					childClasses[cls] = childClasses.GetValueOrDefault( cls ) + 1;
					w0[inst.W0] = w0.GetValueOrDefault( inst.W0 ) + 1;
					if ( shape != null ) flagValues[shape.Flags] = flagValues.GetValueOrDefault( shape.Flags ) + 1;
					if ( inst.Determinant < 0 ) negDet++;
					if ( inst.Scale.X < 0 || inst.Scale.Y < 0 || inst.Scale.Z < 0 ) negScale++;
					if ( shape != null && ((shape.Flags >> 8) & 0x10) != 0 )
					{
						flagged++;
						flaggedClasses[cls] = flaggedClasses.GetValueOrDefault( cls ) + 1;
						w0Flagged[inst.W0] = w0Flagged.GetValueOrDefault( inst.W0 ) + 1;
						if ( examples.Count < 5 ) examples.Add( $"{r.Name}: {cls} flags 0x{shape.Flags:X4} det {inst.Determinant:F2} scale {inst.Scale}" );
					}
				}
			}
		}
		Console.WriteLine( $"group assets {groups} (failed {failed}); top-level: " + string.Join( ", ", tops.Select( t => $"{t.Key} x{t.Value}" ) ) );
		Console.WriteLine( $"placements {placements}; Frosty mirror flag set on {flagged}; negative determinant {negDet}; negative scale {negScale}" );
		Console.WriteLine( "  placement shape classes: " + string.Join( ", ", childClasses.OrderByDescending( k => k.Value ).Select( k => $"{k.Key} x{k.Value}" ) ) );
		Console.WriteLine( "  flagged shape classes: " + string.Join( ", ", flaggedClasses.OrderByDescending( k => k.Value ).Select( k => $"{k.Key} x{k.Value}" ) ) );
		Console.WriteLine( "  shape Flags: " + string.Join( ", ", flagValues.OrderByDescending( k => k.Value ).Take( 8 ).Select( k => $"0x{k.Key:X4} x{k.Value}" ) ) );
		Console.WriteLine( "  W0 (all): " + string.Join( ", ", w0.OrderByDescending( k => k.Value ).Take( 8 ).Select( k => $"0x{k.Key:X8} x{k.Value}" ) ) );
		Console.WriteLine( "  W0 (flagged): " + string.Join( ", ", w0Flagged.OrderByDescending( k => k.Value ).Take( 8 ).Select( k => $"0x{k.Key:X8} x{k.Value}" ) ) );
		foreach ( var e in examples ) Console.WriteLine( "  " + e );
	}
}

static class BlueprintCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		var sw = System.Diagnostics.Stopwatch.StartNew();
		fs.BuildGuidIndex();
		int unknownRoot = fs.EbxRootType.Values.Count( v => v == null );
		var blueprints = fs.EbxRootType.Where( k => k.Value == "ObjectBlueprint" ).Select( k => k.Key ).ToList();
		Console.WriteLine( $"guid+root index {sw.ElapsedMilliseconds} ms; root type unknown for {unknownRoot}; ObjectBlueprint {blueprints.Count}" );

		int withMesh = 0, withPhysics = 0, buildFail = 0, noHulls = 0, totalHulls = 0, inflated = 0, oversized = 0, measured = 0;
		var motion = new Dictionary<string, int>();
		var unsupported = new Dictionary<string, int>();
		var meshMissing = 0;
		var bad = new List<string>();
		var ratios = new List<float>();
		var havokCache = new Dictionary<string, HavokPhysicsData>();
		sw.Restart();
		foreach ( var bp in blueprints )
		{
			var info = Blueprints.Resolve( fs, bp );
			if ( info == null ) continue;
			withMesh++;
			if ( !fs.Res.ContainsKey( info.MeshName ) ) meshMissing++;
			if ( info.HavokAsset == null ) continue;
			withPhysics++;
			motion[info.MotionType ?? "(none)"] = motion.GetValueOrDefault( info.MotionType ?? "(none)" ) + 1;
			try
			{
				if ( !havokCache.TryGetValue( info.HavokAsset, out var h ) ) havokCache[info.HavokAsset] = h = Blueprints.ReadHavok( fs, info.HavokAsset );
				if ( h == null || info.CollisionRootShapeIndex >= h.TopLevelShapes.Count ) { buildFail++; continue; }
				var r = CollisionBuilder.Build( h.TopLevelShapes[info.CollisionRootShapeIndex] );
				foreach ( var u in r.Unsupported ) unsupported[u.Key] = unsupported.GetValueOrDefault( u.Key ) + u.Value;
				if ( r.Hulls.Count == 0 ) { noHulls++; continue; }
				totalHulls += r.Hulls.Count; inflated += r.Inflated;

				// collision bounds vs mesh bounds: a giant chunk shows as collision far larger than the mesh
				if ( fs.Res.TryGetValue( info.MeshName, out var mres ) )
				{
					var ms = MeshSet.Read( fs.Read( mres ), mres.ResMeta );
					var mExt = ms.BoundsMax - ms.BoundsMin;
					var lo = new Vector3( float.MaxValue ); var hi = new Vector3( float.MinValue );
					foreach ( var hull in r.Hulls ) foreach ( var p in hull.Points ) { lo = Vector3.Min( lo, p ); hi = Vector3.Max( hi, p ); }
					var cExt = hi - lo;
					float ratio = MathF.Max( cExt.X / MathF.Max( mExt.X, 0.05f ), MathF.Max( cExt.Y / MathF.Max( mExt.Y, 0.05f ), cExt.Z / MathF.Max( mExt.Z, 0.05f ) ) );
					measured++; ratios.Add( ratio );
					if ( ratio > 1.5f ) { oversized++; if ( bad.Count < 8 ) bad.Add( $"{bp}: collision {cExt.X:F2}x{cExt.Y:F2}x{cExt.Z:F2} vs mesh {mExt.X:F2}x{mExt.Y:F2}x{mExt.Z:F2}" ); }
				}
			}
			catch ( Exception ex ) { buildFail++; if ( bad.Count < 8 ) bad.Add( $"{bp}: {ex.GetType().Name} {ex.Message}" ); }
		}
		ratios.Sort();
		Console.WriteLine( $"resolved in {sw.ElapsedMilliseconds} ms: {withMesh} place a mesh ({meshMissing} mesh res missing), {withPhysics} have physics" );
		Console.WriteLine( "  motion: " + string.Join( ", ", motion.OrderByDescending( m => m.Value ).Select( m => $"{m.Key} x{m.Value}" ) ) );
		Console.WriteLine( $"  collision: {totalHulls} hulls ({inflated} grown by convex radius); {noHulls} blueprints got no hulls; {buildFail} failed" );
		Console.WriteLine( "  shapes not turned into hulls: " + string.Join( ", ", unsupported.OrderByDescending( u => u.Value ).Select( u => $"{u.Key} x{u.Value}" ) ) );
		if ( ratios.Count > 0 ) Console.WriteLine( $"  collision/mesh extent ratio: median {ratios[ratios.Count / 2]:F2}, p99 {ratios[(int)(ratios.Count * 0.99)]:F2}; >1.5x on {oversized} of {measured}" );
		foreach ( var b in bad ) Console.WriteLine( "  " + b );
	}
}

static class LevelCensus
{
	public static void Run( FrostbiteFileSystem fs, string level )
	{
		var sw = System.Diagnostics.Stopwatch.StartNew();
		fs.BuildGuidIndex();
		long tIndex = sw.ElapsedMilliseconds; sw.Restart();
		var worlds = Levels.SubWorlds( fs, level );
		long tWalk = sw.ElapsedMilliseconds; sw.Restart();
		int total = 0, havok = 0, ebx = 0, mirrored = 0, noMesh = 0, noBlueprint = 0, varied = 0, layers = 0, warnWorlds = 0;
		var meshes = new HashSet<string>(); var blueprints = new HashSet<string>();
		var warnings = new List<string>();
		var lo = new Vector3( float.MaxValue ); var hi = new Vector3( float.MinValue );
		foreach ( var (name, t) in worlds )
		{
			var w = Levels.ReadSubWorld( fs, name, t );
			layers += w.LayerCount;
			if ( w.Warnings.Count > 0 ) { warnWorlds++; if ( warnings.Count < 8 ) warnings.Add( $"{name}: {string.Join( "; ", w.Warnings.Take( 2 ) )}" ); }
			foreach ( var p in w.Placements )
			{
				total++;
				if ( p.FromHavok ) havok++; else ebx++;
				if ( p.Mirrored ) mirrored++;
				if ( p.Variation != 0 ) varied++;
				if ( p.Mesh == null ) noMesh++; else meshes.Add( p.Mesh );
				if ( p.Blueprint == null ) noBlueprint++; else blueprints.Add( p.Blueprint );
				var pos = p.Transform.Translation; lo = Vector3.Min( lo, pos ); hi = Vector3.Max( hi, pos );
			}
		}
		Console.WriteLine( $"guid index {tIndex} ms, walk {tWalk} ms, read {sw.ElapsedMilliseconds} ms" );
		Console.WriteLine( $"{worlds.Count} sub-worlds ({layers} layer references not read yet); {warnWorlds} with warnings" );
		Console.WriteLine( $"placements {total}: havok {havok}, ebx {ebx}; mirrored {mirrored}; with variation {varied}" );
		Console.WriteLine( $"distinct meshes {meshes.Count}, blueprints {blueprints.Count}; no mesh {noMesh}, no blueprint {noBlueprint}" );
		Console.WriteLine( $"blueprint types: " + string.Join( ", ", blueprints.GroupBy( b => fs.EbxRootType.GetValueOrDefault( b ) ?? "?" ).Select( g => $"{g.Key} x{g.Count()}" ) ) );
		Console.WriteLine( $"extent: {lo} .. {hi}" );
		foreach ( var w in warnings ) Console.WriteLine( "  " + w );
	}
}

static class ZoneCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		var sw = System.Diagnostics.Stopwatch.StartNew();
		fs.BuildGuidIndex();
		var streamers = ZoneStreamer.FindAll( fs );
		Console.WriteLine( $"{streamers.Count} zone streamers in {sw.ElapsedMilliseconds} ms" );
		int grand = 0, worlds = 0, mirrored = 0, missing = 0, havok = 0;
		var meshes = new HashSet<string>();
		sw.Restart();
		foreach ( var z in streamers )
		{
			int withBundle = z.Zones.Count( x => x.Bundle != null ), withPoly = z.Zones.Count( x => x.Edges.Length >= 3 );
			int placements = 0, maxZone = 0;
			foreach ( var bundle in z.Zones.Where( x => x.Bundle != null ).Select( x => x.Bundle ).Concat( z.RegionBundles ) )
			{
				if ( !fs.Ebx.ContainsKey( bundle ) ) { missing++; continue; }
				var w = Levels.ReadSubWorld( fs, bundle, z.Transform );
				worlds++; placements += w.Placements.Count; maxZone = Math.Max( maxZone, w.Placements.Count );
				foreach ( var p in w.Placements ) { if ( p.Mirrored ) mirrored++; if ( p.FromHavok ) havok++; meshes.Add( p.Mesh ); }
			}
			grand += placements;
			Console.WriteLine( $"  {z.SubLevelPath}: {z.Zones.Count} zones ({withBundle} with bundle, {withPoly} with polygon), {z.RegionBundles.Count} regions; {placements} placements, largest zone {maxZone}" );
		}
		Console.WriteLine( $"total: {worlds} worlds, {grand} placements ({havok} from Havok), {meshes.Count} distinct meshes, {mirrored} mirrored, {missing} bundles missing; read in {sw.ElapsedMilliseconds} ms" );
		// locate sanity: the centroid of each building zone's own placements should land in that zone (memory: 72/74)
		var b = streamers.FirstOrDefault( s => s.SubLevelPath.Contains( "Buildings" ) );
		if ( b != null )
		{
			int tested = 0, hit = 0, own = 0; var bad = new List<string>();
			foreach ( var zone in b.Zones.Where( x => x.Bundle != null && fs.Ebx.ContainsKey( x.Bundle ) ) )
			{
				var w = Levels.ReadSubWorld( fs, zone.Bundle, b.Transform );
				if ( w.Placements.Count == 0 ) continue;
				var c = Vector3.Zero; foreach ( var p in w.Placements ) c += p.Transform.Translation; c /= w.Placements.Count;
				tested++; if ( b.Locate( c )?.Index == zone.Index ) hit++; if ( ZoneStreamer.Contains( zone.Edges, new Vector2( c.X, c.Z ) ) ) own++; else if ( bad.Count < 4 ) bad.Add( $"zone {zone.Index} edges[{zone.Edges.Length}] aabb ({zone.AabbMin.X:F0},{zone.AabbMin.Y:F0})-({zone.AabbMax.X:F0},{zone.AabbMax.Y:F0}) centroid ({c.X:F0},{c.Z:F0})" );
			}
			Console.WriteLine( $"buildings: zone centroid locates to its own zone in {hit} of {tested}" );
			Console.WriteLine( $"buildings: centroid inside its own polygon in {own} of {tested}" );
			foreach ( var x in bad ) Console.WriteLine( "  " + x );
		}
	}
}

static class SpawnCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var streamers = ZoneStreamer.FindAll( fs );
		var start = fs.ReadEbx( "levels/sp/sp_maincity/sp_maincity/pamstartpointsinfo" ).Root.List( "StartPointTransformations" ).Cast<EbxObject>().First();
		var at = Transforms.LinearTransform( start.Get<EbxObject>( "Transformation" ) ).Translation;
		Console.WriteLine( $"start {start.Get<string>( "StartPointName" )} at {at}" );
		var bundles = new HashSet<string>();
		foreach ( var s in streamers )
		{
			var z = s.Locate( at );
			Console.WriteLine( $"  {s.SubLevelPath}: zone {z?.Index} ({z?.Bundle}), {z?.Neighbours.Length} neighbours, {s.RegionBundles.Count} regions" );
			foreach ( var r in s.RegionBundles ) bundles.Add( r );
			if ( z == null ) continue;
			if ( z.Bundle != null ) bundles.Add( z.Bundle );
			foreach ( var n in z.Neighbours ) if ( s.Zones[n].Bundle is { } b ) bundles.Add( b );
		}
		int placements = 0, regionPlacements = 0; var models = new HashSet<string>();
		foreach ( var b in bundles )
		{
			if ( !fs.Ebx.ContainsKey( b ) ) continue;
			var w = Levels.ReadSubWorld( fs, b, System.Numerics.Matrix4x4.Identity );
			placements += w.Placements.Count;
			if ( streamers.Any( s => s.RegionBundles.Contains( b ) ) ) regionPlacements += w.Placements.Count;
			foreach ( var p in w.Placements ) models.Add( p.Blueprint ?? p.Mesh );
		}
		Console.WriteLine( $"{bundles.Count} bundles around the spawn: {placements} placements ({regionPlacements} from always-loaded regions), {models.Count} unique models" );
		// time building a sample of those models' render data, as the mount would
		var sw = System.Diagnostics.Stopwatch.StartNew(); int built = 0;
		foreach ( var m in models.Take( 100 ) )
		{
			var info = Blueprints.Resolve( fs, m );
			var mesh = info?.MeshName ?? m;
			if ( !fs.Res.TryGetValue( mesh, out var r ) ) continue;
			var ms = MeshSet.Read( fs.Read( r ), r.ResMeta ); var lod = ms.Lods[0];
			var buf = lod.ChunkId == Guid.Empty ? lod.InlineData : fs.Read( fs.Chunks[lod.ChunkId] );
			foreach ( var s in lod.Sections.Where( lod.IsRenderable ) ) MeshGeometry.Decode( lod, s, buf );
			built++;
		}
		Console.WriteLine( $"decode cost: {built} models in {sw.ElapsedMilliseconds} ms (excluding textures and GPU upload)" );
	}
}

static class LayerCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var worlds = new List<string>();
		foreach ( var z in ZoneStreamer.FindAll( fs ) ) { worlds.AddRange( z.Zones.Where( x => x.Bundle != null ).Select( x => x.Bundle ) ); worlds.AddRange( z.RegionBundles ); }
		worlds.Add( "levels/sp/sp_maincity/backdrops/backdrops" );
		worlds.Add( "levels/sp/sp_maincity/sp_maincity" );
		var types = new Dictionary<string, int>();
		var prefabInner = new Dictionary<string, int>();
		var objectBlueprintKinds = new Dictionary<string, int>();
		int layers = 0, disabledLayers = 0, excludedRefs = 0;
		var prefabCache = new Dictionary<string, EbxPartition>();
		foreach ( var wname in worlds.Distinct() )
		{
			var w = fs.ReadEbx( wname ); if ( w == null ) continue;
			foreach ( var o in w.Objects.Where( o => o.Type == "WorldPartReferenceObjectData" ) )
			{
				if ( o["Blueprint"] is not EbxPointer { Kind: EbxPointerKind.External } bp || !fs.EbxByGuid.TryGetValue( bp.FileGuid, out var lname ) ) continue;
				var layer = fs.ReadEbx( lname ); if ( layer?.Root == null ) continue;
				layers++; if ( !layer.Root.Get<bool>( "Enabled", true ) ) disabledLayers++;
				foreach ( var ptr in layer.Root.List( "Objects" ) )
				{
					var obj = layer.Resolve( ptr ); if ( obj == null ) continue;
					types[obj.Type] = types.GetValueOrDefault( obj.Type ) + 1;
					if ( obj.Get<bool>( "Excluded" ) ) excludedRefs++;
					if ( obj.Type == "ObjectReferenceObjectData" && obj["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } ob && fs.EbxByGuid.TryGetValue( ob.FileGuid, out var obn ) )
					{
						var k = fs.EbxRootType.GetValueOrDefault( obn ) ?? "?";
						objectBlueprintKinds[k] = objectBlueprintKinds.GetValueOrDefault( k ) + 1;
					}
					if ( obj.Type == "SpatialPrefabReferenceObjectData" && obj["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } pb && fs.EbxByGuid.TryGetValue( pb.FileGuid, out var pbn ) )
					{
						if ( !prefabCache.TryGetValue( pbn, out var pp ) ) prefabCache[pbn] = pp = fs.ReadEbx( pbn );
						foreach ( var ip in pp?.Root?.List( "Objects" ) ?? new List<object>() )
							if ( pp.Resolve( ip ) is { } io ) prefabInner[io.Type] = prefabInner.GetValueOrDefault( io.Type ) + 1;
					}
				}
			}
		}
		Console.WriteLine( $"{layers} layers ({disabledLayers} disabled) under {worlds.Distinct().Count()} loadable worlds; {excludedRefs} objects marked Excluded" );
		Console.WriteLine( "layer objects:" );
		foreach ( var t in types.OrderByDescending( t => t.Value ).Take( 30 ) ) Console.WriteLine( $"  {t.Value,6} {t.Key}" );
		Console.WriteLine( "ObjectReferenceObjectData blueprint kinds: " + string.Join( ", ", objectBlueprintKinds.OrderByDescending( k => k.Value ).Select( k => $"{k.Key} x{k.Value}" ) ) );
		Console.WriteLine( $"inside the {prefabCache.Count} distinct prefabs (one level down, per reference):" );
		foreach ( var t in prefabInner.OrderByDescending( t => t.Value ).Take( 15 ) ) Console.WriteLine( $"  {t.Value,6} {t.Key}" );
	}
}

static class LayerPlacementCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var worlds = new List<string>();
		foreach ( var z in ZoneStreamer.FindAll( fs ) ) { worlds.AddRange( z.Zones.Where( x => x.Bundle != null ).Select( x => x.Bundle ) ); worlds.AddRange( z.RegionBundles ); }
		worlds.Add( "levels/sp/sp_maincity/backdrops/backdrops" );
		worlds.Add( "levels/sp/sp_maincity/sp_maincity" );
		var sw = System.Diagnostics.Stopwatch.StartNew();
		var stats = new Levels.LayerStats();
		int total = 0, noMesh = 0, innerNonIdentity = 0, mirrored = 0, largest = 0;
		string largestWorld = null;
		var blueprints = new HashSet<string>();
		var info = new Dictionary<string, BlueprintInfo>();
		foreach ( var w in worlds.Distinct() )
		{
			var ps = Levels.ReadLayers( fs, w, System.Numerics.Matrix4x4.Identity, stats );
			total += ps.Count;
			if ( ps.Count > largest ) { largest = ps.Count; largestWorld = w; }
			foreach ( var p in ps )
			{
				blueprints.Add( p.Blueprint );
				if ( p.Mirrored ) mirrored++;
			}
		}
		long tRead = sw.ElapsedMilliseconds;
		foreach ( var b in blueprints )
		{
			var i = Blueprints.Resolve( fs, b );
			if ( i == null ) { noMesh++; continue; }
			// the blueprint's own inner transform (StaticModelEntityData.Transform): identity everywhere?
			var e = fs.ReadEbx( b ); var ent = e.Resolve( e.Root["Object"] );
			if ( !Transforms.LinearTransform( ent?.Get<EbxObject>( "Transform" ) ).IsIdentity ) innerNonIdentity++;
		}
		Console.WriteLine( $"{worlds.Distinct().Count()} worlds, {stats.Layers} layers: {total} placements of {blueprints.Count} blueprints in {tRead} ms (largest world {largestWorld}: {largest})" );
		Console.WriteLine( $"  references walked {stats.Objects}, prefabs entered {stats.Prefabs}, max depth {stats.MaxDepth}, excluded {stats.Excluded}, cycles {stats.Cycles}, depth-capped {stats.DepthCapped}, mirrored {mirrored}" );
		Console.WriteLine( $"  blueprints placing no mesh {noMesh}; blueprints with a non-identity inner transform {innerNonIdentity}" );
		Console.WriteLine( "  skipped: " + string.Join( ", ", stats.Skipped.OrderByDescending( s => s.Value ).Take( 12 ).Select( s => $"{s.Key} x{s.Value}" ) ) );
	}
}

static class Wiring
{
	static readonly string[] Names = "Time,Value,Out,In,On,Off,Enabled,Enable,Disable,IntensityMultiplier,Intensity,GroupID,Channel,FadeInDuration,FadeOutDuration,Result,A,B,X,Y,Z,W,Color,Scale,Visibility,Blend,BlendValue,Priority,Weight,Factor,Output,Input,Float,Bool,Int,Vec,Vec3,Vec4,Trigger,Start,Stop,Reset,OnEvent,OffEvent,TurnOn,TurnOff,SetTime,TimeToSet,TimeScaleMultiplier,CurrentTime,TimeOfDay,Hour,Day,Night,Sun,Moon,Progress,Normalized,Alpha,Fade,FadeValue,Active,Visible,ExternalTime,Duration,Position,Rotation,Direction,SunDirection,MoonDirection,OutdoorLightScale,SunAngularRadius,SunAzimuthOffset,SunIntensity,MoonIntensity,Sky,SkyColor,Exposure,EmissiveScale,EmissiveIntensity,LightScale,Curve,Track,Evaluate,Play,Pause,Bool1,Bool2,Float1,Float2".Split( ',' );
	static Dictionary<int, string> Table()
	{
		var t = new Dictionary<int, string>();
		foreach ( var n in Names ) { int h = 5381; foreach ( var c in n ) h = (h * 33) ^ (byte)c; t.TryAdd( h, n ); }
		return t;
	}

	public static void Run( FrostbiteFileSystem fs, string asset )
	{
		fs.BuildGuidIndex();
		var names = Table();
		string F( int id ) => names.TryGetValue( id, out var n ) ? n : id.ToString();
		var p = fs.ReadEbx( asset );
		string D( object ptr )
		{
			if ( ptr is EbxPointer { Kind: EbxPointerKind.Internal } ip )
			{
				var o = p.Objects[ip.Index];
				var extra = o.Type switch
				{
					"TimeOfDaySwitchEntityData" => $"[{o.Get<float>( "On" ) / 3600:F2}h-{o.Get<float>( "Off" ) / 3600:F2}h fade {o.Get<float>( "FadeInDuration" ) / 60:F0}/{o.Get<float>( "FadeOutDuration" ) / 60:F0}min]",
					"TimeOfDayBatchSwitchEntityData" => $"[{o.Get<float>( "On" ) / 3600:F2}h-{o.Get<float>( "Off" ) / 3600:F2}h ch{Convert.ToInt64( o["Channel"] )}]",
					"BatchGroupEntityData" => $"[group {Convert.ToInt64( o["GroupID"] )}]",
					_ when o["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } bp && fs.EbxByGuid.TryGetValue( bp.FileGuid, out var bpn ) => $"[{bpn[(bpn.LastIndexOf( '/' ) + 1)..]}]",
					_ => ""
				};
				return $"{o.Type.Replace( "EntityData", "" )}#{ip.Index}{extra}";
			}
			return ptr?.ToString() ?? "null";
		}
		foreach ( var (kind, list) in new[] { ("prop", "PropertyConnections"), ("event", "EventConnections"), ("link", "LinkConnections") } )
			foreach ( EbxObject c in p.Root.List( list ) )
			{
				var line = kind == "event"
					? $"{kind}: {D( c.Get<EbxObject>( "Source" )?["Value"] ?? c["Source"] )} -> {D( c.Get<EbxObject>( "Target" )?["Value"] ?? c["Target"] )}"
					: $"{kind}: {D( c["Source"] )}.{F( c.Get<int>( "SourceFieldId" ) )} -> {D( c["Target"] )}.{F( c.Get<int>( "TargetFieldId" ) )}";
				if ( Environment.GetEnvironmentVariable( "WIREGREP" ) is { } g ? line.Contains( g ) : (line.Contains( "Switch" ) || line.Contains( "BatchGroup" ) || line.Contains( "Clock" ) || line.Contains( "Manager" )) ) Console.WriteLine( line );
			}
	}
}

static class LightCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var worlds = new List<string>();
		foreach ( var z in ZoneStreamer.FindAll( fs ) ) { worlds.AddRange( z.Zones.Where( x => x.Bundle != null ).Select( x => x.Bundle ) ); worlds.AddRange( z.RegionBundles ); }
		worlds.Add( "levels/sp/sp_maincity/backdrops/backdrops" ); worlds.Add( "levels/sp/sp_maincity/sp_maincity" );
		var byGroup = new SortedDictionary<long, int[]>(); // [sphere, spot, rect, radiosityOnly]
		var listeners = new SortedDictionary<long, int>();
		var units = new Dictionary<string, int>();
		int lights = 0;
		var cache = new Dictionary<string, EbxPartition>();
		void Walk( string prefab, int depth )
		{
			if ( depth > 16 ) return;
			if ( !cache.TryGetValue( prefab, out var p ) ) cache[prefab] = p = fs.ReadEbx( prefab );
			foreach ( var ptr in p?.Root?.List( "Objects" ) ?? new List<object>() )
			{
				var o = p.Resolve( ptr ); if ( o == null ) continue;
				if ( o.Type is "PbrSphereLightEntityData" or "PbrSpotLightEntityData" or "PbrRectangularLightEntityData" )
				{
					lights++;
					long g = o["GroupID"] is { } gv ? Convert.ToInt64( gv ) : -1;
					if ( !byGroup.TryGetValue( g, out var row ) ) byGroup[g] = row = new int[4];
					row[o.Type.Contains( "Sphere" ) ? 0 : o.Type.Contains( "Spot" ) ? 1 : 2]++;
					if ( !o.Get<bool>( "AffectDiffuse" ) && !o.Get<bool>( "AffectSpecular" ) ) row[3]++;
					var u = o.Get<EbxEnum>( "LightUnit" ).Name ?? "?"; units[u] = units.GetValueOrDefault( u ) + 1;
				}
				if ( o.Type == "BatchGroupListenerEntityData" ) { long g = o["GroupID"] is { } gv ? Convert.ToInt64( gv ) : -1; listeners[g] = listeners.GetValueOrDefault( g ) + 1; }
				if ( (o.Type is "SpatialPrefabReferenceObjectData" or "ObjectReferenceObjectData") && o["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } b
					&& fs.EbxByGuid.TryGetValue( b.FileGuid, out var bn ) && fs.EbxRootType.GetValueOrDefault( bn ) == "SpatialPrefabBlueprint" )
					Walk( bn, depth + 1 );
			}
		}
		foreach ( var w in worlds.Distinct() )
		{
			var wp = fs.ReadEbx( w ); if ( wp == null ) continue;
			foreach ( var o in wp.Objects.Where( o => o.Type == "WorldPartReferenceObjectData" ) )
				if ( o["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } b && fs.EbxByGuid.TryGetValue( b.FileGuid, out var ln ) ) Walk( ln, 0 );
		}
		Console.WriteLine( $"{lights} lights (placements, incl. inside prefabs); units: " + string.Join( ", ", units.Select( u => $"{u.Key} x{u.Value}" ) ) );
		Console.WriteLine( "GroupID: sphere/spot/rect, radiosity-only" );
		foreach ( var (g, r) in byGroup ) Console.WriteLine( $"  {g,4}: {r[0],5} {r[1],5} {r[2],5}   {r[3],5}" );
		Console.WriteLine( "BatchGroupListener GroupIDs (prefab definitions, not placements): " + string.Join( ", ", listeners.Select( l => $"{l.Key} x{l.Value}" ) ) );
	}
}

static class TodCheck
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" );
		Console.WriteLine( $"{tod.Asset}: day {tod.FullDayDuration} s, start {tod.DefaultTime / 3600} h, {tod.Groups.Count} scheduled groups, plane normal {tod.RotationPlaneNormal}, sun {tod.SunIntensity}, moon {tod.MoonIntensity} @ {tod.MoonAngularOffset}" );
		Console.WriteLine( "hour  rate  realmin/h  outdoor  sunElev  moonElev  g1   g2   g12  g51  g54" );
		double real = 0;
		for ( int h = 0; h < 24; h++ )
		{
			float s = h * 3600;
			float el( System.Numerics.Vector3 d ) => MathF.Asin( d.Y ) * 180 / MathF.PI;
			// real minutes this game hour takes
			double m = 0; for ( int k = 0; k < 60; k++ ) m += 60.0 / tod.Rate( s + k * 60 ) / 60; real += m;
			Console.WriteLine( $"{h,4}  {tod.ProgressionRate.Evaluate( h ),4:F2}  {m,9:F2}  {tod.OutdoorLightScale.Evaluate( h ),7:F2}  {el( tod.SunDirection( s ) ),7:F1}  {el( tod.MoonDirection( s ) ),8:F1}  {tod.GroupMultiplier( 1, s ):F1}  {tod.GroupMultiplier( 2, s ):F1}  {tod.GroupMultiplier( 12, s ):F1}  {tod.GroupMultiplier( 51, s ):F1}  {tod.GroupMultiplier( 54, s ):F1}" );
		}
		Console.WriteLine( $"a full day takes {real:F1} real minutes" );
		var lights = new List<LightPlacement>();
		Levels.ReadLayers( fs, "levels/sp/sp_maincity/centralcitybuildings_zs_zs_8", System.Numerics.Matrix4x4.Identity, null, lights );
		Console.WriteLine( $"zone 8 layers: {lights.Count} lights; " + string.Join( ", ", lights.GroupBy( l => l.Kind ).Select( g => $"{g.Key} x{g.Count()}" ) ) + $"; radiosity-only {lights.Count( l => l.RadiosityOnly )}; shadowed {lights.Count( l => l.CastShadows )}; groups " + string.Join( ",", lights.Select( l => l.Group ).Distinct().Order() ) );
	}
}

static class VeTable
{
	public static void Run( FrostbiteFileSystem fs, string component, string[] fields )
	{
		fs.BuildGuidIndex();
		string F( object v ) => v switch
		{
			EbxObject o when o.Type is "Vec3" or "Vec4" => "(" + string.Join( " ", o.Fields.Values.Select( x => Convert.ToSingle( x ).ToString( "G4" ) ) ) + ")",
			EbxPointer p => p.Kind == EbxPointerKind.External && fs.EbxByGuid.TryGetValue( p.FileGuid, out var n ) ? n[(n.LastIndexOf( '/' ) + 1)..] : p.Kind.ToString(),
			EbxEnum e => e.Name?.Split( '_' ).Last() ?? e.Value.ToString(),
			float f => f.ToString( "G4" ),
			null => "-",
			_ => v.ToString()
		};
		foreach ( var name in fs.Ebx.Keys.Where( k => k.Contains( "visualenvironments/timeofday/ve_tod_" ) && char.IsDigit( k[^1] ) ).Order() )
		{
			var c = fs.ReadEbx( name ).Objects.FirstOrDefault( o => o.Type == component );
			if ( c == null ) continue;
			var overrides = c.List( "PropertyOverrides" ).Select( x => x as string ).ToHashSet();
			Console.WriteLine( name[(name.LastIndexOf( '_' ) + 1)..] + ": " + string.Join( "  ", fields.Select( f => $"{f}={(overrides.Contains( f ) ? "*" : "")}{F( c[f] )}" ) ) );
		}
	}
}

static class SkyCheck
{
	public static readonly string[] Fields = { "RayleighScatteringCoefficient", "MieScatteringCoefficient", "MieG", "ScaleHeightRayleigh", "ScaleHeightMie", "RayleighExtinctionCoefficientRelation", "MieExtinctionCoefficientRelation", "OzonePercentage", "LuminanceScale", "SunSize", "EarthRadius", "AtmosphereRadius" };
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" );
		var blend = VisualEnvironmentBlend.Read( fs, tod.Asset );
		Console.WriteLine( $"{blend.Keyframes.Count} keyframes: " + string.Join( ", ", blend.Keyframes.Select( k => k.Name[(k.Name.LastIndexOf( '_' ) + 1)..] ) ) );
		Console.WriteLine( "hour  total  " + string.Join( " ", blend.Keyframes.Select( k => k.Name[^4..] ) ) );
		for ( float h = 0; h < 24; h += 1.5f )
		{
			var w = blend.Weights( h );
			Console.WriteLine( $"{h,5:F1} {w.Sum(),5:F2}  " + string.Join( " ", w.Select( x => $"{x,4:F2}" ) ) );
		}
		foreach ( var h in new[] { 0f, 6f, 12f, 18f } )
		{
			var v = blend.Evaluate( "SkyComponentData", h, Fields );
			Console.WriteLine( $"{h,4}h: " + string.Join( "  ", v.Select( kv => $"{kv.Key[..Math.Min( 12, kv.Key.Length )]}={(kv.Value == null ? "-" : string.Join( "/", kv.Value.Select( x => x.ToString( "G3" ) ) ))}" ) ) );
		}
	}
}

static class SkyColour
{
	static Vector2 RaySphere( Vector3 o, Vector3 d, float r ) { float b = Vector3.Dot( d, o ), c = Vector3.Dot( o, o ) - r * r, disc = b * b - c; if ( disc < 0 ) return new( 1e9f, -1e9f ); float s = MathF.Sqrt( disc ); return new( -b - s, -b + s ); }
	static float Dens( float h, float H ) => MathF.Exp( MathF.Min( -h / H, 60 ) );
	static float Oz( float h ) => MathF.Max( 0, 1 - MathF.Abs( h - 25000 ) / 15000 );

	// line-for-line the shader's Atmosphere(), in doubles-free float maths like the GPU
	static Vector3 Atmosphere( Vector3 view, Vector3 origin, Vector3 light, Dictionary<string, float[]> v )
	{
		var ray = new Vector3( v["RayleighScatteringCoefficient"][0], v["RayleighScatteringCoefficient"][1], v["RayleighScatteringCoefficient"][2] );
		float mie = v["MieScatteringCoefficient"][0], g = v["MieG"][0], HR = v["ScaleHeightRayleigh"][0] * 1000, HM = v["ScaleHeightMie"][0] * 1000;
		float Rp = v["EarthRadius"][0] * 1e6f, Ra = v["AtmosphereRadius"][0] * 1e6f;
		var rExt = ray * v["RayleighExtinctionCoefficientRelation"][0]; float mExt = mie * v["MieExtinctionCoefficientRelation"][0];
		var oExt = new Vector3( 0.345f, 1, 0.045f ) * v["OzonePercentage"][0];
		var hit = RaySphere( origin, view, Ra ); if ( hit.X > hit.Y ) return Vector3.Zero; hit.X = MathF.Max( hit.X, 0 );
		var gr = RaySphere( origin, view, Rp ); if ( gr.X > 0 ) hit.Y = MathF.Min( hit.Y, gr.X );
		float step = (hit.Y - hit.X) / 16, odR = 0, odM = 0, odO = 0; var sR = Vector3.Zero; var sM = Vector3.Zero;
		float mu = Vector3.Dot( view, light );
		float pR = 3 / (16 * MathF.PI) * (1 + mu * mu);
		float pM = 3 / (8 * MathF.PI) * ((1 - g * g) * (1 + mu * mu)) / ((2 + g * g) * MathF.Pow( MathF.Max( 1 + g * g - 2 * g * mu, 1e-4f ), 1.5f ));
		for ( int i = 0; i < 16; i++ )
		{
			var p = origin + view * (hit.X + step * (i + 0.5f)); float h = p.Length() - Rp;
			float dR = Dens( h, HR ) * step, dM = Dens( h, HM ) * step; odR += dR; odM += dM; odO += Oz( h ) * step;
			var lh = RaySphere( p, light, Ra ); float ls = MathF.Max( lh.Y, 0 ) / 4, lR = 0, lM = 0, lO = 0;
			for ( int j = 0; j < 4; j++ ) { var q = p + light * (ls * (j + 0.5f)); float hq = q.Length() - Rp; lR += Dens( hq, HR ) * ls; lM += Dens( hq, HM ) * ls; lO += Oz( hq ) * ls; }
			var T = new Vector3( MathF.Exp( -(rExt.X * (odR + lR) + mExt * (odM + lM) + oExt.X * (odO + lO)) ), MathF.Exp( -(rExt.Y * (odR + lR) + mExt * (odM + lM) + oExt.Y * (odO + lO)) ), MathF.Exp( -(rExt.Z * (odR + lR) + mExt * (odM + lM) + oExt.Z * (odO + lO)) ) );
			sR += dR * T; sM += dM * T;
		}
		return pR * ray * sR + pM * mie * sM;
	}

	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" );
		var blend = VisualEnvironmentBlend.Read( fs, tod.Asset );
		string C( Vector3 c ) => $"({c.X:F2} {c.Y:F2} {c.Z:F2})";
		foreach ( var h in new[] { 6.5f, 9f, 12f, 17.5f, 18.2f, 0f } )
		{
			var v = blend.Evaluate( "SkyComponentData", h, SkyCheck.Fields );
			float s = h * 3600; var sun = tod.SunDirection( s ); bool day = sun.Y > 0; var L = day ? sun : tod.MoonDirection( s );
			float outdoor = tod.OutdoorLightScale.Evaluate( h );
			float light = tod.SunIntensity * 0.02f; L = sun; // the sky now always uses the sun at full strength (plus the moon, not shown)
			float k = v["LuminanceScale"][0] * 20 * light;
			var origin = new Vector3( 0, v["EarthRadius"][0] * 1e6f + 50, 0 );
			var towards = Vector3.Normalize( new Vector3( L.X, 0.02f, L.Z ) ); var away = Vector3.Normalize( new Vector3( -L.X, 0.02f, -L.Z ) );
			Console.WriteLine( $"{h,5}h {(day ? "sun " : "moon")} elev {MathF.Asin( L.Y ) * 180 / MathF.PI,5:F1}  light {light:F2}  zenith {C( Atmosphere( Vector3.UnitY, origin, L, v ) * k )}  horizon-to-light {C( Atmosphere( towards, origin, L, v ) * k )}  horizon-away {C( Atmosphere( away, origin, L, v ) * k )}" );
		}
	}
}

static class CollisionGapCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var worlds = new List<(string, System.Numerics.Matrix4x4)>();
		foreach ( var z in ZoneStreamer.FindAll( fs ) ) { foreach ( var b in z.Zones.Where( x => x.Bundle != null ).Select( x => x.Bundle ).Concat( z.RegionBundles ) ) worlds.Add( (b, z.Transform) ); }
		worlds.Add( ("levels/sp/sp_maincity/backdrops/backdrops", System.Numerics.Matrix4x4.Identity) );
		var info = new Dictionary<string, BlueprintInfo>();
		BlueprintInfo I( string b ) { if ( !info.TryGetValue( b, out var i ) ) info[b] = i = Blueprints.Resolve( fs, b ); return i; }
		int groupColl = 0, groupCollNoHavok = 0, ebxPlaced = 0, ebxNoHavok = 0, layer = 0, layerNoHavok = 0;
		var missingNames = new Dictionary<string, int>();
		foreach ( var (w, t) in worlds )
		{
			foreach ( var p in Levels.ReadSubWorld( fs, w, t ).Placements )
			{
				bool has = I( p.Blueprint )?.HavokAsset != null;
				if ( p.FromHavok ) { groupColl++; if ( !has ) { groupCollNoHavok++; missingNames[p.Blueprint] = missingNames.GetValueOrDefault( p.Blueprint ) + 1; } }
				else { ebxPlaced++; if ( !has ) ebxNoHavok++; }
			}
			foreach ( var p in Levels.ReadLayers( fs, w, t ) ) { layer++; if ( I( p.Blueprint )?.HavokAsset == null ) layerNoHavok++; }
		}
		Console.WriteLine( $"static placements WITH group collision in the game: {groupColl}; of those, blueprint has no Havok asset (mount gives none): {groupCollNoHavok}" );
		Console.WriteLine( $"static placements without group collision: {ebxPlaced}; blueprint lacks Havok: {ebxNoHavok}" );
		Console.WriteLine( $"layer props: {layer}; blueprint lacks Havok: {layerNoHavok}" );
		foreach ( var m in missingNames.OrderByDescending( m => m.Value ).Take( 10 ) ) Console.WriteLine( $"  {m.Value,6} {m.Key}" );
	}
}

static class BoxCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var worlds = new List<(string, System.Numerics.Matrix4x4)>();
		foreach ( var z in ZoneStreamer.FindAll( fs ) ) foreach ( var b in z.Zones.Where( x => x.Bundle != null ).Select( x => x.Bundle ).Concat( z.RegionBundles ) ) worlds.Add( (b, z.Transform) );
		worlds.Add( ("levels/sp/sp_maincity/backdrops/backdrops", System.Numerics.Matrix4x4.Identity) );
		worlds.Add( ("levels/sp/sp_maincity/sp_maincity", System.Numerics.Matrix4x4.Identity) );
		var boxes = new List<CollisionBox>();
		foreach ( var (w, t) in worlds ) Levels.ReadLayers( fs, w, t, null, null, boxes );
		Console.WriteLine( $"{boxes.Count} boxes in loadable layers (incl. prefab interiors)" );
		foreach ( var g in boxes.GroupBy( b => (b.Pam ? "Pam " : "OBB ") + b.Layer ).OrderByDescending( g => g.Count() ) )
		{
			var sizes = g.Select( b => b.HalfExtents * 2 ).ToList();
			var big = sizes.OrderByDescending( s => s.X * s.Y * s.Z ).First();
			float basisErr = g.Max( b => MathF.Abs( new Vector3( b.Transform.M11, b.Transform.M12, b.Transform.M13 ).Length() - 1 ) );
			Console.WriteLine( $"  {g.Count(),5} {g.Key,-28} largest {big.X:F1}x{big.Y:F1}x{big.Z:F1} m; cantClimb {g.Count( b => b.CantClimb )}, cantStand {g.Count( b => b.CantStand )}; max basis error {basisErr:F3}" );
		}
	}
}

static class TraceBlueprint
{
	public static void Run( FrostbiteFileSystem fs, string bp )
	{
		fs.BuildGuidIndex();
		var info = Blueprints.Resolve( fs, bp );
		Console.WriteLine( $"{bp}: mesh {info?.MeshName}, havok {info?.HavokAsset}, root {info?.CollisionRootShapeIndex}, motion {info?.MotionType}, mass {info?.Mass}" );
		var e = fs.ReadEbx( bp );
		foreach ( var o in e.Objects.Where( o => o.Type == "RigidBodyData" ) )
			Console.WriteLine( $"  RigidBodyData #{o.Index}: type {o.Get<EbxEnum>( "RigidBodyType" ).Name}, query {o.Get<bool>( "AddToSpatialQueryManager" )}, collisionRoot {o.Get<int>( "CollisionRootShapeIndex" )}, raycastRoot {o.Get<int>( "RaycastRootShapeIndex" )}, layer {o.Get<EbxEnum>( "CollisionLayer" ).Name}, realm {o.Get<EbxEnum>( "Realm" ).Name}" );
		if ( info?.HavokAsset == null ) return;
		var h = Blueprints.ReadHavok( fs, info.HavokAsset );
		for ( int i = 0; i < h.TopLevelShapes.Count; i++ )
		{
			var s = h.TopLevelShapes[i];
			var r = CollisionBuilder.Build( s );
			var lo = new Vector3( float.MaxValue ); var hi = new Vector3( float.MinValue );
			foreach ( var hull in r.Hulls ) foreach ( var p in hull.Points ) { lo = Vector3.Min( lo, p ); hi = Vector3.Max( hi, p ); }
			Console.WriteLine( $"  top {i}: {s?.ClassName} flags 0x{(s as HkShape)?.Flags:X4} radius {(s as HkShape)?.ConvexRadius}; hulls {r.Hulls.Count} ({string.Join( ",", r.Hulls.Select( x => x.Points.Length ) )} pts), unsupported [{string.Join( ",", r.Unsupported.Select( u => u.Key ) )}], bounds {lo} .. {hi}" );
			if ( s is HkStaticCompound c ) foreach ( var inst in c.Instances.Take( 6 ) ) Console.WriteLine( $"     inst {inst.Shape?.ClassName} T {inst.Translation} S {inst.Scale} W0 0x{inst.W0:X8}" );
			if ( s is HkConvexPolytope p0 ) Console.WriteLine( $"     {p0.Vertices.Length} verts, {p0.Planes.Length} planes, first {string.Join( " ", p0.Vertices.Take( 4 ) )}" );
		}
		if ( fs.Res.TryGetValue( info.MeshName, out var res ) ) { var ms = MeshSet.Read( fs.Read( res ), res.ResMeta ); Console.WriteLine( $"  mesh bounds {ms.BoundsMin} .. {ms.BoundsMax}, type {ms.Type}" ); }
	}
}

static class HullSizes
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var polys = new List<HkConvexPolytope>();
		void Walk( HkObject s ) { if ( s is HkStaticCompound c ) foreach ( var i in c.Instances ) Walk( i.Shape ); else if ( s is HkConvexPolytope p && s is not HkCapsule ) polys.Add( p ); }
		foreach ( var (name, type) in fs.EbxRootType.Where( k => k.Value == "HavokAsset" ) )
		{
			var h = Blueprints.ReadHavok( fs, name ); if ( h == null ) continue;
			foreach ( var t in h.TopLevelShapes ) Walk( t );
		}
		// plane convention: n.v + w = 0 for vertices on the plane?
		int onPlus = 0, onMinus = 0;
		var allPlanes = new List<int>(); var incidentPlanes = new List<int>();
		foreach ( var p in polys )
		{
			var normals = p.Planes.Where( pl => new Vector3( pl.X, pl.Y, pl.Z ).LengthSquared() > 0.5f ).ToList();
			allPlanes.Add( p.Vertices.Length * normals.Count );
			int inc = 0;
			foreach ( var v4 in p.Vertices )
			{
				var v = new Vector3( v4.X, v4.Y, v4.Z );
				foreach ( var pl in normals )
				{
					var n = new Vector3( pl.X, pl.Y, pl.Z );
					if ( MathF.Abs( Vector3.Dot( n, v ) + pl.W ) < 2e-3f ) { onPlus++; inc++; }
					else if ( MathF.Abs( Vector3.Dot( n, v ) - pl.W ) < 2e-3f ) onMinus++;
				}
			}
			incidentPlanes.Add( inc );
		}
		Console.WriteLine( $"{polys.Count} polytopes; vertex-on-plane matches: n.v+w=0 {onPlus}, n.v-w=0 {onMinus}" );
		foreach ( var (label, list) in new[] { ("all-normals inflation (current)", allPlanes), ("incident-planes inflation", incidentPlanes) } )
		{
			list.Sort();
			Console.WriteLine( $"{label}: points p50 {list[list.Count / 2]}, p99 {list[(int)(list.Count * 0.99)]}, max {list[^1]}; >64: {list.Count( x => x > 64 )}, >128: {list.Count( x => x > 128 )}, >255: {list.Count( x => x > 255 )}" );
		}
	}
}

static class BuilderCheck
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var counts = new List<int>(); int flat = 0, flatThick = 0;
		foreach ( var (name, type) in fs.EbxRootType.Where( k => k.Value == "HavokAsset" ) )
		{
			var h = Blueprints.ReadHavok( fs, name ); if ( h == null ) continue;
			foreach ( var t in h.TopLevelShapes )
				foreach ( var hull in CollisionBuilder.Build( t ).Hulls )
				{
					counts.Add( hull.Points.Length );
					// thickness of the built hull along its thinnest axis-ish: min extent of the AABB as a cheap proxy
					var lo = new Vector3( float.MaxValue ); var hi = new Vector3( float.MinValue );
					foreach ( var p in hull.Points ) { lo = Vector3.Min( lo, p ); hi = Vector3.Max( hi, p ); }
					var e = hi - lo; float minE = MathF.Min( e.X, MathF.Min( e.Y, e.Z ) );
					if ( minE < 0.05f ) { flat++; if ( minE >= 0.015f ) flatThick++; }
				}
		}
		counts.Sort();
		Console.WriteLine( $"{counts.Count} hulls built: points p50 {counts[counts.Count / 2]}, p99 {counts[(int)(counts.Count * 0.99)]}, max {counts[^1]}; >64: {counts.Count( c => c > 64 )}, >128: {counts.Count( c => c > 128 )}, >255: {counts.Count( c => c > 255 )}" );
		Console.WriteLine( $"axis-aligned thin hulls (<5 cm): {flat}, of which >= 1.5 cm thick (radius applied): {flatThick}" );
	}
}

static class VistaCheck
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var streamers = ZoneStreamer.FindAll( fs );
		foreach ( var v in VistaSet.FindAll( fs ) )
		{
			var control = streamers.FirstOrDefault( s => s.InstanceGuid == v.ControlEntity );
			Console.WriteLine( $"{v.Asset}: {v.Zones.Count} entries, {v.Zones.Sum( z => z.Objects.Count )} objects, controlled by {control?.SubLevelPath ?? "NOT FOUND"} ({control?.Zones.Count} zones)" );
			if ( control == null ) continue;
			var at = Transforms.LinearTransform( fs.ReadEbx( "levels/sp/sp_maincity/sp_maincity/pamstartpointsinfo" ).Root.List( "StartPointTransformations" ).Cast<EbxObject>().First().Get<EbxObject>( "Transformation" ) ).Translation;
			var zone = control.Locate( at );
			var ring = control.Zones[zone.Index].Neighbours.Append( zone.Index ).ToHashSet();
			var shown = Enumerable.Range( 0, v.Zones.Count ).Where( i => v.Zones[i].Objects.Count > 0 && v.Zones[i].Ring.Contains( zone.Index ) ).ToList();
			Console.WriteLine( $"  at the spawn: camera zone {zone.Index}; ring reading puts up {shown.Count} vistas, {shown.Count( i => ring.Contains( i ) )} of them for zones the streamer has loaded (hidden once those finish)" );
			var bp = v.Zones.SelectMany( z => z.Objects ).Select( o => o.Blueprint ).Distinct().ToList();
			Console.WriteLine( $"  {bp.Count} distinct blueprints, e.g. {bp.First()}; with Havok: {bp.Count( b => Blueprints.Resolve( fs, b )?.HavokAsset != null )}" );
		}
	}
}

static class UnitsCheck
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" );
		var blend = VisualEnvironmentBlend.Read( fs, tod.Asset );
		var fields = SkyCheck.Fields.Concat( new[] { "Light1Color", "Light1Intensity", "OutdoorLightScale", "HeightFogColorAdd", "Light1FollowOutdoorLight" } ).ToArray();
		Console.WriteLine( "hour  sunE/pi  L1colour  ambient(rgb)        zenith(rgb)          fogAdd" );
		foreach ( var h in new[] { 7f, 9f, 12f, 15f, 17f, 17.5f, 18f, 20f, 0f } )
		{
			var v = blend.Evaluate( "SkyComponentData", h, fields );
			var a = AtmosphereParams.From( v );
			float lum = v["LuminanceScale"][0];
			var c1 = new Vector3( v["Light1Color"][0], v["Light1Color"][1], v["Light1Color"][2] ) * v["Light1Intensity"][0] * new Vector3( v["OutdoorLightScale"][0], v["OutdoorLightScale"][1], v["OutdoorLightScale"][2] );
			var sun = tod.SunDirection( h * 3600 );
			var amb = Frostbite3.Formats.Atmosphere.HemisphereRadiance( 10, sun, a ) * c1 * lum;
			var (R, M) = Frostbite3.Formats.Atmosphere.Inscatter( Vector3.UnitY, 10, sun, a );
			float mu = sun.Y, g = a.MieG;
			float pR = 3f / (16f * MathF.PI) * (1 + mu * mu);
			float pM = 3f / (8f * MathF.PI) * ((1 - g * g) * (1 + mu * mu)) / ((2 + g * g) * MathF.Pow( MathF.Max( 1 + g * g - 2 * g * mu, 1e-4f ), 1.5f ));
			var zen = (R * pR + M * pM) * c1 * lum;
			float sE = tod.SunIntensity * tod.OutdoorLightScale.Evaluate( h ) / MathF.PI * (sun.Y > 0 ? 1 : 0);
			var fa = v["HeightFogColorAdd"];
			Console.WriteLine( $"{h,5:F1} {sE,7:F2}  {c1.X,7:F1}  {amb.X,6:F2} {amb.Y,6:F2} {amb.Z,6:F2}   {zen.X,6:F2} {zen.Y,6:F2} {zen.Z,6:F2}   {fa[0]:F2} {fa[1]:F2} {fa[2]:F2}" );
		}
	}
}

static class OutdoorCurve
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" );
		Console.WriteLine( string.Join( "  ", Enumerable.Range( 0, 48 ).Select( i => $"{i / 2f:F1}:{tod.OutdoorLightScale.Evaluate( i / 2f ):F2}" ) ) );
		Console.WriteLine( $"sun {tod.SunIntensity} moon {tod.MoonIntensity}" );
	}
}

static class EmissiveCensus
{
	public static void Run( FrostbiteFileSystem fs, uint meshSetType )
	{
		fs.BuildGuidIndex();
		var lib = new MaterialLibrary( fs ); lib.Build();
		var byShader = new Dictionary<string, (int sections, int emissive)>();
		var paramNames = new Dictionary<string, int>();
		int sections = 0, emissive = 0;
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == meshSetType ) )
		{
			var mesh = fs.ReadEbx( r.Name ); if ( mesh == null ) continue;
			MeshSet ms; try { ms = MeshSet.Read( fs.Read( r ), r.ResMeta ); } catch { continue; }
			foreach ( var s in ms.Lods[0].Sections.Where( ms.Lods[0].IsRenderable ) )
			{
				var m = lib.Resolve( mesh, s.MaterialId ); sections++;
				var shader = m.ShaderName?[(m.ShaderName.LastIndexOf( '/' ) + 1)..] ?? "(none)";
				bool em = m.AllTextures.Any( t => t.Parameter.Contains( "Emis", StringComparison.OrdinalIgnoreCase ) || t.Parameter.Contains( "Glow", StringComparison.OrdinalIgnoreCase ) || t.Parameter.Contains( "Illum", StringComparison.OrdinalIgnoreCase ) );
				foreach ( var t in m.AllTextures.Where( t => t.Parameter.Contains( "Emis", StringComparison.OrdinalIgnoreCase ) || t.Parameter.Contains( "Illum", StringComparison.OrdinalIgnoreCase ) || t.Parameter.Contains( "Glow", StringComparison.OrdinalIgnoreCase ) ) )
					paramNames[t.Parameter] = paramNames.GetValueOrDefault( t.Parameter ) + 1;
				var cur = byShader.GetValueOrDefault( shader );
				byShader[shader] = (cur.sections + 1, cur.emissive + (em ? 1 : 0));
				if ( em ) emissive++;
			}
		}
		Console.WriteLine( $"{sections} LOD0 sections, {emissive} with an emissive-looking texture" );
		Console.WriteLine( "params: " + string.Join( ", ", paramNames.OrderByDescending( p => p.Value ).Take( 20 ).Select( p => $"{p.Key} x{p.Value}" ) ) );
		foreach ( var s in byShader.Where( s => s.Value.emissive > 0 ).OrderByDescending( s => s.Value.emissive ).Take( 20 ) )
			Console.WriteLine( $"  {s.Value.emissive,5}/{s.Value.sections,-5} {s.Key}" );
		Console.WriteLine( "top shaders overall:" );
		foreach ( var s in byShader.OrderByDescending( s => s.Value.sections ).Take( 12 ) )
			Console.WriteLine( $"  {s.Value.sections,5} {s.Key}" );
	}
}

static class ShaderParams
{
	public static void Run( FrostbiteFileSystem fs, uint meshSetType, string shaderPart )
	{
		fs.BuildGuidIndex();
		var lib = new MaterialLibrary( fs ); lib.Build();
		var names = new Dictionary<string, int>(); int n = 0;
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == meshSetType ) )
		{
			var mesh = fs.ReadEbx( r.Name ); if ( mesh == null ) continue;
			MeshSet ms; try { ms = MeshSet.Read( fs.Read( r ), r.ResMeta ); } catch { continue; }
			foreach ( var s in ms.Lods[0].Sections.Where( ms.Lods[0].IsRenderable ) )
			{
				var m = lib.Resolve( mesh, s.MaterialId );
				if ( m.ShaderName is null || !m.ShaderName.EndsWith( shaderPart ) ) continue;
				n++;
				foreach ( var t in m.AllTextures ) names[t.Parameter] = names.GetValueOrDefault( t.Parameter ) + 1;
				foreach ( var k in m.Vectors.Keys ) names["v:" + k] = names.GetValueOrDefault( "v:" + k ) + 1;
				foreach ( var k in m.Bools.Keys ) names["b:" + k] = names.GetValueOrDefault( "b:" + k ) + 1;
				foreach ( var k in m.Arrays.Keys ) names["a:" + k] = names.GetValueOrDefault( "a:" + k ) + 1;
			}
		}
		Console.WriteLine( $"{n} sections of *{shaderPart}: " + string.Join( ", ", names.OrderByDescending( p => p.Value ).Select( p => $"{p.Key} x{p.Value}" ) ) );
	}
}

static class SubMaterialCheck
{
	public static void Run( FrostbiteFileSystem fs, uint meshSetType )
	{
		var formats = new Dictionary<byte, int>(); var maxima = new Dictionary<int, int>(); int sections = 0;
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == meshSetType ) )
		{
			MeshSet ms; try { ms = MeshSet.Read( fs.Read( r ), r.ResMeta ); } catch { continue; }
			var lod = ms.Lods[0];
			byte[] buf = null;
			foreach ( var s in lod.Sections.Where( lod.IsRenderable ) )
			{
				var e = s.Elements.FirstOrDefault( x => x.Usage == VertexFormats.SubMaterialIndex );
				if ( e.Usage == 0 ) continue;
				formats[e.Format] = formats.GetValueOrDefault( e.Format ) + 1;
				if ( sections++ % 7 != 0 ) continue;
				try { buf ??= lod.ChunkId != Guid.Empty ? fs.Read( fs.Chunks[lod.ChunkId] ) : lod.InlineData; } catch { continue; }
				var g = MeshGeometry.Decode( lod, s, buf );
				if ( g.SubMaterial is null ) continue;
				int max = g.SubMaterial.Max();
				maxima[max] = maxima.GetValueOrDefault( max ) + 1;
			}
		}
		Console.WriteLine( $"{sections} sections carry SubMaterialIndex; formats: " + string.Join( ", ", formats.Select( f => $"0x{f.Key:X2} x{f.Value}" ) ) );
		Console.WriteLine( "max index per sampled section: " + string.Join( ", ", maxima.OrderBy( m => m.Key ).Select( m => $"{m.Key}:{m.Value}" ) ) );
	}
}

static class ArrayCheck
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		int ok = 0, bad = 0, n = 0; var notes = new List<string>(); var fmts = new Dictionary<string, int>();
		foreach ( var name in fs.Ebx.Keys )
		{
			if ( fs.EbxRootType.GetValueOrDefault( name ) is not ("TextureAsset" or "TextureArrayAsset") ) continue;
			EbxPartition ebx; try { ebx = fs.ReadEbx( name ); } catch { continue; }
			if ( ebx?.Root["Resource"] is not EbxResourceRef rr || !fs.ResByRid.TryGetValue( rr.ResRid, out var res ) ) continue;
			var h = TextureResource.Read( fs.Read( res ), res.ResMeta );
			if ( h.Type != TextureType.Tex2DArray ) continue;
			n++;
			var f = TextureFormats.FromRenderFormat( h.PixelFormat );
			if ( f is null ) { bad++; continue; }
			fmts[f.Value.Name] = fmts.GetValueOrDefault( f.Value.Name ) + 1;
			long need = 0; for ( int m = 0; m < h.MipCount; m++ ) need += TextureFormats.MipBytes( f.Value, Math.Max( 1, h.Width >> m ), Math.Max( 1, h.Height >> m ) ) * (long)h.Depth;
			long size = fs.Chunks.TryGetValue( h.ChunkId, out var c ) ? fs.Read( c ).Length : -1;
			bool mipSizesMatch = Enumerable.Range( 0, h.MipCount ).All( m => h.MipSizes[m] == TextureFormats.MipBytes( f.Value, Math.Max( 1, h.Width >> m ), Math.Max( 1, h.Height >> m ) ) );
			if ( size == need ) ok++; else { bad++; if ( notes.Count < 8 ) notes.Add( $"{name}: {h.Width}x{h.Height} depth {h.Depth} slices {h.SliceCount} mips {h.MipCount} first {h.FirstMip} {f.Value.Name}: chunk {size} vs {need}, mipSizes per-slice {mipSizesMatch}" ); }
			if ( n <= 3 ) Console.WriteLine( $"sample {name}: depth {h.Depth} slices {h.SliceCount} mips {h.MipCount} first {h.FirstMip} chunk {size} need {need} mipSizes per-slice {mipSizesMatch}" );
		}
		Console.WriteLine( $"{n} arrays: {ok} chunk == full chain x Depth, {bad} not. Formats: " + string.Join( ", ", fmts.Select( f => $"{f.Key} x{f.Value}" ) ) );
		foreach ( var s in notes ) Console.WriteLine( "  " + s );
	}
}

static class MaterialParams
{
	public static void Run( FrostbiteFileSystem fs, string meshName )
	{
		fs.BuildGuidIndex();
		var lib = new MaterialLibrary( fs ); lib.Build();
		var mesh = fs.ReadEbx( meshName );
		int count = mesh.Root.List( "Materials" ).Count;
		for ( int i = 0; i < count; i++ )
		{
			var m = lib.Resolve( mesh, i );
			Console.WriteLine( $"material {i}: {m.ShaderName}" );
			foreach ( var t in m.AllTextures ) Console.WriteLine( $"   tex  {t.Parameter} = {t.Texture}" );
			foreach ( var v in m.Vectors ) Console.WriteLine( $"   vec  {v.Key} = {string.Join( ", ", v.Value )}" );
			foreach ( var b in m.Bools ) Console.WriteLine( $"   bool {b.Key} = {b.Value}" );
			foreach ( var a in m.Arrays ) Console.WriteLine( $"   arr  {a.Key} = [{string.Join( " | ", a.Value.Select( x => string.Join( ",", x ) ) )}]" );
		}
	}
}

static class TodParams
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" );
		foreach ( var kv in VisualEnvironmentBlend.ShaderParamTracks( fs, tod.Asset ) )
			Console.WriteLine( kv.Key + ": " + string.Join( "  ", Enumerable.Range( 0, 12 ).Select( i => $"{i * 2}h=(" + string.Join( ",", kv.Value.Select( c => c is null ? "-" : c.Evaluate( i * 200f ).ToString( "0.##" ) ) ) + ")" ) ) );
	}
}

static class TexStats
{
	// Rough per-slice channel means from the smallest mip with at least one 4x4 block: BC endpoint averages, RGBA8 exact.
	public static void Run( FrostbiteFileSystem fs, string[] names )
	{
		fs.BuildGuidIndex();
		foreach ( var name in names )
		{
			var (data, h, fmt, slices, mips) = fs.ReadTextureArray( name );
			var f = TextureFormats.FromRenderFormat( h.PixelFormat ).Value;
			// chunk is mip-major, largest first, all slices per mip
			long off = 0; int m = 0;
			for ( ; m < h.MipCount - 1; m++ )
			{
				int w = Math.Max( 1, h.Width >> m ), hh = Math.Max( 1, h.Height >> m );
				if ( Math.Max( 1, h.Width >> (m + 1) ) < 4 || Math.Max( 1, h.Height >> (m + 1) ) < 4 ) break;
				off += TextureFormats.MipBytes( f, w, hh ) * (long)slices;
			}
			int mw = Math.Max( 1, h.Width >> m ), mh = Math.Max( 1, h.Height >> m );
			long per = TextureFormats.MipBytes( f, mw, mh );
			Console.WriteLine( $"{name}: {h.Width}x{h.Height} x{slices} {f.Name} (fmt {fmt}) mip {m} {mw}x{mh}" );
			for ( int s = 0; s < slices; s++ )
			{
				var span = data.AsSpan( (int)(off + per * s), (int)per );
				var sum = new double[4]; int cnt = 0;
				string n = f.Name.ToUpperInvariant();
				if ( n.Contains( "BC1" ) || n.Contains( "DXT1" ) || n.Contains( "BC3" ) || n.Contains( "DXT5" ) || n.Contains( "BC2" ) || n.Contains( "DXT3" ) )
				{
					int bs = (n.Contains( "BC1" ) || n.Contains( "DXT1" )) ? 8 : 16;
					for ( int b = 0; b + bs <= span.Length; b += bs )
					{
						var c = span.Slice( b + bs - 8 );
						for ( int e = 0; e < 2; e++ )
						{
							int v = c[e * 2] | (c[e * 2 + 1] << 8);
							sum[0] += ((v >> 11) & 31) / 31.0; sum[1] += ((v >> 5) & 63) / 63.0; sum[2] += (v & 31) / 31.0;
							if ( bs == 16 && (n.Contains( "BC3" ) || n.Contains( "DXT5" )) ) sum[3] += span[b + e] / 255.0; else sum[3] += 1;
						}
						cnt += 2;
					}
				}
				else if ( n.Contains( "BC4" ) || n.Contains( "ATI1" ) || n.Contains( "BC5" ) || n.Contains( "ATI2" ) )
				{
					int bs = (n.Contains( "BC4" ) || n.Contains( "ATI1" )) ? 8 : 16;
					for ( int b = 0; b + bs <= span.Length; b += bs ) { sum[0] += (span[b] + span[b + 1]) / 510.0; if ( bs == 16 ) sum[1] += (span[b + 8] + span[b + 9]) / 510.0; cnt++; }
				}
				else if ( n.Contains( "R8G8B8A8" ) || n.Contains( "RGBA8" ) || n.Contains( "B8G8R8A8" ) )
				{
					for ( int p = 0; p + 4 <= span.Length; p += 4 ) { for ( int k = 0; k < 4; k++ ) sum[k] += span[p + k] / 255.0; cnt++; }
				}
				else { Console.WriteLine( "   (format not decoded)" ); break; }
				Console.WriteLine( $"   slice {s}: " + string.Join( " ", sum.Select( x => (x / Math.Max( 1, cnt )).ToString( "0.000" ) ) ) );
			}
		}
	}
}

static class TexStats2
{
	static double Lin( double c ) => c <= 0.04045 ? c / 12.92 : Math.Pow( (c + 0.055) / 1.055, 2.4 );
	// Per-slice means of hardware-decoded values (sRGB formats linearised on rgb, as the GPU would) at a ~64px mip.
	public static void Run( FrostbiteFileSystem fs, string[] names )
	{
		fs.BuildGuidIndex();
		var dec = new BCnEncoder.Decoder.BcDecoder();
		foreach ( var name in names )
		{
			var (data, h, fmt, slices, mips) = fs.ReadTextureArray( name );
			var f = TextureFormats.FromRenderFormat( h.PixelFormat ).Value;
			long off = 0; int m = 0;
			while ( m < h.MipCount - 1 && Math.Max( 1, h.Width >> m ) > 64 ) { off += TextureFormats.MipBytes( f, Math.Max( 1, h.Width >> m ), Math.Max( 1, h.Height >> m ) ) * (long)slices; m++; }
			int w = Math.Max( 1, h.Width >> m ), hh = Math.Max( 1, h.Height >> m );
			long per = TextureFormats.MipBytes( f, w, hh );
			string n = f.Name.ToUpperInvariant();
			var cf = n.Contains( "BC7" ) ? BCnEncoder.Shared.CompressionFormat.Bc7 : n.Contains( "BC1" ) ? BCnEncoder.Shared.CompressionFormat.Bc1WithAlpha : n.Contains( "BC3" ) ? BCnEncoder.Shared.CompressionFormat.Bc3 : n.Contains( "BC2" ) ? BCnEncoder.Shared.CompressionFormat.Bc2 : n.Contains( "BC4" ) ? BCnEncoder.Shared.CompressionFormat.Bc4 : n.Contains( "BC5" ) ? BCnEncoder.Shared.CompressionFormat.Bc5 : BCnEncoder.Shared.CompressionFormat.Rgba;
			Console.WriteLine( $"{name}: {h.Width}x{h.Height} x{slices} {f.Name} mip {m} {w}x{hh}" );
			for ( int s = 0; s < slices; s++ )
			{
				var bytes = data.AsSpan( (int)(off + per * s), (int)per ).ToArray();
				var px = dec.DecodeRaw( bytes, w, hh, cf );
				double r = 0, g = 0, b = 0, a = 0, ga = 0, gaMax = 0;
				foreach ( var p in px )
				{
					double R = p.r / 255.0, G = p.g / 255.0, B = p.b / 255.0, A = p.a / 255.0;
					if ( f.Srgb ) { R = Lin( R ); G = Lin( G ); B = Lin( B ); }
					r += R; g += G; b += B; a += A; ga += G * A; gaMax = Math.Max( gaMax, G * A );
				}
				int c = px.Length;
				Console.WriteLine( $"   slice {s}: r {r / c:0.000} g {g / c:0.000} b {b / c:0.000} a {a / c:0.000}   mean(g*a) {ga / c:0.0000} max(g*a) {gaMax:0.000}" );
			}
		}
	}
}

static class SubMaterialSplit
{
	// Would splitting sections by SubMaterialIndex be exact (one index per triangle), and how many draws would it add?
	public static void Run( FrostbiteFileSystem fs, uint meshSetType )
	{
		long tris = 0, mixed = 0; int sections = 0; var distinct = new Dictionary<int, int>(); long draws = 0;
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == meshSetType ) )
		{
			MeshSet ms; try { ms = MeshSet.Read( fs.Read( r ), r.ResMeta ); } catch { continue; }
			var lod = ms.Lods[0]; byte[] buf = null;
			foreach ( var s in lod.Sections.Where( lod.IsRenderable ) )
			{
				if ( !s.Elements.Any( x => x.Usage == VertexFormats.SubMaterialIndex ) ) continue;
				try { buf ??= lod.ChunkId != Guid.Empty ? fs.Read( fs.Chunks[lod.ChunkId] ) : lod.InlineData; } catch { continue; }
				var g = MeshGeometry.Decode( lod, s, buf );
				if ( g.SubMaterial is null ) continue;
				sections++;
				var seen = new HashSet<int>();
				for ( int i = 0; i + 2 < g.Indices.Length; i += 3 )
				{
					int a = g.SubMaterial[g.Indices[i]], b = g.SubMaterial[g.Indices[i + 1]], c = g.SubMaterial[g.Indices[i + 2]];
					tris++; if ( a != b || b != c ) mixed++;
					seen.Add( a );
				}
				distinct[seen.Count] = distinct.GetValueOrDefault( seen.Count ) + 1; draws += seen.Count;
			}
		}
		Console.WriteLine( $"{sections} sections, {tris} triangles, {mixed} with mixed indices ({100.0 * mixed / Math.Max( 1, tris ):0.000}%)" );
		Console.WriteLine( $"draws if split: {draws} vs {sections} ({(double)draws / Math.Max( 1, sections ):0.00}x)" );
		Console.WriteLine( "distinct indices per section: " + string.Join( ", ", distinct.OrderBy( d => d.Key ).Select( d => $"{d.Key}:{d.Value}" ) ) );
	}
}

static class SliceCutCheck
{
	// Same as BuildingMaterials.CutSlice; checked against the raw chunk (mip-major, largest first, all slices per mip).
	static byte[] CutSlice( byte[] data, DxgiFormat format, int width, int height, int slices, int mips, int slice )
	{
		long total = 0;
		for ( int m = 0; m < mips; m++ ) total += TextureFormats.MipBytes( format, Math.Max( 1, width >> m ), Math.Max( 1, height >> m ) );
		var result = new byte[total]; long src = 0, dst = 0;
		for ( int m = mips - 1; m >= 0; m-- )
		{
			int per = TextureFormats.MipBytes( format, Math.Max( 1, width >> m ), Math.Max( 1, height >> m ) );
			Buffer.BlockCopy( data, (int)(src + (long)per * slice), result, (int)dst, per );
			src += (long)per * slices; dst += per;
		}
		return result;
	}
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		int ok = 0, bad = 0, n = 0;
		foreach ( var name in fs.Ebx.Keys )
		{
			if ( fs.EbxRootType.GetValueOrDefault( name ) is not ("TextureAsset" or "TextureArrayAsset") ) continue;
			EbxPartition ebx; try { ebx = fs.ReadEbx( name ); } catch { continue; }
			if ( ebx?.Root["Resource"] is not EbxResourceRef rr || !fs.ResByRid.TryGetValue( rr.ResRid, out var res ) ) continue;
			var h = TextureResource.Read( fs.Read( res ), res.ResMeta );
			if ( h.Type != TextureType.Tex2DArray ) continue;
			var (data, hh, f, slices, mips) = fs.ReadTextureArray( name );
			var chunk = fs.Read( fs.Chunks[h.ChunkId] );
			n++;
			bool good = true;
			for ( int s = 0; s < slices && good; s++ )
			{
				var cut = CutSlice( data, f, h.Width, h.Height, slices, mips, s );
				long raw = 0, outOff = cut.Length;
				for ( int m = 0; m < mips && good; m++ )
				{
					int per = TextureFormats.MipBytes( f, Math.Max( 1, h.Width >> m ), Math.Max( 1, h.Height >> m ) );
					outOff -= per;   // in the cut, mip 0 is last
					good = chunk.AsSpan( (int)(raw + (long)per * s), per ).SequenceEqual( cut.AsSpan( (int)outOff, per ) );
					raw += (long)per * slices;
				}
			}
			if ( good ) ok++; else bad++;
		}
		Console.WriteLine( $"{n} arrays: every slice and mip matches the raw chunk in {ok}, mismatches in {bad}" );
	}
}

static class BytecodeProof
{
	// Can the mount's own reader reach shader bytecode? Count shaders/bytecode/* res and IShaderDatabase res, read them,
	// and match the bytes against Frosty's .cso dumps (SHA-256 of whole files).
	public static void Run( FrostbiteFileSystem fs, string csoRoot )
	{
		static string H( byte[] b ) => Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( b ) );
		var dumps = new Dictionary<string, string>();
		foreach ( var f in Directory.EnumerateFiles( csoRoot, "*.cso", SearchOption.AllDirectories ) )
			dumps.TryAdd( H( File.ReadAllBytes( f ) ), f );
		Console.WriteLine( $"{dumps.Count} distinct .cso dumps" );

		var bytecode = fs.Res.Where( r => r.Key.StartsWith( "shaders/bytecode/", StringComparison.OrdinalIgnoreCase ) ).ToList();
		uint dbType = 5381; foreach ( var ch in "ishaderdatabase" ) dbType = (dbType * 33) ^ ch;
		var dbs = fs.Res.Values.Where( r => r.ResType == dbType ).ToList();
		Console.WriteLine( $"{bytecode.Count} shaders/bytecode res, {dbs.Count} IShaderDatabase res (type 0x{dbType:X8}); res types seen for bytecode: " +
			string.Join( ",", bytecode.Select( b => $"0x{b.Value.ResType:X8}" ).Distinct().Take( 4 ) ) );

		int read = 0, dxbc = 0, matched = 0, failed = 0;
		string sample = null;
		foreach ( var (name, entry) in bytecode )
		{
			byte[] data;
			try { data = fs.Read( entry ); } catch { failed++; continue; }
			read++;
			// the res may carry a header before DXBC: find the container
			int at = -1;
			for ( int i = 0; i + 4 <= Math.Min( data.Length, 256 ); i++ ) if ( data[i] == 'D' && data[i + 1] == 'X' && data[i + 2] == 'B' && data[i + 3] == 'C' ) { at = i; break; }
			if ( at < 0 ) continue;
			dxbc++;
			int size = BitConverter.ToInt32( data, at + 24 );   // DXBC total size
			var blob = data.AsSpan( at, Math.Min( size, data.Length - at ) ).ToArray();
			if ( dumps.TryGetValue( H( blob ), out var file ) ) { matched++; sample ??= $"{name} (DXBC at +{at}, {blob.Length} bytes) == {Path.GetFileName( file )}"; }
		}
		Console.WriteLine( $"read {read}, failed {failed}, DXBC found in {dxbc}, byte-identical to a Frosty dump: {matched}" );
		if ( sample is not null ) Console.WriteLine( "  e.g. " + sample );

		// internal: scan each database for DXBC containers
		var found = new HashSet<string>(); int containers = 0;
		foreach ( var db in dbs )
		{
			var data = fs.Read( db ); int inDb = 0, hit = 0;
			for ( int i = 0; i + 32 <= data.Length; i++ )
			{
				if ( data[i] != (byte)'D' || data[i + 1] != (byte)'X' || data[i + 2] != (byte)'B' || data[i + 3] != (byte)'C' ) continue;
				int size = BitConverter.ToInt32( data, i + 24 );
				if ( size < 32 || i + size > data.Length ) continue;
				inDb++; containers++;
				var h = H( data.AsSpan( i, size ).ToArray() );
				if ( dumps.ContainsKey( h ) ) { hit++; found.Add( h ); }
				i += size - 1;
			}
			Console.WriteLine( $"  {db.Name}: {data.Length / 1048576.0:F1} MiB, {inDb} DXBC containers, {hit} identical to a dump" );
		}
		Console.WriteLine( $"{containers} containers in the databases; {found.Count} of {dumps.Count} distinct dumps found byte-for-byte" );
	}
}

static class ShaderDbCheck
{
	// Parse every IShaderDatabase, resolve each dumped shader folder to its asset name, and check every Frosty .cso
	// of that shader is one of its permutations (byte-identical).
	public static void Run( FrostbiteFileSystem fs, string csoRoot )
	{
		static string H( ReadOnlySpan<byte> b ) => Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( b ) );
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var dbs = new List<(string Name, ShaderDatabase Db)>();
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == dbType ) )
		{
			try
			{
				var db = ShaderDatabase.Read( fs.Read( r ) );
				dbs.Add( (r.Name, db) );
				Console.WriteLine( $"{r.Name}: {db.RenderPaths.Count} render paths: " + string.Join( "; ", db.RenderPaths.Select( p => $"path {p.Path} q{p.Quality}: {p.Shaders.Count} shaders, {p.Shaders.Values.Sum( s => s.Solutions.Count )} solutions" ) ) );
			}
			catch ( Exception ex ) { Console.WriteLine( $"{r.Name}: FAILED {ex.Message}" ); }
		}
		// per shader key, every bytecode hash (vs+ps, all paths, all databases)
		var byKey = new Dictionary<uint, HashSet<string>>();
		foreach ( var (_, db) in dbs )
			foreach ( var p in db.RenderPaths )
				foreach ( var (key, (_, sols)) in p.Shaders )
				{
					if ( !byKey.TryGetValue( key, out var set ) ) byKey[key] = set = new();
					foreach ( var s in sols )
					{
						if ( s.Pixel is { } ps ) set.Add( H( db.Bytecode( ps ) ) );
						if ( s.Vertex is { } vs ) set.Add( H( db.Bytecode( vs ) ) );
					}
				}
		int folders = 0, resolved = 0, inDb = 0, full = 0, partial = 0; long files = 0, matched = 0;
		var names = fs.Ebx.Keys.ToList();
		var misses = new List<string>();
		foreach ( var dir in Directory.GetDirectories( csoRoot ) )
		{
			folders++;
			var shortName = Path.GetFileName( dir );
			var candidates = names.Where( n => n.EndsWith( "/" + shortName, StringComparison.OrdinalIgnoreCase ) ).ToList();
			if ( candidates.Count == 0 ) { if ( misses.Count < 5 ) misses.Add( "no asset: " + shortName ); continue; }
			resolved++;
			var hit = candidates.Select( c => ShaderDatabase.HashName( c ) ).FirstOrDefault( byKey.ContainsKey );
			if ( hit == 0 ) { if ( misses.Count < 10 ) misses.Add( $"not in db: {candidates[0]}" ); continue; }
			inDb++;
			var set = byKey[hit];
			int f = 0, m = 0;
			foreach ( var cso in Directory.EnumerateFiles( dir, "*.cso", SearchOption.AllDirectories ) ) { f++; if ( set.Contains( H( File.ReadAllBytes( cso ) ) ) ) m++; }
			files += f; matched += m;
			if ( m == f ) full++; else { partial++; if ( misses.Count < 15 ) misses.Add( $"{shortName}: {m}/{f} dumps among its permutations" ); }
		}
		Console.WriteLine( $"{folders} dumped shaders: {resolved} resolved to an asset, {inDb} found in the databases; {full} with every dump among their own permutations, {partial} not; files {matched}/{files}" );
		foreach ( var m in misses ) Console.WriteLine( "  " + m );
		foreach ( var shortName in new[] { "DebugLightProbes", "DefaultShader", "SS_Decal01", "SS_Object_Decal" } )
		{
			var dumpHashes = Directory.EnumerateFiles( Path.Combine( csoRoot, shortName ), "*.cso", SearchOption.AllDirectories ).Select( f => H( File.ReadAllBytes( f ) ) ).ToHashSet();
			var cands = names.Where( n => n.EndsWith( "/" + shortName, StringComparison.OrdinalIgnoreCase ) ).ToList();
			Console.WriteLine( $"{shortName}: {dumpHashes.Count} distinct dumps; candidates: " + string.Join( ", ", cands.Select( c => $"{c} [{(byKey.TryGetValue( ShaderDatabase.HashName( c ), out var s ) ? dumpHashes.Count( s.Contains ) + "/" + s.Count : "not in db")}]" ) ) );
			var owners = byKey.Where( kv => dumpHashes.Any( kv.Value.Contains ) ).Select( kv => $"0x{kv.Key:X8}:{dumpHashes.Count( kv.Value.Contains )}" ).Take( 5 );
			Console.WriteLine( "   keys holding them: " + string.Join( ", ", owners ) );
		}
	}
}

static class DxbcCheck
{
	[System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid( "8BA5FB08-5195-40e2-AC58-0D989C3A0102" ), System.Runtime.InteropServices.InterfaceType( System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown )]
	interface ID3DBlob { [System.Runtime.InteropServices.PreserveSig] IntPtr GetBufferPointer(); [System.Runtime.InteropServices.PreserveSig] nuint GetBufferSize(); }
	[System.Runtime.InteropServices.DllImport( "d3dcompiler_47.dll" )] static extern int D3DDisassemble( byte[] src, nuint size, uint flags, string comments, out ID3DBlob blob );

	public static string Microsoft( byte[] b )
	{
		if ( D3DDisassemble( b, (nuint)b.Length, 0, null, out var blob ) != 0 ) return null;
		return System.Runtime.InteropServices.Marshal.PtrToStringAnsi( blob.GetBufferPointer(), (int)blob.GetBufferSize() ).TrimEnd( '\0' );
	}

	static List<string> Lines( string text )
	{
		var result = new List<string>(); bool icb = false;
		foreach ( var raw in text.Split( '\n' ) )
		{
			var l = System.Text.RegularExpressions.Regex.Replace( raw.Trim(), @"\s+", " " );
			if ( l.Length == 0 || l.StartsWith( "//" ) ) continue;
			if ( icb ) { if ( l.EndsWith( "}" ) && !l.EndsWith( "}," ) ) icb = false; continue; }
			if ( l.StartsWith( "dcl_immediateConstantBuffer" ) ) { result.Add( "dcl_immediateConstantBuffer" ); icb = !l.EndsWith( "}" ); continue; }
			result.Add( l );
		}
		return result;
	}

	public static void Run( FrostbiteFileSystem fs, int limit )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var seen = new HashSet<string>();
		int total = 0, decoded = 0, exact = 0, failed = 0; long lines = 0, wrong = 0;
		var patterns = new Dictionary<string, (int Count, string Example)>();
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == dbType ) )
		{
			var db = ShaderDatabase.Read( fs.Read( r ) );
			foreach ( var path in db.RenderPaths )
				foreach ( var (_, (_, sols)) in path.Shaders )
					foreach ( var s in sols )
						foreach ( var perm in new[] { s.Vertex, s.Pixel } )
						{
							if ( perm is null || total >= limit ) continue;
							var bytes = db.Bytecode( perm ).ToArray();
							if ( !seen.Add( Convert.ToHexString( System.Security.Cryptography.SHA1.HashData( bytes ) ) ) ) continue;
							total++;
							var ms = Microsoft( bytes );
							if ( ms is null ) continue;
							List<string> ours;
							try { ours = Lines( DxbcText.Listing( Dxbc.Read( bytes ) ) ); decoded++; }
							catch ( Exception ex ) { failed++; if ( failed == 1 ) Console.WriteLine( ex.ToString().Split( '\n' ).Take( 6 ).Aggregate( ( a, b ) => a + "\n" + b ) ); patterns[$"EXC {ex.GetType().Name}: {ex.Message}"] = (patterns.GetValueOrDefault( $"EXC {ex.GetType().Name}: {ex.Message}" ).Count + 1, ""); continue; }
							var theirs = Lines( ms );
							int n = Math.Max( ours.Count, theirs.Count ), bad = 0;
							for ( int i = 0; i < n; i++ )
							{
								string a = i < ours.Count ? ours[i] : "<none>", b = i < theirs.Count ? theirs[i] : "<none>";
								lines++;
								if ( a == b ) continue;
								bad++; wrong++;
								string key = (b.Split( ' ' )[0]) + " | ours " + a.Split( ' ' )[0];
								if ( !patterns.TryGetValue( key, out var pe ) ) pe = (0, $"ms:   {b}\n      ours: {a}");
								patterns[key] = (pe.Count + 1, pe.Example);
							}
							if ( bad == 0 ) exact++;
						}
		}
		Console.WriteLine( $"{total} distinct shaders: decoded {decoded}, decoder exceptions {failed}; listings identical {exact}; lines {lines}, differing {wrong} ({100.0 * wrong / Math.Max( 1, lines ):0.000}%)" );
		foreach ( var (k, (c, e)) in patterns.OrderByDescending( p => p.Value.Count ).Take( 25 ) ) Console.WriteLine( $"{c,7}  {k}\n      {e}" );
	}
}

static class ShaderPair
{
	// Print the MS disassembly of one solution's pixel (or vertex) shader: shader asset, solution index, "ps"/"vs".
	public static void Run( FrostbiteFileSystem fs, string asset, int index, string stage, string outFile )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" ), key = ShaderDatabase.HashName( asset );
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == dbType ) )
		{
			var db = ShaderDatabase.Read( fs.Read( r ) );
			foreach ( var p in db.RenderPaths )
				if ( p.Shaders.TryGetValue( key, out var e ) && index < e.Solutions.Count )
				{
					var perm = stage == "vs" ? e.Solutions[index].Vertex : e.Solutions[index].Pixel;
					var bytes = db.Bytecode( perm ).ToArray();
					File.WriteAllBytes( outFile + ".cso", bytes );
					File.WriteAllText( outFile + ".asm", DxbcCheck.Microsoft( bytes ) );
					Console.WriteLine( $"{asset} #{index} {stage}: {bytes.Length} bytes, {e.Solutions.Count} solutions, render mode {e.Solutions[index].RenderMode}" );
					return;
				}
		}
		Console.WriteLine( "not found" );
	}
}

static class DecompileLearn
{
	// Align MS listings with 3DMigoto decompiles (manifest: shader, permutation = solution index, psSize) and print a few
	// instruction -> statement examples per opcode.
	public static void Run( FrostbiteFileSystem fs, string decompiled, int maxShaders, string only )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var dbs = fs.Res.Values.Where( r => r.ResType == dbType ).Select( r => ShaderDatabase.Read( fs.Read( r ) ) ).ToList();
		var rows = File.ReadAllLines( Path.Combine( decompiled, "_manifest.csv" ) ).Skip( 1 ).Select( l => l.Split( ',' ).Select( x => x.Trim( '"', '\uFEFF' ) ).ToArray() ).ToList();
		var examples = new Dictionary<string, List<string>>();
		int aligned = 0, skipped = 0;
		foreach ( var row in rows.Take( maxShaders ) )
		{
			string asset = row[0].ToLowerInvariant(); int index = int.Parse( row[2] ); string file = row[6];
			ShaderDatabase.Solution sol = null; ShaderDatabase owner = null;
			foreach ( var db in dbs ) foreach ( var p in db.RenderPaths ) if ( p.Shaders.TryGetValue( ShaderDatabase.HashName( asset ), out var e ) && index < e.Solutions.Count ) { sol = e.Solutions[index]; owner = db; }
			if ( sol?.Pixel is null ) { skipped++; continue; }
			var dx = Dxbc.Read( owner.Bytecode( sol.Pixel ) );
			var ins = dx.Instructions.Where( i => i.Opcode != Dxbc.OpCustomData && !(i.Opcode >= 88 && i.Opcode <= 106) ).ToList();
			var text = File.ReadAllLines( Path.Combine( decompiled, file ) );
			int start = Array.FindIndex( text, l => l.Contains( "float4 fDest;" ) );
			if ( start < 0 ) start = Array.FindIndex( text, l => l.TrimStart().StartsWith( "float4 r0" ) );
			var body = text.Skip( start + 1 ).Select( l => l.Trim() ).Where( l => l.Length > 0 && l != "}" || l == "}" ).ToList();
			// drop the closing brace of main
			if ( body.Count > 0 && body[^1] == "}" ) body.RemoveAt( body.Count - 1 );
			if ( body.Count != ins.Count ) { skipped++; continue; }
			aligned++;
			for ( int i = 0; i < ins.Count; i++ )
			{
				string key = DxbcText.Line( ins[i] ).Split( ' ' )[0];
				if ( only is not null && !key.StartsWith( only ) ) continue;
				if ( !examples.TryGetValue( key, out var list ) ) examples[key] = list = new();
				if ( list.Count < 3 ) list.Add( $"{DxbcText.Line( ins[i] )}\n           => {body[i]}" );
			}
		}
		Console.WriteLine( $"aligned {aligned}, skipped {skipped}" );
		foreach ( var (k, v) in examples.OrderBy( e => e.Key ) ) { Console.WriteLine( $"== {k}" ); foreach ( var e in v ) Console.WriteLine( "   " + e ); }
	}
}

static class HlslCheck
{
	[System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid( "8BA5FB08-5195-40e2-AC58-0D989C3A0102" ), System.Runtime.InteropServices.InterfaceType( System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown )]
	interface ID3DBlob { [System.Runtime.InteropServices.PreserveSig] IntPtr GetBufferPointer(); [System.Runtime.InteropServices.PreserveSig] nuint GetBufferSize(); }
	[System.Runtime.InteropServices.DllImport( "d3dcompiler_47.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi )]
	static extern int D3DCompile( byte[] src, nuint size, string name, IntPtr defines, IntPtr include, string entry, string target, uint flags1, uint flags2, out ID3DBlob code, out ID3DBlob errors );

	static byte[] Bytes( ID3DBlob b ) { if ( b is null ) return null; var a = new byte[(int)b.GetBufferSize()]; System.Runtime.InteropServices.Marshal.Copy( b.GetBufferPointer(), a, 0, a.Length ); return a; }

	public static (byte[] Code, string Errors) Compile( string hlsl, string target, uint flags )
	{
		var src = System.Text.Encoding.ASCII.GetBytes( hlsl );
		D3DCompile( src, (nuint)src.Length, "lifted", IntPtr.Zero, IntPtr.Zero, "main", target, flags, 0, out var code, out var err );
		var e = Bytes( err );
		return (Bytes( code ), e is null ? null : System.Text.Encoding.ASCII.GetString( e ).TrimEnd( '\0' ));
	}

	static List<string> Body( Dxbc d ) => d.Instructions.Where( i => i.Opcode != Dxbc.OpCustomData && !(i.Opcode >= 88 && i.Opcode <= 106) ).Select( DxbcText.Line ).ToList();

	public static void Run( FrostbiteFileSystem fs, int limit, string dumpDir, uint flags )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var seen = new HashSet<string>();
		int total = 0, emitted = 0, compiled = 0, sameCount = 0, sameOps = 0, identical = 0, warned = 0, diffs = 0;
		var errors = new Dictionary<string, int>();
		var warnings = new Dictionary<string, int>();
		var deltas = new int[11];
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == dbType ) )
		{
			var db = ShaderDatabase.Read( fs.Read( r ) );
			foreach ( var path in db.RenderPaths )
				foreach ( var (_, (_, sols)) in path.Shaders )
					foreach ( var s in sols )
						foreach ( var perm in new[] { s.Pixel, s.Vertex } )
						{
							if ( perm is null || total >= limit ) continue;
							var bytes = db.Bytecode( perm ).ToArray();
							if ( !seen.Add( Convert.ToHexString( System.Security.Cryptography.SHA1.HashData( bytes ) ) ) ) continue;
							var dx = Dxbc.Read( bytes );
							if ( dx.Program is not (Dxbc.ProgramType.Pixel or Dxbc.ProgramType.Vertex) ) continue;
							total++;
							string hlsl;
							try { hlsl = DxbcHlsl.Write( dx, out var w ); emitted++; if ( w.Count > 0 ) { warned++; foreach ( var x in w ) warnings[x] = warnings.GetValueOrDefault( x ) + 1; } }
							catch ( Exception ex ) { errors["EMIT " + ex.Message] = errors.GetValueOrDefault( "EMIT " + ex.Message ) + 1; continue; }
							var (code, err) = Compile( hlsl, (dx.Program == Dxbc.ProgramType.Pixel ? "ps" : "vs") + "_5_0", flags );
							if ( code is null )
							{
								var first = (err ?? "?").Split( '\n' ).FirstOrDefault( l => l.Contains( "error" ) ) ?? (err ?? "?").Split( '\n' )[0];
								var key = System.Text.RegularExpressions.Regex.Replace( first, @"^.*?\): ", "" );
								key = System.Text.RegularExpressions.Regex.Replace( key, @"'[^']*'", "'…'" );
								if ( !errors.ContainsKey( key ) && dumpDir is not null ) File.WriteAllText( Path.Combine( dumpDir, $"fail{errors.Count}.hlsl" ), hlsl + "\n/*\n" + err + "\n*/\n" );
								errors[key] = errors.GetValueOrDefault( key ) + 1;
								continue;
							}
							compiled++;
							var a = Body( dx ); var b = Body( Dxbc.Read( code ) );
							if ( a.Count == b.Count ) sameCount++;
							if ( a.Select( l => l.Split( ' ' )[0] ).SequenceEqual( b.Select( l => l.Split( ' ' )[0] ) ) ) sameOps++;
							if ( a.SequenceEqual( b ) ) identical++;
							int delta = Math.Abs( a.Count - b.Count ); deltas[Math.Min( delta, 10 )]++;
							if ( a.SequenceEqual( b ) ) { }
							else if ( dumpDir is not null && delta > 2 && diffs++ < 15 )
								File.WriteAllText( Path.Combine( dumpDir, $"diff{diffs}.txt" ), hlsl + "\n--- original\n" + string.Join( "\n", a ) + "\n--- recompiled\n" + string.Join( "\n", b ) );
						}
		}
		Console.WriteLine( $"{total} distinct vs/ps: HLSL written {emitted} ({warned} with unhandled instructions), compiled {compiled}; recompiled with the same instruction count {sameCount}, same opcode sequence {sameOps}, identical {identical}" );
		Console.WriteLine( "instruction count delta 0..10+: " + string.Join( " ", deltas ) );
		foreach ( var (k, n) in errors.OrderByDescending( x => x.Value ).Take( 15 ) ) Console.WriteLine( $"{n,6}  {k}" );
		foreach ( var (k, n) in warnings.OrderByDescending( x => x.Value ).Take( 10 ) ) Console.WriteLine( $"{n,6}  unhandled {k}" );
	}
}

static class MountDecompile
{
	// Write the mount's HLSL for every <Leaf>__p<N>.hlsl in a 3DMigoto decompiled folder, same names, into another
	// folder, and copy the folder's csv/txt side files - so ShaderLift can be pointed at either and the outputs diffed.
	public static void Run( FrostbiteFileSystem fs, string from, string to )
	{
		Directory.CreateDirectory( to );
		var lib = Lib.Load( fs );
		var leafPath = new Dictionary<string, string>();
		string manifestPath = File.Exists( Path.Combine( from, "_manifest.csv" ) ) ? Path.Combine( from, "_manifest.csv" ) : Path.Combine( Path.GetDirectoryName( from.TrimEnd( '/', '\\' ) ), "decompiled", "_manifest.csv" );
		foreach ( var l in File.ReadAllLines( manifestPath ).Skip( 1 ) )
		{
			var c = l.Split( ',' ).Select( x => x.Trim( '"', '\uFEFF' ) ).ToArray();
			if ( c.Length >= 2 ) leafPath[c[1]] = c[0];
		}
		foreach ( var side in Directory.GetFiles( from ).Where( f => f.EndsWith( ".csv" ) || f.EndsWith( ".txt" ) ) )
			File.Copy( side, Path.Combine( to, Path.GetFileName( side ) ), true );
		int ok = 0, missing = 0, failed = 0;
		bool vertex = Directory.GetFiles( from, "*.vs.hlsl" ).Length > 0;   // decompiled_vs: <Leaf>__p<N>.vs.hlsl
		foreach ( var file in Directory.GetFiles( from, "*.hlsl" ) )
		{
			var name = Path.GetFileNameWithoutExtension( file );
			if ( vertex ) name = name.EndsWith( ".vs" ) ? name[..^3] : name;
			int at = name.LastIndexOf( "__p", StringComparison.Ordinal );
			if ( at < 0 || !int.TryParse( name[(at + 3)..], out int perm ) || !leafPath.TryGetValue( name[..at], out var asset ) ) { missing++; continue; }
			// Frosty's permutation number = index in the merged library
			var (db, sol) = lib.TryGet( asset, out var merged ) && perm < merged.Count ? merged[perm] : (null, null);
			var stagePerm = vertex ? sol?.Vertex : sol?.Pixel;
			if ( stagePerm is null ) { missing++; continue; }
			try { File.WriteAllText( Path.Combine( to, Path.GetFileName( file ) ), "// ---- Written by the Catalyst mount's DXBC -> HLSL writer\n\n" + DxbcHlsl.Write( Dxbc.Read( db.Bytecode( stagePerm ) ), out _ ) ); ok++; }
			catch ( Exception ex ) { failed++; Console.WriteLine( $"{name}: {ex.Message}" ); }
		}
		Console.WriteLine( $"wrote {ok}, no bytecode found {missing}, failed {failed}" );
	}
}

static class BlendCensus
{
	public static void Run( FrostbiteFileSystem fs, string outFile )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var names = new Dictionary<uint, string>();
		foreach ( var n in fs.Ebx.Keys ) names.TryAdd( ShaderDatabase.HashName( n ), n );
		var rxScene = new System.Text.RegularExpressions.Regex( "depth|frame|scene|refract|distort|backbuffer|opaque|colorbuffer|gbuffer|copy|lightaccum|hdr", System.Text.RegularExpressions.RegexOptions.IgnoreCase );
		var blendTotals = new Dictionary<int, int>(); var modeTotals = new Dictionary<int, int>();
		var lines = new List<string>();
		var sceneReaders = new Dictionary<string, int>();
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == dbType ) )
		{
			var db = ShaderDatabase.Read( fs.Read( r ) );
			foreach ( var p in db.RenderPaths )
				foreach ( var (key, (type, sols)) in p.Shaders )
				{
					string name = names.GetValueOrDefault( key, $"0x{key:X8}" );
					var combos = sols.GroupBy( s => (s.BlendMode, s.RenderMode) ).OrderBy( g => g.Key.RenderMode ).Select( g => $"rm{g.Key.RenderMode}/b{g.Key.BlendMode}x{g.Count()}" );
					foreach ( var s in sols ) { blendTotals[s.BlendMode] = blendTotals.GetValueOrDefault( s.BlendMode ) + 1; modeTotals[(int)s.RenderMode] = modeTotals.GetValueOrDefault( (int)s.RenderMode ) + 1; }
					var scene = new SortedSet<string>();
					foreach ( var s in sols.Where( s => s.Pixel is not null ).Take( 400 ) )
					{
						Dxbc dx; try { dx = Dxbc.Read( db.Bytecode( s.Pixel ) ); } catch { continue; }
						foreach ( var b in dx.Resources?.Bindings ?? new() ) if ( b.Type == 2 && rxScene.IsMatch( b.Name ) ) scene.Add( $"{b.Name}@rm{s.RenderMode}" );
					}
					foreach ( var x in scene ) { var nm = x.Split( '@' )[0]; sceneReaders[nm] = sceneReaders.GetValueOrDefault( nm ) + 1; }
					lines.Add( $"{name}\ttype {type}\t{string.Join( " ", combos )}\t{string.Join( " ", scene )}" );
				}
		}
		File.WriteAllLines( outFile, lines.OrderBy( l => l ) );
		Console.WriteLine( "blend modes over all solutions: " + string.Join( ", ", blendTotals.OrderBy( k => k.Key ).Select( k => $"{k.Key}:{k.Value}" ) ) );
		Console.WriteLine( "render modes over all solutions: " + string.Join( ", ", modeTotals.OrderBy( k => k.Key ).Select( k => $"{k.Key}:{k.Value}" ) ) );
		Console.WriteLine( "scene-like textures read by pixel shaders (shaders using each): " + string.Join( ", ", sceneReaders.OrderByDescending( k => k.Value ).Select( k => $"{k.Key}:{k.Value}" ) ) );
	}
}

static class SolutionFields
{
	public static void Run( FrostbiteFileSystem fs, string[] assets )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var dbs = fs.Res.Values.Where( r => r.ResType == dbType ).Select( r => ShaderDatabase.Read( fs.Read( r ) ) ).ToList();
		foreach ( var a in assets )
		{
			uint key = ShaderDatabase.HashName( a );
			foreach ( var p in dbs.SelectMany( d => d.RenderPaths ) )
				if ( p.Shaders.TryGetValue( key, out var e ) )
				{
					Console.WriteLine( $"== {a} ({e.Solutions.Count} solutions) type {e.ShaderType}  header {Convert.ToHexString( p.ShaderHeaders[key] )}" );
					foreach ( var g in e.Solutions.GroupBy( s => $"rm{s.RenderMode,-2} i1 {Convert.ToHexString( s.StateInfo1 )} i2 {Convert.ToHexString( s.StateInfo2 )}" ).OrderBy( g => g.Key ).Take( 6 ) )
						Console.WriteLine( $"  x{g.Count(),-4} {g.Key}" );
				}
		}
	}
}

static class TypeCensus
{
	public static void Run( FrostbiteFileSystem fs )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var names = new Dictionary<uint, string>();
		foreach ( var n in fs.Ebx.Keys ) names.TryAdd( ShaderDatabase.HashName( n ), n );
		var rows = new List<(string Name, uint Type, string Modes)>();
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == dbType ) )
			foreach ( var p in ShaderDatabase.Read( fs.Read( r ) ).RenderPaths )
				foreach ( var (key, (type, sols)) in p.Shaders )
					rows.Add( (names.GetValueOrDefault( key, $"0x{key:X8}" ), type, string.Join( ",", sols.Select( s => (int)s.RenderMode ).Distinct().OrderBy( x => x ) )) );
		string[] kinds = { "Opaque", "AlphaTest", "AlphaTestSimple", "Transparent", "TransparentDecal", "TransparentDepth", "TransparentEdge" };
		Console.WriteLine( "byte0 (SurfaceShaderType): " + string.Join( ", ", rows.GroupBy( x => x.Type & 0xFF ).OrderBy( g => g.Key ).Select( g => $"{(g.Key < 7 ? kinds[g.Key] : g.Key.ToString())}:{g.Count()}" ) ) );
		Console.WriteLine( "byte1: " + string.Join( ", ", rows.GroupBy( x => (x.Type >> 8) & 0xFF ).OrderBy( g => g.Key ).Select( g => $"{g.Key}:{g.Count()} (e.g. {string.Join( " ", g.Take( 3 ).Select( x => x.Name.Split( '/' ).Last() ) )})" ) ) );
		Console.WriteLine( "byte3: " + string.Join( ", ", rows.GroupBy( x => (x.Type >> 24) & 0xFF ).OrderBy( g => g.Key ).Select( g => $"{g.Key}:{g.Count()}" ) ) );
		Console.WriteLine( "byte2 bit -> share of shaders having each render mode, when the bit is set vs clear:" );
		var modes = rows.SelectMany( x => x.Modes.Split( ',' ) ).Distinct().OrderBy( int.Parse ).ToList();
		for ( int bit = 0; bit < 8; bit++ )
		{
			var on = rows.Where( x => ((x.Type >> (16 + bit)) & 1) != 0 ).ToList(); var off = rows.Where( x => ((x.Type >> (16 + bit)) & 1) == 0 ).ToList();
			if ( on.Count == 0 ) continue;
			Console.WriteLine( $"  bit {bit} ({on.Count} shaders): " + string.Join( "  ", modes.Select( m => $"rm{m} {on.Count( x => x.Modes.Split( ',' ).Contains( m ) ) * 100 / on.Count}/{(off.Count == 0 ? 0 : off.Count( x => x.Modes.Split( ',' ).Contains( m ) ) * 100 / off.Count)}%" ) ) );
		}
		foreach ( var g in rows.GroupBy( x => x.Type ).OrderByDescending( g => g.Count() ).Take( 22 ) )
			Console.WriteLine( $"  0x{g.Key:X8} x{g.Count(),-4} modes {string.Join( " | ", g.Select( x => x.Modes ).Distinct().Take( 3 ) )}  e.g. {string.Join( " ", g.Take( 3 ).Select( x => x.Name.Split( '/' ).Last() ) )}" );
	}
}

static class BlendOutputs
{
	// Symbolic outputs of a pixel shader: value-numbered expression nodes per (register, component), straight-line
	// (a branch's writes are simply taken in program order - fine for the final output statements).
	sealed class Node { public string Op; public int[] Args; public uint Bits; }
	public sealed class Result { public string O1, O1Alpha, O0; public int Targets; public string Alpha; public bool Premultiplied, AlphaInColour; public int Rgb; }

	public static Result Analyse( Dxbc d )
	{
		var nodes = new List<Node>(); var memo = new Dictionary<string, int>();
		int N( string op, uint bits, params int[] args )
		{
			string key = op + ":" + bits + ":" + string.Join( ",", args );
			if ( memo.TryGetValue( key, out var id ) ) return id;
			nodes.Add( new Node { Op = op, Args = args, Bits = bits } ); return memo[key] = nodes.Count - 1;
		}
		var regs = new Dictionary<(Dxbc.OperandType, long, int), int>();
		int Src( Dxbc.Operand o, int pos )
		{
			int c = o.Components == 4 ? (o.SelectionMode == 0 ? pos : o.Swizzle[pos]) : 0;
			int v;
			if ( o.Type == Dxbc.OperandType.Immediate32 ) v = N( "k", o.Values[o.Values.Length == 1 ? 0 : c] );
			else
			{
				long reg = o.Indices.Count > 0 ? o.Indices[0].Immediate : 0;
				if ( o.Type == Dxbc.OperandType.ConstantBuffer ) reg = reg * 100000 + (o.Indices.Count > 1 ? o.Indices[1].Immediate : 0);
				if ( !regs.TryGetValue( (o.Type, reg, c), out v ) ) v = regs[(o.Type, reg, c)] = N( $"{o.Type}{reg}.{c}", 0 );
			}
			return o.Modifier switch { 1 => N( "neg", 0, v ), 2 => N( "abs", 0, v ), 3 => N( "neg", 0, N( "abs", 0, v ) ), _ => v };
		}
		foreach ( var ins in d.Instructions )
		{
			if ( ins.Opcode == Dxbc.OpCustomData || (ins.Opcode >= 88 && ins.Opcode <= 106) || ins.Operands.Count == 0 ) continue;
			if ( ins.Opcode is 31 or 3 or 8 or 13 or 63 or 76 or 6 ) continue;   // flow: operand 0 is read, not written
			var dst = ins.Operands[0];
			if ( dst.Type is not (Dxbc.OperandType.Temp or Dxbc.OperandType.Output) ) continue;
			var srcs = ins.Operands.Skip( 1 ).ToList();
			int dots = ins.Opcode switch { 15 => 2, 16 => 3, 17 => 4, _ => 0 };
			var results = new Dictionary<int, int>();
			for ( int c = 0; c < 4; c++ )
			{
				if ( ((dst.Mask >> c) & 1) == 0 ) continue;
				int[] args = dots > 0
					? srcs.SelectMany( s => Enumerable.Range( 0, dots ).Select( k => Src( s, k ) ) ).ToArray()
					: srcs.Where( s => s.Type is not (Dxbc.OperandType.Resource or Dxbc.OperandType.Sampler) ).Select( s => Src( s, c ) ).ToArray();
				string op = ins.Name;
				if ( ins.Opcode == 54 ) { results[c] = args[0]; continue; }                 // mov: the value itself
				if ( ins.Opcode is 69 or 70 or 71 or 72 or 73 or 74 or 45 or 109 ) op += $"#{ins.Operands[2].Indices[0].Immediate}.{ins.Operands[2].Swizzle[c]}";
				int v = N( op, 0, args );
				results[c] = ins.Saturate ? N( "sat", 0, v ) : v;
			}
			foreach ( var (c, v) in results ) regs[(dst.Type, dst.Indices[0].Immediate, c)] = v;
		}
		var r = new Result { Targets = d.Outputs.Count( e => e.SemanticName.Equals( "SV_Target", StringComparison.OrdinalIgnoreCase ) ) };
		// the second target: dst multiplier under "o0 + dst * o1"
		string Describe( int n, int depth )
		{
			var nd = nodes[n];
			if ( nd.Op == "k" ) return BitConverter.Int32BitsToSingle( (int)nd.Bits ).ToString( "0.###" );
			if ( depth > 2 ) return "…";
			return nd.Args.Length == 0 ? nd.Op : $"{nd.Op.Split( '#' )[0]}({string.Join( ",", nd.Args.Select( a => Describe( a, depth + 1 ) ) )})";
		}
		if ( regs.TryGetValue( (Dxbc.OperandType.Output, 1, 0), out int o1r ) ) r.O1 = Describe( o1r, 0 );
		if ( regs.TryGetValue( (Dxbc.OperandType.Output, 1, 3), out int o1a ) ) r.O1Alpha = Describe( o1a, 0 );
		if ( regs.TryGetValue( (Dxbc.OperandType.Output, 0, 0), out int o0r ) ) r.O0 = Describe( o0r, 0 );
		if ( !regs.TryGetValue( (Dxbc.OperandType.Output, 0, 3), out int alpha ) ) { r.Alpha = "none"; return r; }
		r.Alpha = nodes[alpha].Op == "k" ? BitConverter.Int32BitsToSingle( (int)nodes[alpha].Bits ).ToString( "0.###" ) : "computed";
		bool Contains( int n, int target, int depth ) => n == target || depth < 40 && nodes[n].Args.Any( a => Contains( a, target, depth + 1 ) );
		// premultiplied: alpha is a direct factor of the colour (mul / mad product, through saturate)
		bool Factor( int n, int target, int depth )
		{
			if ( n == target ) return true;
			if ( depth > 6 ) return false;
			var nd = nodes[n];
			if ( nd.Op.StartsWith( "mul" ) ) return nd.Args.Any( a => Factor( a, target, depth + 1 ) );
			if ( nd.Op.StartsWith( "mad" ) ) return nd.Args.Take( 2 ).Any( a => Factor( a, target, depth + 1 ) ) && Factor( nd.Args[2], target, depth + 1 );
			if ( nd.Op == "sat" ) return Factor( nd.Args[0], target, depth + 1 );
			return false;
		}
		for ( int c = 0; c < 3; c++ )
			if ( regs.TryGetValue( (Dxbc.OperandType.Output, 0, c), out int rgb ) )
			{
				r.Rgb++;
				if ( nodes[alpha].Op != "k" && Factor( rgb, alpha, 0 ) ) r.Premultiplied = true;
				if ( nodes[alpha].Op != "k" && Contains( rgb, alpha, 0 ) ) r.AlphaInColour = true;
			}
		return r;
	}

	public static void Run( FrostbiteFileSystem fs, string outFile )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var names = new Dictionary<uint, string>();
		foreach ( var n in fs.Ebx.Keys ) names.TryAdd( ShaderDatabase.HashName( n ), n );
		string[] kinds = { "Opaque", "AlphaTest", "AlphaTestSimple", "Transparent", "Decal", "TranspDepth", "TranspEdge" };
		var lines = new List<string>(); var tally = new Dictionary<string, int>();
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == dbType ) )
		{
			var db = ShaderDatabase.Read( fs.Read( res ) );
			foreach ( var p in db.RenderPaths )
				foreach ( var (key, (type, sols)) in p.Shaders )
				{
					int kind = (int)(type & 0xFF);
					if ( kind < 3 ) continue;
					// the main forward pass: the largest Forward (rm0) pixel shader, else ForwardSimple (rm1)
					var main = sols.Where( s => s.Pixel is not null && s.RenderMode == 0 ).OrderByDescending( s => s.Pixel.Size ).FirstOrDefault()
						?? sols.Where( s => s.Pixel is not null && s.RenderMode == 1 ).OrderByDescending( s => s.Pixel.Size ).FirstOrDefault();
					if ( main is null ) continue;
					Result a; try { a = Analyse( Dxbc.Read( db.Bytecode( main.Pixel ) ) ); } catch { continue; }
					string o1 = a.O1 ?? "-";
					string o1Kind = o1 == "1" ? "o1=1 (additive)" : o1 == "0" ? "o1=0 (replace)" : System.Text.RegularExpressions.Regex.IsMatch( o1, @"^add\(1,neg|^add\(neg\(.*\),1\)|^mad\(neg" ) ? "o1=1-x (lerp)" : "o1=other";
					string verdict = a.Alpha == "0" ? "premultiplied, alpha 0 = additive" : a.Alpha == "1" ? "premultiplied, alpha 1 = replaces" : a.Alpha == "computed" && a.Premultiplied ? "premultiplied lerp" : a.Alpha == "computed" ? "alpha not a factor of colour" : a.Targets >= 2 ? o1Kind : a.Alpha == "0" ? "alpha 0 (additive under premultiplied)" : a.Alpha == "1" ? "alpha 1" : a.Alpha == "none" ? "no alpha" : a.Premultiplied ? "premultiplied" : a.AlphaInColour ? "alpha mixed into colour" : "straight alpha";
					string cls = $"{kinds[Math.Min( kind, 6 )]}: {verdict}";
					tally[cls] = tally.GetValueOrDefault( cls ) + 1;
					lines.Add( $"{names.GetValueOrDefault( key, $"0x{key:X8}" )}\t{kinds[Math.Min( kind, 6 )]}\trm{main.RenderMode}\t{verdict}\to1 {a.O1}\to1.w {a.O1Alpha}\to0.x {a.O0}\tsi1 {main.StateInfo1[1]:X2}" );
				}
		}
		File.WriteAllLines( outFile, lines.OrderBy( l => l ) );
		foreach ( var (k, v) in tally.OrderBy( k => k.Key ) ) Console.WriteLine( $"{v,5}  {k}" );
	}
}

static class HarvestGen
{
	static readonly string[] Paths = { "ShaderRenderPath_Dx10", "ShaderRenderPath_Dx10Plus", "ShaderRenderPath_Dx10_1", "ShaderRenderPath_Dx11", "ShaderRenderPath_Dx11_1", "ShaderRenderPath_Dx12" };
	// .NET Framework's "R" for a float (what the old harvester ran on): G7 if it reads back exactly, else G9
	static string Inv( float f )
	{
		var inv = System.Globalization.CultureInfo.InvariantCulture;
		string s = f.ToString( "G7", inv );
		return float.Parse( s, inv ) == f ? s : f.ToString( "G9", inv );
	}
	static string Csv( string s ) => s is null ? "" : s.IndexOfAny( new[] { ',', '"', '\n' } ) >= 0 ? "\"" + s.Replace( "\"", "\"\"" ) + "\"" : s;
	static string Filter( int v ) => v switch
	{
		0x00 => "MIN_MAG_MIP_POINT", 0x01 => "MIN_MAG_POINT_MIP_LINEAR", 0x04 => "MIN_POINT_MAG_LINEAR_MIP_POINT", 0x05 => "MIN_POINT_MAG_MIP_LINEAR",
		0x10 => "MIN_LINEAR_MAG_MIP_POINT", 0x11 => "MIN_LINEAR_MAG_POINT_MIP_LINEAR", 0x14 => "MIN_MAG_LINEAR_MIP_POINT", 0x15 => "MIN_MAG_MIP_LINEAR", 0x55 => "ANISOTROPIC",
		0x80 => "COMPARISON_MIN_MAG_MIP_POINT", 0x81 => "COMPARISON_MIN_MAG_POINT_MIP_LINEAR", 0x84 => "COMPARISON_MIN_POINT_MAG_LINEAR_MIP_POINT", 0x85 => "COMPARISON_MIN_POINT_MAG_MIP_LINEAR",
		0x90 => "COMPARISON_MIN_LINEAR_MAG_MIP_POINT", 0x91 => "COMPARISON_MIN_LINEAR_MAG_POINT_MIP_LINEAR", 0x94 => "COMPARISON_MIN_MAG_LINEAR_MIP_POINT", 0x95 => "COMPARISON_MIN_MAG_MIP_LINEAR",
		0xd5 => "COMPARISON_ANISOTROPIC", _ => "0x" + v.ToString( "x" ),
	};
	static string Address( int v ) => v switch { 1 => "WRAP", 2 => "MIRROR", 3 => "CLAMP", 4 => "BORDER", 5 => "MIRROR_ONCE", _ => v.ToString() };
	static string Comparison( int v ) => v switch { 1 => "NEVER", 2 => "LESS", 3 => "EQUAL", 4 => "LESS_EQUAL", 5 => "GREATER", 6 => "NOT_EQUAL", 7 => "GREATER_EQUAL", 8 => "ALWAYS", _ => v.ToString() };

	// What a pixel shader's constants say, as the harvester's per-signature rows (signature = these rows).
	static (List<string> Samplers, List<string> Textures, List<string> Externals) Rows( ShaderDatabase.Constants c )
	{
		var s = new List<string>(); var t = new List<string>(); var e = new List<string>();
		if ( c is null ) return (s, t, e);
		foreach ( var x in c.Samplers ) s.Add( $"{x.Index},{Filter( x.Filter )},{Address( x.AddressU )},{Address( x.AddressV )},{Address( x.AddressW )},{Inv( x.MipLodBias )},{x.MaxAnisotropy},{Comparison( x.ComparisonFunc )},{Inv( x.MinLod )},{Inv( x.MaxLod )},0" );
		foreach ( var x in c.Textures ) t.Add( $"{x.Index},{Csv( x.Name )},{x.Type},0x00000000" );
		foreach ( var x in c.ExternalValues ) e.Add( $"value,{Csv( x.Name )},{(x.Type == 1 ? "ExternalValueConstantType_Bool" : "ExternalValueConstantType_Vec")},{Csv( "(" + string.Join( ", ", x.Default.Select( Inv ) ) + ")" )},{x.Required}" );
		foreach ( var x in c.ExternalTextures ) e.Add( $"texture,{Csv( x.Name )},,," );
		foreach ( var x in c.ExternalBuffers ) e.Add( $"buffer,{Csv( x.Name )},{x.ValueType},,{(x.Required ? 1 : 0)}" );
		return (s, t, e);
	}

	public static void Run( FrostbiteFileSystem fs, string outDir )
	{
		Directory.CreateDirectory( outDir );
		fs.BuildGuidIndex();
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		var names = new Dictionary<uint, string>();
		foreach ( var n in fs.Ebx.Keys ) names.TryAdd( ShaderDatabase.HashName( n ), n );
		string Name( uint key )
		{
			if ( !names.TryGetValue( key, out var n ) ) return $"0x{key:x8}";
			try { return fs.ReadEbx( n )?.Root.Get<string>( "Name" ) is { Length: > 0 } real ? real : n; } catch { return n; }
		}
		using var perms = new StreamWriter( Path.Combine( outDir, "permutations.csv" ) );
		using var ext = new StreamWriter( Path.Combine( outDir, "externals.csv" ) );
		using var tex = new StreamWriter( Path.Combine( outDir, "textureconstants.csv" ) );
		using var smp = new StreamWriter( Path.Combine( outDir, "samplers.csv" ) );
		perms.WriteLine( "shader,renderPath,permutation,blendMode,doubleSided,renderMode,instancing,skinning,tessellation,geomDeclHash,renderStateKey,psSigId,psBytecodeGuid,psSize,vsSigId,vsBytecodeGuid,vsSize,dbPath" );
		ext.WriteLine( "shader,renderPath,psSigId,kind,name,type,defaultValue,required" );
		tex.WriteLine( "shader,renderPath,psSigId,slot,name,textureType,nameHash,permutationCount" );
		smp.WriteLine( "shader,renderPath,stage,psSigId,slot,filter,addressU,addressV,addressW,mipLODBias,maxAnisotropy,comparisonFunc,minLOD,maxLOD,state,permutationCount" );
		int shaders = 0, rows = 0;
		var lib = Lib.Load( fs );
		var dbName = lib.Databases.ToDictionary( d => d.Db, d => d.Name );
		{
			var p = new { Path = 3u };
				foreach ( var (key, merged) in lib.Shaders )
				{
					var sols = merged.Select( m => m.Solution ).ToList();
					shaders++;
					string sh = Csv( Name( key ) ), rp = p.Path < Paths.Length ? Paths[p.Path] : $"path{p.Path}";
					var sigs = new Dictionary<string, int>(); var first = new List<(List<string>, List<string>, List<string>)>(); var count = new List<int>();
					for ( int i = 0; i < sols.Count; i++ )
					{
						var s = sols[i];
						var rr = Rows( s.PixelConstants );
						string sig = string.Join( ";", rr.Samplers ) + "|" + string.Join( ";", rr.Textures ) + "|" + string.Join( ";", rr.Externals );
						if ( !sigs.TryGetValue( sig, out int id ) ) { id = sigs[sig] = first.Count; first.Add( rr ); count.Add( 0 ); }
						count[id]++;
						perms.WriteLine( $"{sh},{rp},{i},{s.BlendMode},{(s.DoubleSided ? 1 : 0)},{s.RenderMode},{s.InstancingMethod},{s.SkinningMethod},0,0x{s.GeometryDeclarationHash:x8},0x0000000000000000,{id},00000000-0000-0000-0000-000000000000,{s.Pixel?.Size ?? 0},0,00000000-0000-0000-0000-000000000000,{s.Vertex?.Size ?? 0},{Csv( dbName[merged[i].Db] )}" );
						rows++;
					}
					for ( int id = 0; id < first.Count; id++ )
					{
						foreach ( var x in first[id].Item1 ) smp.WriteLine( $"{sh},{rp},ps,{id},{x.Replace( ",0", "," + "0" )},{count[id]}".Replace( ",,", "," ) );
						foreach ( var x in first[id].Item2 ) tex.WriteLine( $"{sh},{rp},{id},{x},{count[id]}" );
						foreach ( var x in first[id].Item3 ) ext.WriteLine( $"{sh},{rp},{id},{x}" );
					}
				}
		}
		Console.WriteLine( $"harvest written: {shaders} shaders, {rows} permutation rows -> {outDir}" );
	}
}

static class HarvestCompare
{
	sealed class H
	{
		public Dictionary<string, string> Sig = new( StringComparer.OrdinalIgnoreCase );   // shader|perm -> sig
		public Dictionary<string, List<string>> Ext = new( StringComparer.OrdinalIgnoreCase ), Tex = new( StringComparer.OrdinalIgnoreCase ), Smp = new( StringComparer.OrdinalIgnoreCase );
	}
	static List<string[]> Load( string f )
	{
		var rows = new List<string[]>();
		foreach ( var line in File.ReadLines( f ).Skip( 1 ) )
		{
			var cells = new List<string>(); var sb = new System.Text.StringBuilder(); bool q = false;
			for ( int i = 0; i < line.Length; i++ )
			{
				char c = line[i];
				if ( q ) { if ( c == '"' && i + 1 < line.Length && line[i + 1] == '"' ) { sb.Append( '"' ); i++; } else if ( c == '"' ) q = false; else sb.Append( c ); }
				else if ( c == '"' ) q = true; else if ( c == ',' ) { cells.Add( sb.ToString() ); sb.Clear(); } else sb.Append( c );
			}
			cells.Add( sb.ToString() ); rows.Add( cells.ToArray() );
		}
		return rows;
	}
	static H Read( string dir )
	{
		var h = new H();
		var head = File.ReadLines( Path.Combine( dir, "permutations.csv" ) ).First().Split( ',' ).ToList();
		int ps = head.IndexOf( "psSigId" );
		foreach ( var r in Load( Path.Combine( dir, "permutations.csv" ) ) ) h.Sig[r[0] + "|" + r[2]] = r[ps];
		void Add( Dictionary<string, List<string>> d, string k, string v ) { if ( !d.TryGetValue( k, out var l ) ) d[k] = l = new(); l.Add( v ); }
		foreach ( var r in Load( Path.Combine( dir, "externals.csv" ) ) ) if ( r[3] == "value" ) Add( h.Ext, r[0] + "|" + r[2], r[4] + "=" + r[6] + "/" + r[5] );
		foreach ( var r in Load( Path.Combine( dir, "textureconstants.csv" ) ) ) Add( h.Tex, r[0] + "|" + r[2], r[3] + ":" + r[4] );
		foreach ( var r in Load( Path.Combine( dir, "samplers.csv" ) ) ) Add( h.Smp, r[0] + "|" + r[3], r[4] + ":" + r[5] + "/" + r[6] + "/" + r[7] + "/" + r[8] + "/" + r[12] + "/" + r[13] );
		return h;
	}
	public static void Run( string oldDir, string newDir )
	{
		var a = Read( oldDir ); var b = Read( newDir );
		var deltaKinds = new Dictionary<string, int>();
		int both = 0, onlyOld = 0, same = 0; var diffs = new Dictionary<string, int>(); var examples = new List<string>();
		string Set( Dictionary<string, List<string>> d, string k ) => d.TryGetValue( k, out var l ) ? string.Join( ";", l.OrderBy( x => x ) ) : "";
		foreach ( var (key, sigA) in a.Sig )
		{
			if ( !b.Sig.TryGetValue( key, out var sigB ) ) { onlyOld++; continue; }
			both++;
			string shader = key[..key.LastIndexOf( '|' )];
			bool ok = true;
			foreach ( var (what, da, db) in new[] { ("externals", a.Ext, b.Ext), ("textures", a.Tex, b.Tex), ("samplers", a.Smp, b.Smp) } )
			{
				string x = Set( da, shader + "|" + sigA ), y = Set( db, shader + "|" + sigB );
				if ( x == y ) continue;
				ok = false; diffs[what] = diffs.GetValueOrDefault( what ) + 1;
				var xs = x.Split( ';' ).ToHashSet(); var ys = y.Split( ';' ).ToHashSet();
				string delta = "-[" + string.Join( "; ", xs.Except( ys ).Take( 3 ) ) + "] +[" + string.Join( "; ", ys.Except( xs ).Take( 3 ) ) + "]";
				deltaKinds[delta] = deltaKinds.GetValueOrDefault( delta ) + 1;
				if ( examples.Count < 4 ) examples.Add( $"{key} {what}: {delta}" );
			}
			if ( ok ) same++;
		}
		Console.WriteLine( $"permutations in both {both}, only in old {onlyOld}, only in new {b.Sig.Keys.Count( k => !a.Sig.ContainsKey( k ) )}; identical content {same}; differing: " + string.Join( ", ", diffs.Select( d => $"{d.Key} {d.Value}" ) ) );
		foreach ( var e in examples ) Console.WriteLine( e );
		foreach ( var (k, n) in deltaKinds.OrderByDescending( d => d.Value ).Take( 8 ) ) Console.WriteLine( $"{n,6}  {k[..Math.Min( 260, k.Length )]}" );
		Console.WriteLine( "only in old: " + string.Join( ", ", a.Sig.Keys.Where( k => !b.Sig.ContainsKey( k ) ).Select( k => k[..k.LastIndexOf( '|' )] ).Distinct().Take( 8 ) ) );
		Console.WriteLine( "only in new: " + string.Join( ", ", b.Sig.Keys.Where( k => !a.Sig.ContainsKey( k ) ).Select( k => k[..k.LastIndexOf( '|' )] ).Distinct().Take( 8 ) ) );
	}
}

static class Lib
{
	public static ShaderLibrary Load( FrostbiteFileSystem fs )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		return ShaderLibrary.Load( fs.Res.Values.Where( r => r.ResType == dbType ).Select( r => (r.Name, fs.Read( r )) ).ToList() );
	}
}

static class SelectionCheck
{
	// Rule candidate: the largest deferred (rm 3-10) pixel shader; else the largest Forward (rm0); else ForwardSimple (rm1); else any.
	public static int Variant;
	public static uint Type;
	public static (int Index, string Mode) Choose( List<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> sols )
	{
		int Size( int i ) => i < 0 ? 0 : sols[i].Solution.Pixel.Size;
		int kind = (int)(Type & 0xFF);
		int dd = Best0( sols, m => m >= 3 && m <= 10 ), f0 = Best0( sols, m => m == 0 ), f1 = Best0( sols, m => m == 1 );
		// stub: a deferred pass that samples no texture (writes constants into the G-buffer) - the look is in ForwardSimple
		int e11 = Best0( sols, m => m == 11 );
		if ( Variant == 5 && dd >= 0 && e11 >= 0 && ZeroStub( sols[dd] ) ) return (e11, "stub");   // the G-buffer pass is a no-op: the emissive pass is the draw
		if ( Variant == 4 && dd >= 0 && f1 >= 0 && ((Type >> 16) & 8) != 0 && ZeroStub( sols[dd] ) ) return (f1, "stub");
		// TransparentEdge with a forward-emissive pass (curved monitors): the forward pass carries the screen
		if ( Variant >= 4 && kind == 6 && ((Type >> 16) & 8) != 0 && f0 >= 0 ) return (f0, "forward");
		if ( Variant is >= 1 and <= 3 && kind is 3 or 5 or 6 && f0 >= 0 ) return (f0, "forward");                       // transparent: the forward pass
		if ( Variant is >= 2 and <= 3 && kind == 4 && f1 >= 0 && Size( f1 ) > Size( dd ) ) return (f1, "forward");       // decal: a stub deferred pass
		if ( Variant == 3 && dd >= 0 && f1 >= 0 && Size( f1 ) > 2 * Size( dd ) ) return (f1, "forward");     // any: deferred much smaller than ForwardSimple

		int Best( Func<uint, bool> mode ) { int best = -1, size = -1; for ( int i = 0; i < sols.Count; i++ ) { var s = sols[i].Solution; if ( s.Pixel is null || !mode( s.RenderMode ) ) continue; if ( s.Pixel.Size > size || (s.Pixel.Size == size && Rank( s ) >= Rank( sols[best].Solution )) ) { size = s.Pixel.Size; best = i; } } return best; }
		int d = Best( m => m >= 3 && m <= 10 ); if ( d >= 0 ) return (d, "deferred");
		int f = Best( m => m == 0 ); if ( f >= 0 ) return (f, "forward");
		int g = Best( m => m == 1 ); if ( g >= 0 ) return (g, "forward");
		return (Best( _ => true ), "any");
	}

	// Among permutations with the same pixel shader size: unskinned first, then the instanced static path (14) - the
	// vertex shader they bring is the one the mount's meshes look like.
	public static int Rank( ShaderDatabase.Solution s ) => (s.SkinningMethod == 0 ? 2 : 0) + (s.InstancingMethod == 14 ? 1 : 0);
	static bool Samples( (ShaderDatabase Db, ShaderDatabase.Solution Solution) x ) => Dxbc.Read( x.Db.Bytecode( x.Solution.Pixel ) ).Instructions.Any( i => i.Opcode is 69 or 70 or 71 or 72 or 73 or 74 or 109 or 126 or 127 or 128 or 45 );
	// A G-buffer pass that only moves literal zeros into the colour of every target: it leaves the surface alone and
	// the look is in another pass (the emissive decal stubs). A literal grey is a real pass (SS_FancyWall).
	static bool ZeroStub( (ShaderDatabase Db, ShaderDatabase.Solution Solution) x )
	{
		bool any = false;
		foreach ( var i in Dxbc.Read( x.Db.Bytecode( x.Solution.Pixel ) ).Instructions )
		{
			if ( i.Operands.Count == 0 || i.Operands[0].Type != Dxbc.OperandType.Output || i.Name.StartsWith( "dcl_" ) ) continue;
			if ( i.Name != "mov" || i.Operands.Count < 2 || i.Operands[1].Type != Dxbc.OperandType.Immediate32 ) return false;
			var v = i.Operands[1].Values; int m = i.Operands[0].Mask;
			for ( int c = 0; c < 3; c++ ) if ( (m & (1 << c)) != 0 && v[v.Length == 1 ? 0 : c] != 0 ) return false;
			any = true;
		}
		return any;
	}

	static int Best0( List<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> sols, Func<uint, bool> mode ) { int best = -1, size = -1; for ( int i = 0; i < sols.Count; i++ ) { var s = sols[i].Solution; if ( s.Pixel is null || !mode( s.RenderMode ) ) continue; if ( s.Pixel.Size > size || (s.Pixel.Size == size && Rank( s ) >= Rank( sols[best].Solution )) ) { size = s.Pixel.Size; best = i; } } return best; }

	static bool Same( (ShaderDatabase Db, ShaderDatabase.Solution Solution) a, (ShaderDatabase Db, ShaderDatabase.Solution Solution) b )
	{
		bool Eq( ShaderDatabase da, ShaderDatabase.Permutation pa, ShaderDatabase db, ShaderDatabase.Permutation pb ) => pa is null ? pb is null : pb is not null && da.Bytecode( pa ).SequenceEqual( db.Bytecode( pb ) );
		if ( Eq( a.Db, a.Solution.Pixel, b.Db, b.Solution.Pixel ) ) return true;   // the vertex shader varies with the mesh's layout
		if ( a.Solution.Pixel is null || b.Solution.Pixel is null ) return false;
		return Named( a.Db.Bytecode( a.Solution.Pixel ).ToArray() ) == Named( b.Db.Bytecode( b.Solution.Pixel ).ToArray() );
	}

	// The listing with t#/s#/cb# slots replaced by their RDEF names: two permutations that bind the same
	// resources to different slots produce the same HLSL once names are used.
	public static string Named( byte[] code )
	{
		var d = Dxbc.Read( code );
		var tex = new Dictionary<uint, string>(); var smp = new Dictionary<uint, string>(); var cb = new Dictionary<uint, string>();
		foreach ( var b in d.Resources?.Bindings ?? new() )
		{
			var map = b.Type == 3 ? smp : b.Type == 0 ? cb : b.Type is 4 or 6 or 8 or 9 or 10 or 11 ? null : tex;
			if ( map is null ) continue;
			for ( uint k = 0; k < Math.Max( 1u, b.BindCount ); k++ ) map.TryAdd( b.BindPoint + k, b.BindCount > 1 ? $"{b.Name}[{k}]" : System.Text.RegularExpressions.Regex.Replace( b.Name, @"^sampler\d+$", "sampler" ) );
		}
		var text = string.Join( "\n", DxbcText.Listing( d ).Split( '\n' ).Where( l => !l.StartsWith( "//" ) ) );
		return System.Text.RegularExpressions.Regex.Replace( text, @"\b(t|s|cb)(\d+)\b", m =>
		{
			uint n = uint.Parse( m.Groups[2].Value );
			var map = m.Groups[1].Value == "t" ? tex : m.Groups[1].Value == "s" ? smp : cb;
			return map.TryGetValue( n, out var name ) ? $"<{name}>" : m.Value;
		} );
	}

	public static void Run( FrostbiteFileSystem fs, string manifest )
	{
		var lib = Lib.Load( fs );
		int same = 0, total = 0, equivalent = 0; var diffs = new Dictionary<string, List<string>>();
		foreach ( var l in File.ReadAllLines( manifest ).Skip( 1 ) )
		{
			var c = l.Split( ',' ).Select( x => x.Trim( '"', '\uFEFF' ) ).ToArray();
			if ( !lib.TryGet( c[0], out var sols ) ) continue;
			Type = lib.ShaderTypes[ShaderDatabase.HashName( c[0] )];
			total++;
			var (idx, mode) = Choose( sols );
			int want = int.Parse( c[2] );
			if ( idx == want ) { same++; continue; }
			// an equivalent pick: the same pixel and vertex bytecode
			if ( want < sols.Count && Same( sols[idx], sols[want] ) ) { same++; equivalent++; continue; }
			var got = sols[idx].Solution; var w = want < sols.Count ? sols[want].Solution : null;
			string k = $"manifest {c[3]}/rm{c[4]} vs rule {mode}/rm{got.RenderMode}";
			if ( !diffs.TryGetValue( k, out var list ) ) diffs[k] = list = new();
			list.Add( $"{c[1]} (#{want} {w?.Pixel?.Size}B vs #{idx} {got.Pixel?.Size}B)" );
		}
		Console.WriteLine( $"{same} of {total} manifest rows chosen by the rule ({equivalent} of them an equivalent permutation: identical bytecode)" );
		foreach ( var (k, v) in diffs.OrderByDescending( d => d.Value.Count ) ) Console.WriteLine( $"{v.Count,4}  {k}: {string.Join( ", ", v.Take( 4 ) )}" );
	}
}

static class TieInspect
{
	public static void Run( FrostbiteFileSystem fs, string asset, int size )
	{
		var lib = Lib.Load( fs );
		if ( !lib.TryGet( asset, out var sols ) ) return;
		for ( int i = 0; i < sols.Count; i++ )
		{
			var s = sols[i].Solution;
			if ( s.Pixel?.Size != size ) continue;
			var dx = Dxbc.Read( sols[i].Db.Bytecode( s.Pixel ) );
			string ins = string.Join( " ", dx.Inputs.Select( e => $"{e.SemanticName}{e.SemanticIndex}:{e.Mask:X}" ) );
			Console.WriteLine( $"#{i,-4} rm{s.RenderMode} inst {s.InstancingMethod} skin {s.SkinningMethod} geom 0x{s.GeometryDeclarationHash:x8} vs {s.Vertex?.Size} si1 {Convert.ToHexString( s.StateInfo1 )} ps-hash {Convert.ToHexString( System.Security.Cryptography.SHA1.HashData( sols[i].Db.Bytecode( s.Pixel ) ) )[..8]}  in: {ins}" );
		}
	}
}

static class DeriveLists
{
	// Derive ShaderLift's curated side lists from the database and compare them with the hand-made ones.
	static readonly string[] Engine =
	{
		"lightMap", "forwardShading", "outdoorLight", "lightProbe", "horizonScattering", "fogSky",
		"normalBasis", "acosLUT", "transmittance", "aerialPerspective", "bestFitNormal", "lightShaft",
		"depthBuffer", "instanceVectorBuffer", "dxVectorBuffer", "shadowmap", "Shadow", "ssao", "envmap",
		"localIBL", "IES", "cloudShadow", "gbuffer", "GBuffer", "skyCube", "sky", "fog",
	};
	static bool IsEngine( string n ) => Engine.Any( e => n.Contains( e, StringComparison.OrdinalIgnoreCase ) );

	static HashSet<string> Inputs( (ShaderDatabase Db, ShaderDatabase.Solution Solution) x )
	{
		var d = Dxbc.Read( x.Db.Bytecode( x.Solution.Pixel ).ToArray() );
		var set = new HashSet<string>();
		foreach ( var b in d.Resources?.Bindings ?? new() ) if ( b.Type is 2 && !IsEngine( b.Name ) ) set.Add( b.Name );
		return set;
	}
	static bool Binds( (ShaderDatabase Db, ShaderDatabase.Solution Solution) x, string name ) => Dxbc.Read( x.Db.Bytecode( x.Solution.Pixel ).ToArray() ).Resources?.Bindings.Any( b => b.Name == name ) == true;

	public static void Run( FrostbiteFileSystem fs, string dir )
	{
		var lib = Lib.Load( fs );
		SelectionCheck.Variant = 4;
		var add = new SortedSet<string>(); var lms = new SortedSet<string>(); var dist = new SortedDictionary<string, int>(); var comp = new SortedDictionary<string, (int, string)>();
		var leafs = new List<(string Leaf, List<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> Sols)>();
		foreach ( var l in File.ReadAllLines( Path.Combine( dir, "_manifest.csv" ) ).Skip( 1 ) )
		{
			var c = l.Split( ',' ).Select( x => x.Trim( '"', '\uFEFF' ) ).ToArray();
			if ( !lib.TryGet( c[0], out var sols ) ) continue;
			SelectionCheck.Type = lib.ShaderTypes[ShaderDatabase.HashName( c[0] )];
			var (main, mode) = SelectionCheck.Choose( sols );
			string leaf = c[1];
			if ( mode == "stub" ) add.Add( leaf );
			if ( Binds( sols[main], "g_lmsAlbedoTexture" ) ) lms.Add( leaf + $" (rm{sols[main].Solution.RenderMode})" );
			int d13 = -1, sz = -1; for ( int i = 0; i < sols.Count; i++ ) if ( sols[i].Solution.RenderMode == 13 && sols[i].Solution.Pixel?.Size >= sz ) { sz = sols[i].Solution.Pixel.Size; d13 = i; }
			if ( d13 >= 0 ) dist[leaf] = d13;
			if ( new[] { "SS_ElysiumLogo_01", "SS_ElysiumMonitor_01", "SS_CS06_Monitor_BN01", "SS_GridnodeTerminalInt_PrisonerX_01", "SS_DecalEmissive" }.Contains( leaf ) ) Console.WriteLine( $"  ?? {leaf} t{SelectionCheck.Type:X8} main #{main} {mode} rm{sols[main].Solution.RenderMode} " + string.Join( " ", Enumerable.Range( 0, sols.Count ).Where( i => sols[i].Solution.Pixel is not null ).Select( i => $"#{i}:rm{sols[i].Solution.RenderMode}:{sols[i].Solution.Pixel.Size}:{Inputs( sols[i] ).Count}" ) ) );
			if ( mode == "deferred" && ((SelectionCheck.Type >> 16) & 8) != 0 )
			{
				var have = Inputs( sols[main] );
				int best = -1; int bestExtra = 0; string kind = null;
				for ( int i = 0; i < sols.Count; i++ )
				{
					var s = sols[i].Solution; if ( s.Pixel is null || s.RenderMode is not (0 or 1) ) continue;
					int extra = Inputs( sols[i] ).Count( n => !have.Contains( n ) );
					if ( extra > bestExtra || (extra == bestExtra && extra > 0 && s.Pixel.Size >= sols[best].Solution.Pixel.Size) ) { best = i; bestExtra = extra; kind = s.RenderMode == 0 ? "glass" : "emissive"; }
				}
				if ( best >= 0 ) comp[leaf] = (best, kind);
				if ( best >= 0 ) Console.WriteLine( $"  extra {leaf} t{SelectionCheck.Type:X8} #{best} rm{sols[best].Solution.RenderMode}: " + string.Join( " ", Inputs( sols[best] ).Where( n => !have.Contains( n ) ) ) );
			}
		}
		void Compare( string name, IEnumerable<string> mine, IEnumerable<string> theirs )
		{
			var a = mine.ToHashSet(); var b = theirs.ToHashSet();
			Console.WriteLine( $"{name}: derived {a.Count}, curated {b.Count}, both {a.Intersect( b ).Count()}" );
			Console.WriteLine( "  only derived: " + string.Join( ", ", a.Except( b ).Take( 40 ) ) );
			Console.WriteLine( "  only curated: " + string.Join( ", ", b.Except( a ) ) );
		}
		Compare( "additive", add, File.ReadAllLines( Path.Combine( dir, "_additive_emissive.txt" ) ).Where( x => x.Length > 0 ) );
		Console.WriteLine( "lms readers (main pass): " + string.Join( ", ", lms ) );
		Compare( "distortion", dist.Keys, File.ReadAllLines( Path.Combine( dir, "_distortion.csv" ) ).Skip( 1 ).Select( x => x.Split( ',' )[0] ) );
		Compare( "companions", comp.Keys, File.ReadAllLines( Path.Combine( dir, "_companions.csv" ) ).Skip( 1 ).Select( x => x.Split( ',' )[0] ) );
		foreach ( var x in File.ReadAllLines( Path.Combine( dir, "_companions.csv" ) ).Skip( 1 ) )
		{
			var c = x.Split( ',' ); if ( !comp.TryGetValue( c[0], out var m ) ) continue;
			if ( m.Item1 != int.Parse( c[1] ) || m.Item2 != c[2] ) Console.WriteLine( $"  {c[0]}: curated #{c[1]} {c[2]}, derived #{m.Item1} {m.Item2}" );
		}
	}
}

static class Rm11Census
{
	// How many shaders carry a ForwardEmissive (rm11) pass, and how many of those passes do any work.
	public static void Run( FrostbiteFileSystem fs, string dir )
	{
		var lib = Lib.Load( fs ); int with = 0, literal = 0, real = 0; var realNames = new List<string>(); var curated = File.ReadAllLines( Path.Combine( dir, "_companions.csv" ) ).Skip( 1 ).Select( x => x.Split( ',' )[0] ).ToHashSet();
		int curatedReal = 0;
		foreach ( var l in File.ReadAllLines( Path.Combine( dir, "_manifest.csv" ) ).Skip( 1 ) )
		{
			var c = l.Split( ',' ).Select( x => x.Trim( '"', '\uFEFF' ) ).ToArray();
			if ( !lib.TryGet( c[0], out var sols ) ) continue;
			var r = sols.Where( s => s.Solution.RenderMode == 11 && s.Solution.Pixel is not null ).ToList();
			if ( r.Count == 0 ) continue; with++;
			bool allLit = r.All( s => Dxbc.Read( s.Db.Bytecode( s.Solution.Pixel ).ToArray() ).Instructions.Where( i => i.Operands.Count > 0 && i.Operands[0].Type == Dxbc.OperandType.Output && !i.Name.StartsWith( "dcl_" ) ).All( i => i.Name == "mov" && i.Operands[1].Type == Dxbc.OperandType.Immediate32 ) );
			if ( allLit ) literal++; else { real++; realNames.Add( c[1] ); if ( curated.Contains( c[1] ) ) curatedReal++; }
		}
		Console.WriteLine( $"{with} shaders have an rm11 pass: {literal} write only literals, {real} compute (curated companions among them: {curatedReal} of {curated.Count})" );
		Console.WriteLine( string.Join( ", ", realNames.Take( 120 ) ) );
	}
}

static class Rm11Write
{
	// For every manifest shader with a ForwardEmissive (rm11) pass: write the largest rm11 permutation's PS and VS HLSL
	// into psDir / vsDir and a _companions.csv naming them, keeping the curated non-emissive (glass) rows.
	public static void Run( FrostbiteFileSystem fs, string manifestDir, string psDir, string vsDir )
	{
		var lib = Lib.Load( fs ); var rows = new List<string> { "leaf,permutation,kind" };
		foreach ( var l in File.ReadAllLines( Path.Combine( manifestDir, "_companions.csv" ) ).Skip( 1 ) ) if ( !l.EndsWith( ",emissive" ) ) rows.Add( l );
		int n = 0;
		foreach ( var l in File.ReadAllLines( Path.Combine( manifestDir, "_manifest.csv" ) ).Skip( 1 ) )
		{
			var c = l.Split( ',' ).Select( x => x.Trim( '"', '\uFEFF' ) ).ToArray();
			if ( !lib.TryGet( c[0], out var sols ) ) continue;
			int best = -1, size = -1;
			for ( int i = 0; i < sols.Count; i++ ) { var s = sols[i].Solution; if ( s.RenderMode == 11 && s.Pixel is not null && s.Pixel.Size >= size ) { size = s.Pixel.Size; best = i; } }
			if ( best < 0 ) continue;
			var (db, sol) = sols[best];
			File.WriteAllText( Path.Combine( psDir, $"{c[1]}__p{best}.hlsl" ), "// ---- Written by the Catalyst mount's DXBC -> HLSL writer\n\n" + DxbcHlsl.Write( Dxbc.Read( db.Bytecode( sol.Pixel ).ToArray() ), out _ ) );
			if ( sol.Vertex is not null ) File.WriteAllText( Path.Combine( vsDir, $"{c[1]}__p{best}.vs.hlsl" ), "// ---- Written by the Catalyst mount's DXBC -> HLSL writer\n\n" + DxbcHlsl.Write( Dxbc.Read( db.Bytecode( sol.Vertex ).ToArray() ), out _ ) );
			rows.Add( $"{c[1]},{best},emissive" ); n++;
		}
		File.WriteAllLines( Path.Combine( psDir, "_companions.csv" ), rows );
		Console.WriteLine( $"{n} rm11 companions written" );
	}
}

static class GenLists
{
	// Everything ShaderLift used to take from hand-curated files, generated from the shader database by rule:
	// _manifest.csv (main permutation), _companions.csv (rm11 emissive passes, dual-source glass edges),
	// _additive_emissive.txt (main is the emissive pass), _distortion.csv (rm13), _lms_unbound.txt; plus the
	// mount's PS/VS HLSL for every permutation named. The shader list is the old manifest's (the set placed materials use).
	const string Header = "// ---- Written by the Catalyst mount's DXBC -> HLSL writer\n\n";
	public static void Run( FrostbiteFileSystem fs, string oldDir, string ps, string vs )
	{
		Directory.CreateDirectory( ps ); Directory.CreateDirectory( vs );
		var lib = Lib.Load( fs );
		SelectionCheck.Variant = 5;
		var manifest = new List<string> { "\"shader\",\"leaf\",\"permutation\",\"mode\",\"renderMode\",\"psSize\",\"file\"" };
		var comp = new List<string> { "leaf,permutation,kind" }; var dist = new List<string> { "leaf,permutation" };
		var add = new List<string>(); var lms = new List<string>();
		void Write( string leaf, int perm, (ShaderDatabase Db, ShaderDatabase.Solution Solution) x )
		{
			File.WriteAllText( Path.Combine( ps, $"{leaf}__p{perm}.hlsl" ), Header + DxbcHlsl.Write( Dxbc.Read( x.Db.Bytecode( x.Solution.Pixel ).ToArray() ), out _ ) );
			if ( x.Solution.Vertex is not null ) File.WriteAllText( Path.Combine( vs, $"{leaf}__p{perm}.vs.hlsl" ), Header + DxbcHlsl.Write( Dxbc.Read( x.Db.Bytecode( x.Solution.Vertex ).ToArray() ), out _ ) );
		}
		int Largest( List<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> sols, Func<ShaderDatabase.Solution, bool> f ) { int b = -1, sz = -1; for ( int i = 0; i < sols.Count; i++ ) { var s = sols[i].Solution; if ( s.Pixel is not null && f( s ) && (s.Pixel.Size > sz || (s.Pixel.Size == sz && SelectionCheck.Rank( s ) >= SelectionCheck.Rank( sols[b].Solution ))) ) { sz = s.Pixel.Size; b = i; } } return b; }
		foreach ( var l in File.ReadAllLines( Path.Combine( oldDir, "_manifest.csv" ) ).Skip( 1 ) )
		{
			var c = l.Split( ',' ).Select( x => x.Trim( '"', '\uFEFF' ) ).ToArray();
			if ( !lib.TryGet( c[0], out var sols ) ) continue;
			uint type = lib.ShaderTypes[ShaderDatabase.HashName( c[0] )]; int kind = (int)(type & 0xFF);
			SelectionCheck.Type = type;
			var (main, mode) = SelectionCheck.Choose( sols );
			var m = sols[main].Solution; string leaf = c[1];
			manifest.Add( $"\"{c[0]}\",\"{leaf}\",\"{main}\",\"{(mode == "stub" ? "forward" : mode)}\",\"{m.RenderMode}\",\"{m.Pixel.Size}\",\"{leaf}__p{main}.hlsl\"" );
			Write( leaf, main, sols[main] );
			if ( m.RenderMode == 11 ) add.Add( leaf );
			else if ( Largest( sols, s => s.RenderMode == 11 ) is int e and >= 0 ) { comp.Add( $"{leaf},{e},emissive" ); Write( leaf, e, sols[e] ); }
			if ( kind == 6 && m.RenderMode is >= 3 and <= 10 && Largest( sols, s => s.RenderMode == 0 ) is int g and >= 0 )
			{
				int outs = Dxbc.Read( sols[g].Db.Bytecode( sols[g].Solution.Pixel ).ToArray() ).Outputs.Count;
				Console.WriteLine( $"  edge {leaf}: deferred main, rm0 #{g} with {outs} outputs" );
				comp.Add( $"{leaf},{g},edge" ); Write( leaf, g, sols[g] );   // TransparentEdge: the forward pass draws the edges the G-buffer pass cuts away
			}
			if ( Largest( sols, s => s.RenderMode == 13 ) is int d and >= 0 ) { dist.Add( $"{leaf},{d}" ); Write( leaf, d, sols[d] ); }
			if ( Dxbc.Read( sols[main].Db.Bytecode( m.Pixel ).ToArray() ).Resources?.Bindings.Any( b => b.Name == "texture_g_lmsAlbedoTexture" ) == true )
				Console.WriteLine( $"  lms {leaf}: kind {kind} rm{m.RenderMode}" + (kind == 6 && m.RenderMode == 0 ? " -> unbound" : "") );
			if ( Dxbc.Read( sols[main].Db.Bytecode( m.Pixel ).ToArray() ).Resources?.Bindings.Any( b => b.Name == "texture_g_lmsAlbedoTexture" ) == true && kind == 6 && m.RenderMode == 0 ) lms.Add( leaf );
		}
		File.WriteAllLines( Path.Combine( ps, "_manifest.csv" ), manifest );
		File.WriteAllLines( Path.Combine( ps, "_companions.csv" ), comp );
		File.WriteAllLines( Path.Combine( ps, "_distortion.csv" ), dist );
		File.WriteAllLines( Path.Combine( ps, "_additive_emissive.txt" ), add );
		File.WriteAllLines( Path.Combine( ps, "_lms_unbound.txt" ), lms );
		Console.WriteLine( $"manifest {manifest.Count - 1}, companions {comp.Count - 1}, distortion {dist.Count - 1}, additive {add.Count}, lms {lms.Count}" );
	}
}

static class LiftMount
{
	// The mount's ShaderLift inputs, run through the shared lifter offline. With "borrow", the three inputs the mount
	// cannot have (me_glass's material scan, its texture files, Frosty's interface dumps) come from C:\FrostbitePort,
	// so the output can be compared byte for byte with the file-based tool's run on the same decompiles.
	sealed class Borrow : Frostbite3.ShaderLift.ILiftInputs
	{
		public Frostbite3.ShaderLift.ILiftInputs Inner;
		public string[] Lines( string kind, string name )
		{
			if ( kind == "dump" ) { var p = Path.Combine( "C:/FrostbitePort/dumps", name + "_shaderdump.txt" ); return File.Exists( p ) ? File.ReadAllLines( p ) : null; }
			if ( kind == "textures" ) { var p = Path.Combine( "C:/FrostbitePort/harvest", name ); return File.Exists( p ) ? File.ReadAllLines( p ) : null; }
			return Inner.Lines( kind, name );
		}
		public bool AssetExists( string rel ) => File.Exists( Path.Combine( Environment.GetEnvironmentVariable( "MEC_PROBE_ASSETS" ) ?? ".", rel.Replace( '/', '\\' ) ) );
		public void Log( string line ) => Inner.Log( line );
	}

	public static void Run( FrostbiteFileSystem fs, string outDir, bool borrow, bool all, bool every = false )
	{
		fs.BuildGuidIndex();
		var lib = CatalystLiftInputs.LoadLibrary( fs );
		var shaders = every ? fs.Ebx.Keys.Where( n => lib.TryGet( n, out _ ) ).ToList()
			: File.ReadAllLines( "C:/FrostbitePort/decompiled/_manifest.csv" ).Skip( 1 ).Select( l => l.Split( ',' )[0].Trim( '"', '\uFEFF' ) ).ToList();
		var sw = System.Diagnostics.Stopwatch.StartNew();
		var mats = new MaterialLibrary( fs ); mats.Build();
		Frostbite3.ShaderLift.ILiftInputs inputs = new CatalystLiftInputs( fs, lib, shaders, mats, Console.WriteLine );
		Console.WriteLine( $"lists built in {sw.ElapsedMilliseconds} ms" );
		if ( borrow ) inputs = new Borrow { Inner = inputs };
		if ( Environment.GetEnvironmentVariable( "LIFT_FOG" ) == "1" && inputs is CatalystLiftInputs fogInputs )
		{
			// the mount's fog, as FrostbiteShaders sets it up: shared include from the mount's Assets
			Frostbite3.ShaderLift.LiftContext.CatalystFog = true;
			Frostbite3.ShaderLift.LiftContext.EngineFeatures = true; Frostbite3.ShaderLift.LiftContext.Lightmap = true; Frostbite3.ShaderLift.LiftContext.RuntimeArrays = true; Frostbite3.ShaderLift.LiftContext.InteriorGlow = true;
			fogInputs.IncludeResolver = n => File.Exists( "../../Assets/shaders/" + n ) ? File.ReadAllLines( "../../Assets/shaders/" + n ) : null;
		}
		Frostbite3.ShaderLift.LiftContext.Inputs = inputs; Frostbite3.ShaderLift.LiftContext.All = all; Frostbite3.ShaderLift.LiftContext.Reset();
		var sources = Frostbite3.ShaderLift.LiftContext.LoadSources( null );
		var t0 = sw.ElapsedMilliseconds; inputs.Lines( "textures", "material_textures.csv" ); inputs.Lines( "textures", "texture_formats.csv" ); Console.WriteLine( $"texture tables in {sw.ElapsedMilliseconds - t0} ms" );
		var harvest = new Frostbite3.ShaderLift.Harvest();
		int ok = 0;
		foreach ( var s in sources )
		{
			try
			{
				var r = Frostbite3.ShaderLift.Lifter.Lift( s, harvest );
				if ( r == null ) { Console.WriteLine( "NOT LIFTED " + s.Leaf ); continue; }
				string path = Path.Combine( outDir, r.RelPath.Replace( '/', '\\' ) );
				Directory.CreateDirectory( Path.GetDirectoryName( path ) );
				File.WriteAllText( path, Frostbite3.ShaderLift.LiftContext.Flatten( r.Text ) );
				ok++;
			}
			catch ( Exception ex ) { Console.WriteLine( "LIFT FAILED " + s.Leaf + ": " + ex.Message ); }
		}
		if ( every && inputs is CatalystLiftInputs cli )
			foreach ( var asset in shaders )
			{
				if ( !cli.Focus( asset ) ) continue;   // the shaders that share a leaf with one already lifted
				Frostbite3.ShaderLift.LiftContext.ResetLists();
				foreach ( var s in Frostbite3.ShaderLift.LiftContext.LoadSources( "^" + System.Text.RegularExpressions.Regex.Escape( cli.LeafOf( asset ) ) + "$" ) )
				{
					var r = Frostbite3.ShaderLift.Lifter.Lift( s, harvest ); if ( r == null ) continue;
					string path = Path.Combine( outDir, r.RelPath.Replace( '/', '\\' ) );
					Directory.CreateDirectory( Path.GetDirectoryName( path ) );
					File.WriteAllText( path, Frostbite3.ShaderLift.LiftContext.Flatten( r.Text ) ); ok++;
				}
			}
		Console.WriteLine( $"lifted {ok} of {sources.Count} in {sw.ElapsedMilliseconds} ms" );
	}
}

static class DumpCompare
{
	// The mount's generated interface record against Frosty's dumps, for every manifest shader.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var lib = CatalystLiftInputs.LoadLibrary( fs );
		var rows = File.ReadAllLines( "C:/FrostbitePort/decompiled/_manifest.csv" ).Skip( 1 ).Select( l => l.Split( ',' ).Select( x => x.Trim( '"', '\uFEFF' ) ).ToArray() ).ToList();
		var inputs = new CatalystLiftInputs( fs, lib, rows.Select( r => r[0] ) );
		int same = 0, diff = 0, none = 0; var kinds = new Dictionary<string, int>();
		foreach ( var r in rows )
		{
			var p = Path.Combine( "C:/FrostbitePort/dumps", r[1] + "_shaderdump.txt" );
			if ( !File.Exists( p ) ) { none++; continue; }
			var want = File.ReadAllLines( p ).SkipWhile( l => !l.Contains( "permutation pair(s)" ) ).TakeWhile( l => !l.StartsWith( "Do the material" ) ).ToList();
			while ( want.Count > 0 && want[^1].Length == 0 ) want.RemoveAt( want.Count - 1 );
			var got = (inputs.Lines( "dump", r[1] ) ?? Array.Empty<string>()).ToList();
			while ( got.Count > 0 && got[^1].Length == 0 ) got.RemoveAt( got.Count - 1 );
			if ( want.SequenceEqual( got ) ) { same++; continue; }
			diff++;
			for ( int i = 0; i < Math.Max( want.Count, got.Count ); i++ )
			{
				string a = i < want.Count ? want[i] : "<end>", b = i < got.Count ? got[i] : "<end>";
				if ( a == b ) continue;
				string k = System.Text.RegularExpressions.Regex.Replace( a.Trim(), @"[\d.\-]+", "N" ); if ( k.Length > 60 ) k = k[..60];
				kinds[k] = kinds.GetValueOrDefault( k ) + 1;
				if ( diff <= 4 ) Console.WriteLine( $"  {r[1]} line {i}: want [{a}] got [{b}]" );
				break;
			}
		}
		Console.WriteLine( $"{same} identical, {diff} differ, {none} without a dump" );
		foreach ( var (k, n) in kinds.OrderByDescending( x => x.Value ).Take( 12 ) ) Console.WriteLine( $"  {n,4}  {k}" );
	}
}

static class IconColour
{
	// The most common opaque colours of a texture's top mip, as stored (sRGB bytes for an sRGB format).
	public static void Run( FrostbiteFileSystem fs, string name )
	{
		fs.BuildGuidIndex();
		var (data, h, fmt, slices, mips) = fs.ReadTextureArray( name );
		var f = TextureFormats.FromRenderFormat( h.PixelFormat ).Value;
		long per = TextureFormats.MipBytes( f, h.Width, h.Height );
		string n = f.Name.ToUpperInvariant();
		var cf = n.Contains( "BC7" ) ? BCnEncoder.Shared.CompressionFormat.Bc7 : n.Contains( "BC1" ) ? BCnEncoder.Shared.CompressionFormat.Bc1WithAlpha : n.Contains( "BC3" ) ? BCnEncoder.Shared.CompressionFormat.Bc3 : n.Contains( "BC2" ) ? BCnEncoder.Shared.CompressionFormat.Bc2 : BCnEncoder.Shared.CompressionFormat.Rgba;
		var px = new BCnEncoder.Decoder.BcDecoder().DecodeRaw( data.AsSpan( 0, (int)per ).ToArray(), h.Width, h.Height, cf );
		Console.WriteLine( $"{name}: {h.Width}x{h.Height} {f.Name}" );
		foreach ( var g in px.Where( p => p.a > 250 ).GroupBy( p => (p.r, p.g, p.b) ).OrderByDescending( g => g.Count() ).Take( 6 ) )
			Console.WriteLine( $"  #{g.Key.r:X2}{g.Key.g:X2}{g.Key.b:X2}  {g.Count()} px" );
	}
}

static class IconFrames
{
	// Per frame of ui/texturemappings/activityicon: the frame rectangle and the bounding box of its red pixels, relative to it.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		var (data, h, fmt, slices, mips) = fs.ReadTextureArray( "ui/texturemappings/activityiconwin32" );
		var f = TextureFormats.FromRenderFormat( h.PixelFormat ).Value;
		var px = new BCnEncoder.Decoder.BcDecoder().DecodeRaw( data.AsSpan( 0, (int)TextureFormats.MipBytes( f, h.Width, h.Height ) ).ToArray(), h.Width, h.Height, BCnEncoder.Shared.CompressionFormat.Bc3 );
		var root = fs.ReadEbx( "ui/texturemappings/activityicon" ).Root;
		int i = 0;
		foreach ( EbxObject info in root.List( "TextureInfos" ) )
		{
			var mn = info.Get<EbxObject>( "MinUv" ); var mx = info.Get<EbxObject>( "MaxUv" );
			double fx0 = mn.Get<float>( "x" ) * h.Width, fy0 = mn.Get<float>( "y" ) * h.Height, fx1 = mx.Get<float>( "x" ) * h.Width, fy1 = mx.Get<float>( "y" ) * h.Height;
			int x0 = (int)Math.Round( fx0 ), y0 = (int)Math.Round( fy0 ), x1 = (int)Math.Round( fx1 ), y1 = (int)Math.Round( fy1 );
			int rx0 = 999, ry0 = 999, rx1 = -1, ry1 = -1, opaque = 0;
			for ( int y = y0 - 3; y < y1 + 3; y++ ) for ( int x = x0 - 3; x < x1 + 3; x++ )
			{
				var p = px[y * h.Width + x];
				if ( p.a < 128 ) continue;
				if ( x >= x0 && x < x1 && y >= y0 && y < y1 ) opaque++;
				rx0 = Math.Min( rx0, x - x0 ); ry0 = Math.Min( ry0, y - y0 ); rx1 = Math.Max( rx1, x - x0 ); ry1 = Math.Max( ry1, y - y0 );
			}
			Console.WriteLine( $"frame {i++,2}: uv px ({fx0:0.###},{fy0:0.###})-({fx1:0.###},{fy1:0.###})  opaque bbox x {rx0}..{rx1} y {ry0}..{ry1}" );
		}
	}
}

static class EnlightenTags
{
	// Census of Geomerics four-character tags ("GE" + two capitals) in every EnlightenDatabase res: how often each occurs,
	// in how many files, and in what order they appear in one sample file.
	public static void Run( FrostbiteFileSystem fs, string sample )
	{
		var count = new Dictionary<string, int>(); var files = new Dictionary<string, int>();
		long bytes = 0;
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ) )
		{
			var d = fs.Read( r ); bytes += d.Length;
			var seen = new HashSet<string>();
			for ( int i = 0; i + 4 <= d.Length; i++ )
			{
				if ( d[i] != 'G' || d[i + 1] != 'E' || d[i + 2] < 'A' || d[i + 2] > 'Z' || d[i + 3] < 'A' || d[i + 3] > 'Z' ) continue;
				// a tag sits on a 4-byte boundary and is followed by a small version number
				if ( i % 4 != 0 || i + 8 > d.Length || BitConverter.ToUInt32( d, i + 4 ) > 64 ) continue;
				string t = System.Text.Encoding.ASCII.GetString( d, i, 4 );
				count[t] = count.GetValueOrDefault( t ) + 1; seen.Add( t );
			}
			foreach ( var t in seen ) files[t] = files.GetValueOrDefault( t ) + 1;
		}
		Console.WriteLine( $"{bytes / 1048576} MB in EnlightenDatabase res" );
		foreach ( var (t, n) in count.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"  {t}  x{n} in {files[t]} files" );
		var s = fs.Read( fs.Res.Values.First( r => r.Name == sample ) );
		var order = new List<string>();
		for ( int i = 0; i + 8 <= s.Length; i += 4 )
			if ( s[i] == 'G' && s[i + 1] == 'E' && s[i + 2] is >= (byte)'A' and <= (byte)'Z' && s[i + 3] is >= (byte)'A' and <= (byte)'Z' && BitConverter.ToUInt32( s, i + 4 ) <= 64 )
				order.Add( $"{System.Text.Encoding.ASCII.GetString( s, i, 4 )}v{BitConverter.ToUInt32( s, i + 4 )}@{i:X}" );
		Console.WriteLine( $"{sample}: {order.Count} tags: " + string.Join( " ", order.Take( 60 ) ) );
	}
}

static class EnlightenHeaders
{
	// The first words after each tag in one file, as u32 and as float, two of each tag type.
	public static void Run( FrostbiteFileSystem fs, string name, int words )
	{
		var d = fs.Read( fs.Res.Values.First( r => r.Name == name ) );
		var shown = new Dictionary<string, int>();
		for ( int i = 0; i + 8 <= d.Length; i += 4 )
		{
			if ( !(d[i] == 'G' && d[i + 1] == 'E' && d[i + 2] is >= (byte)'A' and <= (byte)'Z' && d[i + 3] is >= (byte)'A' and <= (byte)'Z' && BitConverter.ToUInt32( d, i + 4 ) <= 64) ) continue;
			string t = System.Text.Encoding.ASCII.GetString( d, i, 4 );
			if ( shown.GetValueOrDefault( t ) >= 2 ) continue;
			shown[t] = shown.GetValueOrDefault( t ) + 1;
			var u = Enumerable.Range( 0, words ).Where( k => i + 4 * k + 4 <= d.Length ).Select( k => BitConverter.ToUInt32( d, i + 4 * k ) ).ToList();
			Console.WriteLine( $"{t} @{i:X}: " + string.Join( " ", u.Skip( 1 ).Select( x => x < 0x01000000 ? x.ToString() : BitConverter.Int32BitsToSingle( (int)x ).ToString( "0.###", System.Globalization.CultureInfo.InvariantCulture ) + "f" ) ) );
		}
	}
}

static class EnlightenGesg
{
	// Check the GESG (RadSystemCore) header layout on every block: u32 tag, u32 version, u32 records, u32 K, 2 x (u16,u16),
	// u32 S, u32 P, then records x {u16 A, u16 B, u16 C, u16 one, u32 K2, u32 offset}. Report what holds.
	public static void Run( FrostbiteFileSystem fs )
	{
		int blocks = 0, kSame = 0, oneAlways = 0, offsetsRise = 0, sIs4P = 0, recsFit = 0;
		var sumA = new List<(int A, int Pix)>(); var ratio = new List<double>();
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ) )
		{
			var d = fs.Read( r );
			var tags = new List<int>();
			for ( int i = 0; i + 8 <= d.Length; i += 4 )
				if ( d[i] == 'G' && d[i + 1] == 'E' && d[i + 2] is >= (byte)'A' and <= (byte)'Z' && d[i + 3] is >= (byte)'A' and <= (byte)'Z' && BitConverter.ToUInt32( d, i + 4 ) <= 64 ) tags.Add( i );
			for ( int ti = 0; ti < tags.Count; ti++ )
			{
				int g = tags[ti];
				if ( d[g + 2] != 'S' || d[g + 3] != 'G' ) continue;
				int end = ti + 1 < tags.Count ? tags[ti + 1] : d.Length;
				blocks++;
				uint n = BitConverter.ToUInt32( d, g + 8 ), k = BitConverter.ToUInt32( d, g + 12 );
				uint s = BitConverter.ToUInt32( d, g + 24 ), p = BitConverter.ToUInt32( d, g + 28 );
				if ( s == 4 * p ) sIs4P++;
				bool same = true, one = true, rise = true; uint last = 0; int a = 0;
				for ( int i = 0; i < n && g + 32 + 16 * i + 16 <= d.Length; i++ )
				{
					int rec = g + 32 + 16 * i;
					a += BitConverter.ToUInt16( d, rec );
					if ( BitConverter.ToUInt16( d, rec + 6 ) != 1 ) one = false;
					if ( BitConverter.ToUInt32( d, rec + 8 ) != k ) same = false;
					uint off = BitConverter.ToUInt32( d, rec + 12 );
					if ( off <= last ) rise = false;
					last = off;
				}
				if ( same ) kSame++; if ( one ) oneAlways++; if ( rise ) offsetsRise++;
				if ( g + last < end ) recsFit++;
				sumA.Add( (a, (int)p) );
			}
		}
		Console.WriteLine( $"{blocks} GESG blocks: K repeated in every record {kSame}, u16 'one' always 1 {oneAlways}, offsets rising {offsetsRise}, last offset inside the block {recsFit}, S = 4 x P {sIs4P}" );
		Console.WriteLine( "sum of A vs P (first 12): " + string.Join( ", ", sumA.Take( 12 ).Select( x => $"{x.A}/{x.Pix}" ) ) + $"; sum(A) == P in {sumA.Count( x => x.A == x.Pix )} blocks" );
	}
}

static class EnlightenRecord
{
	// One GESG record's data, as u16: where the strictly rising runs (index lists) are, their lengths and ranges, and the
	// non-rising stretches between them with their value ranges.
	public static void Run( FrostbiteFileSystem fs, string name, int gesgOrdinal, int record )
	{
		var d = fs.Read( fs.Res.Values.First( r => r.Name == name ) );
		int g = -1, seen = 0;
		for ( int i = 0; i + 8 <= d.Length; i += 4 )
			if ( d[i] == 'G' && d[i + 1] == 'E' && d[i + 2] == 'S' && d[i + 3] == 'G' && BitConverter.ToUInt32( d, i + 4 ) <= 64 && seen++ == gesgOrdinal ) { g = i; break; }
		uint n = BitConverter.ToUInt32( d, g + 8 ), k = BitConverter.ToUInt32( d, g + 12 );
		int rec = g + 32 + 16 * record;
		int A = BitConverter.ToUInt16( d, rec ), B = BitConverter.ToUInt16( d, rec + 2 ), C = BitConverter.ToUInt16( d, rec + 4 );
		int start = g + (int)BitConverter.ToUInt32( d, rec + 12 );
		int end = record + 1 < n ? g + (int)BitConverter.ToUInt32( d, rec + 16 + 12 ) : start + 4096;
		Console.WriteLine( $"GESG #{gesgOrdinal} @{g:X}: {n} records, K {k}; record {record}: A {A} B {B} C {C}, data {start - g}..{end - g} ({end - start} bytes)" );
		var u = new List<int>(); for ( int i = start; i + 2 <= end; i += 2 ) u.Add( BitConverter.ToUInt16( d, i ) );
		int p = 0;
		while ( p < u.Count )
		{
			int q = p + 1; while ( q < u.Count && u[q] > u[q - 1] ) q++;
			if ( q - p >= 5 ) { Console.WriteLine( $"  +{2 * p,5} rising x{q - p}: {u[p]}..{u[q - 1]}" ); p = q; continue; }
			int s = p; while ( p < u.Count ) { int r = p + 1; while ( r < u.Count && u[r] > u[r - 1] ) r++; if ( r - p >= 5 ) break; p = r; }
			var seg = u.Skip( s ).Take( p - s ).ToList();
			Console.WriteLine( $"  +{2 * s,5} other x{seg.Count}: min {seg.Min()} max {seg.Max()}  first {string.Join( " ", seg.Take( 12 ) )}" );
		}
	}
}

static class EnlightenCompression
{
	static double Entropy( ReadOnlySpan<byte> b )
	{
		if ( b.Length == 0 ) return 0;
		var c = new int[256]; foreach ( var x in b ) c[x]++;
		double e = 0; foreach ( var n in c ) if ( n > 0 ) { double p = (double)n / b.Length; e -= p * Math.Log2( p ); }
		return e;
	}

	// Entropy by region, and whether any general-purpose decompressor accepts the payload from some aligned offset.
	public static void Run( FrostbiteFileSystem fs, string name )
	{
		var d = fs.Read( fs.Res.Values.First( r => r.Name == name ) );
		int g = -1; for ( int i = 0; i + 8 <= d.Length; i += 4 ) if ( d[i] == 'G' && d[i + 1] == 'E' && d[i + 2] == 'S' && d[i + 3] == 'G' && BitConverter.ToUInt32( d, i + 4 ) <= 64 ) { g = i; break; }
		uint n = BitConverter.ToUInt32( d, g + 8 );
		int start = g + (int)BitConverter.ToUInt32( d, g + 32 + 12 ), end = g + (int)BitConverter.ToUInt32( d, g + 48 + 12 );
		Console.WriteLine( $"record 0 payload {end - start} bytes: entropy {Entropy( d.AsSpan( start, end - start ) ):0.000} bits/byte" );
		for ( int o = 0; o < end - start; o += 512 ) Console.WriteLine( $"  +{o,5}: {Entropy( d.AsSpan( start + o, Math.Min( 512, end - start - o ) ) ):0.00}" );
		// the whole GESG block, all records
		int gEnd = g + (int)BitConverter.ToUInt32( d, g + 32 + 16 * ((int)n - 1) + 12 ) + 4096;
		Console.WriteLine( $"GESG block ~{gEnd - g} bytes: entropy {Entropy( d.AsSpan( g, Math.Min( gEnd, d.Length ) - g ) ):0.000}" );
		// a reference: the same entropy for an LZ4 block of the install and for a BC texture
		int hits = 0;
		for ( int o = start; o < end - 16; o += 2 )
		{
			foreach ( var kind in new[] { "deflate", "zlib", "brotli" } )
			{
				try
				{
					using var src = new MemoryStream( d, o, Math.Min( 65536, d.Length - o ) );
					using Stream z = kind == "deflate" ? new System.IO.Compression.DeflateStream( src, System.IO.Compression.CompressionMode.Decompress )
						: kind == "zlib" ? new System.IO.Compression.ZLibStream( src, System.IO.Compression.CompressionMode.Decompress )
						: new System.IO.Compression.BrotliStream( src, System.IO.Compression.CompressionMode.Decompress );
					var buf = new byte[262144]; int got = 0, r;
					while ( got < buf.Length && (r = z.Read( buf, got, buf.Length - got )) > 0 ) got += r;
					if ( got > 256 && src.Position > 64 ) { hits++; if ( hits <= 10 ) Console.WriteLine( $"  {kind} at +{o - start}: {src.Position} in -> {got} out" ); }
				}
				catch { }
			}
			try
			{
				var outBuf = new byte[16384];
				Lz4.Decompress( d.AsSpan( o, Math.Min( 4096, end - o ) ), outBuf );
				int nz = outBuf.Count( b => b != 0 );
				if ( nz > 2048 ) { hits++; if ( hits <= 10 ) Console.WriteLine( $"  lz4 at +{o - start}: {nz} non-zero bytes out" ); }
			}
			catch { }
		}
		Console.WriteLine( $"decompressor hits: {hits}" );
	}
}

static class EnlightenStride
{
	static double Entropy( IEnumerable<byte> b )
	{
		var c = new int[256]; int t = 0; foreach ( var x in b ) { c[x]++; t++; }
		double e = 0; foreach ( var n in c ) if ( n > 0 ) { double p = (double)n / t; e -= p * Math.Log2( p ); }
		return e;
	}

	// Byte-lane entropy at strides 2..32 over the packed part of every record of the first GESG block (from the first
	// long non-rising stretch on), all records pooled: low-entropy lanes show the element size and layout.
	public static void Run( FrostbiteFileSystem fs, string name, int skip )
	{
		var d = fs.Read( fs.Res.Values.First( r => r.Name == name ) );
		int g = -1; for ( int i = 0; i + 8 <= d.Length; i += 4 ) if ( d[i] == 'G' && d[i + 1] == 'E' && d[i + 2] == 'S' && d[i + 3] == 'G' && BitConverter.ToUInt32( d, i + 4 ) <= 64 ) { g = i; break; }
		int n = (int)BitConverter.ToUInt32( d, g + 8 );
		foreach ( int stride in new[] { 2, 4, 8, 16, 32 } )
		{
			var lanes = Enumerable.Range( 0, stride ).Select( _ => new List<byte>() ).ToArray();
			for ( int r = 0; r + 1 < n; r++ )
			{
				int s = g + (int)BitConverter.ToUInt32( d, g + 32 + 16 * r + 12 ) + skip, e = g + (int)BitConverter.ToUInt32( d, g + 48 + 16 * r + 12 );
				s = (s + 15) & ~15;   // records start 16-aligned
				for ( int i = s; i < e; i++ ) lanes[(i - s) % stride].Add( d[i] );
			}
			Console.WriteLine( $"stride {stride,2}: " + string.Join( " ", lanes.Select( l => Entropy( l ).ToString( "0.0", System.Globalization.CultureInfo.InvariantCulture ) ) ) );
		}
	}
}

static class EnlightenHighByte
{
	public static void Run( FrostbiteFileSystem fs, string name, int skip )
	{
		var d = fs.Read( fs.Res.Values.First( r => r.Name == name ) );
		int g = -1; for ( int i = 0; i + 8 <= d.Length; i += 4 ) if ( d[i] == 'G' && d[i + 1] == 'E' && d[i + 2] == 'S' && d[i + 3] == 'G' && BitConverter.ToUInt32( d, i + 4 ) <= 64 ) { g = i; break; }
		int n = (int)BitConverter.ToUInt32( d, g + 8 );
		var hi = new int[256]; var halfs = new List<float>();
		for ( int r = 0; r + 1 < n; r++ )
		{
			int s = ((g + (int)BitConverter.ToUInt32( d, g + 32 + 16 * r + 12 ) + skip) + 15) & ~15, e = g + (int)BitConverter.ToUInt32( d, g + 48 + 16 * r + 12 );
			for ( int i = s; i + 2 <= e; i += 2 ) { hi[d[i + 1]]++; halfs.Add( (float)BitConverter.ToHalf( d, i ) ); }
		}
		int tot = hi.Sum();
		Console.WriteLine( "high byte, top 24: " + string.Join( " ", Enumerable.Range( 0, 256 ).OrderByDescending( b => hi[b] ).Take( 24 ).Select( b => $"{b:X2}:{100.0 * hi[b] / tot:0.0}%" ) ) );
		// sign and exponent of the values read as half floats
		var exps = halfs.Where( f => float.IsFinite( f ) && f != 0 ).GroupBy( f => (Math.Sign( f ), (int)Math.Floor( Math.Log2( Math.Abs( f ) ) )) ).OrderByDescending( x => x.Count() ).Take( 16 );
		Console.WriteLine( "as half: " + string.Join( " ", exps.Select( x => $"{(x.Key.Item1 < 0 ? "-" : "+")}2^{x.Key.Item2}:{100.0 * x.Count() / halfs.Count:0.0}%" ) ) + $"; zero {100.0 * halfs.Count( f => f == 0 ) / halfs.Count:0.0}%, non-finite {100.0 * halfs.Count( f => !float.IsFinite( f ) ) / halfs.Count:0.0}%" );
	}
}

static class EnlightenNibbles
{
	public static void Run( FrostbiteFileSystem fs, string name, int skip )
	{
		var d = fs.Read( fs.Res.Values.First( r => r.Name == name ) );
		int g = -1; for ( int i = 0; i + 8 <= d.Length; i += 4 ) if ( d[i] == 'G' && d[i + 1] == 'E' && d[i + 2] == 'S' && d[i + 3] == 'G' && BitConverter.ToUInt32( d, i + 4 ) <= 64 ) { g = i; break; }
		int n = (int)BitConverter.ToUInt32( d, g + 8 );
		var lo = new int[16]; var hi = new int[16]; var bits = new int[8]; long bytes = 0;
		var pos = Enumerable.Range( 0, 4 ).Select( _ => new int[16] ).ToArray();
		for ( int r = 0; r + 1 < n; r++ )
		{
			int s = ((g + (int)BitConverter.ToUInt32( d, g + 32 + 16 * r + 12 ) + skip) + 15) & ~15, e = g + (int)BitConverter.ToUInt32( d, g + 48 + 16 * r + 12 );
			for ( int i = s; i < e; i++ )
			{
				lo[d[i] & 15]++; hi[d[i] >> 4]++; bytes++;
				for ( int b = 0; b < 8; b++ ) if ( (d[i] >> b & 1) != 0 ) bits[b]++;
				pos[(i - s) % 2 * 2][d[i] & 15]++; pos[(i - s) % 2 * 2 + 1][d[i] >> 4]++;
			}
		}
		string H( int[] c ) { long t = c.Sum(); return string.Join( " ", Enumerable.Range( 0, 16 ).Select( v => $"{v:X}:{100.0 * c[v] / t:0}" ) ); }
		Console.WriteLine( $"{bytes} bytes" );
		Console.WriteLine( "nibble 0 (low of byte 0):  " + H( pos[0] ) );
		Console.WriteLine( "nibble 1 (high of byte 0): " + H( pos[1] ) );
		Console.WriteLine( "nibble 2 (low of byte 1):  " + H( pos[2] ) );
		Console.WriteLine( "nibble 3 (high of byte 1): " + H( pos[3] ) );
		Console.WriteLine( "bit set rate per bit 0..7: " + string.Join( " ", bits.Select( b => $"{100.0 * b / bytes:0}%" ) ) );
	}
}

static class EnlightenSizes
{
	// Over every GESG record in the install: record payload bytes against A, B, C, A*B, A*C, B*C - least-squares slope and
	// how well each single term explains the size (R^2).
	public static void Run( FrostbiteFileSystem fs )
	{
		var rows = new List<(double A, double B, double C, double Size)>();
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ) )
		{
			var d = fs.Read( res );
			for ( int g = 0; g + 8 <= d.Length; g += 4 )
			{
				if ( !(d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && BitConverter.ToUInt32( d, g + 4 ) <= 64) ) continue;
				int n = (int)BitConverter.ToUInt32( d, g + 8 );
				for ( int r = 0; r + 1 < n; r++ )
				{
					int rec = g + 32 + 16 * r;
					double size = BitConverter.ToUInt32( d, rec + 16 + 12 ) - BitConverter.ToUInt32( d, rec + 12 );
					rows.Add( (BitConverter.ToUInt16( d, rec ), BitConverter.ToUInt16( d, rec + 2 ), BitConverter.ToUInt16( d, rec + 4 ), size) );
				}
			}
		}
		Console.WriteLine( $"{rows.Count} records" );
		void Fit( string label, Func<(double A, double B, double C, double Size), double> x )
		{
			double sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0; int n = rows.Count;
			foreach ( var r in rows ) { double v = x( r ), y = r.Size; sx += v; sy += y; sxx += v * v; sxy += v * y; syy += y * y; }
			double slope = (n * sxy - sx * sy) / (n * sxx - sx * sx), icpt = (sy - slope * sx) / n;
			double r2 = Math.Pow( n * sxy - sx * sy, 2 ) / ((n * sxx - sx * sx) * (n * syy - sy * sy));
			Console.WriteLine( $"  size ~ {slope:0.000} x {label} + {icpt:0.0}   R^2 {r2:0.0000}" );
		}
		Fit( "A", r => r.A ); Fit( "B", r => r.B ); Fit( "C", r => r.C );
		Fit( "A*B", r => r.A * r.B ); Fit( "A*C", r => r.A * r.C ); Fit( "B*C", r => r.B * r.C );
		Console.WriteLine( "sample A/B/C/size: " + string.Join( ", ", rows.Take( 10 ).Select( r => $"{r.A}/{r.B}/{r.C}/{r.Size}" ) ) );
	}
}

static class EnlightenExport
{
	// For offline analysis outside the repo: <dir>/records.csv (every GESG record: A, B, C, K, header words, size) and
	// <dir>/small.txt (whole records up to a size, as hex). The output is the game's data: never ship or publish it.
	public static void Run( FrostbiteFileSystem fs, string dir, int upTo )
	{
		Directory.CreateDirectory( dir );
		using var csv = new StreamWriter( Path.Combine( dir, "records.csv" ) );
		using var hex = new StreamWriter( Path.Combine( dir, "small.txt" ) );
		csv.WriteLine( "file,block,rec,n,K,h0,h1,h2,h3,S,P,A,B,C,off,size" );
		int file = 0;
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ).OrderBy( r => r.Name ) )
		{
			var d = fs.Read( res ); int block = 0;
			for ( int g = 0; g + 8 <= d.Length; g += 4 )
			{
				if ( !(d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && BitConverter.ToUInt32( d, g + 4 ) <= 64) ) continue;
				int n = BitConverter.ToInt32( d, g + 8 ), k = BitConverter.ToInt32( d, g + 12 );
				ushort H( int o ) => BitConverter.ToUInt16( d, g + o );
				for ( int r = 0; r + 1 < n; r++ )
				{
					int rec = g + 32 + 16 * r, off = BitConverter.ToInt32( d, rec + 12 ), size = BitConverter.ToInt32( d, rec + 28 ) - off;
					int a = BitConverter.ToUInt16( d, rec ), b = BitConverter.ToUInt16( d, rec + 2 ), c = BitConverter.ToUInt16( d, rec + 4 );
					csv.WriteLine( $"{file},{block},{r},{n},{k},{H( 16 )},{H( 18 )},{H( 20 )},{H( 22 )},{BitConverter.ToInt32( d, g + 24 )},{BitConverter.ToInt32( d, g + 28 )},{a},{b},{c},{off},{size}" );
					if ( size > 0 && size <= upTo && g + 32 + off + size <= d.Length ) hex.WriteLine( $"{file} {block} {r} K{k} A{a} B{b} C{c} size{size} {Convert.ToHexString( d, g + 32 + off, size )}" );
				}
				block++;
			}
			file++;
		}
	}
}

static class EnlightenBlock
{
	// One whole GESG block (tag to the next tag, or maxBytes) to a file, for offline reading; game data, never ship it.
	public static void Run( FrostbiteFileSystem fs, int file, int ordinal, string path, int maxBytes )
	{
		var res = fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ).OrderBy( r => r.Name ).ElementAt( file );
		var d = fs.Read( res ); int block = -1;
		for ( int g = 0; g + 8 <= d.Length; g += 4 )
		{
			if ( !(d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && BitConverter.ToUInt32( d, g + 4 ) <= 64) || ++block != ordinal ) continue;
			int e = g + 8; while ( e + 4 <= d.Length && !(d[e] == 'G' && d[e + 1] == 'E' && d[e + 2] is (byte)'D' or (byte)'V' or (byte)'S' or (byte)'P' or (byte)'I' && BitConverter.ToUInt32( d, e + 4 ) <= 64) && e - g < maxBytes ) e += 4;
			File.WriteAllBytes( path, d.AsSpan( g, e - g ).ToArray() ); Console.WriteLine( $"{res.Name} block {ordinal} @{g:X}: {e - g} bytes" ); return;
		}
	}
}

static class EnlightenStats
{
	static int Al( int x ) => (x + 15) & ~15;
	// Over every GESG record: per-system weight = min(65535, sum of its scales)?, the total form factor per record and per
	// texel (scale x detail/15), how often a source's best texel has detail 15, and for each base byte the mean normal of
	// the rows it appears in (a direction code would point into that hemisphere). Tables to <dir>.
	public static void Run( FrostbiteFileSystem fs, string dir )
	{
		long recs = 0, sysOk = 0, sysBad = 0, colMax15 = 0, cols = 0; var recHist = new long[64]; var texHist = new long[64]; double maxRec = 0, maxTex = 0;
		var nrm = new double[256, 4]; var lowBits = new long[8]; var axis = new long[256, 6];
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ).OrderBy( r => r.Name ) )
		{
			var d = fs.Read( res ); int U( int o ) => BitConverter.ToUInt16( d, o );
			for ( int g = 0; g + 8 <= d.Length; g += 4 )
			{
				if ( !(d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && BitConverter.ToUInt32( d, g + 4 ) <= 64) ) continue;
				int n = BitConverter.ToInt32( d, g + 8 ), K = BitConverter.ToInt32( d, g + 12 );
				for ( int r = 0; r < n; r++ )
				{
					int e = g + 32 + 16 * r, A = U( e ), B = U( e + 2 ), C = U( e + 4 ), s = e + BitConverter.ToInt32( d, e + 12 );
					int cnt = s + 4 * C, sw = cnt + 2 * K, bas = s + Al( 4 * C + 4 * K ), nib = bas + B * C, xy = nib + A * C / 2, no = xy + 4 * A;
					if ( no + 4 * B > d.Length ) continue; recs++;
					int p = 0; double total = 0;
					for ( int k = 0; k < K; k++ ) { int c = U( cnt + 2 * k ); long sum = 0; for ( int i = 0; i < c && p < C; i++, p++ ) sum += U( s + 2 * p ); total += sum; if ( Math.Abs( Math.Min( 65535, sum ) - U( sw + 2 * k ) ) <= 1 ) sysOk++; else sysBad++; }
					total /= 65536; maxRec = Math.Max( maxRec, total ); recHist[Math.Min( 63, (int)(total * 10) )]++;
					var best = new int[C];
					for ( int a = 0; a < A; a++ ) { double t = 0; for ( int c = 0; c < C; c++ ) { int b = d[nib + (a * C + c) / 2]; int v = (c & 1) == 0 ? b & 15 : b >> 4; best[c] = Math.Max( best[c], v ); t += U( s + 2 * c ) * v / 15.0; } t /= 65536; maxTex = Math.Max( maxTex, t ); texHist[Math.Min( 63, (int)(t * 10) )]++; }
					for ( int c = 0; c < C; c++ ) { if ( U( s + 2 * c ) == 0 ) continue; cols++; if ( best[c] == 15 ) colMax15++; lowBits[U( s + 2 * c ) & 7]++; }
					for ( int b = 0; b < B; b++ )
					{
						double nx = (d[no + 4 * b] - 127.5) / 127.5, ny = (d[no + 4 * b + 1] - 127.5) / 127.5, nz = (d[no + 4 * b + 2] - 127.5) / 127.5; if ( nx * nx + ny * ny + nz * nz < 0.8 ) continue;
						int ax = nx > 0.95 ? 0 : nx < -0.95 ? 1 : ny > 0.95 ? 2 : ny < -0.95 ? 3 : nz > 0.95 ? 4 : nz < -0.95 ? 5 : -1;
						for ( int c = 0; c < C; c++ ) { if ( U( s + 2 * c ) == 0 ) continue; int v = d[bas + b * C + c]; nrm[v, 0] += nx; nrm[v, 1] += ny; nrm[v, 2] += nz; nrm[v, 3]++; if ( ax >= 0 ) axis[v, ax]++; }
					}
				}
			}
		}
		Console.WriteLine( $"{recs} records; system weight = min(65535, sum of scales): {sysOk} yes, {sysBad} no; a source's best texel has detail 15 in {100.0 * colMax15 / cols:0.0}% of {cols}" );
		Console.WriteLine( "scale & 7: " + string.Join( " ", lowBits.Select( x => $"{100.0 * x / cols:0.0}%" ) ) );
		Console.WriteLine( $"sum of scales per record /65536 (max {maxRec:0.00}), tenths: " + string.Join( " ", recHist.Select( ( v, i ) => (v, i) ).Where( x => x.v > 0 ).Select( x => $"{x.i / 10.0:0.0}:{100.0 * x.v / recs:0.0}" ) ) );
		long tt = texHist.Sum(); Console.WriteLine( $"per texel, scale x detail/15 (max {maxTex:0.00}): " + string.Join( " ", texHist.Select( ( v, i ) => (v, i) ).Where( x => x.v > 0 ).Select( x => $"{x.i / 10.0:0.0}:{100.0 * x.v / tt:0.0}" ) ) );
		using var f = new StreamWriter( Path.Combine( dir, "codes.csv" ) ); f.WriteLine( "code,count,nx,ny,nz,+x,-x,+y,-y,+z,-z" );
		for ( int v = 0; v < 256; v++ ) f.WriteLine( $"{v},{nrm[v, 3]},{nrm[v, 0] / nrm[v, 3]:0.000},{nrm[v, 1] / nrm[v, 3]:0.000},{nrm[v, 2] / nrm[v, 3]:0.000}," + string.Join( ",", Enumerable.Range( 0, 6 ).Select( i => axis[v, i] ) ) );
	}
}

static class EnlightenDirections
{
	static int Al( int x ) => (x + 15) & ~15;
	static double Rev( int v, int bits ) { double r = 0, f = 0.5; for ( int i = 0; i < bits; i++, f /= 2 ) if ( (v >> i & 1) != 0 ) r += f; return r; }
	// Candidate tables for the base byte as a direction: how often a code points behind the row's normal (it never should),
	// and how far. Light in a cluster's direction can only arrive from the front.
	public static void Run( FrostbiteFileSystem fs, int files )
	{
		var cand = new Dictionary<string, Func<int, (double X, double Y, double Z)>>();
		(double, double, double) D( double phi, double z ) { double r = Math.Sqrt( Math.Max( 0, 1 - z * z ) ); return (r * Math.Cos( phi ), r * Math.Sin( phi ), z); }
		foreach ( var (pn, po) in new[] { ("i", 0.0), ("i+.5", 0.5) } ) foreach ( var (zn, zo) in new[] { ("0", 0.0), ("+1/512", 1 / 512.0), ("+1/256", 1 / 256.0) } )
		{
			cand[$"hemisphere pairs, phi {pn}, z {zn}"] = i => { double m = 1 - (Rev( i >> 1, 7 ) + zo); return D( 2 * Math.PI * (i + po) / 256, (i & 1) == 0 ? m : -m ); };
			cand[$"hammersley sphere, phi {pn}, z {zn}"] = i => D( 2 * Math.PI * (i + po) / 256, 1 - 2 * (Rev( i, 8 ) + zo) );
			cand[$"hammersley flipped half, phi {pn}, z {zn}"] = i => { double r = Rev( i, 8 ) + zo; return D( 2 * Math.PI * (i + po) / 256, r < 0.5 ? 2 * r : -(2 * r - 1) ); };
		}
		cand["DECODED: hammersley sphere counted backwards"] = i => D( 2 * Math.PI * i / 256, 1 - 2 * (Rev( (256 - i) & 255, 8 ) + 1 / 256.0) );
		cand["decoded, z mirrored (control)"] = i => D( 2 * Math.PI * i / 256, -1 + 2 * (Rev( (256 - i) & 255, 8 ) + 1 / 256.0) );
		cand["control: pairs, z mirrored"] = i => { double m = 1 - Rev( i >> 1, 7 ); return D( 2 * Math.PI * i / 256, (i & 1) == 0 ? -m : m ); };
		cand["control: pairs, phi reversed"] = i => { double m = 1 - Rev( i >> 1, 7 ); return D( -2 * Math.PI * i / 256, (i & 1) == 0 ? m : -m ); };
		var names = cand.Keys.ToArray(); var tab = names.Select( n => Enumerable.Range( 0, 256 ).Select( cand[n] ).ToArray() ).ToArray();
		var behind = new double[names.Length]; var far = new double[names.Length]; var cos = new double[names.Length]; double tot = 0; var hist = names.Select( _ => new double[21] ).ToArray();
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ).OrderBy( r => r.Name ).Where( ( _, i ) => i % 7 == 0 ).Take( files ) )
		{
			var d = fs.Read( res ); int U( int o ) => BitConverter.ToUInt16( d, o );
			for ( int g = 0; g + 8 <= d.Length; g += 4 )
			{
				if ( !(d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && BitConverter.ToUInt32( d, g + 4 ) <= 64) ) continue;
				int n = BitConverter.ToInt32( d, g + 8 ), K = BitConverter.ToInt32( d, g + 12 );
				for ( int r = 0; r < n; r++ )
				{
					int e = g + 32 + 16 * r, A = U( e ), B = U( e + 2 ), C = U( e + 4 ), s = e + BitConverter.ToInt32( d, e + 12 );
					int bas = s + Al( 4 * C + 4 * K ), no = bas + B * C + A * C / 2 + 4 * A; if ( no + 4 * B > d.Length ) continue;
					for ( int b = 0; b < B; b++ )
					{
						double nx = (d[no + 4 * b] - 127.5) / 127.5, ny = (d[no + 4 * b + 1] - 127.5) / 127.5, nz = (d[no + 4 * b + 2] - 127.5) / 127.5; if ( nx * nx + ny * ny + nz * nz < 0.8 ) continue;
						for ( int c = 0; c < C; c++ )
						{
							double w = U( s + 2 * c ); if ( w == 0 ) continue; int v = d[bas + b * C + c]; tot += w;
							for ( int t = 0; t < names.Length; t++ ) { var q = tab[t][v]; double dot = q.X * nx + q.Y * ny + q.Z * nz; cos[t] += w * dot; if ( dot < 0 ) behind[t] += w; if ( dot < -0.2 ) far[t] += w; hist[t][(int)Math.Clamp( (dot + 1) * 10, 0, 20 )] += w; }
						}
					}
				}
			}
		}
		foreach ( int t in Enumerable.Range( 0, names.Length ).OrderBy( t => far[t] ) ) Console.WriteLine( $"{names[t],-48} behind {100 * behind[t] / tot:0.00}%  far behind {100 * far[t] / tot:0.00}%  mean cos {cos[t] / tot:0.000}  " + string.Join( " ", hist[t].Select( x => $"{100 * x / tot:0.0}" ) ) );
	}
}

static class EnlightenSky
{
	static int Al( int x ) => (x + 15) & ~15;
	// The sky system (GUID 00000000-0000-0000-FEFF-FFFF00000000-ish) against the ordinary ones: is a cell's code fixed, and on
	// which axis-facing surfaces does each code occur. <dir>/sky.csv: cell, codes seen; <dir>/axis_sky.csv, axis_cluster.csv.
	public static void Run( FrostbiteFileSystem fs, string dir )
	{
		var cell = new Dictionary<int, Dictionary<int, long>>(); var ax = new[] { new double[256, 7], new double[256, 7] }; var kinds = new Dictionary<string, long>(); var counts = new Dictionary<string, long>();
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ).OrderBy( r => r.Name ).Where( ( _, i ) => i % 4 == 0 ) )
		{
			var d = fs.Read( res ); int U( int o ) => BitConverter.ToUInt16( d, o );
			for ( int g = 0; g + 8 <= d.Length; g += 4 )
			{
				if ( !(d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && BitConverter.ToUInt32( d, g + 4 ) <= 64) ) continue;
				int n = BitConverter.ToInt32( d, g + 8 ), K = BitConverter.ToInt32( d, g + 12 ), gu = g + 32 + 16 * n; var sky = new bool[K];
				for ( int k = 0; k < K; k++ ) { var h = Convert.ToHexString( d, gu + 16 * k, 16 ); sky[k] = h.StartsWith( "0000000000000000" ); if ( sky[k] || h.StartsWith( "FFFFFFFF" ) ) { kinds[$"{h} at K-{K - k}"] = kinds.GetValueOrDefault( $"{h} at K-{K - k}" ) + 1; var cn = $"{h} clusters {BitConverter.ToInt32( d, gu + 16 * K + 4 * k )}"; counts[cn] = counts.GetValueOrDefault( cn ) + 1; } }
				for ( int r = 0; r < n; r++ )
				{
					int e = g + 32 + 16 * r, A = U( e ), B = U( e + 2 ), C = U( e + 4 ), s = e + BitConverter.ToInt32( d, e + 12 );
					int cnt = s + 4 * C, bas = s + Al( 4 * C + 4 * K ), no = bas + B * C + A * C / 2 + 4 * A; if ( no + 4 * B > d.Length ) continue;
					int p = 0;
					for ( int k = 0; k < K; k++ )
					{
						int c = U( cnt + 2 * k );
						for ( int i = 0; i < c && p < C; i++, p++ )
						{
							double w = U( s + 2 * p ); if ( w == 0 ) continue; int ix = U( s + 2 * C + 2 * p );
							for ( int b = 0; b < B; b++ )
							{
								int v = d[bas + b * C + p];
								if ( sky[k] ) { if ( !cell.TryGetValue( ix, out var m ) ) cell[ix] = m = new(); m[v] = m.GetValueOrDefault( v ) + 1; }
								double nx = (d[no + 4 * b] - 127.5) / 127.5, ny = (d[no + 4 * b + 1] - 127.5) / 127.5, nz = (d[no + 4 * b + 2] - 127.5) / 127.5;
								int q = nx > 0.95 ? 0 : nx < -0.95 ? 1 : ny > 0.95 ? 2 : ny < -0.95 ? 3 : nz > 0.95 ? 4 : nz < -0.95 ? 5 : 6; ax[sky[k] ? 0 : 1][v, q] += w;
							}
						}
					}
				}
			}
		}
		foreach ( var kv in kinds.OrderByDescending( x => x.Value ).Take( 8 ) ) Console.WriteLine( $"{kv.Value} {kv.Key}" );
		foreach ( var kv in counts.OrderByDescending( x => x.Value ).Take( 8 ) ) Console.WriteLine( $"{kv.Value} {kv.Key}" );
		Console.WriteLine( $"{cell.Count} sky cells {cell.Keys.Min()}..{cell.Keys.Max()}; with one code only: {cell.Count( x => x.Value.Count == 1 )}" );
		File.WriteAllLines( Path.Combine( dir, "sky.csv" ), cell.OrderBy( x => x.Key ).Select( x => x.Key + ";" + string.Join( " ", x.Value.OrderByDescending( y => y.Value ).Take( 5 ).Select( y => $"{y.Key}:{y.Value}" ) ) ) );
		for ( int t = 0; t < 2; t++ ) File.WriteAllLines( Path.Combine( dir, t == 0 ? "axis_sky.csv" : "axis_cluster.csv" ), Enumerable.Range( 0, 256 ).Select( v => v + ";" + string.Join( ";", Enumerable.Range( 0, 7 ).Select( q => ((long)(ax[t][v, q] / 65536)).ToString() ) ) ) );
	}
}

static class EnlightenFront
{
	static int Al( int x ) => (x + 15) & ~15;
	static double Rev( int v ) { double r = 0, f = 0.5; for ( int i = 0; i < 8; i++, f /= 2 ) if ( (v >> i & 1) != 0 ) r += f; return r; }
	// The decoded direction table, per block: the share of light arriving from behind the surface, for sky and for clusters,
	// with the 24 axis-aligned rotations of the normals tried per block (a block baked in its instance's own space).
	public static void Run( FrostbiteFileSystem fs, int every )
	{
		var T = Enumerable.Range( 0, 256 ).Select( i => { double z = 1 - 2 * (Rev( (256 - i) & 255 ) + 1 / 256.0), q = Math.Sqrt( Math.Max( 0, 1 - z * z ) ), p = 2 * Math.PI * i / 256; return new[] { q * Math.Cos( p ), q * Math.Sin( p ), z }; } ).ToArray();
		var rots = new List<(int[] P, int[] S)>(); foreach ( var p in new[] { new[] { 0, 1, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 0, 2, 1 }, new[] { 2, 1, 0 }, new[] { 1, 0, 2 } } ) for ( int s = 0; s < 8; s++ ) rots.Add( (p, new[] { (s & 1) != 0 ? -1 : 1, (s & 2) != 0 ? -1 : 1, (s & 4) != 0 ? -1 : 1 }) );
		var hs = new int[21]; var hc = new int[21]; var bestRot = new Dictionary<string, int>(); int fi = 0, shown = 0; double nl0 = 0, nl1 = 0;
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ).OrderBy( r => r.Name ).Where( ( _, i ) => i % every == 0 ) )
		{
			var d = fs.Read( res ); int U( int o ) => BitConverter.ToUInt16( d, o ); int block = -1;
			for ( int g = 0; g + 8 <= d.Length; g += 4 )
			{
				if ( !(d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && BitConverter.ToUInt32( d, g + 4 ) <= 64) ) continue; block++;
				int n = BitConverter.ToInt32( d, g + 8 ), K = BitConverter.ToInt32( d, g + 12 ), gu = g + 32 + 16 * n;
				var tot = new double[2]; var beh = new double[2, rots.Count];
				for ( int r = 0; r < n; r++ )
				{
					int e = g + 32 + 16 * r, A = U( e ), B = U( e + 2 ), C = U( e + 4 ), s = e + BitConverter.ToInt32( d, e + 12 );
					int cnt = s + 4 * C, bas = s + Al( 4 * C + 4 * K ), no = bas + B * C + A * C / 2 + 4 * A; if ( no + 4 * B > d.Length ) continue; int p = 0;
					for ( int k = 0; k < K; k++ ) { int c = U( cnt + 2 * k ), sky = BitConverter.ToInt64( d, gu + 16 * k ) == 0 ? 0 : 1;
						for ( int i = 0; i < c && p < C; i++, p++ ) { double w = U( s + 2 * p ); if ( w == 0 ) continue; for ( int b = 0; b < B; b++ ) { var N = new[] { (d[no + 4 * b] - 127.5) / 127.5, (d[no + 4 * b + 1] - 127.5) / 127.5, (d[no + 4 * b + 2] - 127.5) / 127.5 }; var t = T[d[bas + b * C + p]]; double L = N[0] * N[0] + N[1] * N[1] + N[2] * N[2]; if ( L < 0.8 ) { nl0 += w; continue; } nl1 += w; tot[sky] += w; for ( int q = 0; q < rots.Count; q++ ) { var (P, S) = rots[q]; if ( t[0] * S[0] * N[P[0]] + t[1] * S[1] * N[P[1]] + t[2] * S[2] * N[P[2]] < -0.2 ) beh[sky, q] += w; } } } }
				}
				if ( tot[1] == 0 ) continue; double fs0 = tot[0] > 0 ? beh[0, 0] / tot[0] : 0, fc0 = beh[1, 0] / tot[1];
				hs[(int)(fs0 * 20)]++; hc[(int)(fc0 * 20)]++; int best = Enumerable.Range( 0, rots.Count ).OrderBy( q => beh[0, q] + beh[1, q] ).First(); double fb = (beh[0, best] + beh[1, best]) / (tot[0] + tot[1]);
				var key = $"{string.Join( "", rots[best].P )} {string.Join( "", rots[best].S.Select( x => x > 0 ? "+" : "-" ) )}"; bestRot[key] = bestRot.GetValueOrDefault( key ) + 1;
				if ( shown < 24 && block % 5 == 0 ) { shown++; Console.WriteLine( $"{res.Name[(res.Name.IndexOf( "sp_maincity/" ) + 12)..]} #{block}: n {n} K {K} far behind: sky {100 * fs0:0}% clusters {100 * fc0:0}%; best rotation {key} {100 * fb:0}%" ); }
			}
			fi++;
		}
		Console.WriteLine( $"rows without a unit normal carry {100 * nl0 / (nl0 + nl1):0.0}% of the light" );
		Console.WriteLine( "blocks by far-behind share, 5% steps: sky " + string.Join( " ", hs ) + "\n   clusters " + string.Join( " ", hc ) ); Console.WriteLine( "best rotation: " + string.Join( ", ", bestRot.OrderByDescending( x => x.Value ).Take( 12 ).Select( x => $"{x.Key}: {x.Value}" ) ) );
	}
}

static class EnlightenVisible
{
	static int Al( int x ) => (x + 15) & ~15;
	static double Rev( int v ) { double r = 0, f = 0.5; for ( int i = 0; i < 8; i++, f /= 2 ) if ( (v >> i & 1) != 0 ) r += f; return r; }
	// Light a group of texels really receives (scale x detail), by the cosine between its direction code and the group's
	// normal; records with A = 4B only (group b = texel b + three more at B + 3b). Also the total per texel for a few curves
	// of the detail value: a closed surrounding must give 1, never more.
	public static void Run( FrostbiteFileSystem fs, int every )
	{
		var T = Enumerable.Range( 0, 256 ).Select( i => { double z = 1 - 2 * (Rev( (256 - i) & 255 ) + 1 / 256.0), q = Math.Sqrt( Math.Max( 0, 1 - z * z ) ), p = 2 * Math.PI * i / 256; return new[] { q * Math.Cos( p ), q * Math.Sin( p ), z }; } ).ToArray();
		var seen = new double[2, 22]; var unseen = new double[22]; double su = 0; var ss = new double[2]; long rec = 0, used = 0;
		var curves = new (string N, Func<int, double> F)[] { ("v/15", v => v / 15.0), ("v/16", v => v / 16.0), ("(v/15)^1.5", v => Math.Pow( v / 15.0, 1.5 )), ("(v/15)^2", v => v * v / 225.0), ("sqrt", v => Math.Sqrt( v / 15.0 )) }; var h = new long[curves.Length, 60]; long tx = 0;
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ).OrderBy( r => r.Name ).Where( ( _, i ) => i % every == 0 ) )
		{
			var d = fs.Read( res ); int U( int o ) => BitConverter.ToUInt16( d, o );
			for ( int g = 0; g + 8 <= d.Length; g += 4 )
			{
				if ( !(d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && BitConverter.ToUInt32( d, g + 4 ) <= 64) ) continue;
				int n = BitConverter.ToInt32( d, g + 8 ), K = BitConverter.ToInt32( d, g + 12 ), gu = g + 32 + 16 * n;
				for ( int r = 0; r < n; r++ )
				{
					int e = g + 32 + 16 * r, A = U( e ), B = U( e + 2 ), C = U( e + 4 ), s = e + BitConverter.ToInt32( d, e + 12 );
					int cnt = s + 4 * C, bas = s + Al( 4 * C + 4 * K ), nib = bas + B * C, no = nib + A * C / 2 + 4 * A; if ( no + 4 * B > d.Length ) continue; rec++;
					int V( int a, int c ) { int b = d[nib + (a * C + c) / 2]; return (c & 1) == 0 ? b & 15 : b >> 4; }
					for ( int a = 0; a < A; a++ ) { tx++; for ( int q = 0; q < curves.Length; q++ ) { double t = 0; for ( int c = 0; c < C; c++ ) t += U( s + 2 * c ) * curves[q].F( V( a, c ) ); h[q, (int)Math.Min( 59, t / 65536 * 20 )]++; } }
					if ( A != 4 * B ) continue; used++;
					var sky = new bool[C]; { int p = 0; for ( int k = 0; k < K; k++ ) { int c = U( cnt + 2 * k ); for ( int i = 0; i < c && p < C; i++, p++ ) sky[p] = BitConverter.ToInt64( d, gu + 16 * k ) == 0; } }
					for ( int b = 0; b < B; b++ )
					{
						double nx = (d[no + 4 * b] - 127.5) / 127.5, ny = (d[no + 4 * b + 1] - 127.5) / 127.5, nz = (d[no + 4 * b + 2] - 127.5) / 127.5; if ( nx * nx + ny * ny + nz * nz < 0.8 ) continue;
						for ( int c = 0; c < C; c++ )
						{
							double w = U( s + 2 * c ); if ( w == 0 ) continue; var t = T[d[bas + b * C + c]]; double dot = t[0] * nx + t[1] * ny + t[2] * nz; int bin = (int)Math.Clamp( (dot + 1) * 10, 0, 20 );
							int v = V( b, c ) + V( B + 3 * b, c ) + V( B + 3 * b + 1, c ) + V( B + 3 * b + 2, c ); if ( v == 0 ) { unseen[bin] += w; su += w; } else { double x = w * v / 60; seen[sky[c] ? 1 : 0, bin] += x; ss[sky[c] ? 1 : 0] += x; }
						}
					}
				}
			}
		}
		string Row( Func<int, double> f, double tot ) => string.Join( " ", Enumerable.Range( 0, 21 ).Select( i => $"{100 * f( i ) / tot:0.0}" ) );
		Console.WriteLine( $"{rec} records, {used} with A = 4B. cosine -1..1 in tenths, % of light:" );
		Console.WriteLine( $"  clusters {Row( i => seen[0, i], ss[0] )}   far behind {100 * Enumerable.Range( 0, 8 ).Sum( i => seen[0, i] ) / ss[0]:0.00}%" );
		Console.WriteLine( $"  sky      {Row( i => seen[1, i], ss[1] )}   far behind {100 * Enumerable.Range( 0, 8 ).Sum( i => seen[1, i] ) / ss[1]:0.00}%" );
		Console.WriteLine( $"  detail 0 {Row( i => unseen[i], su )}   far behind {100 * Enumerable.Range( 0, 8 ).Sum( i => unseen[i] ) / su:0.00}%" );
		for ( int q = 0; q < curves.Length; q++ ) Console.WriteLine( $"total per texel, detail {curves[q].N,-11} by 0.05: " + string.Join( " ", Enumerable.Range( 0, 42 ).Select( i => $"{100.0 * h[q, i] / tx:0.0}" ) ) );
	}
}

static class EnlightenSkyVis
{
	static int Al( int x ) => (x + 15) & ~15;
	static float[] Bc4( byte[] d, int w, int h )
	{
		var o = new float[w * h];
		for ( int by = 0; by < h / 4; by++ ) for ( int bx = 0; bx < w / 4; bx++ )
		{
			int p = (by * (w / 4) + bx) * 8; float a = d[p] / 255f, b = d[p + 1] / 255f; ulong ix = BitConverter.ToUInt64( d, p ) >> 16;
			var pal = new float[8]; pal[0] = a; pal[1] = b; if ( d[p] > d[p + 1] ) for ( int i = 1; i < 7; i++ ) pal[i + 1] = ((7 - i) * a + i * b) / 7; else { for ( int i = 1; i < 5; i++ ) pal[i + 1] = ((5 - i) * a + i * b) / 5; pal[6] = 0; pal[7] = 1; }
			for ( int i = 0; i < 16; i++ ) o[(by * 4 + i / 4) * w + bx * 4 + i % 4] = pal[ix >> 3 * i & 7];
		}
		return o;
	}
	// The zone's own baked sky visibility texture against the sky share computed from the transport records, texel by texel.
	public static void Run( FrostbiteFileSystem fs, string zone, string dir )
	{
		var d = fs.Read( fs.Res.Values.First( r => r.Name == zone ) ); int U( int o ) => BitConverter.ToUInt16( d, o ); int I( int o ) => BitConverter.ToInt32( d, o );
		int W = I( 0 ), H = I( 4 ), ns = I( 0x28 ), st = I( 0x2c );
		var tr = fs.Res.Values.First( r => r.Name == zone + "_win32__skyvisibilitytexture" ); var t = TextureResource.Read( fs.Read( tr ), tr.ResMeta );
		var tex = Bc4( fs.Read( fs.Chunks[t.ChunkId] ), t.Width, t.Height );
		var gs = new List<int>(); for ( int g = 0; g + 8 <= d.Length; g += 4 ) if ( d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && I( g + 4 ) <= 64 ) gs.Add( g );
		Console.WriteLine( $"{zone}: atlas {W}x{H}, {ns} systems, {gs.Count} transport blocks; texture {t.Width}x{t.Height} format {t.PixelFormat}" );
		Console.WriteLine( $"texture channel means {tex.Average():0.000}" );
		var sky = new float[W * H]; var all = new float[W * H]; Array.Fill( sky, -1 );
		for ( int s = 0; s < Math.Min( ns, gs.Count ); s++ )
		{
			int g = gs[s], px = I( st + 0x70 * s + 32 ), py = I( st + 0x70 * s + 36 ), n = I( g + 8 ), K = I( g + 12 ), gu = g + 32 + 16 * n, w = U( g + 16 ), h = U( g + 18 );
			var mine = new List<double>(); var their = new List<float>(); var dirs = new List<double>();
			for ( int r = 0; r < n; r++ )
			{
				int e = g + 32 + 16 * r, A = U( e ), B = U( e + 2 ), C = U( e + 4 ), q = e + I( e + 12 ), cnt = q + 4 * C, nib = q + Al( 4 * C + 4 * K ) + B * C, xy = nib + A * C / 2;
				var isSky = new bool[C]; int p = 0; for ( int k = 0; k < K; k++ ) { int c = U( cnt + 2 * k ); for ( int i = 0; i < c && p < C; i++, p++ ) isSky[p] = BitConverter.ToInt64( d, gu + 16 * k ) == 0; }
				for ( int a = 0; a < A; a++ )
				{
					double v = 0, tot = 0; for ( int c = 0; c < C; c++ ) { int b = d[nib + (a * C + c) / 2]; b = (c & 1) == 0 ? b & 15 : b >> 4; double f = U( q + 2 * c ) / 65536.0 * b * b / 225.0; tot += f; if ( isSky[c] ) v += f; }
					int x = px + U( xy + 2 * a ), y = py + U( xy + 2 * A + 2 * a ); if ( x >= W || y >= H ) continue; sky[y * W + x] = (float)v; all[y * W + x] = (float)tot; mine.Add( v ); their.Add( tex[y * W + x] );
				}
			}
			double Corr( Func<float, double> f ) { double mx = mine.Average(), my = their.Average( f ), xy2 = 0, xx = 0, yy = 0; for ( int i = 0; i < mine.Count; i++ ) { double a = mine[i] - mx, b = f( their[i] ) - my; xy2 += a * b; xx += a * a; yy += b * b; } return xx * yy == 0 ? 0 : xy2 / Math.Sqrt( xx * yy ); }
			Console.WriteLine( $"  system {s,2} {w}x{h} at {px},{py}: {mine.Count} texels, mean mine {mine.DefaultIfEmpty().Average():0.000} theirs {their.DefaultIfEmpty().Average():0.000}; correlation {Corr( x => x ):0.000}" );
		}
		void Ppm( string name, Func<int, (float, float, float)> f ) { using var o = File.Create( Path.Combine( dir, name ) ); o.Write( System.Text.Encoding.ASCII.GetBytes( $"P6\n{W} {H}\n255\n" ) ); for ( int i = 0; i < W * H; i++ ) { var (r, g2, b) = f( i ); o.WriteByte( (byte)Math.Clamp( r * 255, 0, 255 ) ); o.WriteByte( (byte)Math.Clamp( g2 * 255, 0, 255 ) ); o.WriteByte( (byte)Math.Clamp( b * 255, 0, 255 ) ); } }
		Ppm( "sky_mine.ppm", i => sky[i] < 0 ? (0.3f, 0, 0.3f) : (sky[i], sky[i], sky[i]) ); Ppm( "sky_theirs.ppm", i => (tex[i], tex[i], tex[i]) ); Ppm( "total_mine.ppm", i => (all[i], all[i], all[i]) );
	}
}

static class EnlightenIds
{
	// Instance ids of every zone (repeats in the low or high half would show what each half hashes), and one zone's placed
	// meshes with their radiosity settings, to count candidates against its ids.
	public static void Run( FrostbiteFileSystem fs, string zone, string dir )
	{
		var lo = new Dictionary<uint, int>(); var hi = new Dictionary<uint, int>(); var full = new Dictionary<ulong, List<string>>(); int total = 0, multi = 0;
		foreach ( var res in fs.Res.Values.Where( r => r.ResType == 0x70C5CB3E ).OrderBy( r => r.Name ) )
		{
			var d = fs.Read( res ); int n = BitConverter.ToInt32( d, 0x10 ), t = BitConverter.ToInt32( d, 0x18 );
			for ( int i = 0; i < n; i++ ) { int o = t + 32 * i; if ( o + 32 > d.Length ) break; uint a = BitConverter.ToUInt32( d, o ), b = BitConverter.ToUInt32( d, o + 4 ); total++; if ( BitConverter.ToInt32( d, o + 8 ) > 1 ) multi++; lo[a] = lo.GetValueOrDefault( a ) + 1; hi[b] = hi.GetValueOrDefault( b ) + 1; ulong id = (ulong)b << 32 | a; if ( !full.TryGetValue( id, out var l ) ) full[id] = l = new(); l.Add( res.Name.Split( '/' )[^2] + "/" + res.Name.Split( '/' )[^1] ); }
		}
		Console.WriteLine( $"{total} ids, {full.Count} distinct, {multi} with several rectangles; repeated low halves {lo.Count( x => x.Value > 1 )}, high halves {hi.Count( x => x.Value > 1 )}" );
		foreach ( var x in full.Where( x => x.Value.Count > 1 ).OrderByDescending( x => x.Value.Count ).Take( 6 ) ) Console.WriteLine( $"  {x.Key:X16} in {x.Value.Count}: {string.Join( ", ", x.Value.Take( 4 ) )}" );
		fs.BuildGuidIndex();
		var w = Levels.ReadSubWorld( fs, zone, Matrix4x4.Identity ); using var f = new StreamWriter( Path.Combine( dir, "placed.csv" ) ); f.WriteLine( "mesh;type;x;y;z;m11;m12;m13;m21;m22;m23;m31;m32;m33;havok" );
		var by = new Dictionary<string, int>(); var ci = System.Globalization.CultureInfo.InvariantCulture;
		foreach ( var p in w.Placements )
		{
			var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; string type = "?"; if ( mesh is not null && fs.Ebx.ContainsKey( mesh ) ) type = fs.ReadEbx( mesh ).Root.Get<EbxEnum>( "EnlightenType" ).Name ?? "?";
			by[type] = by.GetValueOrDefault( type ) + 1; var m = p.Transform;
			f.WriteLine( string.Join( ";", new[] { mesh, type }.Concat( new[] { m.M41, m.M42, m.M43, m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33 }.Select( v => v.ToString( "R", ci ) ) ).Append( p.FromHavok.ToString() ) ) );
		}
		Console.WriteLine( $"{zone}: {w.Placements.Count} group placements: " + string.Join( ", ", by.Select( x => $"{x.Key} {x.Value}" ) ) );
	}
}

static class EnlightenMatch
{
	static int Al( int x ) => (x + 15) & ~15;
	internal sealed class LightMesh { public List<(Vector3[] P, Vector3[] N, Vector2[] Uv, int[] I)> Parts = new(); public Vector3 Min = new( 1e9f ), Max = new( -1e9f ); public List<string> Layout = new(); }
	internal static LightMesh Load( FrostbiteFileSystem fs, string mesh, int lodIndex = 0 )
	{
		if ( !fs.Res.TryGetValue( mesh, out var res ) ) return null; var ms = MeshSet.Read( fs.Read( res ), res.ResMeta ); var lod = ms.Lods[Math.Min( lodIndex, ms.Lods.Count - 1 )];
		var buf = lod.ChunkId == Guid.Empty ? lod.InlineData : fs.Read( fs.Chunks[lod.ChunkId] ); var m = new LightMesh();
		foreach ( var s in lod.Sections )
		{
			if ( !lod.IsRenderable( s ) ) continue; var g = MeshGeometry.Decode( lod, s, buf ); Vector2[] uv = null; int n = (int)s.VertexCount, b = (int)s.VertexOffset;
			for ( int st = 0; st < s.StreamStrides.Length; st++ ) { int stride = s.StreamStrides[st]; if ( stride == 0 ) continue; foreach ( var e in s.Elements ) if ( e.Usage == VertexFormats.RadiosityTexCoord && e.Stream == st ) { uv = new Vector2[n]; m.Layout.Add( e.ToString() ); for ( int v = 0; v < n; v++ ) { var t = MeshGeometry.Read( buf, b + v * stride + e.Offset, e.Format ); uv[v] = new( t.X, t.Y ); } } b += stride * n; }
			foreach ( var p in g.Positions ) { m.Min = Vector3.Min( m.Min, p ); m.Max = Vector3.Max( m.Max, p ); }
			if ( uv is not null ) m.Parts.Add( (g.Positions, g.Normals, uv, g.Indices) );
		}
		return m;
	}
	// Lightmap texels a mesh covers in a w x h rectangle: position and normal at each texel centre (conservative: nearest triangle within a texel).
	internal static (Vector3 P, Vector3 N, float D)[] Raster( LightMesh m, float sw, float sh, int w, int h )
	{
		var o = new (Vector3, Vector3, float D)[w * h]; for ( int i = 0; i < o.Length; i++ ) o[i].D = 99;
		foreach ( var (P, N, Uv, I) in m.Parts ) for ( int t = 0; t + 2 < I.Length; t += 3 )
		{
			var a = new Vector2( Uv[I[t]].X * sw, Uv[I[t]].Y * sh ); var b = new Vector2( Uv[I[t + 1]].X * sw, Uv[I[t + 1]].Y * sh ); var c = new Vector2( Uv[I[t + 2]].X * sw, Uv[I[t + 2]].Y * sh );
			float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y); if ( MathF.Abs( area ) < 1e-9f ) continue;
			var fn = Vector3.Cross( P[I[t + 1]] - P[I[t]], P[I[t + 2]] - P[I[t]] ); fn = fn.LengthSquared() > 0 ? Vector3.Normalize( fn ) : Vector3.UnitY;
			int x0 = Math.Max( 0, (int)MathF.Floor( MathF.Min( a.X, MathF.Min( b.X, c.X ) ) - 1 ) ), x1 = Math.Min( w - 1, (int)MathF.Ceiling( MathF.Max( a.X, MathF.Max( b.X, c.X ) ) + 1 ) ), y0 = Math.Max( 0, (int)MathF.Floor( MathF.Min( a.Y, MathF.Min( b.Y, c.Y ) ) - 1 ) ), y1 = Math.Min( h - 1, (int)MathF.Ceiling( MathF.Max( a.Y, MathF.Max( b.Y, c.Y ) ) + 1 ) );
			for ( int y = y0; y <= y1; y++ ) for ( int x = x0; x <= x1; x++ )
			{
				var q = new Vector2( x + 0.5f, y + 0.5f ); float u = ((b.X - q.X) * (c.Y - q.Y) - (c.X - q.X) * (b.Y - q.Y)) / area, v = ((c.X - q.X) * (a.Y - q.Y) - (a.X - q.X) * (c.Y - q.Y)) / area, z = 1 - u - v;
				float dist = 0; if ( u < 0 || v < 0 || z < 0 ) { u = Math.Clamp( u, 0, 1 ); v = Math.Clamp( v, 0, 1 ); z = Math.Clamp( z, 0, 1 ); float s = u + v + z; u /= s; v /= s; z /= s; dist = (a * u + b * v + c * z - q).Length(); }
				if ( dist < o[y * w + x].D && dist < 1.0f ) { var nn = N is null ? fn : N[I[t]] * u + N[I[t + 1]] * v + N[I[t + 2]] * z; o[y * w + x] = (P[I[t]] * u + P[I[t + 1]] * v + P[I[t + 2]] * z, nn.LengthSquared() > 1e-6f ? Vector3.Normalize( nn ) : fn, dist); }
			}
		}
		return o;
	}
	internal sealed class Zone
	{
		public int W, H; public List<(ulong Id, float X, float Y, float Sw, float Sh, int System)> Rects = new(); public List<(int X, int Y, int W, int H, Vector3 Min, Vector3 Max)> Systems = new(); public Vector3[] Normal; public bool[] Has; public float[] Sky;
	}
	internal static Zone Read( FrostbiteFileSystem fs, string name )
	{
		var d = fs.Read( fs.Res.Values.First( r => r.Name == name ) ); int U( int o ) => BitConverter.ToUInt16( d, o ); int I( int o ) => BitConverter.ToInt32( d, o ); float F( int o ) => BitConverter.ToSingle( d, o );
		var z = new Zone { W = I( 0 ), H = I( 4 ) }; z.Normal = new Vector3[z.W * z.H]; z.Has = new bool[z.W * z.H]; z.Sky = new float[z.W * z.H]; int ns = I( 0x28 ), st = I( 0x2c );
		var gs = new List<int>(); for ( int g = 0; g + 8 <= d.Length; g += 4 ) if ( d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && I( g + 4 ) <= 64 ) gs.Add( g );
		for ( int s = 0; s < Math.Min( ns, gs.Count ); s++ )
		{
			int g = gs[s], o = st + 0x70 * s, px = I( o + 32 ), py = I( o + 36 ), n = I( g + 8 ), K = I( g + 12 ), gu = g + 32 + 16 * n; z.Systems.Add( (px, py, U( g + 16 ), U( g + 18 ), new( F( o ), F( o + 4 ), F( o + 8 ) ), new( F( o + 16 ), F( o + 20 ), F( o + 24 ) )) );
			for ( int r = 0; r < n; r++ )
			{
				int e = g + 32 + 16 * r, A = U( e ), B = U( e + 2 ), C = U( e + 4 ), q = e + I( e + 12 ), cnt = q + 4 * C, nib = q + Al( 4 * C + 4 * K ) + B * C, xy = nib + A * C / 2, no = xy + 4 * A; var sky = new bool[C]; { int p = 0; for ( int k = 0; k < K; k++ ) { int c = U( cnt + 2 * k ); for ( int i = 0; i < c && p < C; i++, p++ ) sky[p] = BitConverter.ToInt64( d, gu + 16 * k ) == 0; } }
				for ( int a = 0; a < A; a++ )
				{
					int x = px + U( xy + 2 * a ), y = py + U( xy + 2 * A + 2 * a ); if ( x >= z.W || y >= z.H ) continue; float v = 0; for ( int c = 0; c < C; c++ ) if ( sky[c] ) { int b = d[nib + (a * C + c) / 2]; b = (c & 1) == 0 ? b & 15 : b >> 4; v += U( q + 2 * c ) / 65536f * b * b / 225f; } z.Sky[y * z.W + x] = v;
					if ( A == 4 * B ) { int b = a < B ? a : (a - B) / 3; z.Normal[y * z.W + x] = new( (d[no + 4 * b] - 127.5f) / 127.5f, (d[no + 4 * b + 1] - 127.5f) / 127.5f, (d[no + 4 * b + 2] - 127.5f) / 127.5f ); z.Has[y * z.W + x] = true; }
				}
			}
		}
		for ( int i = 0; i < I( 0x10 ); i++ ) { int o = I( 0x18 ) + 32 * i, t = I( o + 16 ); for ( int k = 0; k < I( o + 8 ); k++, t += 32 ) { float x = F( t + 16 ) * z.W, y = F( t + 20 ) * z.H, w = F( t ) * z.W, h = F( t + 12 ) * z.H; int sys = z.Systems.FindIndex( s => x + w / 2 >= s.X && x + w / 2 < s.X + s.W && y + h / 2 >= s.Y && y + h / 2 < s.Y + s.H ); z.Rects.Add( (BitConverter.ToUInt64( d, o ), x, y, w, h, sys) ); } }
		return z;
	}
	public static void Run( FrostbiteFileSystem fs, string radiosity, string world, string dir )
	{
		fs.BuildGuidIndex(); var z = Read( fs, radiosity ); var placed = new List<(string Mesh, Matrix4x4 T, Vector3 Lo, Vector3 Hi)>(); var meshes = new Dictionary<string, LightMesh>();
		foreach ( var p in Levels.ReadSubWorld( fs, world, Matrix4x4.Identity ).Placements )
		{
			var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( mesh is null || fs.ReadEbx( mesh )?.Root.Get<EbxEnum>( "EnlightenType" ).Name != "EnlightenType_Static" ) continue;
			if ( !meshes.TryGetValue( mesh, out var m ) ) meshes[mesh] = m = Load( fs, mesh ); if ( m is null ) continue; var lo = new Vector3( 1e9f ); var hi = new Vector3( -1e9f ); for ( int i = 0; i < 8; i++ ) { var c = Vector3.Transform( new Vector3( (i & 1) == 0 ? m.Min.X : m.Max.X, (i & 2) == 0 ? m.Min.Y : m.Max.Y, (i & 4) == 0 ? m.Min.Z : m.Max.Z ), p.Transform ); lo = Vector3.Min( lo, c ); hi = Vector3.Max( hi, c ); } placed.Add( (mesh, p.Transform, lo, hi) );
		}
		foreach ( var (k, m) in meshes ) Console.WriteLine( $"{k.Split( '/' )[^1],-44} parts with radiosity uv {m.Parts.Count} [{string.Join( ",", m.Layout.Distinct() )}] uv {m.Parts.SelectMany( x => x.Uv ).Select( x => x.X ).DefaultIfEmpty().Min():0.00}..{m.Parts.SelectMany( x => x.Uv ).Select( x => x.X ).DefaultIfEmpty().Max():0.00}, {m.Parts.SelectMany( x => x.Uv ).Select( x => x.Y ).DefaultIfEmpty().Min():0.00}..{m.Parts.SelectMany( x => x.Uv ).Select( x => x.Y ).DefaultIfEmpty().Max():0.00}" );
		Console.WriteLine( $"{z.Rects.Count} rectangles, {placed.Count} static placements" ); using var f = new StreamWriter( Path.Combine( dir, "match.csv" ) );
		foreach ( var r in z.Rects.OrderByDescending( r => r.Sw * r.Sh ) )
		{
			int w = (int)MathF.Round( r.Sw ), h = (int)MathF.Round( r.Sh ), rx = (int)MathF.Round( r.X ), ry = (int)MathF.Round( r.Y ); var s = r.System < 0 ? default : z.Systems[r.System]; var cand = new List<(double Score, int N, int I)>(); var cache = new Dictionary<string, (Vector3 P, Vector3 N, float D)[]>();
			for ( int i = 0; i < placed.Count; i++ )
			{
				var p = placed[i]; if ( r.System >= 0 && (p.Lo.X < s.Min.X - 0.5f || p.Lo.Y < s.Min.Y - 0.5f || p.Lo.Z < s.Min.Z - 0.5f || p.Hi.X > s.Max.X + 0.5f || p.Hi.Y > s.Max.Y + 0.5f || p.Hi.Z > s.Max.Z + 0.5f) ) continue;
				if ( !cache.TryGetValue( p.Mesh, out var ra ) ) cache[p.Mesh] = ra = Raster( meshes[p.Mesh], w, h, w, h ); double sum = 0; int cnt = 0, miss = 0;
				for ( int y = 0; y < h; y++ ) for ( int x = 0; x < w; x++ ) { int ai = (ry + y) * z.W + rx + x; if ( rx + x >= z.W || ry + y >= z.H || !z.Has[ai] ) continue; if ( ra[y * w + x].D > 1 ) { miss++; continue; } sum += Math.Max( -1, Vector3.Dot( Vector3.Normalize( Vector3.TransformNormal( ra[y * w + x].N, p.T ) ), z.Normal[ai] ) ); cnt++; }
				if ( cnt + miss > 0 ) cand.Add( ((sum - miss * 0.5) / (cnt + miss), cnt, i) );
			}
			var best = cand.OrderByDescending( c => c.Score ).Take( 4 ).ToList(); Console.WriteLine( $"{r.Id:X16} {w}x{h} at {rx},{ry} sys {r.System}: {cand.Count} candidates; " + string.Join( " | ", best.Select( b => $"{b.Score:0.00} ({b.N}) {placed[b.I].Mesh.Split( '/' )[^1]} @{placed[b.I].T.Translation.X:0.0},{placed[b.I].T.Translation.Y:0.0},{placed[b.I].T.Translation.Z:0.0}" ) ) );
			if ( best.Count > 0 ) f.WriteLine( $"{r.Id:X16};{w};{h};{r.System};{best[0].Score:0.000};{(best.Count > 1 ? best[1].Score : -9):0.000};{best[0].I};{placed[best[0].I].Mesh}" );
		}
	}
}

static class EnlightenRender
{
	// A picture of one zone lit only by the decoded sky light: software z-buffer over the zone's static meshes, each sampled
	// through its RadiosityTexCoord and its rectangle (enlmatch's match.csv). left = flat grey lit by a plain up/down ambient,
	// right = the decoded sky share. Objects without a lightmap are dark red.
	public static void Run( FrostbiteFileSystem fs, string radiosity, string world, string dir, float[] eye, float[] at )
	{
		fs.BuildGuidIndex(); var z = EnlightenMatch.Read( fs, radiosity ); const int W = 1280, H = 720;
		var rect = new Dictionary<int, (float X, float Y, float W, float H)>(); foreach ( var l in File.ReadAllLines( Path.Combine( dir, "match.csv" ) ) ) { var p = l.Split( ';' ); int i = int.Parse( p[6] ); var r = z.Rects.First( x => x.Id == Convert.ToUInt64( p[0], 16 ) && (int)MathF.Round( x.Sw ) == int.Parse( p[1] ) ); if ( float.Parse( p[4] ) > 0.2f && !rect.ContainsKey( i ) ) rect[i] = (r.X, r.Y, r.Sw, r.Sh); }
		var E = new Vector3( eye[0], eye[1], eye[2] ); var f = Vector3.Normalize( new Vector3( at[0], at[1], at[2] ) - E ); var rgt = Vector3.Normalize( Vector3.Cross( f, Vector3.UnitY ) ); var up = Vector3.Cross( rgt, f ); float k = H * 0.9f;
		var depth = new float[W * H]; Array.Fill( depth, float.MaxValue ); var mine = new Vector3[W * H]; var flat = new Vector3[W * H]; for ( int i = 0; i < W * H; i++ ) mine[i] = flat[i] = new Vector3( 0.35f, 0.45f, 0.6f );
		float Sky( float x, float y ) { float s = 0, w = 0; int x0 = (int)MathF.Floor( x - 0.5f ), y0 = (int)MathF.Floor( y - 0.5f ); for ( int j = 0; j < 2; j++ ) for ( int i = 0; i < 2; i++ ) { int xx = x0 + i, yy = y0 + j; if ( xx < 0 || yy < 0 || xx >= z.W || yy >= z.H ) continue; float q = (1 - MathF.Abs( x - 0.5f - xx )) * (1 - MathF.Abs( y - 0.5f - yy )); s += z.Sky[yy * z.W + xx] * q; w += q; } return w > 0 ? s / w : 0; }
		var meshes = new Dictionary<string, EnlightenMatch.LightMesh>(); int n = -1, lit = 0, unlit = 0;
		foreach ( var p in Levels.ReadSubWorld( fs, world, Matrix4x4.Identity ).Placements )
		{
			var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( mesh is null || fs.ReadEbx( mesh )?.Root.Get<EbxEnum>( "EnlightenType" ).Name != "EnlightenType_Static" ) continue;
			if ( !meshes.TryGetValue( mesh, out var m ) ) meshes[mesh] = m = EnlightenMatch.Load( fs, mesh ); if ( m is null ) continue; n++; bool has = rect.TryGetValue( n, out var r ); if ( has ) lit++; else unlit++;
			foreach ( var (P, N, Uv, I) in m.Parts ) { var v = P.Select( q => { var t = Vector3.Transform( q, p.Transform ) - E; return new Vector3( Vector3.Dot( t, rgt ), Vector3.Dot( t, up ), Vector3.Dot( t, f ) ); } ).ToArray();
				for ( int t = 0; t + 2 < I.Length; t += 3 )
				{
					var a = v[I[t]]; var b = v[I[t + 1]]; var c = v[I[t + 2]]; if ( a.Z < 0.5f || b.Z < 0.5f || c.Z < 0.5f ) continue; var sa = new Vector2( W / 2 + a.X / a.Z * k, H / 2 - a.Y / a.Z * k ); var sb = new Vector2( W / 2 + b.X / b.Z * k, H / 2 - b.Y / b.Z * k ); var sc = new Vector2( W / 2 + c.X / c.Z * k, H / 2 - c.Y / c.Z * k );
					float ar = (sb.X - sa.X) * (sc.Y - sa.Y) - (sc.X - sa.X) * (sb.Y - sa.Y); if ( MathF.Abs( ar ) < 1e-6f ) continue; int x0 = Math.Max( 0, (int)MathF.Min( sa.X, MathF.Min( sb.X, sc.X ) ) ), x1 = Math.Min( W - 1, (int)MathF.Max( sa.X, MathF.Max( sb.X, sc.X ) ) + 1 ), y0 = Math.Max( 0, (int)MathF.Min( sa.Y, MathF.Min( sb.Y, sc.Y ) ) ), y1 = Math.Min( H - 1, (int)MathF.Max( sa.Y, MathF.Max( sb.Y, sc.Y ) ) + 1 );
					var fn = Vector3.Normalize( Vector3.TransformNormal( Vector3.Cross( P[I[t + 1]] - P[I[t]], P[I[t + 2]] - P[I[t]] ), p.Transform ) ); if ( Vector3.Dot( fn, Vector3.Transform( P[I[t]], p.Transform ) - E ) > 0 ) fn = -fn;
					for ( int y = y0; y <= y1; y++ ) for ( int x = x0; x <= x1; x++ )
					{
						var q = new Vector2( x + 0.5f, y + 0.5f ); float u = ((sb.X - q.X) * (sc.Y - q.Y) - (sc.X - q.X) * (sb.Y - q.Y)) / ar, w = ((sc.X - q.X) * (sa.Y - q.Y) - (sa.X - q.X) * (sc.Y - q.Y)) / ar, g = 1 - u - w; if ( u < 0 || w < 0 || g < 0 ) continue;
						float iz = u / a.Z + w / b.Z + g / c.Z, dz = 1 / iz; int o = y * W + x; if ( dz >= depth[o] ) continue; depth[o] = dz; float amb = 0.25f + 0.25f * fn.Y; flat[o] = new Vector3( MathF.Sqrt( amb ) ); if ( !has ) { mine[o] = new Vector3( 0.25f, 0.05f, 0.05f ); continue; }
						var uv = (Uv[I[t]] * (u / a.Z) + Uv[I[t + 1]] * (w / b.Z) + Uv[I[t + 2]] * (g / c.Z)) * dz; mine[o] = new Vector3( MathF.Sqrt( Sky( r.X + uv.X * r.W, r.Y + uv.Y * r.H ) * 0.75f ) );
					}
				} }
		}
		using var os = File.Create( Path.Combine( dir, "zone_sky.bmp" ) ); int OW = W * 2, stride = OW * 3; var bw = new BinaryWriter( os ); bw.Write( (short)0x4D42 ); bw.Write( 54 + stride * H ); bw.Write( 0 ); bw.Write( 54 ); bw.Write( 40 ); bw.Write( OW ); bw.Write( H ); bw.Write( (short)1 ); bw.Write( (short)24 ); bw.Write( new byte[24] );
		for ( int y = H - 1; y >= 0; y-- ) for ( int x = 0; x < OW; x++ ) { var c = x < W ? flat[y * W + x] : mine[y * W + x - W]; bw.Write( (byte)Math.Clamp( c.Z * 255, 0, 255 ) ); bw.Write( (byte)Math.Clamp( c.Y * 255, 0, 255 ) ); bw.Write( (byte)Math.Clamp( c.X * 255, 0, 255 ) ); }
		Console.WriteLine( $"{lit} objects with a lightmap, {unlit} without" );
	}
}

static class EnlightenBlack
{
	// Texels with no sky light in the records: what the game's own texture holds there, and what else lights them.
	public static void Run( FrostbiteFileSystem fs, string zone, string dir )
	{
		EnlightenSkyVis.Run( fs, zone, dir ); (int W, int H, byte[] D) P( string n ) { var b = File.ReadAllBytes( Path.Combine( dir, n ) ); int i = 0, l = 0; while ( l < 3 ) if ( b[i++] == 10 ) l++; var s = System.Text.Encoding.ASCII.GetString( b, 3, 12 ).Split( '\n' )[0].Split( ' ' ); return (int.Parse( s[0] ), int.Parse( s[1] ), b[i..]); }
		var m = P( "sky_mine.ppm" ); var t = P( "sky_theirs.ppm" ); var a = P( "total_mine.ppm" ); int none = 0, noneT = 0, zero = 0, zeroT = 0, dark = 0, litElse = 0, pos = 0;
		for ( int i = 0; i < m.W * m.H; i++ ) { bool rec = !(m.D[3 * i] > 70 && m.D[3 * i + 1] == 0); int th = t.D[3 * i]; if ( !rec ) { none++; if ( th > 8 ) noneT++; } else if ( m.D[3 * i] <= 1 ) { zero++; if ( th > 8 ) zeroT++; if ( a.D[3 * i] < 5 ) dark++; else litElse++; } else pos++; }
		Console.WriteLine( $"texels: {pos} with sky light; {zero} in records but no sky ({zeroT} of them lit in the game's texture; {dark} get no light from anything, {litElse} get some from other surfaces); {none} in no record ({noneT} lit in the game's texture)" );
	}
}

static class EnlightenHash
{
	static ulong Fnv( ReadOnlySpan<byte> b, bool a, ulong h = 14695981039346656037 ) { foreach ( var x in b ) if ( a ) { h ^= x; h *= 1099511628211; } else { h *= 1099511628211; h ^= x; } return h; }
	static uint Fnv32( ReadOnlySpan<byte> b, bool a, uint h = 2166136261 ) { foreach ( var x in b ) if ( a ) { h ^= x; h *= 16777619; } else { h *= 16777619; h ^= x; } return h; }
	static ulong Djb64( ReadOnlySpan<byte> b, ulong h ) { foreach ( var x in b ) h = h * 33 ^ x; return h; }
	static uint Djb32( ReadOnlySpan<byte> b, uint h, bool add ) { foreach ( var x in b ) h = add ? h * 33 + x : h * 33 ^ x; return h; }
	static ulong M64A( ReadOnlySpan<byte> b, ulong seed ) { const ulong m = 0xc6a4a7935bd1e995; ulong h = seed ^ (ulong)b.Length * m; int i = 0; for ( ; i + 8 <= b.Length; i += 8 ) { ulong k = BitConverter.ToUInt64( b[i..] ); k *= m; k ^= k >> 47; k *= m; h ^= k; h *= m; } int r = b.Length & 7; if ( r > 0 ) { ulong t = 0; for ( int j = r - 1; j >= 0; j-- ) t |= (ulong)b[i + j] << 8 * j; h ^= t; h *= m; } h ^= h >> 47; h *= m; h ^= h >> 47; return h; }
	static uint M2( ReadOnlySpan<byte> b, uint seed ) { const uint m = 0x5bd1e995; uint h = seed ^ (uint)b.Length; int i = 0; for ( ; i + 4 <= b.Length; i += 4 ) { uint k = BitConverter.ToUInt32( b[i..] ); k *= m; k ^= k >> 24; k *= m; h *= m; h ^= k; } int r = b.Length & 3; if ( r > 0 ) { for ( int j = r - 1; j >= 0; j-- ) h ^= (uint)b[i + j] << 8 * j; h *= m; } h ^= h >> 13; h *= m; h ^= h >> 15; return h; }
	static uint M3( ReadOnlySpan<byte> b, uint h ) { int i = 0; for ( ; i + 4 <= b.Length; i += 4 ) { uint k = BitConverter.ToUInt32( b[i..] ); k *= 0xcc9e2d51; k = BitOperations.RotateLeft( k, 15 ); k *= 0x1b873593; h ^= k; h = BitOperations.RotateLeft( h, 13 ); h = h * 5 + 0xe6546b64; } uint t = 0; for ( int j = (b.Length & 3) - 1; j >= 0; j-- ) t |= (uint)b[i + j] << 8 * j; if ( (b.Length & 3) != 0 ) { t *= 0xcc9e2d51; t = BitOperations.RotateLeft( t, 15 ); t *= 0x1b873593; h ^= t; } h ^= (uint)b.Length; h ^= h >> 16; h *= 0x85ebca6b; h ^= h >> 13; h *= 0xc2b2ae35; h ^= h >> 16; return h; }
	// Every static placement of a zone through many byte layouts, mesh keys and hash functions, against the zone's ids (whole or either half).
	public static void Run( FrostbiteFileSystem fs, string radiosity, string world )
	{
		fs.BuildGuidIndex(); var d = fs.Read( fs.Res.Values.First( r => r.Name == radiosity ) ); int n = BitConverter.ToInt32( d, 0x10 ), t = BitConverter.ToInt32( d, 0x18 ); var full = new HashSet<ulong>(); var lo = new HashSet<uint>(); var hi = new HashSet<uint>();
		for ( int i = 0; i < n; i++ ) { ulong id = BitConverter.ToUInt64( d, t + 32 * i ); full.Add( id ); lo.Add( (uint)id ); hi.Add( (uint)(id >> 32) ); }
		var guidOf = fs.Ebx.Keys.ToDictionary( k => k, k => k ); var hits = new Dictionary<string, int>(); long tried = 0;
		static byte[] Cat( params byte[][] a ) => a.SelectMany( x => x ).ToArray(); static byte[] Fl( params float[] f ) => f.SelectMany( BitConverter.GetBytes ).ToArray();
		foreach ( var p in Levels.ReadSubWorld( fs, world, Matrix4x4.Identity ).Placements )
		{
			var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( mesh is null ) continue; var root = fs.ReadEbx( mesh ); if ( root?.Root.Get<EbxEnum>( "EnlightenType" ).Name != "EnlightenType_Static" ) continue;
			var m = p.Transform; var tr = new[] { m.M41, m.M42, m.M43 }; var rows = new[] { m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33 };
			var geo = new Dictionary<string, byte[]> { ["none"] = new byte[0], ["T"] = Fl( tr ), ["T0"] = Fl( tr[0], tr[1], tr[2], 0 ), ["T1"] = Fl( tr[0], tr[1], tr[2], 1 ), ["RT48"] = Fl( rows.Concat( tr ).ToArray() ), ["TR48"] = Fl( tr.Concat( rows ).ToArray() ), ["RT64_0"] = Fl( m.M11, m.M12, m.M13, 0, m.M21, m.M22, m.M23, 0, m.M31, m.M32, m.M33, 0, m.M41, m.M42, m.M43, 0 ), ["RT64_1"] = Fl( m.M11, m.M12, m.M13, 0, m.M21, m.M22, m.M23, 0, m.M31, m.M32, m.M33, 0, m.M41, m.M42, m.M43, 1 ), ["C48"] = Fl( m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43 ), ["C64"] = Fl( m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43, 0, 0, 0, 1 ) };
			foreach ( var q in new[] { 1f, 2f, 4f, 5f, 8f, 10f, 16f, 20f, 32f, 50f, 64f, 100f, 128f, 256f, 1000f, 1024f } ) { geo["Tround" + q] = tr.SelectMany( v => BitConverter.GetBytes( (int)MathF.Round( v * q ) ) ).ToArray(); geo["Ttrunc" + q] = tr.SelectMany( v => BitConverter.GetBytes( (int)(v * q) ) ).ToArray(); geo["Tfloor" + q] = tr.SelectMany( v => BitConverter.GetBytes( (int)MathF.Floor( v * q ) ) ).ToArray(); }
			string full1 = root.Root.Get<string>( "Name" ) ?? mesh; var keys = new Dictionary<string, byte[]> { ["-"] = new byte[0] }; byte[] A( string s ) => System.Text.Encoding.ASCII.GetBytes( s );
			foreach ( var (kn, s) in new[] { ("mesh", full1), ("bp", p.Blueprint ?? "") } ) { var l = s.ToLowerInvariant(); keys[kn] = A( s ); keys[kn + ".low"] = A( l ); foreach ( var (vn, v) in new[] { ("", s), (".low", l) } ) { keys[kn + vn + ".djb"] = BitConverter.GetBytes( Djb32( A( v ), 5381, false ) ); keys[kn + vn + ".djb+"] = BitConverter.GetBytes( Djb32( A( v ), 5381, true ) ); keys[kn + vn + ".fnv1"] = BitConverter.GetBytes( Fnv32( A( v ), false ) ); keys[kn + vn + ".fnv1a"] = BitConverter.GetBytes( Fnv32( A( v ), true ) ); keys[kn + vn + ".fnv64"] = BitConverter.GetBytes( Fnv( A( v ), true ) ); } }
			keys["fileguid"] = root.FileGuid.ToByteArray(); keys["instguid"] = root.Root.InstanceGuid.ToByteArray(); if ( root.Root["NameHash"] is uint nh ) keys["namehash"] = BitConverter.GetBytes( nh ); if ( fs.Res.TryGetValue( mesh, out var mr ) ) keys["rid"] = BitConverter.GetBytes( mr.ResRid ); var bpE = p.Blueprint is null ? null : fs.ReadEbx( p.Blueprint ); if ( bpE is not null ) { keys["bpfile"] = bpE.FileGuid.ToByteArray(); keys["bpinst"] = bpE.Root.InstanceGuid.ToByteArray(); }
			foreach ( var (gn, g) in geo ) foreach ( var (kn, k) in keys ) foreach ( var (on, buf) in new[] { ("k+g", Cat( k, g )), ("g+k", Cat( g, k )) } )
			{
				if ( buf.Length == 0 ) continue; var md = System.Security.Cryptography.MD5.HashData( buf ); var sh = System.Security.Cryptography.SHA1.HashData( buf );
				foreach ( var (hn, h) in new (string, ulong)[] { ("fnv1", Fnv( buf, false )), ("fnv1a", Fnv( buf, true )), ("djb64", Djb64( buf, 5381 )), ("djb64_0", Djb64( buf, 0 )), ("m64a", M64A( buf, 0 )), ("m64a_len", M64A( buf, 0xe17a1465 )), ("m64a_1", M64A( buf, 1 )), ("md5lo", BitConverter.ToUInt64( md, 0 )), ("md5hi", BitConverter.ToUInt64( md, 8 )), ("sha1", BitConverter.ToUInt64( sh, 0 )), ("xxh64", System.IO.Hashing.XxHash64.HashToUInt64( buf )), ("xxh3", System.IO.Hashing.XxHash3.HashToUInt64( buf )), ("crc64", BitConverter.ToUInt64( System.IO.Hashing.Crc64.Hash( buf ) )), ("m2", M2( buf, 0 )), ("m3", M3( buf, 0 )), ("fnv32", Fnv32( buf, false )), ("fnv32a", Fnv32( buf, true )), ("djb32", Djb32( buf, 5381, false )), ("djb32+", Djb32( buf, 5381, true )), ("crc32", System.IO.Hashing.Crc32.HashToUInt32( buf )) } )
				{
					tried++; ulong sw = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness( h ); if ( full.Contains( h ) || full.Contains( sw ) || lo.Contains( (uint)h ) || hi.Contains( (uint)h ) || (h >> 32 != 0 && (lo.Contains( (uint)(h >> 32) ) || hi.Contains( (uint)(h >> 32) ))) ) { var name = $"{hn}( {on}: {kn}, {gn} )"; hits[name] = hits.GetValueOrDefault( name ) + 1; }
				}
			}
		}
		Console.WriteLine( $"{tried} hashes tried against {full.Count} ids: {hits.Count} combinations with a hit" ); foreach ( var h in hits.OrderByDescending( x => x.Value ).Take( 12 ) ) Console.WriteLine( $"  {h.Value} x {h.Key}" );
	}
}

static class EnlightenClusters
{
	static int Al( int x ) => (x + 15) & ~15;
	static double Rev( int v ) { double r = 0, f = 0.5; for ( int i = 0; i < 8; i++, f /= 2 ) if ( (v >> i & 1) != 0 ) r += f; return r; }
	internal static readonly Vector3[] Dir = Enumerable.Range( 0, 256 ).Select( i => { double z = 1 - 2 * (Rev( (256 - i) & 255 ) + 1 / 256.0), q = Math.Sqrt( Math.Max( 0, 1 - z * z ) ), p = 2 * Math.PI * i / 256; return new Vector3( (float)(q * Math.Cos( p )), (float)(q * Math.Sin( p )), (float)z ); } ).ToArray();
	// GUID of every lit area -> its leaf patches (position, facing) and its leaf / merged counts.
	internal static Dictionary<string, (Vector3[] P, Vector3[] N, int Leaves, int Merged)> Load( byte[] d )
	{
		int I( int o ) => BitConverter.ToInt32( d, o ); float F( int o ) => BitConverter.ToSingle( d, o ); int ns = I( 0x28 ), st = I( 0x2c ); var o2 = new Dictionary<string, (Vector3[], Vector3[], int, int)>(); var gd = new List<int>(); int last = 0;
		for ( int g = 0; g + 8 <= d.Length; g += 4 ) if ( d[g] == 'G' && d[g + 1] == 'E' && I( g + 4 ) <= 64 ) { if ( d[g + 2] == 'D' && d[g + 3] == 'G' ) gd.Add( g ); if ( d[g + 2] == 'S' && d[g + 3] == 'G' ) last = g; }
		bool Rec( int o ) { if ( o + 32 > d.Length || F( o + 12 ) != 1f || I( o + 28 ) != 0 ) return false; var n = new Vector3( F( o + 16 ), F( o + 20 ), F( o + 24 ) ); return MathF.Abs( n.LengthSquared() - 1 ) < 0.02f; }
		int at = last; for ( int s = 0; s < ns && s < gd.Count; s++ )
		{
			int leaves = I( gd[s] + 8 ), merged = I( gd[s] + 12 ); if ( leaves > 0 ) while ( at + 32 <= d.Length && !Rec( at ) ) at += 16; var p = new Vector3[leaves]; var n = new Vector3[leaves];
			for ( int i = 0; i < leaves; i++, at += 32 ) { if ( at + 32 > d.Length ) break; p[i] = new( F( at ), F( at + 4 ), F( at + 8 ) ); n[i] = new( F( at + 16 ), F( at + 20 ), F( at + 24 ) ); }
			o2[Convert.ToHexString( d, I( st + 0x70 * s + 64 ), 16 )] = (p, n, leaves, merged);
		}
		return o2;
	}
	public static void Run( FrostbiteFileSystem fs, string radiosity, string world, string dir )
	{
		fs.BuildGuidIndex(); var d = fs.Read( fs.Res.Values.First( r => r.Name == radiosity ) ); int U( int o ) => BitConverter.ToUInt16( d, o ); int I( int o ) => BitConverter.ToInt32( d, o ); var z = EnlightenMatch.Read( fs, radiosity ); var cl = Load( d );
		// world position of each texel of the objects matched beyond doubt
		var pos = new Vector3?[z.W * z.H]; var placed = new List<(string Mesh, Matrix4x4 T)>(); foreach ( var p in Levels.ReadSubWorld( fs, world, Matrix4x4.Identity ).Placements ) { var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( mesh is null || fs.ReadEbx( mesh )?.Root.Get<EbxEnum>( "EnlightenType" ).Name != "EnlightenType_Static" ) continue; placed.Add( (mesh, p.Transform) ); }
		foreach ( var l in File.ReadAllLines( Path.Combine( dir, "match.csv" ) ) ) { var q = l.Split( ';' ); if ( !q[7].Contains( "/buildings/" ) || float.Parse( q[4] ) < 0.6f ) continue; var r = z.Rects.First( x => x.Id == Convert.ToUInt64( q[0], 16 ) ); int w = (int)MathF.Round( r.Sw ), h = (int)MathF.Round( r.Sh ), rx = (int)MathF.Round( r.X ), ry = (int)MathF.Round( r.Y ); var pl = placed[int.Parse( q[6] )]; var ra = EnlightenMatch.Raster( EnlightenMatch.Load( fs, pl.Mesh ), w, h, w, h ); for ( int y = 0; y < h; y++ ) for ( int x = 0; x < w; x++ ) if ( ra[y * w + x].D < 0.6f ) pos[(ry + y) * z.W + rx + x] = Vector3.Transform( ra[y * w + x].P, pl.T ); }
		var gs = new List<int>(); for ( int g = 0; g + 8 <= d.Length; g += 4 ) if ( d[g] == 'G' && d[g + 1] == 'E' && d[g + 2] == 'S' && d[g + 3] == 'G' && I( g + 4 ) <= 64 ) gs.Add( g );
		var hyp = new (string N, Func<int, int, int, int> F)[] { ("leaf = index", ( i, a, b ) => i < a ? i : -1), ("leaf = index - merged", ( i, a, b ) => i >= b ? i - b : -1), ("leaf = leaves-1-index", ( i, a, b ) => i < a ? a - 1 - i : -1) }; var sum = new double[hyp.Length]; var wt = new double[hyp.Length]; var hist = new double[hyp.Length, 21]; double total = 0, inLow = 0;
		for ( int s = 0; s < gs.Count; s++ )
		{
			int g = gs[s], n = I( g + 8 ), K = I( g + 12 ), gu = g + 32 + 16 * n;
			for ( int r = 0; r < n; r++ )
			{
				int e = g + 32 + 16 * r, A = U( e ), B = U( e + 2 ), C = U( e + 4 ), q = e + I( e + 12 ), cnt = q + 4 * C, bas = q + Al( 4 * C + 4 * K ), nib = bas + B * C, xy = nib + A * C / 2; if ( A != 4 * B ) continue; int p = 0;
				for ( int k = 0; k < K; k++ )
				{
					int c = U( cnt + 2 * k ); bool have = cl.TryGetValue( Convert.ToHexString( d, gu + 16 * k, 16 ), out var sy );
					for ( int i = 0; i < c && p < C; i++, p++ ) { if ( !have ) continue; int ix = U( q + 2 * C + 2 * p ); for ( int b = 0; b < B; b++ ) { int x = z.Systems[s].X + U( xy + 2 * b ), y = z.Systems[s].Y + U( xy + 2 * A + 2 * b ); if ( pos[y * z.W + x] is not { } P ) continue; int v = d[nib + (b * C + p) / 2]; v = (p & 1) == 0 ? v & 15 : v >> 4; if ( v == 0 ) continue; double w = U( q + 2 * p ) * v * v; total += w; if ( ix < sy.Leaves ) inLow += w; for ( int h = 0; h < hyp.Length; h++ ) { int L = hyp[h].F( ix, sy.Leaves, sy.Merged ); if ( L < 0 ) continue; var to = sy.P[L] - P; if ( to.Length() < 4 ) continue; double cos = Vector3.Dot( Vector3.Normalize( to ), Dir[d[bas + b * C + p]] ); sum[h] += w * cos; wt[h] += w; hist[h, (int)Math.Clamp( (cos + 1) * 10, 0, 20 )] += w; } } }
				}
			}
		}
		Console.WriteLine( $"{cl.Count} areas, share of light from indices below the leaf count {100 * inLow / total:0}%" ); for ( int h = 0; h < hyp.Length; h++ ) Console.WriteLine( $"{hyp[h].N,-24} mean cosine {sum[h] / wt[h]:0.000}   " + string.Join( " ", Enumerable.Range( 0, 21 ).Select( i => $"{100 * hist[h, i] / wt[h]:0}" ) ) );
	}
}

static class EnlightenCheck
{
	// The mount's own Enlighten code on one zone: how many objects it identifies and how surely, whether merged patches lie
	// where their children say, its sky against the game's baked texture, and timings. Then a picture (enlrender's view).
	public static void Run( FrostbiteFileSystem fs, string radiosity, string world, string dir )
	{
		fs.BuildGuidIndex(); var sw = System.Diagnostics.Stopwatch.StartNew(); var z = EnlightenZone.Read( radiosity, fs.Read( fs.Res.Values.First( r => r.Name == radiosity ) ) ); var byGuid = new Dictionary<string, EnlightenArea>(); foreach ( var a in z.Areas ) byGuid[a.Guid] = a; EnlightenArea Find( string g ) => byGuid.GetValueOrDefault( g ); Console.WriteLine( $"read {sw.ElapsedMilliseconds} ms: {z.Rects.Count} rectangles, {z.Areas.Length} areas, {z.Areas.Sum( a => a.Position.Length )} patches" ); sw.Restart();
		var meshes = new Dictionary<string, LightmapMesh>(); var objects = new List<EnlightenZone.Candidate>(); var names = new List<string>();
		foreach ( var p in Levels.ReadSubWorld( fs, world, Matrix4x4.Identity ).Placements.Concat( Levels.ReadLayers( fs, world, Matrix4x4.Identity ) ) )
		{
			var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( mesh is null || fs.ReadEbx( mesh )?.Root.Get<EbxEnum>( "EnlightenType" ).Name != "EnlightenType_Static" ) continue; if ( !meshes.TryGetValue( mesh, out var m ) ) meshes[mesh] = m = LightmapMesh.Load( fs, mesh ); if ( m is null || !m.HasUv ) continue;
			objects.Add( new() { Mesh = m, Transform = p.Transform } ); names.Add( mesh.Split( '/' )[^1] );
		}
		Console.WriteLine( $"{objects.Count} static objects loaded in {sw.ElapsedMilliseconds} ms" ); sw.Restart(); int found = z.FindObjects( objects, Find ); Console.WriteLine( $"identified {found} of {z.Rects.Count} rectangles in {sw.ElapsedMilliseconds} ms" );
		foreach ( var g in z.Rects.Where( r => r.Object < 0 ).GroupBy( r => $"{r.W:0}x{r.H:0}" ) ) Console.WriteLine( $"  not found: {g.Count()} x {g.Key} (areas {string.Join( ",", g.Select( r => r.Area ).Distinct() )})" );
		Console.WriteLine( "objects without a rectangle: " + string.Join( ", ", Enumerable.Range( 0, objects.Count ).Where( i => z.Rects.All( r => r.Object != i ) ).GroupBy( i => names[i] ).Select( g => $"{g.Count()} {g.Key}" ) ) );
		Console.WriteLine( $"patches with a texel of their own: {z.Areas.Sum( a => a.LeafTexel?.Count( t => t >= 0 ) ?? 0 )} of {z.Areas.Sum( a => a.Position.Length )}" );
		Console.WriteLine( $"merge trees: {z.Areas.Count( a => a.Children.Sum( c => (int)c ) == Math.Max( 0, a.Nodes - 1 ) )} of {z.Areas.Length} have exactly nodes - 1 children" );
		var white = EnlightenZone.BuildSky( Enumerable.Repeat( Vector3.One, 384 ).ToArray() ); sw.Restart(); foreach ( var a in z.Areas ) z.Solve( a, white, _ => null ); Console.WriteLine( $"solved in {sw.ElapsedMilliseconds} ms; sky share mean {z.Light.Where( l => l.W > 0 ).Average( l => l.X ):0.000}" );
		// one bounce: patches return 40% of the sky light they get
		foreach ( var a in z.Areas ) { a.Radiance = new Vector3[a.Nodes]; for ( int i = 0; i < a.LeafTexel.Length; i++ ) if ( a.LeafTexel[i] >= 0 ) { var l = z.Light[a.LeafTexel[i]]; a.Radiance[i] = new Vector3( l.X, l.Y, l.Z ) * 0.4f; } a.Merge(); }
		foreach ( var a in z.Areas ) z.Solve( a, white, Find ); Console.WriteLine( $"with one bounce off this zone's own surfaces: mean {z.Light.Where( l => l.W > 0 ).Average( l => l.X ):0.000}" );
		File.WriteAllLines( Path.Combine( dir, "match2.csv" ), z.Rects.Where( r => r.Object >= 0 ).Select( r => $"{r.Id:X16};{r.W:0};{r.H:0};{r.Area};{names[r.Object]};{objects[r.Object].Transform.Translation}" ) );
	}
}

static class EmissiveSurvey
{
	// Materials on baked (static) meshes of the radiosity zones: which parameters and textures speak of emission, how many
	// sections use them, and the formats their diffuse textures come in.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var lib = new MaterialLibrary( fs ); lib.Build(); var par = new Dictionary<string, int>(); var tex = new Dictionary<string, int>(); var sh = new Dictionary<string, (int N, string Ex)>(); var dif = new Dictionary<string, int>(); var fmt = new Dictionary<string, int>(); int sections = 0, meshes = 0, withDiffuse = 0; var seen = new HashSet<string>();
		foreach ( var z in fs.Res.Values.Where( r => r.ResType == EnlightenZone.ResType && r.Name.Contains( "_zs_radiosity/zone_" ) ).OrderBy( r => r.Name ).Where( ( _, i ) => i % 6 == 0 ) )
		{
			var world = z.Name.Replace( "_zs_radiosity/zone_", "_zs_zs_" ); if ( !fs.Ebx.ContainsKey( world ) ) continue;
			foreach ( var p in Levels.ReadSubWorld( fs, world, Matrix4x4.Identity ).Placements )
			{
				var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( mesh is null || !seen.Add( mesh ) ) continue; var e = fs.ReadEbx( mesh ); if ( e?.Root.Get<EbxEnum>( "EnlightenType" ).Name != "EnlightenType_Static" || !fs.Res.TryGetValue( mesh, out var mr ) ) continue; meshes++;
				foreach ( var s in MeshSet.Read( fs.Read( mr ), mr.ResMeta ).Lods[0].Sections )
				{
					SectionMaterial sm; try { sm = lib.Resolve( e, s.MaterialId ); } catch { continue; } if ( sm is null ) continue; sections++; bool em = false;
					foreach ( var v in sm.Vectors.Keys.Concat( sm.Bools.Keys ) ) if ( v.Contains( "miss", StringComparison.OrdinalIgnoreCase ) || v.Contains( "glow", StringComparison.OrdinalIgnoreCase ) ) { par[v] = par.GetValueOrDefault( v ) + 1; em = true; }
					foreach ( var (pn, tn) in sm.AllTextures ) { if ( pn.Contains( "miss", StringComparison.OrdinalIgnoreCase ) ) { tex[pn] = tex.GetValueOrDefault( pn ) + 1; em = true; } if ( pn.Contains( "iff", StringComparison.OrdinalIgnoreCase ) ) dif[pn] = dif.GetValueOrDefault( pn ) + 1; }
					if ( sm.Diffuse is { } df ) { withDiffuse++; if ( fs.Res.TryGetValue( df, out var tr ) ) { var t = TextureResource.Read( fs.Read( tr ), tr.ResMeta ); var f = TextureFormats.FromRenderFormat( t.PixelFormat )?.Name ?? "?"; fmt[f] = fmt.GetValueOrDefault( f ) + 1; } }
					var leaf = sm.ShaderName?.Split( '/' )[^1] ?? "-"; if ( em || leaf.Contains( "miss" ) ) sh[leaf] = (sh.GetValueOrDefault( leaf ).N + 1, mesh.Split( '/' )[^1] );
				}
			}
		}
		Console.WriteLine( $"{meshes} static meshes, {sections} sections, {withDiffuse} with a diffuse texture" ); string T( Dictionary<string, int> d ) => string.Join( ", ", d.OrderByDescending( x => x.Value ).Take( 22 ).Select( x => $"{x.Key} {x.Value}" ) );
		Console.WriteLine( "emission parameters: " + T( par ) ); Console.WriteLine( "emission textures: " + T( tex ) ); Console.WriteLine( "diffuse parameters: " + T( dif ) ); Console.WriteLine( "diffuse formats: " + T( fmt ) ); Console.WriteLine( "emissive shaders: " + string.Join( ", ", sh.OrderByDescending( x => x.Value.N ).Take( 24 ).Select( x => $"{x.Key} {x.Value.N} ({x.Value.Ex})" ) ) );
	}
}

static class MaterialDump
{
	// Every parameter of one mesh's materials.
	public static void Run( FrostbiteFileSystem fs, string mesh )
	{
		fs.BuildGuidIndex(); var lib = new MaterialLibrary( fs ); lib.Build(); var n = fs.Ebx.Keys.First( k => k.EndsWith( mesh, StringComparison.OrdinalIgnoreCase ) ); var e = fs.ReadEbx( n ); var mr = fs.Res[n];
		foreach ( var s in MeshSet.Read( fs.Read( mr ), mr.ResMeta ).Lods[0].Sections ) { var sm = lib.Resolve( e, s.MaterialId ); Console.WriteLine( $"{s.MaterialName}: {sm.ShaderName}\n   {string.Join( "; ", sm.AllTextures.Select( t => t.Parameter + "=" + t.Texture ) )}\n   {string.Join( "; ", sm.Vectors.Select( v => v.Key + "=" + string.Join( ",", v.Value ) ) )}\n   {string.Join( "; ", sm.Bools.Select( v => v.Key + "=" + v.Value ) )}\n   {string.Join( "; ", sm.Arrays.Select( v => v.Key + "=" + string.Join( "/", v.Value.Select( x => string.Join( ",", x ) ) ) ) )}" ); }
	}
}

static class ColourCheck
{
	// Mean albedo and emission per mesh named, and over a zone's patches.
	public static void Run( FrostbiteFileSystem fs, string[] meshes )
	{
		fs.BuildGuidIndex(); var lib = new MaterialLibrary( fs ); lib.Build(); var col = new SurfaceColours( fs ); var sw = System.Diagnostics.Stopwatch.StartNew(); int n = 0;
		foreach ( var part in meshes ) foreach ( var name in fs.Ebx.Keys.Where( k => k.EndsWith( part, StringComparison.OrdinalIgnoreCase ) && fs.Res.ContainsKey( k ) ).Take( 1 ) )
		{ var e = fs.ReadEbx( name ); foreach ( var s in MeshSet.Read( fs.Read( fs.Res[name] ), fs.Res[name].ResMeta ).Lods[0].Sections.Take( 6 ) ) { var sm = lib.Resolve( e, s.MaterialId ); var c = col.Of( sm ); n++; Console.WriteLine( $"{name.Split( '/' )[^1]} / {s.MaterialName} [{sm.ShaderName?.Split( '/' )[^1]}]: albedo {c.Albedo:0.00} emission {c.Emission:0.0} windows {c.Windows:0.0}" ); } }
		Console.WriteLine( $"{n} materials in {sw.ElapsedMilliseconds} ms" );
	}
}

static class ShaderUse
{
	// How often each shader is drawn in the streamed city: sections x placements, over every zone and its layers. CSV: shader;uses;meshes;example mesh.
	public static void Run( FrostbiteFileSystem fs, string path )
	{
		fs.BuildGuidIndex(); var lib = new MaterialLibrary( fs ); lib.Build(); var uses = new Dictionary<string, (long Uses, HashSet<string> Meshes)>(); var cache = new Dictionary<string, List<string>>(); int worlds = 0;
		foreach ( var world in fs.Ebx.Keys.Where( k => System.Text.RegularExpressions.Regex.IsMatch( k, @"^levels/sp/sp_maincity/[^/]+_zs_zs_\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) || k.EndsWith( "sp_maincity/backdrops/backdrops", StringComparison.OrdinalIgnoreCase ) || k.Equals( "levels/sp/sp_maincity/sp_maincity", StringComparison.OrdinalIgnoreCase ) ) )
		{
			worlds++; IEnumerable<Placement> all; try { all = Levels.ReadSubWorld( fs, world, Matrix4x4.Identity ).Placements.Concat( Levels.ReadLayers( fs, world, Matrix4x4.Identity ) ); } catch { continue; }
			foreach ( var p in all )
			{
				var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( mesh is null ) continue;
				if ( !cache.TryGetValue( mesh, out var list ) ) { cache[mesh] = list = new(); try { var e = fs.ReadEbx( mesh ); var lod = MeshSet.Read( fs.Read( fs.Res[mesh] ), fs.Res[mesh].ResMeta ).Lods[0]; foreach ( var s in lod.Sections ) if ( lod.IsRenderable( s ) && lib.Resolve( e, s.MaterialId )?.ShaderName is { } n ) list.Add( n ); } catch { } }
				foreach ( var n in list ) { if ( !uses.TryGetValue( n, out var u ) ) uses[n] = u = (0, new()); u.Meshes.Add( mesh ); uses[n] = (u.Uses + 1, u.Meshes); }
			}
		}
		File.WriteAllLines( path, uses.OrderByDescending( x => x.Value.Uses ).Select( x => $"{x.Key};{x.Value.Uses};{x.Value.Meshes.Count};{x.Value.Meshes.First()}" ) ); Console.WriteLine( $"{worlds} worlds, {uses.Count} shaders, {uses.Sum( x => x.Value.Uses )} sections drawn" );
	}
}

static class ArrayUse
{
	// Every texture array a mesh section's material names (or its shader bakes in), by shader and slot: format, size, slices, and the slice tables that index it.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var lib = new MaterialLibrary( fs ); lib.Build(); var slots = new Dictionary<string, (int N, HashSet<string> Assets, int TableMax, int OverEnd)>(); var arr = new Dictionary<string, (string F, int W, int H, int S, int M)?>(); var tables = new Dictionary<string, int>();
		(string F, int W, int H, int S, int M)? Arr( string a ) { if ( arr.TryGetValue( a, out var r ) ) return r; try { var t = fs.ReadTextureArray( a ); r = (t.Format.Name, t.Header.Width, t.Header.Height, t.Slices, t.Mips); } catch { r = null; } return arr[a] = r; }
		foreach ( var name in fs.Res.Values.Where( r => r.ResType == 0x49B156D4 ).Select( r => r.Name ) )
		{
			EbxPartition e; int count; try { e = fs.ReadEbx( name ); count = e.Root.List( "Materials" ).Count; } catch { continue; }
			for ( int i = 0; i < count; i++ )
			{
				SectionMaterial sm; try { sm = lib.Resolve( e, i ); } catch { continue; } if ( sm?.ShaderName is null ) continue; string sh = sm.ShaderName[(sm.ShaderName.LastIndexOf( '/' ) + 1)..];
				foreach ( var (p, t) in sm.AllTextures ) { if ( t is null || !t.Contains( "/ta_" ) && !t.Contains( "array" ) ) continue; if ( Arr( t ) is not { } a ) continue; var k = $"{sh};{p};{a.F};{a.W}x{a.H}"; if ( !slots.TryGetValue( k, out var s ) ) s = (0, new(), 0, 0); s.Assets.Add( t + ":" + a.S + "s" + a.M + "m" ); s.N++; slots[k] = s; }
				if ( sm.Arrays.Count > 0 ) foreach ( var a in sm.Arrays ) { var k = $"{sh} {a.Key}[{a.Value.Length}]"; tables[k] = tables.GetValueOrDefault( k ) + 1; }
			}
		}
		foreach ( var s in slots.OrderBy( x => x.Key ) ) Console.WriteLine( $"{s.Key} | {s.Value.N} uses, {s.Value.Assets.Count} assets, e.g. {s.Value.Assets.First()}" ); Console.WriteLine( "tables:" ); foreach ( var t in tables.OrderBy( x => x.Key ) ) Console.WriteLine( $"  {t.Key} x{t.Value}" );
	}
}

static class LiftAudit
{
	// Every shader the mount lifts, with the game's own surface type and passes beside what the lifter decided, and which of the
	// parameters that city materials set it has no input for. TSV.
	public static void Run( FrostbiteFileSystem fs, string path )
	{
		fs.BuildGuidIndex(); var lib = CatalystLiftInputs.LoadLibrary( fs ); var shaders = fs.Ebx.Keys.Where( n => lib.TryGet( n, out _ ) ).ToList(); var mats = new MaterialLibrary( fs ); mats.Build();
		var inputs = new CatalystLiftInputs( fs, lib, shaders, mats, _ => { } ); Frostbite3.ShaderLift.LiftContext.CatalystFog = true; Frostbite3.ShaderLift.LiftContext.EngineFeatures = true; Frostbite3.ShaderLift.LiftContext.Lightmap = true; Frostbite3.ShaderLift.LiftContext.RuntimeArrays = true; Frostbite3.ShaderLift.LiftContext.InteriorGlow = true;
		inputs.IncludeResolver = n => File.Exists( "../../Assets/shaders/" + n ) ? File.ReadAllLines( "../../Assets/shaders/" + n ) : null; Frostbite3.ShaderLift.LiftContext.Inputs = inputs; Frostbite3.ShaderLift.LiftContext.All = true; Frostbite3.ShaderLift.LiftContext.Reset(); var harvest = new Frostbite3.ShaderLift.Harvest();
		// what materials set, by shader
		var set = new Dictionary<string, Dictionary<string, (int N, string Ex)>>( StringComparer.OrdinalIgnoreCase );
		foreach ( var name in fs.Res.Values.Where( r => r.ResType == 0x49B156D4 ).Select( r => r.Name ) )
		{
			EbxPartition e; int count; try { e = fs.ReadEbx( name ); count = e.Root.List( "Materials" ).Count; } catch { continue; }
			for ( int i = 0; i < count; i++ )
			{
				SectionMaterial sm; try { sm = mats.Resolve( e, i ); } catch { continue; } if ( sm?.ShaderName is null ) continue; if ( !set.TryGetValue( sm.ShaderName, out var d ) ) set[sm.ShaderName] = d = new( StringComparer.Ordinal );
				void Add( string k, string v ) { d.TryGetValue( k, out var x ); d[k] = (x.N + 1, x.Ex ?? v); }
				foreach ( var (p, t) in sm.AllTextures ) Add( "T:" + p, t ); foreach ( var v in sm.Vectors ) Add( "V:" + v.Key, string.Join( ",", v.Value ) ); foreach ( var b in sm.Bools ) Add( "B:" + b.Key, b.Value.ToString() ); foreach ( var a in sm.Arrays ) Add( "A:" + a.Key, a.Value.Length.ToString() );
			}
		}
		var o = new List<string> { "asset\ttype\tpasses\tfamily\tkind\ttranslucent\talphatest\tstates\tunmatched\tunset\tflags" };
		foreach ( var asset in shaders )
		{
			if ( inputs.Focus( asset ) ) Frostbite3.ShaderLift.LiftContext.ResetLists(); uint type = lib.ShaderTypes[ShaderDatabase.HashName( asset )];
			foreach ( var s in Frostbite3.ShaderLift.LiftContext.LoadSources( "^" + System.Text.RegularExpressions.Regex.Escape( inputs.LeafOf( asset ) ) + "$" ) )
			{
				Frostbite3.ShaderLift.Lifted r; try { r = Frostbite3.ShaderLift.Lifter.Lift( s, harvest ); } catch ( Exception ex ) { o.Add( $"{asset}\t{type & 0xFF}\t\tFAILED {ex.Message}" ); continue; } if ( r is null ) continue;
				var have = r.Textures.Select( t => "T:" + t.Name ).Concat( r.Params.Select( p => (p.IsArray ? "A:" : p.IsBool ? "B:" : "V:") + p.Key ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
				var given = set.GetValueOrDefault( asset ); var bad = given is null ? "" : string.Join( ", ", given.Where( g => !have.Contains( g.Key ) ).OrderByDescending( g => g.Value.N ).Select( g => $"{g.Key}x{g.Value.N}" ) );
				var states = string.Join( " ", System.Text.RegularExpressions.Regex.Matches( r.Text, @"RenderState\( (SrcBlend|DstBlend), (\w+) \)" ).Select( m => m.Groups[2].Value ) );
				o.Add( string.Join( "\t", asset, type & 0xFF, ((type >> 16) & 0xFF).ToString( "X2" ), r.Family, s.Companion ?? "main", r.Translucent ? 1 : 0, r.AlphaTest ? 1 : 0, states, bad, "", string.Join( " | ", r.Flags.Distinct() ) ) );
			}
		}
		File.WriteAllLines( path, o ); Console.WriteLine( $"{o.Count - 1} passes" );
	}
}

static class ShaderMats
{
	// Every mesh section on one shader: material, textures, vectors.
	public static void Run( FrostbiteFileSystem fs, string shader )
	{
		fs.BuildGuidIndex(); var mats = new MaterialLibrary( fs ); mats.Build(); int n = 0;
		foreach ( var name in fs.Res.Values.Where( r => r.ResType == 0x49B156D4 ).Select( r => r.Name ) )
		{
			EbxPartition e; int count; try { e = fs.ReadEbx( name ); count = e.Root.List( "Materials" ).Count; } catch { continue; }
			for ( int i = 0; i < count; i++ )
			{
				SectionMaterial sm; try { sm = mats.Resolve( e, i ); } catch { continue; } if ( sm?.ShaderName is null || !sm.ShaderName.EndsWith( "/" + shader, StringComparison.OrdinalIgnoreCase ) ) continue;
				Console.WriteLine( $"{name} [{sm.MaterialName}] {string.Join( " ", sm.AllTextures.Select( t => t.Parameter + "=" + t.Texture ) )} {string.Join( " ", sm.Vectors.Select( v => v.Key + "=" + string.Join( ",", v.Value ) ) )} {string.Join( " ", sm.Bools.Select( b => b.Key + "=" + b.Value ) )} {string.Join( " ", sm.Arrays.Select( a => a.Key + "=" + string.Join( "/", a.Value.Select( x => x[0] ) ) ) )}" ); n++;
			}
		}
		Console.WriteLine( n + " sections" );
	}
}

static class VariationUse
{
	// Placements of meshes that use a shader (by leaf pattern), by the ObjectVariation they name; then the whole city's share of varied placements.
	public static void Run( FrostbiteFileSystem fs, string pattern )
	{
		fs.BuildGuidIndex(); var lib = new MaterialLibrary( fs ); lib.Build(); var rx = new System.Text.RegularExpressions.Regex( pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase ); var names = new Dictionary<uint, string>();
		foreach ( var (n, t) in fs.EbxRootType ) if ( t == "ObjectVariation" ) { names[ShaderDatabase.HashName( n )] = n; if ( fs.ReadEbx( n )?.Root.Get<uint>( "NameHash" ) is uint h and > 0 ) names[h] = n; }
		Console.WriteLine( $"{names.Count} variation names" ); var cache = new Dictionary<string, string>(); var rows = new Dictionary<string, int>(); int total = 0, varied = 0;
		foreach ( var world in fs.Ebx.Keys.Where( k => System.Text.RegularExpressions.Regex.IsMatch( k, @"^levels/sp/sp_maincity/[^/]+_zs_zs_\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) ) )
		{
			IEnumerable<Placement> all; try { all = Levels.ReadSubWorld( fs, world, Matrix4x4.Identity ).Placements.Concat( Levels.ReadLayers( fs, world, Matrix4x4.Identity ) ); } catch { continue; }
			foreach ( var p in all )
			{
				total++; if ( p.Variation != 0 ) varied++; var mesh = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( mesh is null ) continue;
				if ( !cache.TryGetValue( mesh, out var hit ) ) { hit = ""; try { var e = fs.ReadEbx( mesh ); for ( int i = 0; i < e.Root.List( "Materials" ).Count; i++ ) if ( lib.Resolve( e, i )?.ShaderName is { } s && rx.IsMatch( s ) ) hit = s[(s.LastIndexOf( '/' ) + 1)..]; } catch { } cache[mesh] = hit; }
				if ( hit.Length == 0 ) continue; var key = $"{hit} | {mesh[(mesh.LastIndexOf( '/' ) + 1)..]} | {(p.Variation == 0 ? "none" : names.GetValueOrDefault( p.Variation, "0x" + p.Variation.ToString( "X8" ) ))}"; rows[key] = rows.GetValueOrDefault( key ) + 1;
			}
		}
		foreach ( var r in rows.OrderByDescending( x => x.Value ) ) Console.WriteLine( $"{r.Value,5} {r.Key}" ); Console.WriteLine( $"{varied} of {total} placements varied" );
	}
}

static class VariationRows
{
	// What the variation databases hold for a variation: how often a material carries its own shader, textures, and what one looks like.
	public static void Run( FrostbiteFileSystem fs, string mesh, int show )
	{
		fs.BuildGuidIndex(); int entries = 0, mats = 0, own = 0, tex = 0, unresolved = 0; var seen = new HashSet<(Guid, uint)>(); var types = new Dictionary<string, int>();
		foreach ( var (name, entry) in fs.Ebx )
		{
			if ( !name.Contains( "meshvariationdb", StringComparison.OrdinalIgnoreCase ) ) continue; var db = EbxReader.Read( fs.Read( entry ) ); if ( db.Root?.Type != "MeshVariationDatabase" ) continue;
			foreach ( EbxObject e in db.Root.List( "Entries" ) )
			{
				uint hash = e.Get<uint>( "VariationAssetNameHash" ); if ( hash == 0 || e["Mesh"] is not EbxPointer { Kind: EbxPointerKind.External } m || !seen.Add( (m.FileGuid, hash) ) ) continue; entries++;
				string mn = fs.EbxByGuid.GetValueOrDefault( m.FileGuid, "?" ); bool print = show > 0 && mn.EndsWith( mesh, StringComparison.OrdinalIgnoreCase ); if ( print ) { show--; Console.WriteLine( $"{mn} variation {hash:X8}" ); }
				foreach ( EbxObject r in e.List( "Materials" ) )
				{
					mats++; if ( r["MaterialVariation"] is EbxPointer { Kind: EbxPointerKind.External } v )
					{
						own++; if ( !fs.EbxByGuid.TryGetValue( v.FileGuid, out var vn ) ) { unresolved++; continue; } var part = fs.ReadEbx( vn ); var o = part?.Objects.FirstOrDefault( x => x.InstanceGuid == v.InstanceGuid ); types[o?.Type ?? "null"] = types.GetValueOrDefault( o?.Type ?? "null" ) + 1;
						if ( print ) Console.WriteLine( $"   {vn} {o?.Type} fields {string.Join( ",", o?.Fields?.Keys ?? Enumerable.Empty<string>() )}" );
					}
					if ( r.List( "TextureParameters" ).Count > 0 ) tex++;
				}
			}
		}
		Console.WriteLine( $"{entries} varied meshes, {mats} materials: {own} with a variation of their own ({unresolved} unresolved), {tex} with textures; {string.Join( ", ", types )}" );
	}
}

static class RefFields
{
	// The variation a layer-placed object names, and how many do.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); int n = 0, v = 0; string fields = null; var kinds = new Dictionary<string, int>();
		foreach ( var (name, entry) in fs.Ebx )
		{
			if ( !name.StartsWith( "levels/sp/sp_maincity", StringComparison.OrdinalIgnoreCase ) ) continue; EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; } if ( p is null ) continue;
			foreach ( var o in p.Objects ) if ( o.Type == "ObjectReferenceObjectData" ) { n++; fields ??= string.Join( ",", o.Fields.Select( f => f.Key + ":" + f.Value?.GetType().Name ) ); if ( o["ObjectVariation"] is EbxPointer { Kind: EbxPointerKind.External } x ) { v++; var t = fs.EbxRootType.GetValueOrDefault( fs.EbxByGuid.GetValueOrDefault( x.FileGuid, "?" ), "?" ); kinds[t] = kinds.GetValueOrDefault( t ) + 1; } }
		}
		Console.WriteLine( $"{n} object references, {v} with a variation ({string.Join( ", ", kinds )}); fields {fields}" );
	}
}

static class ReflectionSurvey
{
	// Every entity whose type speaks of reflection, IBL or environment maps: how many, where, with which fields and values; then what the install holds that could be a captured cubemap.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var types = new Dictionary<string, (int N, HashSet<string> Files, Dictionary<string, Dictionary<string, int>> Fields)>(); var rx = new System.Text.RegularExpressions.Regex( "Reflection|IBL|EnvMap|EnvironmentMap|Cubemap|LightProbe", System.Text.RegularExpressions.RegexOptions.IgnoreCase );
		string Show( object v, int d = 0 ) => v switch { null => "null", EbxObject o => d > 1 ? "{}" : "{" + string.Join( " ", o.Fields.Select( f => Show( f.Value, d + 1 ) ) ) + "}", EbxPointer p => p.Kind == EbxPointerKind.External ? "ext:" + fs.EbxRootType.GetValueOrDefault( fs.EbxByGuid.GetValueOrDefault( p.FileGuid, "?" ), "?" ) : p.Kind.ToString(), EbxEnum e => e.ToString(), List<object> l => $"list[{l.Count}]", float f => f.ToString( "0.###" ), _ => v.ToString() };
		foreach ( var name in fs.Ebx.Keys ) { EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; } if ( p is null ) continue; foreach ( var o in p.Objects ) if ( rx.IsMatch( o.Type ) ) { if ( !types.TryGetValue( o.Type, out var t ) ) types[o.Type] = t = (0, new(), new()); t.Files.Add( name ); foreach ( var f in o.Fields ) { if ( !t.Fields.TryGetValue( f.Key, out var vals ) ) t.Fields[f.Key] = vals = new(); var s = Show( f.Value ); vals[s] = vals.GetValueOrDefault( s ) + 1; } types[o.Type] = (t.N + 1, t.Files, t.Fields); } }
		foreach ( var (type, t) in types.OrderByDescending( x => x.Value.N ) ) { Console.WriteLine( $"== {type} x{t.N} in {t.Files.Count} files, e.g. {string.Join( ", ", t.Files.Take( 3 ) )}" ); if ( t.N > 5 || type.StartsWith( "Pbr" ) ) foreach ( var f in t.Fields ) Console.WriteLine( $"   {f.Key}: {string.Join( " | ", f.Value.OrderByDescending( x => x.Value ).Take( 5 ).Select( x => $"{x.Key} x{x.Value}" ) )}{(f.Value.Count > 5 ? $" ... {f.Value.Count} values" : "")}" ); }
		Console.WriteLine( "== resource types" ); foreach ( var g in fs.Res.Values.GroupBy( r => r.ResType ).OrderByDescending( g => g.Count() ) ) Console.WriteLine( $"   {g.Key:X8} x{g.Count()} e.g. {g.First().Name}" );
		var named = fs.Res.Keys.Where( k => rx.IsMatch( k ) || k.Contains( "reflect", StringComparison.OrdinalIgnoreCase ) ).ToList(); Console.WriteLine( $"== {named.Count} resources with such a name" ); foreach ( var n in named.Take( 25 ) ) Console.WriteLine( $"   {fs.Res[n].ResType:X8} {n}" );
		int cubes = 0; var kinds = new Dictionary<string, int>(); foreach ( var r in fs.Res.Values.Where( r => r.ResType == 0x6BDE20BA ) ) { try { var h = TextureResource.Read( fs.Read( r ), r.ResMeta ); var k = h.Type.ToString(); kinds[k] = kinds.GetValueOrDefault( k ) + 1; if ( k.Contains( "Cube" ) && cubes++ < 20 ) Console.WriteLine( $"   cube {r.Name} {h.Width} depth {h.Depth} fmt {h.PixelFormat}" ); } catch { } } Console.WriteLine( "texture kinds: " + string.Join( ", ", kinds.Select( k => $"{k.Key} {k.Value}" ) ) );
	}
}

static class ReflectionLoad
{
	// The control entities in full with what is wired to them, and how many volumes each zone and its neighbours bring in together.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); string Show( object v, int d = 0 ) => v switch { null => "null", EbxObject o => d > 2 ? "{}" : o.Type + "{" + string.Join( " ", o.Fields.Select( f => f.Key + "=" + Show( f.Value, d + 1 ) ) ) + "}", EbxPointer p => p.Kind == EbxPointerKind.External ? "ext:" + fs.EbxByGuid.GetValueOrDefault( p.FileGuid, "?" ) : p.ToString(), List<object> l => l.Count > 6 ? $"list[{l.Count}]" : "[" + string.Join( ";", l.Select( x => Show( x, d + 1 ) ) ) + "]", _ => v.ToString() };
		foreach ( var name in new[] { "levels/sp/sp_maincity/sp_maincity/layer4_timeofday" } )
		{
			var p = fs.ReadEbx( name ); foreach ( var o in p.Objects.Where( o => o.Type.StartsWith( "ReflectionVolume" ) ) )
			{
				Console.WriteLine( $"#{o.Index} {Show( o )}" );
				foreach ( var q in p.Objects ) foreach ( var f in q.Fields ) if ( f.Value is List<object> l ) foreach ( var e in l.OfType<EbxObject>() ) if ( e.Fields.Values.OfType<EbxPointer>().Any( x => x.Kind == EbxPointerKind.Internal && x.Index == o.Index ) ) { var other = e.Fields.Values.OfType<EbxPointer>().FirstOrDefault( x => x.Index != o.Index ); var src = other.Kind == EbxPointerKind.Internal && other.Index < p.Objects.Count ? p.Objects[other.Index] : null; Console.WriteLine( $"   {f.Key}: {Show( e, 1 )} <> {(src is null ? "?" : Show( src, 1 ))}"[..Math.Min( 500, 4 + f.Key.Length + Show( e, 1 ).Length + (src is null ? 1 : Show( src, 1 ).Length) )] ); }
			}
		}
		var per = new Dictionary<string, int>();
		foreach ( var name in fs.Ebx.Keys.Where( k => k.StartsWith( "levels/sp/sp_maincity/", StringComparison.OrdinalIgnoreCase ) ) ) { EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; } int n = p?.Objects.Count( o => o.Type is "PbrBoxReflectionVolumeEntityData" or "PbrSphereReflectionVolumeEntityData" ) ?? 0; if ( n > 0 ) { var k = name[..name.LastIndexOf( '/' )]; per[k] = per.GetValueOrDefault( k ) + n; } }
		Console.WriteLine( $"{per.Values.Sum()} in {per.Count} folders; most: {string.Join( ", ", per.OrderByDescending( x => x.Value ).Take( 8 ).Select( x => $"{x.Key.Split( '/' ).Last()} {x.Value}" ) )}" );
		int most = 0; var all = new List<int>(); foreach ( var s in ZoneStreamer.FindAll( fs ) ) foreach ( var z in s.Zones ) { if ( z.Bundle is null ) continue; int n = per.GetValueOrDefault( z.Bundle.ToLowerInvariant() ) + z.Neighbours.Where( i => i >= 0 && i < s.Zones.Count && s.Zones[i].Bundle is not null ).Distinct().Sum( i => per.GetValueOrDefault( s.Zones[i].Bundle.ToLowerInvariant() ) ); all.Add( n ); most = Math.Max( most, n ); } all.Sort(); Console.WriteLine( $"zone + neighbours: median {all[all.Count / 2]}, 90% {all[all.Count * 9 / 10]}, most {most}" );
	}
}

static class ReflectionExtent
{
	// Does a volume's basis carry half or full extents? Two independent signs: where its capture point sits in the box, and which floor height the things inside stand on.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var ratio = new List<float>(); int full = 0, half = 0, fullTop = 0, vols = 0; var rnd = new Random( 1 ); int offFull = 0, offHalf = 0;
		foreach ( var bundle in fs.Ebx.Keys.Where( k => System.Text.RegularExpressions.Regex.IsMatch( k, @"^levels/sp/sp_maincity/[^/]+_zs_zs_\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) ) )
		{
			var boxes = new List<(Matrix4x4 M, Vector3 Off)>(); foreach ( var name in fs.Ebx.Keys.Where( k => k.StartsWith( bundle + "/", StringComparison.OrdinalIgnoreCase ) ) ) { EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; } if ( p is null ) continue; foreach ( var o in p.Objects ) if ( o.Type == "PbrBoxReflectionVolumeEntityData" ) { var v = o.Get<EbxObject>( "LocalOffset" ); boxes.Add( (Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ), new Vector3( v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) )) ); } }
			if ( boxes.Count == 0 ) continue; List<Placement> things; try { things = Levels.ReadSubWorld( fs, bundle, Matrix4x4.Identity ).Placements.Concat( Levels.ReadLayers( fs, bundle, Matrix4x4.Identity ) ).ToList(); } catch { continue; }
			foreach ( var (m, off) in boxes )
			{
				var x = new Vector3( m.M11, m.M12, m.M13 ); var y = new Vector3( m.M21, m.M22, m.M23 ); var z = new Vector3( m.M31, m.M32, m.M33 ); var s = new Vector3( x.Length(), y.Length(), z.Length() ); if ( s.X * s.Y * s.Z <= 0 ) continue; vols++;
				if ( off != Vector3.Zero ) ratio.Add( MathF.Max( MathF.Abs( off.X ) / s.X, MathF.Max( MathF.Abs( off.Y ) / s.Y, MathF.Abs( off.Z ) / s.Z ) ) );
				if ( MathF.Abs( y.X ) + MathF.Abs( y.Z ) > 0.01f ) continue; var c = m.Translation;
				foreach ( var t in things ) { var d = t.Transform.Translation - c; float u = MathF.Abs( Vector3.Dot( d, x ) / (s.X * s.X) ), w = MathF.Abs( Vector3.Dot( d, z ) / (s.Z * s.Z) ); if ( u > 0.5f || w > 0.5f ) continue; float below = -d.Y; if ( MathF.Abs( below - s.Y * 0.5f ) < 0.06f ) full++; if ( MathF.Abs( below - s.Y ) < 0.06f ) half++; if ( MathF.Abs( below - s.Y * 0.75f ) < 0.06f ) offFull++; if ( MathF.Abs( below - s.Y * 1.25f ) < 0.06f ) offHalf++; }
			}
		}
		ratio.Sort(); Console.WriteLine( $"{vols} boxes; capture offset / basis length over {ratio.Count}: median {ratio[ratio.Count / 2]:0.00}, 90% {ratio[ratio.Count * 9 / 10]:0.00}, 99% {ratio[ratio.Count * 99 / 100]:0.00}, most {ratio[^1]:0.00}; beyond 0.5: {ratio.Count( r => r > 0.5f )}, beyond 1: {ratio.Count( r => r > 1f )}" );
		Console.WriteLine( $"things standing on the box's floor: basis = full size {full}, basis = half size {half} (neither: {offFull} at 0.75, {offHalf} at 1.25)" );
	}
}

static class DistantList
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var boxes = new List<(Vector3 C, Vector3 S, Matrix4x4 M)>();
		foreach ( var name in fs.Ebx.Keys.Where( k => k.StartsWith( "levels/sp/", StringComparison.OrdinalIgnoreCase ) ) ) { EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; } if ( p is null ) continue; foreach ( var o in p.Objects ) if ( o.Type == "PbrDistantReflectionVolumeEntityData" ) { var m = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ); var s = new Vector3( new Vector3( m.M11, m.M12, m.M13 ).Length(), new Vector3( m.M21, m.M22, m.M23 ).Length(), new Vector3( m.M31, m.M32, m.M33 ).Length() ); boxes.Add( (m.Translation, s, m) ); var v = o.Get<EbxObject>( "LocalOffset" ); Console.WriteLine( $"at {m.Translation} half {s} offset {v.Get<float>( "x" ):0},{v.Get<float>( "y" ):0},{v.Get<float>( "z" ):0} sky {o.Get<bool>( "CaptureSky" )} {name.Split( "sp_maincity/" ).Last()}" ); } }
		int zones = 0, inside = 0; foreach ( var s in ZoneStreamer.FindAll( fs ) ) foreach ( var z in s.Zones ) { if ( z.Bundle is null || !z.Bundle.Contains( "buildings", StringComparison.OrdinalIgnoreCase ) ) continue; List<Placement> pl; try { pl = Levels.ReadSubWorld( fs, z.Bundle, Matrix4x4.Identity ).Placements; } catch { continue; } if ( pl.Count == 0 ) continue; zones++; var c = pl.Aggregate( Vector3.Zero, ( a, x ) => a + x.Transform.Translation ) / pl.Count; if ( boxes.Any( b => Matrix4x4.Invert( b.M, out var inv ) && Vector3.Transform( c, inv ) is var l && MathF.Abs( l.X ) <= 1 && MathF.Abs( l.Y ) <= 1 && MathF.Abs( l.Z ) <= 1 ) ) inside++; }
		Console.WriteLine( $"{inside} of {zones} building zones have their middle inside a distant volume" );
	}
}

static class TravelSurvey
{
	// What the city's data calls fast travel, hideouts and spawns: entity types, asset names, and where strings mention them.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var rx = new System.Text.RegularExpressions.Regex( "fast_?travel|hideout|safe_?house|safehouse|teleport|spawn|lair\\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase ); var types = new Dictionary<string, (int N, HashSet<string> F)>();
		Console.WriteLine( "== assets" ); foreach ( var g in fs.Ebx.Keys.Where( k => System.Text.RegularExpressions.Regex.IsMatch( k, "fast_?travel|hideout|safe_?house", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) ).OrderBy( k => k ).Take( 90 ) ) Console.WriteLine( $"  {fs.EbxRootType.GetValueOrDefault( g )} {g}" );
		foreach ( var name in fs.Ebx.Keys ) { EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; } if ( p is null ) continue; foreach ( var o in p.Objects ) if ( rx.IsMatch( o.Type ) ) { if ( !types.TryGetValue( o.Type, out var t ) ) types[o.Type] = t = (0, new()); t.F.Add( name ); types[o.Type] = (t.N + 1, t.F); } }
		Console.WriteLine( "== types" ); foreach ( var t in types.OrderByDescending( x => x.Value.N ) ) Console.WriteLine( $"  {t.Key} x{t.Value.N} in {t.Value.F.Count}: {string.Join( ", ", t.Value.F.Take( 3 ) )}" );
	}
}

static class LayerDump
{
	// One partition in full: every object with its fields, pointers by name.
	public static void Run( FrostbiteFileSystem fs, string name, int max )
	{
		fs.BuildGuidIndex(); var p = fs.ReadEbx( name ); string Show( object v, int d = 0 ) => v switch { null => "null", EbxObject o => d > 3 ? "{}" : "{" + string.Join( " ", o.Fields.Select( f => f.Key + "=" + Show( f.Value, d + 1 ) ) ) + "}", EbxPointer q => q.Kind == EbxPointerKind.External ? "ext:" + fs.EbxByGuid.GetValueOrDefault( q.FileGuid, "?" ) : q.Kind == EbxPointerKind.Internal ? "#" + q.Index : "-", List<object> l => l.Count > 8 ? $"[{l.Count}: {string.Join( ";", l.Take( 3 ).Select( x => Show( x, d + 1 ) ) )}...]" : "[" + string.Join( ";", l.Select( x => Show( x, d + 1 ) ) ) + "]", float f => f.ToString( "0.##", System.Globalization.CultureInfo.InvariantCulture ), _ => v.ToString() };
		Console.WriteLine( $"{p.Objects.Count} objects: {string.Join( ", ", p.Objects.GroupBy( o => o.Type ).OrderByDescending( g => g.Count() ).Select( g => $"{g.Key} {g.Count()}" ) )}" ); foreach ( var o in p.Objects.Take( max ) ) Console.WriteLine( $"#{o.Index} {o.Type} {string.Join( " ", o.Fields.Where( f => f.Value is not null && f.Key != "Flags" ).Select( f => f.Key + "=" + Show( f.Value ) ) )}" );
	}
}

static class TravelPlaces
{
	// Each fast travel node: the zones it stands in, what buildings are around it, and the collision hull straight below.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var p = fs.ReadEbx( "levels/sp/sp_maincity/sp_maincity/layer22_fasttravelglobal" ); var streamers = ZoneStreamer.FindAll( fs ).Where( s => s.SubLevelPath.StartsWith( "levels/sp/sp_maincity/", StringComparison.OrdinalIgnoreCase ) ).ToList(); var cache = new Dictionary<string, List<Placement>>(); var hulls = new Dictionary<string, List<CollisionHull>>();
		foreach ( var o in fs.ReadEbx( "levels/sp/sp_maincity/sp_maincity/pamstartpointsinfo" ).Root.List( "StartPointTransformations" ).OfType<EbxObject>().Where( o => o.Get<string>( "StartPointName" ).StartsWith( "Fast_Travel" ) ) )
		{
			var at = Transforms.LinearTransform( o.Get<EbxObject>( "Transformation" ) ).Translation; var bundles = new List<string>(); foreach ( var s in streamers ) { bundles.AddRange( s.RegionBundles ); if ( s.Locate( at ) is { } z ) { if ( z.Bundle is not null ) bundles.Add( z.Bundle ); foreach ( var n in z.Neighbours ) if ( n >= 0 && n < s.Zones.Count && s.Zones[n].Bundle is { } b ) bundles.Add( b ); } }
			var near = new Dictionary<string, int>(); float best = -1e9f; string under = null; int count = 0;
			foreach ( var b in bundles.Distinct() )
			{
				if ( !cache.TryGetValue( b, out var pl ) ) { try { pl = Levels.ReadSubWorld( fs, b, Matrix4x4.Identity ).Placements.Concat( Levels.ReadLayers( fs, b, Matrix4x4.Identity ) ).ToList(); } catch { pl = new(); } cache[b] = pl; } count += pl.Count;
				foreach ( var x in pl )
				{
					float d = Vector3.Distance( x.Transform.Translation, at ); if ( d < 120 && System.Text.RegularExpressions.Regex.Match( x.Blueprint ?? x.Mesh ?? "", @"architecture/(\w+)/buildings/(area\d+)" ) is { Success: true } m ) { var k = m.Groups[1].Value + " " + m.Groups[2].Value; near[k] = near.GetValueOrDefault( k ) + 1; }
					if ( d > 150 ) continue; var info = Blueprints.Resolve( fs, x.Blueprint ); if ( info?.HavokAsset is null ) continue; if ( !hulls.TryGetValue( info.HavokAsset, out var hs ) ) { try { var h = Blueprints.ReadHavok( fs, info.HavokAsset ); hs = h is not null && info.CollisionRootShapeIndex < h.TopLevelShapes.Count ? CollisionBuilder.Build( h.TopLevelShapes[info.CollisionRootShapeIndex] ).Hulls : new(); } catch { hs = new(); } hulls[info.HavokAsset] = hs; }
					foreach ( var h in hs ) { var w = h.Points.Select( v => Vector3.Transform( v, x.Transform ) ).ToList(); if ( w.Count == 0 ) continue; if ( at.X < w.Min( v => v.X ) || at.X > w.Max( v => v.X ) || at.Z < w.Min( v => v.Z ) || at.Z > w.Max( v => v.Z ) ) continue; float top = w.Max( v => v.Y ); if ( top <= at.Y + 0.4f && top > best ) { best = top; under = (x.Blueprint ?? x.Mesh).Split( '/' ).Last(); } }
				}
			}
			Console.WriteLine( $"{o.Get<string>( "StartPointName" )} {at.X:0},{at.Y:0.0},{at.Z:0}  {string.Join( ", ", near.OrderByDescending( x => x.Value ).Take( 3 ).Select( x => $"{x.Key} x{x.Value}" ) )} | floor {(under is null ? "none found" : $"{at.Y - best:0.00} m below ({under})")} | {bundles.Distinct().Count()} bundles, {count} objects" );
		}
	}
}

static class StartPoints
{
	public static void Run( FrostbiteFileSystem fs, string level )
	{
		fs.BuildGuidIndex(); foreach ( EbxObject s in fs.ReadEbx( level + "/pamstartpointsinfo" ).Root.List( "StartPointTransformations" ) ) { var t = Transforms.LinearTransform( s.Get<EbxObject>( "Transformation" ) ).Translation; Console.WriteLine( $"{t.X:0},{t.Y:0.0},{t.Z:0} {string.Join( " ", s.Fields.Where( f => f.Key != "Transformation" ).Select( f => f.Key + "=" + f.Value ) )}" ); }
	}
}

static class KillSurvey
{
	// Entity types that could be kill zones, in the city's layers, with their fields' values.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var rx = new System.Text.RegularExpressions.Regex( "kill|death|damage|outofbound|combatarea|hazard|fall|AreaTrigger|TriggerData|hurt", System.Text.RegularExpressions.RegexOptions.IgnoreCase ); var types = new Dictionary<string, (int N, HashSet<string> F, Dictionary<string, Dictionary<string, int>> V)>();
		string Show( object v ) => v switch { null => "null", EbxPointer p => p.Kind == EbxPointerKind.External ? "ext:" + fs.EbxByGuid.GetValueOrDefault( p.FileGuid, "?" ).Split( '/' ).Last() : p.Kind.ToString(), EbxObject => "{}", List<object> l => $"[{l.Count}]", _ => v.ToString() };
		foreach ( var name in fs.Ebx.Keys.Where( k => k.StartsWith( "levels/sp/sp_maincity", StringComparison.OrdinalIgnoreCase ) || k.StartsWith( "gameplay/", StringComparison.OrdinalIgnoreCase ) ) ) { EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; } if ( p is null ) continue; foreach ( var o in p.Objects ) if ( rx.IsMatch( o.Type ) ) { if ( !types.TryGetValue( o.Type, out var t ) ) types[o.Type] = t = (0, new(), new()); t.F.Add( name ); foreach ( var f in o.Fields ) { if ( f.Key == "Flags" || f.Value is EbxObject ) continue; if ( !t.V.TryGetValue( f.Key, out var d ) ) t.V[f.Key] = d = new(); var s = Show( f.Value ); d[s] = d.GetValueOrDefault( s ) + 1; } types[o.Type] = (t.N + 1, t.F, t.V); } }
		foreach ( var t in types.OrderByDescending( x => x.Value.N ) ) { Console.WriteLine( $"== {t.Key} x{t.Value.N} in {t.Value.F.Count}: {string.Join( ", ", t.Value.F.Take( 3 ) )}" ); foreach ( var f in t.Value.V.Take( 16 ) ) Console.WriteLine( $"     {f.Key}: {string.Join( " | ", f.Value.OrderByDescending( x => x.Value ).Take( 4 ).Select( x => x.Key + " x" + x.Value ) )}" ); }
		Console.WriteLine( "== prefabs/assets by name" ); foreach ( var k in fs.Ebx.Keys.Where( k => System.Text.RegularExpressions.Regex.IsMatch( k, "kill_?(zone|volume|box|area|plane)|death_?(zone|volume|area)|fall_?death|instakill|pf_kill", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) ).Take( 40 ) ) Console.WriteLine( $"  {fs.EbxRootType.GetValueOrDefault( k )} {k}" );
	}
}

static class KillVolumes
{
	// Every kill volume with the shapes linked to it, and whether its layer belongs to a world the mount loads.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var shapes = new Dictionary<string, int>(); int n = 0, linked = 0; var subs = Levels.SubWorlds( fs, "levels/sp/sp_maincity/sp_maincity" ).Select( s => s.Name ).ToHashSet( StringComparer.OrdinalIgnoreCase ); var streamed = ZoneStreamer.FindAll( fs ).SelectMany( s => s.RegionBundles.Concat( s.Zones.Where( z => z.Bundle is not null ).Select( z => z.Bundle ) ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var name in fs.Ebx.Keys ) { EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; } if ( p is null || !p.Objects.Any( o => o.Type == "PamKillVolumeEntityData" ) ) continue;
			string world = name[..Math.Max( 0, name.LastIndexOf( '/' ) )]; Console.WriteLine( $"{(subs.Contains( world ) ? "subworld" : streamed.Contains( world ) ? "streamed" : "-")} {name}" );
			foreach ( var o in p.Objects.Where( o => o.Type == "PamKillVolumeEntityData" ) )
			{
				n++; var found = new List<string>(); foreach ( var f in o.Fields ) if ( f.Value is EbxPointer { Kind: EbxPointerKind.Internal } q ) found.Add( f.Key + "->" + p.Objects[q.Index].Type );
				foreach ( var holder in p.Objects ) foreach ( EbxObject l in holder.List( "LinkConnections" ).OfType<EbxObject>() ) { var a = l["Source"] is EbxPointer { Kind: EbxPointerKind.Internal } x ? p.Objects[x.Index] : null; var b = l["Target"] is EbxPointer { Kind: EbxPointerKind.Internal } y ? p.Objects[y.Index] : null; var other = a == o ? b : b == o ? a : null; if ( other is null ) continue; var t = other.Get<EbxObject>( "Transform" ); var m = t is null ? default : Transforms.LinearTransform( t ).Translation; var he = other.Get<EbxObject>( "HalfExtents" ); found.Add( $"{other.Type}@{m.X:0},{m.Y:0},{m.Z:0}" + (he is null ? "" : $" half {he.Get<float>( "x" ):0},{he.Get<float>( "y" ):0},{he.Get<float>( "z" ):0}") + (other.Type.Contains( "Shape" ) ? $" h {other["Height"]} pts {other.List( "Points" ).Count}" : "") ); shapes[other.Type] = shapes.GetValueOrDefault( other.Type ) + 1; linked++; }
				Console.WriteLine( $"    player {o.Get<bool>( "KillPlayer" )} {string.Join( " ; ", found )}"[..Math.Min( 330, 15 + string.Join( " ; ", found ).Length )] );
			}
		}
		Console.WriteLine( $"{n} volumes, {linked} links: {string.Join( ", ", shapes.Select( s => s.Key + " " + s.Value ) )}" );
	}
}

static class KillLinks
{
	// The district kill volumes have no shape in their own layer: find every partition whose links or fields point at one from outside, and what is on the other end.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var want = new Dictionary<(Guid, Guid), string>(); var city = fs.Ebx.Keys.Where( k => k.StartsWith( "levels/sp/sp_maincity", StringComparison.OrdinalIgnoreCase ) ).ToList(); var parts = new Dictionary<string, EbxPartition>();
		foreach ( var n in city ) { EbxPartition p; try { p = fs.ReadEbx( n ); } catch { continue; } if ( p is null ) continue; parts[n] = p; foreach ( var o in p.Objects ) if ( o.Type == "PamKillVolumeEntityData" ) want[(p.FileGuid, o.InstanceGuid)] = n; }
		Console.WriteLine( $"{want.Count} volumes in {parts.Count} city partitions" ); int shown = 0, hits = 0; var ends = new Dictionary<string, int>(); var served = new HashSet<(Guid, Guid)>();
		EbxObject End( EbxPartition p, object v, out string where ) { where = ""; if ( v is not EbxPointer q ) return null; if ( q.Kind == EbxPointerKind.Internal ) return p.Objects[q.Index]; if ( q.Kind != EbxPointerKind.External || !fs.EbxByGuid.TryGetValue( q.FileGuid, out var f ) ) return null; where = f; var t = parts.GetValueOrDefault( f ) ?? fs.ReadEbx( f ); return t?.Objects.FirstOrDefault( x => x.InstanceGuid == q.InstanceGuid ); }
		foreach ( var (n, p) in parts ) foreach ( var h in p.Objects ) foreach ( var l in h.List( "LinkConnections" ).OfType<EbxObject>() )
		{
			foreach ( var (me, other) in new[] { ("Source", "Target"), ("Target", "Source") } ) if ( l[me] is EbxPointer { Kind: EbxPointerKind.External } q && want.ContainsKey( (q.FileGuid, q.InstanceGuid) ) )
			{ hits++; served.Add( (q.FileGuid, q.InstanceGuid) ); var e = End( p, l[other], out var w ); ends[e?.Type ?? "?"] = ends.GetValueOrDefault( e?.Type ?? "?" ) + 1; if ( shown++ < 14 ) { var t = e?.Get<EbxObject>( "Transform" ); var m = t is null ? default : Transforms.LinearTransform( t ).Translation; var he = e?.Get<EbxObject>( "HalfExtents" ); Console.WriteLine( $"{n}: {want[(q.FileGuid, q.InstanceGuid)].Split( '/' ).Last()} <- {e?.Type} in {w.Split( '/' ).Last()} at {m} {(he is null ? string.Join( ",", e?.Fields.Keys.ToArray() ?? Array.Empty<string>() ) : $"half {he.Get<float>( "x" )},{he.Get<float>( "y" )},{he.Get<float>( "z" )}")}" ); } }
		}
		Console.WriteLine( $"{hits} links from outside for {served.Count} volumes: {string.Join( ", ", ends.Select( e => e.Key + " " + e.Value ) )}" );
	}
}

static class KillShapes
{
	// Each city kill volume's shapes in metres: footprint, bottom and top; the surfaces people stand on nearby; and whether a fast travel point lies inside.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var parts = new Dictionary<string, EbxPartition>(); foreach ( var n in fs.Ebx.Keys.Where( k => k.StartsWith( "levels/sp/sp_maincity", StringComparison.OrdinalIgnoreCase ) ) ) { try { if ( fs.ReadEbx( n ) is { } p ) parts[n] = p; } catch { } }
		var start = fs.ReadEbx( "levels/sp/sp_maincity/sp_maincity/pamstartpointsinfo" ).Root.List( "StartPointTransformations" ).OfType<EbxObject>().Select( s => (s.Get<string>( "StartPointName" ), Transforms.LinearTransform( s.Get<EbxObject>( "Transformation" ) ).Translation) ).ToList();
		EbxObject End( EbxPartition p, object v ) => v is not EbxPointer q ? null : q.Kind == EbxPointerKind.Internal ? p.Objects[q.Index] : q.Kind == EbxPointerKind.External && fs.EbxByGuid.TryGetValue( q.FileGuid, out var f ) ? (parts.GetValueOrDefault( f ) ?? fs.ReadEbx( f ))?.Objects.FirstOrDefault( x => x.InstanceGuid == q.InstanceGuid ) : null;
		foreach ( var (n, p) in parts.OrderBy( x => x.Key ) ) foreach ( var h in p.Objects ) foreach ( var l in h.List( "LinkConnections" ).OfType<EbxObject>() )
		{
			var a = End( p, l["Source"] ); var b = End( p, l["Target"] ); var kill = a?.Type == "PamKillVolumeEntityData" ? a : b?.Type == "PamKillVolumeEntityData" ? b : null; if ( kill is null ) continue; var s = kill == a ? b : a; if ( s is null ) continue;
			Func<Vector3, bool> inside; string text; if ( s.Type == "OBBData" ) { var m = Transforms.LinearTransform( s.Get<EbxObject>( "Transform" ) ); var e = s.Get<EbxObject>( "HalfExtents" ); var he = new Vector3( e.Get<float>( "x" ), e.Get<float>( "y" ), e.Get<float>( "z" ) ); Matrix4x4.Invert( m, out var inv ); inside = v => Vector3.Transform( v, inv ) is var q && MathF.Abs( q.X ) < he.X && MathF.Abs( q.Y ) < he.Y && MathF.Abs( q.Z ) < he.Z; text = $"box {he.X * 2:0}x{he.Z * 2:0} m, {m.Translation.Y - he.Y:0}..{m.Translation.Y + he.Y:0}"; }
			else if ( s.Type == "VolumeVectorShapeData" ) { var pts = s.List( "Points" ).OfType<EbxObject>().Select( q => new Vector3( q.Get<float>( "x" ), q.Get<float>( "y" ), q.Get<float>( "z" ) ) ).ToList(); float height = s.Get<float>( "Height" ), lo = pts.Min( q => q.Y ); inside = v => { if ( v.Y < lo || v.Y > lo + height ) return false; bool c = false; for ( int i = 0, j = pts.Count - 1; i < pts.Count; j = i++ ) if ( (pts[i].Z > v.Z) != (pts[j].Z > v.Z) && v.X < (pts[j].X - pts[i].X) * (v.Z - pts[i].Z) / (pts[j].Z - pts[i].Z) + pts[i].X ) c = !c; return c; }; text = $"outline {pts.Count} points, {pts.Max( q => q.X ) - pts.Min( q => q.X ):0}x{pts.Max( q => q.Z ) - pts.Min( q => q.Z ):0} m, {lo:0}..{lo + height:0} (points {lo:0}-{pts.Max( q => q.Y ):0}) closed {s["IsClosed"]} tension {s["Tension"]}"; } else continue;
			var caught = start.Where( q => inside( q.Item2 ) || inside( q.Item2 + Vector3.UnitY ) ).Select( q => q.Item1 ).ToList(); Console.WriteLine( $"{n.Split( '/' ).Last(),-34} player {kill.Get<bool>( "KillPlayer" )} {text}{(caught.Count > 0 ? $"  CONTAINS {caught.Count} starts: {string.Join( ", ", caught.Take( 4 ) )}" : "")}" );
		}
	}
}

static class GroundPieces
{
	// Placed city objects without collision whose name or folder says ground, road or street: distinct blueprints, placements, triangles.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var rx = new System.Text.RegularExpressions.Regex( @"streamingground|/ground/|architecture/roads|highway|street|sidewalk|curb", System.Text.RegularExpressions.RegexOptions.IgnoreCase ); var by = new Dictionary<string, (int N, bool Col)>();
		foreach ( var w in fs.Ebx.Keys.Where( k => System.Text.RegularExpressions.Regex.IsMatch( k, @"^levels/sp/sp_maincity/[^/]+_zs_zs_\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) ) ) { IEnumerable<Placement> all; try { all = Levels.ReadSubWorld( fs, w, Matrix4x4.Identity ).Placements.Concat( Levels.ReadLayers( fs, w, Matrix4x4.Identity ) ); } catch { continue; } foreach ( var p in all ) { var n = p.Blueprint ?? p.Mesh; if ( n is null || !rx.IsMatch( n ) ) continue; by[n] = by.TryGetValue( n, out var x ) ? (x.N + 1, x.Col) : (1, Blueprints.Resolve( fs, n )?.HavokAsset is not null); } }
		foreach ( var g in by.Where( x => !x.Value.Col ).GroupBy( x => x.Key[..x.Key.LastIndexOf( '/' )] ).OrderByDescending( g => g.Count() ).Take( 14 ) ) { long tris = 0; foreach ( var x in g ) { try { var m = Blueprints.Resolve( fs, x.Key ).MeshName; tris += MeshSet.Read( fs.Read( fs.Res[m] ), fs.Res[m].ResMeta ).Lods[0].Sections.Sum( s => (long)s.PrimitiveCount ); } catch { } } Console.WriteLine( $"{g.Count(),4} pieces, {g.Sum( x => x.Value.N ),6} placed, {tris,8} triangles  {g.Key}  e.g. {g.First().Key.Split( '/' ).Last()}" ); }
		Console.WriteLine( $"without collision: {by.Count( x => !x.Value.Col )} of {by.Count} kinds" );
		foreach ( var x in by.Where( x => x.Value.Col ).OrderByDescending( x => x.Value.N ) ) { string text = "?"; try { var i = Blueprints.Resolve( fs, x.Key ); var h = Blueprints.ReadHavok( fs, i.HavokAsset ); var r = i.CollisionRootShapeIndex < h.TopLevelShapes.Count ? CollisionBuilder.Build( h.TopLevelShapes[i.CollisionRootShapeIndex] ) : null; text = r is null ? "no shape " + i.CollisionRootShapeIndex + " of " + h.TopLevelShapes.Count : r.Hulls.Count + " hulls" + (r.Hulls.Count > 0 ? ", height " + r.Hulls.Min( q => q.Points.Min( v => v.Y ) ).ToString( "0.0" ) + ".." + r.Hulls.Max( q => q.Points.Max( v => v.Y ) ).ToString( "0.0" ) : "") + (r.Unsupported.Count > 0 ? ", undecoded " + string.Join( " ", r.Unsupported.Select( u => u.Key + "x" + u.Value ) ) : ""); } catch ( Exception e ) { text = e.Message; } Console.WriteLine( "  " + x.Value.N + " placed " + x.Key + ": " + text ); }
	}
}

static class StreamingGround
{
	// Everything in the streamingground folder, and every partition of any kind that points at one of its blueprints or meshes.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var mine = fs.Ebx.Keys.Where( k => k.Contains( "streamingground", StringComparison.OrdinalIgnoreCase ) ).OrderBy( k => k ).ToList(); foreach ( var g in mine.GroupBy( k => fs.EbxRootType.GetValueOrDefault( k ) ) ) Console.WriteLine( $"{g.Key} x{g.Count()}: {string.Join( ", ", g.Take( 6 ).Select( x => x.Split( '/' ).Last() ) )}" );
		var ids = mine.ToDictionary( k => fs.ReadEbx( k ).FileGuid, k => k ); var users = new Dictionary<string, HashSet<string>>(); foreach ( var n in fs.Ebx.Keys ) { if ( ids.ContainsValue( n ) ) continue; EbxPartition p; try { p = fs.ReadEbx( n ); } catch { continue; } if ( p is null ) continue; foreach ( var i in p.Imports ) if ( ids.TryGetValue( i.FileGuid, out var k ) ) { if ( !users.TryGetValue( n, out var s ) ) users[n] = s = new(); s.Add( k ); } }
		var not = users.Where( u => !u.Key.Contains( "meshvariationdb" ) ).ToList(); Console.WriteLine( $"{not.Count} partitions use them" ); foreach ( var g in not.GroupBy( u => fs.EbxRootType.GetValueOrDefault( u.Key ) + " " + System.Text.RegularExpressions.Regex.Replace( u.Key, @"\d+", "N" ) ).OrderByDescending( g => g.Count() ).Take( 25 ) ) Console.WriteLine( $"  {g.Count(),4} {g.Key}  -> {g.SelectMany( x => x.Value ).Distinct().Count()} assets" );
		Console.WriteLine( "streamers:" ); foreach ( var s in ZoneStreamer.FindAll( fs ) ) Console.WriteLine( $"  {s.SubLevelPath}: {s.Zones.Count} zones, {s.Zones.Count( z => z.Bundle is not null )} with a bundle, {s.RegionBundles.Count} regions; e.g. {s.Zones.FirstOrDefault( z => z.Bundle is not null )?.Bundle}; regions {string.Join( ", ", s.RegionBundles.Take( 3 ) )}" );
	}
}

static class GroundCount
{
	// Ground pieces over every bundle the mount can load: each streamer's zones and regions, and the always-loaded worlds.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var streamers = ZoneStreamer.FindAll( fs ); var bundles = streamers.SelectMany( s => s.RegionBundles.Concat( s.Zones.Select( z => z.Bundle ) ) ).Where( b => b is not null ).Concat( new[] { "levels/sp/sp_maincity/sp_maincity", "levels/sp/sp_maincity/backdrops/backdrops", "levels/sp/sp_maincity/baublemall/baublemall" } ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList(); var by = new Dictionary<string, (int N, HashSet<string> B)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var w in bundles ) { IEnumerable<Placement> all; try { all = Levels.ReadSubWorld( fs, w, Matrix4x4.Identity ).Placements.Concat( Levels.ReadLayers( fs, w, Matrix4x4.Identity ) ).ToList(); } catch { continue; } foreach ( var p in all ) { var n = p.Blueprint ?? p.Mesh; if ( n is null || !n.Contains( "streamingground", StringComparison.OrdinalIgnoreCase ) ) continue; if ( !by.TryGetValue( n, out var x ) ) by[n] = x = (0, new()); x.B.Add( w.Split( '/' ).Last() ); by[n] = (x.N + 1, x.B); } }
		long total = 0; int col = 0; foreach ( var x in by.OrderBy( x => x.Key ) ) { var i = Blueprints.Resolve( fs, x.Key ); var m = MeshSet.Read( fs.Read( fs.Res[i.MeshName] ), fs.Res[i.MeshName].ResMeta ).Lods[0]; long t = m.Sections.Where( s => m.IsRenderable( s ) ).Sum( s => (long)s.PrimitiveCount ); total += t; if ( i.HavokAsset is not null ) col++; Console.WriteLine( $"{x.Key.Split( '/' ).Last(),-34} x{x.Value.N} {t,7} tris {(i.HavokAsset is null ? "no collision" : "COLLISION")}  in {string.Join( ", ", x.Value.B.Take( 4 ) )}" ); }
		Console.WriteLine( $"{by.Count} kinds, {by.Sum( x => x.Value.N )} placed, {total} triangles, {col} with collision, over {bundles.Count} bundles ({bundles.Count( b => b.Contains( "ground_zs", StringComparison.OrdinalIgnoreCase ) )} of the ground streamer)" );
	}
}

static class SkyClock
{
	// The eight sky keyframes: priority and what each says about the sky's light; then, every half hour around dawn and dusk, their weights, the blend as the mount does it, and the blend by priority.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" ); var b = VisualEnvironmentBlend.Read( fs, tod.Asset ); var inv = System.Globalization.CultureInfo.InvariantCulture; string[] f = { "Light1Color", "Light1Intensity", "OutdoorLightScale", "LuminanceScale", "Light1FollowOutdoorLight", "UseLightSource2" };
		string Show( object v ) => v switch { EbxObject o => string.Join( ",", o.Fields.Values.Select( x => Convert.ToSingle( x ).ToString( "0.##", inv ) ) ), float x => x.ToString( "0.####", inv ), null => "-", _ => v.ToString() };
		foreach ( var k in b.Keyframes ) { var c = k.Asset.Objects.FirstOrDefault( o => o.Type == "SkyComponentData" ); var ve = k.Asset.Objects.Where( o => o.Type.Contains( "VisualEnvironment" ) ).ToList(); var over = c.List( "PropertyOverrides" ); Console.WriteLine( $"{k.Name.Split( '/' ).Last()}: {string.Join( " ", ve.Select( v => v.Type + "[" + string.Join( " ", v.Fields.Where( x => x.Key is "Priority" or "Visibility" or "BlendMode" or "Name" or "Exclusive" ).Select( x => x.Key + "=" + Show( x.Value ) ) ) + "]" ) )} | {string.Join( " ", f.Select( n => n + "=" + Show( c[n] ) + (over.Contains( n ) ? "" : "(not set)") ) )}" ); Console.WriteLine( $"      keys {string.Join( " ", k.Weight.Time.Select( ( t, i ) => t.ToString( "0", inv ) + ":" + k.Weight.Value[i].ToString( "0.##", inv ) ) )}" ); }
		var p = fs.ReadEbx( tod.Asset ); foreach ( var o in p.Objects.Where( o => o.Type == "VisualEnvironmentReferenceObjectData" ) ) Console.WriteLine( "  ref " + string.Join( " ", o.Fields.Where( x => x.Value is not EbxObject && x.Key != "Flags" ).Select( x => x.Key + "=" + (x.Value is EbxPointer q ? fs.EbxByGuid.GetValueOrDefault( q.FileGuid, "-" ).Split( '/' ).Last() : x.Value) ) ) );
		foreach ( var h in new[] { 4f, 5, 5.5f, 6, 6.25f, 6.5f, 7, 7.5f, 8, 9, 12, 15, 16, 16.5f, 17, 17.25f, 17.5f, 17.75f, 18, 18.25f, 18.5f, 19, 20 } ) { var w = b.Weights( h ); var now = b.Evaluate( "SkyComponentData", h, f ); Console.WriteLine( $"{h:00.00} sun {Math.Asin( tod.SunDirection( h * 3600 ).Y ) * 57.3:0} deg lamps {tod.GroupMultiplier( 1, h * 3600 ):0} outdoor {tod.OutdoorLightScale.Evaluate( h ).ToString( "0.00", inv )} weights {string.Join( " ", w.Select( x => x.ToString( "0.00", inv ) ) )} light {string.Join( ",", now["Light1Color"].Select( x => x.ToString( "0.#", inv ) ) )} scale {string.Join( ",", now["OutdoorLightScale"].Select( x => x.ToString( "0.##", inv ) ) )}" ); }
	}
}

static class SkyWiring
{
	// The sun logic's outputs, where the time-of-day prefab sends each, and the sky fields that the receiving visual environment puts it in. Field ids by name (djb2-xor) against every field name seen.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" ); var p = fs.ReadEbx( tod.Asset ); static int H( string s ) { int h = 5381; foreach ( var c in s ) h = (h * 33) ^ (byte)c; return h; } var names = new Dictionary<int, string>(); void Learn( EbxPartition q ) { foreach ( var o in q.Objects ) { names[H( o.Type )] = o.Type; foreach ( var f in o.Fields ) names[H( f.Key )] = f.Key; } }
		var ext = new Dictionary<int, (string N, EbxPartition P)>(); Learn( p ); foreach ( var o in p.Objects ) if ( o["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } b && fs.EbxByGuid.TryGetValue( b.FileGuid, out var n ) ) { var q = fs.ReadEbx( n ); ext[o.Index] = (n.Split( '/' ).Last(), q); Learn( q ); } foreach ( var s in new[] { "Light1Intensity", "Light1RotX", "Light1RotY", "Light2RotX", "Light2RotY", "Light2Intensity", "DrawSunDisc", "SunRotationX", "SunRotationY", "SunRotX", "SunRotY", "Light1Color", "SunIntensity", "MoonIntensity", "SunColor", "OutdoorLightScale", "SunAngularRadius", "Time", "X", "Y", "Z", "W", "Out", "In", "Visibility", "LuminanceScale", "SkyLuminanceScale" } ) names[H( s )] = s;
		string F( object v ) => v is int i ? names.GetValueOrDefault( i, "?" + i ) : "?"; string O( EbxPartition q, object v ) { var o = q.Resolve( v ); return o is null ? "ext" : q == p && ext.TryGetValue( o.Index, out var e ) ? e.N : o.Type + "#" + o.Index; }
		foreach ( EbxObject c in p.Root.List( "PropertyConnections" ) ) { var a = O( p, c["Source"] ); var b = O( p, c["Target"] ); if ( a.Contains( "sunmoon" ) || b.Contains( "sunmoon" ) || b.Contains( "sunrotation" ) || a.Contains( "sunrotation" ) ) Console.WriteLine( $"prefab: {a}.{F( c["SourceFieldId"] )} -> {b}.{F( c["TargetFieldId"] )}" ); }
		foreach ( var (n, q) in ext.Values.Where( e => e.N.Contains( "sunmoon" ) || e.N.Contains( "sunrotation" ) ) ) { Console.WriteLine( $"== {n}: {string.Join( ", ", q.Objects.Select( o => o.Type ) )}" ); foreach ( EbxObject c in q.Root.List( "PropertyConnections" ) ) Console.WriteLine( $"   {O( q, c["Source"] )}.{F( c["SourceFieldId"] )} -> {O( q, c["Target"] )}.{F( c["TargetFieldId"] )}" ); foreach ( var o in q.Objects.Where( o => System.Text.RegularExpressions.Regex.IsMatch( o.Type, "Celestial|OutdoorLight|VisualEnvironmentEntity|Math|Vec|Curve" ) ) ) Console.WriteLine( $"   #{o.Index} {o.Type} " + string.Join( " ", o.Fields.Where( f => f.Key is not ("Flags" or "Transform" or "Components" or "PropertyOverrideMasks") ).Select( f => f.Key + "=" + (f.Value switch { EbxObject x => x.Type.StartsWith( "Vec" ) ? string.Join( ",", x.Fields.Values ) : x.Fields.ContainsKey( "Points" ) ? "curve " + string.Join( " ", x.List( "Points" ).OfType<EbxObject>().Select( y => $"{y["X"]}:{y["Y"]}" ) ) : "{}", List<object> l => "[" + string.Join( ",", l.Take( 20 ) ) + "]", _ => f.Value }) ) ) ); }
	}
}

static class SkyModels
{
	// Which fields the live look overrides; then the sky's zenith and horizon at each hour under three readings of its sun, beside the fog colour the artists set for that hour and the sun on the ground.
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var inv = System.Globalization.CultureInfo.InvariantCulture; var tod = TimeOfDay.Find( fs, "levels/sp/sp_maincity/sp_maincity" ); var dir = tod.Asset[..(tod.Asset.LastIndexOf( '/' ) + 1)]; foreach ( var n in new[] { "ve_tod_sunrotation", "ve_tod_1700", "ve_tod_1800" } ) Console.WriteLine( $"{n} overrides: {string.Join( ", ", fs.ReadEbx( dir + n ).Objects.First( o => o.Type == "SkyComponentData" ).List( "PropertyOverrides" ) )}" );
		var b = VisualEnvironmentBlend.Read( fs, tod.Asset ); string[] f = { "RayleighScatteringCoefficient", "MieScatteringCoefficient", "MieG", "ScaleHeightRayleigh", "ScaleHeightMie", "RayleighExtinctionCoefficientRelation", "MieExtinctionCoefficientRelation", "OzonePercentage", "LuminanceScale", "SunSize", "EarthRadius", "AtmosphereRadius", "Light1Color", "OutdoorLightScale", "HeightFogColorAdd" };
		Dictionary<string, float[]> ByPriority( float h ) { var w = b.Weights( h ); var r = new Dictionary<string, float[]>(); var order = Enumerable.Range( 0, b.Keyframes.Count ).OrderBy( i => b.Keyframes[i].Asset.Objects.First( o => o.Type == "VisualEnvironmentEntityData" ).Fields["Priority"] is { } p ? Convert.ToInt32( p ) : 0 ).ToList(); foreach ( var n in f ) { float[] v = null; foreach ( var i in order ) { var c = b.Keyframes[i].Asset.Objects.First( o => o.Type == "SkyComponentData" ); float[] x = c[n] switch { float a => new[] { a }, EbxObject o => o.Fields.Values.Select( Convert.ToSingle ).ToArray(), _ => null }; if ( x is null ) continue; if ( v is null ) v = x.ToArray(); float t = Math.Clamp( w[i], 0, 1 ); if ( t > 0 && c.List( "PropertyOverrides" ).Contains( n ) ) for ( int k = 0; k < v.Length; k++ ) v[k] += (x[k] - v[k]) * t; } r[n] = v; } return r; }
		string T( Vector3 v ) => $"{v.X.ToString( "0.00", inv )},{v.Y.ToString( "0.00", inv )},{v.Z.ToString( "0.00", inv )}";
		Console.WriteLine( "hour  lamps | fog colour set | now: zenith / horizon | 1 x sun200: zenith / horizon to the sun | sun on the ground /pi" );
		foreach ( var h in new[] { 5f, 5.5f, 6, 6.25f, 6.5f, 7, 8, 10, 12, 15, 16, 17, 17.25f, 17.5f, 17.75f, 18, 18.25f, 18.5f, 19 } )
		{
			var old = b.Evaluate( "SkyComponentData", h, f ); var v = ByPriority( h ); var sun = tod.SunDirection( h * 3600 ); var flat = Vector3.Normalize( new Vector3( sun.X, 0.06f, sun.Z ) ); float curve = tod.OutdoorLightScale.Evaluate( h );
			Vector3 L( Dictionary<string, float[]> p, Vector3 d, Vector3 c ) => Atmosphere.Radiance( d, 90, sun, AtmosphereParams.From( p ) ) * c * p["LuminanceScale"][0];
			var c0 = new Vector3( old["Light1Color"][0] * old["OutdoorLightScale"][0] ); var c2 = new Vector3( 1, 0.971f, 0.914f ) * 200; var add = v["HeightFogColorAdd"];
			Console.WriteLine( $"{h:00.00} {tod.GroupMultiplier( 1, h * 3600 ):0} | {T( new Vector3( add[0], add[1], add[2] ) )} | {T( L( old, Vector3.UnitY, c0 ) )} / {T( L( old, flat, c0 ) )} | {T( L( v, Vector3.UnitY, c2 ) )} / {T( L( v, flat, c2 ) )} | {(sun.Y > 0 ? 200 * curve / MathF.PI : 0).ToString( "0.0", inv )} curve {curve.ToString( "0.00", inv )} sky scale {v["OutdoorLightScale"][0].ToString( "0.00", inv )}" );
		}
	}
}
