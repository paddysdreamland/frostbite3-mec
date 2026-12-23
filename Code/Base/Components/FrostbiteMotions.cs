using System;
using System.Collections.Generic;
using Frostbite3.Formats;
using Sandbox;
using SysMatrix = System.Numerics.Matrix4x4;

namespace Frostbite3.Base;

/// <summary>
/// What the level's own timelines move (<see cref="LoopTimeline"/>) and what simply turns or swings: monorails, lifts, revolving signs,
/// fans, dishes, blimps, boats at anchor. They run by the
/// scene's clock, so that everybody in a game sees the same train.
/// </summary>
sealed class FrostbiteMotions
{
	/// <summary>Either the thing's own place on its carrier, or, for lights, how it hangs on it.</summary>
	sealed record Item( GameObject Object, Carrier Carrier, SysMatrix Place, Transform? Hung, float Size );
	readonly List<Item> items = new(); TimeUntil prune;

	public int Count => items.Count;

	public void Add( GameObject o, Carrier carrier, SysMatrix world ) => items.Add( new( o, carrier, carrier.Place( world ), null, o.GetBounds().Size.Length ) );
	public void Hang( GameObject o, Carrier carrier ) => items.Add( new( o, carrier, default, FrostbiteLevel.ToTransform( carrier.Standing ).ToLocal( o.WorldTransform ), 1000 ) );

	public void Update( Vector3 eye )
	{
		if ( prune ) { prune = 2; items.RemoveAll( i => !i.Object.IsValid() ); }
		double now = Time.Now;
		foreach ( var i in items )
		{
			if ( !i.Object.IsValid() ) continue;
			// too small to tell from here whether it moves: goldfish, wires
			if ( i.Object.WorldPosition.Distance( eye ) > MathF.Max( i.Size, 20 ) * 400 && i.Carrier.On is null && !Goes( i.Carrier ) ) continue;
			var at = i.Carrier.World( now );
			i.Object.WorldTransform = i.Hung is { } hung ? FrostbiteLevel.ToTransform( at ).ToWorld( hung ) : FrostbiteLevel.ToTransform( i.Place * at );
		}
	}

	// whether it travels further than it is worth skipping
	readonly Dictionary<Motion, bool> goes = new();
	bool Goes( Carrier c )
	{
		if ( goes.TryGetValue( c.Motion, out var known ) ) return known;
		if ( c.Motion.Turns ) return goes[c.Motion] = false;
		var first = c.Motion.At( 0 ).Translation; bool far = false; for ( int i = 1; i < 16 && !far; i++ ) far = System.Numerics.Vector3.Distance( c.Motion.At( c.Motion.Timeline.Length * i / 16 ).Translation, first ) > 10;
		return goes[c.Motion] = far;
	}

	public void Clear() { items.Clear(); goes.Clear(); }
}
