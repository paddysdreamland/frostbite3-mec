using System.Numerics;
using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

/// <summary>Catalyst's crowds: the node network, the flows over it, and what links them (CrowdPlacementBoidsEntityData, SwarmBlueprint, CrowdBoidsSettings).</summary>
static class CrowdSurvey
{
	public static void Run( FrostbiteFileSystem fs )
	{
		fs.BuildGuidIndex();
		const string level = "levels/sp/sp_maincity/sp_maincity"; var nodes = fs.ReadEbx( level + "/layer31_crowds" ); var flows = fs.ReadEbx( level + "/layer32_crowds_schematic" );
		// who links to these two partitions?
		foreach ( var name in fs.Ebx.Keys.Where( k => k.StartsWith( "levels/sp/sp_maincity/", StringComparison.OrdinalIgnoreCase ) ) )
		{
			if ( name.Contains( "layer31_crowds" ) || name.Contains( "layer32_crowds" ) ) continue;
			EbxPartition p; try { p = fs.ReadEbx( name ); } catch { continue; }
			foreach ( var kind in new[] { "LinkConnections", "PropertyConnections", "EventConnections" } )
			{
				var hits = p.Objects.SelectMany( o => o.List( kind ) ).OfType<EbxObject>().Where( l => Side( l, "Source" ) || Side( l, "Target" ) ).ToList();
				if ( hits.Count == 0 ) continue;
				Console.WriteLine( $"{name}: {hits.Count} {kind}" );
				foreach ( var g in hits.GroupBy( l => $"{Kind( fs, p, l["Source"] )} [{l["SourceFieldId"] ?? (l["SourceEvent"] as EbxObject)?["Id"]}] -> {Kind( fs, p, l["Target"] )} [{l["TargetFieldId"] ?? (l["TargetEvent"] as EbxObject)?["Id"]}]" ).OrderByDescending( g => g.Count() ).Take( 25 ) ) Console.WriteLine( $"    {g.Count(),5} {g.Key}" );
			}
		}
		bool Side( EbxObject l, string side ) => l[side] is EbxPointer e && (e.FileGuid == nodes.FileGuid || e.FileGuid == flows.FileGuid);
	}
	static string Kind( FrostbiteFileSystem fs, EbxPartition own, object o )
	{
		if ( own.Resolve( o ) is { } i ) return i.Type; if ( o is not EbxPointer p ) return o?.ToString() ?? "null"; if ( !fs.EbxByGuid.TryGetValue( p.FileGuid, out var n ) ) return "?" + p.FileGuid;
		var part = fs.ReadEbx( n ); var x = part.Objects.FirstOrDefault( z => z.InstanceGuid == p.InstanceGuid ); return $"{n[(n.LastIndexOf( '/' ) + 1)..]}:{x?.Type}";
	}
}
