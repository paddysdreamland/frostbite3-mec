using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;
using Frostbite3.Formats;

/// <summary>
/// An invisible collision volume placed in a layer (OBBCollisionEntityData / PamOBBCollisionEntityData).
/// The box is its transform (unit basis) and HalfExtents along right, up, forward. CollisionLayer decides
/// what it blocks (memory: frosty-mec-layer-data): StaticLayer everything, CharacterLayer the player,
/// AiCollisionBodyLayer only AI (and can be enormous).
/// </summary>
public struct CollisionBox
{
	public Matrix4x4 Transform;
	public Vector3 HalfExtents;
	public string Layer;        // e.g. "CharacterLayer", from RigidBodyCollisionLayer_CharacterLayer
	public bool Pam;            // PamOBB: carries traversal flags
	public int Material;        // physics material number; 0, the default, on five of six
	public bool CantClimb, CantVault, CantWallrun, CantStand;
}

/// <summary>
/// A ladder or a pipe to climb (PamGameSplineEntityData): its line from bottom to top and which way it faces. World metres. FreeClimb
/// (GameSplineType_FreeClimb, 0x80): a ledge to hang from and climb along, its two ends (Bottom = the first point, Top = the last) - the
/// climbing modules' rungs (pf_anc_climbing_module_*: four 1.28 m lines, 0.32 m apart), found by the movement queries (0x142f12190).
/// </summary>
public struct ClimbLine
{
	public Vector3 Bottom, Top, Normal; public bool Pipe, FreeClimb;
	/// <summary>The data's SplineRadius (metres): by how much further than a query's own reach the line is found.</summary>
	public float SplineRadius;
	/// <summary>PamGameSplineData ExitAtStart (+0x61) / ExitAtEnd (+0x62): SplineSystem.Active.ExitAtStartAllowed / ExitAtEndAllowed (the pipes'
	/// exits at the bottom / top; 18 pipes allow neither).</summary>
	public bool ExitAtStart, ExitAtEnd;
}

public class SubWorld
{
	public string Name;
	public readonly List<Placement> Placements = new();
	public readonly List<string> Warnings = new();
	public int LayerCount;
}

/// <summary>
/// Reads a level's static geometry the way the game places it: LevelData → SubWorldReferenceObjectData
/// (BundleName names a SubWorldData) → StaticModelGroupEntityData members. A member's instances
/// come either from its own InstanceTransforms or, when it has collision, from the world's Havok
/// group compound, consumed in member order one instance at a time (not by PhysicsPartRange: see
/// memory frosty-swd-instance-transforms). Layers (WorldPartData) are counted, not read yet.
/// </summary>
public static class Levels
{
	/// <summary>Every SubWorldData a level references, depth first, skipping excluded references.</summary>
	public static List<(string Name, Matrix4x4 Transform)> SubWorlds( FrostbiteFileSystem fs, string level )
	{
		var result = new List<(string, Matrix4x4)>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		Walk( fs, level, Matrix4x4.Identity, result, seen, 0 );
		return result;
	}

	static void Walk( FrostbiteFileSystem fs, string name, Matrix4x4 parent, List<(string, Matrix4x4)> result, HashSet<string> seen, int depth )
	{
		if ( depth > 8 || !seen.Add( name ) ) return;
		var p = fs.ReadEbx( name );
		if ( p is null ) return;
		if ( p.Root.Type == "SubWorldData" ) result.Add( (name, parent) );
		foreach ( var o in p.Objects )
		{
			if ( o.Type != "SubWorldReferenceObjectData" || o.Get<bool>( "Excluded" ) ) continue;
			var bundle = o.Get<string>( "BundleName" );
			if ( string.IsNullOrEmpty( bundle ) ) continue;
			var child = Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) ) * parent;
			Walk( fs, bundle.ToLowerInvariant(), child, result, seen, depth + 1 );
		}
	}

	public static SubWorld ReadSubWorld( FrostbiteFileSystem fs, string name, Matrix4x4 worldTransform )
	{
		var world = new SubWorld { Name = name };
		var p = fs.ReadEbx( name );
		if ( p is null ) { world.Warnings.Add( "missing" ); return world; }

		// The group's Havok compound carries the transforms of every member that has collision.
		List<HkCompoundInstance> havokInstances = null;
		foreach ( var o in p.Objects )
		{
			if ( o.Type == "WorldPartReferenceObjectData" ) world.LayerCount++;
			if ( o.Type != "GroupHavokAsset" || o["Resource"] is not EbxResourceRef rr ) continue;
			if ( !fs.ResByRid.TryGetValue( rr.ResRid, out var res ) ) { world.Warnings.Add( "group havok res missing" ); continue; }
			var h = HavokPhysicsData.Read( fs.Read( res ) );
			foreach ( var top in h.TopLevelShapes )
				if ( top is HkStaticCompound c ) { havokInstances = c.Instances; break; }
		}

		int havokCursor = 0;
		foreach ( var o in p.Objects )
		{
			if ( o.Type != "StaticModelGroupEntityData" ) continue;
			var groupTransform = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * worldTransform;

			foreach ( EbxObject member in o.List( "MemberDatas" ) )
			{
				string blueprint = Name( fs, member["MemberType"] );
				string mesh = Name( fs, member["MeshAsset"] );
				int count = (int)member.Get<uint>( "InstanceCount" );
				var transforms = member.List( "InstanceTransforms" );
				var variations = member.List( "InstanceObjectVariation" );

				for ( int i = 0; i < count; i++ )
				{
					Matrix4x4 local;
					bool fromHavok = transforms.Count == 0;
					if ( !fromHavok )
						local = Transforms.LinearTransform( i < transforms.Count ? transforms[i] as EbxObject : null );
					else if ( havokInstances is not null && havokCursor < havokInstances.Count )
						local = HavokTransform( havokInstances[havokCursor++] );
					else
					{
						world.Warnings.Add( $"{mesh}: ran out of Havok transforms" );
						break;
					}

					world.Placements.Add( new Placement
					{
						Blueprint = blueprint,
						Mesh = mesh,
						Transform = local * groupTransform,
						Variation = i < variations.Count && variations[i] is uint v ? v : 0,
						FromHavok = fromHavok,
					} );
				}
			}
		}

		if ( havokInstances is not null && havokCursor != havokInstances.Count )
			world.Warnings.Add( $"used {havokCursor} of {havokInstances.Count} Havok transforms" );
		return world;
	}

	/// <summary>What else stands in a layer or hangs on something there: effects that go on by themselves, and lamps with a flare.</summary>
	public sealed class LayerExtras { public readonly List<PlacedEffect> Effects = new(); public readonly List<PlacedFlare> Flares = new(); public readonly List<GlowBall> Balls = new(); public readonly List<Announcer> Announcers = new();
		/// <summary>Boxes that particles of the emitters that ask for it vanish in (EmitterExclusionVolumeData): rain kept out of houses. Each axis as long as the box is that way.</summary>
		public readonly List<Matrix4x4> Exclusions = new();
		/// <summary>The security cameras, whose heads turn (<see cref="SecurityCamera"/>).</summary>
		public readonly List<SecurityCamera> Cameras = new();
		/// <summary>The springboards' and swings' own arcs (PamCustomArcEntityData, <see cref="ArcVolume"/>).</summary>
		public readonly List<ArcVolume> Arcs = new();
		/// <summary>The boxes that switch some of Faith's moves off (PamMovementExclusionEntityData, <see cref="MovementExclusion"/>).</summary>
		public readonly List<MovementExclusion> MovementExclusions = new();
		/// <summary>The boxes on whose slopes Faith slides down uncontrolled (PamUncontrollableSlideEntityData, <see cref="UncontrollableSlide"/>).</summary>
		public readonly List<UncontrollableSlide> UncontrollableSlides = new();
		/// <summary>The bars, beams and corner poles Faith swings, climbs and balances on (PamGameSplineEntityData, <see cref="GameSpline"/>).</summary>
		public readonly List<GameSpline> Splines = new();
		/// <summary>What the layers have of lines and ropes, by their own ids: the file that joins the layers links them (<see cref="GameSplineRope"/>).</summary>
		internal readonly Dictionary<Guid, GameSpline> LineOf = new(); internal readonly Dictionary<Guid, GameSplineRope> RopeOf = new();
		/// <summary>Where a worker of the city works (a construction prefab: welding, hammering, a foreman): the prefab and where it stands.</summary>
		public readonly List<(string Prefab, Matrix4x4 Transform)> Workers = new(); }

	/// <summary>The flares that belong to an object wherever it stands (the warning lights of the cranes), with their places on it.</summary>
	static (LampFlare Flare, Matrix4x4 At)[] FlaresOn( FrostbiteFileSystem fs, string blueprint ) => flaresOn.GetOrAdd( blueprint, name => fs.ReadEbx( name ) is { } p ? p.Objects.Where( o => o?.Type == "LensFlareEntityData" && !IsWorn( p, o ) && o.Get<bool>( "Enabled", true ) ).Select( o => (LampFlare.Read( fs, o ), Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) )) ).Where( f => f.Item1 is not null ).ToArray() : [] );
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (LampFlare, Matrix4x4)[]> flaresOn = new( StringComparer.OrdinalIgnoreCase );
	/// <summary>One that a component holds is placed by that component; none of the city's objects has it so.</summary>
	static bool IsWorn( EbxPartition p, EbxObject flare ) => p.Objects.Any( o => o?.Type == "LensFlareComponentData" && p.Resolve( o["LensFlare"] ) == flare );

	/// <summary>What a layer walk found and what it left out, for reporting.</summary>
	public class LayerStats
	{
		public int Layers, Objects, Prefabs, Excluded, MaxDepth, Cycles, DepthCapped;
		public readonly Dictionary<string, int> Skipped = new();
		public void Skip( string what ) => Skipped[what] = Skipped.GetValueOrDefault( what ) + 1;
	}

	/// <summary>
	/// The hand-placed half of a world: every WorldPartData layer it references, walked like a prefab
	/// (a layer IS a prefab: both are PrefabBlueprints with the same Objects list). Placed props are
	/// ObjectReferenceObjectData naming an ObjectBlueprint; SpatialPrefabReferenceObjectData (and object
	/// references naming a SpatialPrefabBlueprint) recurse with their own BlueprintTransform. Excluded
	/// references switch their whole subtree off. Plain ReferenceObjectData place things the same way, but outside the static world:
	/// glowing strips, trees, some billboards, 494 in all. Cloth comes marked; swarms, effects, lights and logic are skipped.
	/// What a placed prefab or a world sets on the things inside, through their interfaces, is taken in (<see cref="PrefabWiring"/>).
	/// </summary>
	public static List<Placement> ReadLayers( FrostbiteFileSystem fs, string world, Matrix4x4 worldTransform, LayerStats stats = null, List<LightPlacement> lights = null, List<CollisionBox> boxes = null, List<ReflectionVolume> reflections = null, List<LocalWind> winds = null, List<MovingSound> sounds = null, List<ClimbLine> climbs = null, LayerExtras extras = null )
	{
		var result = new List<Placement>();
		stats ??= new LayerStats();
		var p = fs.ReadEbx( world );
		if ( p is null ) return result;
		var chain = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var set = PrefabWiring.FromWorld( p );
		foreach ( var o in p.Objects )
		{
			if ( o.Type != "WorldPartReferenceObjectData" || o.Get<bool>( "Excluded" ) ) continue;
			var layer = Name( fs, o["Blueprint"] );
			if ( layer is null ) continue;
			stats.Layers++;
			var t = Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) ) * worldTransform;
			WalkPrefab( fs, layer, t, result, lights, boxes, reflections, winds, sounds, climbs, stats, chain, 0, new( null, null, false, false, set ), extras );
		}
		// the ropes along the lines of its layers
		if ( extras is { RopeOf.Count: > 0 } ) foreach ( var l in p.Root.List( "LinkConnections" ).OfType<EbxObject>() )
			if ( Convert.ToInt32( l["SourceFieldId"] ?? 0 ) == GameSplineRope.Link && l["Source"] is EbxPointer { Kind: EbxPointerKind.External } from && l["Target"] is EbxPointer { Kind: EbxPointerKind.External } to && extras.LineOf.TryGetValue( from.InstanceGuid, out var line ) && extras.RopeOf.TryGetValue( to.InstanceGuid, out var rope ) )
			{ line.Rope = rope; if ( !extras.Splines.Contains( line ) ) extras.Splines.Add( line ); }
		return result;
	}

	/// <summary>
	/// The reflection volumes of the level's visual environment layers: the districts' and the whole city's distant volumes.
	/// They belong to no streamed zone.
	/// </summary>
	public static List<ReflectionVolume> EnvironmentReflections( FrostbiteFileSystem fs, string level )
	{
		var result = new List<ReflectionVolume>();
		string folder = level[..(level.LastIndexOf( '/' ) + 1)];
		foreach ( var name in fs.Ebx.Keys.Where( k => k.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) && k.Contains( "/visualenvironments/layer", StringComparison.OrdinalIgnoreCase ) ).ToList() )
			WalkPrefab( fs, name, Matrix4x4.Identity, new(), null, null, result, null, null, null, new(), new( StringComparer.OrdinalIgnoreCase ), 0 );
		return result;
	}

	const int MaxPrefabDepth = 16;

	/// <summary>Whether lair characters show what their activities take in hand themselves (CatalystLevel.LairCharacters): those are left out here then.</summary>
	public static bool HabitatsHold;

	/// <summary>The things of a prefab one of its timelines attaches to a bone (AttachTransformLayer with a ParentBoneName): what a character takes in hand.</summary>
	static HashSet<EbxObject> HeldIn( EbxPartition p )
	{
		var held = new HashSet<EbxObject>(); if ( !p.Objects.Any( o => o?.Type == "TimelineEntityData" ) ) return held;
		var links = p.Root.List( "LinkConnections" ).OfType<EbxObject>().Where( l => Convert.ToInt32( l["SourceFieldId"] ?? 0 ) == 1697507582 ).Select( l => (From: p.Resolve( l["Source"] ), To: p.Resolve( l["Target"] )) ).Where( l => l.From is not null && l.To is not null ).ToList();
		bool Attaches( EbxObject o, int depth ) => o is not null && depth < 8 && (o.Type == "AttachTransformLayerData" && o["ParentBoneName"]?.ToString() is { Length: > 0 } || o.List( "Children" ).Concat( o.List( "LayerTracks" ) ).Any( c => Attaches( p.Resolve( c ), depth + 1 ) ));
		foreach ( var (track, thing) in links ) if ( track.Type == "EntityTrackData" && thing.Type is "ObjectReferenceObjectData" or "ReferenceObjectData" && Attaches( track, 0 ) ) held.Add( thing );
		return held;
	}

	static void WalkPrefab( FrostbiteFileSystem fs, string prefab, Matrix4x4 parent, List<Placement> result, List<LightPlacement> lights, List<CollisionBox> boxes, List<ReflectionVolume> reflections, List<LocalWind> winds, List<MovingSound> sounds, List<ClimbLine> climbs, LayerStats stats, HashSet<string> chain, int depth, PlacedWith with = default, LayerExtras extras = null )
	{
		if ( depth > MaxPrefabDepth ) { stats.DepthCapped++; return; }
		// a prefab inside itself would recurse forever; the same prefab twice as siblings is ordinary
		if ( !chain.Add( prefab ) ) { stats.Cycles++; return; }
		stats.MaxDepth = Math.Max( stats.MaxDepth, depth );
		try
		{
			var p = fs.ReadEbx( prefab );
			if ( p?.Root is null ) return;
			var wiring = PrefabWiring.Read( p, with ); var timelines = Timelines.Read( p, wiring );
			if ( timelines is not null && sounds is not null ) foreach ( var (sound, motion) in timelines.Sounds( fs ) ) { sound.Carrier = new() { Motion = motion, Standing = parent, Parent = with.Carrier?.Place( parent ) ?? parent, On = with.Carrier }; sounds.Add( sound ); }
			// a propaganda speaker, a blimp, the club's music; and what its lights take from it
			Announcer placed = null; if ( extras is not null && !with.Hidden && Announcer.Read( fs, prefab, p ) is { } speaks ) extras.Announcers.Add( placed = speaks.At( parent, with.Carrier ) );
			var drives = lights is not null || extras is not null ? LightDrive.Read( p, placed, placed?.Pulse ?? 0 ) : null;
			// a security camera: its head is the controller's to place and turn
			SecurityCamera camera = null; if ( extras is not null && !with.Hidden && (camera = SecurityCamera.Read( fs, prefab, p, parent, with.Values )) is not null ) extras.Cameras.Add( camera );
			// a door that works has its logic beside it (gameplay/interactive/door/pf_doorlogic), and what that is given: 1660725334 whether it is on (its
			// culling's Enabled), -1112179773 / 723857592 the approaches it writes off for the animation (Door.DisableLeft / RightHingedApproach)
			DoorLogic door = null;
			if ( p.Objects.FirstOrDefault( o => o?.Type == "SpatialPrefabReferenceObjectData" && Name( fs, o["Blueprint"] )?.EndsWith( "/pf_doorlogic", StringComparison.OrdinalIgnoreCase ) == true ) is { } doorLogic )
			{
				var said = wiring?.GivenTo( doorLogic ); bool Said( int field, bool none ) => said is not null && said.TryGetValue( field, out var v ) && v is bool b ? b : none;
				door = new( p.Objects.FirstOrDefault( o => o?.Type == "PamAntDrivenMeshPartsEntityData" )?.Get<float>( "InitialYawRotationOffset" ) ?? 0, Said( -1112179773, false ), Said( 723857592, false ), Said( 1660725334, true ) );
			}
			// what a timeline here moves rides on that; the rest on whatever this prefab rides on. A track has no scale: the thing keeps its own
			Carrier Moving( EbxObject o, Matrix4x4 own )
			{
				if ( timelines?.Of( o ) is not { } motion ) return with.Carrier;
				return new() { Motion = motion, Standing = own * parent, Parent = with.Carrier?.Place( parent ) ?? parent, On = with.Carrier, Scale = motion.Turns ? Vector3.One : new( new Vector3( own.M11, own.M12, own.M13 ).Length(), new Vector3( own.M21, own.M22, own.M23 ).Length(), new Vector3( own.M31, own.M32, own.M33 ).Length() ) };
			}
			// what a character's activity here takes in hand (a habitat's coffee cup): the habitat shows it, here and in the hand
			var held = HabitatsHold ? HeldIn( p ) : null;
			foreach ( var ptr in p.Root.List( "Objects" ) )
			{
				var o = p.Resolve( ptr );
				if ( held is not null && o is not null && held.Contains( o ) ) { stats.Skip( "held by a character" ); continue; }
				if ( o is null ) continue;
				if ( wiring is not null ) { o = wiring.Set( o ); if ( o.Type != "ObjectReferenceObjectData" && o.Get<bool>( "Excluded" ) ) { stats.Excluded++; continue; } }
				if ( with.Hidden && o.Type is not ("ObjectReferenceObjectData" or "SpatialPrefabReferenceObjectData" or "ReferenceObjectData") ) continue;
				if ( lights is not null && ReadLight( o, parent ) is { } light ) { light.Carrier = Moving( o, Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) ); light.Drive = drives?.GetValueOrDefault( o.Index ); lights.Add( light ); continue; }
				if ( boxes is not null && ReadBox( o, parent ) is { } box ) { if ( door is null ) boxes.Add( box ); continue; }   // a door's own box stands in its way when it is open
				if ( reflections is not null && ReadReflection( o, parent ) is { } reflection ) { reflections.Add( reflection ); continue; }
				if ( winds is not null && ReadWind( o, parent ) is { } wind ) { winds.Add( wind ); continue; }
				if ( climbs is not null && ReadClimb( o, parent ) is { } climb ) { climbs.Add( climb ); continue; }
				if ( extras is not null && o.Type == "EffectReferenceObjectData" )
				{
					if ( !o.Get<bool>( "AutoStart", true ) || Name( fs, o["Blueprint"] ) is not { } effect ) { stats.Skip( "effect that waits to be set off" ); continue; } var at = Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) );
					extras.Effects.Add( new() { Effect = effect, Transform = at * parent, Carrier = Moving( o, at ) } ); continue;
				}
				if ( extras is not null && o.Type == "PamCustomArcEntityData" )
				{
					if ( o.Get<bool>( "Enabled", true ) ) extras.Arcs.Add( new() { Transform = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent, HalfExtents = o["HalfExtents"] is EbxObject he ? new Vector3( he.Get<float>( "x" ), he.Get<float>( "y" ), he.Get<float>( "z" ) ) : Vector3.Zero,
						ForwardSpeed = o.Get<float>( "ForwardSpeed" ), JumpHeight = o.Get<float>( "JumpHeight" ), Type = o["ArcType"] is EbxEnum at ? at.Value : Convert.ToInt32( o["ArcType"] ?? 0 ), Bidirectional = o.Get<bool>( "Bidirectional" ) } );
					continue;
				}
				if ( extras is not null && o.Type == "PamMovementExclusionEntityData" ) { if ( MovementExclusion.Read( o, parent ) is { } excluded ) extras.MovementExclusions.Add( excluded ); continue; }
				if ( extras is not null && o.Type == "PamGameSplineEntityData" )
				{
					// a line Faith uses, or any with a rope along it
					var link = p.Root.List( "LinkConnections" ).OfType<EbxObject>().FirstOrDefault( l => Convert.ToInt32( l["SourceFieldId"] ?? 0 ) == GameSplineRope.Link && p.Resolve( l["Source"] )?.Index == o.Index );
					var rope = link is not null && p.Resolve( link["Target"] ) is { } hung ? GameSplineRope.Read( fs, hung ) : null; var spline = GameSpline.Read( o, parent );
					if ( (spline ?? GameSpline.Read( o, parent, true )) is { } line ) { line.Rope = rope; if ( o.InstanceGuid != Guid.Empty ) extras.LineOf[o.InstanceGuid] = line; if ( spline is not null || rope is not null ) { extras.Splines.Add( line ); continue; } }
				}
				if ( extras is not null && GameSplineRope.Read( fs, o ) is { } hangs ) { if ( o.InstanceGuid != Guid.Empty ) extras.RopeOf[o.InstanceGuid] = hangs; continue; }
				if ( extras is not null && o.Type == "PamUncontrollableSlideEntityData" ) { if ( UncontrollableSlide.Read( o, parent ) is { } slide ) extras.UncontrollableSlides.Add( slide ); continue; }
				if ( extras is not null && o.Type == "EmitterExclusionVolumeData" ) { if ( o.Get<bool>( "Enabled", true ) ) extras.Exclusions.Add( Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent ); continue; }
				if ( extras is not null && o.Type == "LensFlareEntityData" )
				{
					if ( o.Get<bool>( "Enabled", true ) && LampFlare.Read( fs, o ) is { } flare ) { var at = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ); extras.Flares.Add( new() { Flare = flare, Transform = at * parent, Carrier = Moving( o, at ), Group = wiring?.GroupOf( o ) ?? 0 } ); } continue;
				}
				if ( extras is not null && o.Type == "SimpleVolumetricsEntityData" )
				{
					var at = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ); var lies = at * parent; float radius = new Vector3( lies.M11, lies.M12, lies.M13 ).Length(); var glows = FxRecipe.ToVec3( o["Emission"] ) * o.Get<float>( "EmissionScale", 1 );
					if ( o.Get<bool>( "Enabled", true ) && radius > 0.01f && glows.LengthSquared() > 1e-8f ) extras.Balls.Add( new() { Emission = glows, Radius = radius, Exponent = MathF.Max( o.Get<float>( "Exponent", 2 ), 0.05f ), Fades = MathF.Max( o.Get<float>( "FadeOutStartRadius", -1 ), 0 ), Group = o["GroupID"] is { } g ? Convert.ToInt32( g ) : 0, Transform = lies, Carrier = Moving( o, at ), Drive = drives?.GetValueOrDefault( o.Index ), Colour = FxRecipe.ToVec3( o["Emission"] ), Strength = o.Get<float>( "EmissionScale", 1 ) } ); continue;
				}
				bool plain = o.Type == "ReferenceObjectData", free = with.Loose || plain, hidden = with.Hidden || !o.Get<bool>( "Visible", true ) || !o.Get<bool>( "Enabled", true );
				bool isObject = plain || o.Type == "ObjectReferenceObjectData";
				bool isPrefab = o.Type == "SpatialPrefabReferenceObjectData";
				if ( !isObject && !isPrefab ) { stats.Skip( o.Type ); continue; }

				stats.Objects++;
				if ( o.Get<bool>( "Excluded" ) ) { stats.Excluded++; continue; }
				var target = Name( fs, o["Blueprint"] );
				if ( target is null ) { stats.Skip( "unresolved blueprint" ); continue; }
				var own = Transforms.LinearTransform( o.Get<EbxObject>( "BlueprintTransform" ) ); var t = own * parent; var carrier = Moving( o, own ); if ( carrier is not null && target.Contains( "/monorail_train", StringComparison.OrdinalIgnoreCase ) ) carrier.Hangs = true;

				switch ( fs.EbxRootType.GetValueOrDefault( target ) )
				{
					case "ObjectBlueprint":
						if ( extras is not null && !hidden ) foreach ( var (flare, at) in FlaresOn( fs, target ) ) extras.Flares.Add( new() { Flare = flare, Transform = t, On = at, Carrier = carrier, Group = wiring?.GroupOf( o ) ?? 0 } );
						result.Add( new Placement { Blueprint = target, Transform = t, Variation = Name( fs, o["ObjectVariation"] ) is { } livery ? ShaderDatabase.HashName( livery ) : with.Variation, Loose = free, Hidden = hidden, Channel = wiring?.ChannelOf( o ), Group = wiring?.GroupOf( o ) ?? 0, Carrier = carrier, Door = target[(target.LastIndexOf( '/' ) + 1)..].StartsWith( "door_", StringComparison.OrdinalIgnoreCase ) ? door : null } );
						break;
					case "ClothObjectBlueprint":
						result.Add( new Placement { Blueprint = target, Transform = t, Variation = Name( fs, o["ObjectVariation"] ) is { } dye ? ShaderDatabase.HashName( dye ) : with.Variation, Cloth = true, Hidden = hidden, Carrier = carrier } );
						break;
					case "SpatialPrefabBlueprint":
						if ( extras is not null && !hidden && target.StartsWith( "animations/prefabs/npc/cnstr_worker/", StringComparison.OrdinalIgnoreCase ) ) extras.Workers.Add( (target, t) );
						stats.Prefabs++;
						WalkPrefab( fs, target, t, result, lights, boxes, reflections, winds, sounds, climbs, stats, chain, depth + 1, new( wiring?.GivenTo( o ), wiring?.ShownOn( o ), free, with.Hidden || camera is not null && o.Index == camera.HeadIndex, null, carrier, Name( fs, o["ObjectVariation"] ) is { } given ? ShaderDatabase.HashName( given ) : with.Variation ), extras );   // Visible and Enabled on a prefab are only names of its own values
						// (its ObjectVariation, set on 261 prefab references in the city's layers, goes to what is inside unless that names its own - user
						// 2026-12-21; INFERRED: the inner reference's own wins, the engine's creation-info rule is not read)
						break;
					case var other:
						stats.Skip( other ?? "unknown blueprint type" );
						break;
				}
			}
		}
		finally
		{
			chain.Remove( prefab );
		}
	}

	/// <summary>
	/// A fan, a vent, a draught: what blows on cloth in one place. Null for anything else, and for the blasts that missions
	/// set off (ForceAsInstantVelocity 1, up to 5,000 m/s).
	/// </summary>
	static LocalWind? ReadWind( EbxObject o, Matrix4x4 parent )
	{
		bool cone = o.Type == "LocalWindForceConeEntityData";
		if ( !cone && o.Type != "LocalWindForceSphereEntityData" || o.Get<float>( "ForceAsInstantVelocity" ) >= 1 ) return null;
		var t = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent; float degrees = MathF.PI / 360;   // whole angles, as the lights' are
		return new LocalWind
		{
			Position = t.Translation,
			// out of the back, as the spot lights shine: in the air conditioners with ribbons it stands behind the grille that way
			Direction = cone ? -Vector3.Normalize( new Vector3( t.M31, t.M32, t.M33 ) ) : Vector3.Zero,
			Strength = o.Get<float>( "Strength" ), Hardness = Math.Clamp( o.Get<float>( "Hardness" ), 0, 1 ),
			Variation = o.Get<float>( "Variation" ), VariationRate = o.Get<float>( "VariationRate" ), MicroVariation = o.Get<float>( "MicroVariation" ),
			Inner = cone ? o.Get<float>( "InnerRadius" ) : 0, Reach = o.Get<float>( cone ? "OuterRadius" : "Radius" ),
			InnerAngle = o.Get<float>( "ConeInnerAngle" ) * degrees, OuterAngle = o.Get<float>( "ConeOuterAngle" ) * degrees,
		};
	}

	/// <summary>A ladder's or a climbable pipe's line; null for anything else, the other things to swing, balance or slide on among them.</summary>
	static ClimbLine? ReadClimb( EbxObject o, Matrix4x4 parent )
	{
		if ( o.Type != "PamGameSplineEntityData" || !o.Get<bool>( "Enabled", true ) || o["SplineType"]?.ToString() is not ("GameSplineType_Ladder" or "GameSplineType_Pipe" or "GameSplineType_FreeClimb") ) return null;
		static Vector3 V( object v ) => v is EbxObject p ? new( p.Get<float>( "x" ), p.Get<float>( "y" ), p.Get<float>( "z" ) ) : Vector3.Zero;
		var points = o.List( "LocalPoints" ); if ( points.Count < 2 ) return null; var t = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent;
		if ( o["SplineType"].ToString() == "GameSplineType_FreeClimb" )
			return new ClimbLine { Bottom = Vector3.Transform( V( points[0] ), t ), Top = Vector3.Transform( V( points[^1] ), t ), Normal = Vector3.TransformNormal( V( o.List( "Normals" ).FirstOrDefault() ), t ), FreeClimb = true, SplineRadius = o.Get<float>( "SplineRadius", 1 ) };
		// every ladder and pipe runs from its first point at the bottom (the spline's t 0) to the top (t 1; checked 2026-12-21 on all 30 and 58)
		var (a, b) = (Vector3.Transform( V( points[0] ), t ), Vector3.Transform( V( points[^1] ), t ));
		if ( b.Y - a.Y < 0.5f ) return null;
		return new ClimbLine { Bottom = a, Top = b, Normal = Vector3.TransformNormal( V( o.List( "Normals" ).FirstOrDefault() ), t ), Pipe = o["SplineType"].ToString() == "GameSplineType_Pipe",
			ExitAtStart = o.Get<bool>( "ExitAtStart", true ), ExitAtEnd = o.Get<bool>( "ExitAtEnd", true ), SplineRadius = o.Get<float>( "SplineRadius", 1 ) };
	}

	/// <summary>A reflection volume; null for anything else or a disabled one.</summary>
	static ReflectionVolume? ReadReflection( EbxObject o, Matrix4x4 parent )
	{
		if ( o.Type is not ("PbrBoxReflectionVolumeEntityData" or "PbrSphereReflectionVolumeEntityData" or "PbrDistantReflectionVolumeEntityData") || !o.Get<bool>( "Enabled", true ) ) return null;
		var offset = o.Get<EbxObject>( "LocalOffset" );
		return new ReflectionVolume
		{
			Transform = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent,
			LocalOffset = offset is null ? Vector3.Zero : new Vector3( offset.Get<float>( "x" ), offset.Get<float>( "y" ), offset.Get<float>( "z" ) ),
			Distant = o.Type == "PbrDistantReflectionVolumeEntityData", Sphere = o.Type == "PbrSphereReflectionVolumeEntityData",
			CaptureDistance = o.Get<float>( "CaptureDistance" ), CaptureFade = o.Get<float>( "CaptureFadeDistance" ),
			Expand = o.Get<float>( "InfluenceExpandDistance" ), Fade = o.Get<float>( "InfluenceFadeDistance" ),
			CaptureSky = o.Get<bool>( "CaptureSky" ), SkyVisibilityAsAO = o.Get<bool>( "UseSkyVisibilityAsAO" ),
		};
	}

	/// <summary>An OBB / PamOBB collision volume; null for anything else or a disabled one.</summary>
	static CollisionBox? ReadBox( EbxObject o, Matrix4x4 parent )
	{
		bool pam = o.Type == "PamOBBCollisionEntityData";
		if ( !pam && o.Type != "OBBCollisionEntityData" ) return null;
		if ( !o.Get<bool>( "Enabled", true ) ) return null;
		var he = o.Get<EbxObject>( "HalfExtents" );
		var layer = o.Get<EbxEnum>( "CollisionLayer" ).Name ?? "";
		const string prefix = "RigidBodyCollisionLayer_";
		return new CollisionBox
		{
			Transform = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent,
			HalfExtents = he is null ? Vector3.Zero : new Vector3( he.Get<float>( "x" ), he.Get<float>( "y" ), he.Get<float>( "z" ) ),
			Layer = layer.StartsWith( prefix ) ? layer[prefix.Length..] : layer,
			Pam = pam,
			Material = PhysicsMaterials.Number( o.Get<EbxObject>( "Material" )?.Get<uint>( "Packed" ) ?? 0 ),
			CantClimb = o.Get<bool>( "CantClimb" ),
			CantVault = o.Get<bool>( "CantVault" ),
			CantWallrun = o.Get<bool>( "CantWallrun" ),
			CantStand = o.Get<bool>( "CantStand" ),
		};
	}

	/// <summary>A PbrSphere/Spot/RectangularLightEntityData as a placement; null for anything else or a disabled light.</summary>
	internal static LightPlacement? ReadLight( EbxObject o, Matrix4x4 parent )
	{
		LightKind kind;
		switch ( o.Type )
		{
			case "PbrSphereLightEntityData": kind = LightKind.Sphere; break;
			case "PbrSpotLightEntityData": kind = LightKind.Spot; break;
			case "PbrRectangularLightEntityData": kind = LightKind.Rect; break;
			default: return null;
		}
		if ( !o.Get<bool>( "Enabled", true ) ) return null;

		static Vector3 V( EbxObject v ) => v is null ? Vector3.One : new Vector3( v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) );
		var color = o.Get<EbxEnum>( "LightColorMode" ).Name == "LightColorMode_Temperature"
			? Kelvin( Convert.ToSingle( o["Temperature"] ?? 6500 ) )
			: V( o.Get<EbxObject>( "Color" ) );
		float dimmer = o.Get<float>( "Dimmer" );

		return new LightPlacement
		{
			Kind = kind,
			Transform = Transforms.LinearTransform( o.Get<EbxObject>( "Transform" ) ) * parent,
			Color = color,
			Intensity = o.Get<float>( "Intensity" ) * (dimmer <= 0 ? 1 : dimmer),
			Luminance = o.Get<EbxEnum>( "LightUnit" ).Name == "LightUnitType_Luminance",
			AttenuationRadius = o.Get<float>( "AttenuationRadius" ),
			OuterAngle = o.Get<float>( "OuterAngle" ),
			InnerAngle = o.Get<float>( "InnerAngle" ),
			RectangularShape = o.Get<EbxEnum>( "Shape" ).Name == "RectangularLightShape_Rectangular",
			Width = o.Get<float>( "Width" ),
			Height = o.Get<float>( "Height" ),
			Group = o["GroupID"] is { } g ? Convert.ToInt32( g ) : 0,
			RadiosityOnly = !o.Get<bool>( "AffectDiffuse" ) && !o.Get<bool>( "AffectSpecular" ),
			AffectRadiosity = o.Get<bool>( "AffectRadiosity", true ),
			RadiosityColorScale = V( o.Get<EbxObject>( "RadiosityColorScale" ) ),
			ShadowCull = o.Get<float>( "ShadowCullDistance" ), ShadowFade = o.Get<float>( "ShadowFadeDistance" ),
			CastShadows = o.Get<bool>( "CastShadowsEnable" ) && o.Get<EbxEnum>( "CastShadows" ).Name != "QualityScalableEnabled_Disabled",
		};
	}

	/// <summary>
	/// Colour temperature to linear RGB: the usual blackbody fit (sRGB), linearised. Frostbite's own
	/// conversion is engine code; this is an approximation.
	/// </summary>
	public static Vector3 Kelvin( float kelvin )
	{
		float t = Math.Clamp( kelvin, 1000f, 40000f ) / 100f;
		float r = t <= 66 ? 255 : 329.698727446f * MathF.Pow( t - 60, -0.1332047592f );
		float g = t <= 66 ? 99.4708025861f * MathF.Log( t ) - 161.1195681661f : 288.1221695283f * MathF.Pow( t - 60, -0.0755148492f );
		float b = t >= 66 ? 255 : t <= 19 ? 0 : 138.5177312231f * MathF.Log( t - 10 ) - 305.0447927307f;
		static float Lin( float c ) { c = Math.Clamp( c / 255f, 0, 1 ); return c <= 0.04045f ? c / 12.92f : MathF.Pow( (c + 0.055f) / 1.055f, 2.4f ); }
		return new Vector3( Lin( r ), Lin( g ), Lin( b ) );
	}

	static string Name( FrostbiteFileSystem fs, object pointer )
		=> pointer is EbxPointer { Kind: EbxPointerKind.External } p && fs.EbxByGuid.TryGetValue( p.FileGuid, out var n ) ? n : null;

	/// <summary>A group compound instance's placement: its scale, then its rotation rows and translation.</summary>
	public static Matrix4x4 HavokTransform( HkCompoundInstance i )
	{
		var m = new Matrix4x4(
			i.Row0.X, i.Row0.Y, i.Row0.Z, 0,
			i.Row1.X, i.Row1.Y, i.Row1.Z, 0,
			i.Row2.X, i.Row2.Y, i.Row2.Z, 0,
			i.Translation.X, i.Translation.Y, i.Translation.Z, 1 );
		return Matrix4x4.CreateScale( i.Scale ) * m;
	}
}
