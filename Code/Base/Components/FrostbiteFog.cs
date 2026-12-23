using System;
using Sandbox;

namespace Frostbite3.Base;

/// <summary>
/// Catalyst's aerial perspective and height fog over everything opaque, as Catalyst's engine fogs its deferred surfaces in
/// one pass. Transparent surfaces fog themselves in their own lifted shaders, the sky in mec/sky.shader; all with the
/// maths of mec/fog_common.slang and the CatalystFog_* values <see cref="CatalystLevel"/> sets on the scene.
///
/// It is one screen-filling triangle in the engine's overlay layer, so every camera gets it, the reflection captures too. The
/// place matters: the engine keeps the lit frame for screen-space reflections right after that layer, so as the post-process
/// this was until 2026-12-15 the fog came too late, and water reflected a city without it (user report).
/// </summary>
sealed class FrostbiteFog : IDisposable
{
	public const string Shader = "shaders/mec/fog.shader";
	SceneObject screen;

	public FrostbiteFog( Scene scene )
	{
		var everywhere = BBox.FromPositionAndSize( 0, 8_000_000 );
		var material = Material.Create( "catalyst_fog", Shader );
		// a material made at runtime does not take these from its shader, and without them this draws somewhere among the opaque objects
		foreach ( var flag in new[] { "overlay", "NoZPrepass", "DoNotCastShadows" } ) material.Attributes.Set( flag, 1 );
		var mesh = new Mesh( "catalyst_fog", material );
		mesh.CreateVertexBuffer( 3, new Vertex[] { new( new Vector3( -1, -1, 0 ) ), new( new Vector3( 3, -1, 0 ) ), new( new Vector3( -1, 3, 0 ) ) } );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = everywhere;
		screen = new SceneObject( scene.SceneWorld, Model.Builder.WithName( "catalyst_fog" ).AddMesh( mesh ).Create(), Transform.Zero ) { Bounds = everywhere };
		screen.Attributes.Set( "RenderOrder", 1_000_000 );   // over any other overlay: those want the fog too
		screen.Flags.CastShadows = false;
	}

	public bool Enabled { set { if ( screen.IsValid() ) screen.RenderingEnabled = value; } }

	public void Dispose() { screen?.Delete(); screen = null; }
}
