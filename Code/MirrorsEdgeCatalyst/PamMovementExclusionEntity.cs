using System.Collections.Generic;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// A box in which some of Faith's moves are switched off (PamMovementExclusionEntityData, 925 in the game's files, traced 2026-12-24). It counts
/// while it is enabled, as the game's movement volumes do while their entities live. The box lies where its GameObject is; its half extents
/// run along the game's own axes, which are the GameObject's left (X), up (Y) and forward (Z), in metres.
/// </summary>
public sealed class PamMovementExclusionEntity : Component
{
	[Property] public Vector3 HalfExtents { get; set; } = new( 1, 1, 1 );
	[Property] public bool ExcludeVault { get; set; }
	[Property] public bool ExcludeHeaveUp { get; set; }
	[Property] public bool ExcludeHang { get; set; }
	[Property] public bool ExcludeWallrun { get; set; }
	[Property] public bool ExcludeMagrope { get; set; }

	/// <summary>What the query answers with (the game's bits, 0x143913180).</summary>
	public const int Vault = 2, Hang = 4, Wallrun = 8, Magrope = 0x10, HeaveUp = 0x20;

	int Bits => (ExcludeVault ? Vault : 0) | (ExcludeHang ? Hang : 0) | (ExcludeWallrun ? Wallrun : 0) | (ExcludeMagrope ? Magrope : 0) | (ExcludeHeaveUp ? HeaveUp : 0);

	static readonly List<PamMovementExclusionEntity> live = new();
	protected override void OnEnabled() { if ( !live.Contains( this ) ) live.Add( this ); }
	protected override void OnDisabled() => live.Remove( this );
	protected override void OnDestroy() => live.Remove( this );

	/// <summary>
	/// Everything the volumes at a point of the scene switch off: the bits of all that hold it; and vault and hang where a zip line, a swing or a
	/// balance beam runs within its own SplineRadius of the point (so she takes the bar as a bar, not as an edge).
	/// </summary>
	public static int At( Scene scene, Vector3 point )
	{
		int bits = 0;
		foreach ( var v in live ) if ( v.IsValid() && v.Scene == scene && v.Holds( point ) ) bits |= v.Bits;
		if ( (bits & (Vault | Hang)) != (Vault | Hang) && PamGameSplineEntity.Nearest( scene, point, 0, GameSplineType.Zipline | GameSplineType.Swing | GameSplineType.Balance ) is not null ) bits |= Vault | Hang;
		return bits;
	}

	/// <summary>The game's box test (0x1439b08a0, as <see cref="ArcVolume.Holds"/>): strictly inside; the size of the first axis scales all three.</summary>
	bool Holds( Vector3 point )
	{
		var t = WorldTransform; float metre = MeshSetModelLoader.MetresToUnits * System.MathF.Abs( t.Scale.y ); if ( metre < 1e-6f ) return false;
		var p = t.Rotation.Inverse * (point - t.Position) / metre; var h = HalfExtents;
		return System.MathF.Abs( p.y ) < h.x && System.MathF.Abs( p.z ) < h.y && System.MathF.Abs( p.x ) < h.z;
	}

	/// <summary>One of a level's volumes as a component under its zone.</summary>
	internal static void Put( GameObject parent, MovementExclusion v )
	{
		var go = new GameObject( parent, true, "movement exclusion" ) { NetworkMode = NetworkMode.Never, WorldTransform = CatalystLevel.ToTransform( v.Transform ) };
		var c = go.AddComponent<PamMovementExclusionEntity>( false );
		(c.HalfExtents, c.ExcludeVault, c.ExcludeHeaveUp, c.ExcludeHang, c.ExcludeWallrun, c.ExcludeMagrope) = (v.HalfExtents, v.Vault, v.HeaveUp, v.Hang, v.Wallrun, v.Magrope);
		c.Enabled = true;
	}
}
