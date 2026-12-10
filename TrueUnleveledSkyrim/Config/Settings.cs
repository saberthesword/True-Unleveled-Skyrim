using System.Collections.Generic;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.WPF.Reflection.Attributes;


namespace TrueUnleveledSkyrim.Config
{
    public class TUSConfig
    {
        [Tooltip("If enabled, Encounter Zones will be unleveled according to the specified settings.")]
        public bool UnlevelZones { get; set; } = true;

        public TUSConfig_Zones Zones { get; set; } = new();


        [Tooltip("If enabled, NPCs will be unleveled according to the specified settings.")]
        [SettingName("Unlevel NPCs")]
        public bool UnlevelNPCs { get; set; } = true;

        [SettingName("NPCs")]
        public TUSConfig_NPCs NPCs { get; set; } = new();


        [Tooltip("If enabled, items will be unleveled according to the specified settings.")]
        public bool UnlevelItems { get; set; } = true;

        public TUSConfig_Items Items { get; set; } = new();


        [Tooltip("If enabled, changes item stats to match Morrowloot's vision. Glass, Ebony, Stalhrim, Dragon, Daedric, and unique items will be stronger.")]
        public bool RebalanceEquipment { get; set; } = true;

        public TUSConfig_Morrowloot Rebalance { get; set; } = new TUSConfig_Morrowloot();


        [Tooltip("Seed for the random numbers used when picking zone and faction-based NPC levels. The same seed and load order always produce the same patch. Change it to get a different roll.")]
        public int RandomSeed { get; set; } = 0x54555331;


        [Tooltip("If enabled, writes a text report of what happened to each NPC (spells, perks and custom perk trees received) and why NPCs got no spells.")]
        public bool WriteReport { get; set; } = false;


        [Tooltip("Where to write the report. Leave empty to write TUS_Report.txt next to the json config files, in the patcher's settings data folder. You can enter a full path, a path relative to that folder, or just a folder. The path used is printed in the log.")]
        public string ReportPath { get; set; } = string.Empty;


        [Tooltip("NPCs whose name or EditorID contains one of these words get a full trace in the report, including the reason they did NOT get spells or custom perk trees. Useful to find out why a specific NPC got nothing. Adding words here also turns the report on.")]
        public List<string> ReportWatchlist { get; set; } = new();
    }

    public class TUSConfig_Items
    {
        [Tooltip("The level below which items are purged from leveled lists. Setting it to 0 means there is no lower level limit.\nTiers (based on vanilla leveled lists):\n1 - Iron\n2 - Steel\n6 - Orcish\n12 - Dwarven\n19 - Elven\n27 - Glass\n36 - Ebony\n46 - Daedric")]
        public int MinItemLevel { get; set; } = 0;


        [Tooltip("The level from which items are purged from leveled lists. Setting it to 0 means there is no upper level limit.\nTiers (based on vanilla leveled lists):\n1 - Iron\n2 - Steel\n6 - Orcish\n12 - Dwarven\n19 - Elven\n27 - Glass\n36 - Ebony\n46 - Daedric")]
        public int MaxItemLevel { get; set; } = 27;


        [Tooltip("If enabled, artifact items will always have the highest level variant in the leveled list.")]
        public bool UnlevelArtifacts { get; set; } = true;


        [Tooltip("If enabled, leveled item lists can become entirely empty if all entries in them are above the max item level set above. Otherwise, lists that would otherwise be emptied will stay as they were before but still unleveled.")]
        public bool AllowEmptyLists { get; set; } = false;


        [Tooltip("If enabled, NPCs will also have a mid-tier item list instead of either having a strong or a weak sublist. The mid-tier one includes a selection of both the low and high tier items.")]
        public bool AllowMidTier { get; set; } = false;
    }

    public class TUSConfig_Zones
    {
        [Tooltip("If enabled, the patcher will use Morrowloot Ultimate-like encounter zone level values for balancing.")]
        public bool UseMorrowlootZoneBalance { get; set; } = true;


        [Tooltip("If enabled, zones will not have different minimum and maximum levels and will not scale even minimally with the player, regardless of the defined ranges in the used configuration files.")]
        public bool StaticZoneLevels { get; set; } = true;


        [Tooltip("The level multiplier for easy spawns in encounter zones. At default, easy spawns will have a level that is 0.75x the level of the area itself. Vanilla value is 0.33.")]
        public float EasySpawnLevelMult { get; set; } = 0.75f;


        [Tooltip("The level multiplier for normal spawns in encounter zones. At default, normal spawns will have a level that is 1x the level of the area itself. Vanilla value is 0.67.")]
        public float NormalSpawnLevelMult { get; set; } = 1f;


        [Tooltip("The level multiplier for hard spawns in encounter zones. At default, hard spawns will have a level that is 1.25x the level of the area itself. Vanilla value is 1.")]
        public float HardSpawnLevelMult { get; set; } = 1.25f;


        [Tooltip("The level multiplier for very hard spawns in encounter zones. At default, very hard spawns will have a level that is 1.5x the level of the area itself. Vanilla value is 1.25.")]
        public float VeryHardSpawnLevelMult { get; set; } = 1.5f;


        [Tooltip("Encounter zones that originate from any of the plugins in this list will not be modified. Useful if you don't want the patcher to change anything in the base game so you can use a mod line Arena instead.")]
        public List<ModKey> PluginFilter { get; set; } = new();
    }

    public class TUSConfig_NPCs
    {
        [Tooltip("If enabled, followers will scale 1:1 with the player with their maximum level cap being as high as their static level would be. They will still get skills and perks distributed as if they had their static levels, if enabled.")]
        public bool ScalingFollowers { get; set; } = true;


        [Tooltip("If enabled, NPCs will have their classes rebuilt based on what equipment and spells they actually use, making the perks they get actually matter in gameplay. As a side note, it also fixes many issues, like several two handed draugr being assigned as archers.")]
        public bool RebuildNPCClasses { get; set; } = true;


        [Tooltip("If enabled, NPCs will have their vanilla perks removed before getting any new ones. Only removes perks originating from vanilla data files, so mod-added abilities can function. Doesn't remove anything if perk distribution is not enabled above or if the NPC is filtered via the list below.")]
        public bool RemoveVanillaPerks { get; set; } = true;


        [Tooltip("If enabled, perks from skill trees the NPC doesn't use are removed, whichever plugin they come from, and the points are spent on the skills it does use. For example, a necromancer that a mod author gave warrior perks. A skill counts as used if it has weight in the NPC's class, which is rebuilt from its equipment and spells. Perks that aren't part of a skill tree, such as abilities, are never touched. Needs perk distribution to be enabled.")]
        public bool RemoveMismatchedPerks { get; set; } = true;


        [Tooltip("If enabled, the setting above only applies to generic NPCs, meaning those not flagged as Unique. Unique NPCs, such as followers and named characters, keep the perks their authors gave them. Disable it to apply the cleanup to every NPC.")]
        public bool MismatchedPerksOnlyForGenericNPCs { get; set; } = true;


        [Tooltip("NPCs whose race has an EditorID containing any of these words never get perks distributed or removed. For animals and creatures that a mod tagged as humanoid, or whose race has no creature keyword. Animals and dragons with the Animal or Dragon actor type keyword are always excluded, whatever this list says.")]
        public List<string> NonHumanoidRaceKeys { get; set; } = new()
        {
            "Wolf", "SabreCat", "Bear", "Deer", "Elk", "Fox", "Goat", "Horse", "Dog", "Hound",
            "Mudcrab", "Skeever", "Slaughterfish", "Chaurus", "Spider", "Troll", "Mammoth", "Rabbit", "Chicken", "Cow", "Hawk"
        };


        [Tooltip("If enabled, makes the Extra Damage perks that bloat NPC damage do nothing instead. Optimal if you want to distribute perks and/or use a skill-based damage mod.")]
        public bool DisableExtraDamagePerks { get; set; } = true;


        [Tooltip("The amount of perk points NPCs get per every level they have. The distributed perks respect their skill level and prior perk requirements. Set to 0 to disable perk distribution.")]
        public float NPCPerksPerLevel { get; set; } = 1f;


        [Tooltip("The amount of skillpoints NPCs get per level they have. Set to 0 to not change NPC skill levels. The points are distributed among their skills based on their class and their major and minor skills. All of their skills start at 15, these are applied on top of that.")]
        public float NPCSkillsPerLevel { get; set; } = 9.5f;


        [Tooltip("The maximum level an NPC's skills can have. If increased, high level NPCs can have some skills above level 100.")]
        public byte NPCMaxSkillLevel { get; set; } = 100;


        [Tooltip("NPCs that have any of the keywords on this list, either in their own entry or their race entry, will not have their perks modified in any way. Useful if you want to stop undead or vampires from getting perks distributed among them.")]
        public List<FormLink<IKeywordGetter>> PerkDistributionFilter { get; set; } = new();


        [Tooltip("If enabled, the perk trees defined in customPerkTrees.json (for example perks from custom skill mods that normally only the player gets) are distributed to the NPCs that qualify for them, e.g. NPCs with frost spells get frost perks. Needs perk distribution to be enabled above.")]
        public bool UseCustomPerkTrees { get; set; } = true;


        [Tooltip("For every NPC, perks that its version in one of these plugins has are kept if the winning record lacks them. This happens when a later plugin, such as an appearance patch, overrides the NPC without the perks an NPC mod gave it. Enter the NPC mod's plugin, for example mihailscamp.esp. Nothing has to be defined per NPC, and perks are only ever added.")]
        public List<ModKey> CarryOverPerksFromNpcPlugins { get; set; } = new();


        [Tooltip("For every NPC, perks created by any of these plugins are kept when any version of the NPC has them but the winning record lacks them. Enter the perk mod's plugin. Nothing has to be defined per NPC, and perks are only ever added.")]
        public List<ModKey> CarryOverPerksFromPerkPlugins { get; set; } = new();


        [Tooltip("If enabled, NPCs that use magic are given extra spells from the load order that fit them: their element (fire, frost, shock, poison, summoning...), their magic school and their level. Only spells that can be learned from a spell tome are given out. Runs before classes and perks are built, so those take the new spells into account.")]
        public bool DistributeSpells { get; set; } = true;


        [Tooltip("Spells from any of these plugins are never given to NPCs.")]
        public List<ModKey> BlacklistedSpellPlugins { get; set; } = new();


        [Tooltip("These specific spells are never given to NPCs. Type the spell's EditorID, for example MAG_OpenNoviceLock. A FormKey such as 012345:Skyrim.esm also works.")]
        public List<string> BlacklistedSpells { get; set; } = new();
    }

    public class TUSConfig_Morrowloot
    {
        [Tooltip("The plugins from which the base stats of items will be read from and the relative value will be taken from based on the Morrowloot stats.")]
        public List<ModKey> BaseStatPlugins { get; set; } = new()
        {
            "Skyrim.esm",
            "Update.esm",
            "Dawnguard.esm",
            "HearthFires.esm",
            "Dragonborn.esm",
            "Unofficial Skyrim Special Edition Patch.esp"
        };


        [Tooltip("If enabled, skips stat adjusment on all items tagged as a \"Daedric Artifact\".")]
        public bool SkipArtifacts { get; set; } = false;


        [Tooltip("If enabled, skips stat adjustment on all unique items, namely the ones marked with the tag to \"Disallow Enchanting\".")]
        public bool SkipUniques { get; set; } = false;


        [Tooltip("If enabled, tempering is made about 40% less effective across the board for balancing reasons, making way for the artifacts to shine without Smithing being mandatory.")]
        public bool TemperingDebuff { get; set; } = true;
    }
}