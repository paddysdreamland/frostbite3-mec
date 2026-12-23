using System;
using System.Threading.Tasks;
using Frostbite3.Formats;
using Sandbox;
using SysVec3 = System.Numerics.Vector3;

namespace Frostbite3.Base;

/// <summary>What the air does to the two lights right now, worked out on another thread and handed over whole.</summary>
sealed class SkyState
{
	public const int Wide = 256, Tall = 32;
	public Atmosphere Atmosphere;
	public float Altitude;
	public SysVec3 Sun, Moon;                    // towards them, Frostbite's axes
	public Vector4[] Strip, Light;               // the sky by the angle from up; what scatters by height. Rows: sun by air, by dust, moon by air, by dust; the strip has a fifth, what gets through from beyond
	public (SysVec3 R, SysVec3 M) SunHorizon, MoonHorizon;
	public SysVec3 SunShare;                     // of the sunlight with the sun overhead, how much is left for where it stands
	public SysVec3 SunAmbient, MoonAmbient;      // what a white floor reflects of the sky, per unit of light

	public static SkyState Make( in AtmosphereParams air, Atmosphere last, float altitude, SysVec3 sun, SysVec3 moon )
	{
		altitude = MathF.Max( altitude, 1 );
		var a = last is not null && Same( last.Air, air ) ? last : new Atmosphere( air );
		var s = new SkyState { Atmosphere = a, Altitude = altitude, Sun = sun, Moon = moon, Strip = new Vector4[Wide * 5], Light = new Vector4[Tall * 4] };
		static Vector4 V( SysVec3 v ) => new( v.X, v.Y, v.Z, 1 );
		for ( int x = 0; x < Wide; x++ )
		{
			float cos = a.AngleOf( x / (Wide - 1f), altitude );
			var (r, m) = a.Sky( altitude, cos, sun.Y ); s.Strip[x] = V( r ); s.Strip[x + Wide] = V( m );
			(r, m) = a.Sky( altitude, cos, moon.Y ); s.Strip[x + Wide * 2] = V( r ); s.Strip[x + Wide * 3] = V( m );
			s.Strip[x + Wide * 4] = V( a.Through( altitude, cos ) );
		}
		for ( int x = 0; x < Tall; x++ )
		{
			float u = x / (Tall - 1f), h = u * u * (air.AtmosphereRadius - air.PlanetRadius);
			var (r, m) = a.Arriving( h, sun.Y ); var direct = a.Through( h, sun.Y ); s.Light[x] = V( direct + r ); s.Light[x + Tall] = V( direct + m );
			(r, m) = a.Arriving( h, moon.Y ); direct = a.Through( h, moon.Y ); s.Light[x + Tall * 2] = V( direct + r ); s.Light[x + Tall * 3] = V( direct + m );
		}
		s.SunHorizon = a.Sky( altitude, 0, sun.Y ); s.MoonHorizon = a.Sky( altitude, 0, moon.Y );
		s.SunShare = a.Through( altitude, sun.Y ) / SysVec3.Max( a.Through( altitude, 1 ), new SysVec3( 1e-6f ) );
		s.SunAmbient = a.HemisphereRadiance( altitude, sun ); s.MoonAmbient = a.HemisphereRadiance( altitude, moon );
		return s;
	}

	/// <summary>Close enough to go on with the same tables: they take a twentieth of a second, and at noon nothing changes.</summary>
	static bool Same( in AtmosphereParams a, in AtmosphereParams b )
	{
		static bool F( float x, float y ) => MathF.Abs( x - y ) <= 0.004f * MathF.Max( MathF.Abs( x ), MathF.Abs( y ) );
		static bool V( SysVec3 x, SysVec3 y ) => F( x.X, y.X ) && F( x.Y, y.Y ) && F( x.Z, y.Z );
		return V( a.Rayleigh, b.Rayleigh ) && V( a.AirExtinction, b.AirExtinction ) && F( a.Mie, b.Mie ) && F( a.MieExtinction, b.MieExtinction ) && F( a.MieG, b.MieG ) && F( a.RayleighHeight, b.RayleighHeight )
			&& F( a.MieHeight, b.MieHeight ) && F( a.PlanetRadius, b.PlanetRadius ) && F( a.AtmosphereRadius, b.AtmosphereRadius ) && V( a.RayleighFilter, b.RayleighFilter ) && V( a.MieFilter, b.MieFilter );
	}
}

/// <summary>Keeps a <see cref="SkyState"/> up to date and its two small textures with it.</summary>
sealed class FrostbiteSky : IDisposable
{
	Task<SkyState> working;
	RealTimeUntil next;
	public SkyState Now { get; private set; }
	public Texture Strip { get; private set; }
	public Texture Light { get; private set; }

	/// <summary>Main thread. The first time it waits: there is no sky to show until then.</summary>
	public void Update( AtmosphereParams air, float altitude, SysVec3 sun, SysVec3 moon )
	{
		if ( Now is null ) { Show( SkyState.Make( air, null, altitude, sun, moon ) ); return; }
		if ( working is { IsCompleted: true } )
		{
			if ( working.IsCompletedSuccessfully ) Show( working.Result ); else Log.Warning( $"Catalyst: sky: {working.Exception?.GetBaseException().Message}" );
			working = null;
		}
		if ( working is not null || next > 0 ) return;
		next = 0.2f; var last = Now.Atmosphere;
		working = Background.Run( () => SkyState.Make( air, last, altitude, sun, moon ) );
	}

	void Show( SkyState s )
	{
		Now = s;
		Strip = Fill( Strip, s.Strip, SkyState.Wide, "catalyst_sky_strip" ); Light = Fill( Light, s.Light, SkyState.Tall, "catalyst_sky_light" );
	}

	static Texture Fill( Texture texture, Vector4[] data, int width, string name )
	{
		if ( !texture.IsValid() ) texture = Texture.Create( width, data.Length / width, ImageFormat.RGBA32323232F ).WithName( name ).WithDynamicUsage().Finish();
		texture.Update<Vector4>( data );
		return texture;
	}

	public void Dispose() { Strip?.Dispose(); Light?.Dispose(); Strip = Light = null; Now = null; }
}
