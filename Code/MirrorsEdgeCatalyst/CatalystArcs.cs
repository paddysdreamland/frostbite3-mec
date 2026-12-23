using System.Collections.Generic;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// The custom arc volumes of a zone (PamCustomArcEntityData, <see cref="ArcVolume"/>): registered while enabled, as the game's movement volumes
/// are while their entities live. The springboard's take-off asks for one (CatalystFaith.Springboard.cs).
/// </summary>
public sealed class CatalystArcs : Component
{
	static readonly List<CatalystArcs> live = new();
	readonly List<ArcVolume> volumes = new();

	public void Add( ArcVolume v ) { if ( v is not null ) volumes.Add( v ); }
	public int Count => volumes.Count;

	protected override void OnEnabled() { if ( !live.Contains( this ) ) live.Add( this ); }
	protected override void OnDisabled() => live.Remove( this );
	protected override void OnDestroy() => live.Remove( this );

	/// <summary>
	/// The movement volumes' query (0x143912fe0): the first arc volume of the type that holds the point and faces the direction. The point and
	/// direction in s&amp;box's world (units, Z up), turned into the data's (metres, Y up). Ours: the order the volumes are asked in (the game's is
	/// its own registry's); it matters only where two overlap.
	/// </summary>
	public static ArcVolume Find( int type, Vector3 at, Vector3 direction )
	{
		var p = new SysVec3( at.y, at.z, at.x ) / MeshSetModelLoader.MetresToUnits; var d = new SysVec3( direction.y, direction.z, direction.x );
		foreach ( var z in live ) foreach ( var v in z.volumes ) if ( v.Type == type && v.Holds( p ) && v.Faces( d ) ) return v;
		return null;
	}
}
