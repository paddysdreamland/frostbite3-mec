using System.Numerics;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

/// <summary>Every crowd flow with its crowd, its settings and the part of the network it can reach; then the settings, and what the members are made of.</summary>
static class CrowdFlows
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex(); var cache = new Dictionary<Guid, EbxPartition>();
		EbxPartition Part( Guid g ) => cache.TryGetValue( g, out var p ) ? p : cache[g] = fs.ReadEbx( g );
		EbxObject At( EbxPartition own, object o ) => own.Resolve( o ) ?? (o is EbxPointer { Kind: EbxPointerKind.External } e ? Part( e.FileGuid )?.Objects.FirstOrDefault( x => x.InstanceGuid == e.InstanceGuid ) : null);
		string Name( object o ) => o is EbxPointer { Kind: EbxPointerKind.External } e && fs.EbxByGuid.TryGetValue( e.FileGuid, out var n ) ? n[(n.LastIndexOf( '/' ) + 1)..] : "-";
		const string level = "levels/sp/sp_maincity/sp_maincity"; var nodes = Part( fs.ReadEbx( level + "/layer31_crowds" ).FileGuid ); var world = fs.ReadEbx( level );
		static Vector3 V( object o ) => o is EbxObject v ? new( v.Get<float>( "x" ), v.Get<float>( "y" ), v.Get<float>( "z" ) ) : default;
		var start = new Dictionary<EbxObject, EbxObject>(); var crowd = new Dictionary<EbxObject, string>();
		foreach ( var l in world.Objects.SelectMany( o => o.List( "LinkConnections" ) ).OfType<EbxObject>() )
		{
			var a = l["Source"] is EbxPointer { Kind: EbxPointerKind.External } ? At( world, l["Source"] ) : null; var b = l["Target"] is EbxPointer { Kind: EbxPointerKind.External } ? At( world, l["Target"] ) : null;
			if ( a?.Type == "CrowdPlacementBoidsEntityData" && b?.Type == "BoidsNetworkNodeEntityData" ) start[a] = b;
			if ( a?.Type == "ObjectReferenceObjectData" && b?.Type == "CrowdPlacementBoidsEntityData" ) crowd[b] = Name( a["Blueprint"] );
		}
		IEnumerable<EbxObject> Next( EbxObject n ) => n.List( "WeightedConnections" ).OfType<EbxObject>().Select( c => nodes.Resolve( c["Target"] ) ).Concat( n.List( "Connections" ).Select( nodes.Resolve ) ).Where( x => x is not null );
		var used = new HashSet<EbxObject>(); var rows = new List<(string Crowd, string Settings, int Max, float Cull, int Nodes, float Length, bool Loop, bool On, string Variation)>();
		foreach ( var (flow, first) in start )
		{
			var seen = new HashSet<EbxObject> { first }; var todo = new Stack<EbxObject>(); todo.Push( first ); float length = 0; bool loop = false;
			while ( todo.Count > 0 ) { var n = todo.Pop(); foreach ( var m in Next( n ) ) { length += Vector3.Distance( V( n["Position"] ), V( m["Position"] ) ); if ( m == first ) loop = true; if ( seen.Add( m ) ) todo.Push( m ); } }
			used.UnionWith( seen ); rows.Add( (crowd.GetValueOrDefault( flow, "?" ), Name( flow["BoidsSettings"] ), Convert.ToInt32( flow["MaxCrowdMembers"] ), Convert.ToSingle( flow["CullDistance"] ), seen.Count, length, loop, flow.Get<bool>( "Enabled" ), Name( flow["VariationSettings"] )) );
		}
		foreach ( var (flow, first) in start.Where( x => crowd.GetValueOrDefault( x.Key, "" ) is "carcrowd_01" or "dronescrowd_01" or "boatcrowd_01" or "dronescrowdnight_01" ).OrderBy( x => crowd[x.Key] ) )
		{
			var seen = new HashSet<EbxObject> { first }; var todo = new Queue<EbxObject>(); todo.Enqueue( first ); int edges = 0, back = 0, ends = 0, branch = 0, spawn = 0, despawn = 0, signal = 0, twoway = 0; var lens = new List<float>(); float steep = 0;
			while ( todo.Count > 0 ) { var n = todo.Dequeue(); var nx = Next( n ).ToList(); if ( nx.Count == 0 ) ends++; if ( nx.Count > 1 ) branch++; if ( Convert.ToSingle( n["SpawnInterval"] ) > 0 ) spawn++; if ( Convert.ToSingle( n["DespawnChance"] ) > 0 ) despawn++; if ( n.Get<bool>( "IsTrafficSignal" ) ) signal++; foreach ( var m in nx ) { edges++; if ( Next( m ).Contains( n ) ) twoway++; var d = V( m["Position"] ) - V( n["Position"] ); lens.Add( d.Length() ); steep = MathF.Max( steep, MathF.Abs( d.Y ) / MathF.Max( 0.1f, d.Length() ) ); if ( m == first ) back++; if ( seen.Add( m ) ) todo.Enqueue( m ); } }
			var lo = seen.Select( n => V( n["Position"] ) ).Aggregate( Vector3.Min ); var hi = seen.Select( n => V( n["Position"] ) ).Aggregate( Vector3.Max ); lens.Sort();
			Console.WriteLine( $"  {crowd[flow],-20} {Name( flow["BoidsSettings"] ),-34} max {flow["MaxCrowdMembers"],3} {flow["TargetSpawnedPercentage"],3}% on {flow["Enabled"]} cull {flow["CullDistance"]}: {seen.Count,3} nodes {edges,3} edges ({twoway} two-way), back to start {back}, ends {ends}, branches {branch}, spawn {spawn}, despawn {despawn}, signals {signal}; edge {lens[0]:0}-{lens[lens.Count / 2]:0}-{lens[^1]:0} m, {lens.Sum() / 1000:0.0} km, steep {steep:0.00}; x {lo.X:0}..{hi.X:0} y {lo.Y:0}..{hi.Y:0} z {lo.Z:0}..{hi.Z:0}" );
		}
		Console.WriteLine( $"{start.Count} flows, {used.Count} of {nodes.Objects.Count( o => o.Type == "BoidsNetworkNodeEntityData" )} nodes reached" );
		foreach ( var g in rows.GroupBy( r => r.Crowd ).OrderByDescending( g => g.Count() ) ) Console.WriteLine( $"{g.Key,-34} {g.Count(),4} flows ({g.Count( r => r.On )} on, {g.Count( r => r.Loop )} loops), up to {g.Sum( r => r.Max )} members, {g.Sum( r => r.Length ) / 1000:0.0} km, seen from {g.Min( r => r.Cull ):0}-{g.Max( r => r.Cull ):0} m; settings {string.Join( ", ", g.GroupBy( r => r.Settings ).Select( x => $"{x.Key} x{x.Count()}" ) )}; variations {string.Join( ", ", g.Select( r => r.Variation ).Distinct() )}" );
		var all = nodes.Objects.Where( o => o.Type == "BoidsNetworkNodeEntityData" ).ToList(); string Range( string f ) => string.Join( " ", all.GroupBy( n => Convert.ToString( n[f], System.Globalization.CultureInfo.InvariantCulture ) ).OrderByDescending( g => g.Count() ).Take( 6 ).Select( g => $"{g.Key} x{g.Count()}" ) );
		foreach ( var f in new[] { "Facing", "Radius", "SpawnInterval", "SpawnChance", "DespawnChance", "IsTrafficSignal", "EnableOverrideTurningRate", "OverrideTurningRate", "TrafficGreenDuration" } ) Console.WriteLine( $"   {f}: {Range( f )}" );
		Console.WriteLine( $"   branches {all.Count( n => Next( n ).Count() > 1 )}, dead ends {all.Count( n => !Next( n ).Any() )}, obstacles {all.Count( n => n.List( "Obstacles" ).Count > 0 )}, plain connections {all.Count( n => n.List( "Connections" ).Count > 0 )}" );
		foreach ( var n in fs.Ebx.Keys.Where( k => k.Contains( "boidssettings" ) ) ) { var o = fs.ReadEbx( n ).Root; Console.WriteLine( $"{n[(n.LastIndexOf( '/' ) + 1)..],-44} {o["Behaviour"]} speed {V2( o["SpeedRange"] )} r {o["MemberRadius"]} turn {o["TurningRate"]} acc {o["MaxAcceleration"]}/{o["MaxDeceleration"]} avoid {V2( o["AvoidanceDistance"] )} ({o["AvoidanceEnabled"]}) side {V2( o["SideOffsetRange"] )} in {o["SideOffsetDiscreteSteps"]} +-{o["SideOffsetJitter"]}" ); }
		static string V2( object o ) => o is EbxObject v ? $"{v["x"]}-{v["y"]}" : "-";
		Console.WriteLine();
		foreach ( var n in fs.Ebx.Keys.Where( k => fs.EbxRootType.GetValueOrDefault( k ) == "CrowdAppearanceItemData" ) ) { var p = fs.ReadEbx( n ); Console.WriteLine( $"{n["levels/sp/sp_maincity/crowds/".Length..]}: " + string.Join( "; ", p.Objects.SelectMany( o => o.Fields ).SelectMany( f => f.Value is List<object> l ? l.Select( x => (f.Key, x) ) : new[] { (f.Key, f.Value) } ).Where( f => f.Item2 is EbxPointer { Kind: EbxPointerKind.External } ).Select( f => $"{f.Item1}={Name( f.Item2 )}:{fs.EbxRootType.GetValueOrDefault( fs.EbxByGuid.GetValueOrDefault( ((EbxPointer)f.Item2).FileGuid, "" ) )}" ).Distinct() ) ); }
	}
}
