using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Frostbite3.ShaderLift;

namespace Frostbite3.Formats;

/// <summary>
/// Which permutations of a Catalyst shader ShaderLift lifts, decided from the shader database alone.
/// Replaces the hand-curated lists of the offline port (_manifest.csv, _companions.csv, _distortion.csv,
/// _additive_emissive.txt, _lms_unbound.txt). Checked against them: 690 of 702 hand picks, the rest explained
/// (see the catalyst-runtime-shader-pipeline notes).
/// </summary>
public static class ShaderSelection
{
	public readonly record struct Pick( int Index, string Mode );

	/// <summary>
	/// The main permutation: the largest G-buffer pass (render modes 3-10); else the largest Forward (0); else
	/// ForwardSimple (1); else anything. Two data-driven exceptions: a G-buffer pass that writes nothing but
	/// literal-zero colour is a stub, and the ForwardEmissive pass (11) is the real draw; a TransparentEdge
	/// shader with a ForwardEmissive pass (the curved monitors) is drawn by its Forward pass.
	/// </summary>
	public static Pick Choose( IReadOnlyList<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> sols, uint type )
	{
		int kind = (int)(type & 0xFF);
		int dd = Largest( sols, s => s.RenderMode is >= 3 and <= 10 ), e11 = Largest( sols, s => s.RenderMode == 11 );
		int f0 = Largest( sols, s => s.RenderMode == 0 ), f1 = Largest( sols, s => s.RenderMode == 1 );
		if ( dd >= 0 && e11 >= 0 && ZeroStub( sols[dd] ) ) return new( e11, "stub" );
		if ( kind == 6 && ((type >> 16) & 8) != 0 && f0 >= 0 ) return new( f0, "forward" );
		if ( dd >= 0 ) return new( dd, "deferred" );
		// a TransparentEdge shader with no G-buffer pass (SS_Character_Hair_Anisotropic, read 2026-12-21): its forward permutations come in two
		// kinds - the core (one target; discards where opacity is under 0.75: drawn opaque, alpha tested) and the edges (two targets; discards
		// where it is over 0.75: blended over it). The core is the main shader, the edges its "edge" companion (CatalystLiftInputs.Add).
		if ( kind == 6 && EdgeSplit( sols ) is { Core: >= 0, Edge: >= 0 } split ) return new( split.Core, "edgecore" );
		if ( f0 >= 0 ) return new( f0, "forward" );
		if ( f1 >= 0 ) return new( f1, "forward" );
		return new( Largest( sols, _ => true ), "any" );
	}

	/// <summary>
	/// The largest pixel shader among the permutations that pass the test. Equal sizes are usually the same
	/// pixel shader under several vertex layouts: unskinned first, then the instanced static path (14), then the last.
	/// </summary>
	public static int Largest( IReadOnlyList<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> sols, Func<ShaderDatabase.Solution, bool> test )
	{
		int best = -1, size = -1;
		for ( int i = 0; i < sols.Count; i++ )
		{
			var s = sols[i].Solution;
			if ( s.Pixel is null || !test( s ) ) continue;
			if ( s.Pixel.Size > size || (s.Pixel.Size == size && Rank( s ) >= Rank( sols[best].Solution )) ) { size = s.Pixel.Size; best = i; }
		}
		return best;
	}

	/// <summary>A TransparentEdge shader's forward permutations split by how many targets the pixel shader writes: the largest of each.</summary>
	public static (int Core, int Edge) EdgeSplit( IReadOnlyList<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> sols )
	{
		int core = -1, edge = -1, coreSize = -1, edgeSize = -1;
		for ( int i = 0; i < sols.Count; i++ )
		{
			var s = sols[i].Solution; if ( s.Pixel is null || s.RenderMode != 0 ) continue;
			int outputs; try { outputs = Dxbc.Read( sols[i].Db.Bytecode( s.Pixel ).ToArray() ).Outputs.Count; } catch { continue; }
			bool better( int best, int size ) => best < 0 || s.Pixel.Size > size || (s.Pixel.Size == size && Rank( s ) >= Rank( sols[best].Solution ));
			if ( outputs == 1 && better( core, coreSize ) ) { core = i; coreSize = s.Pixel.Size; }
			else if ( outputs >= 2 && better( edge, edgeSize ) ) { edge = i; edgeSize = s.Pixel.Size; }
		}
		return (core, edge);
	}

	public static int Rank( ShaderDatabase.Solution s ) => (s.SkinningMethod == 0 ? 2 : 0) + (s.InstancingMethod == 14 ? 1 : 0);

	/// <summary>
	/// The mesh UV sets a permutation's vertex shader feeds the lifted shader's two UV slots (s&amp;box's TEXCOORD0 and TEXCOORD1) with, from the
	/// game's own input layout: each vertex permutation keeps its D3D input elements (semantic index, DXGI format, stream, byte offset) and its
	/// solution names the vertex declaration those offsets are in, so input TEXCOORDn reads whatever element of the mesh lies there - not
	/// element n, and not "the next set". The lifter gives the first UV input's .xy to slot 0 and its .zw, or else the second input's .xy, to
	/// slot 1 (VsFacts.UvOfW); this follows the same order. Null when the database lacks any of it: sets 0 and 1, as before.
	/// SS_Character_Hair_Anisotropic reads its albedo from set 0 and its opacity from set 2 (2026-12-21); set 1 is a strand column per card.
	/// </summary>
	public static (int Slot0, int Slot1)? UvSets( ShaderDatabase db, ShaderDatabase.Solution s )
	{
		if ( s?.Vertex?.VertexRecords is not { Length: >= 24 } recs ) return null;
		ShaderDatabase.GeometryElement[] decl = null;
		foreach ( var p in db.RenderPaths ) if ( p.GeometryDeclarations.TryGetValue( s.GeometryDeclarationHash, out decl ) ) break;
		if ( decl is null ) return null;
		Dxbc vs; try { vs = Dxbc.Read( db.Bytecode( s.Vertex ) ); } catch { return null; }
		uint U32( int at ) => BitConverter.ToUInt32( recs, at );

		// the UV set under one component of an input element, or -1 when it is not a texture coordinate (or not known)
		int SetAt( int rec, int component )
		{
			int size = DxgiComponentBytes( U32( rec + 4 ) ); if ( size == 0 ) return -1;
			uint stream = U32( rec + 8 ); int at = (int)U32( rec + 12 ) + component * size;
			foreach ( var e in decl )
			{
				int bytes = VertexFormats.Size( e.Format ); if ( e.Stream != stream || at < e.Offset || at >= e.Offset + bytes ) continue;
				int per = ElementComponentBytes( e.Format );
				if ( per == 0 || e.Usage < VertexFormats.TexCoord0 || e.Usage > VertexFormats.TexCoord7 ) return -1;
				return e.Usage - VertexFormats.TexCoord0 + (at - e.Offset) / per / 2;   // a four-wide set carries the next one in .zw
			}
			return -1;
		}

		int slot0 = -1, slot1 = -1; bool first = true;
		foreach ( var input in vs.Inputs.OrderBy( i => i.Register ) )
		{
			if ( input.SystemValue != 0 || !input.SemanticName.Equals( "TEXCOORD", StringComparison.OrdinalIgnoreCase ) || input.ReadWriteMask == 0 ) continue;
			int rec = -1;
			for ( int r = 0; r + 24 <= recs.Length; r += 24 ) if ( U32( r ) == input.SemanticIndex ) { rec = r; break; }
			if ( rec < 0 ) continue;
			bool x = (input.ReadWriteMask & 1) != 0, z = (input.ReadWriteMask & 4) != 0;
			int sx = x ? SetAt( rec, 0 ) : -1, sz = z ? SetAt( rec, 2 ) : -1;
			// only an input whose every read component is a texture coordinate counts, as the lifter's UV inputs are
			bool uv = true; for ( int c = 0; c < 4; c++ ) if ( (input.ReadWriteMask & (1 << c)) != 0 && SetAt( rec, c ) < 0 ) uv = false;
			if ( !uv ) continue;
			if ( first ) { if ( x ) slot0 = sx; if ( z ) slot1 = sz; first = false; }
			else if ( slot1 < 0 && x ) slot1 = sx;
		}
		return (slot0 < 0 ? 0 : slot0, slot1 < 0 ? 1 : slot1);
	}

	/// <summary>Bytes per component of a DXGI vertex format, 0 when not one an input layout here uses.</summary>
	static int DxgiComponentBytes( uint format ) => format switch
	{
		>= 1 and <= 4 => 4,     // R32G32B32A32
		>= 5 and <= 8 => 4,     // R32G32B32
		>= 9 and <= 14 => 2,    // R16G16B16A16
		>= 15 and <= 18 => 4,   // R32G32
		>= 27 and <= 32 => 1,   // R8G8B8A8
		>= 33 and <= 38 => 2,   // R16G16
		>= 39 and <= 43 => 4,   // R32
		>= 48 and <= 52 => 1,   // R8G8
		>= 53 and <= 59 => 2,   // R16
		_ => 0,
	};

	/// <summary>Bytes per component of a Frostbite vertex element format, 0 when unknown.</summary>
	static int ElementComponentBytes( byte f ) => f switch
	{
		>= 0x01 and <= 0x04 => 4,
		>= 0x05 and <= 0x08 => 2,
		>= 0x0A and <= 0x0D => 1,
		>= 0x0E and <= 0x19 => 2,
		0x32 => 1,
		_ => 0,
	};

	/// <summary>A G-buffer pass that only moves literal zeros into the colour of every target: it leaves the surface alone.</summary>
	public static bool ZeroStub( (ShaderDatabase Db, ShaderDatabase.Solution Solution) x )
	{
		bool any = false;
		foreach ( var i in Dxbc.Read( x.Db.Bytecode( x.Solution.Pixel ).ToArray() ).Instructions )
		{
			if ( i.Operands.Count == 0 || i.Operands[0].Type != Dxbc.OperandType.Output || i.Name.StartsWith( "dcl_" ) ) continue;
			if ( i.Name != "mov" || i.Operands.Count < 2 || i.Operands[1].Type != Dxbc.OperandType.Immediate32 ) return false;
			var v = i.Operands[1].Values; int m = i.Operands[0].Mask;
			for ( int c = 0; c < 3; c++ ) if ( (m & (1 << c)) != 0 && v[v.Length == 1 ? 0 : c] != 0 ) return false;
			any = true;
		}
		return any;
	}
}

/// <summary>
/// ShaderLift's inputs, answered from the player's own install: decompiled HLSL from the mount's DXBC writer, the
/// side lists from <see cref="ShaderSelection"/>, the shader-database tables and the texture formats from the game's
/// own data. Pure C#, so the offline probe runs exactly this and diffs it against the file-based tool.
/// </summary>
public sealed class CatalystLiftInputs : ILiftInputs
{
	const string Header = "// ---- Written by the Catalyst mount's DXBC -> HLSL writer";
	readonly FrostbiteFileSystem fs;
	readonly ShaderLibrary lib;
	readonly Action<string> log;
	readonly MaterialLibrary materials;

	/// <summary>One shader's picks, by asset. ShaderLift knows a shader by its leaf, the last part of its Name.</summary>
	sealed class Entry
	{
		public string Asset, Name, Leaf;
		public List<(ShaderDatabase Db, ShaderDatabase.Solution Solution)> Sols;
		public string ManifestRow, Distortion;
		public List<string> Companions = new();
		public bool Additive, LmsUnbound;
		/// <summary>The main permutation, and the mesh UV sets its vertex shader reads (see <see cref="UvSetsOf"/>), worked out when first asked.</summary>
		public int Main; public (int Slot0, int Slot1)? UvSets; public bool UvSetsKnown;
		/// <summary>SurfaceShaderType Transparent, TransparentDecal or TransparentDepth: what is behind shows through.</summary>
		public bool SeeThrough;
	}

	readonly List<Entry> entries = new();
	readonly Dictionary<string, Entry> byAsset = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>Which shader answers to each leaf now. Six leaves are shared by two shaders in different folders
	/// (DefaultShader, SS_Object_Decal, ...): the first answers until <see cref="Focus"/> picks the other.</summary>
	readonly Dictionary<string, Entry> byLeaf = new( StringComparer.Ordinal );
	readonly Dictionary<string, string[]> lists = new();

	/// <summary>The leaf ShaderLift knows a shader asset by (the last part of its own Name), or null.</summary>
	public string LeafOf( string asset ) => byAsset.TryGetValue( asset, out var e ) ? e.Leaf : null;

	/// <summary>Whether a surface on this shader lets what is behind it show (before anything is lifted or compiled).</summary>
	public bool IsSeeThrough( string asset ) => byAsset.TryGetValue( asset, out var e ) && e.SeeThrough;

	/// <summary>The kind of second pass Frostbite draws this shader with ("emissive", "edge"), or null for one pass.</summary>
	public string PassKindOf( string asset ) => byAsset.TryGetValue( asset, out var e ) && e.Companions.Count > 0 ? e.Companions[0].Split( ',' )[2] : null;

	/// <summary>Which of the mesh's UV sets go in the lifted shader's two UV slots (<see cref="ShaderSelection.UvSets"/>): (0, 1) when unknown.</summary>
	public (int Slot0, int Slot1) UvSetsOf( string asset )
	{
		if ( !byAsset.TryGetValue( asset, out var e ) ) return (0, 1);
		if ( !e.UvSetsKnown ) { var (db, s) = e.Sols[e.Main]; e.UvSets = ShaderSelection.UvSets( db, s ); e.UvSetsKnown = true; }
		return e.UvSets ?? (0, 1);
	}
	Dictionary<string, string[]> harvest;
	string[] textureFormats, materialTextures;

	/// <param name="shaders">The shaders to lift, by asset path (the EBX name, any case).</param>
	/// <param name="materials">The game's materials, for each texture slot's colour space (see ShaderLift.TextureFormats); null leaves it to the baked texture.</param>
	public CatalystLiftInputs( FrostbiteFileSystem fs, ShaderLibrary lib, IEnumerable<string> shaders, MaterialLibrary materials = null, Action<string> log = null )
	{
		this.fs = fs; this.lib = lib; this.materials = materials; this.log = log ?? (_ => { });
		foreach ( var asset in shaders ) Add( asset );
		ComposeLists();
	}

	public static ShaderLibrary LoadLibrary( FrostbiteFileSystem fs )
	{
		uint dbType = ShaderDatabase.HashName( "IShaderDatabase" );
		return ShaderLibrary.Load( fs.Res.Values.Where( r => r.ResType == dbType ).Select( r => (r.Name, fs.Read( r )) ).ToList() );
	}

	/// <summary>The shader's own Name field ("Shaders/Object/SS_Object"), which the lists and tables key on.</summary>
	string DisplayName( string asset )
	{
		try { return fs.ReadEbx( asset.ToLowerInvariant() )?.Root.Get<string>( "Name" ) is { Length: > 0 } real ? real : asset; }
		catch { return asset; }
	}

	void Add( string asset )
	{
		if ( byAsset.ContainsKey( asset ) ) return;
		if ( !lib.TryGet( asset, out var sols ) ) { log( "no shader database entry for " + asset ); return; }
		string name = DisplayName( asset );
		var e = new Entry { Asset = asset, Name = name, Leaf = name.Substring( name.LastIndexOf( '/' ) + 1 ), Sols = sols };
		uint type = lib.ShaderTypes[ShaderDatabase.HashName( asset )]; int kind = (int)(type & 0xFF);
		var (main, mode) = ShaderSelection.Choose( sols, type );
		var m = sols[main].Solution; e.Main = main;
		string leaf = e.Leaf;
		e.SeeThrough = kind is 3 or 4 or 5;
		e.ManifestRow = $"\"{name}\",\"{leaf}\",\"{main}\",\"{(mode == "stub" ? "forward" : mode)}\",\"{m.RenderMode}\",\"{m.Pixel.Size}\",\"{leaf}__p{main}.hlsl\"";
		if ( m.RenderMode == 11 ) e.Additive = true;
		else if ( ShaderSelection.Largest( sols, s => s.RenderMode == 11 ) is int x and >= 0 ) e.Companions.Add( $"{leaf},{x},emissive" );
		// TransparentEdge: the forward pass draws the edges the G-buffer pass cuts away
		if ( kind == 6 && m.RenderMode is >= 3 and <= 10 && ShaderSelection.Largest( sols, s => s.RenderMode == 0 ) is int g and >= 0 ) e.Companions.Add( $"{leaf},{g},edge" );
		else if ( mode == "edgecore" && ShaderSelection.EdgeSplit( sols ).Edge is int ge and >= 0 ) e.Companions.Add( $"{leaf},{ge},edge" );
		if ( ShaderSelection.Largest( sols, s => s.RenderMode == 13 ) is int d and >= 0 ) e.Distortion = $"{leaf},{d}";
		// The display shaders that split one material on a runtime render target's alpha (see LiftContext.LoadSources)
		if ( kind == 6 && m.RenderMode == 0 && Dxbc.Read( sols[main].Db.Bytecode( m.Pixel ).ToArray() ).Resources?.Bindings.Any( b => b.Name == "texture_g_lmsAlbedoTexture" ) == true ) e.LmsUnbound = true;
		entries.Add( e );
		byAsset[asset] = e; byAsset[name] = e;
		if ( !byLeaf.ContainsKey( leaf ) ) byLeaf[leaf] = e;
		else log( $"{name}: leaf {leaf} is shared with {byLeaf[leaf].Name}; it answers to it when focused" );
	}

	/// <summary>
	/// Make this shader the one its leaf names. False when it already was, true when the lists changed - then ShaderLift's
	/// cached lists must be dropped (LiftContext.ResetLists) before the next lift.
	/// </summary>
	public bool Focus( string asset )
	{
		if ( !byAsset.TryGetValue( asset, out var e ) || ReferenceEquals( byLeaf[e.Leaf], e ) ) return false;
		byLeaf[e.Leaf] = e;
		ComposeLists();
		return true;
	}

	void ComposeLists()
	{
		var current = entries.Where( e => ReferenceEquals( byLeaf[e.Leaf], e ) ).ToList();
		lists["_manifest.csv"] = new[] { "\"shader\",\"leaf\",\"permutation\",\"mode\",\"renderMode\",\"psSize\",\"file\"" }.Concat( current.Select( e => e.ManifestRow ) ).ToArray();
		lists["_companions.csv"] = new[] { "leaf,permutation,kind" }.Concat( current.SelectMany( e => e.Companions ) ).ToArray();
		lists["_distortion.csv"] = new[] { "leaf,permutation" }.Concat( current.Where( e => e.Distortion != null ).Select( e => e.Distortion ) ).ToArray();
		lists["_additive_emissive.txt"] = current.Where( e => e.Additive ).Select( e => e.Leaf ).ToArray();
		lists["_lms_unbound.txt"] = current.Where( e => e.LmsUnbound ).Select( e => e.Leaf ).ToArray();
	}

	public string[] Lines( string kind, string name )
	{
		switch ( kind )
		{
			case "ps":
			case "vs":
				{
					int at = name.LastIndexOf( "__p", StringComparison.Ordinal );
					if ( at < 0 || !int.TryParse( name.Substring( at + 3 ), out int perm ) || !byLeaf.TryGetValue( name.Substring( 0, at ), out var entry ) || entry.Sols is not { } sols || perm >= sols.Count ) return null;
					var (db, sol) = sols[perm];
					var stage = kind == "ps" ? sol.Pixel : sol.Vertex;
					if ( stage is null ) return null;
					return ToLines( Header + "\n\n" + DxbcHlsl.Write( Dxbc.Read( db.Bytecode( stage ).ToArray() ), out _ ) );
				}
			case "list": return lists.TryGetValue( name, out var l ) ? l : null;
			case "harvest": harvest ??= BuildHarvest(); return harvest.TryGetValue( name, out var h ) ? h : null;
			case "textures": return name == "texture_formats.csv" ? textureFormats ??= BuildTextureFormats() : name == "material_textures.csv" && materials != null ? materialTextures ??= BuildMaterialTextures() : null;
			case "include": return Includes.Lines( name ) ?? IncludeResolver?.Invoke( name );
			case "dump": return InterfaceDump( name );
			default: return null;   // "extra": the mount's decompiles have no gaps
		}
	}

	/// <summary>Line splitting the way File.ReadAllLines does it, so the text matches a file round trip.</summary>
	static string[] ToLines( string text )
	{
		var lines = text.Replace( "\r\n", "\n" ).Split( '\n' ).ToList();
		if ( lines.Count > 0 && lines[^1].Length == 0 ) lines.RemoveAt( lines.Count - 1 );
		return lines.ToArray();
	}

	/// <summary>Includes that are files of the mount's own (mec/fog_common.slang, shared with its fog pass), read by
	/// the caller: this class has no file system.</summary>
	public Func<string, string[]> IncludeResolver { get; set; }

	public bool AssetExists( string rel ) => false;   // the mount binds every texture itself; no DefaultFile points into a project
	public void Log( string line ) => log( line );


	// ---------------------------------------------------------------- the interface record

	/// <summary>
	/// The shader's whole declared interface, in the layout of the LevelEditorPlugin's shader dump, from the line
	/// naming the render path on (all ShaderLift copies into each .shader): permutation count, texture parameters,
	/// the texture slots the bytecode samples, baked constant textures and values, and the value parameters with
	/// their defaults. Unions are over every permutation, pixel and vertex, as the dump made them.
	/// </summary>
	string[] InterfaceDump( string leaf )
	{
		if ( !byLeaf.TryGetValue( leaf, out var focused ) ) return null;
		var sols = focused.Sols;
		var inv = CultureInfo.InvariantCulture;
		string F( float v ) => v.ToString( "0.###", inv );
		string Default( float[] d ) => d is null || d.Length < 4 ? "-" : "[" + F( d[0] ) + " " + F( d[1] ) + " " + F( d[2] ) + " " + F( d[3] ) + "]";

		var values = new SortedDictionary<string, ShaderDatabase.ExternalValue>( StringComparer.OrdinalIgnoreCase );
		var textures = new SortedSet<string>( StringComparer.OrdinalIgnoreCase );
		var pathValues = new SortedSet<string>( StringComparer.OrdinalIgnoreCase );
		var pathTextures = new SortedSet<string>( StringComparer.OrdinalIgnoreCase );
		var constants = new List<string>(); var seenConstants = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var constantValues = new SortedSet<string>( StringComparer.Ordinal );
		List<(uint Reg, string Name)> best = new();
		foreach ( var (db, sol) in sols )
		{
			foreach ( var c in new[] { sol.PixelConstants, sol.VertexConstants } )
			{
				if ( c is null ) continue;
				int vi = 0;
				foreach ( var v in c.ExternalValues )
				{
					string name = string.IsNullOrEmpty( v.Name ) ? $"Value{vi} (unnamed)" : v.Name;
					pathValues.Add( name ); values[name] = v; vi++;
				}
				int ti = 0;
				foreach ( var t in c.ExternalTextures )
				{
					string name = string.IsNullOrEmpty( t.Name ) ? $"Texture{ti} (unnamed)" : t.Name;
					pathTextures.Add( name ); textures.Add( name ); ti++;
				}
				foreach ( var t in c.Textures )
					if ( !string.IsNullOrEmpty( t.Name ) && seenConstants.Add( t.Name ) ) constants.Add( t.Name );
				foreach ( var v in c.Values ) constantValues.Add( Default( v ) );
			}
			// the richest permutation's sampled textures, because branches compile textures out
			if ( sol.Pixel is null ) continue;
			var regs = new List<(uint, string)>();
			foreach ( var b in Dxbc.Read( db.Bytecode( sol.Pixel ).ToArray() ).Resources?.Bindings ?? new() )
			{
				if ( b.Type != 2 ) continue;
				string n = b.Name;
				if ( new[] { "lightMap", "outdoorLight", "normalBasis", "forwardShading", "instanceVector" }.Any( e => n.Contains( e, StringComparison.OrdinalIgnoreCase ) ) ) continue;
				if ( n.StartsWith( "texture_", StringComparison.Ordinal ) ) n = n.Substring( 8 );
				regs.Add( (b.BindPoint, n) );
			}
			if ( regs.Count > best.Count ) best = regs;
		}

		var o = new List<string>
		{
			$"  {"ShaderRenderPath_Dx11",-40} {sols.Count,5} permutation pair(s)   {pathValues.Count} value, {pathTextures.Count} texture parameter(s)",
			"", "Texture parameters (union over every permutation)", "-------------------------------------------------",
		};
		o.AddRange( textures.Select( t => "  " + t ) );
		if ( textures.Count == 0 ) o.Add( "  none" );
		o.Add( "" ); o.Add( "Texture slots the shader actually samples (from the compiled bytecode)" ); o.Add( "----------------------------------------------------------------------" );
		if ( best.Count == 0 ) o.Add( "  Could not read the bytecode - fall back to the two lists above." );
		else
		{
			o.Add( "Engine-bound inputs (lightmaps, shadows, FG) are omitted. 'material' means" );
			o.Add( "the material can override it; 'baked' belongs on the node as a DefaultFile." );
			o.Add( "" );
			o.Add( $"  {"reg",-5} {"slot name",-28} {"source",-9} asset" );
			for ( int i = 0; i < best.Count; i++ )
				o.Add( $"  {"t" + best[i].Reg,-5} {best[i].Name,-28} {(textures.Contains( best[i].Name ) ? "material" : "baked"),-9} {(i < constants.Count ? constants[i] : "(none)")}" );
			o.Add( "" );
			o.Add( $"  {best.Count} texture slot(s): {textures.Count} from the material, {best.Count - textures.Count} baked." );
		}
		o.Add( "" );
		o.Add( "Constant textures - baked into the shader, not supplied by the material" );
		o.Add( "----------------------------------------------------------------------" );
		o.Add( "In array order, which is the order they bind to texture registers. The" );
		o.Add( "compiled shader names these slots Texture, Texture5, Texture6 and so on -" );
		o.Add( "Frostbite's auto-names for unnamed graph outputs - so they never appear as" );
		o.Add( "parameters above. An s&box shader wants these as node defaults, not inputs." );
		o.Add( "" );
		for ( int i = 0; i < constants.Count; i++ ) o.Add( $"  [{i}] {constants[i]}" );
		if ( constants.Count == 0 ) o.Add( "  none" );
		o.Add( "" );
		o.Add( "Constant values - compiled into the shader, unnameable and unoverridable" );
		o.Add( "------------------------------------------------------------------------" );
		o.Add( "A value here that matches a sibling shader's parameter default is that" );
		o.Add( "parameter after it was hardcoded - which is why a material can carry a setting" );
		o.Add( "the shader no longer declares." );
		o.Add( "" );
		o.AddRange( constantValues.Select( v => "  " + v ) );
		if ( constantValues.Count == 0 ) o.Add( "  none" );
		o.Add( "" );
		o.Add( "Value parameters (union over every permutation)" );
		o.Add( "-----------------------------------------------" );
		o.Add( $"  {"name",-40} {"type",-34} {"req",-4} default" );
		foreach ( var (name, v) in values )
			o.Add( $"  {name,-40} {(v.Type == 1 ? "ExternalValueConstantType_Bool" : "ExternalValueConstantType_Vec"),-34} {(v.Required != 0 ? "yes" : "no"),-4} {Default( v.Default )}" );
		if ( values.Count == 0 ) o.Add( "  none" );
		o.Add( "" );
		return o.ToArray();
	}
	// ---------------------------------------------------------------- texture formats

	/// <summary>texture_formats.csv: every texture's own pixel format, read from its res header.</summary>
	string[] BuildTextureFormats()
	{
		uint texType = 0x6BDE20BA;
		var rows = new List<string> { "name,format" };
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == texType ) )
		{
			try
			{
				var t = TextureResource.Read( fs.Read( r ), r.ResMeta );
				if ( TextureFormats.FromRenderFormat( t.PixelFormat ) is { } f ) rows.Add( r.Name + "," + f.Name );
			}
			catch ( Exception ) { }
		}
		return rows.ToArray();
	}


	/// <summary>
	/// material_textures.csv: shader,slot,texture,material for every default-appearance material of every mesh in the
	/// game. A slot's colour space follows the textures materials really put in it (ShaderLift.TextureFormats.Decide).
	/// </summary>
	string[] BuildMaterialTextures()
	{
		const uint meshSetType = 0x49B156D4;
		var rows = new List<string>();
		foreach ( var r in fs.Res.Values.Where( r => r.ResType == meshSetType ) )
		{
			EbxPartition mesh;
			try { mesh = fs.ReadEbx( r.Name ); } catch ( Exception ) { continue; }
			if ( mesh?.Root is null ) continue;
			int count = mesh.Root.List( "Materials" ).Count;
			for ( int i = 0; i < count; i++ )
			{
				var m = materials.Resolve( mesh, i );
				if ( m.ShaderName is null ) continue;
				foreach ( var (parameter, texture) in m.AllTextures )
					rows.Add( m.ShaderName + ".shader," + parameter + "," + texture + "," + r.Name + "/" + i );
			}
		}
		return rows.ToArray();
	}
	// ---------------------------------------------------------------- the shader-database tables

	static readonly string[] Paths = { "ShaderRenderPath_Dx10", "ShaderRenderPath_Dx10Plus", "ShaderRenderPath_Dx10_1", "ShaderRenderPath_Dx11", "ShaderRenderPath_Dx11_1", "ShaderRenderPath_Dx12" };
	// .NET Framework's "R" for a float, which the offline harvester ran on: G7 if it reads back exactly, else G9
	static string Inv( float f )
	{
		var inv = CultureInfo.InvariantCulture;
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

	/// <summary>permutations.csv, externals.csv, textureconstants.csv, samplers.csv, for the shaders being lifted.</summary>
	Dictionary<string, string[]> BuildHarvest()
	{
		var perms = new List<string> { "shader,renderPath,permutation,blendMode,doubleSided,renderMode,instancing,skinning,tessellation,geomDeclHash,renderStateKey,psSigId,psBytecodeGuid,psSize,vsSigId,vsBytecodeGuid,vsSize,dbPath" };
		var ext = new List<string> { "shader,renderPath,psSigId,kind,name,type,defaultValue,required" };
		var tex = new List<string> { "shader,renderPath,psSigId,slot,name,textureType,nameHash,permutationCount" };
		var smp = new List<string> { "shader,renderPath,stage,psSigId,slot,filter,addressU,addressV,addressW,mipLODBias,maxAnisotropy,comparisonFunc,minLOD,maxLOD,state,permutationCount" };
		var dbName = lib.Databases.ToDictionary( d => d.Db, d => d.Name );
		string rp = Paths[3];
		// every shader, focused or not: the tables key on the shader's Name, which differs where leaves are shared
		foreach ( var entry in entries )
		{
			var merged = entry.Sols;
			string sh = Csv( entry.Name );
			var sigs = new Dictionary<string, int>(); var first = new List<(List<string>, List<string>, List<string>)>(); var count = new List<int>();
			for ( int i = 0; i < merged.Count; i++ )
			{
				var s = merged[i].Solution;
				var rr = Rows( s.PixelConstants );
				string sig = string.Join( ";", rr.Samplers ) + "|" + string.Join( ";", rr.Textures ) + "|" + string.Join( ";", rr.Externals );
				if ( !sigs.TryGetValue( sig, out int id ) ) { id = sigs[sig] = first.Count; first.Add( rr ); count.Add( 0 ); }
				count[id]++;
				perms.Add( $"{sh},{rp},{i},{s.BlendMode},{(s.DoubleSided ? 1 : 0)},{s.RenderMode},{s.InstancingMethod},{s.SkinningMethod},0,0x{s.GeometryDeclarationHash:x8},0x0000000000000000,{id},00000000-0000-0000-0000-000000000000,{s.Pixel?.Size ?? 0},0,00000000-0000-0000-0000-000000000000,{s.Vertex?.Size ?? 0},{Csv( dbName[merged[i].Db] )}" );
			}
			for ( int id = 0; id < first.Count; id++ )
			{
				foreach ( var x in first[id].Item1 ) smp.Add( $"{sh},{rp},ps,{id},{x.Replace( ",0", "," + "0" )},{count[id]}".Replace( ",,", "," ) );
				foreach ( var x in first[id].Item2 ) tex.Add( $"{sh},{rp},{id},{x},{count[id]}" );
				foreach ( var x in first[id].Item3 ) ext.Add( $"{sh},{rp},{id},{x}" );
			}
		}
		return new()
		{
			["permutations.csv"] = perms.ToArray(), ["externals.csv"] = ext.ToArray(),
			["textureconstants.csv"] = tex.ToArray(), ["samplers.csv"] = smp.ToArray(),
		};
	}
}
