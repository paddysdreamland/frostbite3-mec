using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.Formats;

/// <summary>
/// A table of the animation package that picks what is played by the states of the moment (ContextDatabaseAsset): a row for each sequence,
/// with a cell for every field in the order of the fields. A field is driven by a state (GameStateDriverAsset0) and is of a kind: a set of an
/// enumeration's values as bits (3), a stretch of a number (4 hard, 6 soft), a direction as its middle and how far to either side it reaches
/// (5 hard, 7 soft), a whole number (1, -1 any), or yes and no (0, 2 either).
/// <see cref="PickGame"/> is the game's own pick (scores, traced 2026-12-21). <see cref="Pick"/> / <see cref="PickBest"/> are the older
/// readings still used for the enemies' tables (first row that fits / nearest middles; first read for how enemies fall, 2026-12-18).
/// </summary>
public sealed class AntChoices
{
	/// <summary>A field: IntDefault is a soft field's weight class (kinds 6 and 7: 0 half, 1 whole, 2 double), IntMax a whole number's or bit set's
	/// size, AutoShift whether a bit set's state is an enumeration value (1 &lt;&lt; value), Metadata a field that is never matched.</summary>
	public sealed record Field( string Name, string State, int Kind, float Min, float Max, int Ordering = 0, int IntDefault = 0, int IntMax = 0, bool AutoShift = true, bool Metadata = false );
	public sealed record Row( string Sequence, float[] From, float[] To, int[] Bits );

	public readonly List<Field> Fields = new();
	public readonly List<Row> Rows = new();
	/// <summary>Each row's asset (in the order of <see cref="Rows"/>): a sequence, a chooser, another table or a pair.</summary>
	public readonly List<Guid> RowAssets = new();

	public static AntChoices Read( AntPackage p, string name )
	{
		var table = p.Find( "ContextDatabaseAsset", name ); if ( !table.Valid ) return null; var made = new AntChoices();
		foreach ( var f in table.Inside( "FieldDescriptionAssets" ) )
			made.Fields.Add( new( f.String( "FieldName" ), p.Find( f.Guid( "GameStateDriverAsset0" ) ) is { Valid: true } state ? state.String( "__name" ) : "", f.Int( "FieldType" ), f.Float( "FloatMin" ), f.Float( "FloatMax" ), f.Int( "Ordering" ),
				f.Int( "IntDefault" ), f.Int( "IntMax" ), f.Int( "AutoShiftEnumsForBitmap" ) != 0, f.Int( "IsMetadata" ) != 0 ) );
		foreach ( var entry in table.Inside( "EntryAssets" ) )
		{
			if ( p.Find( entry.Guid( "Asset" ) ) is not { Valid: true } what ) continue; var cells = entry.Inside( "Cells" );
			made.Rows.Add( new( what.String( "__name" ), cells.Select( c => c.Float( "Float0" ) ).ToArray(), cells.Select( c => c.Float( "Float1" ) ).ToArray(), cells.Select( c => c.Int( "Int0" ) ).ToArray() ) );
			made.RowAssets.Add( entry.Guid( "Asset" ) );
		}
		return made;
	}

	/// <summary>The sequence for the states as they are: the value of each by the state's name.</summary>
	public string Pick( Func<string, float> state ) => PickRow( state ) is int i and >= 0 ? Rows[i].Sequence : null;

	/// <summary>The first row that fits (its index), -1 for none.</summary>
	public int PickRow( Func<string, float> state )
	{
		var values = Fields.Select( f => state( Driver( f ) ) ).ToArray();
		for ( int r = 0; r < Rows.Count; r++ ) { var row = Rows[r]; if ( Fields.Select( ( f, i ) => i < row.Bits.Length && Fits( f, values[i], row.From[i], row.To[i], row.Bits[i] ) ).All( x => x ) ) return r; }
		return -1;
	}

	/// <summary>
	/// The sequence for the states as they are, where rows overlap: of the rows that fit, the one whose directions lie nearest their middles, each
	/// measured against how far it reaches. That is what the tables are made for: the start table's rows for a quarter and a half turn overlap, and
	/// picked so the switch comes at 45 and 135 degrees, as the clips' own turns have it; the first that fits would never give a half turn.
	/// </summary>
	public string PickBest( Func<string, float> state )
	{
		var values = Fields.Select( f => state( Driver( f ) ) ).ToArray(); string best = null; float score = float.MaxValue;
		foreach ( var row in Rows )
		{
			if ( !Fields.Select( ( f, i ) => i < row.Bits.Length && Fits( f, values[i], row.From[i], row.To[i], row.Bits[i] ) ).All( x => x ) ) continue;
			float s = 0; for ( int i = 0; i < Fields.Count; i++ ) if ( Fields[i].Kind == 5 ) s += MathF.Abs( MathF.IEEERemainder( values[i] - row.From[i], Round( Fields[i] ) ) ) / MathF.Max( row.To[i], 0.001f );
			if ( s < score - 0.0001f ) { score = s; best = row.Sequence; }
		}
		return best;
	}

	/// <summary>
	/// The state a field is matched with: its driver, except the deploy table's whole-number column called Weapon.Type, whose driver the data gives as
	/// Ai.Archetype - the game matches it with the weapon (Sub-Protectors draw the baton, the Shock Protector nothing: the user, 2026-12-19); how its
	/// animation runtime does that is not traced.
	/// </summary>
	static string Driver( Field f ) => f.Kind == 1 && f.Name == "Weapon.Type" ? "Weapon.Type" : f.State;

	/// <summary>The sequences of the rows that are for any of these values of a state that is a set of bits: those of some kinds of enemy.</summary>
	public IEnumerable<string> For( string state, int bits )
	{
		// the set of bits: a table may also have the same state as a plain number (the deploy table's Weapon.Type)
		int i = Fields.FindIndex( f => f.State == state && f.Kind == 3 ); if ( i < 0 ) i = Fields.FindIndex( f => f.State == state );
		return Rows.Where( r => i < 0 || i < r.Bits.Length && (r.Bits[i] & bits) != 0 ).Select( r => r.Sequence );
	}

	/// <summary>A whole turn in a direction field's own unit: radians mostly, degrees where its range says so (Ai.AimLeftRight, -180..180).</summary>
	static float Round( Field f ) => f.Max - f.Min > 7 ? f.Max - f.Min : 2 * MathF.PI;

	/// <summary>
	/// The game's pick for a plain table (traced 2026-12-21, FAITH_MAP 2m; checked against the game's own built IntoHangDatabase in a memory
	/// dump): every row is scored and the best wins, the first of equals; when every row scores 0 the first row is played, so a table never
	/// gives nothing. Field Ordering is never read. -1 only for a table without rows.
	/// </summary>
	public int PickGameRow( Func<string, float> state )
	{
		if ( Rows.Count == 0 ) return -1;
		var values = Fields.Select( f => state( Driver( f ) ) ).ToArray(); int best = -1, at = 0;
		for ( int r = 0; r < Rows.Count; r++ ) { int s = Score( Rows[r], values ); if ( s > best ) { best = s; at = r; } }
		LastScore = best; return at;
	}
	/// <summary>The sequence (or other row asset's name) <see cref="PickGameRow"/> gives; null only for a table without rows.</summary>
	public string PickGame( Func<string, float> state ) => PickGameRow( state ) is int i and >= 0 ? Rows[i].Sequence : null;
	/// <summary>The winning row's score in the last <see cref="PickGameRow"/> (255 = every field met, 0 = nothing fitted and the first row stood in).</summary>
	public int LastScore;

	/// <summary>
	/// A row's score (0..255) as the game makes it (0x142d07320; fields grouped by kind in 0x142d11070, cells written by 0x142d14310 / 14550 /
	/// 14950 / 14e30, query values 0x142d0d7f0 -> 0x142d15800): 255, set to 0 by any hard field that fails, lessened (never below 0) by each
	/// soft field by how far the value lies outside the row's stretch. Numbers are matched as bytes: (value - FloatMin) / (FloatMax - FloatMin)
	/// held to 0..1, times 255, + 0.49, cut. Kinds: 0 yes / no (row 2 = either); 1 and 2 a whole number (row -1 = any; IntMax gives its bytes);
	/// 3 a set of bits (any shared bit; the state is 1 &lt;&lt; value where AutoShiftEnumsForBitmap); 4 a stretch, hard (the value's byte within
	/// the row's two bytes); 5 a direction, hard (the bytes' distance round the circle under the row's reach, scaled to 128 and + 1: about half
	/// the written reach); 6 a stretch, soft (the bytes outside, halved / as they are / doubled by IntDefault 0 / 1 / 2, other IntDefaults not
	/// matched at all); 7 a direction, soft (the bytes past the reach, weighted as 6); 8 (three numbers, 0x142d05820) NOT DECODED: not matched.
	/// Metadata fields are never matched. A state that is a direction's second number (its own reach) is taken as 0, as for any plain number.
	/// </summary>
	public int Score( Row row, float[] values )
	{
		int s = 255;
		for ( int i = 0; i < Fields.Count && i < row.Bits.Length; i++ )
		{
			var f = Fields[i]; if ( f.Metadata ) continue; float v = values[i];
			switch ( f.Kind )
			{
				case 0: if ( row.Bits[i] != 2 && (row.Bits[i] != 0) != (v != 0) ) return 0; break;
				case 1: case 2:
				{
					if ( row.Bits[i] == -1 ) break; int q = (int)MathF.Round( v ), bytes = f.IntMax < 0x100 ? 1 : f.IntMax < 0x10000 ? 2 : f.IntMax <= 0xffffff ? 3 : 4;
					for ( int b = 0; b < bytes; b++ ) { int qb = q >> (8 * b) & 0xff, rb = row.Bits[i] >> (8 * b) & 0xff; if ( qb != 0xff && qb != rb ) return 0; }
					break;
				}
				case 3:
				{
					int q = f.AutoShift ? 1 << ((int)v & 31) : (int)v; long mask = ((long)1 << (8 * Math.Clamp( (f.IntMax + 7) / 8, 1, 4 ))) - 1;
					if ( (q & row.Bits[i] & mask) == 0 ) return 0; break;
				}
				case 4: if ( Outside( f, v, row.From[i], row.To[i] ) > 0 ) return 0; break;
				case 5: if ( Around( f, v, row.From[i] ) >= Math.Min( 255, Reach( f, row.To[i] ) + 1 ) ) return 0; break;
				case 6: if ( Weighted( Outside( f, v, row.From[i], row.To[i] ), f.IntDefault ) is int p6 && p6 >= 0 ) s = Math.Max( 0, s - p6 ); break;
				case 7: if ( Weighted( Math.Max( 0, Around( f, v, row.From[i] ) - Math.Min( 255, Reach( f, row.To[i] ) + 1 ) ), f.IntDefault ) is int p7 && p7 >= 0 ) s = Math.Max( 0, s - p7 ); break;
			}
		}
		return s;
	}

	/// <summary>A number as the table's byte: (v - FloatMin) / (FloatMax - FloatMin) held to 0..1, times 255, + 0.49, cut (0 for no stretch).</summary>
	public static int Quantize( Field f, float v )
	{
		float range = f.Max - f.Min; float t = MathF.Abs( range ) < 1.52588e-5f ? 0 : (v - f.Min) / range;
		t = t >= 0 ? MathF.Min( t, 1 ) : 0; return (int)(t * 255 + 0.49f) & 0xff;
	}
	/// <summary>How many bytes the value lies outside the row's two (0 inside or on them): the nearer one's distance.</summary>
	static int Outside( Field f, float v, float from, float to )
	{
		int q = Quantize( f, v ), a = Quantize( f, from ), b = Quantize( f, to );
		bool outside = q > a && q > b || q < a && q < b; return outside ? Math.Min( Math.Abs( q - a ), Math.Abs( q - b ) ) : 0;
	}
	/// <summary>Two directions' distance in bytes the short way round (0..128).</summary>
	static int Around( Field f, float v, float middle ) { int q = Quantize( f, v ), c = Quantize( f, middle ); return Math.Min( (byte)(c - q), (byte)(q - c) ); }
	/// <summary>A direction's reach as its byte: held to 0..(FloatMax - FloatMin), over that, times 128, + 0.49, cut.</summary>
	static int Reach( Field f, float reach ) { float range = f.Max - f.Min; if ( range <= 0 ) return 0; return (int)(Math.Clamp( reach, 0, range ) / range * 128 + 0.49f) & 0xff; }
	/// <summary>A soft field's bytes weighted by its class: 0 halved, 1 as they are, 2 doubled (held to 255); -1 for a class that is not matched.</summary>
	static int Weighted( int bytes, int weightClass ) => weightClass switch { 0 => bytes >> 1, 1 => bytes, 2 => bytes > 127 ? 255 : bytes * 2, _ => -1 };

	static bool Fits( Field f, float value, float from, float to, int bits ) => f.Kind switch
	{
		3 => value >= 0 && value < 32 && (bits >> (int)value & 1) != 0,
		4 or 6 => (f.Max > f.Min ? Math.Clamp( value, f.Min, f.Max ) : value) is var held && held >= from && held <= to,
		5 => MathF.Abs( MathF.IEEERemainder( value - from, Round( f ) ) ) <= to,
		// a whole number: Int0 itself, -1 for any (the path link and deploy tables)
		1 => bits == -1 || (int)MathF.Round( value ) == bits,
		// yes or no: 0 no, 1 yes, 2 either (CL_LocoMelee, CL_LocoIdleAttack, CL_LocoPathlinkContextDatabase use all three)
		_ => bits == 2 || (bits != 0) == (value != 0),
	};
}
