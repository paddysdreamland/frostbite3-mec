using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.Base;

/// <summary>
/// A material on one of the mounted Frostbite game's own shaders, made by a mod maker (2026-12-22): which shader, optionally a game material
/// to start from, and the values to change - textures by the shader's parameter names (a game texture's asset name, or a texture of the
/// project by its path), values and switches. It is used as a material at <see cref="MaterialPath"/> (mount://&lt;ident&gt;/fbmat/&lt;its path&gt;.vmat),
/// anywhere a material goes: a renderer's slot, a mapped face. Only names, values and the maker's own textures are kept here; each player's
/// mount lifts the shader from their own install.
/// </summary>
[AssetType( Name = "Frostbite Material", Extension = "fbmat", Category = "Rendering" )]
public sealed class FrostbiteMaterial : GameResource
{
	/// <summary>The game's shader (its asset in the game's files, e.g. shaders/object/ss_object); empty: the shader of <see cref="From"/>.</summary>
	[Property, Editor( "frostbite_shader" )] public string Shader { get; set; }

	/// <summary>A game material to start from: a mount material (mount://&lt;ident&gt;/&lt;mesh&gt;/&lt;slot&gt;_&lt;name&gt;.vmat). Its values are taken first.</summary>
	[Property, ResourceType( "vmat" )] public string From { get; set; }

	/// <summary>Textures by the shader's parameter names: a game texture's asset name (as the mount lists it, without mount:// or .vtex), or a texture of the project by its path.</summary>
	[Property] public Dictionary<string, string> Textures { get; set; } = new();

	/// <summary>Values by the shader's parameter names (as many of x, y, z, w as the parameter has).</summary>
	[Property] public Dictionary<string, Vector4> Values { get; set; } = new();

	/// <summary>Switches by the shader's parameter names.</summary>
	[Property] public Dictionary<string, bool> Switches { get; set; } = new();

	/// <summary>Where it is a material: put this path wherever a material goes.</summary>
	[Property, ReadOnly, JsonIgnore] public string MaterialPath => GameMount.Mounted is GameMount host && !string.IsNullOrEmpty( ResourcePath ) ? FrostbiteMaterialFolder.PathOf( host, ResourcePath ) : "(the Frostbite mount is not mounted)";

	/// <summary>What the shader takes, once it is lifted on this machine: its texture slots (with the game's own default) and its values.</summary>
	[Property, ReadOnly, JsonIgnore, TextArea] public string ShaderParameters => Parameters();

	/// <summary>The game material it describes: <see cref="From"/>'s values, the chosen shader, then this one's values over them; null without a shader.</summary>
	public SectionMaterial Describe( GameMount host )
	{
		SectionMaterial start = null;
		if ( SectionMaterialLoader.Parse( From ) is { } f && host?.Frostbite?.ReadEbx( f.Mesh ) is { Root: not null } p ) start = host.Materials?.Resolve( p, f.Slot );
		string shader = string.IsNullOrWhiteSpace( Shader ) ? start?.ShaderName : Shader.Trim();
		if ( shader is null ) return null;
		var sm = new SectionMaterial { MaterialName = ResourceName, ShaderName = shader };
		if ( start is not null )
		{
			(sm.Diffuse, sm.Normal, sm.Rsm, sm.DiffuseColor) = (start.Diffuse, start.Normal, start.Rsm, start.DiffuseColor);
			sm.AllTextures.AddRange( start.AllTextures );
			foreach ( var (k, v) in start.Vectors ) sm.Vectors[k] = v;
			foreach ( var (k, v) in start.Bools ) sm.Bools[k] = v;
			foreach ( var (k, v) in start.Arrays ) sm.Arrays[k] = v;
		}
		foreach ( var (k, v) in Textures ?? new() )
		{
			if ( string.IsNullOrWhiteSpace( k ) || string.IsNullOrWhiteSpace( v ) ) continue;
			sm.AllTextures.RemoveAll( t => string.Equals( t.Parameter, k, StringComparison.OrdinalIgnoreCase ) ); sm.AllTextures.Add( (k.Trim(), v.Trim()) );
		}
		foreach ( var (k, v) in Values ?? new() ) if ( !string.IsNullOrWhiteSpace( k ) ) sm.Vectors[k.Trim()] = new[] { v.x, v.y, v.z, v.w };
		foreach ( var (k, v) in Switches ?? new() ) if ( !string.IsNullOrWhiteSpace( k ) ) sm.Bools[k.Trim()] = v;
		return sm;
	}

	string Parameters()
	{
		if ( GameMount.Mounted is not GameMount host || host.Frostbite is null ) return "(the Frostbite mount is not mounted)";
		var sm = Describe( host ); if ( sm is null ) return "Pick a shader, or a game material to start from.";
		var task = FrostbiteShaders.Get( sm.ShaderName ); if ( !task.IsCompleted ) return $"Lifting {sm.ShaderName} on this machine ...";
		var l = task.IsCompletedSuccessfully ? task.Result : null; if ( l?.Shader is null ) return $"{sm.ShaderName}: {l?.Error ?? "not lifted"}";
		static string Leaf( string s ) => s is null ? null : s[(s.LastIndexOf( '/' ) + 1)..];
		var lines = new List<string> { $"{sm.ShaderName}{(l.Pass is null ? "" : $" (drawn twice: its {l.PassKind} pass is not part of this material)")}", "Textures:" };
		lines.AddRange( l.Textures.Where( t => !t.Volume && t.Name != "g_lmsAlbedoTexture" ).Select( t => $"  {t.Name}{(t.Array ? " (a game texture array slice)" : "")}{(t.Asset is { } a ? $"  default {Leaf( a )}" : "")}" ) );
		lines.Add( "Values:" );
		lines.AddRange( l.Params.Where( p => !p.IsArray ).Select( p => $"  {p.Key}  {(p.IsBool ? "switch" : p.Type)}{(p.Default is { Length: > 0 } d ? $"  default {d}" : "")}" ) );
		return string.Join( "\n", lines );
	}

	/// <summary>The material at a path (the mount's): the real one if the shader is ready, else the checker under that name, swapped when it is.</summary>
	public Material Make( GameMount host, string path ) => host is null || Describe( host ) is not { } sm ? null : LiftedMaterials.Named( host, sm, path, $"fbmat_{ResourceName}" );

	protected override void PostLoad() => Changed();
	protected override void PostReload() => Changed();

	/// <summary>Edited (in the editor): the material it is takes the new values in place where its shader stayed the same, else a new one goes where the old was worn.</summary>
	void Changed()
	{
		if ( GameMount.Mounted is not GameMount host || host.Frostbite is null || string.IsNullOrEmpty( ResourcePath ) ) return;
		string path = FrostbiteMaterialFolder.PathOf( host, ResourcePath );
		if ( !FrostbiteMaterialFolder.Made.TryGetValue( path, out var weak ) || !weak.TryGetTarget( out var material ) ) return;
		if ( Describe( host ) is { } sm && LiftedMaterials.Refill( host, material, sm ) ) return;
		if ( Game.ActiveScene is { } scene ) LiftedMaterials.Replace( scene, path, () => { var m = Make( host, path ); if ( m is not null ) FrostbiteMaterialFolder.Made[path] = new( m ); return m; } );
	}
}

/// <summary>
/// mount://&lt;ident&gt;/fbmat: the Frostbite Materials of the project (and of what it uses) as materials. Nothing is listed here; a path below
/// it is resolved when asked for (mount://&lt;ident&gt;/fbmat/materials/wall.vmat = materials/wall.fbmat).
/// </summary>
public sealed class FrostbiteMaterialFolder : ResourceLoader<GameMount>
{
	public const string Folder = "fbmat";
	/// <summary>The materials made at each path, for the editor's changes.</summary>
	internal static readonly Dictionary<string, WeakReference<Material>> Made = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The mount path of a Frostbite Material (its resource path, .fbmat).</summary>
	public static string PathOf( GameMount host, string resourcePath )
	{
		string p = resourcePath.Replace( '\\', '/' ).TrimStart( '/' ); if ( p.EndsWith( ".fbmat", StringComparison.OrdinalIgnoreCase ) ) p = p[..^6];
		return $"mount://{host.Ident}/{Folder}/{p}.vmat";
	}

	protected override object Load() => null;

	protected override ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = ResourceType.None;
		if ( !name.EndsWith( ".vmat", StringComparison.OrdinalIgnoreCase ) ) return null;
		type = ResourceType.Material; return new FrostbiteMaterialLoader( name[..^5] + ".fbmat" );
	}
}

/// <summary>One Frostbite Material of the project as a material (FrostbiteMaterialFolder).</summary>
public sealed class FrostbiteMaterialLoader( string asset ) : ResourceLoader<GameMount>
{
	protected override object Load()
	{
		if ( ResourceLibrary.Get<FrostbiteMaterial>( asset ) is not { } fb ) { Log.Warning( $"Frostbite Material {asset}: not found" ); return Host?.Fallback; }
		var material = fb.Make( Host, Path ) ?? Host?.Fallback;
		if ( material is not null ) lock ( FrostbiteMaterialFolder.Made ) FrostbiteMaterialFolder.Made[Path] = new( material );
		return material;
	}
}
