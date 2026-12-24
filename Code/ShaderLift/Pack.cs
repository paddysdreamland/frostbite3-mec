using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Frostbite3.ShaderLift;

/// <summary>Where a pack keeps one value of one of its shaders: a row of four, where in it, how many, and what the shader itself says where a material names nothing.</summary>
public readonly record struct PackValue( int Row, int At, int Count, float[] Default );

/// <summary>One shader's place in a pack: its number, and the slots its own textures and values sit in, by the names the shader gives them.</summary>
public sealed class PackPlace
{
	public int Program;
	/// <summary>A texture's own name (Diffuse) to the pack's variable (g_tPackSrgb0).</summary>
	public readonly Dictionary<string, string> Textures = new();
	public readonly Dictionary<string, PackValue> Values = new();
	/// <summary>How many rows of values the shader uses.</summary>
	public int Rows;
}

/// <summary>
/// A lifted shader cut in two: the frame (s&amp;box's lighting, the light map and fog, the vertex half, the blend settings), the same text in many shaders,
/// and what is its own: textures, values and the game's math. Shaders with the same <see cref="Frame"/> can be compiled as one (<see cref="ShaderPack"/>).
/// </summary>
public sealed class PackPart
{
	public string Name;
	/// <summary>Everything a pack writes once: equal for all shaders in it.</summary>
	public string Frame;
	internal string Top, States, Ending, Body;
	internal bool Light;
	internal readonly List<(string Kind, string Type, string Name, string Text)> Own = new();

	static readonly Regex Comment = new( @"//[^\n]*" ), Space = new( @"\s+" );
	internal static string Flat( string s ) => Space.Replace( s, " " ).Trim();

	const string Start = "[shader( \"pixel\" )]";
	static readonly Regex Head = new( @"^\[shader\( ""pixel"" \)\] float4 MainPs\( PixelInput i \) : SV_Target0\s*\{" );
	static readonly Regex Final = new( @"(?<tools>if \( ToolsVis::WantsToolsVis\(\) \)\s*return ShadingModelStandard::Shade\( m \);\s*)?return (?<what>[^;]*);\s*\}\s*$" );
	static readonly Regex Annotated = new( @"\G(?<type>\w+)\s+(?<name>\w+)\s*<(?<set>[^<>]*)>\s*;" );
	static readonly Regex Call = new( @"\G(?<name>\w+)\s*\([^;{}]*?\)\s*;?[ \t]*(?=\n|$)" );
	static readonly Regex Function = new( @"\G(?<type>\w+)\s+(?<name>\w+)\s*\([^;{}]*\)\s*\{" );
	static readonly Regex Lit = new( @"\b(Shade|Frostbite_ShadeWithF0|Frostbite_ShadeGlass|ShadeGlass)\s*\(" );

	/// <summary>Cuts a shader up; null, and why, for one a pack can not take. It then compiles by itself, as it is.</summary>
	public static PackPart Read( string name, string text, out string why )
	{
		text = Comment.Replace( text.Replace( "\r", "" ), "" );
		var part = new PackPart { Name = name }; why = null;
		int main = text.IndexOf( Start, StringComparison.Ordinal ), end = text.LastIndexOf( "#endif", StringComparison.Ordinal );
		int own = Regex.Match( text, @"\n[ \t]*RenderState\( CullMode" ) is { Success: true } r ? r.Index : -1;
		if ( own < 0 || main < own || end < main ) { why = "another layout"; return null; }
		if ( Flat( text[end..] ) != "#endif" ) { why = "something after its end"; return null; }
		part.Top = text[..own];

		// what it declares
		string d = text[own..main]; var states = new StringBuilder(); int at = 0;
		while ( true )
		{
			while ( at < d.Length && char.IsWhiteSpace( d[at] ) ) at++;
			if ( at >= d.Length ) break;
			if ( Annotated.Match( d, at ) is { Success: true } a ) { part.Own.Add( ("input", a.Groups["type"].Value, a.Groups["name"].Value, a.Groups["set"].Value) ); at += a.Length; continue; }
			if ( Function.Match( d, at ) is { Success: true } f )
			{
				int depth = 1, to = at + f.Length; while ( to < d.Length && depth > 0 ) { if ( d[to] == '{' ) depth++; else if ( d[to] == '}' ) depth--; to++; }
				part.Own.Add( ("function", f.Groups["type"].Value, f.Groups["name"].Value, d[at..to]) ); at = to; continue;
			}
			if ( Call.Match( d, at ) is { Success: true } c )
			{
				switch ( c.Groups["name"].Value )
				{
					case "RenderState" or "BoolAttribute": states.Append( Flat( c.Value ) ).Append( '\n' ); break;
					case "CreateInputTexture2D" or "TextureAttribute": break;   // how a .vmat is made from pictures, and what a baked light map looks at: not for materials made in code
					default: why = "declares " + Flat( c.Value ); return null;
				}
				at += c.Length; continue;
			}
			why = "declares " + Flat( d.Substring( at, Math.Min( 70, d.Length - at ) ) ); return null;
		}
		part.States = states.ToString();

		// what it does
		string body = text[main..end];
		if ( Head.Match( body ) is not { Success: true } head ) { why = "another entry"; return null; }
		body = body[head.Length..];
		if ( Final.Match( body ) is not { Success: true } final ) { why = "another ending"; return null; }
		string what = Flat( final.Groups["what"].Value ), last; body = body[..final.Index];
		const string light = "CatalystLightmap_Begin( i.vLightmapUV, i.vNormalWs );", material = "Material m = Material::Init( i );";
		part.Light = body.Contains( light, StringComparison.Ordinal );
		if ( !Once( ref body, material ) || (part.Light && !Once( ref body, light )) ) { why = "another beginning"; return null; }

		if ( Arguments( what, "Frostbite_ShadeWithF0" ) is { Count: 2 } lit && lit[0] == "m" ) { part.Ending = "return Frostbite_ShadeWithF0( m, e.F0 );"; last = $"e.F0 = {lit[1]};"; }
		else if ( Arguments( what, "Frostbite_ShadeGlass" ) is { Count: 5 } glass && glass[0] == "m" ) { part.Ending = $"return Frostbite_ShadeGlass( m, e.F0, e.Coverage, e.Colour.rgb, {glass[4]} );"; last = $"e.F0 = {glass[1]}; e.Coverage = {glass[2]}; e.Colour.rgb = {glass[3]};"; }
		else if ( what == "CatalystFog_Apply( m.WorldPosition, ShadingModelStandard::Shade( m ) )" ) { part.Ending = $"return {what};"; last = ""; }
		else if ( Lit.IsMatch( what ) ) { why = "another ending: " + what; return null; }
		else if ( Arguments( what, "CatalystFog_Apply" ) is { Count: 2 } fog && fog[0] == "m.WorldPosition" ) { part.Ending = "return CatalystFog_Apply( m.WorldPosition, e.Colour );"; last = $"e.Colour = {fog[1]};"; }
		else { part.Ending = "return e.Colour;"; last = $"e.Colour = {what};"; }
		if ( final.Groups["tools"].Success ) part.Ending = "if ( ToolsVis::WantsToolsVis() ) return ShadingModelStandard::Shade( m );\n\t\t" + part.Ending;
		// the lighting is what a pack saves, so a shader that lights in the middle of its own code gains nothing in one; and the shared ending reads the input as it came
		if ( Lit.IsMatch( body ) ) { why = "lights in its own code"; return null; }
		if ( Regex.IsMatch( body, @"\bi\.\w+(\.\w+)?\s*[-+*/]?=[^=]" ) ) { why = "changes its input"; return null; }
		part.Body = Regex.Replace( body, @"\breturn ([^;]*);", "{ e.Colour = $1; return true; }" ) + "\n\t\t" + last;
		part.Frame = Flat( part.Top ) + "\n" + part.States + part.Light + "\n" + Flat( part.Ending );
		return part;
	}

	static bool Once( ref string text, string line )
	{
		int at = text.IndexOf( line, StringComparison.Ordinal ); if ( at < 0 || text.IndexOf( line, at + 1, StringComparison.Ordinal ) >= 0 ) return false;
		text = text.Remove( at, line.Length ); return true;
	}

	/// <summary>The arguments, when the whole expression is one call of that function; else null.</summary>
	static List<string> Arguments( string call, string function )
	{
		if ( !call.StartsWith( function + "(", StringComparison.Ordinal ) || call[^1] != ')' ) return null;
		var list = new List<string>(); int depth = 0, from = function.Length + 1;
		for ( int k = function.Length; k < call.Length; k++ )
		{
			char c = call[k];
			if ( c is '(' or '[' ) depth++;
			else if ( c is ')' or ']' ) { if ( --depth == 0 ) { if ( k != call.Length - 1 ) return null; list.Add( call[from..k].Trim() ); } }
			else if ( c == ',' && depth == 1 ) { list.Add( call[from..k].Trim() ); from = k + 1; }
		}
		return list;
	}
}

/// <summary>
/// Several of the game's shaders compiled as one. Nearly all of a compile is s&amp;box's lighting, the same text in every shader (the game's own math is a
/// median 41 lines of 910), so a pack writes that once, and each shader's math whole and unchanged beside it; a material says by a number which one it is.
/// Nothing is merged or averaged: each shader's pictures by itself and from its pack were compared, 2026-12-24, and are the same
/// but for a rounding in single pixels.
///
/// The shaders of a pack share their slots: a material is only ever one of them. That is not only tidy. s&amp;box takes 32 samplers and 64 bindings per
/// shader, and its GPU-driven form loads every value a shader declares for every pixel: with values of their own, 64 shaders in a pack cost 11 times
/// as much to draw; sharing them, nothing that could be measured.
/// </summary>
public sealed class ShaderPack
{
	/// <summary>The material's number of its shader in the pack.</summary>
	public const string Program = "g_flPackProgram";
	/// <summary>A row of four values.</summary>
	public static string Row( int row ) => "g_vPack" + row;

	public string Text;
	/// <summary>The places, in the order the shaders were given.</summary>
	public readonly List<PackPlace> Places = new();
	/// <summary>How many shaders there really are in it: some of the game's are the same under two names.</summary>
	public int Programs;
	public int Colour, Data, Rows;

	// Not after a dot (m.Normal is the material's, not the texture parameter Normal) and not a number's letters.
	static readonly Regex Word = new( @"(?<![.\w])[A-Za-z_]\w*" );
	static string Renamed( string text, Dictionary<string, string> to ) => Word.Replace( text, w => to.TryGetValue( w.Value, out var n ) ? n : w.Value );

	/// <summary>Writes shaders with the same frame as one.</summary>
	public static ShaderPack Make( IReadOnlyList<PackPart> parts )
	{
		var pack = new ShaderPack(); var samplers = new Dictionary<string, string>(); var engine = new Dictionary<string, (string Name, string Text)>(); var engineNames = new HashSet<string>();
		var functions = new Dictionary<string, string>(); var bodies = new Dictionary<string, int>(); var code = new StringBuilder(); var cases = new StringBuilder(); var legend = new StringBuilder();
		foreach ( var part in parts )
		{
			if ( part.Frame != parts[0].Frame ) throw new ArgumentException( $"{part.Name} has another frame than {parts[0].Name}" );
			var place = new PackPlace(); var to = new Dictionary<string, string>(); int colour = 0, data = 0; var values = new List<(string Type, string Name, int Count, float[] Default)>(); var helpers = new StringBuilder();
			foreach ( var (kind, type, name, set) in part.Own )
			{
				if ( kind == "function" ) continue;
				if ( type == "SamplerState" ) { var key = PackPart.Flat( set ); if ( !samplers.TryGetValue( key, out var same ) ) samplers[key] = same = "g_sPack" + samplers.Count; to[name] = same; continue; }
				if ( Regex.IsMatch( set, @"\b(Attribute|Source)\s*\(" ) )
				{
					// the engine's, or set for a whole scene: one of each, whoever reads it
					var key = type + PackPart.Flat( set ); if ( !engine.TryGetValue( key, out var known ) ) { string own = engineNames.Add( name ) ? name : $"{name}_{engine.Count}"; engineNames.Add( own ); engine[key] = known = (own, $"\t{type} {own} <{set}>;\n"); }
					to[name] = known.Name; continue;
				}
				if ( type == "Texture2D" )
				{
					bool srgb = Regex.IsMatch( set, @"SrgbRead\(\s*True\s*\)", RegexOptions.IgnoreCase ); if ( !srgb && !Regex.IsMatch( set, @"SrgbRead\(\s*False\s*\)", RegexOptions.IgnoreCase ) ) throw new ArgumentException( $"{part.Name}: {name} does not say how it is read" );
					// s&box takes a texture for the material's only by a name that starts with g_t: others drew black as soon as its GPU-driven form was ready
					string slot = srgb ? "g_tPackSrgb" + colour++ : "g_tPackLinear" + data++; to[name] = slot; place.Textures[name.StartsWith( "g_t" ) ? name[3..] : name] = slot; continue;
				}
				int count = type switch { "float" or "bool" => 1, "float2" => 2, "float3" => 3, "float4" => 4, _ => throw new ArgumentException( $"{part.Name}: {name} is a {type}" ) };
				values.Add( (type, name, count, Defaults( set, count )) );
			}
			var used = new List<int>();
			foreach ( var v in values.OrderByDescending( v => v.Count ) )
			{
				int row = used.FindIndex( u => u + v.Count <= 4 ); if ( row < 0 ) { row = used.Count; used.Add( 0 ); }
				string where = $"{Row( row )}.{"xyzw".Substring( used[row], v.Count )}"; to[v.Name] = v.Type == "bool" ? $"( {where} != 0 )" : where;
				place.Values[v.Name] = new( row, used[row], v.Count, v.Default ); used[row] += v.Count;
			}
			place.Rows = used.Count;
			// its helper functions, one of each kind
			foreach ( var (kind, type, name, text) in part.Own )
			{
				if ( kind != "function" ) continue;
				string body = Renamed( text, to ), key = PackPart.Flat( body ); if ( !functions.TryGetValue( key, out var known ) ) { functions[key] = known = $"{name}_{functions.Count}"; helpers.Append( '\t' ).Append( Renamed( body, new() { [name] = known } ) ).Append( '\n' ); }
				to[name] = known;
			}
			string math = Renamed( part.Body, to ).Trim(), plain = PackPart.Flat( math );
			if ( !bodies.TryGetValue( plain, out int program ) )
			{
				bodies[plain] = program = pack.Programs++;
				code.Append( $"\n\t// ---- {program}: {part.Name}\n" ).Append( helpers ).Append( $"\tbool Surface{program}( PixelInput i, inout Material m, inout PackEnd e )\n\t{{\n\t\t" ).Append( math ).Append( "\n\t\treturn false;\n\t}\n" );
				cases.Append( $"\t\t\tcase {program}: bDone = Surface{program}( i, m, e ); break;\n" );
			}
			legend.Append( $"// {program} {part.Name}\n" );
			place.Program = program; pack.Places.Add( place );
			pack.Colour = Math.Max( pack.Colour, colour ); pack.Data = Math.Max( pack.Data, data ); pack.Rows = Math.Max( pack.Rows, used.Count );
		}

		var first = parts[0]; var all = new StringBuilder( first.Top.Length + code.Length + 4096 );
		all.Append( legend ).Append( Regex.Replace( first.Top, @"\n\s*\n+", "\n" ) ).Append( "\n\t" ).Append( first.States.Trim().Replace( "\n", "\n\t" ) ).Append( '\n' );
		foreach ( var (set, name) in samplers ) all.Append( $"\tSamplerState {name} < {set} >;\n" );
		void Slots( string kind, int count, string read ) { for ( int k = 0; k < count; k++ ) all.Append( $"\tCreateInputTexture2D( Pack{kind}{k}, {kind}, 8, \"None\", \"_t\", \"Pack,1/,0/0\", Default( 0.5 ) );\n\tTexture2D g_tPack{kind}{k} < Channel( RGBA, Box( Pack{kind}{k} ), {kind} ); OutputFormat( BC7 ); SrgbRead( {read} ); >;\n" ); }
		Slots( "Srgb", pack.Colour, "True" ); Slots( "Linear", pack.Data, "False" );
		all.Append( $"\tfloat {Program} < UiGroup( \"Pack,0/,0/0\" ); Default( 0 ); >;\n" );
		for ( int k = 0; k < pack.Rows; k++ ) all.Append( $"\tfloat4 {Row( k )} < UiGroup( \"Pack,2/,0/0\" ); Default4( 0, 0, 0, 0 ); >;\n" );
		foreach ( var (_, text) in engine.Values ) all.Append( text );
		all.Append( "\tstruct PackEnd { float3 F0; float Coverage; float4 Colour; };\n" ).Append( code );
		all.Append( "\n\t[shader( \"pixel\" )] float4 MainPs( PixelInput i ) : SV_Target0\n\t{\n" );
		if ( first.Light ) all.Append( "\t\tCatalystLightmap_Begin( i.vLightmapUV, i.vNormalWs );\n" );
		all.Append( "\t\tMaterial m = Material::Init( i );\n\t\tPackEnd e; e.F0 = 0; e.Coverage = 0; e.Colour = 0;\n\t\tbool bDone = false;\n\t\tswitch ( (int)( " ).Append( Program ).Append( " + 0.5 ) )\n\t\t{\n" ).Append( cases );
		all.Append( "\t\t}\n\t\tif ( bDone ) return e.Colour;\n\t\t" ).Append( first.Ending ).Append( "\n\t}\n#endif\n" );
		pack.Text = all.ToString();
		return pack;
	}

	static float[] Defaults( string set, int count )
	{
		var given = Regex.Match( set, @"\bDefault\d?\s*\(([^)]*)\)" ) is { Success: true } d ? d.Groups[1].Value.Split( ',' ).Select( x => x.Trim().TrimEnd( 'f' ) ).Select( x => x is "true" or "True" ? 1f : x is "false" or "False" ? 0f : float.Parse( x, NumberStyles.Float, CultureInfo.InvariantCulture ) ).ToArray() : new[] { 0f };
		return Enumerable.Range( 0, count ).Select( k => k < given.Length ? given[k] : given.Length == 1 ? given[0] : 0f ).ToArray();
	}
}
