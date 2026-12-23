using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;
using Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// Catalyst, for the engine's readers (<see cref="GameProfile"/>). Its own types carry Pam, for Pamplona. Of those the readers meet (checked
/// in Frosty's type list 2026-12-22): PamCharacterProxyData is made from CharacterProxyData and needs nothing here; PamDelayEntityData and
/// PamAreaTriggerData are copies of DelayEntityData and AreaTriggerEntityData, made beside them - the delay adds UseRealTimeClock, the
/// trigger adds UseBoundingBoxIntersectionCheck and has no Radius, UseCharacterEntity or UseRadiusWithGeometryTransform, none of which the
/// logic graph reads, and Catalyst has no AreaTriggerEntityData of Frostbite's own; the rest are Catalyst's alone.
/// </summary>
public static class CatalystProfile
{
	public static readonly GameProfile Instance = new()
	{
		Title = "Mirror's Edge Catalyst",
		MainLevel = "levels/sp/sp_maincity/sp_maincity",
		WorksAs = new Dictionary<string, string> { ["PamDelayEntityData"] = "DelayEntityData", ["PamAreaTriggerData"] = "AreaTriggerEntityData" },
		LogicOutput = Output,
		AudioNodes = new HashSet<string> { "PamCameraShake" },   // PamCameraShakeNodeData: it shakes the camera and plays nothing
		EffectFolder = "fx/", SoundFolder = "me_sound/", DecalFolder = "materials/materialgrid/",
		VisualEnvironmentFolder = "lighting/visualenvironments/",
		CharacterFolder = "characters/", SkeletonPrefix = "skeleton_", CharacterKinds = ["female", "male", "enemy"],
		CrowdFolder = "/crowds/",
		CrowdRig = name => name.Contains( "female" ) ? "Female" : name.Contains( "enemy" ) ? "Enemy" : "Male",
		WomansSkeleton = name => name.Contains( "female" ),
		// Crowd outfits no crowd in the city stands about in, so that they can be spawned all the same: the enforcer only ever patrols, and the
		// prisoners and Black November women are on a skeleton no crowd plays a clip for (and wear flat shoes, so not the one for heels).
		// Catalyst's clips; that these two go together is ours.
		CrowdStanding =
		[
			("Enforcer_Patrol_Idle", "Enemy", "characters/skeletons/skeleton_enemy_balc"),
			("Delivery_Give_Runner_Female_Idle", "Female", "characters/skeletons/skeleton_female_balc"),
		],
	};

	static readonly int Active = LogicGraph.Id( "Active" );

	/// <summary>What Catalyst's own kinds give out in a logic graph.</summary>
	static bool Output( LogicGraph graph, LogicGraph.Node node, int field, out object value )
	{
		switch ( node.Type )
		{
			case "PamProgressionFlagEntityData" or "PamMissionStatusEntityData": value = 0; return true;   // before the story
			case "PamCameraTransformEntityData": value = field == Active ? true : graph.CameraAt?.Invoke() is { } cam ? cam : Matrix4x4.Identity; return true;
		}
		value = null; return false;
	}
}

/// <summary>Catalyst's move trackers (PamMoveTrackerEntityData) in a character's logic.</summary>
public static class MoveTrackers
{
	/// <summary>The character's current move (MovementSystem.CurrentMove) changed: the move trackers' stop event of the old, start of the new.</summary>
	public static void Moved( this LogicGraph graph, int from, int to )
	{
		var trackers = graph.NodesOf( "PamMoveTrackerEntityData" );
		foreach ( var t in trackers )
			foreach ( var e in t.Data.List( "OutputEvents" ).OfType<EbxObject>() )
			{
				int value = Convert.ToInt32( e["EnumValue"] ?? 0 ), ev = Convert.ToInt32( (e["Event"] as EbxObject)?["Id"] ?? 0 ); bool start = e["isStartEvent"] is true;
				if ( (!start && value == from) ) graph.Fire( t, ev );
			}
		foreach ( var t in trackers )
			foreach ( var e in t.Data.List( "OutputEvents" ).OfType<EbxObject>() )
			{
				int value = Convert.ToInt32( e["EnumValue"] ?? 0 ), ev = Convert.ToInt32( (e["Event"] as EbxObject)?["Id"] ?? 0 ); bool start = e["isStartEvent"] is true;
				if ( start && value == to ) graph.Fire( t, ev );
			}
	}
}

/// <summary>Numbers of Catalyst's material grid: somebody thrown against a wall; one of Faith's blows; the last one of a fight; and what those hit (AiMelee's ZoneMaterialMappings).</summary>
public static class CatalystImpacts
{
	public const int Thrown = 91, Blow = 72, LastBlow = 103, Head = 23, Body = 24;
}
