using System;
using System.Collections.Generic;

namespace Frostbite3.Formats;

/// <summary>Frostbite CurveData (CurveType_Complex): keys with in/out tangents, constant before and after.</summary>
public class FbKeyCurve
{
	public float[] Time = Array.Empty<float>(), Value = Array.Empty<float>();
	public float[] InTanX = Array.Empty<float>(), InTanY = Array.Empty<float>(), OutTanX = Array.Empty<float>(), OutTanY = Array.Empty<float>();

	public static FbKeyCurve Read( EbxObject c )
	{
		float[] F( string n ) => c.List( n ).Select( Convert.ToSingle ).ToArray();
		return new FbKeyCurve { Time = F( "Time" ), Value = F( "Value" ), InTanX = F( "InTanX" ), InTanY = F( "InTanY" ), OutTanX = F( "OutTanX" ), OutTanY = F( "OutTanY" ) };
	}

	/// <summary>Straight from key to key.</summary>
	public static FbKeyCurve Straight( float[] time, float[] value )
	{
		int n = time.Length; var ones = Enumerable.Repeat( 1f, n ).ToArray(); var c = new FbKeyCurve { Time = time, Value = value, InTanX = ones, OutTanX = ones, InTanY = new float[n], OutTanY = new float[n] };
		for ( int i = 0; i + 1 < n; i++ ) c.OutTanY[i] = c.InTanY[i + 1] = time[i + 1] > time[i] ? (value[i + 1] - value[i]) / (time[i + 1] - time[i]) : 0;
		return c;
	}

	/// <summary>Cubic Hermite between keys, slopes from the tangent vectors (TanY / TanX); flat tangents ease in and out.</summary>
	public float Evaluate( float t )
	{
		int n = Time.Length;
		if ( n == 0 ) return 0;
		if ( t <= Time[0] ) return Value[0];
		if ( t >= Time[n - 1] ) return Value[n - 1];
		// the monorails have 1,601 keys
		int i = 0, end = n - 2; while ( i < end ) { int mid = (i + end) / 2; if ( t > Time[mid + 1] ) i = mid + 1; else end = mid; }
		float dt = Time[i + 1] - Time[i];
		if ( dt <= 0 ) return Value[i + 1];
		float s = (t - Time[i]) / dt;
		float m0 = Slope( OutTanX, OutTanY, i ) * dt, m1 = Slope( InTanX, InTanY, i + 1 ) * dt;
		float s2 = s * s, s3 = s2 * s;
		return (2 * s3 - 3 * s2 + 1) * Value[i] + (s3 - 2 * s2 + s) * m0 + (-2 * s3 + 3 * s2) * Value[i + 1] + (s3 - s2) * m1;
	}

	/// <summary>The same for an angle in degrees that was written down once a frame and may jump by a whole turn between two keys.</summary>
	public float Angle( float t )
	{
		if ( Time.Length < 100 ) return Evaluate( t ); int i = Array.BinarySearch( Time, t ); if ( i < 0 ) i = ~i - 1; if ( i < 0 ) return Value[0]; if ( i >= Time.Length - 1 ) return Value[^1];
		float d = MathF.IEEERemainder( Value[i + 1] - Value[i], 360 ), w = Time[i + 1] - Time[i]; return Value[i] + d * (w > 0 ? (t - Time[i]) / w : 0);
	}

	static float Slope( float[] x, float[] y, int i ) => i < x.Length && i < y.Length && MathF.Abs( x[i] ) > 1e-6f ? y[i] / x[i] : 0;
}

/// <summary>
/// The time-of-day visual environments (memory: catalyst-physical-sky): one keyframe VisualEnvironment
/// per time, each shown by a timeline curve over hours x 100. They lie on top of each other by their entity's
/// Priority (1, 4, 6, 7, 12, 17, 18, 20) with blend mode Lerp: each covers what is below it by its visibility, in
/// the fields it overrides (PropertyOverrides). So at 17:45 the 17:00 look hides the noon one, which is still at 1
/// underneath; averaging the two kept half of noon's sky until after sunset (user report 2026-12-15).
/// </summary>
public class VisualEnvironmentBlend
{
	/// <summary>Lowest priority first.</summary>
	public readonly List<(string Name, EbxPartition Asset, FbKeyCurve Weight)> Keyframes = new();

	/// <summary>Join the time-of-day prefab's Visibility wiring to the blend timeline's tracks.</summary>
	public static VisualEnvironmentBlend Read( FrostbiteFileSystem fs, string timeOfDayPrefab )
	{
		var blend = new VisualEnvironmentBlend();
		var p = fs.ReadEbx( timeOfDayPrefab );
		if ( p is null ) return blend;
		int visibility = Hash( "Visibility" );

		// pin hash -> curve, from every timeline the prefab's logic prefabs contain
		var curves = new Dictionary<int, FbKeyCurve>();
		foreach ( var o in p.Objects.Where( o => o.Type == "LogicPrefabReferenceObjectData" ) )
		{
			if ( o["Blueprint"] is not EbxPointer { Kind: EbxPointerKind.External } bp || !fs.EbxByGuid.TryGetValue( bp.FileGuid, out var lp ) ) continue;
			var logic = fs.ReadEbx( lp );
			foreach ( var track in logic.Objects.Where( x => x.Type == "FloatTrackData" ) )
				if ( logic.Resolve( track["CurveData"] ) is { } curve )
					curves[track.Get<int>( "TargetPinNameHash" )] = FbKeyCurve.Read( curve );
		}

		foreach ( EbxObject c in p.Root.List( "PropertyConnections" ) )
		{
			if ( c.Get<int>( "TargetFieldId" ) != visibility ) continue;
			if ( !curves.TryGetValue( c.Get<int>( "SourceFieldId" ), out var weight ) ) continue;
			var target = p.Resolve( c["Target"] );
			if ( target?.Type != "VisualEnvironmentReferenceObjectData" ) continue;
			if ( target["Blueprint"] is not EbxPointer { Kind: EbxPointerKind.External } vb || !fs.EbxByGuid.TryGetValue( vb.FileGuid, out var ve ) ) continue;
			blend.Keyframes.Add( (ve, fs.ReadEbx( ve ), weight) );
		}
		blend.Keyframes.Sort( ( a, b ) => (Priority( a.Asset ), a.Name).CompareTo( (Priority( b.Asset ), b.Name) ) );
		return blend;
	}

	static int Priority( EbxPartition ve ) => ve?.Objects.FirstOrDefault( o => o.Type == "VisualEnvironmentEntityData" )?["Priority"] is { } p ? Convert.ToInt32( p ) : 0;

	static int Hash( string s ) { int h = 5381; foreach ( var c in s ) h = (h * 33) ^ (byte)c; return h; }

	/// <summary>
	/// Global shader parameters the time-of-day prefab animates (ToD_Windows, ToD_EmissiveMultiplier,
	/// skyVis_addValue). Each is a ShaderParamsComponentData in a visual environment (VE_ToD_Windows) whose
	/// Value comes through the VE's interface from a VecBuilder in the prefab, whose X/Y/Z/W come from
	/// float tracks of the prefab's timeline (matched on SourcePinId). Components with no track stay 0.
	/// Returns parameter name -> four curves (null where unset), evaluated at hours x 100.
	/// </summary>
	public static Dictionary<string, FbKeyCurve[]> ShaderParamTracks( FrostbiteFileSystem fs, string timeOfDayPrefab )
	{
		var result = new Dictionary<string, FbKeyCurve[]>();
		var p = fs.ReadEbx( timeOfDayPrefab );
		if ( p is null ) return result;

		var tracks = new Dictionary<int, FbKeyCurve>();
		foreach ( var track in p.Objects.Where( x => x.Type == "FloatTrackData" ) )
			if ( p.Resolve( track["CurveData"] ) is { } curve )
				tracks[track.Get<int>( "SourcePinId" )] = FbKeyCurve.Read( curve );

		var connections = p.Root.List( "PropertyConnections" ).Cast<EbxObject>().ToList();
		int[] axes = { Hash( "X" ), Hash( "Y" ), Hash( "Z" ), Hash( "W" ) };

		foreach ( var reference in p.Objects.Where( o => o.Type == "VisualEnvironmentReferenceObjectData" ) )
		{
			if ( reference["Blueprint"] is not EbxPointer { Kind: EbxPointerKind.External } vb || fs.ReadEbx( vb.FileGuid ) is not { } ve ) continue;
			// the VE's own wiring: interface field -> ShaderParamsComponentData
			var byField = new Dictionary<int, string>();
			foreach ( EbxObject c in ve.Root.List( "PropertyConnections" ) )
				if ( ve.Resolve( c["Target"] ) is { Type: "ShaderParamsComponentData" } sp && sp.Get<string>( "ParameterName" ) is { } name )
					byField[c.Get<int>( "SourceFieldId" )] = name;
			if ( byField.Count == 0 ) continue;

			foreach ( var c in connections )
			{
				if ( !ReferenceEquals( p.Resolve( c["Target"] ), reference ) ) continue;
				if ( !byField.TryGetValue( c.Get<int>( "TargetFieldId" ), out var parameter ) ) continue;
				if ( p.Resolve( c["Source"] ) is not { Type: "VecBuilderEntityData" } builder ) continue;
				var curves = new FbKeyCurve[4];
				foreach ( var input in connections.Where( x => ReferenceEquals( p.Resolve( x["Target"] ), builder ) ) )
				{
					int axis = Array.IndexOf( axes, input.Get<int>( "TargetFieldId" ) );
					if ( axis >= 0 && tracks.TryGetValue( input.Get<int>( "SourceFieldId" ), out var curve ) ) curves[axis] = curve;
				}
				result[parameter] = curves;
			}
		}
		return result;
	}

	/// <summary>
	/// What the time-of-day prefab's timeline drives in one of its visual environments: "Component.Field" -> a curve over hours x 100
	/// for each of its numbers. The value in the visual environment's own file is then only a placeholder: ve_tod_posteffects
	/// stores an exposure range of EV -6 to 16 and no compensation, and gets 2.2 to 5.6 and +2 by day.
	/// </summary>
	public static Dictionary<string, FbKeyCurve[]> Animated( FrostbiteFileSystem fs, string timeOfDayPrefab, string visualEnvironment )
	{
		var result = new Dictionary<string, FbKeyCurve[]>();
		if ( fs.ReadEbx( timeOfDayPrefab ) is not { } p || fs.ReadEbx( visualEnvironment ) is not { } ve ) return result;
		FbKeyCurve Curve( EbxObject track ) => p.Resolve( track?["CurveData"] ) is { } c ? FbKeyCurve.Read( c ) : null;
		var inside = ve.Root.List( "PropertyConnections" ).Cast<EbxObject>().ToList();
		foreach ( EbxObject c in p.Root.List( "PropertyConnections" ) )
		{
			if ( p.Resolve( c["Target"] ) is not { Type: "VisualEnvironmentReferenceObjectData" } reference || reference["Blueprint"] is not EbxPointer { Kind: EbxPointerKind.External } b
				|| !fs.EbxByGuid.TryGetValue( b.FileGuid, out var name ) || !name.Equals( visualEnvironment, StringComparison.OrdinalIgnoreCase ) ) continue;
			int pin = c.Get<int>( "SourceFieldId" );
			// how strong the bloom is goes through a MathEntity, which only hands it on (three numbers out of a colour's four)
			if ( p.Resolve( c["Source"] ) is { Type: "MathEntityData" } math && p.Root.List( "PropertyConnections" ).Cast<EbxObject>().FirstOrDefault( x => p.Resolve( x["Target"] ) == math ) is { } before ) pin = before.Get<int>( "SourceFieldId" );
			if ( p.Objects.FirstOrDefault( o => o?.Type is "FloatTrackData" or "Vec2TrackData" or "ColorTrackData" && o.Get<int>( "SourcePinId" ) == pin ) is not { } track ) continue;
			var keys = track.List( "Keyframes" ).OfType<EbxObject>().ToList(); var times = keys.Select( k => Convert.ToSingle( k["Time"] ) ).ToArray();
			var curves = track.Type == "ColorTrackData" ? new[] { "x", "y", "z" }.Select( n => keys.Count == 0 ? null : FbKeyCurve.Straight( times, keys.Select( k => Convert.ToSingle( k.Get<EbxObject>( "RGBColor" )?[n] ?? 0f ) ).ToArray() ) ).ToArray() : track.Type == "FloatTrackData" ? new[] { Curve( track ) } : new[] { Curve( p.Resolve( track["X"] ) ), Curve( p.Resolve( track["Y"] ) ) };
			if ( curves.Any( x => x is null ) ) continue;
			foreach ( var to in inside.Where( x => x.Get<int>( "SourceFieldId" ) == c.Get<int>( "TargetFieldId" ) ) )
				if ( ve.Resolve( to["Target"] ) is { } part && part.Fields.Keys.FirstOrDefault( k => Hash( k ) == to.Get<int>( "TargetFieldId" ) ) is { } field )
					result[part.Type + "." + field] = curves;
		}
		return result;
	}

	/// <summary>Keyframe weights at this time (timeline time = hours x 100).</summary>
	public float[] Weights( float hours ) => Keyframes.Select( k => Math.Max( 0, k.Weight.Evaluate( hours * 100 ) ) ).ToArray();

	/// <summary>
	/// Blend the named numeric fields of a component type (float, int, or Vec2/3/4 as float[]) at this
	/// time. Missing fields come back as null. <paramref name="which"/>: of several of its type, as the environment lists them.
	/// </summary>
	public Dictionary<string, float[]> Evaluate( string componentType, float hours, IEnumerable<string> fields, int which = 0 )
	{
		var weights = Weights( hours );
		var result = new Dictionary<string, float[]>();
		foreach ( var field in fields )
		{
			// from the bottom up; below everything, the component's own stored value
			float[] now = null;
			for ( int i = 0; i < Keyframes.Count; i++ )
			{
				var comp = Component( Keyframes[i].Asset, componentType, which );
				if ( comp is null || Numbers( comp[field] ) is not { } v ) continue;
				now ??= (float[])v.ToArray();
				float shown = Math.Clamp( weights[i], 0, 1 );
				if ( shown <= 0 || !comp.List( "PropertyOverrides" ).Contains( field ) ) continue;
				for ( int k = 0; k < v.Length && k < now.Length; k++ ) now[k] += (v[k] - now[k]) * shown;
			}
			result[field] = now;
		}
		return result;
	}

	static EbxObject Component( EbxPartition asset, string type, int which ) => which == 0 && asset?.Objects.Count( o => o?.Type == type ) < 2 ? asset.Objects.FirstOrDefault( o => o?.Type == type )
		: asset?.Objects.FirstOrDefault( o => o?.Type == "VisualEnvironmentEntityData" )?.List( "Components" ).Select( asset.Resolve ).Where( o => o?.Type == type ).ElementAtOrDefault( which );

	/// <summary>
	/// Which assets a pointer field leads to at this time, and how much of each shows: what lies on top covers what is below it
	/// by its visibility. <paramref name="enabled"/> names the switch that has to be on. The shares add up to 1 at most.
	/// </summary>
	public List<(string Asset, float Share)> EvaluateAssets( FrostbiteFileSystem fs, string componentType, string field, string enabled, float hours )
	{
		var weights = Weights( hours ); var result = new List<(string Asset, float Share)>(); float left = 1;
		for ( int i = Keyframes.Count - 1; i >= 0 && left > 0.001f; i-- )
		{
			float shown = Math.Clamp( weights[i], 0, 1 );
			var comp = shown > 0 ? Keyframes[i].Asset?.Objects.FirstOrDefault( o => o.Type == componentType ) : null;
			if ( comp is null || !comp.List( "PropertyOverrides" ).Contains( field ) ) continue;
			float share = left * shown; left -= share;
			if ( !comp.Get<bool>( enabled ) || comp[field] is not EbxPointer { Kind: EbxPointerKind.External } p || !fs.EbxByGuid.TryGetValue( p.FileGuid, out var asset ) ) continue;
			int at = result.FindIndex( r => r.Asset == asset );
			if ( at < 0 ) result.Add( (asset, share) ); else result[at] = (asset, result[at].Share + share);
		}
		return result;
	}

	/// <summary>
	/// The numeric fields of one component in a single visual environment (no blending), e.g. the
	/// TonemapComponentData of ve_tod_posteffects or the OutdoorLightComponentData of ve_tod_sunrotation.
	/// Null when the asset or component is missing.
	/// </summary>
	public static Dictionary<string, float[]> ReadComponent( FrostbiteFileSystem fs, string asset, string componentType, IEnumerable<string> fields )
	{
		EbxPartition p;
		try { p = fs.ReadEbx( asset ); } catch { return null; }
		var comp = p?.Objects.FirstOrDefault( o => o.Type == componentType );
		if ( comp is null ) return null;
		var result = new Dictionary<string, float[]>();
		foreach ( var field in fields ) result[field] = Numbers( comp[field] );
		return result;
	}

	static float[] Numbers( object v ) => v switch
	{
		float f => new[] { f },
		int i => new[] { (float)i },
		uint u => new[] { (float)u },
		bool b => new[] { b ? 1f : 0f },
		EbxObject o when o.Type.StartsWith( "Vec" ) => o.Fields.Values.Select( Convert.ToSingle ).ToArray(),
		_ => null,
	};
}
