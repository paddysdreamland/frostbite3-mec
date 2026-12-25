using System;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// How much stands between a sound and the ear, 0 to 1, the way the game finds it (its ObstructionManager; traced in the user's dump, 0x142fe2330
/// for the rays and 0x142fe4800 for what comes of them, 2026-12-25). It never makes a sound quieter, only duller
/// (<see cref="Frostbite3.Formats.SoundGraph.Part.Cutoff"/>); the engine's own occlusion takes the loudness too, and from 76 metres on finds
/// no way round a corner any more, so what is behind a house across the city would be gone.
///
/// Ten feelers in turn, one an update. The first goes straight. The others look round the edges: from a metre beside the sound, on the upper half
/// of a circle that faces the ear, up to three metres further out, less if something is in the way there, and from that place to the ear.
/// The share of the last ten that were blocked, squared, is where it goes, five a second. Further off than 400 metres nothing counts as between.
/// </summary>
sealed class SoundObstruction
{
	// the game's AudioSettings: ObstructionMaxObstructionDistance, ..OuterDistance, ..SecondStageScalar, ..AttackSpeed and ..ReleaseSpeed, ..RelativeVelocityThreshold
	const float Farthest = 400, Outer = 3, Second = 0.85f, Pace = 5, Swift = 5, Metre = 39.3701f;
	/// <summary>How big the sound is, metres: the patch's Radius, 1 in the screens'.</summary>
	public float Radius = 1;
	/// <summary>How much is in between, 0 to 1.</summary>
	public float Amount { get; private set; }

	readonly bool[] blocked = new bool[10]; int known, next, turn; Vector3 before; double feltAt = -1;

	/// <summary>It is somewhere else from now on: what was felt before counts no more.</summary>
	public void Forget() => (known, next, turn, feltAt) = (0, 0, 0, -1);

	/// <param name="now">seconds; a feeler goes out thirty times a second at most (ours: the game shares thirty rays a frame out among all its sounds)</param>
	public void Feel( Scene scene, Vector3 ear, Vector3 sound, double now )
	{
		if ( feltAt >= 0 && now - feltAt < 1 / 31.0 ) return; float passed = feltAt < 0 ? 0 : (float)Math.Min( now - feltAt, 0.25 ); bool first = feltAt < 0; feltAt = now;
		var way = sound - ear; float far = way.Length / Metre; var moved = first ? Vector3.Zero : (way - before) / Metre; before = way;
		if ( far > Farthest || far <= Radius ) { Amount = 0; known = next = turn = 0; return; }
		way = way.Normal;
		// straight, every tenth time, and whenever they pass each other quickly
		bool hit; if ( turn++ % 10 == 0 || passed > 0 && moved.Length / passed / MathF.Max( far, 1 ) > Swift ) hit = Hit( scene, ear, sound - way * Radius * Metre ) < 1;
		else
		{
			// straight up, then left and right of that by turns, an eighth of a half turn at a time
			int k = (turn - 1) % 10 - 1, at = k % 2 == 0 ? 4 + k / 2 : 3 - k / 2; float angle = at * MathF.PI / 8;
			var side = MathF.Abs( way.z ) < 0.99f ? Vector3.Cross( way, Vector3.Up ).Normal : Vector3.Cross( way, Vector3.Forward ).Normal; var up = Vector3.Cross( side, way ).Normal;
			var outwards = side * MathF.Cos( angle ) + up * MathF.Sin( angle ); Vector3 from = sound + outwards * Radius * Metre, to = from + outwards * Outer * Metre;
			float free = Hit( scene, from, to ); hit = Hit( scene, ear, from + (to - from) * (free < 1 ? free * Second : 1) ) < 1;
		}
		blocked[next] = hit; next = (next + 1) % 10; known = Math.Min( known + 1, 10 );
		int count = 0; for ( int i = 0; i < known; i++ ) if ( blocked[i] ) count++; float share = (float)count / known, wanted = share * share;
		Amount = first ? wanted : Amount + Math.Clamp( wanted - Amount, -Pace * passed, Pace * passed );
	}

	/// <summary>How far along a line something stands, 1 when nothing does.</summary>
	static float Hit( Scene scene, Vector3 from, Vector3 to ) => scene.Trace.Ray( from, to ).WithoutTags( "player", "trigger" ).IgnoreDynamic().Run() is { Hit: true } hit ? hit.Fraction : 1;
}
