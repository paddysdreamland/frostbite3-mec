using System.Diagnostics;
using System.Numerics;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

// Probe: runs the mount's Frostbite readers against a real install, outside s&box.
//   dotnet run -c Release -- container|ebx|mesh
//   dotnet run -c Release -- dump <ebx name>
// Install path: FROSTBITE_GAME environment variable, else the default Steam location.
var mode = args.Length > 0 ? args[0] : "container";
var root = Environment.GetEnvironmentVariable( "FROSTBITE_GAME" ) ?? @"C:\Program Files (x86)\Steam\steamapps\common\Mirrors Edge Catalyst";

var sw = Stopwatch.StartNew();
var fs = new FrostbiteFileSystem( new DiskFiles( root ), CatalystProfile.Instance );
fs.Load();
Console.WriteLine( $"indexed in {sw.ElapsedMilliseconds} ms: {fs.Bundles.Count} bundles, {fs.Ebx.Count} ebx, {fs.Res.Count} res, {fs.Chunks.Count} chunks" );

const uint MeshSetType = 0x49B156D4;

switch ( mode )
{
	case "container": Container(); break;
	case "ebx": EbxSurvey(); break;
	case "mesh": MeshSurvey(); break;
	case "dump": Dump( args[1] ); break;
	case "guids": Guids(); break;
	case "texfmt": TexFormats(); break;
	case "materials": Materials(); break;
	case "havok": HavokCensus.Run( fs ); break;
	case "hkdump": { var e = EbxReader.Read( fs.Read( fs.Ebx[args[1]] ) ); var rr = (EbxResourceRef)e.Root["Resource"]; var h = HavokPhysicsData.Read( fs.Read( fs.ResByRid[rr.ResRid] ) ); Console.WriteLine( $"parts {h.PartCount}, top {h.TopLevelShapes.Count}" ); foreach ( var o in h.ClassNames ) Console.WriteLine( $"   {o}" ); break; }
	case "findres": foreach ( var r in fs.Res.Values.Where( r => r.Name.Contains( args[1], StringComparison.OrdinalIgnoreCase ) ).OrderBy( r => r.Name ).Take( 10 ) ) Console.WriteLine( $"{r.Name} type 0x{r.ResType:X8} size {r.OriginalSize}" ); Console.WriteLine( fs.Res.Values.Count( r => r.Name.Contains( args[1], StringComparison.OrdinalIgnoreCase ) ) + " total" ); break;
	case "groups": GroupCensus.Run( fs ); break;
	case "blueprints": BlueprintCensus.Run( fs ); break;
	case "types": { fs.BuildGuidIndex(); foreach ( var g in fs.EbxRootType.Where( k => k.Key.Contains( args[1], StringComparison.OrdinalIgnoreCase ) ).GroupBy( k => k.Value ).OrderByDescending( g => g.Count() ) ) Console.WriteLine( $"{g.Count(),6} {g.Key}  e.g. {g.First().Key}" ); break; }
	case "level": LevelCensus.Run( fs, args[1] ); break;
	case "zones": ZoneCensus.Run( fs ); break;
	case "spawn": SpawnCensus.Run( fs ); break;
	case "world": { fs.BuildGuidIndex(); foreach ( var n in args.Skip( 1 ) ) { var w = Levels.ReadSubWorld( fs, n, System.Numerics.Matrix4x4.Identity ); var lo = new Vector3( float.MaxValue ); var hi = new Vector3( float.MinValue ); foreach ( var p in w.Placements ) { lo = Vector3.Min( lo, p.Transform.Translation ); hi = Vector3.Max( hi, p.Transform.Translation ); } Console.WriteLine( $"{n}: {w.Placements.Count} placements ({w.Placements.Count( p => p.FromHavok )} havok, {w.Placements.Select( p => p.Blueprint ).Distinct().Count()} models), {w.LayerCount} layers, warnings [{string.Join( "; ", w.Warnings )}], extent {lo} .. {hi}" ); } break; }
	case "reach": { fs.BuildGuidIndex(); var w = Levels.ReadSubWorld( fs, "levels/sp/sp_maincity/backdrops/backdrops", System.Numerics.Matrix4x4.Identity ); var starts = fs.ReadEbx( "levels/sp/sp_maincity/sp_maincity/pamstartpointsinfo" ).Root.List( "StartPointTransformations" ).Cast<EbxObject>().Select( s => Transforms.LinearTransform( s.Get<EbxObject>( "Transformation" ) ).Translation ).ToList(); float worst = 0; foreach ( var p in w.Placements ) { float r = 0; if ( fs.Res.TryGetValue( Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh, out var res ) ) { var ms = MeshSet.Read( fs.Read( res ), res.ResMeta ); r = Vector3.Max( Vector3.Abs( ms.BoundsMin ), Vector3.Abs( ms.BoundsMax ) ).Length(); } foreach ( var s in starts ) worst = MathF.Max( worst, Vector3.Distance( s, p.Transform.Translation ) + r ); } var cityLo = new Vector3( float.MaxValue ); var cityHi = new Vector3( float.MinValue ); foreach ( var s in starts ) { cityLo = Vector3.Min( cityLo, s ); cityHi = Vector3.Max( cityHi, s ); } var centre = (cityLo + cityHi) / 2; var rows = new List<(float D, string N, float R)>(); foreach ( var p in w.Placements ) { float r = 0; var mn = Blueprints.Resolve( fs, p.Blueprint )?.MeshName ?? p.Mesh; if ( fs.Res.TryGetValue( mn, out var res ) ) { var ms = MeshSet.Read( fs.Read( res ), res.ResMeta ); r = (ms.BoundsMax - ms.BoundsMin).Length() / 2; } rows.Add( (Vector3.Distance( centre, p.Transform.Translation ) + r, mn, r) ); } rows.Sort( ( a, b ) => b.D.CompareTo( a.D ) ); foreach ( var row in rows.Take( 6 ) ) Console.WriteLine( $"  {row.D:F0} m (radius {row.R:F0}) {row.N}" ); Console.WriteLine( $"  p50 {rows[rows.Count / 2].D:F0} m, p90 {rows[rows.Count / 10].D:F0} m, p99 {rows[rows.Count / 100].D:F0} m from the playable centre {centre}" ); Console.WriteLine( $"{starts.Count} start points span {cityLo} .. {cityHi}; farthest backdrop surface from any start point: {worst:F0} m = {worst * 37.5f:F0} units" ); break; }
	case "field": { var hits = 0; foreach ( var (name, e) in fs.Ebx ) { EbxPartition p; try { p = EbxReader.Read( fs.Read( e ) ); } catch { continue; } foreach ( var o in p.Objects ) foreach ( var (k, v) in o.Fields ) if ( k.Contains( args[1], StringComparison.OrdinalIgnoreCase ) && hits++ < 40 ) Console.WriteLine( $"{name} {o.Type}.{k} = {v}" ); } Console.WriteLine( $"{hits} hits" ); break; }
	case "layers": LayerCensus.Run( fs ); break;
	case "layerplace": LayerPlacementCensus.Run( fs ); break;
	case "wiring": Wiring.Run( fs, args[1] ); break;
	case "lights": LightCensus.Run( fs ); break;
	case "tod": TodCheck.Run( fs ); break;
	case "vetable": VeTable.Run( fs, args[1], args.Skip( 2 ).ToArray() ); break;
	case "sky": SkyCheck.Run( fs ); break;
	case "skycolour": SkyColour.Run( fs ); break;
	case "resgrep": { var rx = new System.Text.RegularExpressions.Regex( args[2] ); foreach ( var r in fs.Res.Values.Where( r => r.Name.Contains( args[1], StringComparison.OrdinalIgnoreCase ) ) ) { var d = fs.Read( r ); var s = System.Text.Encoding.ASCII.GetString( d.Select( b => b is >= 32 and < 127 ? b : (byte)10 ).ToArray() ); var hits = rx.Matches( s ).Select( m => m.Value ).GroupBy( x => x ).OrderByDescending( g => g.Count() ).ToList(); int dxbc = 0; for ( int i = 0; i + 4 <= d.Length; i++ ) if ( d[i] == 0x44 && d[i + 1] == 0x58 && d[i + 2] == 0x42 && d[i + 3] == 0x43 ) dxbc++; Console.WriteLine( $"{r.Name} ({d.Length} bytes, {dxbc} DXBC): " + string.Join( ", ", hits.Take( 25 ).Select( g => $"{g.Key} x{g.Count()}" ) ) ); } break; }
	case "collgap": CollisionGapCensus.Run( fs ); break;
	case "boxes": BoxCensus.Run( fs ); break;
	case "trace": TraceBlueprint.Run( fs, args[1] ); break;
	case "hullsizes": HullSizes.Run( fs ); break;
	case "buildercheck": BuilderCheck.Run( fs ); break;
	case "units": UnitsCheck.Run( fs ); break;
	case "outdoor": OutdoorCurve.Run( fs ); break;
	case "emissive": EmissiveCensus.Run( fs, MeshSetType ); break;
	case "shaderparams": ShaderParams.Run( fs, MeshSetType, args[1] ); break;
	case "grepebx": { var needle = System.Text.Encoding.ASCII.GetBytes( args[1] ); int hits = 0; foreach ( var kv in fs.Ebx ) { byte[] d; try { d = fs.Read( kv.Value ); } catch { continue; } if ( d.AsSpan().IndexOf( needle ) >= 0 ) { Console.WriteLine( kv.Key ); if ( ++hits >= 40 ) break; } } break; }
	case "grepguid": { var needle = Guid.Parse( args[1] ).ToByteArray(); int hits = 0; foreach ( var kv in fs.Ebx ) { byte[] d; try { d = fs.Read( kv.Value ); } catch { continue; } if ( d.AsSpan().IndexOf( needle ) >= 0 ) { Console.WriteLine( kv.Key ); if ( ++hits >= 40 ) break; } } break; }
	case "submat": SubMaterialCheck.Run( fs, MeshSetType ); break;
	case "texstats": TexStats.Run( fs, args.Skip( 1 ).ToArray() ); break;
	case "texstats2": TexStats2.Run( fs, args.Skip( 1 ).ToArray() ); break;
	case "subsplit": SubMaterialSplit.Run( fs, MeshSetType ); break;
	case "slicecut": SliceCutCheck.Run( fs ); break;
	case "bytecode": BytecodeProof.Run( fs, args[1] ); break;
	case "shaderdb": ShaderDbCheck.Run( fs, args[1] ); break;
	case "dxbc": DxbcCheck.Run( fs, args.Length > 1 ? int.Parse( args[1] ) : int.MaxValue ); break;
	case "pair": ShaderPair.Run( fs, args[1], int.Parse( args[2] ), args[3], args[4] ); break;
	case "learn": DecompileLearn.Run( fs, "C:/FrostbitePort/decompiled", int.Parse( args[1] ), args.Length > 2 ? args[2] : null ); break;
	case "hlsl": HlslCheck.Run( fs, int.Parse( args[1] ), args.Length > 2 ? args[2] : null, args.Length > 3 ? Convert.ToUInt32( args[3], 16 ) : 0 ); break;
	case "compile": { var (code, err) = HlslCheck.Compile( File.ReadAllText( args[1] ), args[2], args.Length > 3 ? Convert.ToUInt32( args[3], 16 ) : 0x400 ); Console.WriteLine( err ); if ( code is not null ) Console.WriteLine( DxbcText.Listing( Dxbc.Read( code ) ) ); break; }
	case "emit": { var dx = Dxbc.Read( File.ReadAllBytes( args[1] ) ); Console.WriteLine( DxbcHlsl.Write( dx, out _ ) ); break; }
	case "mountdecomp": MountDecompile.Run( fs, args[1], args[2] ); break;
	case "blend": BlendCensus.Run( fs, args[1] ); break;
	case "solfields": SolutionFields.Run( fs, args.Skip( 1 ).ToArray() ); break;
	case "shadertypes": TypeCensus.Run( fs ); break;
	case "blendout": BlendOutputs.Run( fs, args[1] ); break;
	case "harvestgen": HarvestGen.Run( fs, args[1] ); break;
	case "harvestcmp": HarvestCompare.Run( args[1], args[2] ); break;
	case "selection": SelectionCheck.Variant = args.Length > 1 ? int.Parse( args[1] ) : 0; SelectionCheck.Run( fs, "C:/FrostbitePort/decompiled/_manifest.csv" ); break;
	case "derive": DeriveLists.Run( fs, "C:/FrostbitePort/decompiled" ); break;
	case "rm11": Rm11Census.Run( fs, "C:/FrostbitePort/decompiled" ); break;
	case "rm11write": Rm11Write.Run( fs, "C:/FrostbitePort/decompiled", args[1], args[2] ); break;
	case "genlists": GenLists.Run( fs, "C:/FrostbitePort/decompiled", args[1], args[2] ); break;
	case "liftmount": LiftMount.Run( fs, args[1], args.Contains( "borrow" ), args.Contains( "all" ) || args.Contains( "every" ), args.Contains( "every" ) ); break;
	case "dumpcmp": DumpCompare.Run( fs ); break;
	case "iconcolour": IconColour.Run( fs, args[1] ); break;
	case "iconframes": IconFrames.Run( fs ); break;
	case "reslist": { var q = args[1]; var hits = fs.Res.Values.Where( r => r.Name.Contains( q, StringComparison.OrdinalIgnoreCase ) ).ToList(); foreach ( var g in hits.GroupBy( r => r.ResType ).OrderByDescending( g => g.Count() ) ) Console.WriteLine( $"type 0x{g.Key:X8}: {g.Count()} res, e.g. {string.Join( ", ", g.Take( 4 ).Select( r => r.Name ) )}; total {g.Sum( r => (long)r.Size ) / 1024} KB" ); break; }
	case "reshex": { var r = fs.Res.Values.First( x => x.Name == args[1] ); var d = fs.Read( r ); Console.WriteLine( $"{r.Name}: {d.Length} bytes, meta {Convert.ToHexString( r.ResMeta ?? new byte[0] )}" ); for ( int o = 0; o < Math.Min( d.Length, int.Parse( args[2] ) ); o += 16 ) Console.WriteLine( $"{o:X6}  {Convert.ToHexString( d.AsSpan( o, Math.Min( 16, d.Length - o ) ) )}  {new string( d.Skip( o ).Take( 16 ).Select( b => b is >= 32 and < 127 ? (char)b : (char)46 ).ToArray() )}" ); break; }
	case "restype": { uint t = Convert.ToUInt32( args[1], 16 ); var hits = fs.Res.Values.Where( r => r.ResType == t ).ToList(); Console.WriteLine( $"{hits.Count} res of 0x{t:X8}, {hits.Sum( r => (long)r.Size ) / 1024} KB" ); foreach ( var r in hits.Take( 12 ) ) Console.WriteLine( "  " + r.Name ); break; }
	case "enltags": EnlightenTags.Run( fs, args[1] ); break;
	case "enlhead": EnlightenHeaders.Run( fs, args[1], int.Parse( args[2] ) ); break;
	case "resat": { var r = fs.Res.Values.First( x => x.Name == args[1] ); var d = fs.Read( r ); int at = Convert.ToInt32( args[2], 16 ), n = int.Parse( args[3] ); for ( int o = at; o < Math.Min( d.Length, at + n ); o += 16 ) Console.WriteLine( $"{o:X6}  {Convert.ToHexString( d.AsSpan( o, Math.Min( 16, d.Length - o ) ) )}  {string.Join( " ", Enumerable.Range( 0, 4 ).Where( k => o + 4 * k + 4 <= d.Length ).Select( k => BitConverter.ToUInt32( d, o + 4 * k ).ToString().PadLeft( 10 ) ) )}" ); break; }
	case "gesg": EnlightenGesg.Run( fs ); break;
	case "enlrec": EnlightenRecord.Run( fs, args[1], int.Parse( args[2] ), int.Parse( args[3] ) ); break;
	case "enlcomp": EnlightenCompression.Run( fs, args[1] ); break;
	case "enlstride": EnlightenStride.Run( fs, args[1], int.Parse( args[2] ) ); break;
	case "enlhi": EnlightenHighByte.Run( fs, args[1], int.Parse( args[2] ) ); break;
	case "enlnib": EnlightenNibbles.Run( fs, args[1], int.Parse( args[2] ) ); break;
	case "enlsizes": EnlightenSizes.Run( fs ); break;
	case "enlexport": EnlightenExport.Run( fs, args[1], int.Parse( args[2] ) ); break;
	case "enlblock": EnlightenBlock.Run( fs, int.Parse( args[1] ), int.Parse( args[2] ), args[3], int.Parse( args[4] ) ); break;
	case "enlstats": EnlightenStats.Run( fs, args[1] ); break;
	case "enldirs": EnlightenDirections.Run( fs, int.Parse( args[1] ) ); break;
	case "enlsky": EnlightenSky.Run( fs, args[1] ); break;
	case "enlfront": EnlightenFront.Run( fs, int.Parse( args[1] ) ); break;
	case "enlvis": EnlightenVisible.Run( fs, int.Parse( args[1] ) ); break;
	case "skyvis": EnlightenSkyVis.Run( fs, args[1], args[2] ); break;
	case "enlids": EnlightenIds.Run( fs, args[1], args[2] ); break;
	case "enlmatch": EnlightenMatch.Run( fs, args[1], args[2], args[3] ); break;
	case "skymodels": SkyModels.Run( fs ); break;
	case "skywiring": SkyWiring.Run( fs ); break;
	case "skyclock": SkyClock.Run( fs ); break;
	case "gcount": GroundCount.Run( fs ); break;
	case "sground": StreamingGround.Run( fs ); break;
	case "ground": GroundPieces.Run( fs ); break;
	case "killshapes": KillShapes.Run( fs ); break;
	case "killlinks": KillLinks.Run( fs ); break;
	case "killvol": KillVolumes.Run( fs ); break;
	case "kill": KillSurvey.Run( fs ); break;
	case "starts": StartPoints.Run( fs, args[1] ); break;
	case "places": TravelPlaces.Run( fs ); break;
	case "layer": LayerDump.Run( fs, args[1], int.Parse( args[2] ) ); break;
	case "travel": TravelSurvey.Run( fs ); break;
	case "distant": DistantList.Run( fs ); break;
	case "reflextent": ReflectionExtent.Run( fs ); break;
	case "reflload": ReflectionLoad.Run( fs ); break;
	case "reflsurvey": ReflectionSurvey.Run( fs ); break;
	case "reffields": RefFields.Run( fs ); break;
	case "varrows": VariationRows.Run( fs, args[1], 3 ); break;
	case "varuse": VariationUse.Run( fs, args[1] ); break;
	case "shadermats": ShaderMats.Run( fs, args[1] ); break;
	case "liftaudit": LiftAudit.Run( fs, args[1] ); break;
	case "arrayuse": ArrayUse.Run( fs ); break;
	case "tangents": TangentCheck.Run( fs, MeshSetType ); break;
	case "objtypes": ObjectTypes.Run( fs, args[1] ); break;
	case "crowds": CrowdSurvey.Run( fs ); break;
	case "crowdflows": CrowdFlows.Run( fs ); break;
	case "crowdtest": CrowdTest.Run( fs, float.Parse( args[1] ), args.Length > 2 ); break;
	case "jams": JamFind.Run( fs, float.Parse( args[1] ) ); break;
	case "shaderuse": ShaderUse.Run( fs, args[1] ); break;
	case "colours": ColourCheck.Run( fs, args.Skip( 1 ).ToArray() ); break;
	case "matdump": MaterialDump.Run( fs, args[1] ); break;
	case "emsurvey": EmissiveSurvey.Run( fs ); break;
	case "enlcheck": EnlightenCheck.Run( fs, args[1], args[2], args[3] ); break;
	case "enlclusters": EnlightenClusters.Run( fs, args[1], args[2], args[3] ); break;
	case "enlhash": EnlightenHash.Run( fs, args[1], args[2] ); break;
	case "enlblack": EnlightenBlack.Run( fs, args[1], args[2] ); break;
	case "enlrender": EnlightenRender.Run( fs, args[1], args[2], args[3], args[4].Split( (char)44 ).Select( x => float.Parse( x, System.Globalization.CultureInfo.InvariantCulture ) ).ToArray(), args[5].Split( (char)44 ).Select( x => float.Parse( x, System.Globalization.CultureInfo.InvariantCulture ) ).ToArray() ); break;
	case "resdump": File.WriteAllBytes( args[2], fs.Read( fs.Res.Values.First( r => r.Name == args[1] ) ) ); break;
	case "ties": TieInspect.Run( fs, args[1], int.Parse( args[2] ) ); break;
	case "arrays": ArrayCheck.Run( fs ); break;
	case "matparams": MaterialParams.Run( fs, args[1] ); break;
	case "todparams": TodParams.Run( fs ); break;
	case "find": foreach ( var k in fs.Ebx.Keys.Where( k => k.Contains( args[1], StringComparison.OrdinalIgnoreCase ) ).Order().Take( 40 ) ) Console.WriteLine( k ); break;
}

void Guids()
{
	sw.Restart();
	fs.BuildGuidIndex();
	Console.WriteLine( $"guid index: {fs.EbxByGuid.Count} partitions in {sw.ElapsedMilliseconds} ms, warnings {fs.Warnings.Count}" );
	// every external pointer in a sample of partitions must name an indexed partition
	int ok = 0, missing = 0; var rng = new Random( 2 ); var miss = new List<string>();
	foreach ( var e in fs.Ebx.Values.OrderBy( _ => rng.Next() ).Take( 2000 ) )
		foreach ( var (file, _) in EbxReader.Read( fs.Read( e ) ).Imports )
			if ( fs.EbxByGuid.ContainsKey( file ) ) ok++; else { missing++; if ( miss.Count < 5 ) miss.Add( $"{e.Name} -> {file}" ); }
	Console.WriteLine( $"imports from 2000 partitions: {ok} resolve, {missing} missing" );
	foreach ( var m in miss ) Console.WriteLine( "  " + m );
	Console.WriteLine( "mvdb: " + fs.Ebx.Keys.First( k => k.Contains( "meshvariationdb", StringComparison.OrdinalIgnoreCase ) ) );
}

void TexFormats()
{
	var names = File.ReadAllLines( @"C:\FrostbitePort\harvest\texture_formats.csv" ).Skip( 1 ).Select( l => l.Split( ',' ) ).ToDictionary( c => c[0].ToLowerInvariant(), c => c[1] );
	var pairs = new Dictionary<(int, string), int>();
	int unmatched = 0, chunkOk = 0, chunkBad = 0, parsed = 0;
	var types = new Dictionary<TextureType, int>();
	var bad = new List<string>();
	foreach ( var r in fs.Res.Values.Where( r => r.ResType == 0x6BDE20BA ) )
	{
		var t = TextureResource.Read( fs.Read( r ), r.ResMeta ); parsed++;
		types[t.Type] = types.GetValueOrDefault( t.Type ) + 1;
		if ( !names.TryGetValue( r.Name, out var fmt ) ) { unmatched++; continue; }
		pairs[(t.PixelFormat, fmt)] = pairs.GetValueOrDefault( (t.PixelFormat, fmt) ) + 1;
		if ( t.Type != TextureType.Tex2D || rngPick( r.Name ) ) continue;
		var f = TextureFormats.ByName( fmt );
		long need = 0; for ( int m = 0; m < t.MipCount; m++ ) need += TextureFormats.MipBytes( f, Math.Max( 1, t.Width >> m ), Math.Max( 1, t.Height >> m ) );
		var len = fs.Chunks.TryGetValue( t.ChunkId, out var c ) ? fs.Read( c ).Length : -1;
		if ( len == need ) chunkOk++; else { chunkBad++; if ( bad.Count < 8 ) bad.Add( $"{r.Name}: {t.Width}x{t.Height} {fmt} mips {t.MipCount} first {t.FirstMip}: chunk {len} vs mip chain {need}" ); }
	}
	Console.WriteLine( $"texture res: {parsed}, unmatched in csv {unmatched}; types " + string.Join( ", ", types.Select( k => $"{k.Key} {k.Value}" ) ) );
	foreach ( var p in pairs.OrderBy( p => p.Key.Item1 ) ) Console.WriteLine( $"  {p.Key.Item1,4} = {p.Key.Item2,-20} x{p.Value}" );
	Console.WriteLine( $"2D chunk size == full mip chain (1 in 4 sampled): {chunkOk} ok, {chunkBad} differ" );
	foreach ( var b in bad ) Console.WriteLine( "  " + b );
	static bool rngPick( string n ) => (n.GetHashCode() & 3) != 0;
}

void Materials()
{
	sw.Restart();
	fs.BuildGuidIndex();
	long tGuid = sw.ElapsedMilliseconds; sw.Restart();
	var lib = new MaterialLibrary( fs );
	lib.Build();
	Console.WriteLine( $"guid index {tGuid} ms; {lib.DatabaseCount} variation databases in {sw.ElapsedMilliseconds} ms" );
	int colourOnly = 0; int sections = 0, withD = 0, withN = 0, withR = 0; var gridShaders = new Dictionary<string, int>(); var textures = new HashSet<string>();
	foreach ( var r in fs.Res.Values.Where( r => r.ResType == MeshSetType ) )
	{
		var mesh = fs.ReadEbx( r.Name ); if ( mesh == null ) continue;
		var ms = MeshSet.Read( fs.Read( r ), r.ResMeta );
		foreach ( var s in ms.Lods[0].Sections.Where( ms.Lods[0].IsRenderable ) )
		{
			var m = lib.Resolve( mesh, s.MaterialId ); sections++;
			if ( m.Diffuse != null ) { withD++; textures.Add( m.Diffuse ); } else if ( m.DiffuseColor != null ) colourOnly++; else { var k = m.ShaderName ?? "(no shader)"; gridShaders[k] = gridShaders.GetValueOrDefault( k ) + 1; }
			if ( m.Normal != null ) { withN++; textures.Add( m.Normal ); }
			if ( m.Rsm != null ) { withR++; textures.Add( m.Rsm ); }
		}
	}
	Console.WriteLine( $"LOD0 sections {sections}: diffuse {withD}, normal {withN}, rsm {withR}, colour only {colourOnly}, grid {sections - withD - colourOnly}" );
	Console.WriteLine( "grid sections by shader (top 15):" );
	foreach ( var g in gridShaders.OrderByDescending( g => g.Value ).Take( 15 ) ) Console.WriteLine( $"  {g.Value,5} {g.Key}" );
	int ok = 0, fail = 0; var errs = new List<string>(); var fmts = new Dictionary<string, int>(); var rng = new Random( 3 );
	foreach ( var t in textures.OrderBy( _ => rng.Next() ).Take( 400 ) )
	{
		try { var (dds, h, f) = fs.ReadTextureDds( t ); ok++; var k = $"{f.Name} {h.Type}"; fmts[k] = fmts.GetValueOrDefault( k ) + 1; }
		catch ( Exception ex ) { fail++; if ( errs.Count < 6 ) errs.Add( $"{t}: {ex.Message}" ); }
	}
	Console.WriteLine( $"{textures.Count} distinct textures referenced; DDS from 400: {ok} ok, {fail} failed; " + string.Join( ", ", fmts.OrderByDescending( f => f.Value ).Select( f => $"{f.Key} x{f.Value}" ) ) );
	foreach ( var e in errs ) Console.WriteLine( "  " + e );
}

void Container()
{
	var rng = new Random( 1 );
	foreach ( var (label, pool) in new[] { ("ebx", fs.Ebx.Values.ToList()), ("res", fs.Res.Values.ToList()), ("chunks", fs.Chunks.Values.Where( c => !c.Sha1.IsZero ).ToList()) } )
	{
		int ok = 0, fail = 0;
		foreach ( var e in pool.OrderBy( _ => rng.Next() ).Take( 300 ) )
		{
			try { var d = fs.Read( e ); if ( e.OriginalSize == 0 || d.Length == e.OriginalSize ) ok++; else fail++; }
			catch { fail++; }
		}
		Console.WriteLine( $"{label}: {ok} ok, {fail} failed" );
	}
}

void EbxSurvey()
{
	sw.Restart();
	int ok = 0, fail = 0;
	var types = new Dictionary<string, int>();
	var errors = new List<string>();
	foreach ( var e in fs.Ebx.Values )
	{
		try
		{
			var p = EbxReader.Read( fs.Read( e ) );
			types[p.Root.Type] = types.GetValueOrDefault( p.Root.Type ) + 1;
			ok++;
		}
		catch ( Exception ex ) { fail++; if ( errors.Count < 10 ) errors.Add( $"{e.Name}: {ex.GetType().Name} {ex.Message}" ); }
	}
	Console.WriteLine( $"ebx parsed: {ok} ok, {fail} failed in {sw.ElapsedMilliseconds} ms" );
	foreach ( var er in errors ) Console.WriteLine( "  " + er );
	foreach ( var t in types.OrderByDescending( t => t.Value ).Take( 25 ) ) Console.WriteLine( $"  {t.Value,6} {t.Key}" );
}

void MeshSurvey()
{
	sw.Restart();
	long facesAgree = 0, facesDisagree = 0;
	int parsed = 0, failed = 0, sectionsOk = 0, sectionsBad = 0, inlineLods = 0;
	var formats = new Dictionary<string, int>();
	var meshTypes = new Dictionary<MeshType, int>();
	var indexFormats = new Dictionary<string, int>();
	var errors = new List<string>();
	var skipped = new Dictionary<string, int>();

	foreach ( var r in fs.Res.Values.Where( r => r.ResType == MeshSetType ) )
	{
		MeshSet ms;
		try { ms = MeshSet.Read( fs.Read( r ), r.ResMeta ); parsed++; }
		catch ( Exception ex ) { failed++; if ( errors.Count < 10 ) errors.Add( $"{r.Name}: parse {ex.GetType().Name} {ex.Message}" ); continue; }

		meshTypes[ms.Type] = meshTypes.GetValueOrDefault( ms.Type ) + 1;
		foreach ( var lod in ms.Lods )
			foreach ( var s in lod.Sections )
			{
				var key = string.Join( " ", s.Elements.Where( e => e.Usage != 0 ).Select( e => e.ToString() ) );
				formats[key] = formats.GetValueOrDefault( key ) + 1;
			}

		// decode every renderable section of LOD0 and sanity-check it
		var lod0 = ms.Lods[0];
		byte[] buffer;
		try
		{
			if ( lod0.ChunkId == Guid.Empty ) { buffer = lod0.InlineData; inlineLods++; }
			else buffer = fs.Read( fs.Chunks[lod0.ChunkId] );
		}
		catch ( Exception ex ) { sectionsBad++; if ( errors.Count < 10 ) errors.Add( $"{r.Name}: chunk {ex.Message}" ); continue; }

		int isz = MeshGeometry.IndexSize( lod0 );
		var ik = $"fmt {lod0.IndexFormat} -> {isz * 8} bit";
		indexFormats[ik] = indexFormats.GetValueOrDefault( ik ) + 1;

		if ( buffer == null || buffer.Length < lod0.VertexBufferSize + lod0.IndexBufferSize )
		{
			sectionsBad++;
			if ( errors.Count < 10 ) errors.Add( $"{r.Name}: buffer {buffer?.Length} < vb {lod0.VertexBufferSize} + ib {lod0.IndexBufferSize}" );
			continue;
		}

		// Half3 positions round to one half-float step at their magnitude; the game data itself overshoots by that much.
		float magnitude = MathF.Max( MathF.Max( ms.BoundsMax.Length(), ms.BoundsMin.Length() ), 1 );
		var pad = (ms.BoundsMax - ms.BoundsMin) * 0.01f + new Vector3( 0.01f + MathF.Pow( 2, MathF.Floor( MathF.Log2( magnitude ) ) - 10 ) );
		foreach ( var s in lod0.Sections.Where( lod0.IsRenderable ) )
		{
			try
			{
				var g = MeshGeometry.Decode( lod0, s, buffer );
				foreach ( var k in g.Skipped ) skipped[k] = skipped.GetValueOrDefault( k ) + 1;
				string problem = null;
				if ( g.Indices.Any( i => i < 0 || i >= s.VertexCount ) ) problem = "index out of range";
				else if ( g.Positions.Any( p => !float.IsFinite( p.X ) || p.X < ms.BoundsMin.X - pad.X || p.X > ms.BoundsMax.X + pad.X || p.Y < ms.BoundsMin.Y - pad.Y || p.Y > ms.BoundsMax.Y + pad.Y || p.Z < ms.BoundsMin.Z - pad.Z || p.Z > ms.BoundsMax.Z + pad.Z ) ) { float ex = g.Positions.Max( p => new[] { ms.BoundsMin.X - p.X, p.X - ms.BoundsMax.X, ms.BoundsMin.Y - p.Y, p.Y - ms.BoundsMax.Y, ms.BoundsMin.Z - p.Z, p.Z - ms.BoundsMax.Z }.Max() ); float mag = g.Positions.Max( p => MathF.Max( MathF.Abs( p.X ), MathF.Max( MathF.Abs( p.Y ), MathF.Abs( p.Z ) ) ) ); problem = $"position outside mesh bounds by {ex:F3} m (max coordinate {mag:F0} m, half step there {MathF.Pow( 2, MathF.Floor( MathF.Log2( mag ) ) - 10 ):F3} m)"; }
				else if ( g.Normals != null && g.Normals.Any( n => MathF.Abs( n.Length() - 1 ) > 0.05f ) ) problem = $"normal not unit ({g.Normals.First( n => MathF.Abs( n.Length() - 1 ) > 0.05f ).Length():F3})";
				else if ( g.TexCoords[0] == null ) problem = "no uv0";
				if ( problem == null && g.Normals != null )
				{
					// decoded normals must face the same way as the triangles they belong to
					for ( int t = 0; t < g.Indices.Length; t += 3 )
					{
						var (a, b, c) = (g.Positions[g.Indices[t]], g.Positions[g.Indices[t + 1]], g.Positions[g.Indices[t + 2]]);
						var face = Vector3.Cross( b - a, c - a );
						if ( face.LengthSquared() < 1e-10f ) continue;
						var nsum = g.Normals[g.Indices[t]] + g.Normals[g.Indices[t + 1]] + g.Normals[g.Indices[t + 2]];
						if ( Vector3.Dot( face, nsum ) > 0 ) facesAgree++; else facesDisagree++;
					}
				}
				if ( problem == null ) sectionsOk++;
				else { sectionsBad++; if ( errors.Count < 20 ) errors.Add( $"{r.Name} [{s.MaterialName}]: {problem} | {string.Join( " ", s.Elements.Where( e => e.Usage != 0 ) )}" ); }
			}
			catch ( Exception ex ) { sectionsBad++; if ( errors.Count < 20 ) errors.Add( $"{r.Name} [{s.MaterialName}]: {ex.GetType().Name} {ex.Message}" ); }
		}
	}

	Console.WriteLine( $"meshsets: {parsed} parsed, {failed} failed; LOD0 sections: {sectionsOk} ok, {sectionsBad} bad; inline LOD0s {inlineLods}; {sw.ElapsedMilliseconds} ms" );
	Console.WriteLine( $"triangle winding vs decoded normals: {facesAgree} agree, {facesDisagree} disagree ({100.0 * facesAgree / Math.Max( 1, facesAgree + facesDisagree ):F2}%)" );
	Console.WriteLine( "mesh types: " + string.Join( ", ", meshTypes.Select( k => $"{k.Key} {k.Value}" ) ) );
	Console.WriteLine( "index: " + string.Join( ", ", indexFormats.Select( k => $"{k.Key} x{k.Value}" ) ) );
	Console.WriteLine( "not decoded (element: sections): " + string.Join( ", ", skipped.OrderByDescending( k => k.Value ).Select( k => $"{k.Key} x{k.Value}" ) ) );
	foreach ( var er in errors ) Console.WriteLine( "  " + er );
	Console.WriteLine( $"vertex layouts ({formats.Count} distinct), top 15:" );
	foreach ( var f in formats.OrderByDescending( f => f.Value ).Take( 15 ) ) Console.WriteLine( $"  {f.Value,6}  {f.Key}" );
}

void Dump( string name )
{
	var p = EbxReader.Read( fs.Read( fs.Ebx[name] ) );
	Console.WriteLine( $"partition {p.FileGuid}, {p.Objects.Count} objects, {p.Imports.Count} imports" );
	foreach ( var o in p.Objects )
	{
		Console.WriteLine( $"{o} {o.InstanceGuid}" );
		Print( o, "  ", 0 );
	}

	if ( p.Root["MeshSetResource"] is EbxResourceRef rr && fs.ResByRid.TryGetValue( rr.ResRid, out var res ) )
	{
		var ms = MeshSet.Read( fs.Read( res ), res.ResMeta );
		Console.WriteLine( $"MeshSet {ms.FullName} ({res.Name}) type {ms.Type}, bounds {ms.BoundsMin} - {ms.BoundsMax}" );
		foreach ( var lod in ms.Lods )
		{
			Console.WriteLine( $"  lod {lod.ShortName}: vb {lod.VertexBufferSize} ib {lod.IndexBufferSize} fmt {lod.IndexFormat} chunk {lod.ChunkId}" );
			foreach ( var s in lod.Sections )
				Console.WriteLine( $"    [{s.Index}] {s.MaterialName} mat#{s.MaterialId} verts {s.VertexCount} tris {s.PrimitiveCount} renderable={lod.IsRenderable( s )} strides {string.Join( ",", s.StreamStrides.Where( x => x > 0 ) )} | {string.Join( " ", s.Elements.Where( e => e.Usage != 0 ) )}" );
		}
	}
}

void Print( EbxObject o, string indent, int depth )
{
	if ( depth > 4 ) return;
	foreach ( var (k, v) in o.Fields )
	{
		switch ( v )
		{
			case EbxObject s: Console.WriteLine( $"{indent}{k}: {s.Type}" ); Print( s, indent + "  ", depth + 1 ); break;
			case List<object> l:
				Console.WriteLine( $"{indent}{k}: [{l.Count}]" );
				foreach ( var item in l.Take( Environment.GetEnvironmentVariable( "DUMPALL" ) != null ? int.MaxValue : 8 ) )
				{
					if ( item is EbxObject so ) { Console.WriteLine( $"{indent}  - {so.Type}" ); Print( so, indent + "    ", depth + 1 ); }
					else Console.WriteLine( $"{indent}  - {item}" );
				}
				break;
			default: Console.WriteLine( $"{indent}{k}: {v}" ); break;
		}
	}
}

class DiskFiles( string root ) : IGameFiles
{
	public bool FileExists( string path ) => File.Exists( Path.Combine( root, path ) );
	public Stream OpenRead( string path ) => new FileStream( Path.Combine( root, path ), FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess );
}
