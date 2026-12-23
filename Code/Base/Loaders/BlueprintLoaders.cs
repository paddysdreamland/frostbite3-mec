using System;
using System.IO;
using Frostbite3.Formats;
using Sandbox;
using Sandbox.Mounting;

namespace Frostbite3.Base;

/// <summary>
/// An ObjectBlueprint as a model: its mesh, plus collision from its own Havok asset (the root
/// shape its queried RigidBodyData names). Fixed blueprints get static collision hulls; dynamic
/// ones get a body with the blueprint's mass. Loaded as mount://mec/&lt;blueprint&gt;.vmdl.
/// </summary>
public class BlueprintModelLoader( string blueprint ) : ResourceLoader<GameMount>
{
	protected override object Load() => Make( Host, blueprint, Path );

	/// <summary>
	/// The model itself, which nobody here keeps (GameMount.LoadModel). With <paramref name="pieces"/> a fixed object's collision
	/// is split by material, so that gravel on a concrete roof sounds like it. Only for what goes into a collider: s&amp;box
	/// gives a surface to a body and not to a hull, and a Prop would let the bodies fall apart.
	/// </summary>
	/// <param name="mirror">A copy reflected across the model's Y, collision too (MeshSetModelLoader.AddRenderMeshes): for a mirrored placement.</param>
	internal static Model Make( GameMount host, string blueprint, string path, bool pieces = false, bool mirror = false )
	{
		var fs = host.Frostbite;
		var info = Blueprints.Resolve( fs, blueprint ) ?? throw new InvalidDataException( $"{blueprint} places no mesh" );

		var builder = Model.Builder.WithName( path ); var slots = new List<ModelSlot>();
		ClothData cloth = null;
		try { cloth = ClothData.Read( fs, blueprint ); } catch ( Exception ex ) { Log.Warning( $"Catalyst: {blueprint} stays still: {ex.Message}" ); }
		if ( mirror ) cloth = null;   // none of the game's mirrored placements is cloth
		var parts = cloth is null ? null : new List<ClothPart>();
		// No trace mesh here: it gives the model a physics part, so blueprints without Havok data
		// collided (and ones with it got the render mesh layered over their hulls). In the game, a
		// blueprint's collision and raycast shapes come only from its Havok asset.
		var (renderPositions, renderIndices) = info.MeshName is null ? (new(), new()) : MeshSetModelLoader.AddRenderMeshes( host, builder, info.MeshName, slots, parts, mirror: mirror );

		if ( info.HavokAsset is null ) // no collision in the game either: nothing to stand on or hit
		{
			var made = Variations.Remember( builder.Create(), info.MeshName, slots );
			if ( cloth is not null && parts.Sum( p => p.Vertices.Length ) >= cloth.Vertices.Length ) ClothModel.Remember( made, new() { Data = cloth, Parts = parts.ToArray(), Mesh = info.MeshName, Slots = slots, Host = host } );
			return made;
		}

		var havok = Blueprints.ReadHavok( fs, info.HavokAsset );
		var hulls = havok is not null && info.CollisionRootShapeIndex < havok.TopLevelShapes.Count
			? CollisionBuilder.Build( havok.TopLevelShapes[info.CollisionRootShapeIndex] ).Hulls
			: new List<CollisionHull>();

		var skin = RaycastSkin.Read( havok, info );
		float mass = info.IsFixed ? 0 : info.Mass > 0 ? info.Mass : 100f;
		var shapes = hulls.Select( h => h.Points.Select( p => MeshSetModelLoader.ToSbox( p ) * MeshSetModelLoader.MetresToUnits * (mirror ? new Vector3( 1, -1, 1 ) : Vector3.One) ).ToArray() ).ToList();
		if ( hulls.Count > 0 )
		{
			var materials = PhysicsMaterials.Of( havok, hulls, skin );
			if ( !pieces || !info.IsFixed )
			{
				// one for all of it: what most of it is made of
				float Size( int i ) { var size = BBox.FromPoints( shapes[i] ).Size; return size.x * size.y + size.y * size.z + size.z * size.x; }
				int main = Enumerable.Range( 0, hulls.Count ).GroupBy( i => materials[i] ).MaxBy( g => g.Sum( Size ) ).Key;
				Array.Fill( materials, main );
			}
			foreach ( var group in Enumerable.Range( 0, hulls.Count ).GroupBy( i => materials[i] ) )
			{
				var body = builder.AddBody( mass, host.GetSurface( group.Key ) );
				foreach ( int i in group ) body.AddHull( shapes[i].AsSpan() );
			}
		}

		// Compressed-mesh collision (large buildings) is not decoded yet: stand in with the render mesh.
		if ( hulls.Count == 0 && renderIndices.Count > 0 )
		{
			if ( info.IsFixed ) builder.AddCollisionMesh( renderPositions, renderIndices );
			else builder.AddBody( mass ).AddHull( renderPositions.ToArray().AsSpan() );
		}

		var model = builder.Create();
		host.ModelMade( model, skin );
		return Variations.Remember( model, info.MeshName, slots );
	}
}

/// <summary>
/// An ObjectBlueprint as a spawnable prefab: a Prop on the blueprint's model, static when the game
/// fixes it in place. For games that load mount://mec/&lt;blueprint&gt;.prefab; Sandbox's spawn menu
/// lists the blueprint *model* instead (it shows prefabs only by tag: npc, weapon...).
/// </summary>
public class BlueprintPrefabLoader( string blueprint, BlueprintModelLoader modelLoader, string title ) : ResourceLoader<GameMount>
{
	protected override async Task<object> LoadAsync()
	{
		var info = Blueprints.Resolve( Host.Frostbite, blueprint ) ?? throw new InvalidDataException( $"{blueprint} places no mesh" );
		if ( await modelLoader.GetOrCreate() is not Model { IsError: false } model )
			throw new InvalidDataException( $"{blueprint}: model failed to build" );

		var builder = new PrefabBuilder().WithName( Path )
			.WithMetadata( "Title", title )
			.WithMetadata( "Group", Host.Title )
			.WithMetadata( "PreviewModel", modelLoader.Path );

		using ( builder.Scope() )
		{
			Game.ActiveScene.Enabled = false; // as the official mounts do: build without running the scene
			var go = new GameObject( true, title ) { NetworkMode = NetworkMode.Object };
			var prop = go.AddComponent<Prop>();
			prop.Model = model;
			prop.IsStatic = info.HavokAsset is null || info.IsFixed;
		}

		return builder.Create();
	}
}
