using System;
using System.Linq;

namespace Frostbite3.Formats;

/// <summary>
/// Frostbite's HDR audio: one loudness window for everything heard. Each output of a patch that has EnableHdr is placed in it by its
/// level in decibels (its patch's Loudness, its Gain, its mix group, its fade for the distance); the window's top follows how much is
/// heard altogether, and never goes under <see cref="MinTop"/>. What lies more than <see cref="Size"/> under the top is under the
/// window's bottom, and falls silent. An output without EnableHdr takes no part: it is as loud as its Gain and its fade say.
/// <para>
/// The numbers are the data's (sound/logic/audiosystem, its DefaultHdrSetting: the only HDR setting the game has, and no entity
/// changes it). How they are used was read in the game's code (2026-12-22), and is written here in the mount's own words:
/// </para>
/// <list type="bullet">
/// <item>An output's gain is 10^((min(level - top, AllowedOvershoot) * CompressFactor - Headroom) / 20); BypassHeadroom leaves the Headroom out.</item>
/// <item>The window follows the power of all that is heard: the sum of 10^(level / 10), as decibels. The top rises to it within the attack time;
/// it falls back slower after a loud stretch than after a short one: how much loudness above the floor has built up, and how much of it has
/// drained since (DischargeFactor), picks a time between the shortest and the longest release on WindowTopReleaseTimeCurve. The build-up is
/// capped at MaxAllowedEnergy.</item>
/// <item>The bottom follows the same power less WindowSize, with its own attack and release, never under WindowMinBottom.</item>
/// <item>What stays under the bottom for <see cref="SuspendAfter"/> seconds is suspended (the game's AudioSettings, which are in its code
/// only: HdrSuspensionThreshold 2).</item>
/// </list>
/// </summary>
public sealed class HdrWindow
{
	public float MinTop = 80, MinBottom = 20, Size = 20, Headroom = 3, Overshoot = 3, Compress = 1;
	public float Attack = 0.05f, ShortestRelease = 0.035f, LongestRelease = 0.85f, BottomAttack = 0, BottomRelease = 0.025f, Discharge = 0.7f, MostEnergy = 110;
	/// <summary>Points of WindowTopReleaseTimeCurve: how far the build-up has drained (0..1) to how much of the longest release is taken.</summary>
	public (float X, float Y, float K)[] Release = [];
	/// <summary>Seconds under the bottom before a sound is suspended (HdrSuspensionThreshold of the game's AudioSettings).</summary>
	public const float SuspendAfter = 2;

	/// <summary>Where the window stands, in decibels: what all heard comes to, the top and the bottom. Read from any thread.</summary>
	public volatile float Heard, Top = 80, Bottom = 20;
	float built, builtMost; bool falling;

	public static HdrWindow Read( FrostbiteFileSystem fs )
	{
		var w = new HdrWindow();
		if ( fs?.ReadEbx( "Sound/Logic/AudioSystem" ) is not { Root: { } root } p || p.Resolve( root["DefaultHdrSetting"] ) is not { } s ) return w;
		w.MinTop = s.Get<float>( "WindowMinTop", w.MinTop ); w.MinBottom = s.Get<float>( "WindowMinBottom", w.MinBottom ); w.Size = s.Get<float>( "WindowSize", w.Size );
		w.Headroom = s.Get<float>( "Headroom", w.Headroom ); w.Overshoot = s.Get<float>( "AllowedOvershoot", w.Overshoot ); w.Compress = s.Get<float>( "CompressFactor", w.Compress );
		w.Attack = s.Get<float>( "WindowTopAttackTime", w.Attack ); w.ShortestRelease = s.Get<float>( "WindowTopMinReleaseTime", w.ShortestRelease ); w.LongestRelease = s.Get<float>( "WindowTopMaxReleaseTime", w.LongestRelease );
		w.BottomAttack = s.Get<float>( "WindowBottomAttackTime", w.BottomAttack ); w.BottomRelease = s.Get<float>( "WindowBottomReleaseTime", w.BottomRelease );
		w.Discharge = s.Get<float>( "DischargeFactor", w.Discharge ); w.MostEnergy = s.Get<float>( "MaxAllowedEnergy", w.MostEnergy );
		if ( s["WindowTopReleaseTimeCurve"] is EbxObject curve ) w.Release = curve.List( "Points" ).OfType<EbxObject>().Select( q => (q.Get<float>( "X" ), q.Get<float>( "Y" ), q.Get<float>( "K" )) ).OrderBy( q => q.Item1 ).ToArray();
		w.Top = w.MinTop; w.Bottom = w.MinBottom; return w;
	}

	/// <summary>The gain of an output with EnableHdr, at a level in decibels.</summary>
	public float Gain( float level, bool bypass = false ) => MathF.Pow( 10, (MathF.Min( level - Top, Overshoot ) * Compress - (bypass ? 0 : Headroom)) / 20 );
	/// <summary>Whether a level in decibels is in the window.</summary>
	public bool Within( float level ) => level >= Bottom;

	/// <summary>A new moment: <paramref name="power"/> is the sum of 10^(level / 10) of all that was heard with EnableHdr.</summary>
	public void Update( float power, float seconds )
	{
		if ( seconds <= 0 ) return;
		float heard = power > 1e-6f ? MathF.Max( 0, 10 * MathF.Log10( power ) ) : 0; Heard = heard;
		float top = Top, bottom = Bottom;

		// what is above the floor builds up, so much a second as it is above, up to a cap
		built = MathF.Min( built + MathF.Max( heard - MinTop, 0 ) * seconds, MostEnergy );
		float rate;
		if ( heard >= top ) { falling = false; rate = Fraction( seconds, Attack ); }
		else
		{
			// falling: how much has drained since it began to fall chooses the release time, slow at first after a long loud stretch
			if ( !falling ) { falling = true; builtMost = built; } else builtMost = MathF.Max( builtMost, built );
			built = MathF.Max( 0, built - (top - heard) * Discharge * seconds );
			float drained = builtMost > 0 ? Math.Clamp( (builtMost - built) / builtMost, 0, 1 ) : 0, longest = Math.Clamp( Curve( Release, drained, 1 ), 0, 1 );
			rate = MathF.Min( 1, seconds / ((1 - longest) * MathF.Max( ShortestRelease, 1e-6f ) + longest * MathF.Max( LongestRelease, 1e-6f )) );
		}
		top = MathF.Max( top + rate * (MathF.Max( heard, MinTop ) - top), MinTop );

		float aim = heard - Size, from = MathF.Max( bottom, MinBottom );
		bottom = MathF.Max( bottom + Fraction( seconds, aim >= from ? BottomAttack : BottomRelease ) * (aim - from), MinBottom );
		(Top, Bottom) = (top, bottom);
	}

	static float Fraction( float seconds, float time ) => time <= seconds ? 1 : seconds / time;

	/// <summary>An audio curve of the Spline kind: points joined by cubics with their slopes; before the first and after the last it goes on straight, at their slope.</summary>
	public static float Curve( (float X, float Y, float K)[] c, float x, float none = 0 )
	{
		if ( c.Length == 0 ) return none;
		if ( x <= c[0].X ) return c[0].Y + c[0].K * (x - c[0].X);
		if ( x >= c[^1].X ) return c[^1].Y + c[^1].K * (x - c[^1].X);
		for ( int i = 1; i < c.Length; i++ )
		{
			if ( x > c[i].X ) continue;
			var (a, b) = (c[i - 1], c[i]); float w = b.X - a.X; if ( w <= 0 ) return b.Y; float t = (x - a.X) / w, t2 = t * t, t3 = t2 * t;
			return (2 * t3 - 3 * t2 + 1) * a.Y + (t3 - 2 * t2 + t) * w * a.K + (3 * t2 - 2 * t3) * b.Y + (t3 - t2) * w * b.K;
		}
		return c[^1].Y;
	}
}
