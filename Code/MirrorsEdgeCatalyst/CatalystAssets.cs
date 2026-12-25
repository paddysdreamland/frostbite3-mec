using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The install's assets for somebody who wants to look through them: the editor's Catalyst Assets window (Editor/AssetWindow.cs).
/// Everything is read on demand and held by whoever asked.
/// </summary>
public static partial class CatalystAssets
{
	static CatalystMount Host => Directory.Get( CatalystMount.MountIdent ) is CatalystMount { Frostbite: not null } mount ? mount : null;
	public static bool Ready => Host is not null;

	public static IReadOnlyList<string> Models => Of( "ObjectBlueprint" );
	public static IReadOnlyList<string> Sounds => Of( "SoundWaveAsset" );
	/// <summary>Outfits: Faith, the story's people, crowds, enemies.</summary>
	public static IReadOnlyList<string> Characters => Of( "PamCustomizeCharacterData" );
	public static IReadOnlyList<string> Textures => Host?.Frostbite.Res.Values.Where( r => r.ResType == CatalystMount.TextureResType ).Select( r => r.Name ).OrderBy( n => n ).ToList() ?? [];
	static IReadOnlyList<string> Of( string type ) => Host?.Frostbite.EbxRootType.Where( x => x.Value == type ).Select( x => x.Key ).OrderBy( n => n ).ToList() ?? (IReadOnlyList<string>)[];

	public static Model Model( string blueprint ) => Host?.LoadModel( blueprint );
	public static Texture Texture( string name ) => Host?.LoadTexture( name );
	public static SoundEvent Sound( string wave ) => Host is { } host ? SoundWaveLoader.Make( host, wave ) : null;
	/// <summary>Catalyst's own materials arrive a moment after a model; call this every frame for a scene of one's own.</summary>
	public static void Tick( Scene scene ) => LiftedMaterials.Tick( scene );

	/// <summary>The skinned meshes of an outfit, the one with the most joints first: the others can follow it.</summary>
	public static IReadOnlyList<string> Wears( string character ) => Host is { } host ? EnemyKind.Wears( host.Frostbite, character ).Select( p => p.Mesh ).OrderByDescending( m => Joints( host, m ) ).ToList() : [];
	/// <summary>Gives a part of an outfit the colours it has on this character.</summary>
	public static void Dress( ModelRenderer part, string character, string mesh ) { if ( Host is { } host && EnemyKind.Wears( host.Frostbite, character ).FirstOrDefault( p => p.Mesh == mesh ) is { Variation: not 0 } worn ) Variations.Apply( host, part, worn.Variation ); }
	static int Joints( CatalystMount host, string mesh ) { try { return host.Frostbite.Res.TryGetValue( mesh, out var res ) ? MeshSet.Read( host.Frostbite.Read( res ), res.ResMeta ).Lods[0].BoneIndices.Length : 0; } catch { return 0; } }

	/// <summary>A skinned mesh, which can play a clip if one is given.</summary>
	/// <param name="follows">whether it hangs on the bones of another one that plays something</param>
	public static Model Skinned( string mesh, Clip clip = null, bool follows = false ) => Host is { } host ? MeshSetModelLoader.Make( host, mesh, $"mount://{host.Ident}/viewer/{mesh}{(clip is not null ? "/" + clip.Name : follows ? "/follows" : "")}.vmdl", clip is null ? null : [clip.Motion], follows: follows ) : null;

	/// <summary>What there is to say about one, line by line.</summary>
	public static string Describe( string name )
	{
		if ( Host is not { } host ) return ""; var fs = host.Frostbite; var text = new List<string>();
		if ( fs.Res.TryGetValue( name, out var res ) && res.ResType == CatalystMount.TextureResType )
		{
			try { var t = TextureResource.Read( fs.Read( res ), res.ResMeta ); text.Add( $"{t.Type}, {t.Width} x {t.Height}{(t.Depth > 1 ? " x " + t.Depth : "")}, {(TextureFormats.FromRenderFormat( t.PixelFormat ) is { } f ? f.Name : "format " + t.PixelFormat)}" ); } catch ( Exception ex ) { text.Add( ex.Message ); }
		}
		if ( fs.EbxRootType.TryGetValue( name, out var type ) ) text.Add( type );
		if ( type == "ObjectBlueprint" ) try { if ( Blueprints.Resolve( fs, name ) is { } info ) text.Add( $"mesh {info.MeshName}" + (info.HavokAsset is null ? ", no collision" : info.IsFixed ? ", stands fixed" : $", {info.Mass:0.#} kg") ); } catch ( Exception ex ) { text.Add( ex.Message ); }
		return string.Join( "\n", text );
	}

	/// <summary>One animation, ready to be shown on one skeleton.</summary>
	public sealed class Clip
	{
		internal MotionClip Motion; public string Name => Motion.Name; public float Duration => Motion.Duration; public int Frames => Motion.Frames.Length; public float FrameRate => Motion.FrameRate; public float Speed => Motion.Speed;
		/// <summary>What its marks say happens while it plays (a foot coming down), seconds from its start.</summary>
		internal IReadOnlyList<ClipMoment> Moments = [];
		/// <summary>How far it turns the body in all, in degrees, to its left positive.</summary>
		public float Turns => Motion.Turn[^1] * 180 / MathF.PI;
		/// <summary>Where it has brought the body by then, from where it started.</summary>
		public Transform At( float seconds ) => new( MeshSetModelLoader.ToSbox( Motion.WayAt( seconds ) ) * MeshSetModelLoader.MetresToUnits, Rotation.FromYaw( Motion.TurnAt( seconds ) * 180 / MathF.PI ) );
		/// <summary>Where its Connect bone is then, in the model: what a habitat's timeline puts on its locator. Null unless read anchored.</summary>
		public Transform? Anchor( float seconds ) => Motion.AnchorAt( seconds ) is { } m ? CatalystLevel.ToTransform( m ).WithScale( 1 ) : null;
	}

	/// <summary>The city's animations. Holds the package they are in, 295 MB, until it is let go.</summary>
	public sealed class Animations
	{
		readonly AntPackage package; readonly CatalystMount host;
		/// <summary>By name, with the way each is packed: some lie in other packages.</summary>
		public readonly IReadOnlyList<(string Name, string Kind)> Names;

		/// <param name="level">a sub-level whose own package is looked in first (the lair's habitat clips are in it, not in the city's)</param>
		internal Animations( CatalystMount host, string level = null )
		{
			this.host = host; package = new AntPackage( host.Frostbite.Read( host.Frostbite.Res["animations/antanimations/levels/sp/sp_maincity/sp_maincity_win32_antstate"] ) );
			if ( level is not null && host.Frostbite.Res.TryGetValue( $"animations/antanimations/{level.ToLowerInvariant()}_win32_antstate", out var own ) ) package = new AntPackage( host.Frostbite.Read( own ) ) { Next = package };
			Names = package.Names( "ClipControllerAsset" ).OrderBy( n => n ).Select( n => (n, Kind( n )) ).ToList();
		}

		string Kind( string name )
		{
			try { return package.Find( package.Find( "ClipControllerAsset", name ).Guids( "Anims" ).FirstOrDefault() ) is { Valid: true } a ? a.TypeName.Replace( "AnimationAsset", "" ) : "elsewhere"; } catch { return "?"; }
		}

		Dictionary<string, List<ClipCut>> cuts;
		/// <summary>The parts of it the game plays, if it does not play it whole: sequence, first and last second, speed, and whether over and over.</summary>
		public IReadOnlyList<(string Sequence, float From, float To, float Scale, bool Loops)> Parts( string name, float frameRate ) =>
			(cuts ??= AntSequences.Read( package )).TryGetValue( name, out var all ) ? all.Select( c => (c.Sequence, c.From / frameRate, c.To / frameRate, c.Scale, c.Loops) ).ToList() : [];

		static string RigOf( string s ) => s.Contains( "enemy" ) ? "Enemy" : s.Contains( "female" ) ? "Female" : s.Contains( "male" ) ? "Male" : s.Contains( "drone" ) ? "DroneSecurity" : s.Contains( "pigeon" ) ? "Pigeon" : s.Contains( "kumabear" ) ? "KumaBear" : s.Contains( "propscommon" ) ? "PropsCommon" : s.Contains( "baton" ) ? "Baton" : "Faith";

		/// <summary>The face of a clip an AntRef names (a spoken line's lip sync): how hard each muscle pulls, frame by frame. Null if it has none.</summary>
		public FaceTake FaceOf( Guid asset, string mesh )
		{
			if ( Skeleton( host, mesh ) is not { } skeleton || package.Export( asset ) is not { Valid: true } controller ) return null;
			try { return FaceTake.Of( AntClip.Read( package, controller, RigOf( skeleton.Name[(skeleton.Name.LastIndexOf( '/' ) + 1)..].ToLowerInvariant() ) ) ); } catch { return null; }
		}

		/// <summary>How AiNpcs look at things (<see cref="NpcLooks"/>).</summary>
		public NpcLooks Looks() => NpcLooks.Read( package );

		/// <summary>The idle an AiNpc stands in, by the game states its customization writes (<see cref="NpcIdles"/>); null if there is none.</summary>
		public NpcIdles.Idle IdleOf( string customization )
		{
			var states = new Dictionary<string, int>();
			foreach ( var w in host.Frostbite.ReadEbx( customization )?.Objects.Where( o => o?.Type == "WriteEnumerationGameState" ) ?? [] )
				if ( (w["GameState"] as EbxObject)?["AssetGuid"] is Guid g && NameOf( g ) is { } state ) states[state] = Convert.ToInt32( w["Value"] ?? 0 );
			return NpcIdles.For( package, states );
		}

		/// <summary>An idle as a clip that loops: the clip itself, or its still poses held and blended with the additive over them (<see cref="MotionClip.Postures"/>), turned to look ahead.</summary>
		public Clip Stands( NpcIdles.Idle idle, string mesh, IEnumerable<string> outfit = null )
		{
			if ( idle.Clip is { } clip ) return Read( clip, mesh, outfit, aligned: true );
			if ( Skeleton( host, mesh ) is not { } skeleton ) return null; string rig = RigOf( skeleton.Name[(skeleton.Name.LastIndexOf( '/' ) + 1)..].ToLowerInvariant() );
			var poses = MotionClip.Read( package, idle.Poses, rig, skeleton ); var additive = idle.Additive is null ? null : MotionClip.Read( package, idle.Additive, rig, skeleton );
			if ( MotionClip.Postures( idle.Poses + "_Idle", poses, additive, idle.HoldMin, idle.HoldMax, idle.Blend, Random.Shared ) is not { } motion ) return null;
			motion.Align( skeleton );
			var faces = host.Faces; motion.Wear( faces.For( [mesh, .. outfit ?? []] )?.On( skeleton ), faces["Face_Idle"] );
			return new Clip { Motion = motion };
		}

		/// <summary>The name of a clip controller an EBX AntRef names (its asset guid, through the package's exports).</summary>
		public string NameOf( Guid asset ) => package.Export( asset ) is { Valid: true } a ? a.String( "__name" ) : package.Find( asset ) is { Valid: true } b ? b.String( "__name" ) : null;

		/// <summary>Null when it cannot be read.</summary>
		/// <param name="anchored">keep where its Connect bone is, for a timeline that places the body by it</param>
		/// <param name="aligned">turned so that the body looks ahead at its start, for one that stands where its entity is (an NPC's idle)</param>
		public Clip Read( string name, string mesh, IEnumerable<string> outfit = null, bool anchored = false, bool aligned = false )
		{
			if ( Skeleton( host, mesh ) is not { } skeleton ) return null;
			string s = skeleton.Name[(skeleton.Name.LastIndexOf( '/' ) + 1)..].ToLowerInvariant();
			// the number of a joint's channel is the same on every rig; what differs is which of them a rig has
			string rig = RigOf( s );
			if ( MotionClip.Read( package, name, rig, skeleton, anchored ) is not { } motion ) return null;
			if ( aligned ) motion.Align( skeleton );
			// its own expressions if it has any, as the face clips and those who speak do; a calm living face if not
			var faces = host.Faces; motion.Wear( faces.For( [mesh, .. outfit ?? []] )?.On( skeleton ), motion.Face ?? faces["Face_Idle"] );
			return new Clip { Motion = motion, Moments = AntSequences.Marked( package, package.Find( "ClipControllerAsset", name ) ).ToList() };
		}
	}
	public static Animations OpenAnimations( string level = null ) => Host is { } host ? new( host, level ) : null;

	static Skeleton Skeleton( CatalystMount host, string mesh )
	{
		var fs = host.Frostbite; if ( !fs.Res.TryGetValue( mesh, out var res ) ) return null;
		var lod = MeshSet.Read( fs.Read( res ), res.ResMeta ).Lods[0]; return lod.Type != MeshType.Skinned ? null : host.Skeletons.Of( lod, mesh, lod.ChunkId == Guid.Empty ? lod.InlineData : fs.Read( fs.Chunks[lod.ChunkId] ) );
	}
	public static string SkeletonOf( string mesh ) => Host is { } host ? Skeleton( host, mesh )?.Name : null;
}
