using System;
using System.Collections.Generic;
using System.Linq;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;
using Matrix4x4 = System.Numerics.Matrix4x4;

namespace Frostbite3.Formats;

/// <summary>A number that changes: with chance, with a particle's age, or not at all.</summary>
public sealed class FxValue
{
	enum Kind { One, Random, Curve, Both, Sphere, Box, Camera, Between, Keys, Apart }
	Kind kind; string input; float min, max, scale, low, high, scale2, low2, high2, least, most; bool adds; Vec4 curve, curve2; Vec3 size, pivot; float radius;
	/// <summary>
	/// What a speed and a wind speed are counted against for EfNormSpeed and EfEmitterNormWindSpeed: the emitter's SpeedNormalizationValue and
	/// WindSpeedNormalizationValue (50 for most; until 2026-12-22 the mount took 50 for all). That they are held at 1 above it is ours.
	/// </summary>
	internal float SpeedNorm = 50, WindNorm = 50;
	/// <summary>Chance is thrown once for a particle, not again with every frame.</summary>
	public bool PerParticle { get; private set; }
	/// <summary>It gives points, not numbers.</summary>
	public bool IsPlace => kind is Kind.Sphere or Kind.Box or Kind.Camera;
	/// <summary>Its points lie about whoever looks, so far in front of them: for rain and dust that is only made where it is seen.</summary>
	public bool ByCamera => kind == Kind.Camera; public float Ahead; public Vec3 Reach => size;

	/// <summary>The hour, as a share of the day: what shines by day or by night alone goes by it (EmitterParameter2). Noon where there is no hour.</summary>
	public static float Day = 0.5f;
	Vec3 one, other; Vec3[] keys;
	/// <summary>It is a colour that changes as time goes by.</summary>
	public bool Fades => kind is Kind.Between or Kind.Keys;

	internal static FxValue Read( EbxPartition p, EbxObject step, string parameter = null )
	{
		var e = p.Resolve( step["Pre"] ); float F( string n, float otherwise = 0 ) => e?[n] is { } v ? Convert.ToSingle( v ) : otherwise; var made = new FxValue { input = parameter ?? step["EvaluatorInput"]?.ToString() ?? "" };
		switch ( e?.Type )
		{
			case "RandomEvaluatorData": made.kind = Kind.Random; (made.min, made.max) = (F( "Min" ), F( "Max", 1 )); made.PerParticle = e["RandomFrequency"]?.ToString() == "RandomPerEmittable"; break;
			case "PolynomialData": made.kind = Kind.Curve; made.scale = F( "ScaleValue", 1 ); made.curve = FxRecipe.ToVec4( e["Coefficients"] ); (made.low, made.high) = (F( "MinClamp" ), F( "MaxClamp", 1 )); break;
			case "PolynomialOperatorData":
				made.kind = Kind.Both; made.adds = e["Operation"]?.ToString().EndsWith( "Addition" ) != false; (made.least, made.most) = (F( "MinClampResult" ), F( "MaxClampResult", 1 ));
				(float, Vec4, float, float) Part( string n ) => e[n] is EbxObject o ? (o["ScaleValue"] is { } s ? Convert.ToSingle( s ) : 1, FxRecipe.ToVec4( o["Coefficients"] ), o["MinClamp"] is { } a ? Convert.ToSingle( a ) : 0, o["MaxClamp"] is { } b ? Convert.ToSingle( b ) : 1) : (0, default, 0, 1);
				(made.scale, made.curve, made.low, made.high) = Part( "FirstOperand" ); (made.scale2, made.curve2, made.low2, made.high2) = Part( "SecondOperand" ); break;
			case "PolynomialColorInterpData": made.kind = Kind.Between; (made.one, made.other) = (FxRecipe.ToVec3( e["Color0"] ), FxRecipe.ToVec3( e["Color1"] )); made.curve = FxRecipe.ToVec4( e["Coefficients"] ); break;
			case "MultiColorInterpData": made.keys = ((e["Gradient"] as EbxObject)?.List( "KeyPoints" ) ?? []).OfType<EbxObject>().Select( k => FxRecipe.ToVec3( k["Color"] ) ).ToArray(); if ( made.keys.Length > 0 ) made.kind = Kind.Keys; break;
			case "RandomXYZEvaluatorData": made.kind = Kind.Apart; (made.one, made.other) = (new( F( "MinX" ), F( "MinY" ), F( "MinZ" ) ), new( F( "MaxX", 1 ), F( "MaxY", 1 ), F( "MaxZ", 1 ) )); break;
			case "CameraProximityEvaluatorData": made.kind = Kind.Camera; made.size = FxRecipe.ToVec3( e["Size"], Vec3.One ); made.Ahead = F( "ForwardOffset" ); break;
			case "SphereEvaluatorData" or "SuperSphereEvaluatorData": made.kind = Kind.Sphere; made.radius = F( "Radius", 1 ); made.size = FxRecipe.ToVec3( e["Scale"], Vec3.One ); made.pivot = FxRecipe.ToVec3( e["Pivot"] ); break;
			case "BoxEvaluatorData": made.kind = Kind.Box; made.radius = 1; made.size = FxRecipe.ToVec3( e["Dimensions"] ?? e["Scale"], Vec3.One ); made.pivot = FxRecipe.ToVec3( e["Pivot"] ); break;
		}
		return made;
	}

	/// <summary>For a particle that is so far through its life, from 0 to 1, and so fast; that turns its face so far to whoever looks; for an emitter that is so far through its time; and in such a wind.</summary>
	public float At( float life, float speed, float chance, float facing = 1, float emitter = 1, float wind = 0 )
	{
		if ( kind == Kind.Random ) return min + (max - min) * chance; if ( kind is not (Kind.Curve or Kind.Both) ) return 1;
		float x = Along( life, speed, facing, emitter, wind ); float first = Held( ((curve.X * x + curve.Y) * x + curve.Z) * x + curve.W, low, high ) * scale;
		if ( kind == Kind.Curve ) return first; float second = Held( ((curve2.X * x + curve2.Y) * x + curve2.Z) * x + curve2.W, low2, high2 ) * scale2; return Held( adds ? first + second : first * second, least, most );
	}

	/// <summary>Held between two bounds without throwing where the data gives the lower one above the upper (one emitter does:
	/// em_waterstream_camdroplets_03_plus, MinClamp 10, MaxClamp 1). Then the upper wins; which one the game's evaluator gives is not read (ours).</summary>
	static float Held( float v, float lo, float hi ) => MathF.Min( MathF.Max( v, lo ), hi );

	float Along( float life, float speed, float facing, float emitter, float wind ) => input switch { "EfNormTime" => life, "EfNormSpeed" => MathF.Min( speed / MathF.Max( SpeedNorm, 1e-3f ), 1 ), "EfCameraFacing" => facing, "EfEmitterNormTime" => emitter, "EfEmitterNormWindSpeed" => MathF.Min( wind / MathF.Max( WindNorm, 1e-3f ), 1 ), "EmitterParameter2" => Day, "EmitterParameter1" => 0, _ => 1 };

	/// <summary>The same for a colour. The curve says how much there is of the first of the two: a spark begins as bright as that and cools down to the second.</summary>
	public Vec3 Tint( float life, float speed, float chance )
	{
		if ( kind == Kind.Between ) { float x = Along( life, speed, 1, 1, 0 ); return Vec3.Lerp( other, one, Math.Clamp( ((curve.X * x + curve.Y) * x + curve.Z) * x + curve.W, 0, 1 ) ); }
		if ( kind == Kind.Keys ) { float at = Math.Clamp( Along( life, speed, 1, 1, 0 ), 0, 1 ) * (keys.Length - 1); int i = Math.Min( (int)at, keys.Length - 1 ); return Vec3.Lerp( keys[i], keys[Math.Min( i + 1, keys.Length - 1 )], at - i ); }
		if ( kind == Kind.Apart ) return new( one.X + (other.X - one.X) * chance, one.Y + (other.Y - one.Y) * (chance * 7.3f % 1), one.Z + (other.Z - one.Z) * (chance * 53.7f % 1) );
		return new( At( life, speed, chance ) );
	}

	/// <summary>A point in it, in metres.</summary>
	public Vec3 Place( Random r )
	{
		float N() => r.NextSingle() * 2 - 1; if ( kind == Kind.Camera ) return new Vec3( N(), N(), N() ) * size; if ( kind == Kind.Box ) return new Vec3( N(), N(), N() ) * size * 0.5f + pivot; if ( kind != Kind.Sphere ) return default;
		Vec3 v; do v = new( N(), N(), N() ); while ( v.LengthSquared() > 1 ); return v * radius * size + pivot;
	}
}

/// <summary>One kind of particle in an effect: how many, where, how they move and what they look like. The names are the game's.</summary>
public sealed class FxRecipe
{
	public string Name, Texture, Mesh, Shader, Alignment, Type;
	/// <summary>The picture of how it bends what is behind it, for drops and splashes, and how strongly.</summary>
	public string Bends; public float BendsBy;
	/// <summary>Seconds it has already been going on when it is first seen; how much the wind has of it, and how unevenly.</summary>
	public float PreRoll, Wind, WindLess;
	/// <summary>It fades within so many metres: near the eye from the first on over the second, and far off up to the third over the fourth. 0: not.</summary>
	public float NearFrom, NearOver, FarTo, FarOver;
	/// <summary>It is drawn larger the farther off it is: so much at that many metres.</summary>
	public float GrowsOver, GrowsFrom = 1, GrowsTo = 1;
	/// <summary>Metres over which it fades where it meets something solid (the game has a factor for it whose unit is not known: ours).</summary>
	public float Soft = 0.5f;
	/// <summary>It begins again when its time is over. Where the middle of a flat one is, in halves of its size. It comes to rest on what is under it.</summary>
	public bool Repeats, Rests; public Vec3 Pivot; public float PivotX, PivotY, Bounces;
	/// <summary>For those that are made about whoever looks: they fade out so far from the edge of that room.</summary>
	public Vec3 RoomFades, Room; public float RoomAhead;
	/// <summary>A push of its own, metres a second squared, in the effect's axes.</summary>
	public Vec3 Pushed; public float Tempo = 1;
	/// <summary>Where it is in the effect.</summary>
	public Matrix4x4 Place = Matrix4x4.Identity;
	public int Most, Columns = 1, Frames = 1;
	/// <summary>Seconds it goes on making new ones.</summary>
	public float Lasts, Rate = 1, Lives = 1, LivesLess, Speed, FromMiddle, Size = 1, Turned, Turns, Alpha = 1, Drag, Falls, FallsLess, Shakes, Exponent = 1, AlphaMin, AlphaMax = 1, FrameSpeed, FirstFrame, Light = 1, Wrap, Stretch = 1, FlipU, FlipV;
	public bool Emissive, OverLife;
	/// <summary>Its particles vanish in the level's exclusion boxes (ExclusionVolumeCullEnable): the rain's.</summary>
	public bool Excluded;
	/// <summary>A ribbon through all its particles, for things that fly: whether Rate is for every metre of the way, how many particles one picture lies over, and how many it takes at either end to fade.</summary>
	public bool ByWay, Mirrored; public float PerPicture = 1, FadeIn, FadeOut;
	public bool Ribbon => Type.EndsWith( "Ribbon" );
	/// <summary>Its particles go along with what it is fixed to. And how far what glows is as bright whatever the exposure, from 0 to 1 (EmissiveExposureFactor, our reading).</summary>
	public bool Local; public float Steady;
	public Vec3 ColourA = Vec3.One, ColourB = Vec3.One, Colour = Vec3.One;
	readonly Dictionary<string, FxValue> values = new();
	static readonly FxValue one = new();
	/// <summary>What goes with one of its steps, by the step's name without "Data".</summary>
	public FxValue this[string step] => values.GetValueOrDefault( step, one );
	public bool Has( string step ) => values.ContainsKey( step );

	internal static Vec3 ToVec3( object v, Vec3 otherwise = default ) => v is EbxObject o ? new( Convert.ToSingle( o["x"] ), Convert.ToSingle( o["y"] ), Convert.ToSingle( o["z"] ) ) : otherwise;
	internal static Vec4 ToVec4( object v ) => v is EbxObject o ? new( Convert.ToSingle( o["x"] ), Convert.ToSingle( o["y"] ), Convert.ToSingle( o["z"] ), Convert.ToSingle( o["w"] ) ) : default;

	internal static FxRecipe Read( FrostbiteFileSystem fs, string name )
	{
		if ( fs.ReadEbx( name ) is not { Root: { } root } p ) return null; var t = p.Resolve( root["TemplateDataUltra"] ) ?? p.Objects.FirstOrDefault( o => o?.Type == "EmitterTemplateData" ); if ( t is null ) return null;
		string Named( object v ) => v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) ? n : null;
		float F( EbxObject o, string n, float otherwise = 0 ) => o[n] is { } v ? Convert.ToSingle( v ) : otherwise;
		var r = new FxRecipe { Name = name, Most = Convert.ToInt32( t["MaxCount"] ), Lasts = F( t, "Lifetime" ), Type = t["EmittableType"]?.ToString() ?? "", Alignment = t["EmittableAlignment"]?.ToString() ?? "", Mesh = Named( t["Mesh"] ), Shader = Named( (t["Shader"] as EbxObject)?["Shader"] ), Light = F( t, "LightMultiplier", 1 ), Wrap = F( t, "LightWrapAroundFactor" ), Stretch = F( t, "MotionStretchMultiplier", 1 ), Emissive = t.Get<bool>( "Emissive" ), Local = t.Get<bool>( "LocalSpace" ), Steady = F( t, "EmissiveExposureFactor" ), FlipU = F( t, "FlipUProbability" ), FlipV = F( t, "FlipVProbability" ) };
		r.Repeats = t.Get<bool>( "RepeatParticleSpawning" ); r.Excluded = t.Get<bool>( "ExclusionVolumeCullEnable" ); r.Tempo = F( t, "TimeScale", 1 ); (r.NearFrom, r.NearOver, r.FarTo, r.FarOver) = (F( t, "CullFadeNearDistance" ), F( t, "CullFadeNearRange" ), F( t, "CullFadeFarDistance" ), F( t, "CullFadeFarRange" )); (r.GrowsOver, r.GrowsFrom, r.GrowsTo) = (F( t, "DistanceScaleLength" ), F( t, "DistanceScaleNearValue", 1 ), F( t, "DistanceScaleFarValue", 1 ));
		r.Soft = 0.5f * MathF.Pow( 4, Math.Clamp( F( t, "SoftParticlesFadeDistanceMultiplier" ), -1, 1 ) );
		int guard = 0; for ( var s = p.Resolve( t["RootProcessor"] ); s is not null && guard++ < 64; s = p.Resolve( s["NextProcessor"] ) )
		{
			string step = s.Type.EndsWith( "Data" ) ? s.Type[..^4] : s.Type; r.values[step] = FxValue.Read( p, s, s["EvaluatorInputParam"] is EbxPointer { Kind: EbxPointerKind.External } asks ? fs.ReadEbx( asks.FileGuid )?.Objects.FirstOrDefault( o => o?.InstanceGuid == asks.InstanceGuid )?["Name"]?.ToString() : null );
			r.values[step].SpeedNorm = F( t, "SpeedNormalizationValue", 50 ); r.values[step].WindNorm = F( t, "WindSpeedNormalizationValue", 50 );
			switch ( step )
			{
				case "UpdateAge": (r.Lives, r.LivesLess) = (F( s, "Lifetime", 1 ), F( s, "RandomLifetimeScale" )); break;
				case "SpawnRate": r.Rate = F( s, "SpawnRate", 1 ); break;
				case "SpawnRibbonRate": (r.Rate, r.ByWay) = (F( s, "SpawnRate", 1 ), s.Get<bool>( "DistributeOverDistance" )); break;
				case "UpdateRibbonTexture": (r.PerPicture, r.Mirrored) = (Math.Max( F( s, "TextureParticleCount", 1 ), 1 ), s.Get<bool>( "MirrorTexture" )); break;
				case "UpdateRibbonFade": (r.FadeIn, r.FadeOut) = (F( s, "FadeInParticleCount" ), F( s, "FadeOutParticleCount" )); break;
				case "PreRoll": r.PreRoll = F( s, "PreRoll" ); break;
				case "WorldWind": (r.Wind, r.WindLess) = (F( s, "WindMultiplier", 1 ), F( s, "PerParticleRandomness" )); break;
				case "LocalForce": r.Pushed = ToVec3( s["Force"] ?? s["LocalForce"] ?? s["Direction"] ); break;
				case "UpdateCollision": (r.Rests, r.Bounces) = (true, F( s, "Restitution" )); break;
				case "UpdateCameraProximity": (r.Room, r.RoomFades, r.RoomAhead) = (ToVec3( s["Size"], Vec3.One ), ToVec3( s["FadeDistance"] ), F( s, "ForwardOffset" )); break;
				case "UpdateSize": if ( s["Pivot"] is EbxObject pivot ) (r.PivotX, r.PivotY) = (F( pivot, "x" ), F( pivot, "y" )); break;
				case "SpawnSpeed": r.Speed = F( s, "Speed" ); break;
				case "SpawnDirection": r.FromMiddle = F( s, "DirectionFromEmitterOrigin" ); break;
				case "SpawnSize": r.Size = F( s, "Size", 1 ); break;
				case "SpawnRotation": r.Turned = F( s, "Rotation" ); break;
				case "SpawnRotationSpeed": r.Turns = F( s, "RotationSpeed" ); break;
				case "Gravity": (r.Falls, r.FallsLess) = (F( s, "Gravity" ), F( s, "PerParticleRandomness" )); break;
				case "AirResistance": r.Drag = F( s, "DragFactor" ); break;
				case "Turbulance": r.Shakes = F( s, "Intensity" ); break;
				case "SpawnColorRandom": (r.ColourA, r.ColourB) = (ToVec3( s["Color0"], Vec3.One ), ToVec3( s["Color1"], Vec3.One )); break;
				case "UpdateColor": r.Colour = ToVec3( s["Color"], Vec3.One ); break;
				case "UpdateAlphaLevelScale": r.Exponent = F( s, "Exponent", 1 ); break;
				case "UpdateAlphaLevelMin": r.AlphaMin = F( s, "MinLevel" ); break;
				case "UpdateAlphaLevelMax": r.AlphaMax = F( s, "MaxLevel", 1 ); break;
				case "SpawnAnimation": (r.FrameSpeed, r.OverLife) = (F( s, "AnimationSpeed" ), s.Get<bool>( "BasedOnLifetime" )); break;
				case "SpawnAnimationFrame": r.FirstFrame = F( s, "AnimationFrame" ); break;
				case "UpdateTextureCoords":
					r.Texture = Named( s["BaseTexture"] ); r.Bends = Named( s["NormalTexture"] ); if ( r.Bends?.EndsWith( "/defaultnormaltexture" ) == true ) r.Bends = null; if ( r.Texture is not null && fs.ReadEbx( r.Texture )?.Root is { Type: "AtlasTextureAsset" } atlas ) (r.Columns, r.Frames) = (Math.Max( Convert.ToInt32( atlas["AnimationColumnCount"] ), 1 ), Math.Max( Convert.ToInt32( atlas["AnimationFrameCount"] ), 1 ));
					break;
			}
		}
		// how strongly it bends is one of its shader's numbers
		if ( r.Shader?.Contains( "distortion" ) == true ) { r.BendsBy = 20; foreach ( var v in (t["Shader"] as EbxObject)?.List( "VectorParameters" ).OfType<EbxObject>() ?? [] ) if ( v["ParameterName"]?.ToString() is { } n && n.Contains( "istort" ) ) r.BendsBy = MathF.Abs( ToVec4( v["Value"] ).X ); if ( F( t, "DistortionMultiplier" ) is > 0 and var m ) r.BendsBy = m; }
		return r;
	}
}

/// <summary>A light that belongs to an effect, and comes and goes with it (LightEffectEntityData).</summary>
public sealed class FxLight
{
	public Vec3 Colour = Vec3.One, At; public float Lumen, Radius = 1, Lasts = 1, Least = 1, Most = 1; public Vec4 Curve;
	/// <summary>How much of it there is so far through its time, from 0 to 1.</summary>
	public float Now( float x ) => Math.Clamp( ((Curve.X * x + Curve.Y) * x + Curve.Z) * x + Curve.W, 0, 1 );
}

/// <summary>
/// Catalyst's effects, as far as they are particles: puffs of dust, splashes, shards. Their recipes are read from the game's files
/// (EffectBlueprint, EmitterEntityData, EmitterTemplateData and its processors); what makes particles of them is the mount's.
/// </summary>
public sealed class FxEffect
{
	public readonly List<FxRecipe> Parts = new();
	/// <summary>From farther off than this, in metres, there is nothing of it; 0 for as far as one can see. And so many of them at once.</summary>
	public float Cull; public int AtOnce = 30;
	/// <summary>What it lights up around it.</summary>
	public readonly List<FxLight> Lights = new();
	/// <summary>What is heard of it, as long as it goes on.</summary>
	public readonly List<string> Sounds = new();

	public static FxEffect Read( FrostbiteFileSystem fs, string name )
	{
		if ( fs.ReadEbx( name ) is not { Root.Type: "EffectBlueprint" } p ) return null; var made = new FxEffect(); static float Of( object v, float otherwise ) => (v as EbxObject)?["Ultra"] is { } u ? Convert.ToSingle( u ) : otherwise;
		if ( p.Objects.FirstOrDefault( o => o?.Type == "EffectEntityData" ) is { } whole ) (made.Cull, made.AtOnce) = (Of( whole["CullDistance"], 0 ), (int)Of( whole["MaxActiveInstanceCount"], 30 ));
		foreach ( var e in p.Objects.Where( o => o?.Type == "EmitterEntityData" ) )
		{
			if ( e["Emitter"] is not EbxPointer { Kind: EbxPointerKind.External } q || !fs.EbxByGuid.TryGetValue( q.FileGuid, out var emitter ) || FxRecipe.Read( fs, emitter ) is not { } r ) continue;
			if ( e["Transform"] is EbxObject t ) { var (x, y, z, at) = (FxRecipe.ToVec3( t["right"] ), FxRecipe.ToVec3( t["up"] ), FxRecipe.ToVec3( t["forward"] ), FxRecipe.ToVec3( t["trans"] )); r.Place = new( x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, at.X, at.Y, at.Z, 1 ); }
			made.Parts.Add( r );
		}
		foreach ( var l in p.Objects.Where( o => o?.Type == "LightEffectEntityData" ) ) if ( p.Resolve( l["Light"] ) is { } lamp )
		{
			float F( EbxObject o, string n, float otherwise ) => o[n] is { } v ? Convert.ToSingle( v ) : otherwise;
			made.Lights.Add( new() { Colour = FxRecipe.ToVec3( lamp["Color"], Vec3.One ), Lumen = F( lamp, "Intensity", 0 ), Radius = F( lamp, "AttenuationRadius", F( lamp, "Radius", 1 ) ), Lasts = F( l, "Lifetime", 1 ), Least = F( l, "RandomIntensityMin", 1 ), Most = F( l, "RandomIntensityMax", 1 ), Curve = FxRecipe.ToVec4( l["IntensityCurve"] ), At = FxRecipe.ToVec3( (l["Transform"] as EbxObject)?["trans"] ) } );
		}
		foreach ( var s in p.Objects.Where( o => o?.Type == "SoundEffectEntityData" ) ) if ( s["Sound"] is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var sound ) ) made.Sounds.Add( sound );
		return made;
	}
}

/// <summary>Which effect belongs to two materials meeting each other: the level's material grid.</summary>
public sealed class ImpactEffects
{
	readonly Dictionary<(int, int, string), string[]> known = new(); readonly EbxPartition grid; readonly int[] map; readonly List<EbxObject> rows; readonly FrostbiteFileSystem fs;

	public ImpactEffects( FrostbiteFileSystem from, string level = null )
	{
		fs = from; level ??= fs.Profile.MainLevel; grid = fs.ReadEbx( level + "/materialgrid_win32" ); map = grid?.Root.List( "MaterialIndexMap" ).Select( Convert.ToInt32 ).ToArray() ?? []; rows = grid?.Root.List( "InteractionGrid" ).OfType<EbxObject>().ToList() ?? [];
	}

	/// <summary>The effects for the first, which moves, against the second.</summary>
	public string[] Of( int self, int other ) => Of( self, other, "Effect", fs.Profile.EffectFolder );
	/// <summary>What is heard of it, and what it leaves behind on the second.</summary>
	public string[] Sounds( int self, int other ) => Of( self, other, "Sound", fs.Profile.SoundFolder );
	public string[] Marks( int self, int other ) => Of( self, other, "Decal", fs.Profile.DecalFolder );

	string[] Of( int self, int other, string sort, string from )
	{
		if ( known.TryGetValue( (self, other, sort), out var had ) ) return had; var found = new List<string>();
		if ( self >= 0 && self < map.Length && other >= 0 && other < map.Length && map[self] < rows.Count && rows[map[self]].List( "Items" ).OfType<EbxObject>().ElementAtOrDefault( map[other] ) is { } item )
			foreach ( var r in item.Fields.Values.OfType<List<object>>().SelectMany( l => l ).Select( grid.Resolve ).Where( r => r?.Type == $"MaterialRelation{sort}Data" ) ) Collect( r, found, from );
		return known[(self, other, sort)] = found.Distinct().ToArray();
	}

	void Collect( object v, List<string> into, string from )
	{
		if ( v is EbxPointer { Kind: EbxPointerKind.External } q && fs.EbxByGuid.TryGetValue( q.FileGuid, out var n ) && n.StartsWith( from ) ) into.Add( n );
		else if ( v is List<object> l ) foreach ( var x in l ) Collect( x, into, from ); else if ( v is EbxObject o ) foreach ( var x in o.Fields.Values ) Collect( x, into, from );
	}
}
