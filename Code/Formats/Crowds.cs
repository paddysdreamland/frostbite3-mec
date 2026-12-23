using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

// Inside the namespace on purpose: see MeshSet.cs.
using System.Numerics;

/// <summary>CrowdBoidsSettings: how the members of a crowd move. Metres, seconds, degrees.</summary>
public sealed class CrowdSettings
{
	public string Behaviour;                       // Cars, Pedestrians, Drones, Idle, Naive
	public Vector2 Speed;                          // each member's own, from this range
	public float Radius, TurningRate, Acceleration, Deceleration;
	/// <summary>Distance to the one ahead: at X a member goes no faster than that one, at Y at its own speed.</summary>
	public Vector2 Avoidance;
	public bool Avoids;
	/// <summary>AvoidanceSuppressDistance: members only mind each other this near to the camera (metres).</summary>
	public float SuppressDistance = float.MaxValue;
	/// <summary>How far beside the line a member keeps, in shares of the node's radius; negative is left.</summary>
	public Vector2 Side;
	public int SideSteps;                          // lanes in that range; 0: anywhere in it
	public float SideJitter;
}

/// <summary>BoidsNetworkNodeEntityData: a corner of the network. Where a flow can go from here is by index in the flow's own list.</summary>
public sealed class CrowdNode
{
	public Vector3 Position;
	public float Radius;
	public float TurningRate;                      // 0: the crowd's own
	public (int To, float Weight)[] Next = Array.Empty<(int, float)>();
	public float SpawnInterval, SpawnChance, DespawnChance;
	/// <summary>A traffic signal (IsTrafficSignal), and the seconds it is green for one way in and orange (TrafficGreenDuration, TrafficOrangeDuration).</summary>
	public bool Signal; public float Green, Orange;
	/// <summary>What stands in the way near it (Obstacles: BoidsObstacleData).</summary>
	public (Vector3 Position, float Radius)[] Obstacles = Array.Empty<(Vector3, float)>();
	/// <summary>Which way someone standing here looks: degrees from +Z towards +X, or null. Only set by hand where people stand.</summary>
	public float? Facing;
}

/// <summary>CrowdPlacementBoidsEntityData: one crowd on its part of the network, which always leads back to where it starts.</summary>
public sealed class CrowdFlow
{
	public string Crowd;                           // its SwarmBlueprint's name
	public CrowdSettings Settings;
	public CrowdNode[] Nodes;
	public int Members;
	public float CullDistance;
	public bool Enabled;
	/// <summary>What a member may look like: for each part of it, object blueprints by weight. Vehicles are "male".</summary>
	public List<(float Weight, string Blueprint)[]> Looks = new();
	public List<(float Weight, string Blueprint)[]> FemaleLooks = new();
	public float MaleProbability = 1;
	/// <summary>What people play: an ANT controller, on a skeleton (see <see cref="CrowdClips"/>).</summary>
	public (Guid Controller, string Skeleton) MaleClip, FemaleClip;
	/// <summary>From which distance on each lower level of detail is used, metres.</summary>
	public float[] LodDistances = Array.Empty<float>();
	public Vector2 Scale = Vector2.One;
	public Vector3 Min, Max;                       // the nodes' extent

	/// <summary>Solid models: cars, drones, boats. People are skinned and play one of Catalyst's animations.</summary>
	public bool Vehicles => MaleClip.Skeleton is null && FemaleClip.Skeleton is null;
	/// <summary>People who stand about, one at each node.</summary>
	public bool Stands => Settings.Behaviour == "Idle";
}

/// <summary>
/// Catalyst's crowds. The level's layers hold a network of nodes and the flows over it; the level's own partition links each
/// flow to its first node, and each crowd (a SwarmBlueprint placed in a layer) to its flows.
/// </summary>
public static class Crowds
{
	public static List<CrowdFlow> Read( FrostbiteFileSystem fs, string level )
	{
		var flows = new List<CrowdFlow>();
		if ( fs.ReadEbx( level ) is not { } world ) return flows;
		// an object is told apart by its instance, so every partition is parsed once
		var read = new Dictionary<Guid, EbxPartition>();
		EbxPartition Partition( Guid guid ) => read.TryGetValue( guid, out var p ) ? p : read[guid] = fs.ReadEbx( guid );
		(EbxObject Object, EbxPartition In) Far( object pointer )
		{
			if ( pointer is not EbxPointer { Kind: EbxPointerKind.External } q || Partition( q.FileGuid ) is not { } p ) return default;
			return (p.Objects.FirstOrDefault( o => o.InstanceGuid == q.InstanceGuid ), p);
		}

		var first = new List<(EbxObject Flow, EbxObject Node, EbxPartition Nodes)>(); var crowds = new Dictionary<EbxObject, string>();
		foreach ( var link in world.Objects.SelectMany( o => o.List( "LinkConnections" ) ).OfType<EbxObject>() )
		{
			var (a, _) = Far( link["Source"] ); var (b, inB) = Far( link["Target"] );
			if ( a?.Type == "CrowdPlacementBoidsEntityData" && b?.Type == "BoidsNetworkNodeEntityData" ) first.Add( (a, b, inB) );
			else if ( a?.Type == "ObjectReferenceObjectData" && b?.Type == "CrowdPlacementBoidsEntityData" && a["Blueprint"] is EbxPointer crowd && fs.EbxByGuid.TryGetValue( crowd.FileGuid, out var name ) ) crowds[b] = name;
		}

		var swarms = new Dictionary<string, ((Guid, string) Male, (Guid, string) Female, float[] Lods)>();
		((Guid, string) Male, (Guid, string) Female, float[] Lods) Swarm( string crowd )
		{
			if ( swarms.TryGetValue( crowd, out var known ) ) return known;
			known.Lods = [];
			if ( fs.ReadEbx( crowd ) is { } swarm )
			{
				foreach ( var c in CrowdClips.PlayedBy( fs, swarm ) ) if ( fs.Profile.WomansSkeleton( c.Skeleton ) ) known.Female = c; else known.Male = c;
				if ( swarm.Objects.FirstOrDefault( o => o.Type == "CrowdRenderComponentData" )?["LodGroup"] is EbxPointer group && fs.ReadEbx( group.FileGuid )?.Root is { } lods )
					known.Lods = Enumerable.Range( 1, 6 ).Select( i => F( lods, $"Lod{i}Distance" ) ).TakeWhile( x => x > 0 ).ToArray();
			}
			return swarms[crowd] = known;
		}
		List<(float, string)[]> Outfit( EbxObject outfit )
		{
			var all = new List<(float, string)[]>();
			foreach ( var slot in outfit?.List( "PartSlots" ).OfType<EbxObject>() ?? Enumerable.Empty<EbxObject>() )
			{
				var looks = new List<(float, string)>();
				foreach ( var part in slot.List( "Parts" ).OfType<EbxObject>() )
					if ( Far( part["Part"] ).Object?["Blueprint"] is EbxPointer look && fs.EbxByGuid.TryGetValue( look.FileGuid, out var blueprint ) && F( part, "Weight" ) is > 0 and var weight )
						looks.Add( (weight, blueprint) );
				if ( looks.Count > 0 ) all.Add( looks.ToArray() );
			}
			return all;
		}

		foreach ( var (data, start, partition) in first )
		{
			if ( Far( data["BoidsSettings"] ).Object is not { } settings || !crowds.TryGetValue( data, out var crowd ) ) continue;
			var flow = new CrowdFlow
			{
				Crowd = crowd[(crowd.LastIndexOf( '/' ) + 1)..], Settings = ReadSettings( settings ), Enabled = data.Get<bool>( "Enabled", true ), CullDistance = F( data, "CullDistance" ),
				Members = (int)MathF.Round( F( data, "MaxCrowdMembers" ) * F( data, "TargetSpawnedPercentage" ) / 100 ),
			};
			ReadNodes( flow, start, partition );
			(flow.MaleClip, flow.FemaleClip, flow.LodDistances) = Swarm( crowd );
			var (variation, _) = Far( data["VariationSettings"] );
			if ( variation is not null )
			{
				flow.Scale = new( F( variation, "MinUniformScale" ), F( variation, "MaxUniformScale" ) );
				flow.Looks = Outfit( variation.Get<EbxObject>( "MaleOutfit" ) ); flow.FemaleLooks = Outfit( variation.Get<EbxObject>( "FemaleOutfit" ) );
				// half and half is written even where there is only one outfit
				flow.MaleProbability = flow.FemaleLooks.Count == 0 ? 1 : flow.Looks.Count == 0 ? 0 : F( variation, "MaleProbability" );
			}
			// two flows of the same crowd on the same nodes are one stream, or they would drive through each other (one road in the city)
			var twin = flows.FirstOrDefault( f => f.Crowd == flow.Crowd && f.Enabled == flow.Enabled && f.Settings.Behaviour == flow.Settings.Behaviour && f.Settings.Speed == flow.Settings.Speed
				&& f.Nodes.Length == flow.Nodes.Length && f.Nodes.Select( n => n.Position ).ToHashSet().SetEquals( flow.Nodes.Select( n => n.Position ) ) );
			if ( twin is not null ) twin.Members += flow.Members;
			else flows.Add( flow );
		}
		return flows;
	}

	/// <summary>
	/// What someone in this outfit plays when standing about in the city: the controllers of the standing crowd next to the
	/// list of outfits it is in, or none.
	/// </summary>
	public static List<Guid> StandingClips( FrostbiteFileSystem fs, string blueprint )
	{
		var clips = new List<Guid>();
		foreach ( var settings in fs.EbxRootType.Where( x => x.Value == "CrowdVariationSettings" ).Select( x => x.Key ).OrderBy( x => x, StringComparer.Ordinal ) )
		{
			string folder = settings[..(settings.LastIndexOf( '/' ) + 1)];
			if ( fs.ReadEbx( settings )?.Root is not { } variation ) continue;
			bool worn = new[] { "MaleOutfit", "FemaleOutfit" }.SelectMany( o => variation.Get<EbxObject>( o )?.List( "PartSlots" ).OfType<EbxObject>() ?? [] ).SelectMany( s => s.List( "Parts" ).OfType<EbxObject>() )
				.Any( p => p["Part"] is EbxPointer { Kind: EbxPointerKind.External } part && fs.ReadEbx( part.FileGuid )?.Objects.FirstOrDefault( o => o.InstanceGuid == part.InstanceGuid )?["Blueprint"] is EbxPointer look
					&& fs.EbxByGuid.TryGetValue( look.FileGuid, out var name ) && name.Equals( blueprint, StringComparison.OrdinalIgnoreCase ) );
			if ( !worn ) continue;
			foreach ( var swarm in fs.EbxRootType.Where( x => x.Value == "SwarmBlueprint" && x.Key.StartsWith( folder, StringComparison.OrdinalIgnoreCase ) && x.Key.EndsWith( "_idle", StringComparison.OrdinalIgnoreCase ) ) )
				if ( fs.ReadEbx( swarm.Key ) is { } crowd ) clips.AddRange( CrowdClips.PlayedBy( fs, crowd ).Select( c => c.Controller ) );
		}
		return clips;
	}

	static float F( EbxObject o, string field ) => o[field] is { } v ? Convert.ToSingle( v ) : 0;
	static Vector3 V( object o ) => o is EbxObject v ? new( F( v, "x" ), F( v, "y" ), F( v, "z" ) ) : Vector3.Zero;
	static Vector2 V2( object o ) => o is EbxObject v ? new( F( v, "x" ), F( v, "y" ) ) : Vector2.Zero;

	static CrowdSettings ReadSettings( EbxObject s )
	{
		string behaviour = s["Behaviour"]?.ToString() ?? "";
		return new()
		{
			Behaviour = behaviour[(behaviour.LastIndexOf( '_' ) + 1)..], Speed = V2( s["SpeedRange"] ), Radius = F( s, "MemberRadius" ), TurningRate = F( s, "TurningRate" ),
			Acceleration = F( s, "MaxAcceleration" ), Deceleration = F( s, "MaxDeceleration" ), Avoidance = V2( s["AvoidanceDistance"] ), Avoids = s.Get<bool>( "AvoidanceEnabled" ), SuppressDistance = F( s, "AvoidanceSuppressDistance" ),
			Side = V2( s["SideOffsetRange"] ), SideSteps = (int)F( s, "SideOffsetDiscreteSteps" ), SideJitter = F( s, "SideOffsetJitter" ),
		};
	}

	/// <summary>All nodes a flow can reach from its first.</summary>
	static void ReadNodes( CrowdFlow flow, EbxObject start, EbxPartition p )
	{
		var order = new List<EbxObject> { start }; var index = new Dictionary<EbxObject, int> { [start] = 0 }; var nodes = new List<CrowdNode>();
		for ( int i = 0; i < order.Count; i++ )
		{
			var o = order[i]; var next = new List<(int, float)>();
			void Add( object pointer, float weight )
			{
				if ( p.Resolve( pointer ) is not { } to || weight <= 0 ) return;
				if ( !index.TryGetValue( to, out int n ) ) { index[to] = n = order.Count; order.Add( to ); }
				next.Add( (n, weight) );
			}
			foreach ( var c in o.List( "WeightedConnections" ).OfType<EbxObject>() ) Add( c["Target"], F( c, "Weight" ) );
			foreach ( var c in o.List( "Connections" ) ) Add( c, 3 );   // the weight nearly every weighted one has
			nodes.Add( new()
			{
				Position = V( o["Position"] ), Radius = F( o, "Radius" ), TurningRate = o.Get<bool>( "EnableOverrideTurningRate" ) ? F( o, "OverrideTurningRate" ) : 0, Next = next.ToArray(),
				SpawnInterval = F( o, "SpawnInterval" ), SpawnChance = F( o, "SpawnChance" ) / 100, DespawnChance = F( o, "DespawnChance" ) / 100,
				Facing = F( o, "Facing" ) is >= 0 and var facing ? facing : null,
				Signal = o.Get<bool>( "IsTrafficSignal" ), Green = F( o, "TrafficGreenDuration" ), Orange = F( o, "TrafficOrangeDuration" ),
				Obstacles = o.List( "Obstacles" ).Select( x => p.Resolve( x ) ?? x as EbxObject ).Where( x => x is not null ).Select( x => (V( x["Position"] ), F( x, "Radius" )) ).ToArray(),
			} );
		}
		flow.Nodes = nodes.ToArray();
		flow.Min = nodes.Select( n => n.Position ).Aggregate( Vector3.Min ); flow.Max = nodes.Select( n => n.Position ).Aggregate( Vector3.Max );
	}
}

/// <summary>A crowd's look for one person: of every part slot of its variation's male or female outfit, one part by the weights.</summary>
public static class CrowdLooks
{
	/// <summary>The meshes one person of a CrowdVariationSettings wears; empty if there is nothing for that sex.</summary>
	public static List<string> Dress( FrostbiteFileSystem fs, string variationSettings, bool female, Random random )
	{
		var meshes = new List<string>(); if ( fs.ReadEbx( variationSettings ) is not { Root: { } variation } ) return meshes;
		var read = new Dictionary<Guid, EbxPartition>();
		EbxObject Far( object pointer ) => pointer is EbxPointer { Kind: EbxPointerKind.External } q && (read.TryGetValue( q.FileGuid, out var p ) ? p : read[q.FileGuid] = fs.ReadEbx( q.FileGuid )) is { } part ? part.Objects.FirstOrDefault( o => o?.InstanceGuid == q.InstanceGuid ) : null;
		foreach ( var slot in variation.Get<EbxObject>( female ? "FemaleOutfit" : "MaleOutfit" )?.List( "PartSlots" ).OfType<EbxObject>() ?? [] )
		{
			var looks = new List<(float Weight, string Blueprint)>();
			foreach ( var part in slot.List( "Parts" ).OfType<EbxObject>() )
				if ( Far( part["Part"] )?["Blueprint"] is EbxPointer look && fs.EbxByGuid.TryGetValue( look.FileGuid, out var blueprint ) && Convert.ToSingle( part["Weight"] ?? 0f ) is > 0 and var weight ) looks.Add( (weight, blueprint) );
			if ( looks.Count == 0 ) continue;
			float pick = random.NextSingle() * looks.Sum( l => l.Weight ); var chosen = looks[^1].Blueprint;
			foreach ( var (w, b) in looks ) { if ( pick < w ) { chosen = b; break; } pick -= w; }
			if ( Blueprints.Resolve( fs, chosen )?.MeshName is { } mesh ) meshes.Add( mesh );
		}
		return meshes;
	}
}
