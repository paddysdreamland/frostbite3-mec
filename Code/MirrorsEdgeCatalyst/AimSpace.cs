using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// How a gunman points somewhere else than straight ahead: the game has a pose for either side, for up, down and the four corners
/// (AiEnforcerCombatAimBlendSpace), four smaller ones for walking, and the kick of a shot. Each is kept as what it changes about every bone, in the bone's own space.
/// </summary>
sealed class AimSpace
{
	public sealed class Pose { public Rotation[] Turns; public Vector3[] Moves; }
	/// <summary>The bones that any of it moves, and the degrees the outermost poses are for.</summary>
	public string[] Bones; public float Left, Right, Up, Down, WalkLeft, WalkRight, WalkUp, WalkDown;
	/// <summary>In the order left, right, up, down, left up, left down, right up, right down; walking only has the first four.</summary>
	public Pose[] Standing, Walking; public Pose[] Kick; public float KickRate;
	/// <summary>How the barrel goes up while it fires (Enforcer_Combat_Aim_Fire_Climb).</summary>
	public Pose Climb;

	internal static AimSpace Read( AntPackage package, Skeleton skeleton, string family )
	{
		MotionClip Clip( string name ) { try { return MotionClip.Read( package, $"{family}_{name}", "Enemy", skeleton ); } catch { return null; } }
		if ( Clip( "Combat_Aim_Pose" ) is not { } basis || Array.IndexOf( skeleton.Bones, "Wep_Root" ) is not (>= 0 and var gun) ) return null; int n = skeleton.Bones.Length; var one = basis.Frames[0];
		static Transform T( System.Numerics.Matrix4x4 m ) => CatalystLevel.ToTransform( m );
		// what leads from one pose to the other, bone by bone, as seen from the bone itself
		Pose Between( System.Numerics.Matrix4x4[] from, System.Numerics.Matrix4x4[] to )
		{
			var p = new Pose { Turns = new Rotation[n], Moves = new Vector3[n] };
			for ( int b = 0; b < n; b++ ) { var (a, z) = (T( from[b] ), T( to[b] )); p.Turns[b] = a.Rotation.Inverse * z.Rotation; p.Moves[b] = z.Position - a.Position; if ( p.Turns[b].Angle() < 0.05f ) p.Turns[b] = Rotation.Identity; if ( p.Moves[b].Length < 0.02f ) p.Moves[b] = default; }
			return p;
		}
		// where the barrel points with it: yaw to the left, pitch upwards
		(float Yaw, float Pitch) Points( Pose p, System.Numerics.Matrix4x4[] on )
		{
			var world = new Transform[n]; var done = new bool[n]; Transform At( int b ) { if ( done[b] ) return world[b]; var t = T( on[b] ); t = new( t.Position + p.Moves[b], t.Rotation * p.Turns[b] ); int up = skeleton.Parents[b]; world[b] = up < 0 ? t : At( up ).ToWorld( t ); done[b] = true; return world[b]; }
			var ahead = At( gun ).Rotation.Forward; return (MathF.Atan2( ahead.y, ahead.x ) * 180 / MathF.PI, MathF.Asin( Math.Clamp( ahead.z, -1, 1 ) ) * 180 / MathF.PI);
		}
		var space = new AimSpace { Standing = new[] { "Left", "Right", "Up", "Down", "LeftUp", "LeftDown", "RightUp", "RightDown" }.Select( w => Clip( "Combat_Aim_" + w ) is { } c ? Between( one, c.Frames[^1] ) : null ).ToArray() };
		if ( space.Standing.Any( p => p is null ) ) return null;
		(space.Left, space.Right, space.Up, space.Down) = (Points( space.Standing[0], one ).Yaw, -Points( space.Standing[1], one ).Yaw, Points( space.Standing[2], one ).Pitch, -Points( space.Standing[3], one ).Pitch);
		var walk = Clip( "Combat_Walk_Fwd" )?.Frames[0] ?? one; space.Walking = new[] { "Left", "Right", "Up", "Down" }.Select( w => Clip( "Combat_Walk_Fwd_Aim_" + w ) is { } c ? Between( c.Frames[0], c.Frames[^1] ) : null ).ToArray();
		if ( space.Walking.Any( p => p is null ) ) space.Walking = null; else (space.WalkLeft, space.WalkRight, space.WalkUp, space.WalkDown) = (Points( space.Walking[0], walk ).Yaw, -Points( space.Walking[1], walk ).Yaw, Points( space.Walking[2], walk ).Pitch, -Points( space.Walking[3], walk ).Pitch);
		// the sequence goes round frames 3 to 5 of it while the trigger is held
		if ( Clip( "Combat_Aim_Fire" ) is { } kick ) { space.Kick = Enumerable.Range( 1, Math.Min( kick.Frames.Length - 1, 5 ) ).Select( f => Between( kick.Frames[0], kick.Frames[f] ) ).ToArray(); space.KickRate = kick.FrameRate; if ( Clip( "Combat_Aim_Fire_Climb" ) is { } climb ) space.Climb = Between( kick.Frames[0], climb.Frames[^1] ); }
		space.Bones = skeleton.Bones; return space;
	}

	/// <summary>What to change about a bone to point there, in degrees to the left and up.</summary>
	public (Rotation Turn, Vector3 Move) At( int bone, float yaw, float pitch, bool walks )
	{
		if ( walks && Walking is not null )
		{
			var side = yaw >= 0 ? Walking[0] : Walking[1]; var up = pitch >= 0 ? Walking[2] : Walking[3]; float x = Math.Clamp( MathF.Abs( yaw ) / (yaw >= 0 ? WalkLeft : WalkRight), 0, 1.2f ), y = Math.Clamp( MathF.Abs( pitch ) / (pitch >= 0 ? WalkUp : WalkDown), 0, 1.5f );
			return (Part( side.Turns[bone], x ) * Part( up.Turns[bone], y ), side.Moves[bone] * x + up.Moves[bone] * y);
		}
		int s = yaw >= 0 ? 0 : 1, u = pitch >= 0 ? 2 : 3, c = 4 + s * 2 + (u - 2); float h = Math.Clamp( MathF.Abs( yaw ) / (yaw >= 0 ? Left : Right), 0, 1 ), v = Math.Clamp( MathF.Abs( pitch ) / (pitch >= 0 ? Up : Down), 0, 1 );
		var low = Rotation.Slerp( Rotation.Identity, Standing[s].Turns[bone], h ); var high = Rotation.Slerp( Standing[u].Turns[bone], Standing[c].Turns[bone], h );
		return (Rotation.Slerp( low, high, v ), Vector3.Lerp( Standing[s].Moves[bone] * h, Vector3.Lerp( Standing[u].Moves[bone], Standing[c].Moves[bone], h ), v ));
	}
	static Rotation Part( Rotation turn, float share ) => Rotation.Slerp( Rotation.Identity, turn, share, false );

	/// <summary>Whether anything of it ever moves this bone.</summary>
	public bool Moves( int bone ) => Standing.Concat( Walking ?? [] ).Concat( Kick ?? [] ).Append( Climb ).Where( p => p is not null ).Any( p => p.Turns[bone] != Rotation.Identity || p.Moves[bone] != default );
}
