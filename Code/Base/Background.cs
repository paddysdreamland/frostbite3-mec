using System;
using System.Threading.Tasks;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// Work on another thread that is forgotten once it is done. s&amp;box's queue of jobs can keep hold of finished ones, and theirs
/// of everything they mention: a light or cloth job mentions the level, and so a city somebody had left long ago stayed in
/// memory behind one (found 2026-12-16).
/// </summary>
static class Background
{
	sealed class Job<T>( Func<T> work )
	{
		Func<T> work = work;
		public T Do() { var now = work; work = null; return now(); }
	}

	public static Task<T> Run<T>( Func<T> work ) => GameTask.RunInThreadAsync( new Job<T>( work ).Do );
	public static Task Run( Action work ) => GameTask.RunInThreadAsync( new Job<bool>( () => { work(); return true; } ).Do );
}
