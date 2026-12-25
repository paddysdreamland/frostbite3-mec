using System;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>What Faith may not do on a thing: the game's four flags, which its static models and its collision boxes carry (traced 2026-12-24).</summary>
public interface IPamTraversalFlags { bool CantClimb { get; } bool CantStand { get; } bool CantVault { get; } bool CantWallrun { get; } }

/// <summary>A collision box of a layer (PamOBBCollisionEntityData), beside its collider: what Faith may not do on it.</summary>
public sealed class PamOBBCollisionEntity : Component, IPamTraversalFlags
{
	[Property] public bool CantStand { get; set; }
	[Property] public bool CantClimb { get; set; }
	[Property] public bool CantVault { get; set; }
	[Property] public bool CantWallrun { get; set; }
}

/// <summary>A placed model (PamStaticModelEntityData), where the game's data forbids Faith something on it.</summary>
public sealed class PamStaticModelEntity : Component, IPamTraversalFlags
{
	[Property] public bool CantClimb { get; set; }
	[Property] public bool CantStand { get; set; }
	[Property] public bool CantVault { get; set; }
	[Property] public bool CantWallrun { get; set; }
}

/// <summary>The flags of what a trace hit, as the game's query gives them (0x143913840).</summary>
static class TraversalFlags
{
	public const int Climb = 2, Stand = 4, Vault = 8, Wallrun = 0x10, All = 0x1e;
	/// <summary>With all three of these the obstacle analysis passes a thing by as if it had not hit it (0x142f450c0).</summary>
	public const int NoObstacle = Climb | Vault | Wallrun;

	/// <summary>
	/// Characters forbid everything, as in the game (it says the same of vehicles; s&amp;box has no such kind, so what moves there stays open to
	/// her). A model or a box without the flags forbids nothing.
	/// </summary>
	public static int Of( SceneTraceResult hit )
	{
		if ( hit.GameObject is not { } go || !go.IsValid() ) return 0;
		if ( go.Tags.Has( "npc" ) || go.Tags.Has( "player" ) ) return All;
		return go.GetComponent<IPamTraversalFlags>() is { } f ? (f.CantClimb ? Climb : 0) | (f.CantStand ? Stand : 0) | (f.CantVault ? Vault : 0) | (f.CantWallrun ? Wallrun : 0) : 0;
	}

	/// <summary>Barbed wire: the physics material number 1.</summary>
	public static bool Barbed( SceneTraceResult hit ) => hit.Surface?.ResourcePath?.EndsWith( "/surfaces/material_1.surface", StringComparison.OrdinalIgnoreCase ) == true;
}
