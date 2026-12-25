using System;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using Sandbox.Mounting;
using SysVec3 = System.Numerics.Vector3;
using SysMatrix = System.Numerics.Matrix4x4;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// A Catalyst level as a map. The serialized scene stays tiny: a sun, a spawn point at the level's
/// first start point, and a <see cref="CatalystLevel"/> that streams the city in from the player's
/// own install at runtime. Nothing from the game is baked into the scene.
/// </summary>
public class CatalystLevelLoader( string level ) : SceneLoader<CatalystMount>
{
	protected override void BuildScene()
	{
		var root = new GameObject( true, level[(level.LastIndexOf( '/' ) + 1)..] );
		// As NS2 does: the scene is serialized, then loaded for real.
		root.Scene.Enabled = false;

		var streamer = new GameObject( true, "Catalyst Level" ) { Parent = root };
		streamer.AddComponent<CatalystLevel>().Level = level;

		var sun = new GameObject( true, "Sun" ) { Parent = root };
		sun.WorldRotation = Rotation.From( 50, 30, 0 );
		sun.AddComponent<DirectionalLight>().SkyColor = Color.White * 0.35f;
		new GameObject( true, "Sky" ) { Parent = root }.AddComponent<SkyBox2D>();

		var start = CatalystLevel.FirstStartPoint( Host.Frostbite, level );
		var spawn = new GameObject( true, "Spawn" ) { Parent = root };
		spawn.WorldTransform = start ?? Transform.Zero;
		spawn.AddComponent<SpawnPoint>();
	}
}

/// <summary>
/// Streams a Catalyst level's static geometry. *Which* bundles are loaded follows the game: for each
/// of the level's zone streamers (buildings, props and ground each have their own), the zone the
/// camera is in plus that zone's Neighbours; region bundles always. *In what order* their contents
/// appear is by distance: every placement of every wanted bundle sits in one queue, re-sorted by
/// distance to the camera, and each frame spawns the nearest ones whose models are ready.
/// </summary>
[Alias( "Catalyst.CatalystLevel" )]
public sealed class CatalystLevel : FrostbiteLevel
{
	[Property] public string Level { get; set; }
	[Property] public bool Collision { get; set; } = true;
	/// <summary>
	/// Also place the props in each world's layers: ObjectReferenceObjectData and the
	/// SpatialPrefabReferenceObjectData tree around them (18,984 across the city, up to 6 prefabs deep).
	/// Lights, effects, collision boxes and logic in layers are not placed yet.
	/// </summary>
	[Property] public bool Layers { get; set; } = true;

	/// <summary>
	/// Collision layers whose OBB/PamOBB boxes become static box colliders (2,991 in the city, prefab
	/// interiors included). StaticLayer blocks everything in the game; CharacterLayer and
	/// PlayerCollisionLayer block the player and include the game's invisible walls, some 70-100 m
	/// across, at the city's edges and roofs. AiCollisionBodyLayer (AI only, up to 117 m) and Invalid
	/// are left out by default.
	/// </summary>
	[Property, Group( "Collision" )]
	public List<string> BoxLayers { get; set; } = new() { "StaticLayer", "CharacterLayer", "PlayerCollisionLayer", "CharacterCollisionGeometryLayer" };

	// ---- time of day (memory: catalyst-time-of-day) ----

	/// <summary>Current time, hours since midnight. Starts at the level's DefaultTime (12:00 in SP_MainCity).</summary>
	[Property, Group( "Time of Day" ), Range( 0, 24 )]
	public float Hour { get => seconds / 3600f; set => seconds = ((value % 24 + 24) % 24) * 3600f; }
	/// <summary>Multiplies the level's own rate curve; at 1 a full SP_MainCity day takes about 29 real minutes.</summary>
	[Property, Group( "Time of Day" )] public float TimeScale { get; set; } = 1;
	[Property, Group( "Time of Day" )] public bool PauseTime { get; set; }

	// ---- lights (conversions match me_glass's LayerLoader) ----

	[Property, Group( "Lights" )] public bool Lights { get; set; } = true;
	// Lamps are the one light still on a tuned scale: s&box's point/spot falloff is set natively from
	// Radius/Attenuation, so a lumen can't be converted exactly. The old by-eye values (1/600, 1/50) were
	// balanced against a sun of 200 x 0.01 = 2; the sun is now in Catalyst's units (200 / pi = 63.7), so
	// both are scaled by the same 31.8 to keep that balance.
	/// <summary>s&amp;box brightness per lumen (LuminousPower lights).</summary>
	[Property, Group( "Lights" )] public float LumensScale { get; set; } = 1f / 600f * 31.83f;
	/// <summary>
	/// How bright a lamp is, in s&amp;box's units. A spot given in lumens is that many lumens over pi steradians, whatever its cone:
	/// on its axis four times a sphere of the same lumens, which has them over 4 pi (the game's own conversion, read in its code by
	/// the MEC Cinematic Tool; the lumen scale itself stays ours, tuned on spheres).
	/// </summary>
	float Brightness( LightPlacement l ) => l.Intensity * (l.Luminance ? LuminanceScale : LumensScale * (l.Kind == LightKind.Spot ? 4 : 1)) * unitScale;
	/// <summary>s&amp;box brightness per cd/m2 (Luminance lights).</summary>
	[Property, Group( "Lights" )] public float LuminanceScale { get; set; } = 1f / 50f * 31.83f;
	/// <summary>Radiosity-only lights (they lit nothing directly in Frostbite: they only drive Enlighten's bounce). Spawned as
	/// bounce stand-ins, see the Radiosity rules below.</summary>
	[Property, Group( "Lights" )] public bool RadiosityLights { get; set; } = true;

	// ---- s&box translation layer: radiosity-only lights as bounce ----
	// Enlighten (engine code, runtime solve) is not reproducible; these rules turn the lights that only fed it into
	// soft diffuse fill, which is what bounce looks like. The user's recipe from me_glass, tuned there by eye:
	// range x8, no inner cone, no specular. Brightness also takes the light's own RadiosityColorScale (data).
	/// <summary>Range multiplier for radiosity-only lights (bounce spreads further than the lamp that causes it). User-calibrated in me_glass.</summary>
	[Property, Group( "Radiosity" )] public float RadiosityRangeScale { get; set; } = 8f;
	/// <summary>Apply each light's RadiosityColorScale (0.3-2 in the data: the artist's bounce strength).</summary>
	[Property, Group( "Radiosity" )] public bool RadiosityColorScale { get; set; } = true;
	/// <summary>The lights the game has cast shadows (one in nine) do, while you are as near as each asks for: 15 to 80 metres.</summary>
	[Property, Group( "Lights" )] public bool LightShadows { get; set; } = true;

	// The debug view and the logic log, also here: their console variables are only there when s&box registers the mount's code,
	// which it does not while another game (Sandbox) runs in the editor. Not saved; they are the same switches as the console's.
	/// <summary>The crowds' route networks and where each member heads (<see cref="CatalystDebugView"/>).</summary>
	[Property, Group( "Debug view" ), Title( "Crowd routes" )] public bool DebugCrowds { get => CatalystDebugView.Crowds; set => CatalystDebugView.Crowds = value; }
	/// <summary>The game's own navigation mesh near the camera.</summary>
	[Property, Group( "Debug view" ), Title( "Navigation mesh" )] public bool DebugNavMesh { get => CatalystDebugView.NavMesh; set => CatalystDebugView.NavMesh = value; }
	/// <summary>Each enemy's path and target.</summary>
	[Property, Group( "Debug view" ), Title( "Enemy paths" )] public bool DebugPaths { get => CatalystDebugView.Paths; set => CatalystDebugView.Paths = value; }
	/// <summary>The lair, habitat and work-spot triggers, and whether the player is inside.</summary>
	[Property, Group( "Debug view" ), Title( "Logic triggers" )] public bool DebugTriggers { get => CatalystDebugView.Triggers; set => CatalystDebugView.Triggers = value; }
	/// <summary>How far from the camera the debug view draws, metres.</summary>
	[Property, Group( "Debug view" ), Title( "Range (m)" ), Range( 5, 500 )] public float DebugRange { get => CatalystDebugView.Range; set => CatalystDebugView.Range = value; }
	/// <summary>Print what the lair, habitat and work-spot logic does to the console (timelines, triggers, voices).</summary>
	[Property, Group( "Debug view" ), Title( "Log logic" )] public bool DebugLogLogic { get => CatalystHabitats.LogLogic; set => CatalystHabitats.LogLogic = value; }

	/// <summary>
	/// Everything outdoors is in Catalyst's own units (sun 200 on the ground and in the sky, fog radiance as
	/// stored) and Catalyst's exposure brings the frame into range. Off: the old fixed scales' look is gone,
	/// so this only drops back to s&amp;box's default tonemapping (useful for comparison).
	/// </summary>
	[Property, Group( "Exposure" )] public bool FrostbiteExposure { get; set; } = true;

	// s&box's diffuse is albedo x light x N.L with no 1/pi (core/shaders/sbox/brdf.slangh: "omits the 1/pi
	// normalization"), Frostbite's is albedo / pi x illuminance x N.L: an illuminance E is E / pi here.
	const float IlluminanceToSbox = 1f / MathF.PI;

	// the unit factor (unitScale, UnitScale) is FrostbiteLevel's: Catalyst's noon sun equals s&amp;box's standard sun (ComputeUnitScale)

	float ComputeUnitScale()
	{
		if ( timeOfDay is null ) return 1f;
		float peak = 0;
		for ( int i = 0; i < 24 * 12; i++ ) peak = MathF.Max( peak, timeOfDay.OutdoorLightScale.Evaluate( i / 12f ) );
		float noonSun = timeOfDay.SunIntensity * MathF.Max( peak, 0.01f ) * IlluminanceToSbox;
		return 1f / MathF.Max( noonSun, 1e-3f );
	}
	// OutdoorLightComponentData.SunColor in ve_tod_sunrotation (not overridden: the type's value)
	static readonly Vector3 DefaultSunColor = new( 1f, 0.971f, 0.914f );

	float seconds = -1;
	TimeOfDay timeOfDay;
	readonly List<(Light Light, Color Color, int Group, bool BounceOnly, LightDrive Drive, float Bright)> liveLights = new();
	readonly List<(Light Light, float Near)> shadowLights = new();   // and how near, in units, the eye has to be
	float litWindows = 1;   // ToD_Windows.y
	TimeUntil nextLightUpdate;
	/// <summary>Placements spawned per frame.</summary>
	[Property] public int SpawnBudget { get; set; } = 32;
	/// <summary>Model builds in flight at once, requested nearest first.</summary>
	[Property] public int ModelRequests { get; set; } = 32;
	/// <summary>Map load waits until everything this close to the spawn point is placed (units).</summary>
	[Property] public float SpawnRadius { get; set; } = 3000;
	/// <summary>
	/// LevelData sub-worlds loaded for the whole session, matched as a suffix of their bundle name.
	/// The game switches these on from level logic (AutoLoad is false on all but the streamer roots),
	/// so no flag in the data marks them; the backdrops - the distant skyline, 1,659 placements
	/// spanning the map - are meant to be up from anywhere. Add e.g. "trainstationpropspreraid" for
	/// the pre-raid train station dressing.
	/// </summary>
	[Property] public List<string> AlwaysLoaded { get; set; } = new() { "backdrops/backdrops", "baublemall/baublemall" };

	/// <summary>
	/// The sub-levels the game has loaded in free roam, by its own rules (<see cref="SubLevelTrigger"/>): each while the camera is in
	/// its outline, and only those its story program allows with every story flag at 0, the city before the story (the user,
	/// 2026-12-18): the districts and their areas, the train station dressed before the raid, the Shard whole far away and with
	/// its blinds open, the Bauble whole, Jukebox. Left out (ours): City Alert (the alarm's posts and gunships, which the game's
	/// logic keeps asleep and the mount does not run), the people's sets (spawn points only) and the video sub-levels (read
	/// by the billboards themselves).
	/// </summary>
	[Property] public bool SubLevels { get; set; } = true;
	/// <summary>Metres past a sub-level's outline it stays loaded, so walking along an edge does not load it over and over (ours).</summary>
	const float StayNear = 60;
	List<SubLevelTrigger> subLevels = new();
	static bool Skipped( string path ) => path.Contains( "cityalert" ) || path.Contains( "_om_characters_" ) || path.Contains( "/lms" );

	/// <summary>
	/// Camera far plane while this level is up (units). Catalyst stores no global far plane, so this
	/// is sized from the backdrops: the farthest standalone piece (bd_far_fooddome01) is 16.7 km from
	/// the playable centre, the sea plane reaches 16.6 km and the mountain ring is ~56 km across.
	/// 1,200,000 units = 32 km. Only ever raises the camera's own value. Lower it if distant surfaces
	/// z-fight.
	/// </summary>
	[Property] public float ViewDistance { get; set; } = 1_200_000;

	/// <summary>
	/// Camera near plane while this level is up, units. Only for s&amp;box's screen-space reflections: they take whatever is more than
	/// 10,000 near planes away for sky (depth under 0.0001, screen_space_reflections_classify_cs) and leave its tiles out. With
	/// Sandbox's near plane of 1 the water lost its reflections along a straight line 267 m off (user report 2026-12-16); 4 puts
	/// that at a kilometre. Only ever raises the camera's own value. Lower it if hands or tools are cut open.
	/// </summary>
	[Property, Range( 1, 10 )] public float NearDistance { get; set; } = 4;

	/// <summary>Applied just before rendering, so a player camera that resets its planes each frame cannot undo it.</summary>
	protected override void OnPreRender()
	{
		if ( Scene.Camera is not { } camera ) return;
		if ( camera.ZFar < ViewDistance ) camera.ZFar = ViewDistance;
		if ( camera.ZNear < NearDistance ) camera.ZNear = NearDistance;
	}

	sealed class Bundle
	{
		public string Name;
		public GameObject Root;
		public bool Read;   // placements queued
		public readonly HashSet<string> Models = new( StringComparer.OrdinalIgnoreCase );   // what it has standing
	}

	struct Pending
	{
		public Bundle Bundle;
		public string Path;          // model to place; null for a light
		public LightPlacement? Light;
		public CollisionBox? Box;
		public Transform Transform;
		public float Distance;
		public int Lightmapped;      // its number in the zone's light data, -1 for none
		public uint Variation;       // the object variation it wears (name hash), 0 for none
		public int? Channel;         // the channel it shows, for a screen
		public int Group;            // the light group its glow follows, 0 for none
		public Carrier Carrier;      // what moves it
		public SysMatrix World;      // and its place as the game has it
		public ModelTraversal Forbids; // what Faith may not do on it
		public DoorLogic Door;       // the leaf of a door that works
	}

	CatalystMount mount;
	List<ZoneStreamer> streamers;
	readonly Dictionary<string, Bundle> bundles = new( StringComparer.OrdinalIgnoreCase );
	readonly List<Pending> queue = new();
	FrostbiteEnlighten enlighten;

	/// <summary>
	/// Indirect light from the game's own Enlighten data: sky light with its real occlusion, and light bouncing between
	/// surfaces. Off: every surface takes the sky's flat average, as zones without light data still do.
	/// </summary>
	[Property, Group( "Indirect light" )] public bool Enlighten { get; set; } = true;
	/// <summary>Scales the light surfaces pass on to each other; 1 is their own colours as they are.</summary>
	[Property, Group( "Indirect light" ), Range( 0, 1.3f )] public float BounceStrength { get; set; } = 1f;
	/// <summary>Lamps light their surroundings, and so do the lights that only ever fed the game's bounce light.</summary>
	[Property, Group( "Indirect light" )] public bool LampBounce { get; set; } = true;
	/// <summary>Signs, glowing fittings and lit windows light their surroundings.</summary>
	[Property, Group( "Indirect light" )] public bool Glow { get; set; } = true;
	/// <summary>
	/// Brightness of everything that glows: signs, lamps' own surfaces, screens and the rooms behind windows, together with the
	/// light they throw on their surroundings. 1 is the game's own values.
	/// </summary>
	[Property, Group( "Glow" ), Range( 0, 4 )] public float EmissiveScale { get; set; } = 1f;
	/// <summary>
	/// The game's own reflection volumes from the level's layers, captured as you go (<see cref="FrostbiteReflections"/>): what
	/// water, glass and polished surfaces show of what is not on screen.
	/// </summary>
	[Property, Group( "Reflections" )] public bool Reflections { get; set; } = true;
	[Property, Group( "Reflections" ), ReadOnly] public string ReflectionStatus => reflections is null ? "off" : $"{reflections.Taken} of {reflections.Count} volumes captured";
	FrostbiteReflections reflections;
	readonly Dictionary<string, List<ReflectionVolume>> reflectionVolumes = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>How much bumps in a surface catch of the direction indirect light comes from; 0 lights them all alike.</summary>
	[Property, Group( "Indirect light" ), Range( 0, 1.5f )] public float LightDetail { get; set; } = 1f;
	/// <summary>Sunlit surfaces light their surroundings.</summary>
	[Property, Group( "Indirect light" )] public bool SunBounce { get; set; } = true;
	[Property, Group( "Indirect light" ), ReadOnly] public string EnlightenStatus => enlighten is null ? "off" : $"{enlighten.ObjectsLit} of {enlighten.Objects} static objects in {enlighten.Zones} zones, {enlighten.RoundMilliseconds:0} ms a round, {enlighten.LampCount} lamps, {enlighten.Probes} probes";
	readonly Dictionary<string, Task<Model>> models = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> wanted = new( StringComparer.OrdinalIgnoreCase );
	readonly List<string> persistent = new();
	int modelsInFlight;
	Vector3 focus;      // where distances are measured from
	bool unsorted;      // new placements arrived since the last sort
	TimeUntil nextCheck;

	public int LoadedBundles => bundles.Count;
	public int QueuedPlacements => queue.Count;

	protected override async Task OnLoad()
	{
		if ( !Prepare() ) return;

		// Fill around the spawn point before the player arrives, or they fall through the city.
		var spawn = Scene.GetAllComponents<SpawnPoint>().FirstOrDefault();
		var game = mount.Frostbite;
		var freeRoam = SubLevels ? subLevels.Select( l => l.Path ).ToHashSet( StringComparer.OrdinalIgnoreCase ) : null;
		var (points, kills, traffic, soundscape, districts) = await Background.Run( () => (FastTravelPoints( game, Level ), KillVolume.Read( game, Level, freeRoam ), Crowds.Read( game, Level ), Frostbite3.MirrorsEdgeCatalyst.Data.Ambience.Read( game, Level ), DistrictMap.Read( game, Level )) );
		var trackers = await Background.Run( () => MoverTracker.Read( game, Level ) );
		var ticks = await Background.Run( () => Announcer.Periods( game, Level ) );
		var channels = await Background.Run( () => BillboardChannels.Read( game, Level, districts?.Districts ?? [0] ) );
		if ( !IsValid ) return;
		places = new CatalystPlaces( Scene, GameObject, points, kills );
		flows = traffic;
		// the game's mix all of them play in, with its numbers from the game's data
		var mix = Scene.GetSystem<FrostbiteMix>(); mix?.For( mount );
		Sounds = new CatalystAmbience( mount, Scene, soundscape, districts );
		films = new CatalystBillboards( game, Scene, channels, districts );
		engines = new CatalystMoverSounds( game, trackers, traffic, ticks ) { Mix = mix }; foreach ( var (bundle, found) in timelineSounds ) engines.Add( bundle, found ); foreach ( var (bundle, found) in announcers ) engines.Add( bundle, found );
		Log.Info( $"Catalyst: announcement channels: {string.Join( ", ", ticks.Select( t => $"{t.Key[(t.Key.LastIndexOf( '/' ) + 1)..]} every {t.Value:0} s" ) )}" );
		foreach ( var (renderer, channel) in screens ) films.Add( renderer, channel ); screens.Clear();
		foreach ( var (bundle, found) in prefabSounds ) Sounds.Add( bundle, found );
		if ( places.Start is not null && spawn is not null ) spawn.Enabled = false;   // the level's one start point, for levels without fast travel
		var at = places.Start ?? spawn?.WorldPosition ?? Vector3.Zero;
		Refresh( at );
		while ( bundles.Values.Any( b => !b.Read ) || queue.Any( p => p.Distance < SpawnRadius ) )
		{
			if ( !IsValid ) return;
			Pump( at, int.MaxValue );
			await GameTask.Yield();
		}
		Log.Info( $"Catalyst: {bundles.Count} bundles wanted around the spawn point; everything within {SpawnRadius / MeshSetModelLoader.MetresToUnits:F0} m placed, {queue.Count} placements still queued" );
	}

	/// <summary>The city's ambience: the districts by day and night, rooms, water, wind (<see cref="CatalystAmbience"/>).</summary>
	[Property, Group( "Sound" )] public bool Ambience { get; set; } = true;
	[Property, Group( "Sound" ), ReadOnly] public string AmbienceStatus => Sounds is null ? "off" : Sounds.Status;
	internal CatalystAmbience Sounds { get; private set; }
	readonly Dictionary<string, Frostbite3.MirrorsEdgeCatalyst.Data.Ambience> prefabSounds = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The advertisements and broadcasts on the city's screens (<see cref="CatalystBillboards"/>).</summary>
	[Property, Group( "Billboards" )] public bool Billboards { get; set; } = true;
	/// <summary>Their sound, out of the screens themselves. As loud as mec_ambience_volume has it.</summary>
	[Property, Group( "Billboards" )] public bool BillboardSound { get; set; } = true;
	[Property, Group( "Billboards" ), ReadOnly] public string BillboardStatus => films?.Status ?? "off";
	CatalystBillboards films;
	readonly List<(ModelRenderer Renderer, int Channel)> screens = new();   // placed before the channels were known

	List<CrowdFlow> flows;
	CatalystCrowds crowds;
	/// <summary>The city's crowds, for the debug view; null until they are made.</summary>
	internal CatalystCrowds CrowdView => crowds;
	/// <summary>Cars, drones and boats on Catalyst's own network (<see cref="CatalystCrowds"/>).</summary>
	[Property, Group( "Crowds" )] public bool Traffic { get; set; } = true;
	/// <summary>People walking the streets and standing about, with the game's own animations.</summary>
	[Property, Group( "Crowds" )] public bool People { get; set; } = true;
	/// <summary>How far off people are still there, metres. The game asks for 850, but each one costs an animation here.</summary>
	[Property, Group( "Crowds" ), Range( 50, 850 )] public float PeopleDistance { get; set; } = 200;
	/// <summary>How many of them, in percent of what each road asks for. The game's own name for it; it has 100 on every road.</summary>
	[Property, Group( "Crowds" ), Range( 0, 100 )] public float TargetSpawnedPercentage { get; set; } = 100;
	float spawnedPercentage;
	/// <summary>The three drones and boats nearest to you are heard, and the two nearest roads and pavements, as in the game.</summary>
	[Property, Group( "Crowds" )] public bool VehicleSounds { get; set; } = true;
	[Property, Group( "Crowds" ), ReadOnly] public string VehicleSoundStatus => engines is null || !VehicleSounds ? "off" : engines.Status;
	CatalystMoverSounds engines;
	readonly Dictionary<string, List<MovingSound>> timelineSounds = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>The propaganda speakers and the blimps (<see cref="Announcer"/>); they sound through the same system as the vehicles, so VehicleSounds has to be on.</summary>
	[Property, Group( "Sound" )] public bool Announcements { get; set; } = true;
	/// <summary>Security cameras that turn to whoever is in front of them, scan them and say they are clear (<see cref="SecurityCamera"/>); off: their heads stay still where the zone set them. Counts for zones loaded from then on.</summary>
	[Property, Group( "Layers" )] public bool SecurityCameras { get; set; } = true;
	/// <summary>The characters the sub-levels spawn (AiNpc: Noah and the lair, Rebecca, Plastic), doing what their habitats' logic has them do (<see cref="CatalystHabitats"/>). Counts for sub-levels loaded from then on.</summary>
	[Property, Group( "Layers" )] public bool LairCharacters { get; set; } = true;

	/// <summary>A sub-world's logic, if one of its layers spawns an AiNpc character; null otherwise.</summary>
	static LogicGraph Lair( FrostbiteFileSystem fs, string world, SysMatrix transform )
	{
		if ( fs.ReadEbx( world ) is not { Root: not null } p ) return null;
		bool spawns = p.Objects.Where( o => o?.Type == "WorldPartReferenceObjectData" ).Any( o => o["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } q && fs.ReadEbx( q.FileGuid ) is { } layer
			&& layer.Objects.Any( x => x?.Type == "CharacterSpawnReferenceObjectData" && x["Blueprint"] is EbxPointer { Kind: EbxPointerKind.External } b && fs.EbxByGuid.TryGetValue( b.FileGuid, out var n ) && n.Contains( "/ainpc/", StringComparison.OrdinalIgnoreCase ) ) );
		return spawns ? LogicGraph.Load( fs, world, transform, Random.Shared.Next() ) : null;
	}
	readonly Dictionary<string, List<Announcer>> announcers = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Ladders and upright pipes can be climbed, where the game lets Faith climb them.</summary>
	[Property, Group( "Places" )] public bool Ladders { get; set; } = true;

	/// <summary>The smoke, mist, blossoms, leaks and sparks that stand in its layers (CatalystEffects), and the flares of the lamps there.</summary>
	[Property, Group( "Places" )] public bool StandingEffects { get; set; } = true;
	[Property, Group( "Lights" )] public bool LampFlares { get; set; } = true;
	internal override float GroupNow( int group ) => timeOfDay?.GroupMultiplier( group, seconds ) ?? 1;
	/// <summary>The doors that work in the game open: with the use key, or by running into them.</summary>
	[Property, Group( "Places" )] public bool Doors { get; set; } = true;

	/// <summary>
	/// What Sandbox's player climbs: a trigger with the tag "ladder", whose thin side it faces (MoveModeLadder). It reaches a little over
	/// the top, to be able to step off there.
	/// </summary>
	static void SpawnLadder( GameObject parent, ClimbLine c )
	{
		var (bottom, top) = (MeshSetModelLoader.ToSbox( c.Bottom ) * MeshSetModelLoader.MetresToUnits, MeshSetModelLoader.ToSbox( c.Top ) * MeshSetModelLoader.MetresToUnits);
		var up = (top - bottom).Normal; var away = MeshSetModelLoader.ToSbox( c.Normal ); away = (away - up * away.Dot( up )).Normal; if ( away.Length < 0.5f ) away = Vector3.Cross( up, Vector3.Right ).Normal;
		float height = top.Distance( bottom ) + 0.5f * MeshSetModelLoader.MetresToUnits;
		var go = new GameObject( parent, true, c.Pipe ? "pipe to climb" : "ladder" ) { NetworkMode = NetworkMode.Never, WorldPosition = bottom + up * height / 2 + away * 0.25f * MeshSetModelLoader.MetresToUnits, WorldRotation = Rotation.LookAt( away, up ) };
		go.Tags.Add( "ladder" ); var box = go.AddComponent<BoxCollider>(); box.IsTrigger = true; box.Static = true; box.Scale = new Vector3( 0.7f, 0.9f, 0 ) * MeshSetModelLoader.MetresToUnits + Vector3.Up * height;
	}

	/// <summary>What moves by itself: monorails, lifts, revolving signs, antennas, fans, blimps.</summary>
	[Property, Group( "Motion" )] public bool MovingThings { get; set; } = true;
	[Property, Group( "Motion" ), ReadOnly] public int MovingCount => motions.Count;
	readonly FrostbiteMotions motions = new();
	[Property, Group( "Crowds" ), ReadOnly] public string CrowdStatus => crowds?.Status ?? "off";

	/// <summary>The road, air lane or waterway nearest to the camera, and how busy it is.</summary>
	[Property, Group( "Crowds" ), ReadOnly] public string NearestRoute => Scene?.Camera is { } camera && crowds is not null ? crowds.Nearest( camera.WorldPosition ) : "none";

	void UpdateCrowds()
	{
		if ( !Traffic && !People ) { crowds?.Dispose(); crowds = null; return; }
		if ( flows is null || Scene.Camera is not { } camera ) return;
		if ( crowds is not null && spawnedPercentage != TargetSpawnedPercentage ) { crowds.Dispose(); crowds = null; }
		spawnedPercentage = TargetSpawnedPercentage;
		crowds ??= new CatalystCrowds( GameObject, flows, TargetSpawnedPercentage / 100, blueprint => LoadModel( $"mount://{mount.Ident}/{blueprint}.vmdl" ), ( controller, skeleton ) => mount.CrowdClips.Find( controller, skeleton ) );   // only asked once a model has read them
		crowds.Vehicles = Traffic; crowds.People = People; crowds.PeopleDistance = PeopleDistance;
		crowds.Update( camera.WorldPosition, Time.Delta );
	}

	CatalystPlaces places;
	/// <summary>The fast travel point this load started at.</summary>
	[Property, Group( "Places" ), ReadOnly] public string StartedAt => places?.StartName ?? "";
	[Property, Group( "Places" ), ReadOnly] public int KillShapes => places?.KillShapes ?? 0;

	bool Prepare()
	{
		if ( streamers is not null )
		{
			// a code hotload remounts the game: pick up the new mount rather than the shut-down one
			if ( mount?.Frostbite is null ) mount = Directory.Get( CatalystMount.MountIdent ) as CatalystMount;
			if ( enlighten is not null ) enlighten.Mount = mount;
			return mount?.Frostbite is not null;
		}
		mount = Directory.Get( CatalystMount.MountIdent ) as CatalystMount;
		if ( mount?.Frostbite is null )
		{
			Log.Warning( "Catalyst: the Mirror's Edge Catalyst mount is not mounted" );
			return false;
		}
		// the level's own streamers: their SubLevelPath sits under the level's folder
		var folder = Level[..(Level.LastIndexOf( '/' ) + 1)];
		streamers = mount.ZoneStreamers.Where( s => s.SubLevelPath.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) ).ToList();
		// always up: the level root itself (its own static group) and the AlwaysLoaded sub-worlds
		persistent.Add( Level );
		foreach ( var (name, _) in Levels.SubWorlds( mount.Frostbite, Level ) )
			if ( AlwaysLoaded.Any( a => name.EndsWith( a, StringComparison.OrdinalIgnoreCase ) ) ) persistent.Add( name );
		subLevels = SubLevelTrigger.Read( mount.Frostbite, Level ).Where( t => t.Run( _ => 0 ) == true && !Skipped( t.Path ) && mount.Frostbite.Ebx.ContainsKey( t.Path ) ).ToList();
		timeOfDay = TimeOfDay.Find( mount.Frostbite, Level );
		if ( timeOfDay is not null && seconds < 0 ) seconds = timeOfDay.DefaultTime;
		unitScale = ComputeUnitScale();
		Log.Info( $"Catalyst: {Level} has {streamers.Count} zone streamers, {subLevels.Count} free-roam sub-levels; always loaded: {string.Join( ", ", persistent )}; " +
			(timeOfDay is null ? "no time of day" : $"time of day {timeOfDay.Asset} ({timeOfDay.Groups.Count} switched light groups, starting {timeOfDay.DefaultTime / 3600:F1} h)") );
		return true;
	}

	protected override void OnUpdate()
	{
		if ( !Prepare() ) return;
		TickTimeOfDay();
		UpdateEnlighten();
		UpdateReflections();
		places?.Update();
		UpdateCrowds();
		if ( Scene.Camera is { } view )
		{
			if ( MovingThings ) motions.Update( view.WorldPosition );
			if ( engines is not null ) engines.Clock = Hour * 3600;
			if ( VehicleSounds ) engines?.Update( crowds?.Movers ?? [], Scene.GetAllComponents<AudioListener>().FirstOrDefault()?.WorldPosition ?? view.WorldPosition, Time.Delta, Ambience && Sounds is not null ? (Sounds.OutdoorDecibels, Sounds.OutdoorCut, Sounds.Enclosed) : (0, 24000, 0), crowds is not null, (Scene.GetAllComponents<AudioListener>().FirstOrDefault()?.WorldRotation ?? view.WorldRotation).Forward, view.FieldOfView / 2 ); else engines?.Quiet();
		}
		if ( films is not null ) { films.Sound = BillboardSound; if ( Billboards ) films.Update(); else films.Dark(); }
		if ( Ambience ) Sounds?.Update( seconds, Time.Delta ); else Sounds?.Quiet();
		LiftedMaterials.Tick( Scene );   // swap in Catalyst's own materials as their shaders finish compiling
		PrepareCamera();
		var camera = Scene.Camera;
		if ( camera is null ) return;

		if ( nextCheck )
		{
			nextCheck = 0.25f;
			Refresh( camera.WorldPosition );
		}
		Pump( camera.WorldPosition, SpawnBudget );
		LetGo();
	}

	/// <summary>
	/// The game's rule decides the set: per streamer, the camera's zone plus its neighbours. Bundles
	/// leaving the set are destroyed with their queued placements; new ones are read off-thread.
	/// </summary>
	void Refresh( Vector3 camera )
	{
		focus = camera;
		var frostbite = ToFrostbite( camera );
		wanted.Clear();
		foreach ( var p in persistent ) wanted.Add( p );
		if ( SubLevels ) foreach ( var t in subLevels ) if ( t.Inside( frostbite ) || bundles.ContainsKey( t.Path ) && t.Near( frostbite, StayNear ) ) wanted.Add( t.Path );
		foreach ( var s in streamers )
		{
			foreach ( var region in s.RegionBundles ) wanted.Add( region );
			var zone = s.Locate( frostbite );
			if ( zone is null )
			{
				// outside every footprint: keep what this streamer has rather than unload under the player
				foreach ( var z in s.Zones ) if ( z.Bundle is not null && bundles.ContainsKey( z.Bundle ) ) wanted.Add( z.Bundle );
				continue;
			}
			if ( zone.Bundle is not null ) wanted.Add( zone.Bundle );
			foreach ( var n in zone.Neighbours )
				if ( n >= 0 && n < s.Zones.Count && s.Zones[n].Bundle is { } b ) wanted.Add( b );
		}

		UpdateVistas( frostbite );

		foreach ( var gone in bundles.Values.Where( b => !wanted.Contains( b.Name ) ).ToList() )
		{
			gone.Root.Destroy();
			enlighten?.Unload( gone.Name );
			reflections?.Unload( gone.Name ); reflectionVolumes.Remove( gone.Name ); Balls.Remove( gone.Name ); prefabSounds.Remove( gone.Name ); Sounds?.Unload( gone.Name ); Scene.GetSystem<FrostbiteCloth>()?.SetFans( gone.Name, null ); timelineSounds.Remove( gone.Name ); announcers.Remove( gone.Name ); engines?.Unload( gone.Name ); Scene.GetSystem<CatalystEffects>()?.Take( gone.Name );
			bundles.Remove( gone.Name );
			queue.RemoveAll( p => p.Bundle == gone );
		}

		foreach ( var name in wanted )
		{
			if ( bundles.ContainsKey( name ) || !mount.Frostbite.Ebx.ContainsKey( name ) ) continue;
			var bundle = new Bundle { Name = name, Root = new GameObject( GameObject, true, name[(name.LastIndexOf( '/' ) + 1)..] ) { NetworkMode = NetworkMode.Never } };
			bundles[name] = bundle;
			_ = ReadBundle( bundle );
		}

		SortQueue();
	}

	/// <summary>
	/// A zone whose reading has waited on other threads and should not go on: the level is gone, or its zone's objects are not in the level's
	/// scene any more. Joining a server swaps the scene while zones are still being read; one that went on put its objects under the old
	/// scene's ("Can't parent to a GameObject in a different Scene", a client's log 2026-12-23: that zone never stood). The new scene's level
	/// reads it again.
	/// </summary>
	bool Stale( Bundle bundle ) => !IsValid || !bundle.Root.IsValid() || bundle.Root.Scene != Scene;

	async Task ReadBundle( Bundle bundle )
	{
		try
		{
			// zone bundles sit at their streamer's transform; persistent ones at the level origin
			var streamer = streamers.FirstOrDefault( s => s.RegionBundles.Contains( bundle.Name ) || s.Zones.Any( z => z.Bundle == bundle.Name ) );
			var transform = streamer?.Transform ?? SysMatrix.Identity;
			// the world's static model group, then the props hand-placed in its layers (and their prefabs)
			Levels.HabitatsHold = LairCharacters;   // what lair characters take in hand they show themselves
			var layerLights = new List<LightPlacement>();
			var layerBoxes = new List<CollisionBox>();
			var layerReflections = new List<ReflectionVolume>(); var layerWinds = new List<LocalWind>(); var layerMoves = new List<MovingSound>(); var layerClimbs = new List<ClimbLine>(); var layerExtras = new Levels.LayerExtras(); Frostbite3.MirrorsEdgeCatalyst.Data.Ambience layerSounds = null;
			var (world, layerProps) = await Background.Run( () =>
				(Levels.ReadSubWorld( mount.Frostbite, bundle.Name, transform ),
				 Layers ? Levels.ReadLayers( mount.Frostbite, bundle.Name, transform, null, Lights ? layerLights : null, Collision ? layerBoxes : null, layerReflections, layerWinds, layerMoves, Ladders ? layerClimbs : null, StandingEffects || LampFlares || Volumetrics || Announcements || SecurityCameras || LairCharacters ? layerExtras : null ) : new List<Placement>()) );
			if ( Layers ) layerSounds = await Background.Run( () => Frostbite3.MirrorsEdgeCatalyst.Data.Ambience.InPrefabs( mount.Frostbite, bundle.Name, transform ) );
			if ( Stale( bundle ) ) return;   // the level is gone (or its zone is in another scene now); do not start its light again
			// cloth and what is not part of the static world have no place in the light maps, and the light data counts on the others' order
			layerProps.RemoveAll( p => p.Hidden );
			var placements = world.Placements.Concat( layerProps.Where( p => !p.Cloth && !p.Loose && p.Carrier is null ) ).ToList(); var cloths = layerProps.Where( p => p.Cloth || p.Loose || p.Carrier is not null ).ToList();   // doors stay among the static: shut, they are lit like the wall they are in
			enlighten ??= new FrostbiteEnlighten( mount, Scene );
			var light = enlighten;
			var lightmapped = await Background.Run( () => light.Load( bundle.Name, placements ) );
			var game = mount;
			await Background.Run( () =>
			{
				foreach ( var p in placements.Concat( cloths ) ) ModelTraversal.Of( game.Frostbite, p.Blueprint );
				foreach ( var p in placements.Concat( cloths ).Where( p => p.Variation != 0 ).DistinctBy( p => (p.Blueprint ?? p.Mesh, p.Variation) ) )
					if ( (Blueprints.Resolve( game.Frostbite, p.Blueprint )?.MeshName ?? p.Mesh) is { } mesh ) Variations.Prepare( game, mesh, p.Variation );
			} );
			if ( Stale( bundle ) ) return;
			if ( !bundles.TryGetValue( bundle.Name, out var current ) || current != bundle ) { enlighten.Unload( bundle.Name ); return; } // unwanted meanwhile
			reflectionVolumes[bundle.Name] = layerReflections;
			reflections?.Add( bundle.Name, layerReflections );
			if ( layerSounds is not null ) { prefabSounds[bundle.Name] = layerSounds; Sounds?.Add( bundle.Name, layerSounds ); }
			Scene.GetSystem<FrostbiteCloth>()?.SetFans( bundle.Name, layerWinds );
			if ( layerMoves.Count > 0 ) { timelineSounds[bundle.Name] = layerMoves; engines?.Add( bundle.Name, layerMoves ); }
			if ( layerExtras.Announcers.Count > 0 && Announcements ) { announcers[bundle.Name] = layerExtras.Announcers; engines?.Add( bundle.Name, layerExtras.Announcers ); }
			enlighten.AddLamps( bundle.Name, layerLights, l => l.Color * Brightness( l ) );
			for ( int i = 0; i < placements.Count; i++ )
			{
				var p = placements[i];
				queue.Add( new Pending { Bundle = bundle, Path = $"mount://{mount.Ident}/{p.Blueprint ?? p.Mesh}.vmdl", Transform = ToTransform( p.Transform ), Lightmapped = lightmapped ? i : -1, Variation = p.Variation, Channel = p.Channel, Group = p.Group, Door = Doors ? p.Door : null, Forbids = ModelTraversal.Known( p.Blueprint ) } );
			}
			foreach ( var p in cloths ) queue.Add( new Pending { Bundle = bundle, Path = $"mount://{mount.Ident}/{p.Blueprint}.vmdl", Transform = ToTransform( p.Transform ), Lightmapped = -1, Variation = p.Variation, Channel = p.Channel, Group = p.Group, Carrier = p.Carrier, World = p.Transform, Forbids = ModelTraversal.Known( p.Blueprint ) } );
			foreach ( var b in layerBoxes )
				if ( BoxLayers.Contains( b.Layer ) )
					queue.Add( new Pending { Bundle = bundle, Box = b, Transform = new Transform( MeshSetModelLoader.ToSbox( b.Transform.Translation ) * MeshSetModelLoader.MetresToUnits ) } );
			foreach ( var c in layerClimbs ) if ( !c.FreeClimb ) SpawnLadder( bundle.Root, c );
			// Faith's ladders and pipes (CatalystRails.cs): one holder per zone, registered while it is enabled; Sandbox's own player keeps the triggers
			if ( layerClimbs.Any( c => !c.FreeClimb ) )
			{
				var rails = new GameObject( bundle.Root, true, "ladders and pipes" ) { NetworkMode = NetworkMode.Never }.AddComponent<CatalystRails>();
				foreach ( var c in layerClimbs.Where( c => !c.FreeClimb ) ) rails.Add( MeshSetModelLoader.ToSbox( c.Bottom ) * MeshSetModelLoader.MetresToUnits, MeshSetModelLoader.ToSbox( c.Top ) * MeshSetModelLoader.MetresToUnits, MeshSetModelLoader.ToSbox( c.Normal ), c.Pipe, c.ExitAtStart, c.ExitAtEnd, c.SplineRadius );
			}
			// the free-climb lines (the climbing modules' rungs): one holder per zone, registered while it is enabled (CatalystFreeClimb.cs)
			if ( layerClimbs.Any( c => c.FreeClimb ) )
			{
				var holder = new GameObject( bundle.Root, true, "free climb lines" ) { NetworkMode = NetworkMode.Never }.AddComponent<CatalystFreeClimb>();
				foreach ( var c in layerClimbs.Where( c => c.FreeClimb ) ) holder.Add( MeshSetModelLoader.ToSbox( c.Bottom ) * MeshSetModelLoader.MetresToUnits, MeshSetModelLoader.ToSbox( c.Top ) * MeshSetModelLoader.MetresToUnits, c.SplineRadius );
			}
			// the characters this sub-level spawns, and their habitats' logic (Noah, Rebecca, Plastic ...)
			if ( LairCharacters && await Background.Run( () => Lair( mount.Frostbite, bundle.Name, transform ) ) is { } logic && !Stale( bundle ) && bundles.TryGetValue( bundle.Name, out var still ) && still == bundle )
			{ var h = bundle.Root.AddComponent<CatalystHabitats>( false ); (h.Graph, h.Mount, h.Level, h.Load) = (logic, mount, bundle.Name, blueprint => LoadModel( $"mount://{mount.Ident}/{blueprint}.vmdl" )); h.Enabled = true; }
			// the city's workers at their work (construction: welding, hammering, a foreman), each spot's prefab run as a little habitat (CatalystHabitats.Dress)
			if ( LairCharacters ) foreach ( var (prefab, at) in layerExtras.Workers )
			{
				var spot = await Background.Run( () => LogicGraph.Load( mount.Frostbite, prefab, at, Random.Shared.Next() ) ); if ( Stale( bundle ) ) break;
				var go = new GameObject( bundle.Root, true, "worker" ) { NetworkMode = NetworkMode.Never };
				var h = go.AddComponent<CatalystHabitats>( false ); (h.Graph, h.Mount, h.Level, h.Load, h.Dress) = (spot, mount, CatalystHabitats.WorkersAnimations, blueprint => LoadModel( $"mount://{mount.Ident}/{blueprint}.vmdl" ), CatalystHabitats.Workers); h.Enabled = true;
			}
			if ( SecurityCameras ) foreach ( var cam in layerExtras.Cameras )
			{
				var go = new GameObject( bundle.Root, true, "security camera" ) { NetworkMode = NetworkMode.Never };
				var c = go.AddComponent<CatalystSecurityCamera>( false ); (c.Data, c.Mount, c.Load) = (cam, mount, blueprint => LoadModel( $"mount://{mount.Ident}/{blueprint}.vmdl" )); c.Bright = Brightness; c.Enabled = true;
			}
			// the springboards' and swings' own arcs (PamCustomArcEntityData): one holder per zone, registered while it is enabled (CatalystArcs.cs)
			if ( layerExtras.Arcs.Count > 0 ) { var arcs = new GameObject( bundle.Root, true, "springboard arcs" ) { NetworkMode = NetworkMode.Never }.AddComponent<CatalystArcs>(); foreach ( var a in layerExtras.Arcs ) arcs.Add( a ); }
			// where the game switches some of Faith's moves off (PamMovementExclusionEntity.cs), one thing per volume under the zone
			if ( layerExtras.MovementExclusions.Count > 0 ) { var zones = new GameObject( bundle.Root, true, "movement exclusions" ) { NetworkMode = NetworkMode.Never }; foreach ( var v in layerExtras.MovementExclusions ) PamMovementExclusionEntity.Put( zones, v ); }
			// where she slides down slopes uncontrolled (PamUncontrollableSlideEntity.cs)
			if ( layerExtras.UncontrollableSlides.Count > 0 ) { var slides = new GameObject( bundle.Root, true, "uncontrollable slides" ) { NetworkMode = NetworkMode.Never }; foreach ( var v in layerExtras.UncontrollableSlides ) PamUncontrollableSlideEntity.Put( slides, v ); }
			// the corner poles, bars, beams and zip lines (PamGameSplineEntity.cs), and the ropes along them (PamGameSplineRenderEntity.cs)
			if ( layerExtras.Splines.Count > 0 ) { var splines = new GameObject( bundle.Root, true, "game splines" ) { NetworkMode = NetworkMode.Never }; foreach ( var s in layerExtras.Splines ) { var line = PamGameSplineEntity.Put( splines, s ); if ( s.Rope is { } rope ) PamGameSplineRenderEntity.Put( mount, line, rope ); } }
			if ( layerExtras.Balls.Count > 0 ) Balls[bundle.Name] = layerExtras.Balls;
			if ( StandingEffects ) Scene.GetSystem<CatalystEffects>()?.Put( mount, bundle.Name, layerExtras.Effects );
			Scene.GetSystem<CatalystEffects>()?.Exclude( bundle.Name, layerExtras.Exclusions );   // after Put, which clears the part
			if ( LampFlares ) foreach ( var f in layerExtras.Flares )
			{
				if ( f.Carrier is null ) { FrostbiteLamp.Put( mount, f.Flare, bundle.Root, ToTransform( f.On * f.Transform ) ); continue; }
				var rides = new GameObject( bundle.Root, true, "lamp" ) { NetworkMode = NetworkMode.Never, WorldTransform = ToTransform( f.Transform ).WithScale( 1 ) }; FrostbiteLamp.Put( mount, f.Flare, rides, ToTransform( f.On * f.Transform ) ); motions.Add( rides, f.Carrier, f.Transform );
			}
			foreach ( var l in layerLights )
				if ( RadiosityLights || !l.RadiosityOnly )
					queue.Add( new Pending { Bundle = bundle, Light = l, Transform = new Transform( MeshSetModelLoader.ToSbox( l.Transform.Translation ) * MeshSetModelLoader.MetresToUnits ) } );
			unsorted = true;
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Catalyst: {bundle.Name} failed to read: {ex.Message}" );
		}
		finally
		{
			bundle.Read = true;
		}
	}

	/// <summary>
	/// Walk the queue nearest first: start model builds (up to <see cref="ModelRequests"/> at once) and
	/// spawn placements whose model is ready, up to <paramref name="budget"/> per call.
	/// </summary>
	void Pump( Vector3 camera, int budget )
	{
		if ( unsorted ) SortQueue();
		int spawned = 0;
		for ( int i = 0; i < queue.Count && spawned < budget; )
		{
			var p = queue[i];
			if ( p.Box is { } box )
			{
				queue.RemoveAt( i );
				if ( p.Bundle.Root.IsValid() ) SpawnBox( p.Bundle.Root, box );
				spawned++;
				continue;
			}
			if ( p.Light is { } light )
			{
				queue.RemoveAt( i );
				if ( p.Bundle.Root.IsValid() ) SpawnLight( p.Bundle.Root, light );
				spawned++;
				continue;
			}
			// a mirrored placement (ToTransform folds the reflection onto a negative Y scale) is drawn by the model's mirrored copy
			bool mirror = p.Transform.Scale.y < 0; string key = mirror ? p.Path + "|mirrored" : p.Path;
			if ( !models.TryGetValue( key, out var task ) )
			{
				if ( modelsInFlight >= ModelRequests ) { i++; continue; }
				models[key] = task = LoadModel( p.Path, mirror );
			}
			if ( !task.IsCompleted ) { i++; continue; }

			queue.RemoveAt( i );
			var model = task.IsCompletedSuccessfully ? task.Result : null;
			if ( model is null || model.IsError || !p.Bundle.Root.IsValid() ) continue;

			p.Bundle.Models.Add( key );
			var go = new GameObject( p.Bundle.Root, true, model.ResourceName ) { NetworkMode = NetworkMode.Never, WorldTransform = Unmirrored( p.Transform ) };
			var renderer = go.AddComponent<ModelRenderer>();
			renderer.Model = model;
			if ( p.Variation != 0 ) Variations.Apply( mount, renderer, p.Variation ); LiftedMaterials.Settle( mount, renderer );
			if ( p.Group != 0 ) fittings.Add( new( renderer, p.Group ) );
			if ( p.Channel is { } channel ) { if ( films is null ) screens.Add( (renderer, channel) ); else films.Add( renderer, channel ); }
			if ( p.Lightmapped >= 0 ) enlighten?.Spawned( p.Bundle.Name, p.Lightmapped, renderer );
			Scene.GetSystem<FrostbiteCloth>()?.Add( renderer );
			if ( Collision && (model.Physics?.Parts?.Count ?? 0) > 0 )
			{
				var collider = go.AddComponent<ModelCollider>();
				collider.Model = model;
				collider.Static = p.Carrier is null && p.Door is null;
				if ( p.Forbids.Any ) { var f = go.AddComponent<PamStaticModelEntity>(); (f.CantClimb, f.CantStand, f.CantVault, f.CantWallrun) = (p.Forbids.CantClimb, p.Forbids.CantStand, p.Forbids.CantVault, p.Forbids.CantWallrun); }
				if ( p.Door is { } door && !mirror ) PamAntDrivenMeshPartsEntity.Hang( go, mount, door );
			}
			if ( p.Carrier is not null ) motions.Add( go, p.Carrier, p.World );
			spawned++;
		}
	}

	/// <summary>How long a model stays loaded once no part of the city that stands has it any more, seconds: a player may turn round.</summary>
	[ConVar( "mec_keep_seconds", Saved = true )] public static float KeepSeconds { get; set; } = 30;

	readonly Dictionary<string, double> unused = new( StringComparer.OrdinalIgnoreCase );
	RealTimeUntil nextClearing = 5;

	/// <summary>Let go of the models nothing uses. With the last hold on one go its materials and their textures.</summary>
	void LetGo()
	{
		if ( nextClearing > 0 ) return;
		nextClearing = 5; double now = RealTime.Now;
		var used = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var b in bundles.Values ) used.UnionWith( b.Models );
		foreach ( var p in queue ) if ( p.Path is not null ) used.Add( p.Path );
		foreach ( var (path, task) in models.ToList() )
		{
			if ( used.Contains( path ) || !task.IsCompleted ) { unused.Remove( path ); continue; }
			if ( !unused.TryGetValue( path, out double since ) ) unused[path] = now;
			else if ( now - since > KeepSeconds ) { models.Remove( path ); unused.Remove( path ); }
		}
	}

	/// <summary>Nearest to <see cref="focus"/> first.</summary>
	void SortQueue()
	{
		for ( int i = 0; i < queue.Count; i++ )
		{
			var p = queue[i];
			p.Distance = p.Transform.Position.Distance( focus );
			queue[i] = p;
		}
		queue.Sort( ( a, b ) => a.Distance.CompareTo( b.Distance ) );
		unsorted = false;
	}

	/// <summary>
	/// A layer light as an s&amp;box light, converted as me_glass's LayerLoader does: brightness folded
	/// into the colour (intensity x unit scale), reach in units, spot and rect lights aimed along MINUS
	/// their forward axis, full-cone angles halved, Rectangular rect lights as a 90 degree cone.
	/// Registered with its batch group so the clock can switch it.
	/// </summary>
	void SpawnLight( GameObject parent, LightPlacement l )
	{
		var m = l.Transform;
		var up = MeshSetModelLoader.ToSbox( new SysVec3( m.M21, m.M22, m.M23 ) ).Normal;
		var forward = MeshSetModelLoader.ToSbox( new SysVec3( m.M31, m.M32, m.M33 ) ).Normal;
		var go = new GameObject( parent, true, $"{l.Kind} light (group {l.Group})" )
		{ NetworkMode = NetworkMode.Never,
			WorldPosition = MeshSetModelLoader.ToSbox( m.Translation ) * MeshSetModelLoader.MetresToUnits,
			WorldRotation = Rotation.LookAt( -forward, up ),
		};

		float brightness = Brightness( l );
		var tint = l.RadiosityOnly && RadiosityColorScale ? l.RadiosityColorScale : SysVec3.One;
		var color = new Color( l.Color.X * tint.X * brightness, l.Color.Y * tint.Y * brightness, l.Color.Z * tint.Z * brightness, 1 );
		float radius = MathF.Max( l.AttenuationRadius, 0.01f ) * MeshSetModelLoader.MetresToUnits * (l.RadiosityOnly ? RadiosityRangeScale : 1f);

		Light light;
		if ( l.Kind == LightKind.Sphere )
		{
			var point = go.AddComponent<PointLight>();
			point.Radius = radius;
			light = point;
		}
		else
		{
			var spot = go.AddComponent<SpotLight>();
			spot.Radius = radius;
			float outer = l.Kind == LightKind.Rect && l.RectangularShape ? 90f : l.OuterAngle * 0.5f;
			spot.ConeOuter = Math.Clamp( outer, 0f, 89f );
			// radiosity-only: no inner cone, the bounce has no hard core (user's me_glass recipe)
			spot.ConeInner = l.RadiosityOnly ? 0f : Math.Clamp( l.InnerAngle * 0.5f, 0f, spot.ConeOuter );
			light = spot;
		}
		light.LightColor = color;
		light.Shadows = false; if ( l.CastShadows && !l.RadiosityOnly ) shadowLights.Add( (light, (l.ShadowCull > 0 ? l.ShadowCull : 20) * MeshSetModelLoader.MetresToUnits) );
		// radiosity-only: diffuse only - bounce throws no highlights (user's me_glass recipe)
		if ( l.RadiosityOnly ) light.Contribution = Light.LightContribution.Diffuse;
		if ( l.Carrier is not null ) motions.Hang( go, l.Carrier );
		liveLights.Add( (light, color, l.Group, l.RadiosityOnly, l.Drive, brightness) );
		ApplyGroup( light, color, l.Group, l.RadiosityOnly, l.Drive, brightness );
	}

	// ---- vistas (memory: frosty-mec-zone-streaming) ----

	/// <summary>
	/// Low-detail stand-ins for building zones that are not loaded. Zone i's vista shows when the camera's
	/// zone is in entry i's ring and zone i itself is not standing (fully placed); shown on top of a built
	/// zone they sit inside the real buildings. Which way the ring reads is not settled by the data (70%
	/// symmetric); this is the reading me_glass uses.
	/// </summary>
	[Property] public bool Vistas { get; set; } = true;

	VistaSet vistaSet;
	ZoneStreamer vistaControl;
	readonly Dictionary<int, GameObject> vistaRoots = new();

	void UpdateVistas( SysVec3 frostbite )
	{
		if ( !Vistas ) return;
		if ( vistaSet is null )
		{
			vistaSet = mount.VistaSets.FirstOrDefault( v => streamers.Any( s => s.InstanceGuid == v.ControlEntity ) );
			vistaControl = vistaSet is null ? null : streamers.First( s => s.InstanceGuid == vistaSet.ControlEntity );
			if ( vistaSet is null ) { Vistas = false; return; }
		}

		var zone = vistaControl.Locate( frostbite );
		if ( zone is null ) return; // outside the grid: leave the vistas as they are

		// a zone stands once its bundle is read and nothing of it is left in the queue
		var stillQueued = queue.Select( p => p.Bundle ).ToHashSet();
		bool Standing( int i ) => vistaControl.Zones[i].Bundle is { } b && bundles.TryGetValue( b, out var bundle ) && bundle.Read && !stillQueued.Contains( bundle );

		for ( int i = 0; i < vistaSet.Zones.Count && i < vistaControl.Zones.Count; i++ )
		{
			var (ring, objects) = vistaSet.Zones[i];
			if ( objects.Count == 0 ) continue;
			bool show = ring.Contains( zone.Index ) && !Standing( i );
			if ( vistaRoots.TryGetValue( i, out var root ) )
			{
				if ( root.IsValid() ) root.Enabled = show;
				if ( !ring.Contains( zone.Index ) ) { if ( root.IsValid() ) root.Destroy(); vistaRoots.Remove( i ); }   // far off: its models may go
				continue;
			}
			if ( !show ) continue;
			root = new GameObject( GameObject, true, $"vista {vistaControl.Zones[i].Bundle ?? i.ToString()}" ) { NetworkMode = NetworkMode.Never };
			vistaRoots[i] = root;
			_ = SpawnVista( root, objects );
		}
	}

	async Task SpawnVista( GameObject root, List<(string Blueprint, SysMatrix Transform)> objects )
	{
		foreach ( var (blueprint, transform) in objects )
		{
			var placed = ToTransform( transform * vistaControl.Transform );
			var model = await LoadModel( $"mount://{mount.Ident}/{blueprint}.vmdl", placed.Scale.y < 0 );
			if ( !root.IsValid() ) return;
			if ( model is null || model.IsError ) continue;
			var go = new GameObject( root, true, model.ResourceName ) { NetworkMode = NetworkMode.Never, WorldTransform = Unmirrored( placed ) };
			go.AddComponent<ModelRenderer>().Model = model; // render only: vista blueprints carry no Havok data
		}
	}

	/// <summary>
	/// A layer collision volume as a static, invisible box collider. HalfExtents run along Frostbite's
	/// right, up, forward; in s&amp;box those are local Y, Z, X (the (x,y,z) -> (z,x,y) mapping).
	/// </summary>
	void SpawnBox( GameObject parent, CollisionBox b )
	{
		var m = b.Transform;
		var up = MeshSetModelLoader.ToSbox( new SysVec3( m.M21, m.M22, m.M23 ) ).Normal;
		var forward = MeshSetModelLoader.ToSbox( new SysVec3( m.M31, m.M32, m.M33 ) ).Normal;
		var go = new GameObject( parent, true, $"collision box ({b.Layer})" )
		{ NetworkMode = NetworkMode.Never,
			WorldPosition = MeshSetModelLoader.ToSbox( m.Translation ) * MeshSetModelLoader.MetresToUnits,
			WorldRotation = Rotation.LookAt( forward, up ),
		};
		var collider = go.AddComponent<BoxCollider>();
		go.Tags.Add( Invisible );
		collider.Scale = new Vector3( b.HalfExtents.Z, b.HalfExtents.X, b.HalfExtents.Y ) * 2 * MeshSetModelLoader.MetresToUnits;
		collider.Surface = mount.GetSurface( b.Material );
		collider.Static = true;
		if ( b.Pam ) { var f = go.AddComponent<PamOBBCollisionEntity>(); (f.CantStand, f.CantClimb, f.CantVault, f.CantWallrun) = (b.CantStand, b.CantClimb, b.CantVault, b.CantWallrun); }
	}

	// lamps whose own glow goes on and off with their light group, and what they wear for it
	sealed record Fitting( ModelRenderer Renderer, int Group ) { public readonly List<Material> Worn = new(); }
	readonly List<Fitting> fittings = new();
	readonly Dictionary<int, float> glowing = new();
	TimeUntil nextFitting;

	void UpdateFittings()
	{
		float Share( int group ) => timeOfDay?.GroupMultiplier( group, seconds ) ?? 1;
		if ( nextFitting )
		{
			// their materials come one by one, as the shaders get ready
			nextFitting = 1; fittings.RemoveAll( f => !f.Renderer.IsValid() ); var slots = new Dictionary<Model, Material[]>();
			foreach ( var f in fittings )
			{
				if ( f.Renderer.Model is not { } model ) continue; if ( !slots.TryGetValue( model, out var materials ) ) slots[model] = materials = model.Materials.ToArray();
				for ( int i = 0; i < materials.Length; i++ )
				{
					if ( LiftedMaterials.Dimmed( f.Renderer.Materials.GetOverride( i ) ?? materials[i], f.Group ) is not { } own ) continue;
					LiftedMaterials.Set( own, LiftedMaterials.Dimmer, new Vector4( Share( f.Group ) ) ); f.Renderer.Materials.SetOverride( i, own ); f.Worn.Add( own );
				}
			}
		}
		foreach ( var group in fittings.GroupBy( f => f.Group ) )
		{
			float k = Share( group.Key ); if ( glowing.TryGetValue( group.Key, out var was ) && MathF.Abs( k - was ) < 0.001f ) continue;
			glowing[group.Key] = k; foreach ( var m in group.SelectMany( f => f.Worn ).Distinct() ) LiftedMaterials.Set( m, LiftedMaterials.Dimmer, new Vector4( k ) );
		}
	}

	void ApplyGroup( Light light, Color color, int group, bool bounceOnly, LightDrive drive = null, float bright = 1 )
	{
		float k = timeOfDay?.GroupMultiplier( group, seconds ) ?? 1;
		// with the real bounce light on, its lights light only that; as visible lights they are stand-ins for it
		light.Enabled = k > 0.001f && !(bounceOnly && Enlighten && LampBounce) && (drive is null || drive.Running( seconds ));
		if ( !light.Enabled ) return;
		// the club's: coloured by its timeline, as bright as the music's beat has it; a beat of nothing leaves it on but dark
		if ( drive is not null ) { if ( drive.ColourAt( Time.Now ) is { } c ) color = new Color( c.X * bright, c.Y * bright, c.Z * bright, 1 ); k *= drive.Factor( Beat( drive ) ); }
		light.LightColor = new Color( color.r * k, color.g * k, color.b * k, 1 );
	}

	/// <summary>What the sound a light is wired to gives it now (the club's beat); null while that sound is not playing.</summary>
	internal override float? Beat( LightDrive drive ) => drive?.Beat is Announcer a && VehicleSounds && Announcements ? engines?.Beat( a, drive.Output ) : null;
	/// <summary>Seconds of the day.</summary>
	internal override float Clock => seconds;

	/// <summary>Advance the clock, re-apply every light's batch-group multiplier, place the sun or moon.</summary>
	void TickTimeOfDay()
	{
		if ( timeOfDay is null ) return;
		if ( seconds < 0 ) seconds = timeOfDay.DefaultTime;
		if ( !PauseTime )
			seconds = (seconds + Time.Delta * timeOfDay.Rate( seconds ) * TimeScale) % 86400f;

		if ( !nextLightUpdate ) return;
		nextLightUpdate = 0.1f;

		liveLights.RemoveAll( x => !x.Light.IsValid() ); shadowLights.RemoveAll( x => !x.Light.IsValid() );
		if ( Scene.Camera is { } viewer ) foreach ( var (light, near) in shadowLights ) { bool casts = LightShadows && light.Enabled && light.WorldPosition.Distance( viewer.WorldPosition ) < near; if ( light.Shadows != casts ) light.Shadows = casts; }
		foreach ( var (light, color, group, bounceOnly, drive, bright) in liveLights )
			ApplyGroup( light, color, group, bounceOnly, drive, bright );
		UpdateFittings();

		// Sun by day, moon by night, on the scene's directional light.
		UpdateSky();

		var sun = Scene.GetAllComponents<DirectionalLight>().FirstOrDefault();
		if ( sun is null ) return;
		var sunDir = timeOfDay.SunDirection( seconds );
		float outdoor = timeOfDay.OutdoorLightScale.Evaluate( seconds / 3600f );
		// Catalyst's outdoor light: SunIntensity 200 x the outdoor-light curve, which is exactly 0 from 17:45 to
		// 06:15. The celestial logic sends MoonIntensity to the SKY's Light2 (its outputs are wired to
		// Light2RotX/RotY/Intensity), not to the surfaces, so nights have no directional light at all: they are
		// lit by lamps, emissives and Enlighten. (A moon directional here made nights look like daylight once
		// exposure was Catalyst's, user report 2026-12-14.)
		float strength = (sunDir.Y > 0 ? timeOfDay.SunIntensity * outdoor : 0) * IlluminanceToSbox * unitScale;
		var tint = SunTint;
		sun.WorldRotation = Rotation.LookAt( -MeshSetModelLoader.ToSbox( sunDir ) );
		sun.LightColor = new Color( tint.x * strength, tint.y * strength, tint.z * strength, 1 );
		// the game's sun shadows: four cascades, split 0.88 of the way from even to logarithmic (WorldRenderSettings ShadowmapSliceCount,
		// ShadowmapSliceSchemeWeight, read live by the MEC Cinematic Tool); their reach (125 m in the city) is not set here yet
		if ( sun.ShadowCascadeCount != 4 ) sun.ShadowCascadeCount = 4;
		if ( MathF.Abs( sun.ShadowCascadeSplitRatio - 0.88f ) > 0.001f ) sun.ShadowCascadeSplitRatio = 0.88f;
		if ( SunShadowReach && cameraValues?.GetValueOrDefault( "SunShadowmapViewDistance" ) is { Length: > 0 } reach && reach[0] > 0 ) ShadowReach( reach[0] * MeshSetModelLoader.MetresToUnits );
		else ShadowReachBack();
		// Ambient: the sky's own radiance, cosine-weighted over the hemisphere (white floor = irradiance / pi,
		// which is what s&box's ambient takes). The game zeroes its flat ambient under Enlighten; here the mount's own light replaces it on
		// light-mapped surfaces and inside the probes (s&box weighs probes over it), so it only lights what lies beyond those.
		sun.SkyColor = new Color( skyAmbient.x, skyAmbient.y, skyAmbient.z, 1 );
		if ( skyMaterial is null && Scene.GetAllComponents<SkyBox2D>().FirstOrDefault() is { } sky )
			sky.Tint = Color.Lerp( new Color( 0.03f, 0.04f, 0.08f ), Color.White, Math.Clamp( outdoor / 0.6f, 0, 1 ) );
	}

	// ---- physical sky (memory: catalyst-physical-sky) ----

	/// <summary>Replace the skybox with Catalyst's physical sky, fed from the blended time-of-day keyframes.</summary>
	[Property, Group( "Sky" )] public bool PhysicalSky { get; set; } = true;
	/// <summary>Metres added to the camera height for the atmosphere (the city's streets sit near y = 0).</summary>
	[Property, Group( "Sky" )] public float GroundAltitude { get; set; } = 0;

	public const string SkyShader = "shaders/mec/sky.shader";
	static readonly string[] SkyFields =
	{
		"RayleighScatteringCoefficient", "RayleighScatteringCoefficientScale", "UseOzone", "MieScatteringCoefficient", "MieG", "ScaleHeightRayleigh", "ScaleHeightMie",
		"RayleighExtinctionCoefficientRelation", "MieExtinctionCoefficientRelation", "OzonePercentage",
		"LuminanceScale", "SunSize", "EarthRadius", "AtmosphereRadius",
		// used by the fog
		"RayleighPolarization", "MiePolarization", "AerialPerspectiveScale", "FogStartDistance",
		"HeightFogColorMult", "HeightFogColorAdd", "MinHeightFogTransmittance",
	};
	// The sky's two lights are not the keyframes' business: ve_tod_sunrotation lies over all of them (priority 30) and
	// overrides every field of both, so noon's Light1Color of 500 is never seen. Its own values, and the fields the sun and
	// moon logic drives at runtime in SkyLights().
	static readonly string[] SkyLightFields = { "Light1Color", "Light2Color", "UseLightSource2", "Light1TakesColorFromOutdoorLight" };
	Dictionary<string, float[]> skyLightValues;
	// ve_tod_sunrotation's outdoor light (sun colour, disc) and ve_tod_posteffects' tonemap (priority 25,
	// overriding every time-of-day keyframe: FilmicAD, auto exposure clamped to EV -6..16)
	static readonly string[] OutdoorFields = { "SunColor", "SunDiskIntensity", "SunAngularRadius" };
	static readonly string[] TonemapFields =
	{
		"AutomaticExposure", "ExposureCompensation", "MinEV", "MaxEV", "EV", "DarkAdaptationTime", "LightAdaptationTime",
		"SpotMeterScale", "AutoExposureDarkestExclude", "AutoExposureBrightestExclude", "ClampEV", "AutoExposureLowerThreshold", "AutoExposureHigherThreshold",
		"GaussianClamp", "GaussianSharpness",
		"BlackIn", "WhiteIn", "BlackOut", "WhiteOut", "WhiteLevel", "WhiteClip", "LensDirtBias", "LensDirtFactor",
	};
	static readonly string[] VignetteFields = { "Enable", "Scale", "Exponent", "Opacity", "Color" };
	static readonly string[] CorrectionFields = { "Brightness", "Contrast", "Saturation" };
	Dictionary<string, float[]> vignetteValues;
	readonly Dictionary<string, Texture> cubes = new();
	Dictionary<string, float[]> outdoorValues, tonemapValues;
	// of the hours; ve_tod_posteffects lies above them with the method, the direction, the clamp and the dirt
	static readonly string[] BloomFields = Enumerable.Range( 1, 5 ).SelectMany( n => new[] { $"Gaussian{n}Weight", $"Gaussian{n}Color" } ).Append( "BloomScale" ).Append( "LensDirtExponent" ).ToArray();
	static readonly string[] ReflectionFields = { "Enable", "InnerColor", "OuterColor", "MixStart", "MixStop", "InputExponent", "InputScale", "MaxOpacity", "Scale", "DistortionFactor", "TransposeReflection" };
	Dictionary<string, float[]> bloomValues;
	Texture lensDirt;
	/// <summary>
	/// The sunlight's own colour. With the physical sky the renderer takes the sun from the sky's Light1, and from Outdoor light's
	/// SunColor only when Light1TakesColorFromOutdoorLight says so (the MEC Cinematic Tool's notes, read live: off in the city, so
	/// white, not Outdoor light's (1, 0.971, 0.914)).
	/// </summary>
	Vector3 SunColor => skyLightValues?.GetValueOrDefault( "Light1TakesColorFromOutdoorLight" ) is { Length: > 0 } takes && takes[0] >= 0.5f || !PhysicalSky ? OutdoorSunColor
		: skyLightValues?.GetValueOrDefault( "Light1Color" ) is { Length: >= 3 } l ? new Vector3( l[0], l[1], l[2] ) : Vector3.One;
	Vector3 OutdoorSunColor => outdoorValues?.GetValueOrDefault( "SunColor" ) is { Length: >= 3 } c ? new Vector3( c[0], c[1], c[2] ) : DefaultSunColor;
	/// <summary>
	/// The sunlight's colour on the ground. Frostbite's artists give the strength it has with the sun overhead, and the air takes its
	/// share for where it stands (Hillaire 2016, 4.1): low sun is dim and red.
	/// </summary>
	Vector3 SunTint => sky?.Now is { } s && SunThroughAir ? SunColor * new Vector3( s.SunShare.X, s.SunShare.Y, s.SunShare.Z ) : SunColor;
	/// <summary>Sunlight takes the colour of the air it comes through.</summary>
	[Property, Group( "Sky" )] public bool SunThroughAir { get; set; } = true;
	FrostbiteSky sky;
	NightSky night;
	CloudLayers clouds;
	Texture[] cloudPictures;
	/// <summary>The clouds of the level.</summary>
	[Property, Group( "Sky" )] public bool Clouds { get; set; } = true;
	/// <summary>How fast they drift; 1 is the game's own speed, 0 holds them.</summary>
	[Property, Group( "Sky" ), Range( 0, 10 )] public float CloudDrift { get; set; } = 1;
	Texture stars, starPicture, moonPicture;
	float CameraAltitude => (Scene.Camera is { } c ? c.WorldPosition.z / MeshSetModelLoader.MetresToUnits : 0) + GroundAltitude;
	Vector3 skyAmbient;
	TimeUntil nextAmbient;
	VisualEnvironmentBlend skyBlend;
	Material skyMaterial;

	void UpdateSky()
	{
		if ( timeOfDay is null ) return;
		skyBlend ??= VisualEnvironmentBlend.Read( mount.Frostbite, timeOfDay.Asset );
		if ( skyBlend.Keyframes.Count == 0 ) return;

		skyValues = skyBlend.Evaluate( "SkyComponentData", seconds / 3600f, SkyFields );
		fogValues = skyBlend.Evaluate( "FogComponentData", seconds / 3600f, FogFields );
		// what the bloom looks like per time of day; how strong it is has a curve of its own (BloomNow)
		bloomValues = skyBlend.Evaluate( "TonemapComponentData", seconds / 3600f, BloomFields );
		if ( outdoorValues is null && tonemapValues is null )
		{
			var dir = timeOfDay.Asset[..(timeOfDay.Asset.LastIndexOf( '/' ) + 1)];
			skyLightValues = VisualEnvironmentBlend.ReadComponent( mount.Frostbite, dir + "ve_tod_sunrotation", "SkyComponentData", SkyLightFields ) ?? new();
			outdoorValues = VisualEnvironmentBlend.ReadComponent( mount.Frostbite, dir + "ve_tod_sunrotation", "OutdoorLightComponentData", OutdoorFields ) ?? new();
			cameraValues = VisualEnvironmentBlend.ReadComponent( mount.Frostbite, dir + "ve_tod_sunrotation", "CameraParamsComponentData", CameraFields ) ?? new();
			tonemapValues = VisualEnvironmentBlend.ReadComponent( mount.Frostbite, dir + "ve_tod_posteffects", "TonemapComponentData", TonemapFields ) ?? new();
			postAnimated = VisualEnvironmentBlend.Animated( mount.Frostbite, timeOfDay.Asset, dir + "ve_tod_posteffects" );
			celestialAnimated = VisualEnvironmentBlend.Animated( mount.Frostbite, timeOfDay.Asset, dir + "ve_tod_sunrotation" );
			try { night = NightSky.Read( mount.Frostbite, dir + "ve_tod_sunrotation" ); if ( night is not null ) night.Axis = SysVec3.Normalize( timeOfDay.RotationPlaneNormal ); } catch ( Exception ex ) { Log.Warning( $"Catalyst: stars and moon: {ex.Message}" ); }
			try { clouds = CloudLayers.Read( mount.Frostbite, Level ); } catch ( Exception ex ) { Log.Warning( $"Catalyst: clouds: {ex.Message}" ); }
			vignetteValues = VisualEnvironmentBlend.ReadComponent( mount.Frostbite, dir + "ve_tod_posteffects", "VignetteComponentData", VignetteFields ) ?? new();
		}
		UpdateGrade();
		var lit = SkyLights();
		(sky ??= new()).Update( AtmosphereParams.From( skyValues ), CameraAltitude, lit.Dir1, lit.Dir2 );
		UpdateFlare();
		UpdateFogValues();
		UpdateAmbient();
		UpdateShaderGlobals();
		if ( !PhysicalSky ) return;

		if ( skyMaterial is null )
		{
			skyMaterial = Material.Create( "catalyst_sky", SkyShader );
			if ( Scene.GetAllComponents<SkyBox2D>().FirstOrDefault() is { } box )
			{
				box.SkyMaterial = skyMaterial;
				box.Tint = Color.White;
			}
		}

		var v = skyValues;
		float F( string name, float fallback ) => v.GetValueOrDefault( name ) is { Length: > 0 } a ? a[0] : fallback;
		var now = sky.Now; var air = now.Atmosphere.Air;
		Scene.RenderAttributes.Set( "SkyStrip", sky.Strip );
		skyMaterial.Set( "g_flHorizonCos", now.Atmosphere.Horizon( now.Altitude ) );
		skyMaterial.Set( "g_flMieG", air.MieG );
		skyMaterial.Set( "g_vRayleighFilter", new Vector3( air.RayleighFilter.X, air.RayleighFilter.Y, air.RayleighFilter.Z ) );
		skyMaterial.Set( "g_vMieFilter", new Vector3( air.MieFilter.X, air.MieFilter.Y, air.MieFilter.Z ) );
		skyMaterial.Set( "g_flIntensity", F( "LuminanceScale", 1 ) * unitScale );
		skyMaterial.Set( "g_flSunSize", F( "SunSize", 0.004f ) );

		var l = SkyLights();
		skyMaterial.Set( "g_vSunDirection", MeshSetModelLoader.ToSbox( l.Dir1 ) );
		skyMaterial.Set( "g_vSunColor", l.Color1 );
		skyMaterial.Set( "g_vSunDisc", l.Color1 * SunDiscRadiancePerColour() * unitScale );
		UpdateNight();
		UpdateClouds();
		skyMaterial.Set( "g_vMoonDirection", MeshSetModelLoader.ToSbox( l.Dir2 ) );
		skyMaterial.Set( "g_vMoonColor", l.Color2 );
	}

	/// <summary>The clouds for this moment, in the sky's shader: where they lie, and what light reaches them up there.</summary>
	void UpdateClouds()
	{
		cloudPictures ??= clouds is null ? Array.Empty<Texture>() : clouds.Layers.Take( 2 ).Select( l => mount.LoadTexture( l.Texture ) ).Append( clouds.Mask is null ? Texture.White : mount.LoadTexture( clouds.Mask ) ).ToArray();
		for ( int i = 0; i < 2; i++ )
		{
			int n = i + 1;
			if ( !Clouds || clouds is null || i >= clouds.Layers.Count || cloudPictures[i] is not { } picture ) { skyMaterial.Set( $"g_vCloudPlace{n}", new Vector4( 1, 0, 0, 0 ) ); Scene.RenderAttributes.Set( "SkyCloud" + n, Texture.Black ); continue; }
			var l = clouds.Layers[i]; var atmosphere = sky.Now.Atmosphere; var lights = SkyLights();
			Scene.RenderAttributes.Set( "SkyCloud" + n, picture );
			skyMaterial.Set( $"g_vCloudPlace{n}", new Vector4( MathF.Cos( l.Turn ), MathF.Sin( l.Turn ), l.Tile, l.Alpha ) );
			skyMaterial.Set( $"g_vCloudLook{n}", new Vector4( CloudDrift * l.Speed, l.Phase, 0, 0 ) );
			// light from outside as it gets up there, spread over all directions; the phase is the shader's
			Vector3 Back( Vector3 light, SysVec3 towards ) { var t = atmosphere.Through( l.Altitude, towards.Y ); return light * new Vector3( t.X, t.Y, t.Z ) * new Vector3( clouds.SunColor.X, clouds.SunColor.Y, clouds.SunColor.Z ) * (l.Albedo / (4 * MathF.PI)) * unitScale; }
			skyMaterial.Set( $"g_vCloudSun{n}", Back( lights.Color1, lights.Dir1 ) );
			skyMaterial.Set( $"g_vCloudMoon{n}", Back( lights.Color2, lights.Dir2 ) );
			skyMaterial.Set( $"g_vCloudSky{n}", skyAmbient * l.Albedo );
		}
		Scene.RenderAttributes.Set( "SkyCloudMask", cloudPictures.Length > 0 && cloudPictures[^1] is { } mask ? mask : Texture.White );
	}

	/// <summary>The stars and the moon for this moment, in the sky's shader.</summary>
	void UpdateNight()
	{
		if ( night is null ) return;
		static Vector3 Sb( SysVec3 v ) => MeshSetModelLoader.ToSbox( v );
		static Vector3 C( SysVec3 v ) => new( v.X, v.Y, v.Z );
		if ( !stars.IsValid() )
		{
			stars = Texture.Create( NightSky.Cells * NightSky.Cells, NightSky.Deep, ImageFormat.RGBA32323232F ).WithName( "catalyst_stars" ).WithDynamicUsage().Finish();
			stars.Update<Vector4>( night.Table().Select( x => new Vector4( x.X, x.Y, x.Z, x.W ) ).ToArray() );
			if ( night.StarTexture is not null && mount.LoadTexture( night.StarTexture ) is { } picture ) { starPicture = picture; skyMaterial.Set( "g_flStarWidth", (float)picture.Width / night.StarGrid ); }
			else night.StarTint = default;
			if ( night.MoonTexture is not null && mount.LoadTexture( night.MoonTexture ) is { } moon ) { moonPicture = moon; skyMaterial.Set( "g_flMoonWidth", (float)moon.Width ); }
			else night.MoonTint = default;
			skyMaterial.Set( "g_flStarGrid", (float)night.StarGrid );
		}
		// on the scene: the sky does not take textures of its material's own
		Scene.RenderAttributes.Set( "SkyStars", stars );
		if ( starPicture is not null ) Scene.RenderAttributes.Set( "SkyStarPicture", starPicture );
		if ( moonPicture is not null ) Scene.RenderAttributes.Set( "SkyMoonPicture", moonPicture );
		var turned = night.Turned( seconds );
		skyMaterial.Set( "g_vStarsX", Sb( SysVec3.Transform( SysVec3.UnitX, turned ) ) ); skyMaterial.Set( "g_vStarsY", Sb( SysVec3.Transform( SysVec3.UnitY, turned ) ) ); skyMaterial.Set( "g_vStarsZ", Sb( SysVec3.Transform( SysVec3.UnitZ, turned ) ) );
		skyMaterial.Set( "g_vStarTint", C( night.StarTint ) * unitScale ); skyMaterial.Set( "g_vMoonTint", C( night.MoonTint ) * unitScale );
		var (at, right, up) = night.Moon( seconds ); var scale = night.MoonScale;
		if ( celestialAnimated?.GetValueOrDefault( "SkyCelestialSingleComponentData.Scale" ) is { Length: 2 } size ) scale = new( size[0].Evaluate( seconds / 36f ), size[1].Evaluate( seconds / 36f ) );
		skyMaterial.Set( "g_vMoonAt", Sb( at ) ); skyMaterial.Set( "g_vMoonRight", Sb( right ) / MathF.Max( scale.X, 1e-4f ) ); skyMaterial.Set( "g_vMoonUp", Sb( up ) / MathF.Max( scale.Y, 1e-4f ) );
	}

	/// <summary>
	/// Sun-disc radiance per unit of the sky's Light1 colour: OutdoorLight's SunDiskIntensity spread over the
	/// disc's solid angle (pi r^2, r = SunAngularRadius). The data's inputs; the formula is ours.
	/// </summary>
	float SunDiscRadiancePerColour()
	{
		float O( string n, float d ) => outdoorValues?.GetValueOrDefault( n ) is { Length: > 0 } a ? a[0] : d;
		float r = O( "SunAngularRadius", 0.29f ) * MathF.PI / 180f;
		return O( "SunDiskIntensity", 0.0025f ) / (MathF.PI * r * r);
	}

	/// <summary>
	/// What lights the sky and the fog: the sun and the moon, all day and all night. The celestial logic gives the sky's
	/// Light1 the sun's direction and SunIntensity (200) and Light2 the moon's and MoonIntensity (3), through
	/// ve_tod_sunrotation, over every keyframe. How dark dawn and dusk are is left to the atmosphere: at 06:15 and 17:45,
	/// when the street lamps switch, the sun stands three degrees up. White (Light1TakesColorFromOutdoorLight is off). With it the noon zenith is (1.2, 2.5, 4.9), the fog
	/// colour set for noon (0.7, 2.4, 5.0).
	/// The logic also drives the sky's OutdoorLightScale, the curve that is 0 until 06:15 and 0.6 by day. It is read here as
	/// what its name says, the sky's share in the outdoor light - the sun on the ground, where the mount applies it - and
	/// not as the sky's own brightness: that would leave the sky black at the moment the lamps go out.
	/// </summary>
	(Vector3 Color1, SysVec3 Dir1, Vector3 Color2, SysVec3 Dir2) SkyLights()
	{
		Vector3 V( string n ) => skyLightValues?.GetValueOrDefault( n ) is { Length: >= 3 } a ? new Vector3( a[0], a[1], a[2] ) : Vector3.One;
		bool moon = skyLightValues?.GetValueOrDefault( "UseLightSource2" ) is not { Length: > 0 } use || use[0] >= 0.5f;
		return (V( "Light1Color" ) * timeOfDay.SunIntensity, timeOfDay.SunDirection( seconds ),
			moon ? V( "Light2Color" ) * timeOfDay.MoonIntensity : Vector3.Zero, timeOfDay.MoonDirection( seconds ));
	}

	Dictionary<string, FbKeyCurve[]> shaderParamTracks;

	/// <summary>
	/// Global shader parameters the time-of-day timeline animates (VE_ToD_Windows): ToD_Windows (its .y is
	/// the share of lit windows), ToD_EmissiveMultiplier, skyVis_addValue. Set on the scene for every shader.
	/// </summary>
	void UpdateShaderGlobals()
	{
		if ( shaderParamTracks is null )
		{
			try { shaderParamTracks = VisualEnvironmentBlend.ShaderParamTracks( mount.Frostbite, timeOfDay.Asset ); }
			catch ( Exception ex ) { Log.Warning( $"Catalyst: time-of-day shader parameters: {ex.Message}" ); shaderParamTracks = new(); }
		}
		float t = seconds / 3600f * 100f;
		foreach ( var (name, curves) in shaderParamTracks )
		{
			float C( int k ) => curves[k]?.Evaluate( t ) ?? 0;
			SceneValues.Set( Scene, name, new Vector4( C( 0 ), C( 1 ), C( 2 ), C( 3 ) ) );
			if ( name == "ToD_Windows" ) litWindows = Math.Clamp( C( 1 ), 0, 1 );
		}
		// What glows, in s&box units (see unitScale); how the surface's own colour and the exposure enter is in the shaders
		// (LiftContext.GlowAsDrawn). The middle of the hour's exposure range is for views that have no exposure of their own.
		SceneValues.Set( Scene, "MeEmissiveExposureScale", EmissiveScale * unitScale );
		SceneValues.Set( Scene, "CatalystUnit", unitScale );
		SceneValues.Set( Scene, "CatalystUsualExposure", usualExposure );

		// The fog's values for the transparent lifted shaders, which fog themselves (mec/fog_common.slang): the same
		// ones the fog pass and the sky get, under a CatalystFog_ prefix. Fog off switches theirs off too.
		foreach ( var (name, value) in fogAttributes )
		{
			string key = "CatalystFog_" + name;
			switch ( value )
			{
				case float f: SceneValues.Set( Scene, key, name == "FogEnable" && !Fog ? 0f : f ); break;
				case Vector3 v: SceneValues.Set( Scene, key, v ); break;
				case Texture picture: Scene.RenderAttributes.Set( key, picture ); break;
			}
		}
		if ( Fog && fogAttributes.Count > 0 ) fog ??= new FrostbiteFog( Scene );
		if ( fog is not null ) fog.Enabled = Fog;
	}
	FrostbiteFog fog;

	/// <summary>Bring the reflection volumes of what is loaded up to date, one cube face at a time.</summary>
	void UpdateReflections()
	{
		if ( !Reflections ) { reflections?.Dispose(); reflections = null; return; }
		if ( Scene.Camera is not { } camera || timeOfDay is null ) return;
		if ( reflections is null )
		{
			reflections = new( Scene, GameObject );
			if ( !reflectionVolumes.ContainsKey( "" ) ) reflectionVolumes[""] = Levels.EnvironmentReflections( mount.Frostbite, Level );
			foreach ( var (bundle, found) in reflectionVolumes ) reflections.Add( bundle, found );
		}
		// a capture shows what stands now: wait for the zones around the camera, for their shaders, and until those are on everything
		bool settled = queue.Count == 0 && bundles.Values.All( b => b.Read ) && FrostbiteShaders.Finished >= FrostbiteShaders.Requested && !LiftedMaterials.Dressing( Scene );
		reflections.Update( camera.WorldPosition, camera.ZFar, MeshSetModelLoader.ToSbox( timeOfDay.SunDirection( seconds ) ), settled );
	}

	/// <summary>The light map's sky and sun for this moment; it solves on a worker thread at its own pace.</summary>
	void UpdateEnlighten()
	{
		if ( enlighten is null || skyValues is null || sky?.Now is null ) return;
		enlighten.Bounce = BounceStrength;
		enlighten.Lamps = LampBounce;
		enlighten.Glow = Glow;
		enlighten.EmissiveScale = EmissiveScale * unitScale;
		enlighten.Detail = LightDetail;
		enlighten.LitWindows = litWindows;
		enlighten.SunBounce = SunBounce;

		// captured here, evaluated on the worker: the same atmosphere as the sky shader and the flat ambient
		var atmosphere = sky.Now.Atmosphere; float altitude = sky.Now.Altitude;
		float scale = (skyValues.GetValueOrDefault( "LuminanceScale" ) is { Length: > 0 } ls ? ls[0] : 1) * unitScale;
		var l = SkyLights();
		SysVec3 c1 = new( l.Color1.x, l.Color1.y, l.Color1.z ), c2 = new( l.Color2.x, l.Color2.y, l.Color2.z );
		SysVec3[] Sky()
		{
			var directions = EnlightenZone.SkyDirections;
			var cells = new SysVec3[directions.Length];
			for ( int i = 0; i < cells.Length; i++ )
			{
				if ( c1.LengthSquared() > 0 ) cells[i] += atmosphere.Radiance( directions[i], altitude, l.Dir1 ) * c1;
				if ( c2.LengthSquared() > 0 ) cells[i] += atmosphere.Radiance( directions[i], altitude, l.Dir2 ) * c2;
				cells[i] *= scale;
			}
			return cells;
		}

		var toSun = timeOfDay.SunDirection( seconds );
		float strength = (toSun.Y > 0 ? timeOfDay.SunIntensity * timeOfDay.OutdoorLightScale.Evaluate( seconds / 3600f ) : 0) * IlluminanceToSbox * unitScale;
		// wait for bundles still being read: objects are told apart by the neighbours that light them
		enlighten.Settled = bundles.Values.All( b => b.Read );
		enlighten.Update( Sky, toSun, new SysVec3( SunTint.x, SunTint.y, SunTint.z ) * strength, new SysVec3( skyAmbient.x, skyAmbient.y, skyAmbient.z ), group => timeOfDay?.GroupMultiplier( group, seconds ) ?? 1, Enlighten );
	}

	/// <summary>
	/// Let go of the whole city. Something in the editor can remember a destroyed component for good, and whatever this one
	/// still held stayed in memory with it: every model, light and material of the map, again for each remount (2026-12-15).
	/// </summary>
	protected override void OnDisabled() { ShadowReachBack(); BloomBack(); }

	protected override void OnDestroy()
	{
		ShadowReachBack(); BloomBack();
		Balls.Clear(); foreach ( var b in bundles.Keys ) Scene.GetSystem<CatalystEffects>()?.Take( b ); engines?.Dispose(); engines = null; timelineSounds.Clear(); announcers.Clear(); motions.Clear(); films?.Dispose(); films = null; screens.Clear(); Sounds?.Dispose(); Sounds = null; prefabSounds.Clear(); enlighten?.Dispose(); enlighten = null; reflections?.Dispose(); reflections = null; fog?.Dispose(); fog = null; sky?.Dispose(); sky = null; stars?.Dispose(); stars = starPicture = moonPicture = null; night = null; clouds = null; cloudPictures = null; crowds?.Dispose(); crowds = null; flows = null; reflectionVolumes?.Clear();   // ?: a field added by a code hotload is null on a level that was already running
		models.Clear(); unused?.Clear(); bundles.Clear(); queue.Clear(); liveLights.Clear(); shadowLights.Clear(); fittings.Clear(); glowing.Clear(); vistaRoots.Clear(); wanted.Clear(); persistent.Clear(); fogAttributes.Clear();
		skyMaterial = null; vistaSet = null; vistaControl = null; timeOfDay = null; shaderParamTracks = null; skyValues = fogValues = null;
		streamers = null; mount = null; places = null;
	}


	/// <summary>
	/// How far the sun's shadows reach: the city's own, ve_tod_sunrotation's CameraParamsComponentData.SunShadowmapViewDistance (125 m;
	/// the game puts it over WorldRenderSettings' 200 whenever it is set). Past it a surface gets no sun shadow at all, as in the game.
	/// It is the engine's r.shadows.csm.distance, so it is set while the city is up and given back as it was when it goes.
	/// </summary>
	[Property, Group( "Sky" )] public bool SunShadowReach { get; set; } = true;
	static readonly string[] CameraFields = { "SunShadowmapViewDistance" };
	Dictionary<string, float[]> cameraValues;
	const string ShadowReachVariable = "r.shadows.csm.distance";
	string shadowReachWas;

	void ShadowReach( float units )
	{
		string value = units.ToString( "0.#", System.Globalization.CultureInfo.InvariantCulture );
		if ( shadowReachWas is null ) { shadowReachWas = ConsoleSystem.GetValue( ShadowReachVariable ); if ( string.IsNullOrEmpty( shadowReachWas ) ) { shadowReachWas = ""; return; } }
		if ( shadowReachWas.Length > 0 && ConsoleSystem.GetValue( ShadowReachVariable ) != value ) ConsoleSystem.SetValue( ShadowReachVariable, value );
	}

	void ShadowReachBack()
	{
		if ( shadowReachWas is { Length: > 0 } was ) ConsoleSystem.SetValue( ShadowReachVariable, was );
		shadowReachWas = null;
	}

	/// <summary>Sky ambient for the directional light: both sky lights' hemisphere radiance, x LuminanceScale.</summary>
	void UpdateAmbient()
	{
		if ( skyValues is null || sky?.Now is null || !nextAmbient ) return;
		nextAmbient = 0.2f;
		float lum = skyValues.GetValueOrDefault( "LuminanceScale" ) is { Length: > 0 } ls ? ls[0] : 1;
		var l = SkyLights();
		static Vector3 Sb( SysVec3 v ) => new( v.X, v.Y, v.Z );
		var sum = Vector3.Zero;
		sum += Sb( sky.Now.SunAmbient ) * l.Color1 + Sb( sky.Now.MoonAmbient ) * l.Color2;
		skyAmbient = sum * lum * unitScale;
	}

	// ---- fog (memory: catalyst-mount-roadmap / fog) ----

	/// <summary>Catalyst's aerial perspective and height fog (<see cref="FrostbiteFog"/>).</summary>
	[Property, Group( "Fog" )] public bool Fog { get; set; } = true;
	/// <summary>Debug: show the distance the fog reads per pixel (red = distance mod 10 m, green = treated as sky, blue = within 2 m).</summary>
	[Property, Group( "Fog" )] public bool FogDebugView { get; set; }

	static readonly string[] FogFields =
	{
		"Enable", "HeightFogEnable", "HeightFogAltitude", "HeightFogDepth", "HeightFogVisibilityRange", "HeightFogFollowCamera",
	};
	Dictionary<string, float[]> skyValues, fogValues;
	readonly Dictionary<string, object> fogAttributes = new();

	/// <summary>Recompute the fog's inputs: blended sky and fog values, light directions, horizon scattering.</summary>
	void UpdateFogValues()
	{
		if ( skyValues is null || fogValues is null || sky?.Now is null ) return;
		float S( string n, float d ) => skyValues.GetValueOrDefault( n ) is { Length: > 0 } a ? a[0] : d;
		float Fg( string n, float d ) => fogValues.GetValueOrDefault( n ) is { Length: > 0 } a ? a[0] : d;
		Vector3 V( Dictionary<string, float[]> src, string n, Vector3 d ) => src.GetValueOrDefault( n ) is { Length: >= 3 } a ? new Vector3( a[0], a[1], a[2] ) : d;

		var atmosphere = AtmosphereParams.From( skyValues );
		// the fog's two lights are the sky's (light0Dir / light1Dir in the game's fog constants)
		var lights = SkyLights();
		var sunDir = lights.Dir1;
		var moonDir = lights.Dir2;
		// the height fog takes the sky's colour at the horizon; the shader divides by 4 pi, which the sky's tables have in them
		const float fourPi = 4 * MathF.PI;
		var (hsR, hsM) = (sky.Now.SunHorizon.R * fourPi, sky.Now.SunHorizon.M * fourPi); var (hmR, hmM) = (sky.Now.MoonHorizon.R * fourPi, sky.Now.MoonHorizon.M * fourPi);
		static Vector3 Sb( System.Numerics.Vector3 v ) => new( v.X, v.Y, v.Z );

		var a = fogAttributes;
		a["Rayleigh"] = Sb( atmosphere.Rayleigh );
		a["Mie"] = atmosphere.Mie;
		a["MieG"] = atmosphere.MieG;
		a["RayleighHeight"] = atmosphere.RayleighHeight;
		a["MieHeight"] = atmosphere.MieHeight;
		a["AirExtinction"] = Sb( atmosphere.AirExtinction );
		a["Light"] = sky.Light;
		a["MieExtinction"] = atmosphere.MieExtinction;
		a["PlanetRadius"] = atmosphere.PlanetRadius;
		a["AtmosphereRadius"] = atmosphere.AtmosphereRadius;
		a["RayleighPolarization"] = V( skyValues, "RayleighPolarization", Vector3.One );
		// as stored, which is 0 at every hour: the air between you and a building takes no glow from the sun. The sky does have that glow
		// (AtmosphereParams.MieFilter), and with the sky's value here it lay over the buildings in front of it (user report 2026-12-17).
		a["MiePolarization"] = V( skyValues, "MiePolarization", Vector3.Zero );
		a["AerialPerspectiveScale"] = S( "AerialPerspectiveScale", 1 );
		a["FogStartDistance"] = S( "FogStartDistance", 0 );
		a["HeightFogColorMult"] = V( skyValues, "HeightFogColorMult", Vector3.One );
		// HeightFogColorAdd is an absolute radiance in Catalyst's units (noon: 0.66, 2.42, 5.0) - the same
		// order as the noon sky (sun 200 x LuminanceScale 1.2 x scattering), so everything here is in
		// the game's units now and passes as stored. (It washed the city blue when the rest of the frame was
		// on the old fixed scales, user report 2026-12-14.)
		a["HeightFogColorAdd"] = V( skyValues, "HeightFogColorAdd", Vector3.Zero ) * unitScale;
		a["MinHeightFogTransmittance"] = S( "MinHeightFogTransmittance", 0 );
		a["SunDirection"] = MeshSetModelLoader.ToSbox( sunDir );
		float fogScale = S( "LuminanceScale", 1 ) * unitScale;
		a["SunColor"] = lights.Color1 * fogScale;
		a["MoonDirection"] = MeshSetModelLoader.ToSbox( moonDir );
		a["MoonColor"] = lights.Color2 * fogScale;
		a["HorizonSunRayleigh"] = Sb( hsR );
		a["HorizonSunMie"] = Sb( hsM );
		a["HorizonMoonRayleigh"] = Sb( hmR );
		a["HorizonMoonMie"] = Sb( hmM );
		a["HeightFogEnable"] = Fg( "HeightFogEnable", 1 );
		a["HeightFogAltitude"] = Fg( "HeightFogAltitude", 0 );
		a["HeightFogDepth"] = Fg( "HeightFogDepth", 180 );
		a["HeightFogVisibilityRange"] = Fg( "HeightFogVisibilityRange", 6000 );
		a["HeightFogSoftness"] = 0f;   // no longer used: the band's shape is the game's
		a["FogEnable"] = Fg( "Enable", 1 );
		a["MetresPerUnit"] = 1f / MeshSetModelLoader.MetresToUnits;
		a["GroundAltitude"] = GroundAltitude;
		a["FogDebug"] = FogDebugView ? 1f : 0f;
	}

	/// <summary>What the mount needs of whatever camera is rendering the scene.</summary>
	void PrepareCamera()
	{
		if ( Scene.Camera is not { } camera ) return;
		// The engine draws the viewmodel last and leaves a hole for it until then, filled with this colour. Reflections, bloom and
		// fog all see the hole, and s&box's default grey-blue is a bright lamp at Catalyst's light levels: a glow around the
		// viewmodel (user report 2026-12-15). No light comes from a hole.
		camera.BackgroundColor = new Color( 0, 0, 0, 0 );
		ApplyExposure( camera );
	}

	// ---- s&box translation layer: exposure and bloom ----
	// Each rule replaces one piece of s&box behaviour that differs from Catalyst's engine; Catalyst's own
	// values pass through untouched. (Units: see unitScale.)

	/// <summary>
	/// The mount's own meter (<see cref="FrostbiteExposure"/>) instead of s&amp;box's. Off: s&amp;box's meter within
	/// Catalyst's EV range (it pins at its 2^-8 floor on dark frames, which is what blew nights out).
	/// On since 2026-12-17, as the user prefers it. It was off because its first run ended in the graphics device being lost; another loss a
	/// quarter of an hour later came from textures freed too early, long fixed, and that is the likelier reason for both.
	/// </summary>
	[Property, Group( "Exposure" )] public bool CatalystMeter { get; set; } = true;
	/// <summary>Catalyst's bloom, which streaks sideways, and its reflections in the lens (<see cref="FrostbiteGrade"/>) instead of s&amp;box's bloom. Needs CatalystGrading.</summary>
	[Property, Group( "Exposure" )] public bool CatalystBloom { get; set; } = true;
	/// <summary>
	/// The bloom spreads the light there is and brings in none of its own. The game's sum adds it on top, and by day and in the evening, when its timeline has it strong, that
	/// lifted the whole city: the middle of a picture at 19:20 from 80 to 133 of 255 (user report 2026-12-17). At night the two are the same to a few hundredths,
	/// and there the sum has been checked against a picture of the game. Off: the game's sum.
	/// </summary>
	[Property, Group( "Exposure" )] public bool BloomOnlySpreads { get; set; } = true;
	/// <summary>
	/// Brighter or darker than the game's own numbers make it, in stops (ours; 0 = the game). Was -2 by eye (the user's setting, 2026-12-18),
	/// standing in for the game's dead band, which the meter now has (2026-12-22).
	/// </summary>
	[Property, Group( "Exposure" ), Range( -4, 2 )] public float ExposureOffset { get; set; } = 0f;
	/// <summary>The tinted, turned-over picture of what is bright that the lens lays over the frame. Needs CatalystBloom.</summary>
	[Property, Group( "Exposure" )] public bool LensReflections { get; set; } = true;
	/// <summary>The meter's current EV100 (Catalyst's units), for inspection.</summary>
	[Property, Group( "Exposure" ), ReadOnly] public float MeteredEV => meteredEv;
	/// <summary>Catalyst's colour cubes, vignette and tone curve (<see cref="FrostbiteGrade"/>) instead of s&amp;box's curve alone.</summary>
	[Property, Group( "Grading" )] public bool CatalystGrading { get; set; } = true;
	/// <summary>The tone curve from the game's numbers. Off: s&amp;box's filmic one, under the cubes and the vignette.</summary>
	[Property, Group( "Grading" )] public bool CatalystCurve { get; set; } = true;

	/// <summary>The sun's lens flare (<see cref="FrostbiteFlares"/>).</summary>
	[Property, Group( "Sky" )] public bool SunFlare { get; set; } = true;

	/// <summary>What <see cref="FrostbiteFlares"/> draws now; null for nothing.</summary>
	internal override object FlareLook( string shader ) => mount is null ? null : FrostbiteFlares.Find( mount, shader );

	static readonly string[] FlareFields = new[] { "Enable", "OccluderSize" }.Concat( Enumerable.Range( 1, 5 ).SelectMany( n => new[] { "Size", "RayDistance", "SizeOccluderCurve", "SizeScreenPosCurve", "AlphaOccluderCurve", "AlphaScreenPosCurve" }.Select( f => $"Element{n}{f}" ) ) ).ToArray();

	void UpdateFlare()
	{
		FlareNow = null;
		var towards = timeOfDay.SunDirection( seconds );
		float illuminance = timeOfDay.SunIntensity * timeOfDay.OutdoorLightScale.Evaluate( seconds / 3600f );
		if ( !SunFlare || towards.Y <= 0 || illuminance <= 0 ) return;
		float hours = seconds / 3600f; var v = skyBlend.Evaluate( "SunFlareComponentData", hours, FlareFields );
		float F( string n, int i = 0 ) => v.GetValueOrDefault( n ) is { } a && a.Length > i ? a[i] : 0;
		Vector4 Curve( string n ) => new( F( n, 0 ), F( n, 1 ), F( n, 2 ), F( n, 3 ) );
		if ( F( "Enable" ) <= 0.01f ) return;
		// how large a spot decides whether the sun is hidden: the game's occluder in metres, taken to stand 20 km off (ours)
		var now = new FlareValues { Towards = MeshSetModelLoader.ToSbox( towards ), Sunlight = SunTint * illuminance, Spot = F( "OccluderSize" ) / 20_000f };
		for ( int n = 1; n <= 5; n++ )
		{
			string e = "Element" + n;
			// its size and its curves fade in and out between the hours already
			if ( skyBlend.EvaluateAssets( mount.Frostbite, "SunFlareComponentData", e + "Shader", e + "Enable", hours ).OrderByDescending( x => x.Share ).FirstOrDefault() is { Asset: { } asset } )
				now.Elements.Add( new() { Shader = asset, Share = 1, Size = new( F( e + "Size", 0 ), F( e + "Size", 1 ) ), Ray = F( e + "RayDistance" ),
					SizeHidden = Curve( e + "SizeOccluderCurve" ), SizeAway = Curve( e + "SizeScreenPosCurve" ), AlphaHidden = Curve( e + "AlphaOccluderCurve" ), AlphaAway = Curve( e + "AlphaScreenPosCurve" ) } );
		}
		if ( now.Elements.Count > 0 ) FlareNow = now;
	}

	/// <summary>What <see cref="FrostbiteGrade"/> draws with now.</summary>

	void UpdateGrade()
	{
		float hours = seconds / 3600f;
		float V( string n, int i, float d ) => vignetteValues?.GetValueOrDefault( n ) is { } a && a.Length > i ? a[i] : d;
		var c = skyBlend.Evaluate( "ColorCorrectionComponentData", hours, CorrectionFields );
		Vector3 C( string n ) => c.GetValueOrDefault( n ) is { Length: >= 3 } a ? new Vector3( a[0], a[1], a[2] ) : Vector3.One;
		var now = new GradeValues
		{
			Curve = CatalystCurve,
			InOut = new Vector4( T( "BlackIn", 0.03f ), T( "WhiteIn", 7 ), T( "BlackOut", 0 ), T( "WhiteOut", 10 ) ), Level = new Vector2( T( "WhiteLevel", 8 ), T( "WhiteClip", 8.4f ) ),
			VignetteScale = new Vector2( V( "Scale", 0, 2 ), V( "Scale", 1, 2 ) ), VignetteExponent = V( "Exponent", 0, 1 ),
			VignetteOpacity = V( "Enable", 0, 0 ) > 0.5f ? V( "Opacity", 0, 0 ) : 0,
			Bloom = CatalystBloom && bloomShare > 0 ? BloomNow( hours ) : null,
			Brightness = C( "Brightness" ), Contrast = C( "Contrast" ), Saturation = C( "Saturation" ),
		};
		foreach ( var (asset, share) in skyBlend.EvaluateAssets( mount.Frostbite, "ColorCorrectionComponentData", "ColorGradingTexture", "ColorGradingEnable", hours ).OrderByDescending( x => x.Share ).Take( 4 ) )
		{
			if ( !cubes.TryGetValue( asset, out var cube ) )
			{
				try { cube = FrostbiteGrade.ReadCube( mount.Frostbite, asset ); } catch ( Exception ex ) { Log.Warning( $"Catalyst: colour cube {asset}: {ex.Message}" ); }
				cubes[asset] = cube;
			}
			if ( cube is not null ) now.Cubes.Add( (cube, share) );
		}
		GradeNow = now;
	}

	BloomValues BloomNow( float hours )
	{
		float[] B( string n ) => bloomValues?.GetValueOrDefault( n ); Vector3 Of( float[] a, float otherwise ) => a is { Length: >= 3 } ? new Vector3( a[0], a[1], a[2] ) : a is { Length: > 0 } ? new Vector3( a[0] ) : new Vector3( otherwise );
		if ( B( "BloomScale" ) is null ) return null;
		var now = new BloomValues
		{
			// The day's timeline drives it: next to nothing at midnight, 0.24 by day, 0.5 at dusk. The hours' own files have 0.2 to 1, with which
			// every lamp at night drew a streak across the whole screen (user report 2026-12-17; in the game's pictures there is hardly any).
			Scale = (postAnimated?.GetValueOrDefault( "TonemapComponentData.BloomScale" ) is { Length: 3 } strong ? new Vector3( strong[0].Evaluate( seconds / 36f ), strong[1].Evaluate( seconds / 36f ), strong[2].Evaluate( seconds / 36f ) ) : Of( B( "BloomScale" ), 0 )) * bloomShare, Clamp = T( "GaussianClamp", 150 ), DirtExponent = Of( B( "LensDirtExponent" ), 1 ),
			DirtBias = Of( tonemapValues?.GetValueOrDefault( "LensDirtBias" ), 1 ), DirtFactor = Of( tonemapValues?.GetValueOrDefault( "LensDirtFactor" ), 0 ),
			Dirt = lensDirt ??= mount.LoadTexture( "fx/textures/generic/fx_dirtylens" ),
		};
		for ( int n = 1; n <= 5; n++ ) now.Weights[n - 1] = Of( B( $"Gaussian{n}Color" ), 1 ) * Of( B( $"Gaussian{n}Weight" ), 0 );
		if ( BloomOnlySpreads ) { var adds = Vector3.Zero; foreach ( var w in now.Weights ) adds += w * now.Scale; now.Keeps = 1 / (1 + (adds.x * 0.2126f + adds.y * 0.7152f + adds.z * 0.0722f) * (now.DirtBias.x + now.DirtBias.y + now.DirtBias.z) / 3); }
		for ( int i = 0; i < 2; i++ )
		{
			if ( !LensReflections ) { now.Reflections[i] = (default, default, Vector4.One, 0); continue; }
			var v = skyBlend.Evaluate( "LensReflectionComponentData", hours, ReflectionFields, i );
			float F( string n, int k = 0, float d = 0 ) => v.GetValueOrDefault( n ) is { } a && a.Length > k ? a[k] : d;
			// ve_tod_posteffects has both on, whatever the hour says
			now.Reflections[i] = (new Vector4( F( "InnerColor", 0 ), F( "InnerColor", 1 ), F( "InnerColor", 2 ), F( "MixStart" ) ), new Vector4( F( "OuterColor", 0 ), F( "OuterColor", 1 ), F( "OuterColor", 2 ), F( "MixStop", 0, 1 ) ),
				new Vector4( F( "InputScale" ), MathF.Max( F( "InputExponent", 0, 1 ), 0.01f ), MathF.Max( F( "Scale", 0, 1 ), 0.01f ) * (F( "TransposeReflection" ) > 0.5f ? -1 : 1), F( "DistortionFactor" ) ), F( "MaxOpacity" ));
		}
		return now;
	}

	float meteredEv = float.NaN;
	int meterGeneration = -1;

	// what the day's timeline drives of them
	Dictionary<string, FbKeyCurve[]> postAnimated, celestialAnimated;

	float T( string n, float d ) => postAnimated?.GetValueOrDefault( "TonemapComponentData." + n ) is { } curve ? curve[0].Evaluate( seconds / 36f ) : tonemapValues?.GetValueOrDefault( n ) is { Length: > 0 } a ? a[0] : d;
	/// <summary>Frostbite's published EV100 convention (Lagarde &amp; de Rousiers, "Moving Frostbite to PBR"):
	/// exposure = 1 / (1.2 x 2^EV100), and a metered average luminance L gives EV100 = log2(L x 100 / 12.5).
	/// Our reading: the build's own constants are engine code.</summary>
	static float ExposureOf( float ev ) => 1f / (1.2f * MathF.Pow( 2f, ev ));

	/// <summary>The meter's histogram range: log2 luminance in s&amp;box units covering EV MinEV..MaxEV, with two
	/// stops of margin each side so the clamp is visible. False until Catalyst's settings are read.</summary>
	internal override bool MeterRange( out float logMin, out float logMax, out float meterScale )
	{
		logMin = logMax = meterScale = 0;
		if ( !FrostbiteExposure || !CatalystMeter || tonemapValues is null ) return false;
		float k = MathF.Log2( unitScale );
		// EV100 = log2(L x 8)  ->  log2 L = EV - 3 (Catalyst units), + log2 k in ours
		logMin = T( "MinEV", -6 ) - 3 + k - 2;
		logMax = T( "MaxEV", 16 ) - 3 + k + 2;
		meterScale = Math.Clamp( T( "SpotMeterScale", 0.85f ), 0.05f, 1f );
		return true;
	}

	/// <summary>
	/// Catalyst's exposure on the camera's Tonemapping (Sandbox's DefaultTonemapping only toggles it on and
	/// off, it leaves the settings alone). From ve_tod_posteffects, which overrides every time-of-day keyframe:
	/// automatic exposure, adaptation 0.4 s darker / 0.3 s
	/// lighter, darkest and brightest 30% excluded from the meter. The curve is HableFilmic: Catalyst's FilmicAD
	/// shape is engine code, only its parameters are data.
	/// The day's timeline drives the range and the compensation: EV 0.4..2.5 and +1.5 at night, 2.2..5.6 and +2 at noon. The range is
	/// narrow on purpose: a night stays dark and white walls in the sun burn out.
	/// With the mount's meter, s&amp;box's exposure is pinned (minimum = maximum = ours, rate 0); without it,
	/// s&amp;box meters within Catalyst's range, keyed to Frostbite's 0.104 rather than s&amp;box's 0.18 (-0.79 EV).
	/// </summary>
	void ApplyExposure( CameraComponent camera )
	{
		if ( !FrostbiteExposure || tonemapValues is null ) return;

		var tonemap = camera.GetComponent<Tonemapping>( true ) ?? camera.AddComponent<Tonemapping>();
		// the grading pass has the curve in it; what is left for s&box is the exposure
		bool grade = CatalystGrading && GradeNow is not null;
		tonemap.Mode = grade ? Tonemapping.TonemappingMode.Linear : Tonemapping.TonemappingMode.HableFilmic;
		if ( grade ) camera.GetOrAddComponent<FrostbiteGrade>().Enabled = true;
		else if ( camera.GetComponent<FrostbiteGrade>() is { } off ) off.Enabled = false;
		if ( SunFlare && camera.GetComponent<FrostbiteFlares>() is null ) camera.AddComponent<FrostbiteFlares>();
		if ( Volumetrics && Balls.Count > 0 && camera.GetComponent<FrostbiteVolumes>() is null ) camera.AddComponent<FrostbiteVolumes>();
		tonemap.AutoExposureEnabled = T( "AutomaticExposure", 1 ) > 0.5f;
		ApplyBloom( camera );
		usualExposure = ExposureOf( (T( "MinEV", -6 ) + T( "MaxEV", 16 )) / 2 ) * MathF.Pow( 2, T( "ExposureCompensation", 0 ) );

		if ( CatalystMeter )
		{
			if ( camera.GetComponent<FrostbiteExposure>() is not { } meter ) { camera.AddComponent<FrostbiteExposure>(); return; }
			if ( meter.Generation != meterGeneration && meter.Counts is { } counts )
			{
				meterGeneration = meter.Generation;
				float target = MeterEv( counts, meter.LogMin, meter.LogMax );
				if ( float.IsFinite( target ) )
				{
					if ( !float.IsFinite( meteredEv ) ) { meteredEv = target; compensationNow = T( "ExposureCompensation", 0 ); }
					meterTarget = target;
				}
			}
			if ( !float.IsFinite( meteredEv ) ) return;
			Adapt( Time.Delta );
			float exposure = ExposureOf( meteredEv - compensationNow ) / unitScale;
			exposure *= MathF.Pow( 2, ExposureOffset ); tonemap.ExposureCompensation = 0;
			tonemap.MinimumExposure = exposure;
			tonemap.MaximumExposure = exposure;
			tonemap.Rate = 0;      // s&box's: 0 = straight to its target, which is ours
		}
		else
		{
			camera.GetComponent<FrostbiteExposure>()?.Destroy();
			meteredEv = float.NaN;
			// s&box meters, keeps its scale within the limits, and puts the compensation on last. The key belongs to the metering alone,
			// so the limits are moved against it.
			tonemap.ExposureCompensation = T( "ExposureCompensation", 0 ) + FrostbiteKey + ExposureOffset;
			float unkeyed = MathF.Pow( 2, -FrostbiteKey ) / unitScale;
			tonemap.MinimumExposure = ExposureOf( T( "MaxEV", 16 ) ) * unkeyed;
			tonemap.MaximumExposure = ExposureOf( T( "MinEV", -6 ) ) * unkeyed;
			tonemap.Rate = 1f / MathF.Max( T( "LightAdaptationTime", 0.3f ), 0.05f );
		}
	}

	float usualExposure = 1;   // Catalyst's own, in the middle of the hour's range
	float compensationNow;

	/// <summary>
	/// One frame of the game's adaptation (read in its tonemap setup, 2026-12-22). The target is the metered EV held to MinEV..MaxEV.
	/// Dead band: while the target is within AutoExposureLowerThreshold below and AutoExposureHigherThreshold above the current EV, nothing
	/// changes (the city's ve_tod_posteffects sets 5 and 0: a brighter view is followed at once, a darker one only when it is more than
	/// 5 EV darker, and then only to 5 EV above it). Outside it, with AutomaticExposure, the aim is the target less Higher (brighter) or plus
	/// Lower (darker); each frame moves k = min(dt / time, 1) of the way, LightAdaptationTime when brighter, DarkAdaptationTime when darker;
	/// with both times at 0.01 or less it jumps. The compensation eases the same way, and the exposure is 1 / (1.2 x 2^(EV - compensation)).
	/// </summary>
	void Adapt( float dt )
	{
		float light = T( "LightAdaptationTime", 0.3f ), dark = T( "DarkAdaptationTime", 0.4f ); bool eases = light > 0.01f || dark > 0.01f;
		float target = meterTarget, lower = T( "AutoExposureLowerThreshold", 0 ), higher = T( "AutoExposureHigherThreshold", 0 );
		if ( target >= meteredEv - lower && target <= meteredEv + higher ) target = meteredEv;
		if ( target != meteredEv )
		{
			bool up = target > meteredEv;
			if ( !eases ) meteredEv = target;
			else
			{
				float aim = T( "AutomaticExposure", 1 ) > 0.5f ? (up ? target - higher : target + lower) : target;
				float k = MathF.Min( dt / (up ? light : dark), 1 ); meteredEv = k * aim + (1 - k) * meteredEv;
			}
		}
		float wanted = T( "ExposureCompensation", 0 );
		if ( wanted != compensationNow )
		{
			if ( !eases ) compensationNow = wanted;
			else { float k = MathF.Min( dt / (wanted > compensationNow ? light : dark), 1 ); compensationNow = k * wanted + (1 - k) * compensationNow; }
		}
	}

	/// <summary>log2(0.104 / 0.18): Frostbite's published key against s&amp;box's.</summary>
	const float FrostbiteKey = -0.7909f;

	float meterTarget;

	/// <summary>
	/// EV100 from the histogram: drop the darkest and brightest AutoExposureDarkest/BrightestExclude of the
	/// pixels (30% each), average the rest in log (each pixel at its bin's lower edge, as the game counts), convert to Catalyst's
	/// units, EV100 = log2(L x 8), clamped to MinEV..MaxEV when ClampEV (else -10..25, the game's). The compensation and the dead band
	/// (AutoExposureLowerThreshold / HigherThreshold) are applied in Adapt.
	/// </summary>
	float MeterEv( float[] counts, float logMin, float logMax )
	{
		double total = 0;
		foreach ( var c in counts ) total += Math.Max( c, 0 );
		if ( total <= 0 ) return float.NaN;
		double from = total * Math.Clamp( T( "AutoExposureDarkestExclude", 0.3f ), 0, 0.49f );
		double to = total * (1 - Math.Clamp( T( "AutoExposureBrightestExclude", 0.3f ), 0, 0.49f ));
		double acc = 0, weight = 0, sum = 0;
		for ( int i = 0; i < counts.Length; i++ )
		{
			double lo = acc, hi = acc + Math.Max( counts[i], 0 );
			double overlap = Math.Max( 0, Math.Min( hi, to ) - Math.Max( lo, from ) );
			sum += overlap * (logMin + (double)i / counts.Length * (logMax - logMin));
			weight += overlap;
			acc = hi;
		}
		if ( weight <= 0 ) return float.NaN;
		float log2Catalyst = (float)(sum / weight) - MathF.Log2( unitScale );
		float ev = log2Catalyst + 3;
		return T( "ClampEV", 1 ) > 0.5f ? Math.Clamp( ev, T( "MinEV", -6 ), T( "MaxEV", 16 ) ) : Math.Clamp( ev, -10, 25 );
	}

	/// <summary>
	/// The game's bloom comes with the grading pass (<see cref="FrostbiteGrade"/>): s&amp;box's own would be a second one on top, so that is off
	/// while the game's is on. s&amp;box's settings still say how much there is (ours): the Bloom switch of its video settings, and the camera's
	/// Bloom component - none of it when the component is off; at the strength it came with the game's own, and more or less as that is turned
	/// up or down. A camera without the component has the game's.
	/// </summary>
	void ApplyBloom( CameraComponent camera )
	{
		var bloom = camera.GetComponent<Bloom>( true );
		if ( bloom != bloomOf ) { bloomOf = bloom; bloomUsual = bloom?.Strength ?? 1; }
		if ( nextBloomSetting ) { nextBloomSetting = 0.25f; bloomSetting = ConsoleSystem.GetValue( "r_bloom", "1" ) is not ("0" or "False" or "false"); }
		bloomShare = !bloomSetting || bloom is not null && !bloom.Enabled && stilled != bloom ? 0 : bloom is null ? 1 : bloomUsual > 1e-3f ? bloom.Strength / bloomUsual : bloom.Strength;
		if ( bloom is null ) return;
		bool ours = CatalystBloom && CatalystGrading && GradeNow?.Bloom is not null;
		if ( ours && bloom.Enabled ) { bloom.Enabled = false; stilled = bloom; } else if ( !ours && stilled == bloom ) { bloom.Enabled = true; stilled = null; }
	}
	void BloomBack() { if ( stilled.IsValid() ) stilled.Enabled = true; stilled = null; bloomOf = null; }
	Bloom stilled, bloomOf; float bloomUsual = 1, bloomShare = 1; bool bloomSetting = true; TimeUntil nextBloomSetting;

	/// <summary>A mirrored placement's transform without its reflection, for the mirrored copy of its model; others as they are.</summary>
	static Transform Unmirrored( Transform t ) => t.Scale.y < 0 ? t.WithScale( t.Scale * new Vector3( 1, -1, 1 ) ) : t;

	async Task<Model> LoadModel( string path, bool mirror = false )
	{
		modelsInFlight++;
		try
		{
			await Task.CompletedTask;
			// not by the path, or s&box's loader would keep it for good (CatalystMount.LoadModel)
			string prefix = $"mount://{mount.Ident}/";
			return mount.LoadModel( path[prefix.Length..^".vmdl".Length], mirror );
		}
		catch ( Exception ex ) { Log.Warning( $"Catalyst: {path}: {ex.Message}" ); return null; }
		finally { modelsInFlight--; }
	}

	/// <summary>s&amp;box world position to Frostbite metres: the inverse of (z, x, y) * 37.5.</summary>
	static SysVec3 ToFrostbite( Vector3 v ) => new SysVec3( v.y, v.z, v.x ) / MeshSetModelLoader.MetresToUnits;


	/// <summary>
	/// The level's fast travel points: what its start point list exports as safe houses, nine in the city, with the game's own
	/// names ("Fast_Travel:_Anchor_1_(Area02)" as "Anchor 1").
	/// </summary>
	internal static List<(string Name, Transform At)> FastTravelPoints( FrostbiteFileSystem fs, string level )
	{
		var result = new List<(string, Transform)>();
		if ( fs.ReadEbx( level + "/pamstartpointsinfo" )?.Root is not { } list ) return result;
		var safe = list.List( "StartPointExports" ).OfType<EbxObject>().Where( e => e.Get<EbxEnum>( "ExportType" ).Name == "PamStartpointExportType_SafeHouse" ).Select( e => e.Get<string>( "StartPointName" ) ).ToHashSet();
		foreach ( var p in list.List( "StartPointTransformations" ).OfType<EbxObject>() )
		{
			if ( p.Get<string>( "StartPointName" ) is not { } name || !safe.Contains( name ) ) continue;
			var t = ToTransform( Transforms.LinearTransform( p.Get<EbxObject>( "Transformation" ) ) );
			string shown = name[(name.IndexOf( ':' ) + 1)..].Replace( '_', ' ' );
			if ( shown.IndexOf( '(' ) is var b and > 0 ) shown = shown[..b];
			result.Add( (shown.Trim(), new Transform( t.Position, t.Rotation )) );   // unscaled
		}
		return result;
	}

	/// <summary>The level's first named start point (PamStartPointsInfo), as an s&amp;box transform.</summary>
	internal static Transform? FirstStartPoint( FrostbiteFileSystem fs, string level )
	{
		var p = fs.ReadEbx( level + "/pamstartpointsinfo" );
		if ( p?.Root?.List( "StartPointTransformations" ).FirstOrDefault() is not EbxObject first ) return null;
		var t = ToTransform( Transforms.LinearTransform( first.Get<EbxObject>( "Transformation" ) ) );
		return new Transform( t.Position + Vector3.Up * 8, t.Rotation ); // a little above the floor, unscaled
	}
}
