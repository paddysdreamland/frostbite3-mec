using System;
using System.Collections.Generic;
using System.Linq;

namespace Frostbite3.MirrorsEdgeCatalyst.Data;

using Frostbite3.Formats;

/// <summary>
/// How an AiNpc looks at things (ANT's "Procedural Awareness 2"): the NPC.PA flow chooses a PA2 controller by the NPC_LookAt_Behavior
/// game state (PA_Style_EnumChooser), and the controller says how much of the way the head goes, how fast, how often and how long the
/// character glances aside, how often it blinks, and inside which cone round its chest it follows a target at all. The rig feature says
/// how the turn is shared between neck and head and how far the eyes go. What to look at comes from NPC_LookAt_Entities (none, a
/// character, 3 m to the left or right, a target position), as the NPC expression (NPCExpressionSceneOp) has it.
/// </summary>
public sealed class NpcLooks
{
	public sealed class Style
	{
		public string Name; public float HeadShare, HeadSpeed, GlanceEveryMin, GlanceEveryMax, GlanceForMin, GlanceForMax, BlinkOnSwitch, BlinksMin, BlinksMax;
		/// <summary>Ticks of 1/30 s a blink takes to close and to open again.</summary>
		public float CloseMin, CloseMax, OpenMin, OpenMax;
		/// <summary>Radians: the cone round the chest inside which a target is followed, its width and height, and the margin before it is let go.</summary>
		public float Near, Width, Height, Margin; public bool EyesOnly;
	}

	/// <summary>By the value of NPC_LookAt_Behavior (PA_Style_Enum).</summary>
	public readonly Dictionary<int, Style> Styles = new();
	/// <summary>Of the turn the neck takes the lower share first, then the upper neck its share of what is left, then the head the rest.</summary>
	public float NeckShare, UpperNeckShare, HeadShare = 1;
	/// <summary>The game states it reads, by the ids other files name them with (AntRef): what to look at (NPC_LookAt_Entities), which
	/// character then, which to glance at, the style, the target position written by an awareness target, the brows, and who one is.</summary>
	public Guid Entities, Character, Glance, Behavior, Target, Brows, Who;
	/// <summary>Radians the eyes turn in their sockets, at most.</summary>
	public float EyesUp, EyesDown, EyesSide;

	public static NpcLooks Read( AntPackage p )
	{
		var looks = new NpcLooks();
		var rig = p.Find( "PA2RigFeatureAsset", "Procedural Awareness 2 Feature" );
		if ( rig.Valid && rig.Struct( "FeatureData" ) is { Valid: true } f )
		{
			(looks.NeckShare, looks.UpperNeckShare, looks.HeadShare) = (f.Float( "PctYawNeck2" ), f.Float( "PctYawNeck1" ), f.Float( "PctYawHead" ));
			(looks.EyesUp, looks.EyesDown, looks.EyesSide) = (f.Float( "EyesPitchMax" ), -f.Float( "EyesPitchMin" ), f.Float( "EyesYawMax" ));
		}
		Guid State( string type, string name ) => p.Exported( type, name ).FirstOrDefault( e => e.Name == name ).Asset;
		(looks.Entities, looks.Character, looks.Glance, looks.Behavior) = (State( "GameStateEnumerationAsset", "NPC_LookAt_Entities" ), State( "GameStateEnumerationAsset", "NPC_LookAt_Character" ), State( "GameStateEnumerationAsset", "NPC_GlanceAt_Character" ), State( "GameStateEnumerationAsset", "NPC_LookAt_Behavior" ));
		(looks.Target, looks.Brows, looks.Who) = (State( "Vector3Asset", "PA_PrimaryTargetPosition" ), State( "GameStateEnumerationAsset", "NPC_Emotion_Eyebrow_EnumGamestate" ), State( "GameStateEnumerationAsset", "NPC_Character_Gamestate" ));
		var chooser = p.Find( "ChooserControllerAsset", "PA_Style_EnumChooser" ); if ( !chooser.Valid ) return looks;
		var values = p.Find( p.Find( chooser.Guid( "PolicyAsset" ) ).Guid( "EnumerationAsset" ) ).Guids( "EnumerationValues" ).ToList();
		foreach ( var g in chooser.Guids( "EntryAssetList" ) )
		{
			var entry = p.Find( g ); if ( !entry.Valid ) continue;
			int value = values.IndexOf( entry.Guid( "EnumerationValueAsset" ) ); var c = p.Find( entry.Base.Guid( "ControllerAsset" ) );
			if ( value < 0 || looks.Styles.ContainsKey( value ) || !c.Valid || c.TypeName != "PA2ControllerAsset" || c.Struct( "BlendData" ) is not { Valid: true } b ) continue;
			looks.Styles[value] = new Style
			{
				Name = c.String( "__name" ), HeadShare = b.Float( "HeadTrackPct" ), HeadSpeed = b.Float( "HeadTrackSpeed" ),
				GlanceEveryMin = b.Float( "GlanceIntervalMin" ), GlanceEveryMax = b.Float( "GlanceIntervalMax" ), GlanceForMin = b.Float( "GlanceDurationMin" ), GlanceForMax = b.Float( "GlanceDurationMax" ),
				BlinkOnSwitch = b.Float( "BlinkOnSwitchPct" ), BlinksMin = b.Float( "BlinksPerSecMin" ), BlinksMax = b.Float( "BlinksPerSecMax" ),
				CloseMin = b.Float( "BlinkDownTicksMin" ), CloseMax = b.Float( "BlinkDownTicksMax" ), OpenMin = b.Float( "BlinkUpTicksMin" ), OpenMax = b.Float( "BlinkUpTicksMax" ),
				Near = b.Float( "FrustumTrackingNearLimit" ), Width = b.Float( "FrustumTrackingWidth" ), Height = b.Float( "FrustumTrackingHeight" ), Margin = b.Float( "FrustumThresholdBufferAngle" ),
				EyesOnly = b.Int( "EyesOnlyMode" ) != 0,
			};
		}
		return looks;
	}
}
