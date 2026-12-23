using System;
using System.Collections.Generic;

namespace Frostbite3.Base;

/// <summary>
/// Things that are expensive to make, found again for as long as somebody uses them and no longer: renderers hold their
/// models and materials, materials their textures, and the engine frees what nobody holds. s&amp;box's own loaders, and the tables
/// here before, kept everything that was ever loaded, so a walk through the city filled the video memory (user, 2026-12-16).
/// </summary>
sealed class WeakShelf<T> where T : class
{
	readonly Dictionary<string, WeakReference<T>> shelf = new( StringComparer.OrdinalIgnoreCase );
	int sinceSwept;

	public T Find( string key ) { lock ( shelf ) return shelf.TryGetValue( key, out var known ) && known.TryGetTarget( out var thing ) ? thing : null; }

	public T Put( string key, T thing )
	{
		if ( thing is null ) return null;
		lock ( shelf )
		{
			if ( ++sinceSwept > 1000 ) { sinceSwept = 0; foreach ( var (gone, _) in shelf.Where( x => !x.Value.TryGetTarget( out _ ) ).ToList() ) shelf.Remove( gone ); }
			shelf[key] = new( thing );
			return thing;
		}
	}

	public void Clear() { lock ( shelf ) shelf.Clear(); }
	public int Alive { get { lock ( shelf ) return shelf.Values.Count( x => x.TryGetTarget( out _ ) ); } }
}
