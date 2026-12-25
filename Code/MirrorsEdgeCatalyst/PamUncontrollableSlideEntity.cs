using System;
using System.Collections.Generic;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// A box on whose slopes Faith slides down without a say in it (PamUncontrollableSlideEntityData, 209 in the game's files, traced 2026-12-24;
/// CatalystFaith.UncontrolledSlide.cs). It counts while it is enabled. The box lies where its GameObject is; its half extents run along the
/// game's own axes, which are the GameObject's left (X), up (Y) and forward (Z), in metres.
/// </summary>
public sealed class PamUncontrollableSlideEntity : Component
{
	[Property] public Vector3 HalfExtents { get; set; } = new( 1, 1, 1 );

	static readonly List<PamUncontrollableSlideEntity> live = new();
	protected override void OnEnabled() { if ( !live.Contains( this ) ) live.Add( this ); }
	protected override void OnDisabled() => live.Remove( this );
	protected override void OnDestroy() => live.Remove( this );

	/// <summary>Whether a point of the scene lies in one of them.</summary>
	public static bool At( Scene scene, Vector3 point )
	{
		foreach ( var v in live ) if ( v.IsValid() && v.Scene == scene && v.Holds( point ) ) return true;
		return false;
	}

	/// <summary>The game's box test (0x1439b08a0, as <see cref="PamMovementExclusionEntity"/>'s): strictly inside; the size of the first axis scales all three.</summary>
	bool Holds( Vector3 point )
	{
		var t = WorldTransform; float metre = MeshSetModelLoader.MetresToUnits * MathF.Abs( t.Scale.y ); if ( metre < 1e-6f ) return false;
		var p = t.Rotation.Inverse * (point - t.Position) / metre; var h = HalfExtents;
		return MathF.Abs( p.y ) < h.x && MathF.Abs( p.z ) < h.y && MathF.Abs( p.x ) < h.z;
	}

	/// <summary>One of a level's volumes as a component under its zone.</summary>
	internal static void Put( GameObject parent, UncontrollableSlide v )
	{
		var go = new GameObject( parent, true, "uncontrollable slide" ) { NetworkMode = NetworkMode.Never, WorldTransform = CatalystLevel.ToTransform( v.Transform ) };
		var c = go.AddComponent<PamUncontrollableSlideEntity>( false ); c.HalfExtents = new Vector3( v.HalfExtents.X, v.HalfExtents.Y, v.HalfExtents.Z ); c.Enabled = true;
	}
}
