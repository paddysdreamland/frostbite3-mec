using Frostbite3.Formats;
using Frostbite3.MirrorsEdgeCatalyst.Data;

/// <summary>Every object type matching a pattern, over all EBX: how many, in how many files, and which files have most.</summary>
static class ObjectTypes
{
	public static void Run( FrostbiteFileSystem fs, string pattern )
	{
		var rx = new System.Text.RegularExpressions.Regex( pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase ); var found = new Dictionary<string, Dictionary<string, int>>();
		foreach ( var (name, e) in fs.Ebx )
		{
			EbxPartition p; try { p = EbxReader.Read( fs.Read( e ) ); } catch { continue; }
			foreach ( var o in p.Objects ) if ( rx.IsMatch( o.Type ) ) { if ( !found.TryGetValue( o.Type, out var d ) ) found[o.Type] = d = new(); d[name] = d.GetValueOrDefault( name ) + 1; }
		}
		foreach ( var (type, files) in found.OrderByDescending( x => x.Value.Values.Sum() ) ) { Console.WriteLine( $"{type}: {files.Values.Sum()} in {files.Count} files" ); foreach ( var f in files.OrderByDescending( x => x.Value ).Take( 4 ) ) Console.WriteLine( $"      {f.Value,5} {f.Key}" ); }
	}
}
