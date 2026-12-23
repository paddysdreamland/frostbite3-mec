using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// What a blow lands on: which part of the body, how that sounds and what comes off it. The sounds are those of Faith's blows
// (faith_combat_melee), which differ by what they hit; what flies about is the material grid's, as for anything that meets something.
public sealed partial class CatalystEnemy
{
	/// <summary>Parts of the body, each with the game's number for it (ImpactZone) and which bones we take for it. What it sounds like and is made of is the kind's (EnemyKind.Zones).</summary>
	static readonly (string Bones, int Number)[] Zones = [("Head", 1), ("Neck", 6), ("Spine1 Spine2 Spine3", 2), ("Hips Spine", 3), ("UpLeg Leg Foot", 4), ("Shoulder Arm ForeArm Hand", 5)];
	/// <summary>The kind as every machine has read it, for what is seen and heard.</summary>
	EnemyKind made; CatalystEcho echo;
	(int Sound, int Material) ZoneOf( int zone ) => made is not null && made.Zones.TryGetValue( Zones[zone].Number, out var z ) ? z : (zone == 0 ? 0 : 4, zone == 0 ? CatalystImpacts.Head : CatalystImpacts.Body);
	const string FaithHits = "me_sound/character/faith/melee/faith_combat_melee"; const uint Hardness = 3580227872, Heavy = 3786006068;
	static readonly string[] Sides = ["", "Left", "Right"];
	(BoneCollection.Bone Bone, int Zone)[] struckBones; Model struckOf;

	/// <summary>The part nearest to a place, and where exactly it is.</summary>
	(int Zone, Vector3 At) Part( Vector3 at )
	{
		if ( struckOf != Renderer.Model )
		{
			struckOf = Renderer.Model; var all = new List<(BoneCollection.Bone, int)>(); for ( int z = 0; z < Zones.Length; z++ ) foreach ( var name in Zones[z].Bones.Split( ' ' ) ) foreach ( var side in Sides ) if ( struckOf.Bones.GetBone( side + name ) is { } b ) all.Add( (b, z) );
			struckBones = all.ToArray();
		}
		float least = float.MaxValue; var found = (3, at);
		foreach ( var (bone, zone) in struckBones )
		{
			if ( !Renderer.TryGetBoneTransform( bone, out var from ) ) continue;
			// a limb reaches from its own joint to the next one
			var to = bone.Children.Select( c => Renderer.TryGetBoneTransform( c, out var t ) ? t.Position : from.Position ).OrderByDescending( p => p.DistanceSquared( from.Position ) ).Append( from.Position ).First(); var along = to - from.Position; if ( zone == 0 ) to = from.Position + Vector3.Up * 4;
			float share = along.LengthSquared > 0.01f ? Math.Clamp( Vector3.Dot( at - from.Position, along ) / along.LengthSquared, 0, 1 ) : 0; float far = at.Distance( from.Position + along * share ) - (zone is 2 or 3 ? 5 : 0); if ( far < least ) (least, found) = (far, (zone, from.Position + along * share));
		}
		return found;
	}

	/// <summary>
	/// Somebody has struck it with their own hands. A blow that is one of Faith's or more counts as a kick, a lesser one as a punch, and the
	/// last one has an effect of its own; what comes from farther off is a shot, and that has its own sound.
	/// </summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	void Felt( Vector3 at, Vector3 way, bool kick, bool ends, bool heavy )
	{
		if ( Application.IsHeadless || !Renderer.IsValid() || !Renderer.SceneModel.IsValid() || Part( at ) is var (zone, _) && zone < 0 || (heardOf ?? Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) as CatalystMount) is not { Frostbite: not null } host ) return;
		// on a helmet it sounds like one
		var helmet = zone == 0 ? wears.FirstOrDefault( w => w.IsValid() && w.Whole )?.What : null;
		Ears?.Play( host, FaithHits, SoundGraph.Id( kick ? "HitFoot" : "HitHand" ), () => at, 0, 0, [(Hardness, helmet is { Sound: >= 0 } ? helmet.Sound : ZoneOf( zone ).Sound), (Heavy, heavy || ends ? 1 : 0)] ); Cries( zone );
		Scene.GetSystem<CatalystEffects>()?.Meet( host, ends ? CatalystImpacts.LastBlow : CatalystImpacts.Blow, helmet is { Material: >= 0 } ? helmet.Material : ZoneOf( zone ).Material, at, way ); if ( echo.IsValid() && !ends ) echo.Struck();
	}

	// ---- the helmet ----

	/// <summary>What is left of its helmet, of a hundred. The game has it crack at 95 and burst at 45; that a blow on the head takes as much off it as off its wearer is ours.</summary>
	[Sync( SyncFlags.FromHost )] public float HelmetLeft { get; set; } = 100;
	readonly List<CatalystWorn> wears = new(); readonly List<FrostbiteLamp> lamps = new(); float wornTo = 100;

	void PutOn( EnemyKind k )
	{
		if ( k.Gun is { } gun && Weapon.IsValid() ) foreach ( var l in gun.Lamps ) if ( FrostbiteLamp.Put( heardOf, l, Weapon ) is { } lamp ) gunLamps.Add( lamp );
		made = k; echo = CatalystEcho.Put( heardOf, k.Echo, Renderer );
		foreach ( var l in k.Lamps ) if ( FrostbiteLamp.Put( heardOf, l, Renderer, EnemyClips.SkeletonOf( heardOf ) ) is { } lamp ) lamps.Add( lamp );
		if ( k.Gun is { } arm ) Scene.GetSystem<CatalystHoles>()?.Ready( heardOf, arm.Material ); Shines( k );
		if ( k.Worn.Count == 0 ) return; var skeleton = EnemyClips.SkeletonOf( heardOf ); Scene.GetSystem<CatalystEffects>()?.Ready( heardOf, k.Worn.SelectMany( w => w.States ).SelectMany( s => s.Shards ) );
		foreach ( var w in k.Worn ) if ( CatalystWorn.Put( heardOf, w, Renderer, skeleton ) is { } put ) { put.Left( HelmetLeft, true ); wears.Add( put ); } wornTo = HelmetLeft;
	}
	readonly List<FrostbiteLamp> gunLamps = new(); GameObject headlamp; BoneCollection.Bone lampOn; Transform lampLies;
	void LampStands() { if ( headlamp.IsValid() && Renderer.TryGetBoneTransform( lampOn, out var at ) ) headlamp.WorldTransform = at.WithScale( 1 ).ToWorld( lampLies ); }

	/// <summary>The one for training has a lamp on its head that throws light (LightAttachments). How its angles are meant is our reading: a little down, and ahead.</summary>
	void Shines( EnemyKind k )
	{
		if ( k.Headlamp is not { } l || headlamp.IsValid() ) return; var skeleton = EnemyClips.SkeletonOf( heardOf ); int i = Array.FindIndex( skeleton.Bones, b => CatalystWorn.Hash( b ) == l.Bone ); if ( i < 0 || Renderer.Model?.Bones.GetBone( skeleton.Bones[i] ) is not { } on ) return; lampOn = on;
		headlamp = new GameObject( Renderer.GameObject.Parent, true, "headlamp" ) { NetworkMode = NetworkMode.Never }; headlamp.Flags |= GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked; var rests = CatalystLevel.ToTransform( skeleton.Model[i] ).Rotation;
		lampLies = new Transform( rests.Inverse * (MeshSetModelLoader.ToSbox( l.At ) * Metre), rests.Inverse * Rotation.From( -l.Turned.X, 0, 0 ) );
		var lamp = headlamp.AddComponent<SpotLight>(); lamp.Radius = l.Reach * Metre; lamp.ConeOuter = l.Angle / 2; lamp.ConeInner = l.Angle / 4; lamp.Shadows = false; lamp.LightColor = new Color( l.Colour.X, l.Colour.Y, l.Colour.Z ) * (l.Lumens * CatalystEffects.Lumen * CatalystEffects.Light);
	}
	/// <summary>The lights of its suit go out when it dies.</summary>
	void Dims1() { if ( !Renderer.IsValid() ) return; foreach ( var part in Renderer.GameObject.Parent.Children ) if ( part.Name.StartsWith( "body" ) && part.GetComponent<ModelRenderer>() is { Model: { } m } r ) for ( int i = 0; i < m.Materials.Length; i++ ) if ( LiftedMaterials.Dead( r.Materials.GetOverride( i ) ?? m.Materials[i] ) is { } dark ) r.Materials.SetOverride( i, dark ); }

	/// <summary>What is left of its armour on chest and belly, of a hundred. A Sentinel's cracks at ninety (BreakableVisualUnlocks).</summary>
	[Sync( SyncFlags.FromHost )] public float ChestLeft { get; set; } = 100; bool cracked;
	void Cracks() { if ( cracked || made is null || heardOf is null || made.Cracks.Count == 0 || ChestLeft >= made.CracksAt ) return; cracked = true; foreach ( var (mesh, livery) in made.Cracks ) Variations.Swap( heardOf, Renderer, mesh, livery ); }
	void Wears() { if ( wornTo == HelmetLeft ) return; wornTo = HelmetLeft; foreach ( var w in wears ) if ( w.IsValid() ) w.Left( HelmetLeft ); Dark(); }
	/// <summary>Its lamps are in the helmet: they go out with it (ours).</summary>
	void Dark() { if ( wears.Count == 0 || wears.Any( w => w.IsValid() && w.Whole ) ) return; foreach ( var l in lamps ) if ( l.IsValid() ) l.DestroyGameObject(); lamps.Clear(); headlamp?.Destroy(); }

	/// <summary>Where a blow from there meets it: where s&amp;box says, or else at the height of the chest on the side it came from.</summary>
	Vector3 Meets( Vector3 said, Vector3 from )
	{
		var way = (WorldPosition - from).WithZ( 0 ).Normal; if ( !said.IsNearZeroLength && said.Distance( WorldPosition + Vector3.Up * Metre ) < 1.3f * Metre && (said - WorldPosition).WithZ( 0 ).Length > 2 ) return said;
		return (said.IsNearZeroLength ? WorldPosition + Vector3.Up * 1.35f * Metre : said.WithZ( Math.Clamp( said.z, WorldPosition.z + 0.2f * Metre, WorldPosition.z + 1.8f * Metre ) )) - way * 0.2f * Metre;
	}

	/// <summary>It has been thrown against a wall: dust comes off it, which one depends on the wall.</summary>
	void AtWall()
	{
		if ( heardOf is null || !Renderer.TryGetBoneTransform( Renderer.Model.Bones.GetBone( "Spine2" ) ?? Renderer.Model.Bones.AllBones[0], out var back ) ) return;
		SceneTraceResult? wall = null; for ( int i = 0; i < 12; i++ ) { var tr = Clear( Scene.Trace.Ray( back.Position, back.Position + Rotation.FromYaw( i * 30 ).Forward * 1.2f * Metre ), "npc", "player" ).Run(); if ( tr.Hit && MathF.Abs( tr.Normal.z ) < 0.4f && (wall is not { } w || tr.Distance < w.Distance) ) wall = tr; }
		if ( wall is { } hit ) Scene.GetSystem<CatalystEffects>()?.Meet( heardOf, made?.Moves.GetValueOrDefault( "AIHitWall", CatalystImpacts.Thrown ) ?? CatalystImpacts.Thrown, SurfaceLoader.Material( hit.Surface ), hit.HitPosition, -hit.Normal );
	}
}
