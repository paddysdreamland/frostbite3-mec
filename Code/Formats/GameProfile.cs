using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// What one Frostbite game does its own way, for the engine's readers. A game builds its own types on Frostbite's, named with its prefix
/// (Catalyst's is Pam, for Pamplona), in three ways, and the data shows only the first:
/// <list type="bullet">
/// <item>a subclass (PamCharacterProxyData : CharacterProxyData): <see cref="EbxObject.Kinds"/> lists the Frostbite type, so a reader that
/// matches on that needs nothing from here;</item>
/// <item>a copy with changes, made beside the Frostbite type rather than from it (PamDelayEntityData is DelayEntityData and UseRealTimeClock,
/// both made from EntityData): the game names the Frostbite type each works as in <see cref="WorksAs"/>;</item>
/// <item>a kind of its own (PamMoveTrackerEntityData, PamCameraShakeNodeData): the game adds those through the hooks below, or keeps the
/// system that reads them on its own side.</item>
/// </list>
/// Where a game keeps things (the level its shared tables are in, its folders, the names of its rigs) comes from here too. The game's side
/// makes one and hands it to <see cref="FrostbiteFileSystem"/> (Catalyst: Frostbite3.MirrorsEdgeCatalyst.Data.CatalystProfile).
/// <see cref="None"/> knows no game: the readers then do only what every Frostbite game shares.
/// </summary>
public class GameProfile
{
	public static readonly GameProfile None = new();

	/// <summary>The game's name, as the shaders made from its data are labelled.</summary>
	public string Title { get; init; } = "Frostbite";
	/// <summary>The level whose material grid (materialgrid_win32) the game's materials, impacts and surfaces come from.</summary>
	public string MainLevel { get; init; }
	/// <summary>The game's copies of Frostbite types, by its own type: the Frostbite type each one works as.</summary>
	public IReadOnlyDictionary<string, string> WorksAs { get; init; } = new Dictionary<string, string>();

	/// <summary>What a node of one of the game's own kinds gives out on a field, in a <see cref="LogicGraph"/>; false: not one of the game's.</summary>
	public delegate bool LogicValue( LogicGraph graph, LogicGraph.Node node, int field, out object value );
	/// <summary>The game's own kinds in the logic graph that give out values (null: none).</summary>
	public LogicValue LogicOutput { get; init; }
	/// <summary>Kinds of the game's own sound-patch nodes (the type without NodeData) that a <see cref="SoundGraph"/> keeps and does nothing with.</summary>
	public IReadOnlySet<string> AudioNodes { get; init; } = new HashSet<string>();

	/// <summary>Where the material grid's effects, sounds and decals are (<see cref="ImpactEffects"/> tells them apart by folder).</summary>
	public string EffectFolder { get; init; } = "";
	public string SoundFolder { get; init; } = "";
	public string DecalFolder { get; init; } = "";
	/// <summary>Under a level's folder: its visual environments (the wind cloth feels, <see cref="ClothWind"/>).</summary>
	public string VisualEnvironmentFolder { get; init; }
	/// <summary>
	/// The folders characters are kept in by kind (CharacterFolder + kind + "/") and the skeletons for them (SkeletonPrefix + kind): where
	/// several skeletons fit a mesh, its folder decides (<see cref="Skeletons.Of"/>).
	/// </summary>
	public string CharacterFolder { get; init; } = "";
	public string SkeletonPrefix { get; init; } = "";
	public string[] CharacterKinds { get; init; } = [];
	/// <summary>The folder a level keeps its swarms in (null: no crowds), the animation rig for a skeleton's name, and clips to stand in that no swarm plays (<see cref="CrowdClips"/>).</summary>
	public string CrowdFolder { get; init; }
	public Func<string, string> CrowdRig { get; init; } = _ => null;
	public (string Clip, string Rig, string Skeleton)[] CrowdStanding { get; init; } = [];
	/// <summary>Whether a crowd skeleton is a woman's: a swarm has a man's body and a woman's (<see cref="Crowds"/>).</summary>
	public Func<string, bool> WomansSkeleton { get; init; } = _ => false;
}
