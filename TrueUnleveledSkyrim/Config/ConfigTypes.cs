using System.Collections.Generic;

using Newtonsoft.Json;


namespace TrueUnleveledSkyrim.Config
{
    public abstract class ConfigType {}

    // artifactKeys.json
    public class ArtifactKeys : ConfigType
    {
        [JsonProperty] public List<string> Keys { get; set; } = new();
    }

    // customFollowers.json
    public class FollowerEntry
    {
        [JsonProperty] public string Key { get; set; } = string.Empty;
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();
    }

    public class FollowerList : ConfigType
    {
        [JsonProperty] public List<FollowerEntry> Followers { get; set; } = new();
    }

    // excludedLVLI.json
    public class ExcludedLVLI : ConfigType
    {
        [JsonProperty] public List<string> Keys { get; set; } = new();
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();
    }

    // excludedNPCs.json
    public class ExcludedNPCs : ConfigType
    {
        [JsonProperty] public List<string> Keys { get; set; } = new();
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();
    }

    // excludedPerks.json
    public class ExcludedPerks : ConfigType
    {
        [JsonProperty] public List<string> Keys { get; set; } = new();
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();
    }

    // NPCsByEDID.json
    public class NPCEDIDEntry
    {
        [JsonProperty] public List<string> Keys { get; set; } = new();
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();
        [JsonProperty] public short Level { get; set; }
    }

    public class NPCEDIDs : ConfigType
    {
        [JsonProperty] public List<NPCEDIDEntry> NPCs { get; set; } = new();
    }

    // NPCsByFaction.json
    public class NPCFactionEntry
    {
        [JsonProperty] public List<string> Keys { get; set; } = new();
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();
        [JsonProperty] public short? MinLevel { get; set; }
        [JsonProperty] public short? MaxLevel { get; set; }
        [JsonProperty] public short? Level { get; set; }
    }

    public class NPCFactions : ConfigType
    {
        [JsonProperty] public List<NPCFactionEntry> NPCs { get; set; } = new();
    }

    // customPerkTrees.json
    public class CustomPerkEntry
    {
        [JsonProperty] public string? EditorID { get; set; }

        // Skill level (0-100) in the tree's ProxyVanillaSkill an NPC needs before it can receive the perk.
        [JsonProperty] public int RequiredLevel { get; set; }
    }

    public class CustomPerkTree
    {
        [JsonProperty] public string TreeName { get; set; } = string.Empty;

        // The vanilla skill whose perk points are spent on this tree, e.g. "Destruction".
        [JsonProperty] public string ProxyVanillaSkill { get; set; } = string.Empty;

        // Optional. Trees with the same group (e.g. two fire trees) share their perks. When an NPC qualifies for several groups, they take
        // turns being handed perks. Defaults to the tree's own name.
        [JsonProperty] public string Group { get; set; } = string.Empty;

        // Every non-empty criterion below has to be met for an NPC to qualify for the tree.
        [JsonProperty] public List<string> Factions { get; set; } = new();
        [JsonProperty] public List<string> ActorTypeKeywords { get; set; } = new();
        [JsonProperty] public List<string> RequiredSpellKeywords { get; set; } = new();
        [JsonProperty] public List<string> RequiredSpellIDs { get; set; } = new();

        // Spell elements: Fire, Frost, Shock, Poison, Summoning, Necromancy. Classified the same way as in the spell distributor patcher.
        [JsonProperty] public List<string> RequiredSpellElements { get; set; } = new();

        // Keywords (EditorIDs, for example a spear mod's weapon type keyword) that a weapon or armor the NPC has must carry; any one of them is enough.
        // Everything the NPC can have counts: its inventory, its outfit, and for leveled lists every entry, since each one is a spawn chance.
        // Inventory and outfit that come from the NPC's template are included.
        [JsonProperty] public List<string> RequiredEquipmentKeywords { get; set; } = new();

        // The NPC's skill in the tree's ProxyVanillaSkill has to be at least this for the tree to apply at all. 0 means no minimum.
        // Each perk also has its own RequiredLevel, which is checked against the same skill.
        [JsonProperty] public int MinSkillLevel { get; set; } = 0;

        [JsonProperty] public List<string> NameKeys { get; set; } = new();
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();

        // Perks of the regular skill trees that qualifying NPCs never receive: by perk EditorID snippet, or by the plugin that created them.
        [JsonProperty] public List<string> BlockedPerkKeys { get; set; } = new();
        [JsonProperty] public List<string> BlockedPerkPlugins { get; set; } = new();

        // The share (0-1) of the proxy skill's perk points spent on this tree. The rest goes to the regular tree.
        [JsonProperty] public float PointShare { get; set; } = 0.5f;

        [JsonProperty] public List<CustomPerkEntry> Perks { get; set; } = new();
    }

    public class CustomPerkTreeList : ConfigType
    {
        [JsonProperty] public List<CustomPerkTree> CustomTrees { get; set; } = new();
    }

    // spellRules.json
    public class SpellSelector
    {
        // Exact spell EditorIDs.
        [JsonProperty] public List<string> SpellIDs { get; set; } = new();

        // Parts of plugin file names, e.g. "Venomancy". Compared ignoring case.
        [JsonProperty] public List<string> Plugins { get; set; } = new();

        // Spell keyword EditorIDs, e.g. "MagicDamageFire". A spell matches if the keyword is on the spell or on any of its magic effects.
        // Handy when a spell has no element assigned, which is the case for custom elements.
        [JsonProperty] public List<string> Keywords { get; set; } = new();

        // Only used by MustNotReceive: Fire, Frost, Shock, Poison, Summoning, Necromancy, Mixed.
        [JsonProperty] public List<string> Elements { get; set; } = new();

        // Only used by MustNotReceive: Alteration, Conjuration, Destruction, Illusion, Restoration.
        [JsonProperty] public List<string> Schools { get; set; } = new();
    }

    // What a rule forbids: anything that matches is never given, unless it also matches Except.
    public class SpellBlockSelector : SpellSelector
    {
        // Spells matching this are exempt from the block. For example, block the keyword MagicSummonFamiliar except for spells that
        // also have MagicSummonUndead.
        [JsonProperty] public SpellSelector Except { get; set; } = new();
    }

    // Who a rule applies to is described by the inherited NPC matcher fields (EditorIDKeys, RequiredEditorIDKeys, EditorIDPatterns,
    // NameKeys, ForbiddenKeys, NpcPlugins, ForbiddenNpcPlugins, Factions, ActorTypeKeywords). Every non-empty criterion has to match, and at least one has to be set.
    public class SpellRule : SpellNpcMatcher
    {
        [JsonProperty] public string Name { get; set; } = string.Empty;
        [JsonProperty] public bool Enabled { get; set; } = true;

        // Spells the NPC always gets. SpellIDs are given as they are. Spells selected by Plugins still respect the NPC's level and magicka.
        [JsonProperty] public SpellSelector MustReceive { get; set; } = new();

        // If true, the NPC's own school perks (Novice to Master) are trusted and decide its spells: they choose the schools it gets spells
        // from (even if it knows none yet) and the highest spell tier per school, instead of its level. It then counts as a magic user whatever
        // its class or combat style says, and unless its name or spells point to one element it may get every element. For followers whose
        // perks were set up correctly but whose spells were not.
        [JsonProperty] public bool SpellsFromPerks { get; set; } = false;

        // The skills this kind of NPC is built around, for example ["Conjuration", "Destruction"] for a necromancer. The NPC's class is set to
        // exactly these skills, so its skill levels, perks and spells follow them, and perks from every other skill tree are removed.
        // Use it when the NPC's own class or perks are wrong, such as a mage the mod author gave a warrior's class and perks.
        [JsonProperty] public List<string> FocusSkills { get; set; } = new();

        // By default, the spells a rule selects with MustReceive.Plugins or MustReceive.Keywords have to be learnable from a spell tome, like the
        // spells of the regular distribution. Set this to true to also give spells that no tome teaches, such as NPC-only spells.
        // Spells named in MustReceive.SpellIDs are always given as they are.
        [JsonProperty] public bool IncludeNonTomeSpells { get; set; } = false;

        // Races with their own casting animations (dragon priests, hagravens) normally only get spells that cast exactly like a spell they
        // already use (same cast type, target type, equip slot and cast time), and nothing at all if they have no such spell to copy from.
        // Set this to true to treat the matching NPCs like any other: they get the rule's spells whatever their cast style. Whether that
        // animates well in game is not checked, so test it.
        [JsonProperty] public bool AllowAnyCastStyle { get; set; } = false;

        // Spells to carry over from the other versions of the NPC in the load order. The patch copies the one record that wins, so a spell that only
        // a record that loses has (because a later plugin overrides the NPC without it) would be lost. Any spell matching this selector that any
        // version of the NPC has is added back. Typical use: Plugins ["mihailscamp"] to keep the spells a mod added to its own NPCs.
        // These spells are kept even if the rule's MustNotReceive would block them, but not if they are on the blacklist settings.
        [JsonProperty] public SpellSelector CarryOverSpells { get; set; } = new();

        // If false, the NPC gets none of the regular distribution, only the MustReceive spells.
        [JsonProperty] public bool NaturalDistribution { get; set; } = true;

        // Spells the NPC never gets, from any source, except the ones that match the selector's Except part. Wins over MustReceive.
        [JsonProperty] public SpellBlockSelector MustNotReceive { get; set; } = new();
    }

    // Describes a kind of NPC. Every non-empty criterion has to match, and at least one has to be set.
    public class SpellNpcMatcher
    {
        // Any of these in the NPC's EditorID.
        [JsonProperty] public List<string> EditorIDKeys { get; set; } = new();

        // All of these in the NPC's EditorID.
        [JsonProperty] public List<string> RequiredEditorIDKeys { get; set; } = new();

        // Regular expressions matched against the NPC's EditorID, ignoring case. Any of them matching is enough. This covers numbered
        // variants: "encwarlock\\d+fire" matches EncWarlock01Fire and EncWarlock03Fire. In JSON a backslash has to be written twice.
        [JsonProperty] public List<string> EditorIDPatterns { get; set; } = new();

        // Any of these in the NPC's name or EditorID.
        [JsonProperty] public List<string> NameKeys { get; set; } = new();

        // None of these in the NPC's name or EditorID.
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();

        // The NPC has to come from one of these plugins: parts of plugin file names, compared ignoring case. This is the plugin that
        // created the NPC, not one that only overrides it. Leave empty to allow every plugin.
        [JsonProperty] public List<string> NpcPlugins { get; set; } = new();

        // The NPC must not come from any of these plugins (parts of plugin file names).
        [JsonProperty] public List<string> ForbiddenNpcPlugins { get; set; } = new();

        // Any of these factions (EditorIDs) the NPC is in.
        [JsonProperty] public List<string> Factions { get; set; } = new();

        // Any of these keywords (EditorIDs) on the NPC or its race.
        [JsonProperty] public List<string> ActorTypeKeywords { get; set; } = new();
    }

    // A set of spells (by plugin or EditorID) that only certain NPCs may receive, such as the spells of a vampire magic mod.
    public class SpellGroup
    {
        [JsonProperty] public string Name { get; set; } = string.Empty;
        [JsonProperty] public bool Enabled { get; set; } = true;

        // Which spells belong to the group: any spell from a plugin whose file name contains one of these, or with one of these EditorIDs.
        [JsonProperty] public List<string> Plugins { get; set; } = new();
        [JsonProperty] public List<string> SpellIDs { get; set; } = new();

        // Spell keyword EditorIDs. A spell with any of them (on the spell or on one of its magic effects) belongs to the group.
        [JsonProperty] public List<string> Keywords { get; set; } = new();

        // NPCs allowed to receive the group's spells. Nobody else ever gets them through the regular distribution.
        [JsonProperty] public List<SpellNpcMatcher> Members { get; set; } = new();

        // NPCs that always receive the group's spells (if they fit them), whether or not the regular distribution would pick them. They count as members.
        [JsonProperty] public List<SpellNpcMatcher> AlwaysGiven { get; set; } = new();

        // NPCs that never receive the group's spells, even if they match Members or AlwaysGiven.
        [JsonProperty] public List<SpellNpcMatcher> ExcludedNpcs { get; set; } = new();
    }

    public class SpellRuleList : ConfigType
    {
        [JsonProperty] public List<SpellRule> Rules { get; set; } = new();
        [JsonProperty] public List<SpellGroup> SpellGroups { get; set; } = new();
    }

    // raceLevelModifiers.json
    public class RaceEntries
    {
        [JsonProperty] public List<string> Keys { get; set; } = new();
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();
        [JsonProperty] public short? LevelModifierAdd { get; set; }
        [JsonProperty] public float? LevelModifierMult { get; set; }
    }

    public class RaceModifiers : ConfigType
    {
        [JsonProperty] public List<RaceEntries> Data { get; set; } = new();
    }

    // zoneTypesBy****.json
    public class ZoneEntry
    {
        [JsonProperty] public List<string> Keys { get; set; } = new();
        [JsonProperty] public List<string> ForbiddenKeys { get; set; } = new();
        [JsonProperty] public short MinLevel { get; set; }
        [JsonProperty] public short MaxLevel { get; set; }
        [JsonProperty] public short Range { get; set; }
        [JsonProperty] public bool? EnableCombatBoundary { get; set; }
    }

    public class ZoneList : ConfigType
    {
        [JsonProperty] public List<ZoneEntry> Zones { get; set; } = new();
    }
}
