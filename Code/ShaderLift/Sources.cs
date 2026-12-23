using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Frostbite3.ShaderLift;

/// <summary>
/// Everything the lifter reads, behind one door. The command-line tool reads files under
/// C:\FrostbitePort (Program.FileInputs); the Catalyst mount answers from the player's own install,
/// generating the same text in memory. Nothing in the lifting code touches a file system itself.
/// </summary>
public interface ILiftInputs
{
	/// <summary>
	/// The lines of one input, or null when there is none.
	/// "ps" / "vs": decompiled HLSL, name = Leaf__pN. "list": a side list (_manifest.csv, _companions.csv,
	/// _distortion.csv, _additive_emissive.txt, _lms_unbound.txt). "harvest": the shader-database tables
	/// (permutations.csv, externals.csv, textureconstants.csv, samplers.csv). "textures": texture_formats.csv,
	/// material_textures.csv. "dump": a shader's interface dump, name = Leaf. "include": a helper file
	/// inlined into every shader (Object.hlsl, Glass.hlsl). "extra": a hand-supplied decompile.
	/// </summary>
	string[] Lines( string kind, string name );

	/// <summary>Whether the project the shaders go into has this texture, for a DefaultFile path.</summary>
	bool AssetExists( string rel );

	void Log( string line );
}

public class Source
{
	public string Leaf, FrostbitePath, Mode, Permutation, File;
	public string[] Lines;
	public List<Stmt> Body;
	public Dictionary<string, string> Signature = new();   // v6 -> "uint:SV_IsFrontFace0"
	public int Outputs;

	/// <summary>
	/// Set on a second pass of a shader: "emissive" or "glass". Frostbite draws some materials
	/// twice, the G-buffer pass and a forward one, and the forward one carries content the first
	/// does not. It is lifted from the same shader under its own permutation and written beside it
	/// as &lt;name&gt;_pass.shader, which the loader draws over the same mesh slot.
	/// </summary>
	public string Companion;

	/// <summary>
	/// The render-mode-13 distortion pass of a water shader, merged into this one: Frostbite bends
	/// the finished image by the offset it writes, and here the shader does it itself, sampling the
	/// frame-buffer copy at the bent position behind its own surface. See Lifter.Distortion.
	/// </summary>
	public Source Distortion;

	/// <summary>A source loaded only to be merged into another, never written on its own.</summary>
	public bool IsPart;
}

public static class LiftContext
{
	public static ILiftInputs Inputs;

	/// <summary>Lift every shader in the manifest, not only the SS_Object family.</summary>
	public static bool All;

	/// <summary>
	/// The Catalyst mount's fog (off for the me_glass tool): shaders that blend fog themselves with Catalyst's own fog
	/// (mec/fog_common.slang, fed by CatalystFog_* scene attributes) instead of s&box's DoAtmospherics, as Catalyst's
	/// forward shaders do; opaque ones leave it to the mount's fog pass, as Catalyst's deferred ones do.
	/// </summary>
	public static bool CatalystFog;

	/// <summary>
	/// A shader that blends or cuts out does it under the engine's own feature, F_TRANSLUCENT or F_ALPHA_TEST, which the mount
	/// turns on in its material; off for the file tool, whose output stays as it was. Borealis decides which layer a material
	/// made at runtime draws in from that feature alone: with S_TRANSLUCENT fixed in the text, neither its BoolAttribute nor
	/// the material's attributes reach it, and glass drew as solid and hid what is behind it (measured 2026-12-15).
	/// </summary>
	public static bool EngineFeatures;

	/// <summary>
	/// The Catalyst mount's light map (off for the file tool): lit shaders read the indirect light the mount computes from the
	/// game's Enlighten data where the engine would read its flat ambient colour (mec/lightmap.slangh).
	/// </summary>
	public static bool Lightmap;

	/// <summary>
	/// The Catalyst mount builds every texture array itself and hands each over as a bindless index with its colour space
	/// (off for the file tool, whose loader knows five slots by name): every array slot has its own index and sRGB input, read
	/// from the texture the material really uses. A slot's textures do not agree: 27 of 44 backdrop RSM arrays are sRGB.
	/// </summary>
	public static bool RuntimeArrays;

	/// <summary>
	/// Glow as the game's own passes put it on the screen. Off for the file tool, whose output stays as it was.
	/// A deferred shader adds its glow to the light map's light in the fourth G-buffer target, before either has met the
	/// surface's colour; the lighting multiplies the sum by it. So an opaque surface's glow shows through its own diffuse
	/// colour: a building shader paints open windows 0.000795 and gives their rooms hundreds. A forward shader adds its glow
	/// to the finished light, as it is. And exposureMultipliers.w, which some glows blend towards, undoes the exposure, so
	/// a screen keeps its brightness day and night; that meaning is inferred from how it is used, not read anywhere.
	/// </summary>
	public static bool GlowAsDrawn;

	/// <summary>The lines of an input, or an empty array when there is none.</summary>
	public static string[] LinesOrEmpty( string kind, string name ) => Inputs.Lines( kind, name ) ?? Array.Empty<string>();

	static HashSet<string> s_lmsUnbound;
	static readonly Regex RxLmsSample = new( @"texture_g_lmsAlbedoTexture\.Sample\([^)]*\)\.([xyzw]+)", RegexOptions.Compiled );

	/// <summary>Forget everything read from the inputs, for a run against different ones.</summary>
	public static void Reset()
	{
		s_lmsUnbound = null;
		Lifter.ResetInputs();
		TextureFormats.Reset();
	}

	/// <summary>Forget only the side lists (_additive_emissive, _lms_unbound), when the inputs swap which shader a leaf names.</summary>
	public static void ResetLists()
	{
		s_lmsUnbound = null;
		Lifter.ResetInputs();
	}

	public static List<Source> LoadSources( string filter )
	{
		s_lmsUnbound ??= LinesOrEmpty( "list", "_lms_unbound.txt" ).Where( l => l.Trim().Length > 0 ).ToHashSet();
		var manifest = LinesOrEmpty( "list", "_manifest.csv" );
		var list = new List<Source>();
		foreach ( var raw in manifest.Skip( 1 ) )
		{
			var c = raw.Split( ',' ).Select( x => x.Trim( '"' ) ).ToArray();
			if ( c.Length < 7 ) continue;
			string leaf = c[1];
			if ( !All && !leaf.StartsWith( "SS_Object", StringComparison.Ordinal ) && leaf != "SS_GlassWall_Edge" ) continue;
			if ( filter != null && !Regex.IsMatch( leaf, filter ) ) continue;
			list.Add( new Source { Leaf = leaf, FrostbitePath = c[0], Mode = c[3], Permutation = c[2], File = "ps:" + Stem( c[6] ) } );
		}

		// Second passes. Same shader and leaf, so every harvest lookup, colour-space decision and
		// interface record is the base shader's own; only the permutation and the output differ.
		foreach ( var raw in LinesOrEmpty( "list", "_companions.csv" ).Skip( 1 ) )
		{
			var c = raw.Split( ',' ).Select( x => x.Trim() ).ToArray();
			if ( c.Length < 3 ) continue;
			var baseRow = list.FirstOrDefault( x => x.Leaf == c[0] && x.Companion == null );
			if ( baseRow == null ) continue;
			list.Add( new Source
			{
				Leaf = c[0], FrostbitePath = baseRow.FrostbitePath, Mode = "forward", Permutation = c[1],
				File = "ps:" + c[0] + "__p" + c[1], Companion = c[2],
			} );
		}

		// SP_GlassWall failed the decompiler's self-validation over one -1.#INF literal in its IBL
		// walk, so it never reached the manifest. The body is fine, and that line is cut anyway.
		// Only where the inputs have it: the mount's own decompiles have no such gap.
		if ( (filter == null || Regex.IsMatch( "SS_Object_Glass_SP_GlassWall", filter )) && Inputs.Lines( "extra", "SS_Object_Glass_SP_GlassWall__p7.hlsl" ) != null
			&& !list.Any( x => x.Leaf == "SS_Object_Glass_SP_GlassWall" ) )
			list.Add( new Source
			{
				Leaf = "SS_Object_Glass_SP_GlassWall",
				FrostbitePath = "Shaders/Object/GlassPermutations/SS_Object_Glass_SP_GlassWall",
				Mode = "forward", Permutation = "7",
				File = "extra:SS_Object_Glass_SP_GlassWall__p7.hlsl"
			} );

		// Distortion passes, parsed with everything else and attached to their base below.
		foreach ( var raw in LinesOrEmpty( "list", "_distortion.csv" ).Skip( 1 ) )
		{
			var c = raw.Split( ',' ).Select( x => x.Trim() ).ToArray();
			if ( c.Length < 2 ) continue;
			var baseRow = list.FirstOrDefault( x => x.Leaf == c[0] && x.Companion == null && !x.IsPart );
			if ( baseRow == null ) continue;
			list.Add( new Source
			{
				Leaf = c[0], FrostbitePath = baseRow.FrostbitePath, Mode = "distortion", Permutation = c[1],
				File = "ps:" + c[0] + "__p" + c[1], IsPart = true,
			} );
		}

		var rxSig = new Regex( @"^\s*(?:nointerpolation\s+)?(float[1-4]?|uint[1-4]?|int[1-4]?)\s+(v\d+)\s*:\s*(\w+)", RegexOptions.Compiled );
		foreach ( var s in list.ToList() )
		{
			int colon = s.File.IndexOf( ':' );
			s.Lines = Inputs.Lines( s.File.Substring( 0, colon ), s.File.Substring( colon + 1 ) );
			if ( s.Lines == null )
			{
				Inputs.Log( "NO SOURCE " + s.Leaf + " (" + s.File + ")" );
				list.Remove( s );
				continue;
			}

			// The display shaders split one material on this texture's alpha: opaque UI where it is
			// 1, glass where it is 0. It is a render target the game fills at runtime and nothing
			// here does, so it reads as empty, which leaves the whole display as the glass it is
			// between its UI. A default texture would read as a solid screen.
			if ( s_lmsUnbound.Contains( s.Leaf ) )
				for ( int i = 0; i < s.Lines.Length; i++ )
					s.Lines[i] = RxLmsSample.Replace( s.Lines[i], m => m.Groups[1].Length switch
					{
						1 => "0",
						int n => "float" + n + "(" + string.Join( ",", Enumerable.Repeat( "0", n ) ) + ")",
					} );

			if ( !s.Lines.Any( l => l.TrimStart().StartsWith( "void main(" ) ) )
			{
				Inputs.Log( "NO MAIN " + s.Leaf );
				list.Remove( s );
				continue;
			}
			int main = Array.FindIndex( s.Lines, l => l.TrimStart().StartsWith( "void main(" ) );
			int brace = Array.FindIndex( s.Lines, main, l => l.Trim() == "{" );
			int end = Array.FindLastIndex( s.Lines, l => l.Trim() == "}" );
			for ( int i = main; i < brace; i++ )
			{
				var m = rxSig.Match( s.Lines[i] );
				if ( m.Success ) s.Signature[m.Groups[2].Value] = m.Groups[1].Value + ":" + m.Groups[3].Value;
				if ( Regex.IsMatch( s.Lines[i], @"\bout \w+ o\d" ) ) s.Outputs++;   // 3Dmigoto: always float4; the mount writer sizes by mask
			}
			s.Body = Parser.Parse( s.Lines.Skip( brace + 1 ).Take( end - brace - 1 ).ToList() );
		}

		foreach ( var part in list.Where( x => x.IsPart ).ToList() )
		{
			var baseRow = list.FirstOrDefault( x => x.Leaf == part.Leaf && x.Companion == null && !x.IsPart );
			if ( baseRow != null ) baseRow.Distortion = part;
			list.Remove( part );
		}
		return list.OrderBy( x => x.Leaf ).ToList();
	}

	static string Stem( string file ) => file.EndsWith( ".hlsl", StringComparison.Ordinal ) ? file.Substring( 0, file.Length - 5 ) : file;

	// The port's helper functions (Frostbite_UnpackNormal, Frostbite_ShadeWithF0, Frostbite_ShadeGlass,
	// ...). They live with the tool, not in the project: every shader is written with them inlined, so a
	// single .shader can be copied into any project and compile on its own. A helper fix therefore means
	// regenerating, or `--flatten`-ing a re-included copy, never editing one file in Assets.
	public static readonly (string Inc, string File)[] Inlined =
	{
		("shaders/frostbite/object.hlsl", "Object.hlsl"), ("shaders/frostbite/glass.hlsl", "Glass.hlsl"),
		// the mount's fog (CatalystFog): its glue first, then the shared maths the glue includes
		("shaders/frostbite/catalyst_fog.hlsl", "CatalystFog.hlsl"), ("shaders/mec/fog_common.slang", "mec/fog_common.slang"),
		("shaders/mec/lightmap.slangh", "mec/lightmap.slangh"),
	};

	public static string Flatten( string text )
	{
		string nl = text.Contains( "\r\n" ) ? "\r\n" : "\n";
		foreach ( var (inc, file) in Inlined )
		{
			string needle = "#include \"" + inc + "\"";
			if ( !text.Contains( needle ) ) continue;
			var lines = Inputs.Lines( "include", file ) ?? throw new InvalidOperationException( "missing include " + file );
			text = text.Replace( needle, string.Join( nl, lines.Select( l => "\t" + l ) ) );
		}
		if ( CatalystFog && text.Contains( "CATALYST_FOG_MODE" ) )   // only the shaders that blend fog themselves
			text = text.Replace( "DoAtmospherics( m.WorldPosition, m.ScreenPosition.xy, color )", "CatalystFog_Apply( m.WorldPosition, color )" );
		return text;
	}
}
