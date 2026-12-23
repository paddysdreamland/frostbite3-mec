using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;
using SysMatrix = System.Numerics.Matrix4x4;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The lair characters of one sub-level (AiNpc: Noah, Rebecca, Plastic ...): its logic runs (<see cref="LogicGraph"/>), whom it spawns is
/// put together from the spawn template's outfit with the clips its habitat's timelines name (from the sub-level's own animation package
/// first, then the city's), and stands and moves as the latest of those timelines has it: its Connect bone on the timeline's locator,
/// playing the clip of that moment (trims, speed, looping as the keyframe says); the clips walk the body away from that bone. Ours: no
/// blending between two activities beyond s&amp;box's own sequence blending. One whom no habitat names a clip for (the lair's runners,
/// whose timelines only send look-at, glance and brow signals into their animation tree) stands where it was spawned in the idle its
/// animation tree starts in (<see cref="NpcIdles"/>); whom nothing gives a clip to play is not shown, rather than in its bind pose
/// (ours). It says the lines of its timelines' voice tracks and of the conversations it is the speaker of, with the face clip of each
/// line laid over its face, and looks where its game states say (<c>CatalystHabitats.Looks.cs</c>). Not yet: what a character holds.
/// </summary>
[Alias( "Catalyst.CatalystHabitats" )]
public sealed partial class CatalystHabitats : Component
{
	const float Metre = MeshSetModelLoader.MetresToUnits;
	internal LogicGraph Graph; internal CatalystMount Mount; internal string Level;
	/// <summary>
	/// A work spot of the city (a construction prefab) rather than a sub-level: whom it shows is dressed from this crowd's looks
	/// (CrowdVariationSettings) and plays one of the spot's own loops. Ours: in the game the spot takes over a crowd citizen and code picks the
	/// loop; neither is in the data.
	/// </summary>
	internal string Dress;
	internal const string Workers = "levels/sp/sp_maincity/crowds/construction_worker/cnstrworkervariationsettings";
	/// <summary>Where the work spots' clips are: only in the package of the Benefactor mission (the city's has their controllers alone). Ours: read from there in free roam.</summary>
	internal const string WorkersAnimations = "levels/sp/sp_maincity/benefactor";
	/// <summary>Writes what the logic of the sub-levels and work spots does to the console: spawns, timelines, triggers entered, lines said.</summary>
	[ConVar( "mec_logic_log", Help = "Print what the lair/habitat logic does (timelines, triggers, voices)" )] public static bool LogLogic { get; set; }

	sealed class Person
	{
		public LogicGraph.Node Spawner; public HashSet<LogicGraph.Node> Proxies; public GameObject Root; public SkinnedModelRenderer Body;
		public readonly Dictionary<string, CatalystAssets.Clip> Clips = new(); public readonly Dictionary<Guid, string> Names = new(); public string Playing, Idle; public bool Building;
		/// <summary>Game states of its animation tree: as written (customization, logic) and as the playing timelines set them now.</summary>
		public readonly Dictionary<Guid, object> Written = new(); public readonly Dictionary<Guid, int> Now = new();
		public Frostbite3.Formats.Skeleton Skeleton; public FacePoses Face; public FacePoses.Fitted Fit; public Gaze Gaze;
		/// <summary>The face clips of the lines it may say, what it says now and since when, and how far each playing timeline had come (for its lines).</summary>
		public readonly Dictionary<Guid, FaceTake> Faces = new(); public (FaceTake Take, float Since)? Talking; public FrostbiteOneShots.Shot Mouth; public readonly Dictionary<LogicGraph.Node, float> Heard = new(), Played = new();
		public int? State( Guid id ) => Now.TryGetValue( id, out var v ) ? v : Written.TryGetValue( id, out var w ) && w is int i ? i : null;
		/// <summary>What it is made of, for making the body again with more clips: the meshes, the template, the clips asked for and tried, whether it is being made.</summary>
		public List<string> Meshes; public string Template; public int Version; public readonly HashSet<Guid> Missing = new(), Tried = new(); public bool Loading;
		/// <summary>For the marks of its clips: which clip and how far it was last frame, where its hips were and how fast they go (metres a second).</summary>
		public (string Clip, float At) Marked; public Vector3? Walked; public float Pace;
		/// <summary>Its voice Index (which take of a voice-over event's lines it says).</summary>
		public int Voice;
	}
	readonly List<Person> people = new(); readonly Dictionary<LogicGraph.Node, Activity> activities = new();
	/// <summary>The animation packages, the sub-level's own in front of the city's (295 MB): opened once for all who are built together, let go when the last is done.</summary>
	Task<CatalystAssets.Animations> opening; int building; readonly object reading = new();
	/// <summary>What was written for whom before they were spawned.</summary>
	readonly List<(LogicGraph.Node Whom, Guid State, object Value)> early = new();

	protected override void OnStart()
	{
		if ( Graph is null ) return;
		// a spawned creature is played on through the prefab placement it is spawned in (Kuma in pf_kumabear)
		Graph.Spawned = n => { var p = new Person { Spawner = n, Proxies = (n.Type == "BlueprintSpawnReferenceObjectData" && n.In.Ref is { } placed ? [placed] : Graph.Proxies( n )).ToHashSet() }; people.Add( p ); foreach ( var w in early.Where( w => w.Whom == n || p.Proxies.Contains( w.Whom ) ).ToList() ) { p.Written[w.State] = w.Value; early.Remove( w ); } };
		Graph.Wrote = ( whom, o, v ) => { if ( (o["GameState"] as EbxObject)?["AssetGuid"] is not Guid id ) return; var p = people.FirstOrDefault( p => p.Spawner == whom || p.Proxies.Contains( whom ) ); if ( p is null ) early.Add( (whom, id, v) ); else p.Written[id] = v; };
		Graph.Says = Say; Graph.Sounded = Sounded; Graph.Voiced = Voiced; Graph.Whereabouts = Whereabouts;
		Graph.Heard = s => { if ( LogLogic ) Log.Info( $"Catalyst logic {Level ?? GameObject.Name}: {s}" ); };
		if ( Scene.GetAllComponents<CatalystLevel>().FirstOrDefault() is { } level ) Graph.TimeOfDay = () => level.Clock >= 0 ? level.Clock : 43200;   // day and night: where the lair runners sleep
		Graph.Start();
		if ( Dress is not null )
		{
			// a work spot: one of its own loops, at random, with whom it plays on (see Dress)
			var loops = Graph.Nodes.Where( n => n.Type == "TimelineEntityData" && n.Data.Get<bool>( "Looping" ) && ActivityOf( n ).Characters.Any( c => c.Clips.Length > 0 ) ).ToList();
			if ( loops.Count > 0 )
			{
				var loop = loops[Random.Shared.Next( loops.Count )];
				foreach ( var c in ActivityOf( loop ).Characters.Where( c => c.Clips.Length > 0 ) ) if ( !people.Any( p => p.Spawner == c.Character ) ) people.Add( new Person { Spawner = c.Character, Proxies = [c.Character] } );
				Graph.Receive( loop, LogicGraph.Play );
			}
		}
	}

	Activity ActivityOf( LogicGraph.Node timeline ) { if ( !activities.TryGetValue( timeline, out var a ) ) activities[timeline] = a = Activity.Read( Graph, timeline ); return a; }

	protected override void OnUpdate()
	{
		if ( Graph is null ) return; float dt = Time.Delta; if ( dt <= 0 ) return;
		var pc = Scene.GetAllComponents<PlayerController>().FirstOrDefault(); static SysVec3 Fb( Vector3 v ) => new( v.y, v.z, v.x );
		// the player as the triggers see it: 15 cm above the feet (ours; boxes that end at the floor, Plastic's, missed feet that rest a hair below it)
		var player = pc?.WorldPosition is { } p ? Fb( p + Vector3.Up * 0.15f * Metre ) / Metre : (SysVec3?)null; var eye = pc is null ? (SysVec3?)null : Fb( pc.EyePosition ) / Metre; var view = pc is null ? (SysVec3?)null : Fb( pc.EyeAngles.Forward );
		Graph.Tick( dt, player, eye, view );
		foreach ( var person in people.ToList() )
		{
			if ( person.Root is null && !person.Building ) { person.Building = true; _ = Built( person ); continue; }
			if ( person.Body.IsValid() ) { Drive( person ); BodyMarks( person ); }
		}
		Holds();
	}

	/// <summary>Builds it once; a failure is said once and the person is left out, not tried every frame.</summary>
	async Task Built( Person person )
	{
		building++;
		try { await Build( person ); }
		catch ( Exception e ) { Log.Warning( $"Catalyst lair: {person.Spawner.In.Name}: {e.Message}" ); }
		finally { if ( --building == 0 ) opening = null; }
	}

	/// <summary>The body: the outfit of its spawn template, with every clip its habitat's timelines give it. Clips are read on another
	/// thread; models are made on the main one (s&amp;box loads their materials there), one body part a frame.</summary>
	async Task Build( Person person )
	{
		var fs = Mount.Frostbite; string template = Named( person.Spawner.Data["Template"] ), outfit = null; List<string> meshes;
		if ( Dress is not null ) { template = Dress; meshes = CrowdLooks.Dress( fs, Dress, person.Spawner.In.Name.Contains( "female", StringComparison.OrdinalIgnoreCase ), Random.Shared ); }
		else if ( template is not null && fs.ReadEbx( template ) is { Root: { } t } )
		{
			outfit = Named( t["CustomizeCharacterData"] ); if ( outfit is null ) return;
			// its voice: one of the template's VoiceOverIndexStart..Stop (which one is the game's code; ours: at random)
			int lo = Convert.ToInt32( t["VoiceOverIndexStart"] ?? 0 ), hi = Math.Max( lo, Convert.ToInt32( t["VoiceOverIndexStop"] ?? 0 ) ); person.Voice = Random.Shared.Next( lo, hi + 1 );
			meshes = EnemyKind.Wears( fs, outfit ).Select( w => w.Mesh ).ToList();
		}
		else
		{
			// a spawned creature (Kuma): what the visuals of its spawn's customization wear
			template = Named( person.Spawner.Data["Blueprint"] ); if ( template is null ) return; var part = person.Spawner.In.Part;
			meshes = person.Spawner.Data.List( "ExtraSpawnData" ).Select( part.Resolve ).Where( d => d?.Type == "CustomizationSpawnData" ).SelectMany( d => d.List( "VisualGroups" ).OfType<EbxObject>() )
				.SelectMany( v => v.List( "Visual" ) ).Select( Named ).Where( u => u is not null ).Select( u => fs.ReadEbx( u ) is { } unlock ? EnemyKind.Garment( fs, unlock ) : null ).Where( g => g is not null ).Select( g => g.Value.Mesh ).Distinct().ToList();
		}
		if ( meshes.Count == 0 ) return; person.Template = template;
		int whole = meshes.FindIndex( m => m.Contains( "fullbody", StringComparison.OrdinalIgnoreCase ) ); if ( whole > 0 ) (meshes[0], meshes[whole]) = (meshes[whole], meshes[0]); person.Meshes = meshes;
		// the clips: those of every timeline that has a track for one of its proxies
		var wanted = Graph.Nodes.Where( n => n.Type == "TimelineEntityData" && n.In.Name.Contains( "habitat", StringComparison.OrdinalIgnoreCase ) ).Select( ActivityOf )
			.Concat( Graph.Playing.Keys.Select( ActivityOf ) ).SelectMany( a => a.Characters ).Where( c => person.Proxies.Contains( c.Character ) ).SelectMany( c => c.Clips ).Select( c => c.Controller ).Distinct().ToList();
		var animations = await (opening ??= Background.Run( () => CatalystAssets.OpenAnimations( Level ) )); if ( animations is null ) return;
		string skeleton = null; FacePoses face = null; var look = looks;
		// cloth: a mesh of the outfit that a ClothObjectBlueprint beside it simulates (the blueprint is the mesh's name without "_mesh"): its own part
		var cloths = meshes.Select( m => m.EndsWith( "_mesh", StringComparison.OrdinalIgnoreCase ) && fs.EbxRootType.GetValueOrDefault( m[..^5] ) == "ClothObjectBlueprint" ? m[..^5] : null ).ToList();
		var bindings = new Dictionary<string, (int[] Bones, float[] Weights)[]>();
		// the lines it may say, for their face clips: in the timelines of the prefabs its proxies are in, and in conversations it is the speaker of
		var theirs = Graph.Nodes.Where( n => n.Type == "TimelineEntityData" && person.Proxies.Any( p => p.In == n.In ) ).ToList(); var known = activities.ToDictionary( kv => kv.Key, kv => kv.Value );
		var spoken = Graph.Faces().Where( f => f.Speaker == person.Spawner || person.Proxies.Contains( f.Speaker ) ).Select( f => f.Face ).ToList();
		var acts = new List<(LogicGraph.Node, Activity)>(); var takes = new Dictionary<Guid, FaceTake>();
		var read = await Background.Run( () =>
		{
			var clips = new List<CatalystAssets.Clip>(); skeleton = CatalystAssets.SkeletonOf( meshes[0] );
			lock ( reading ) { look ??= animations.Looks(); face = Mount.Faces.For( [.. meshes] ); }
			// what holds each cloth to the body: the body's own skinning where its fixed points lie
			var bones = Mount.Skeletons.All.FirstOrDefault( s => s.Name == skeleton );
			for ( int i = 0; i < meshes.Count && bones is not null; i++ ) if ( cloths[i] is { } blueprint ) try { if ( ClothData.Read( fs, blueprint ) is { } c ) bindings[blueprint] = ClothAnchors.Bind( fs, c, meshes.Where( ( _, j ) => cloths[j] is null ), bones ); } catch ( Exception e ) { Log.Warning( $"Catalyst lair: {blueprint}: {e.Message}" ); }
			foreach ( var tl in theirs ) acts.Add( (tl, known.TryGetValue( tl, out var a ) ? a : Activity.Read( Graph, tl )) );
			var faces = acts.SelectMany( x => x.Item2.Characters ).Where( c => person.Proxies.Contains( c.Character ) ).SelectMany( c => c.Lines ).Select( l => l.Face ).Concat( spoken ).Where( g => g != Guid.Empty ).Distinct();
			lock ( reading ) foreach ( var g in faces ) if ( animations.FaceOf( g, meshes[0] ) is { } take ) takes[g] = take;
			lock ( reading ) foreach ( var id in wanted ) if ( animations.NameOf( id ) is { } name ) { lock ( person.Names ) person.Names[id] = name; if ( animations.Read( name, meshes[0], meshes.Skip( 1 ), anchored: true ) is { } clip ) clips.Add( clip ); }
			// its NPC idle (Frostbite/NpcIdles.cs): what one that no habitat names a clip for stands in where it was spawned (the lair's runners), and
			// what anybody falls back on where it is when no timeline gives it a clip, rather than going on with the last clip on a body nobody moves
			lock ( reading ) if ( outfit is not null && animations.IdleOf( outfit ) is { } idle && animations.Stands( idle, meshes[0], meshes.Skip( 1 ) ) is { } stands && clips.All( c => c.Name != stands.Name ) ) { clips.Add( stands ); person.Idle = stands.Name; }
			return clips;
		} );
		await GameTask.MainThread();
		if ( !this.IsValid() || read.Count == 0 ) return;   // nothing to play: not shown (see above)
		foreach ( var c in read ) person.Clips[c.Name] = c;
		looks ??= look; person.Face = face; foreach ( var (tl, a) in acts ) activities.TryAdd( tl, a ); foreach ( var (g, take) in takes ) person.Faces[g] = take;
		// the game states its customization writes (who it is: NPC_Character_Gamestate), unless the logic has written them already
		foreach ( var w in (outfit is null ? null : fs.ReadEbx( outfit ))?.Objects.Where( o => o?.Type is "WriteEnumerationGameState" or "WriteBoolGameState" ) ?? [] )
			if ( (w["GameState"] as EbxObject)?["AssetGuid"] is Guid id ) person.Written.TryAdd( id, w.Type == "WriteBoolGameState" ? w["Value"] is true : Convert.ToInt32( w["Value"] ?? 0 ) );
		var body = Mount.Skeletons.All.FirstOrDefault( s => s.Name == skeleton ); person.Skeleton = body; person.Fit = body is null ? null : face?.On( body );
		var root = new GameObject( GameObject, true, template[(template.LastIndexOf( '/' ) + 1)..] ) { NetworkMode = NetworkMode.Never }; root.WorldTransform = CatalystLevel.ToTransform( Graph.Where( person.Spawner ) ).WithScale( 1 );
		SkinnedModelRenderer first = null;
		for ( int i = 0; i < meshes.Count; i++ )
		{
			if ( cloths[i] is not null && bindings.ContainsKey( cloths[i] ) ) continue;   // made below, on the body
			if ( i > 0 ) { await GameTask.Yield(); await GameTask.MainThread(); }
			if ( !this.IsValid() || !root.IsValid() ) return;
			// every part on the body's skeleton: one character has one
			var model = i == 0 ? MeshSetModelLoader.Make( Mount, meshes[i], $"habitat/{template}/{i}", read.Select( c => c.Motion ).ToList(), on: body ) : MeshSetModelLoader.Make( Mount, meshes[i], $"habitat/{template}/{i}", follows: true, on: body );
			if ( model is null || model.IsError ) continue;
			var r = new GameObject( root, true, i == 0 ? "body" : "body" + i ) { NetworkMode = NetworkMode.Never }.AddComponent<SkinnedModelRenderer>(); r.UseAnimGraph = false; r.Model = model; LiftedMaterials.Settle( Mount, r );
			if ( first is null ) first = r; else r.BoneMergeTarget = first;
		}
		if ( first is null ) { root.Destroy(); return; }
		// the cloth, on the body: a part of its own that the solver moves
		for ( int i = 0; i < meshes.Count; i++ )
		{
			if ( cloths[i] is not { } blueprint || !bindings.TryGetValue( blueprint, out var binding ) ) continue;
			if ( ClothModel.Of( Mount.LoadModel( blueprint ) ) is not { } cloth ) { Log.Warning( $"Catalyst lair: {blueprint} has no cloth to move" ); continue; }
			var go = new GameObject( root, true, "cloth" ) { NetworkMode = NetworkMode.Never };
			var moves = go.AddComponent<FrostbiteCharacterCloth>( false ); (moves.Cloth, moves.Body, moves.Skeleton, moves.Mount, moves.Binding) = (cloth, first, body, Mount, binding); moves.Enabled = true;
		}
		first.Sequence.Blending = true; person.Root = root; person.Body = first; person.Building = false; person.Gaze = Gaze.For( person, looks ); await Props( person );
		if ( read.Count > 0 ) first.Sequence.Name = read[0].Name;
	}

	/// <summary>
	/// The clips an activity asks for that the body has not got: read on another thread, then the body's first part made again with all
	/// it has (the other parts hang on its bones and stay). Until then it stands in its idle.
	/// </summary>
	async Task More( Person person )
	{
		building++;
		try
		{
			var animations = await (opening ??= Background.Run( () => CatalystAssets.OpenAnimations( Level ) )); if ( animations is null || person.Meshes is not { Count: > 0 } meshes ) return;
			var ids = person.Missing.ToList(); person.Missing.Clear();
			var got = await Background.Run( () =>
			{
				var list = new List<CatalystAssets.Clip>();
				lock ( reading ) foreach ( var id in ids ) if ( animations.NameOf( id ) is { } name ) { lock ( person.Names ) person.Names[id] = name; if ( animations.Read( name, meshes[0], meshes.Skip( 1 ), anchored: true ) is { } c ) list.Add( c ); }
				return list;
			} );
			await GameTask.MainThread();
			foreach ( var id in ids ) person.Tried.Add( id );
			if ( !this.IsValid() || got.Count == 0 || !person.Body.IsValid() ) return;
			foreach ( var c in got ) person.Clips[c.Name] = c;
			var model = MeshSetModelLoader.Make( Mount, meshes[0], $"habitat/{person.Template}/0/{++person.Version}", person.Clips.Values.Select( c => c.Motion ).ToList(), on: person.Skeleton );
			if ( model is null || model.IsError ) return;
			person.Body.Model = model; LiftedMaterials.Settle( Mount, person.Body ); person.Body.Sequence.Blending = true; person.Playing = null;
		}
		catch ( Exception e ) { Log.Warning( $"Catalyst lair: {person.Spawner.In.Name} clips: {e.Message}" ); }
		finally { person.Loading = false; if ( --building == 0 ) opening = null; }
	}

	readonly Dictionary<string, SoundGraph.Part> patches = new();

	/// <summary>A conversation's lines, one after the other, each by whom its track has speak.</summary>
	void Say( List<LogicGraph.Line> lines )
	{
		void Next( int i )
		{
			if ( i >= lines.Count || !this.IsValid() ) return; var l = lines[i];
			var who = people.FirstOrDefault( p => p.Spawner == l.Speaker || p.Proxies.Contains( l.Speaker ) );
			if ( who is null || !who.Body.IsValid() ) { Next( i + 1 ); return; }
			Speak( who, l.Wave, l.Patch, l.Face, l.Lead, () => Next( i + 1 ) );
		}
		Next( 0 );
	}

	/// <summary>
	/// A line: its face clip from now, the voice from its head as far into it as the line says (AudioDelay), through the patch's cone.
	/// What it said before stops.
	/// </summary>
	void Speak( Person person, string wave, string patch, Guid face, float lead, Action then = null )
	{
		if ( Scene.GetSystem<FrostbiteOneShots>() is not { } ears ) return;
		person.Talking = face != Guid.Empty && person.Faces.TryGetValue( face, out var take ) ? (take, Time.Now) : null;
		var through = patch is null ? null : patches.TryGetValue( patch, out var known ) ? known : patches[patch] = VoiceRules.Heard( Mount.Frostbite, patch );
		person.Mouth?.Stop(); person.Mouth = ears.Say( Mount, wave, () => HeadOf( person ), then, lead, through );
		if ( LogLogic ) Log.Info( $"Catalyst logic: {person.Template} says {wave}{(person.Mouth is null ? " - not heard (too far, or ambience volume 0)" : "")}" );
	}

	static Vector3? HeadOf( Person p ) => Bone( p, "Head" )?.Position ?? (p.Root.IsValid() ? p.Root.WorldPosition : null);

	/// <summary>No timeline has it: its NPC idle, over and over, where it was spawned.</summary>
	void Stand( Person person )
	{
		if ( person.Idle is not { } idle || !person.Clips.ContainsKey( idle ) ) return;
		var sequence = person.Body.Sequence;
		if ( person.Playing != idle ) { person.Playing = idle; sequence.Name = idle; sequence.Time = 0; }
		sequence.Looping = true; sequence.PlaybackRate = 1;
	}

	/// <summary>Where it stands and what it plays: by the latest timeline that has a track for it.</summary>
	void Drive( Person person )
	{
		Activity.Part part = null; float time = 0; double latest = double.MinValue;
		person.Now.Clear();
		foreach ( var (timeline, at) in Graph.Playing.OrderBy( p => Graph.Started.GetValueOrDefault( p.Key ) ) )
		{
			// the sounds the timeline starts (CatalystHabitats.Sounds.cs)
			var act = ActivityOf( timeline ); TimelineSounds( person, timeline, act, at );
			foreach ( var c in ActivityOf( timeline ).Characters )
			{
				if ( !person.Proxies.Contains( c.Character ) ) continue;
				// the game states it sets now: of two timelines, the one that began later wins
				foreach ( var s in c.Signals ) if ( s.At( at ) is { } v ) person.Now[s.State] = v;
				// what it says, as the moments of its lines pass (from the start again when the timeline has begun anew)
				if ( c.Lines.Length > 0 )
				{
					float was = person.Heard.GetValueOrDefault( timeline, -1 ); if ( at < was ) was = -1; person.Heard[timeline] = at;
					foreach ( var l in c.Lines ) if ( l.Time > was && l.Time <= at ) Speak( person, l.Wave, l.Patch, l.Face, l.Lead );
				}
				// the body plays by the latest that gives it clips
				if ( c.Clips.Length > 0 && Graph.Started.GetValueOrDefault( timeline ) >= latest ) (part, time, latest) = (c, at, Graph.Started.GetValueOrDefault( timeline ));
			}
		}
		if ( part is null ) { Stand( person ); return; }
		// clips it has not got yet: read now, the body made again with them (a lair runner's activities are many; read as they come)
		foreach ( var key in part.Clips ) if ( key.Controller != Guid.Empty && !person.Names.ContainsKey( key.Controller ) && !person.Tried.Contains( key.Controller ) ) person.Missing.Add( key.Controller );
		if ( person.Missing.Count > 0 && !person.Loading ) { person.Loading = true; _ = More( person ); }
		// the clip of the moment
		CatalystAssets.Clip clip = null; float into = 0, rate = 1;
		foreach ( var key in part.Clips.Reverse() )
		{
			if ( time < key.Time || !person.Names.TryGetValue( key.Controller, out var name ) || !person.Clips.TryGetValue( name, out clip ) ) continue;
			if ( Activity.At( new Activity.Part { Clips = [key] }, time, clip.Duration ) is { } a ) into = a.At; rate = key.Scale; break;
		}
		if ( clip is null ) { Stand( person ); return; }   // a timeline that only signals (look-at): the idle goes on
		var sequence = person.Body.Sequence;
		if ( person.Playing != clip.Name ) { person.Playing = clip.Name; sequence.Name = clip.Name; sequence.Time = into; }
		sequence.PlaybackRate = rate;
		if ( MathF.Abs( sequence.Time - into ) > 0.15f ) sequence.Time = into;
		// its Connect bone on the locator, as the timeline attaches it: the clip walks the body away from there. A clip without one is
		// carried along by its own walk instead (ours). One the timeline attaches nowhere (Kuma) has its Connect bone where it was spawned (ours).
		if ( (part.Place ?? (clip.Anchor( 0 ) is not null ? person.Spawner : null)) is { } place )
		{
			var at = CatalystLevel.ToTransform( Graph.Where( place ) ).WithScale( 1 );
			if ( clip.Anchor( sequence.Time ) is { } connect ) { var back = connect.Rotation.Inverse; person.Root.WorldTransform = new Transform( at.PointToWorld( -(back * connect.Position) ), at.Rotation * back ); return; }
			var walk = clip.At( into );
			person.Root.WorldTransform = new Transform( at.PointToWorld( walk.Position ), at.Rotation * walk.Rotation );
		}
	}

	string Named( object pointer ) => pointer is EbxPointer { Kind: EbxPointerKind.External } q && Mount.Frostbite.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
}
