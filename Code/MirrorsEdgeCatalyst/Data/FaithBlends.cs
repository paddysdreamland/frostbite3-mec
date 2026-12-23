using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>
/// One of ANT's blends (an IBlendAsset; its runtime read from Catalyst's code 2026-12-22): BlendTime ticks, and how the pose it blends into
/// takes over along the blend's progress p (time since it began / BlendTime). Whatever the kind, BOTH poses go on playing under it at the same
/// time step - the one left as well as the one entered (AccelBlend update 0x142b70910 -> 0x142b6be30 while time is left, BlendCurve 0x142b6b930
/// -> 0x142b6b2b0, BezierBlend 0x142b70c80, TimeScaleBlend 0x142b712d0 -> 0x142b70270); see CatalystFaithMode's blend out.
/// <list type="bullet">
/// <item>AccelBlendAsset: p (its update hands the trajectory joints the new pose at once, 0x142bd5000; LaunchAngle is not used here).</item>
/// <item>BlendCurveAsset: 1 - Out(CurveType, p). Out is a table of 21 points read in straight steps (0x142b69780, table 0x1420f4190):
/// 0 cos(p 90 deg); 1 the logistic 1 / (1 + e^(8 (p - 0.5))) with its ends set to 1 and 0; 2 1 - sin(p 90 deg); 3 (code, no table) 1 - p.
/// ShouldSyncPhase (the two kept in step) is not used here.</item>
/// <item>BezierBlendAsset: its Samples at p, in straight steps from one to the next, 1 after the last (0x142b70c80).</item>
/// <item>TimeScaleBlendAsset and anything else: p (TimeScaleBlend's per-joint WeightCurves are not read).</item>
/// </list>
/// </summary>
public sealed class FaithBlend
{
	public string Name, Type; public float Ticks; public int Curve = -1; public float[] Samples;

	/// <summary>The weight of the pose blended into, at progress p (0..1).</summary>
	public float In( float p )
	{
		p = Math.Clamp( p, 0, 1 );
		if ( Type == "BlendCurveAsset" ) return Curve is >= 0 and <= 2 ? 1 - Table( Out[Curve], p ) : p;
		if ( Type == "BezierBlendAsset" && Samples is { Length: > 0 } s )
		{
			// as 0x142b70c80: i = (int)(n p); between sample i and i + 1 (1 past the last)
			int n = s.Length, i = (int)(n * p); if ( i >= n ) return 1;
			float next = i < n - 1 ? s[i + 1] : 1, f = Math.Clamp( n * p - i, 0, 1 );
			return (1 - f) * s[i] + f * next;
		}
		return p;
	}

	static float Table( float[] t, float p )
	{
		// as 0x142b69780: i = (int)(20 p), straight from point i to i + 1
		float x = p * 20; int i = (int)x; if ( i >= 20 ) return t[20];
		float f = Math.Clamp( x - i, 0, 1 ); return (1 - f) * t[i] + f * t[i + 1];
	}

	/// <summary>The three tables, from the functions they hold (checked point by point against the game's).</summary>
	static readonly float[][] Out = Make();
	static float[][] Make()
	{
		var t = new float[3][]; for ( int k = 0; k < 3; k++ ) t[k] = new float[21];
		for ( int i = 0; i <= 20; i++ )
		{
			float p = i / 20f;
			t[0][i] = MathF.Cos( p * MathF.PI / 2 );
			t[1][i] = i == 0 ? 1 : i == 20 ? 0 : 1 / (1 + MathF.Exp( 8 * (p - 0.5f) ));
			t[2][i] = 1 - MathF.Sin( p * MathF.PI / 2 );
		}
		t[0][20] = 0; return t;
	}

	static readonly Dictionary<Guid, FaithBlend> read = new();

	/// <summary>The blend asset with this id (its type's fields, BlendTime from IBlendAsset under it); null if none.</summary>
	public static FaithBlend Read( AntPackage p, Guid id )
	{
		if ( id == default ) return null;
		lock ( read ) if ( read.TryGetValue( id, out var had ) ) return had;
		var a = p.Find( id ); if ( !a.Valid ) return null;
		var b = new FaithBlend { Name = a.String( "__name" ), Type = a.TypeName };
		for ( var up = a; up.Valid; up = up.Base ) if ( up.TypeName == "IBlendAsset" ) { b.Ticks = up.Float( "BlendTime" ); break; }
		if ( b.Type == "BlendCurveAsset" ) b.Curve = a.Int( "CurveType" );
		if ( b.Type == "BezierBlendAsset" ) b.Samples = a.Floats( "Samples" );
		lock ( read ) read[id] = b;
		return b;
	}

	public override string ToString() => $"{Type?.Replace( "Asset", "" )} {Ticks:0}" + (Curve >= 0 ? $" curve {Curve}" : "") + (Samples is { Length: > 0 } ? $" {Samples.Length} samples" : "");
}

/// <summary>
/// The state flows' transitions (StateFlowTransitionAsset: From and To nodes, the window they leave in, their OverrideBlend), to find the
/// blend of a change of node. Where a transition has no OverrideBlend the window's own BlendAsset (on the sequence left) is the blend.
/// </summary>
public static class FaithBlends
{
	public readonly record struct Transition( string From, string To, string Window, FaithBlend Override );
	static Dictionary<(string, string), List<Transition>> byNodes = new(); static string[] conduits = [];
	public static int Count => byNodes.Values.Sum( l => l.Count );

	public static void Read( AntPackage p )
	{
		var all = new Dictionary<(string, string), List<Transition>>();
		string Name( Guid g ) => g == default ? null : p.Find( g ) is { Valid: true } o ? o.String( "__name" ) : null;
		foreach ( var name in p.Names( "StateFlowTransitionAsset" ).ToList() )
		{
			var t = p.Find( "StateFlowTransitionAsset", name ); if ( !t.Valid ) continue;
			string from = Name( t.Guid( "From" ) ), to = Name( t.Guid( "To" ) ); if ( from is null || to is null ) continue;
			if ( t.Guids( "ConditionsRequiredTrue" ).Any( g => Name( g ) == "Constant.False" ) ) continue;   // never taken (CrouchConduit -> Crouch Node)
			var tr = new Transition( from, to, Name( t.Guid( "BranchWindowTypeAsset" ) ), FaithBlend.Read( p, t.Guid( "OverrideBlend" ) ) );
			if ( !all.TryGetValue( (from, to), out var list ) ) all[(from, to)] = list = new();
			list.Add( tr );
		}
		byNodes = all; conduits = all.Keys.SelectMany( k => new[] { k.Item1, k.Item2 } ).Where( n => n.Contains( "Conduit" ) ).Distinct().ToArray();
	}

	/// <summary>
	/// The blend from one node to another (either list outer first, as GameNodesNow gives them; the innermost pair that has a transition wins):
	/// its OverrideBlend, else the window's blend on the sequence left. Null where the data has none (the caller's own then).
	/// </summary>
	public static FaithBlend Between( IReadOnlyList<string> from, IReadOnlyList<string> to, Func<string, FaithBlend> windowBlend )
	{
		if ( from is null || to is null ) return null;
		FaithBlend Of( List<Transition> list )
		{
			foreach ( var t in list ) if ( t.Override is { } o ) return o;
			foreach ( var t in list ) if ( t.Window is { } w && windowBlend?.Invoke( w ) is { } wb ) return wb;
			return null;
		}
		for ( int i = from.Count - 1; i >= 0; i-- )
			for ( int j = to.Count - 1; j >= 0; j-- )
				if ( from[i] != to[j] && byNodes.TryGetValue( (from[i], to[j]), out var list ) ) return Of( list );
		// through a conduit (LandConduit, CrouchConduit ...: nodes that only pass on, in the same update): the blend of the step out of it
		for ( int i = from.Count - 1; i >= 0; i-- )
			for ( int j = to.Count - 1; j >= 0; j-- )
				foreach ( var c in conduits )
					if ( byNodes.ContainsKey( (from[i], c) ) && byNodes.TryGetValue( (c, to[j]), out var outOf ) ) return Of( outOf );
		return null;
	}
}
