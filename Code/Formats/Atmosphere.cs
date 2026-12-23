using System;
using System.Collections.Generic;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>
/// The blended SkyComponentData values the atmosphere needs, in SI units (metres, 1/m).
/// </summary>
public struct AtmosphereParams
{
	public Vector3 Rayleigh;        // RayleighScatteringCoefficient
	public float Mie, MieG;
	public float RayleighHeight, MieHeight;     // m
	public float RayleighExtinction, MieExtinction;
	public Vector3 Ozone;           // absorption at sea level, 1/m
	public float PlanetRadius, AtmosphereRadius; // m
	/// <summary>
	/// RayleighPolarization, a plain factor on the light that air scatters. MiePolarization is 0 at every hour and yet there is a wide
	/// glow round the moon in the game (measured on a screenshot of the user's, which has the air at its 0.25 and the exposure at the
	/// data's value too): whatever the number does, it does not take the dust away.
	/// </summary>
	public Vector3 RayleighFilter, MieFilter;

	/// <summary>
	/// Ozone's absorption, red green blue, for all of the air: the game's number is the share of ozone in it, and its default
	/// of 0.0000006 is the one in Frostbite's own paper (Hillaire 2016, 3.4), which has ozone thin out just as the air does.
	/// </summary>
	static readonly Vector3 OzoneOfAir = new( 3.426f, 8.298f, 0.356f );

	/// <summary>What air takes out of light at sea level, by scattering and by its ozone; both fall off with RayleighHeight.</summary>
	public readonly Vector3 AirExtinction => Rayleigh * RayleighExtinction + Ozone;

	/// <summary>From the blended keyframe values (Frostbite units: km for scale heights, Mm for radii).</summary>
	public static AtmosphereParams From( Dictionary<string, float[]> v )
	{
		float F( string n, float d ) => v.GetValueOrDefault( n ) is { Length: > 0 } a ? a[0] : d;
		Vector3 V( string n, Vector3 d ) => v.GetValueOrDefault( n ) is { Length: >= 3 } a ? new Vector3( a[0], a[1], a[2] ) : d;
		return new AtmosphereParams
		{
			Rayleigh = V( "RayleighScatteringCoefficient", new Vector3( 5.8e-6f, 13.5e-6f, 33.1e-6f ) ) * F( "RayleighScatteringCoefficientScale", 1 ),
			Mie = F( "MieScatteringCoefficient", 4e-6f ),
			MieG = F( "MieG", 0.8f ),
			RayleighHeight = F( "ScaleHeightRayleigh", 8 ) * 1000,
			MieHeight = F( "ScaleHeightMie", 1.2f ) * 1000,
			RayleighExtinction = F( "RayleighExtinctionCoefficientRelation", 1 ),
			MieExtinction = F( "MieExtinctionCoefficientRelation", 1.1f ),
			Ozone = F( "UseOzone", 1 ) > 0.5f ? OzoneOfAir * F( "OzonePercentage", 0 ) : Vector3.Zero,
			RayleighFilter = V( "RayleighPolarization", Vector3.One ), MieFilter = Vector3.One,
			PlanetRadius = F( "EarthRadius", 6.39f ) * 1e6f,
			AtmosphereRadius = F( "AtmosphereRadius", 6.48f ) * 1e6f,
		};
	}
}

/// <summary>
/// Frostbite's physical sky, rebuilt from what its makers published: Bodare and Sandberg, "Efficient and Dynamic Atmospheric
/// Scattering" (Chalmers 2014), and Hillaire, "Physically Based Sky, Atmosphere and Cloud Rendering in Frostbite" (2016), which
/// names this game. Light is scattered up to four times. Where on the compass the sun is does not enter into that, only into
/// the phase functions at the end: the trade they make, and why their Rayleigh phase is the odd one that Catalyst's own fog
/// shaders have too.
///
/// Two small tables hold for one state of the air, whatever the sun does: what gets through from outside, and the light
/// that arrives scattered already, from all around. Any view is one march with both. Scattered light is per unit of sunlight
/// with the 1/(4 pi) in it and the phases left out, red green blue, air and dust apart.
/// </summary>
public sealed class Atmosphere
{
	const int Heights = 24, Angles = 64, Suns = 32, Around = 24, Orders = 4;
	const float FourPi = 4 * MathF.PI;

	public readonly AtmosphereParams Air;
	readonly Vector3[] through = new Vector3[Heights * Angles];
	readonly (Vector3 R, Vector3 M)[] arriving = new (Vector3, Vector3)[Heights * Suns];
	readonly float thickness;

	public Atmosphere( in AtmosphereParams air )
	{
		Air = air; thickness = MathF.Max( air.AtmosphereRadius - air.PlanetRadius, 1 );
		for ( int h = 0; h < Heights; h++ )
			for ( int a = 0; a < Angles; a++ )
			{
				float height = HeightOf( h / (Heights - 1f) );
				through[h * Angles + a] = March( height, AngleOf( a / (Angles - 1f), height ) );
			}

		// each time round, what arrives is what the light of the time before has been scattered into
		var last = new (Vector3 R, Vector3 M)[arriving.Length];
		for ( int order = 1; order < Orders; order++ )
		{
			var next = new (Vector3 R, Vector3 M)[arriving.Length];
			for ( int h = 0; h < Heights; h++ )
				for ( int s = 0; s < Suns; s++ )
				{
					Vector3 r = default, m = default; float height = HeightOf( h / (Heights - 1f) ), sun = SunOf( s / (Suns - 1f) );
					for ( int v = 0; v < Around; v++ )
					{
						var (dr, dm, _) = Scatter( height, (v + 0.5f) / Around * 2 - 1, sun, float.MaxValue, 24, order == 1 ? null : last );
						r += dr; m += dm;
					}
					next[h * Suns + s] = (r * (FourPi / Around), m * (FourPi / Around));
				}
			for ( int i = 0; i < arriving.Length; i++ ) arriving[i] = (arriving[i].R + next[i].R, arriving[i].M + next[i].M);
			last = next;
		}
	}

	// ---- where things are in the tables: finest by the ground, at the horizon and for a low sun (Bruneton, Yusov) ----

	float HeightOf( float u ) => u * u * thickness;
	float HeightAt( float h ) => MathF.Sqrt( Math.Clamp( h / thickness, 0, 1 ) );
	public float Horizon( float h ) => -MathF.Sqrt( h * (2 * Air.PlanetRadius + h) ) / (Air.PlanetRadius + h);
	public float AngleOf( float u, float h ) { float c = Horizon( h ); return u > 0.5f ? c + MathF.Pow( u * 2 - 1, 5 ) * (1 - c) : c - MathF.Pow( 1 - u * 2, 5 ) * (1 + c); }
	float AngleAt( float cos, float h ) { float c = Horizon( h ); return cos > c ? 0.5f + 0.5f * MathF.Pow( (cos - c) / (1 - c), 0.2f ) : 0.5f - 0.5f * MathF.Pow( (c - cos) / (1 + c), 0.2f ); }
	static readonly float SunBend = MathF.Tan( 1.26f * 1.1f );
	static float SunOf( float u ) => MathF.Tan( (2 * u - 1 + 0.26f) * 1.1f ) / SunBend;
	static float SunAt( float cos ) => Math.Clamp( 0.5f * (MathF.Atan( MathF.Max( cos, -0.1975f ) * SunBend ) / 1.1f + (1 - 0.26f)), 0, 1 );

	/// <summary>How much of a light from outside reaches a height (m), by the cosine of its angle from straight up. None once it has set.</summary>
	public Vector3 Through( float height, float cos )
	{
		if ( cos <= Horizon( height ) ) return Vector3.Zero;
		float y = HeightAt( height ) * (Heights - 1), x = MathF.Max( AngleAt( cos, height ) * (Angles - 1), Angles / 2 ); int h = Math.Min( (int)y, Heights - 2 ), a = Math.Min( (int)x, Angles - 2 ); y -= h; x -= a;
		return Vector3.Lerp( Vector3.Lerp( through[h * Angles + a], through[h * Angles + a + 1], x ), Vector3.Lerp( through[(h + 1) * Angles + a], through[(h + 1) * Angles + a + 1], x ), y );
	}

	/// <summary>The light that arrives at a height from all around, scattered before, by the sun's cosine there.</summary>
	public (Vector3 R, Vector3 M) Arriving( float height, float sun ) => At( arriving, height, sun );

	(Vector3 R, Vector3 M) At( (Vector3 R, Vector3 M)[] table, float height, float sun )
	{
		float y = HeightAt( height ) * (Heights - 1), x = SunAt( sun ) * (Suns - 1); int h = Math.Min( (int)y, Heights - 2 ), s = Math.Min( (int)x, Suns - 2 ); y -= h; x -= s;
		var (a, b, c, d) = (table[h * Suns + s], table[h * Suns + s + 1], table[(h + 1) * Suns + s], table[(h + 1) * Suns + s + 1]);
		return (Vector3.Lerp( Vector3.Lerp( a.R, b.R, x ), Vector3.Lerp( c.R, d.R, x ), y ), Vector3.Lerp( Vector3.Lerp( a.M, b.M, x ), Vector3.Lerp( c.M, d.M, x ), y ));
	}

	static Vector3 Exp( Vector3 v ) => new( MathF.Exp( v.X ), MathF.Exp( v.Y ), MathF.Exp( v.Z ) );

	/// <summary>From a height, at a cosine, to where the air ends or the ground begins, m.</summary>
	float Reach( float height, float cos )
	{
		float r = Air.PlanetRadius + height, b = r * cos, ground = b * b - r * r + Air.PlanetRadius * Air.PlanetRadius;
		if ( cos < 0 && ground > 0 ) return MathF.Max( -b - MathF.Sqrt( ground ), 0 );
		return -b + MathF.Sqrt( MathF.Max( b * b - r * r + Air.AtmosphereRadius * Air.AtmosphereRadius, 0 ) );
	}

	/// <summary>What gets through all the way out.</summary>
	Vector3 March( float height, float cos )
	{
		const int steps = 64; float far = Reach( height, cos ), r = Air.PlanetRadius + height, air = 0, dust = 0, from = 0;
		for ( int i = 1; i <= steps; i++ )
		{
			float to = far * i * i / (steps * steps), t = (from + to) / 2, h = MathF.Sqrt( r * r + t * t + 2 * r * t * cos ) - Air.PlanetRadius;
			air += MathF.Exp( -h / Air.RayleighHeight ) * (to - from); dust += MathF.Exp( -h / Air.MieHeight ) * (to - from); from = to;
		}
		return Exp( -(Air.AirExtinction * air + new Vector3( Air.Mie * Air.MieExtinction * dust )) );
	}

	/// <summary>
	/// The light scattered towards a point from along one line of sight, and what that line lets through. The sun stands over
	/// the line's own direction, as in the game's tables. <paramref name="order"/> has it take one order of scattering alone.
	/// </summary>
	(Vector3 R, Vector3 M, Vector3 Through) Scatter( float height, float cos, float sun, float reach, int steps, (Vector3 R, Vector3 M)[] order = null, bool all = false )
	{
		float far = MathF.Min( Reach( height, cos ), reach ), r = Air.PlanetRadius + height, sin = MathF.Sqrt( MathF.Max( 1 - cos * cos, 0 ) ), sunSin = MathF.Sqrt( MathF.Max( 1 - sun * sun, 0 ) );
		float air = 0, dust = 0, from = 0; Vector3 sumR = default, sumM = default; float dustOut = Air.Mie * Air.MieExtinction; var airOut = Air.AirExtinction;
		for ( int i = 1; i <= steps; i++ )
		{
			float to = far * i * i / (steps * steps), t = (from + to) / 2, dt = to - from; from = to;
			float x = t * sin, y = r + t * cos, away = MathF.Sqrt( x * x + y * y ), h = MathF.Max( away - Air.PlanetRadius, 0 ), up = (x * sunSin + y * sun) / away;
			float a = MathF.Exp( -h / Air.RayleighHeight ) * dt, d = MathF.Exp( -h / Air.MieHeight ) * dt;
			var seen = Exp( -(airOut * (air + a / 2) + new Vector3( dustOut * (dust + d / 2) )) ); air += a; dust += d;
			Vector3 lightR, lightM;
			if ( order is not null ) (lightR, lightM) = At( order, h, up );
			else
			{
				lightR = lightM = Through( h, up );
				if ( all ) { var (moreR, moreM) = Arriving( h, up ); lightR += moreR; lightM += moreM; }
			}
			sumR += seen * lightR * a; sumM += seen * lightM * d;
		}
		return (Air.Rayleigh * sumR / FourPi, new Vector3( Air.Mie ) * sumM / FourPi, Exp( -(airOut * air + new Vector3( dustOut * dust )) ));
	}

	/// <summary>All the light scattered along a line of sight, phases left out, by the cosines of the view and of the sun.</summary>
	public (Vector3 R, Vector3 M) Sky( float altitude, float view, float sun, int steps = 40 )
	{
		var (r, m, _) = Scatter( MathF.Max( altitude, 1 ), view, sun, float.MaxValue, steps, all: true );
		return (r, m);
	}

	/// <summary>The phases that go with it, from Catalyst's own fog shaders, with its polarisation filters.</summary>
	public (Vector3 R, Vector3 M) Phases( float mu )
	{
		float g = Air.MieG;
		return (Air.RayleighFilter * (0.8f * (1.4f + 0.5f * mu)), Air.MieFilter * (3 * (1 - g * g) / (2 * (2 + g * g)) * (1 + mu * mu) / MathF.Pow( MathF.Max( 1 + g * g - 2 * g * mu, 1e-4f ), 1.5f )));
	}

	/// <summary>Sky radiance toward a direction (Y up) from one light of unit colour.</summary>
	public Vector3 Radiance( Vector3 view, float altitude, Vector3 light )
	{
		var (r, m) = Sky( altitude, view.Y, light.Y, 20 ); var (pr, pm) = Phases( Vector3.Dot( view, light ) );
		return r * pr + m * pm;
	}

	/// <summary>Cosine-weighted mean sky radiance over the upper half from one light of unit colour: irradiance / pi, what a white floor reflects.</summary>
	public Vector3 HemisphereRadiance( float altitude, Vector3 light )
	{
		const int rings = 4, segments = 8; var sum = Vector3.Zero;
		for ( int ring = 0; ring < rings; ring++ )
		{
			// equal-area rings in cos^2, so every sample carries the same cosine weight
			float c = MathF.Sqrt( 1 - (ring + 0.5f) / rings ), s = MathF.Sqrt( 1 - c * c ); var (r, m) = Sky( altitude, c, light.Y, 20 );
			for ( int k = 0; k < segments; k++ )
			{
				float phi = (k + 0.5f) / segments * MathF.Tau; var (pr, pm) = Phases( Vector3.Dot( new Vector3( s * MathF.Cos( phi ), c, s * MathF.Sin( phi ) ), light ) );
				sum += r * pr + m * pm;
			}
		}
		return sum / (rings * segments);
	}
}
