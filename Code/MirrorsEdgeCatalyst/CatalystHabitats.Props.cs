using System;
using System.Collections.Generic;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

/// <summary>
/// What the lair's characters take in hand in an activity (Noah's coffee cup, Plastic's tablet): the timeline attaches the thing to a
/// bone (AttachTransformLayer: ParentBoneName, offset) while it plays, and otherwise it is where its prefab puts it. The level leaves
/// these out (<see cref="Levels.HabitatsHold"/>) and they are shown here instead. A look-at target an activity attaches to a bone
/// (Plastic looks at her tablet) follows the bone too.
/// </summary>
public sealed partial class CatalystHabitats
{
	/// <summary>Models by blueprint, as the level loads them.</summary>
	internal Func<string, System.Threading.Tasks.Task<Model>> Load;

	sealed class Prop { public LogicGraph.Node Thing; public GameObject Object; public Transform Rests; }
	readonly Dictionary<LogicGraph.Node, Prop> props = new();
	/// <summary>Things held on a bone this frame, by the thing: whose hand, which bone, how offset.</summary>
	readonly Dictionary<LogicGraph.Node, (Person Holder, string Bone, Transform Offset)> held = new();

	/// <summary>Everything a character's activities take in hand, where it rests until then.</summary>
	async System.Threading.Tasks.Task Props( Person person )
	{
		foreach ( var a in activities.Values.ToList() )
			foreach ( var h in a.Things )
			{
				if ( h.Holder is null || !person.Proxies.Contains( h.Holder ) || props.ContainsKey( h.Thing ) || h.Thing.Type is not ("ObjectReferenceObjectData" or "ReferenceObjectData") ) continue;
				if ( Graph.NameOf( h.Thing.Data["Blueprint"] ) is not { } blueprint || Load is null ) continue;
				var model = await Load( blueprint ); if ( !this.IsValid() ) return; if ( model is null || model.IsError || props.ContainsKey( h.Thing ) ) continue;
				var go = new GameObject( GameObject, true, blueprint[(blueprint.LastIndexOf( '/' ) + 1)..] ) { NetworkMode = NetworkMode.Never };
				var rests = CatalystLevel.ToTransform( Graph.Where( h.Thing ) ); go.WorldTransform = rests;
				var r = go.AddComponent<ModelRenderer>(); r.Model = model; LiftedMaterials.Settle( Mount, r );
				props[h.Thing] = new Prop { Thing = h.Thing, Object = go, Rests = rests };
			}
	}

	/// <summary>Which things the playing activities hold now, and on whom.</summary>
	void Holds()
	{
		held.Clear();
		foreach ( var (timeline, _) in Graph.Playing.OrderBy( p => Graph.Started.GetValueOrDefault( p.Key ) ) )
			foreach ( var h in ActivityOf( timeline ).Things )
				if ( people.FirstOrDefault( p => h.Holder is not null && p.Proxies.Contains( h.Holder ) && p.Body.IsValid() ) is { } who )
					held[h.Thing] = (who, h.Bone, CatalystLevel.ToTransform( h.Offset ).WithScale( 1 ));
	}

	/// <summary>A bone of a character in the world now, by name.</summary>
	static Transform? Bone( Person p, string name ) => p.Body.IsValid() && p.Body.Model?.Bones.GetBone( name ) is { } b && p.Body.SceneModel is { } m && m.IsValid() ? m.GetBoneWorldTransform( b.Index ) : null;

	/// <summary>After the pose is finished: in the hand that holds it, else at rest.</summary>
	void PlaceProps()
	{
		foreach ( var prop in props.Values )
		{
			if ( !prop.Object.IsValid() ) continue;
			if ( held.TryGetValue( prop.Thing, out var h ) && Bone( h.Holder, h.Bone ) is { } bone ) prop.Object.WorldTransform = bone.WithScale( 1 ).ToWorld( h.Offset ).WithScale( prop.Rests.Scale );
			else prop.Object.WorldTransform = prop.Rests;
		}
	}

	/// <summary>A look-at target an activity holds on this character's bone (an awareness target on Plastic's hand): where it is now.</summary>
	Vector3? HeldTarget( Person person )
	{
		foreach ( var (thing, h) in held )
			if ( h.Holder == person && thing.Child?.Name is { } prefab && prefab.Contains( "awareness", StringComparison.OrdinalIgnoreCase ) && Bone( person, h.Bone ) is { } bone ) return bone.WithScale( 1 ).ToWorld( h.Offset ).Position;
		return null;
	}
}
