using System;
using System.Linq;
using Frostbite3.Formats;
using Frostbite3.Base;
using Frostbite3.MirrorsEdgeCatalyst.Data;
using Sandbox;

namespace Frostbite3.MirrorsEdgeCatalyst;

// What is heard of it. The animations say when, by the marks the game's own have (ClipMoment), and the game's wiring says what
// (CharacterSounds); every machine goes by what it sees playing, so nothing of it is sent. Only words are, as they are chosen.
public sealed partial class CatalystEnemy
{
	/// <summary>The weapon as it is carried, and as it is in a fight.</summary>
	[Property] public Model WeaponClosed { get; set; }
	[Property] public Model WeaponDrawn { get; set; }

	CatalystMount heardOf; Dictionary<string, MotionClip> moves; string voice, heardClip; int heardTurn = -1; float heardAt; FrostbiteOneShots.Shot mouth; bool falls, words;
	/// <summary>It is in the middle of a sentence.</summary>
	bool Talks => words && mouth is { Over: false };

	FrostbiteOneShots Ears => Scene.GetSystem<FrostbiteOneShots>();
	/// <summary>A projection weighs nothing: what is heard of it is in its effects, and nothing else is wired up for it.</summary>
	bool Silent => made?.Echo is not null;
	Func<Vector3?> From( string bone, float up = 0 ) { var b = Renderer.Model?.Bones.GetBone( bone ); var r = Renderer; return () => r.IsValid() && b is not null && r.TryGetBoneTransform( b, out var t ) ? t.Position + Vector3.Up * up : null; }

	void Hear()
	{
		if ( Application.IsHeadless || Clip is null || !Renderer.IsValid() || !Renderer.SceneModel.IsValid() ) return;
		if ( moves is null )
		{
			if ( Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) is not CatalystMount { Frostbite: not null } host || EnemyKind.Read( host.Frostbite, Template ) is not { } k ) return;
			heardOf = host; Scene.GetSystem<CatalystEffects>()?.Ready( host ); moves = EnemyClips.Of( host, EnemyClips.Family( k.Type ) );
			PutOn( k );
			// who it is stays the same for everybody: it goes by its id
			var voices = CharacterSounds.Voices( host.Frostbite, Template ); voice = voices.Count == 0 ? null : voices[(int)(GameObject.Id.GetHashCode() & 0x7FFFFFFF) % voices.Count];
		}
		if ( Weapon.IsValid() && WeaponClosed is not null && WeaponDrawn is not null && Weapon.Model != (Armed ? WeaponDrawn : WeaponClosed) ) { Weapon.Model = Armed ? WeaponDrawn : WeaponClosed; LiftedMaterials.Settle( heardOf, Weapon ); }

		Wears(); Cracks(); Glows();
		if ( !moves.TryGetValue( Clip, out var clip ) ) return; float now = Renderer.Sequence.Time;
		if ( heardClip != Clip || heardTurn != Turns )
		{
			if ( now > 0.4f && clip.Duration > 0.5f && heardClip is not null ) return;      // the one before is still playing
			(heardClip, heardTurn, heardAt) = (Clip, Turns, -0.01f);
			if ( (Clip.Contains( "_Stumble" ) || Clip.Contains( "_FromBehind_" )) && cried > 0.4f ) Cries( -1 );
		}
		bool round = now < heardAt - 0.05f;
		foreach ( var m in clip.Moments ) if ( m.At > heardAt && (round || m.At <= now) || round && m.At <= now ) Happens( m );
		heardAt = now;

		// the short cry of somebody who falls, from five metres a second on (CompareFloat of ai_character_audio_prefab)
		if ( !IsAirborne ) falls = false; else if ( !falls && !Silent && -drop.z > 5 * Metre * Heavier ) { falls = true; mouth?.Stop(); mouth = Ears?.Play( heardOf, "me_sound/character/ai/me_ai_emote_fallingshort", SoundGraph.Start, From( "Head" ) ); }
	}

	void Happens( ClipMoment m )
	{
		if ( m.Name is "FootPlantLeft" or "FootPlantRight" ) { Tread( m.Name == "FootPlantLeft" ); return; }
		// dust only comes off the hard ones, but for a projection, whose material has both
		if ( m.Name == "AIHitWall" || m.Name == "AIHitWallLight" && made?.Moves.ContainsKey( "AIHitWallLight" ) == true ) AtWall(); if ( m.Name is "AICollisionWall" or "AIintoAICollisionLight" or "AIintoAICollisionHeavy" or "AIThrownFoley" && cried > 0.4f ) Cries( -1 ); if ( m.Name == "BoneBreak" ) Utter( "emote_impactpain" ); if ( m.Name == "AI_Helmet_Break" ) { foreach ( var w in wears ) if ( w.IsValid() ) w.Break(); Dark(); }
		if ( m.Name == "Query.DropCurrentWeapon" ) { if ( !m.OnlyDead && Clip.EndsWith( "_Death" ) ) LetGo(); return; }
		if ( Silent ) return;
		// a Sentinel grunts with each of his blows, and so does a gunman with the butt of his gun; the others once when they begin
		bool fists = family == "Sentinel" || Clip.StartsWith( "Sentinel_" ) || made?.Gun is not null; if ( fists && (m.Name == "ThrowPunch" || m.Name.StartsWith( "Swoosh" )) && !Talks ) Utter( "emote_melee", "emote_meleerecoverybreath" );
		if ( m.Name == "AI.Attack.Swinging" ) { Ears?.Play( heardOf, CharacterSounds.AttackRustle, SoundGraph.Start, From( "Spine2" ) ); if ( !fists && !Talks ) Utter( "emote_melee", "emote_meleerecoverybreath" ); return; }
		if ( heardOf.CharacterSounds.ByMoment.TryGetValue( m.Id, out var wired ) ) foreach ( var (patch, what) in wired ) Ears?.Play( heardOf, patch, what, From( m.Name.Contains( "Baton" ) ? "RightHand" : "Spine2" ) );
	}

	/// <summary>
	/// A step. They have their own for every floor, and what they wear rattles with it (AI_Armoured_Movement); which floor it is, is told by the
	/// game's number for it. Elsewhere than in the city it is told by the kind of floor.
	/// </summary>
	void Tread( bool left )
	{
		if ( Scene is null || !Scene.IsValid() ) return;       // it is being cleared away
		var at = WorldPosition; var tr = Scene.Trace.Ray( at + Vector3.Up * 10, at - Vector3.Up * 12 ).IgnoreGameObjectHierarchy( GameObject ).WithoutTags( "trigger", "npc", "player", "ragdoll", "debris" ).Run(); if ( !tr.Hit ) return;
		float speed = Clip.Contains( "Run" ) ? 4.5f : Clip.Contains( "Jog" ) ? 3 : 1.3f;
		if ( !Silent ) Ears?.Play( heardOf, CharacterSounds.Steps, CharacterSounds.Step, From( left ? "LeftFoot" : "RightFoot" ), 0, speed, [(CharacterSounds.Floor, SurfaceLoader.Number( tr.Surface ))] );
		// the floor lights up under a projection's feet
		if ( made?.Moves.GetValueOrDefault( left ? "FootPlantLeft" : "FootPlantRight" ) is > 0 and var foot ) Scene.GetSystem<CatalystEffects>()?.Meet( heardOf, foot, SurfaceLoader.Material( tr.Surface ), tr.HitPosition, tr.Normal );
	}

	TimeSince cried = 100;
	/// <summary>
	/// Every blow knocks a sound out of it and a cry, which goes by what it was hit on (aivo_emotes): the face, the body or the throat. And
	/// the breath it gets back after that.
	/// </summary>
	void Cries( int zone )
	{
		if ( heardOf is null || Silent ) return; cried = 0; Ears?.Play( heardOf, "me_sound/character/ai/ai_impact_stumble_patch", SoundGraph.Start, From( "Spine2" ) );
		int on = zone < 0 ? 3 : ZoneOf( zone ).Sound; Utter( on <= 1 ? "emote_impactface" : on == 6 ? "emote_impactchoke" : "emote_impactbody", "emote_impactrecoverybreath" );
	}
	/// <summary>Shot: it cries out as well. An Echo has no voice: it flares up and crackles as it does under a blow, which is ours, as nobody shoots at them in the game.</summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	void Shout( Vector3 at, Vector3 way )
	{
		if ( Application.IsHeadless || !Renderer.IsValid() || !Renderer.SceneModel.IsValid() ) return; int zone = Part( at ).Zone; if ( cried > 0.25f ) Cries( zone );
		if ( !echo.IsValid() || zone < 0 || flared < 0.15f || heardOf is not { Frostbite: not null } host ) return; flared = 0; echo.Struck();
		Scene.GetSystem<CatalystEffects>()?.Meet( host, CatalystImpacts.Blow, ZoneOf( zone ).Material, at, way );
	}
	TimeSince flared = 100;

	/// <summary>Everybody has one mouth: what comes next ends what was said. Pain does so with words too, the breath for a swing does not.</summary>
	void Utter( string what, string then = null, float after = 0, bool speaks = false )
	{
		if ( voice is null || heardOf is null ) return; var head = From( "Head" ); var (host, wave) = (heardOf, voice); var before = mouth; FrostbiteOneShots.Shot own = null; words = speaks;
		SoundGraph.Part Through( string said ) => Rules?.Patches.GetValueOrDefault( said.Contains( "breath" ) ? "me_sound/vo/vo_ai_breath" : "me_sound/vo/vo_ai_emotes" );
		own = mouth = Ears?.Say( host, wave + what, head, then is null ? null : () => { if ( this.IsValid() && mouth == own ) mouth = Ears?.Say( host, wave + then, head, null, 0, Through( then ) ); }, after, Through( what ) );
		if ( own is not null && after > 0 ) own.Before = before; else before?.Stop();
	}

	// ---- words: which there are and who may say them is CatalystVoices'; here is what gives rise to them, as VO_AutoTriggers_AI has it wired

	internal VoiceRules Rules => (heardOf ?? mount ?? Sandbox.Mounting.Directory.Get( CatalystMount.MountIdent ) as CatalystMount) is { Frostbite: not null } m ? m.VoiceRules : null;
	/// <summary>Of krugersec01 it is 1: every line has its recordings by that number.</summary>
	internal int VoiceNumber => voice is null ? -1 : int.TryParse( voice[(voice.IndexOf( "krugersec" ) + 9)..][..2], out int n ) ? n : -1;
	/// <summary>It groans or breathes, which no words of less weight interrupt.</summary>
	internal bool Moans => !words && mouth is { Over: false };
	internal bool HasSaid( FrostbiteOneShots.Shot shot ) => mouth == shot;

	/// <summary>Has it say something, for everybody to hear. Returns what is heard of it here, which tells when it is over.</summary>
	internal FrostbiteOneShots.Shot Voices( string wave, string through, float after ) { mouth = null; Speak( wave, through, after ); return mouth; }
	[Rpc.Broadcast( NetFlags.HostOnly )]
	void Speak( string wave, string through, float after )
	{
		if ( heardOf is null ) return; mouth?.Stop(); words = true; mouth = Ears?.Say( heardOf, wave, From( "Head" ), null, after, through is null ? null : Rules?.Patches.GetValueOrDefault( through ) );
	}

	/// <summary>Somebody has something more important to say.</summary>
	[Rpc.Broadcast( NetFlags.HostOnly )] internal void Hush() { if ( Talks ) mouth.Stop(); }

	CatalystVoices Words => Scene.GetSystem<CatalystVoices>();
	/// <summary>The nearest of its own within thirty metres (CloseFriendMaxDistance).</summary>
	internal CatalystEnemy Friend => Scene.GetAllComponents<CatalystEnemy>().Where( e => e != this && e.Health >= 1 && e.WorldPosition.Distance( WorldPosition ) < 30 * Metre ).OrderBy( e => e.WorldPosition.DistanceSquared( WorldPosition ) ).FirstOrDefault();

	/// <summary>Who has struck one of them before is known to all. In the game it is how far the story has got.</summary>
	static readonly HashSet<string> wanted = new(); static string Papers( GameObject who ) => who.Network.Owner is { } owner ? owner.SteamId.ToString() : who.Id.ToString();
	/// <summary>Whether they are somewhere nobody may be: that is every roof there is (the user, 2026-12-17).</summary>
	const bool Trespasses = true;

	Vector3 calledAt; TimeSince spotted = 100, idles; TimeUntil chats; bool searched;

	/// <summary>It has just seen somebody. First it calls out if they are above or below it, then who it is; the others answer, and it is reported.</summary>
	void Spots()
	{
		calledAt = enemy.WorldPosition; searched = false; var who = enemy; var friend = Friend; bool known = wanted.Contains( Papers( who ) ), inside = Trespasses; void Say( string what, Action then = null ) => Words?.Raise( "VO_AI_" + what, this, who, then );
		// the one beside it has just called the same: one is enough (ours)
		if ( friend is not null && friend.enemy == who && friend.spotted < 4 ) { spotted = 0; return; }
		spotted = 0; void Copied() => Say( "PlayerSpotted_Copy_ByFriend_ToDispatch" ); void Dispatch() => Say( "PlayerSpottedDispatchResponse", friend is null ? null : Copied );
		if ( friend is null )
		{
			void Arrest() => Say( "PlayerSpotted_ProceedwArrest_ToDispatch", () => { Dispatch(); Say( "PlayerSpotted_To_Suspect_Tresspassing" ); } );
			Say( known ? "PlayerSpottedRecognizedToDispatch" : inside ? "PlayerSpotted_AlertIntruder_ToDispatch" : "PlayerSpotted_AlertedVisualToDispatch", Arrest ); return;
		}
		void Answer()
		{
			Say( "PlayerSpotted_To_Suspect_Tresspassing" );
			if ( known ) Say( "PlayerRecognized_ByFriend_ToDispatch", Dispatch ); else Say( "PlayerSpotted_AlertedByFriend", () => Say( inside ? "PlayerSpotted_AlertIntruder_By_Friend_To_Dispatch" : "PlayerSpotted_ProceedwArrest_ToDispatch", Dispatch ) );
		}
		void Call() => Say( known ? "PlayerSpottedRecognized" : inside ? "PlayerSpotted_AlertIntruder" : "PlayerSpotted_AlertedVisual", Answer );
		if ( Above > 1.5f ) Say( "PlayerSpottedAbove", Call ); else if ( Above < -1.5f ) Say( "PlayerSpottedBelow", Call ); else Call();
	}

	/// <summary>Somebody it has in sight has moved twenty metres since it last called out where they are (EnemyOnTheMoveDistanceThreshold).</summary>
	void Follows()
	{
		if ( enemy is null || sensed > 1 || enemy.WorldPosition.Distance( calledAt ) < 20 * Metre ) return; calledAt = enemy.WorldPosition;
		Words?.Raise( Above > 1.5f ? "VO_AI_PlayerPositionUpdateAbove" : Above < -1.5f ? "VO_AI_PlayerPositionUpdateBelow" : "VO_AI_PlayerPositionUpdate", this, enemy );
	}

	/// <summary>It closes in, or strikes: one of these, the first before all others.</summary>
	void Threatens()
	{
		if ( enemy is null ) return; bool friend = Friend is not null; if ( friend && HealthOf( enemy ) <= 30 ) { Words?.Raise( "VO_AI_Winning", this, enemy ); return; }
		if ( Shoots ) { Words?.Raise( friend ? "VO_AI_StartFiring" : "VO_AI_Intimidate", this, enemy ); return; }
		Words?.Raise( friend ? Game.Random.FromArray( ["VO_AI_Intimidate", "VO_AI_Engaging", "VO_MoveToMeleePosition"] ) : "VO_AI_Intimidate", this, enemy );
	}
	/// <summary>
	/// What somebody has left. They see that in Catalyst as well, where it is a point or two of Faith's; of s&amp;box's hundred it is thirty
	/// (the user, 2026-12-17). There is no one way to ask for it: whatever takes their damage has a Health.
	/// </summary>
	internal static float HealthOf( GameObject who )
	{
		foreach ( var c in who.GetComponentsInChildren<IDamageable>() ) if ( c is Sandbox.Npcs.BaseNpc npc ) return npc.Health; else if ( TypeLibrary.GetType( c.GetType() )?.Properties.FirstOrDefault( p => p.Name == "Health" )?.GetValue( c ) is float left ) return left;
		return float.MaxValue;
	}

	/// <summary>They are gone, and somebody answers; that it is the nearest is ours.</summary>
	void Loses( GameObject who ) { if ( Friend is { } friend ) Words?.Raise( "VO_AI_PlayerLost", this, who, () => Words?.Raise( "VO_AI_PlayerLostReply", friend, who ) ); }

	/// <summary>Nothing has happened for ten seconds (IdleTimeThreshold): the radio. Two who stand together talk now and then, when is ours; in the game a level says so.</summary>
	void Idles()
	{
		if ( enemy is not null ) { idles = 0; if ( sensed > 3 && !searched ) { searched = true; Words?.Raise( "VO_AI_InitiateSearch", this, enemy ); } return; }
		if ( idles < 10 ) return; idles = Game.Random.Float( -5, 0 );       // not all at the same moment, or it is always the same one who gets a word in
		if ( chats && Friend is { enemy: null } other && other.WorldPosition.Distance( WorldPosition ) < 5 * Metre ) { chats = other.chats = Game.Random.Float( 45, 100 ); Words?.Raise( "VO_AI_IdleConversation", this, null, null, other ); return; }
		Words?.Raise( Game.Random.Float() < 0.5f ? "VO_AI_RadioChatter_Long" : "VO_AI_RadioChatter_Short", this );
	}

	/// <summary>One of them has gone down: the nearest says so, and calls for help if nobody is left beside them.</summary>
	void Mourned() { if ( Friend is { } friend ) friend.Words?.Raise( "VO_AI_ManDown", friend, friend.enemy, () => { if ( friend.IsValid() && friend.Friend is null ) friend.Words?.Raise( "VO_AI_NeedBackUp", friend, friend.enemy ); } ); }

	[Rpc.Broadcast( NetFlags.HostOnly )]
	void HitHeard( GameObject who ) { Feels( who ); if ( who.IsValid() && heardOf is not null ) Ears?.Play( heardOf, CharacterSounds.FaithStruck, CharacterSounds.Blow, () => who.IsValid() ? who.WorldPosition + Vector3.Up * 1.2f * Metre : null ); }

	/// <summary>A bullet that hits a player sounds otherwise than a blow.</summary>
	[Rpc.Broadcast( NetFlags.HostOnly )]
	internal void ShotHeard( GameObject who ) { Feels( who, true ); if ( who.IsValid() && heardOf is not null ) Ears?.Play( heardOf, CharacterSounds.FaithStruck, CharacterSounds.Bullet, () => who.IsValid() ? who.WorldPosition + Vector3.Up * 1.2f * Metre : null ); }

	/// <summary>They see it, too, if they are at this machine.</summary>
	void Feels( GameObject who, bool shot = false ) { if ( who.IsValid() ) CatalystStruck.Show( heardOf, who, WorldPosition, HealthOf( who ) <= 25, shot ); }

	/// <summary>The last of it: a groan.</summary>
	void LastHeard() { if ( heardOf is null || !Renderer.IsValid() || Silent ) return; Utter( "emote_impactpain" ); mouth = null; }

	/// <summary>What else is marked in the animation it has died in.</summary>
	static void Sounds( FrostbiteOneShots ears, CatalystMount host, Func<Vector3?> at, ClipMoment m ) { if ( host is not null && m.Id != BodyFalls && host.CharacterSounds.ByMoment.TryGetValue( m.Id, out var wired ) ) foreach ( var (patch, what) in wired ) ears?.Play( host, patch, what, at ); }
	const int BodyFalls = -615973114;       // the mark AIintoAICollisionBodyfall
}
