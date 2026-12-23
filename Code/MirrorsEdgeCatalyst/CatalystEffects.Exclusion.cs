using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.MirrorsEdgeCatalyst;

// Rain is kept out of houses by boxes placed by hand (EmitterExclusionVolumeData; zones of the Release district, the bauble's
// destruction, the KrugerSec prison). As the game does it: at the end of an emitter's step, if the emitter asks for it, every
// particle in one of the boxes near the emitter is gone; the nearby boxes are those whose bounding spheres meet the emitter's
// bounds, at most 32. A box is its transform: the axes as long as the box, their directions its turn, the translation its middle.
// The game clamps each particle to the box "with the particle's size"; ours: it is gone once its middle is within half its size.
public sealed partial class CatalystEffects
{
	readonly record struct Box( Vector3 Middle, Vector3 X, Vector3 Y, Vector3 Z, float Reach );
	readonly Dictionary<string, Box[]> exclusions = new();
	readonly List<Box> nearBoxes = new();

	/// <summary>The exclusion boxes of a part of the city that has been loaded.</summary>
	internal void Exclude( string part, List<System.Numerics.Matrix4x4> boxes )
	{
		if ( boxes is null || boxes.Count == 0 ) { exclusions.Remove( part ); return; }
		Vector3 Row( float x, float y, float z ) => MeshSetModelLoader.ToSbox( new SysVec3( x, y, z ) ) * Metre;
		exclusions[part] = boxes.Select( m => { var (x, y, z) = (Row( m.M11, m.M12, m.M13 ), Row( m.M21, m.M22, m.M23 ), Row( m.M31, m.M32, m.M33 )); return new Box( Row( m.M41, m.M42, m.M43 ), x, y, z, 0.5f * MathF.Sqrt( x.LengthSquared + y.LengthSquared + z.LengthSquared ) ); } ).ToArray();
	}

	public int ExclusionBoxes => exclusions.Values.Sum( b => b.Length );

	void Exclude( Emitter e )
	{
		if ( e.All.Count == 0 ) return;
		var low = e.All[0].At; var high = low; foreach ( var q in e.All ) { low = Vector3.Min( low, q.At ); high = Vector3.Max( high, q.At ); }
		var middle = (low + high) * 0.5f; float reach = (high - low).Length * 0.5f;
		nearBoxes.Clear();
		foreach ( var all in exclusions.Values ) foreach ( var b in all ) { if ( nearBoxes.Count >= 32 ) break; if ( b.Middle.Distance( middle ) <= b.Reach + reach ) nearBoxes.Add( b ); }
		if ( nearBoxes.Count == 0 ) return;
		for ( int i = e.All.Count - 1; i >= 0; i-- )
		{
			var q = e.All[i]; float half = q.Size * 0.5f * Metre;
			foreach ( var b in nearBoxes ) if ( In( b, q.At, half ) ) { q.Shown?.Delete(); e.All.RemoveAt( i ); break; }
		}
	}

	static bool In( in Box b, Vector3 at, float size )
	{
		var d = at - b.Middle; float far = 0;
		far += Out( d, b.X ); far += Out( d, b.Y ); far += Out( d, b.Z );
		return far <= size * size;
		static float Out( Vector3 d, Vector3 axis ) { float length = axis.Length; if ( length < 0.0001f ) return float.MaxValue; float over = MathF.Abs( Vector3.Dot( d, axis ) / length ) - length * 0.5f; return over > 0 ? over * over : 0; }
	}
}
