using System;
using System.Linq;
using Sandbox;
using Sandbox.Mounting;

using Frostbite3.Base;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// A controller's spawn icon (user 2026-12-21): a square of one of the game's map documents, as it is. The Faith Controller: the right side of
/// document 20 (Faith). The Faith Controller (s&amp;box player): the empty left side of document 14, nobody in it, for whoever plays.
/// Sandbox does not take a picture for a mounted prefab: it renders the prefab (TextureLoader.ThumbLoader, then PrefabFile.LoadThumbnailAsync),
/// through the prefab's ThumbnailCamera if it has one. So the prefab carries a card with the picture, switched off, and a camera that sees
/// only the card; this switches the card on where the picture is rendered, in an editor scene, where only components that run in the
/// editor wake (Component.ShouldExecute). Built (PrefabBuilder: not an editor scene) and spawned in a game, the card stays off, and the
/// spawn menu's placement preview leaves switched-off parts out.
/// </summary>
[Alias( "Catalyst.CatalystSpawnIcon" )]
public sealed class CatalystSpawnIcon : Component, Component.ExecuteInEditor
{
	/// <summary>The card, off in the prefab.</summary>
	[Property] public GameObject Card { get; set; }

	/// <summary>The camera's field of view (ThumbnailCamera's own default) and its distance to the card, in units. Sized so the card fills the square.</summary>
	public const float FieldOfView = 15, Distance = 100;

	protected override void OnAwake()
	{
		if ( Scene.IsEditor && Card.IsValid() ) Card.Enabled = true;
	}

	/// <summary>Adds the card with this model on it, and the camera that frames it, to a prefab being built.</summary>
	public static void Add( GameObject root, Model card )
	{
		var holder = new GameObject( root, false, "spawn icon" ) { NetworkMode = NetworkMode.Never };
		var r = holder.AddComponent<ModelRenderer>(); r.Model = card; r.RenderType = ModelRenderer.ShadowRenderType.Off;
		var camera = new GameObject( root, true, "spawn icon camera" ) { NetworkMode = NetworkMode.Never }.AddComponent<ThumbnailCamera>();
		camera.FieldOfView = FieldOfView; camera.FitToBounds = false; camera.Padding = 0; camera.Zoom = 1; camera.Focus = Vector2.Zero;
		// the card is named after the component has woken, so nothing switches it on here
		root.AddComponent<CatalystSpawnIcon>().Card = holder;
	}
}

/// <summary>
/// The card: a square of a map document (ui/art/map/documents, 1920 by 1080), the right or the left one, full height, at the spawn icon's size
/// (256, PrefabFile.LoadThumbnailAsync), facing the camera of CatalystSpawnIcon and filling its view. Unlit (mec/picture.shader).
/// Loaded as mount://mec/faith/icon_*.vmdl.
/// </summary>
public sealed class SpawnIconLoader( string document, bool right ) : ResourceLoader<CatalystMount>
{
	public const string Shader = "shaders/mec/picture.shader";
	const int Side = 256;

	/// <summary>Kept for as long as the mount: a material does not keep its texture alive (bindless).</summary>
	Texture picture;

	protected override object Load()
	{
		using var page = TextureAssetLoader.Make( Host, document );
		if ( page is null || page.IsError ) throw new InvalidOperationException( "spawn icon: no " + document );
		using var whole = page.GetBitmap( 0 );
		int side = Math.Min( whole.Width, whole.Height );
		using var square = whole.Crop( new Rect( right ? whole.Width - side : 0, 0, side, side ) );
		using var small = square.Resize( Side, Side, true );
		picture = small.ToTexture( true );

		var material = Material.Create( "catalyst_icon_" + document[(document.LastIndexOf( '/' ) + 1)..], Shader );
		material.Set( "g_tPicture", picture );

		// camera at the origin looking along +X: +Y is the picture's left, +Z its top
		float half = Distance * MathF.Tan( FieldOfView.DegreeToRadian() * 0.5f );
		var corners = new[] { (new Vector3( Distance, half, half ), new Vector2( 0, 0 )), (new Vector3( Distance, -half, half ), new Vector2( 1, 0 )),
			(new Vector3( Distance, -half, -half ), new Vector2( 1, 1 )), (new Vector3( Distance, half, -half ), new Vector2( 0, 1 )) };
		var vertices = corners.Select( c => new MeshSetModelLoader.Vertex { Position = c.Item1, Normal = Vector3.Backward, Tangent = new Vector4( 0, -1, 0, 1 ), TexCoord = c.Item2, Color = new Color32( 255, 255, 255, 255 ) } ).ToArray();
		var mesh = new Mesh( Path, material );
		mesh.CreateVertexBuffer( vertices.Length, vertices.AsSpan() ); mesh.CreateIndexBuffer( 6, new[] { 0, 1, 2, 0, 2, 3 }.AsSpan() );
		mesh.Bounds = new BBox( new Vector3( Distance - 1, -half, -half ), new Vector3( Distance + 1, half, half ) );
		return Model.Builder.WithName( Path ).AddMesh( mesh ).Create();
	}

	const float Distance = CatalystSpawnIcon.Distance, FieldOfView = CatalystSpawnIcon.FieldOfView;
}
