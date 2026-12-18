using System.Text.RegularExpressions;

using Noggog;
using Mutagen.Bethesda;
using Mutagen.Bethesda.FormKeys.SkyrimSE;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Synthesis;

using TrueUnleveledSkyrim.Config;

namespace TrueUnleveledSkyrim.Patch
{
    /// <summary>
    /// Gives NPCs that use magic extra spells from the load order, matching their element, magic school and level.
    /// Ported from the standalone spell distributor patcher. It runs inside the NPC stage right after the static level is set,
    /// so spell tiers follow the level TUS gives the NPC, and the class rebuild and perk distribution that come afterwards
    /// see the new spells.
    /// </summary>
    internal static class SpellDistributor
    {
        private enum MagicSchool { Alteration, Conjuration, Destruction, Illusion, Restoration, None }
        private enum PerkLevel { None = 0, Novice = 1, Apprentice = 2, Adept = 3, Expert = 4, Master = 5 }

        private sealed class CachedSpell
        {
            public ISpellGetter Spell { get; set; } = null!;
            public FormKey FormKey { get; set; }
            public float BaseCost { get; set; }
            public SpellElement Element { get; set; }
            public MagicSchool School { get; set; }
            public PerkLevel RequiredLevel { get; set; }
            // Indexes of the spell groups (spellRules.json) the spell belongs to.
            public int[] GroupIndices { get; set; } = Array.Empty<int>();

            // Keyword EditorIDs of the spell and of its magic effects.
            public HashSet<string> Keywords { get; set; } = new(StringComparer.OrdinalIgnoreCase);

            // Not learnable from a book, only kept for NPCs covered by a plugin-only rule. Never part of the normal distribution.
            public bool ExclusiveOnly { get; set; }
        }

        private static readonly Dictionary<FormKey, (MagicSchool School, PerkLevel Level)> PerkMap = new()
        {
            { Skyrim.Perk.AlterationNovice00.FormKey, (MagicSchool.Alteration, PerkLevel.Novice) },
            { Skyrim.Perk.AlterationApprentice25.FormKey, (MagicSchool.Alteration, PerkLevel.Apprentice) },
            { Skyrim.Perk.AlterationAdept50.FormKey, (MagicSchool.Alteration, PerkLevel.Adept) },
            { Skyrim.Perk.AlterationExpert75.FormKey, (MagicSchool.Alteration, PerkLevel.Expert) },
            { Skyrim.Perk.AlterationMaster100.FormKey, (MagicSchool.Alteration, PerkLevel.Master) },

            { Skyrim.Perk.ConjurationNovice00.FormKey, (MagicSchool.Conjuration, PerkLevel.Novice) },
            { Skyrim.Perk.ConjurationApprentice25.FormKey, (MagicSchool.Conjuration, PerkLevel.Apprentice) },
            { Skyrim.Perk.ConjurationAdept50.FormKey, (MagicSchool.Conjuration, PerkLevel.Adept) },
            { Skyrim.Perk.ConjurationExpert75.FormKey, (MagicSchool.Conjuration, PerkLevel.Expert) },
            { Skyrim.Perk.ConjurationMaster100.FormKey, (MagicSchool.Conjuration, PerkLevel.Master) },

            { Skyrim.Perk.DestructionNovice00.FormKey, (MagicSchool.Destruction, PerkLevel.Novice) },
            { Skyrim.Perk.DestructionApprentice25.FormKey, (MagicSchool.Destruction, PerkLevel.Apprentice) },
            { Skyrim.Perk.DestructionAdept50.FormKey, (MagicSchool.Destruction, PerkLevel.Adept) },
            { Skyrim.Perk.DestructionExpert75.FormKey, (MagicSchool.Destruction, PerkLevel.Expert) },
            { Skyrim.Perk.DestructionMaster100.FormKey, (MagicSchool.Destruction, PerkLevel.Master) },

            { Skyrim.Perk.IllusionNovice00.FormKey, (MagicSchool.Illusion, PerkLevel.Novice) },
            { Skyrim.Perk.IllusionApprentice25.FormKey, (MagicSchool.Illusion, PerkLevel.Apprentice) },
            { Skyrim.Perk.IllusionAdept50.FormKey, (MagicSchool.Illusion, PerkLevel.Adept) },
            { Skyrim.Perk.IllusionExpert75.FormKey, (MagicSchool.Illusion, PerkLevel.Expert) },
            { Skyrim.Perk.IllusionMaster100.FormKey, (MagicSchool.Illusion, PerkLevel.Master) },

            { Skyrim.Perk.RestorationNovice00.FormKey, (MagicSchool.Restoration, PerkLevel.Novice) },
            { Skyrim.Perk.RestorationApprentice25.FormKey, (MagicSchool.Restoration, PerkLevel.Apprentice) },
            { Skyrim.Perk.RestorationAdept50.FormKey, (MagicSchool.Restoration, PerkLevel.Adept) },
            { Skyrim.Perk.RestorationExpert75.FormKey, (MagicSchool.Restoration, PerkLevel.Expert) },
            { Skyrim.Perk.RestorationMaster100.FormKey, (MagicSchool.Restoration, PerkLevel.Master) },
        };

        // ---- Spell groups (spellRules.json) -----------------------------------------------------------------------
        // A group is a set of spells (by plugin or EditorID) that only certain NPCs may receive, such as the spells of a vampire
        // magic mod. Members are the NPCs allowed to get them, AlwaysGiven NPCs get them whether or not the regular distribution would
        // pick them, and ExcludedNpcs never get them. A spell outside every group can go to anyone the regular distribution picks.

        private static readonly List<SpellGroup> spellGroups = new();

        // Which groups an NPC may receive spells from, and which it always receives them from (indexes into spellGroups).
        private sealed class NpcGroupAccess
        {
            public HashSet<int> Members { get; } = new();
            public HashSet<int> Always { get; } = new();
        }

        private static int[] GetGroupIndices(ISpellGetter spell, HashSet<string> keywords)
        {
            List<int> indices = new();
            for (int i = 0; i < spellGroups.Count; i++)
            {
                SpellGroup group = spellGroups[i];
                bool inGroup = group.Plugins.Any(snippet => IsFromPlugin(spell, snippet)) ||
                               group.Keywords.Any(keyword => keywords.Contains(keyword)) ||
                               (spell.EditorID is not null && group.SpellIDs.Any(id => id.Equals(spell.EditorID, StringComparison.OrdinalIgnoreCase)));
                if (inGroup)
                    indices.Add(i);
            }

            return indices.ToArray();
        }

        private static readonly Dictionary<string, Regex> patternCache = new(StringComparer.Ordinal);

        private static Regex GetPattern(string pattern)
        {
            if (!patternCache.TryGetValue(pattern, out Regex? regex))
            {
                regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
                patternCache[pattern] = regex;
            }

            return regex;
        }

        private static bool HasNpcCriteria(SpellNpcMatcher matcher)
        {
            return matcher.EditorIDKeys.Count + matcher.RequiredEditorIDKeys.Count + matcher.EditorIDPatterns.Count +
                   matcher.NameKeys.Count + matcher.NpcPlugins.Count + matcher.Factions.Count + matcher.ActorTypeKeywords.Count > 0;
        }

        // Why an NPC does not match, or null if it does. The reason is shown in the report for NPCs on the watchlist.
        private static string? GetMatcherFailure(SpellNpcMatcher matcher, Npc npc, RuleTraits traits)
        {
            if (!HasNpcCriteria(matcher))
                return "it has no NPC criteria";

            // The plugin that created the NPC.
            string npcPlugin = npc.FormKey.ModKey.FileName.String;
            if (matcher.NpcPlugins.Count > 0 && !matcher.NpcPlugins.Any(snippet => npcPlugin.Contains(snippet, StringComparison.OrdinalIgnoreCase)))
                return "the NPC comes from " + npcPlugin + ", which matches none of NpcPlugins";
            if (matcher.ForbiddenNpcPlugins.Count > 0 && matcher.ForbiddenNpcPlugins.Any(snippet => npcPlugin.Contains(snippet, StringComparison.OrdinalIgnoreCase)))
                return "the NPC comes from " + npcPlugin + ", which is in ForbiddenNpcPlugins";

            string? name = npc.Name?.String;
            string? editorId = npc.EditorID;

            bool InEditorId(string key) => editorId?.Contains(key, StringComparison.OrdinalIgnoreCase) ?? false;
            bool InNameOrEditorId(string key) => (name?.Contains(key, StringComparison.OrdinalIgnoreCase) ?? false) || InEditorId(key);

            if (matcher.EditorIDKeys.Count > 0 && !matcher.EditorIDKeys.Any(InEditorId)) return "the EditorID '" + editorId + "' contains none of EditorIDKeys";
            if (matcher.RequiredEditorIDKeys.Count > 0 && !matcher.RequiredEditorIDKeys.All(InEditorId)) return "the EditorID '" + editorId + "' does not contain all of RequiredEditorIDKeys";
            if (matcher.EditorIDPatterns.Count > 0 && (editorId is null || !matcher.EditorIDPatterns.Any(pattern => GetPattern(pattern).IsMatch(editorId)))) return "the EditorID '" + editorId + "' matches none of EditorIDPatterns";
            if (matcher.NameKeys.Count > 0 && !matcher.NameKeys.Any(InNameOrEditorId)) return "the name and EditorID ('" + editorId + "') contain none of NameKeys";
            if (matcher.ForbiddenKeys.Count > 0 && matcher.ForbiddenKeys.Any(InNameOrEditorId)) return "the name or EditorID contains one of ForbiddenKeys";
            if (matcher.ActorTypeKeywords.Count > 0 && !matcher.ActorTypeKeywords.Any(keyword => traits.Keywords.Contains(keyword))) return "none of ActorTypeKeywords is on the NPC or its race";
            if (matcher.Factions.Count > 0 && !matcher.Factions.Any(faction => traits.Factions.Contains(faction))) return "the NPC is in none of Factions";

            return null;
        }

        private static bool MatcherMatches(SpellNpcMatcher matcher, Npc npc, RuleTraits traits)
        {
            return GetMatcherFailure(matcher, npc, traits) is null;
        }

        private static NpcGroupAccess ResolveGroups(Npc npc, RuleTraits traits)
        {
            NpcGroupAccess access = new();
            for (int i = 0; i < spellGroups.Count; i++)
            {
                SpellGroup group = spellGroups[i];
                if (group.ExcludedNpcs.Any(matcher => MatcherMatches(matcher, npc, traits)))
                    continue;

                bool always = group.AlwaysGiven.Any(matcher => MatcherMatches(matcher, npc, traits));
                if (always)
                    access.Always.Add(i);

                if (always || group.Members.Any(matcher => MatcherMatches(matcher, npc, traits)))
                    access.Members.Add(i);
            }

            return access;
        }

        // A spell that belongs to groups can only go to NPCs that are members of all of them.
        private static bool GroupsAllow(CachedSpell spell, NpcGroupAccess access)
        {
            return spell.GroupIndices.All(index => access.Members.Contains(index));
        }

        // Cleans the lists of a matcher and drops regular expressions that don't compile, with a warning.
        private static void CleanMatcher(SpellNpcMatcher matcher, string owner)
        {
            matcher.EditorIDKeys = CleanList(matcher.EditorIDKeys);
            matcher.RequiredEditorIDKeys = CleanList(matcher.RequiredEditorIDKeys);
            matcher.NameKeys = CleanList(matcher.NameKeys);
            matcher.ForbiddenKeys = CleanList(matcher.ForbiddenKeys);
            matcher.NpcPlugins = CleanList(matcher.NpcPlugins);
            matcher.ForbiddenNpcPlugins = CleanList(matcher.ForbiddenNpcPlugins);
            matcher.Factions = CleanList(matcher.Factions);
            matcher.ActorTypeKeywords = CleanList(matcher.ActorTypeKeywords);

            List<string> validPatterns = new();
            foreach (string pattern in CleanList(matcher.EditorIDPatterns))
            {
                try
                {
                    GetPattern(pattern);
                    validPatterns.Add(pattern);
                }
                catch (ArgumentException ex)
                {
                    Console.WriteLine("[Warning] " + owner + ": the EditorID pattern '" + pattern + "' is not a valid regular expression and is ignored (" + ex.Message + "). Remember that a backslash has to be written twice in JSON.");
                }
            }

            matcher.EditorIDPatterns = validPatterns;
        }

        private static List<SpellNpcMatcher> CleanMatchers(List<SpellNpcMatcher>? matchers, string owner)
        {
            List<SpellNpcMatcher> cleaned = new();
            foreach (SpellNpcMatcher matcher in matchers ?? new List<SpellNpcMatcher>())
            {
                if (matcher is null)
                    continue;

                CleanMatcher(matcher, owner);
                cleaned.Add(matcher);
            }

            return cleaned;
        }

        // ---- Spell rules (spellRules.json) ------------------------------------------------------------------------
        // A rule describes a kind of NPC and what it does with spells: which spells it must receive, whether it also takes part in the
        // regular distribution, and which spells it must never receive. If several rules match an NPC they are combined: the
        // must-receive spells add up, the must-not-receive spells add up and win over everything, and the regular distribution is
        // off if any of the rules turns it off.

        private sealed class CompiledRule
        {
            public CompiledRule(SpellRule definition) { Definition = definition; }

            public SpellRule Definition { get; }
            public List<ISpellGetter> ExplicitSpells { get; } = new();

            // The rule's FocusSkills, parsed.
            public List<Skill> FocusSkills { get; } = new();
        }

        // The combined effect of every rule that matches one NPC.
        private sealed class NpcSpellRules
        {
            public List<CompiledRule> Rules { get; } = new();
            public bool NaturalDistribution { get; set; } = true;
            public bool SpellsFromPerks { get; set; }
            public bool AllowAnyCastStyle { get; set; }
            // The must-not-receive selectors of every matching rule. Each keeps its own exception.
            public List<SpellBlockSelector> Blocking { get; } = new();

            // The CarryOverSpells selectors of every matching rule.
            public List<SpellSelector> CarryOver { get; } = new();

            public bool Blocks(ISpellGetter spell, SpellElement element, string? school, HashSet<string> keywords)
            {
                foreach (SpellBlockSelector block in Blocking)
                {
                    if (!SelectorMatches(block, spell, element, school, keywords))
                        continue;

                    // A spell that also matches the exception is not blocked by this rule.
                    if (SelectorMatches(block.Except, spell, element, school, keywords))
                        continue;

                    return true;
                }

                return false;
            }

            public bool Blocks(CachedSpell spell) => Blocks(spell.Spell, spell.Element, spell.School.ToString(), spell.Keywords);
        }

        // Keywords and factions of an NPC, only collected if a rule asks for them.
        private sealed class RuleTraits
        {
            private readonly Npc npc;
            private readonly IRaceGetter race;
            private readonly ILinkCache linkCache;
            private HashSet<string>? keywords;
            private HashSet<string>? factions;

            public RuleTraits(Npc npc, IRaceGetter race, ILinkCache linkCache)
            {
                this.npc = npc;
                this.race = race;
                this.linkCache = linkCache;
            }

            public HashSet<string> Keywords => keywords ??= CollectKeywords();
            public HashSet<string> Factions => factions ??= CollectFactions();

            private HashSet<string> CollectKeywords()
            {
                HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
                foreach (var keywordLink in npc.Keywords.EmptyIfNull())
                {
                    if (keywordLink.TryResolve(linkCache, out var keyword) && keyword.EditorID is not null)
                        result.Add(keyword.EditorID.Trim());
                }

                foreach (var keywordLink in race.Keywords.EmptyIfNull())
                {
                    if (keywordLink.TryResolve(linkCache, out var keyword) && keyword.EditorID is not null)
                        result.Add(keyword.EditorID.Trim());
                }

                return result;
            }

            private HashSet<string> CollectFactions()
            {
                HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
                foreach (RankPlacement? rankEntry in npc.Factions)
                {
                    if (rankEntry is not null && rankEntry.Faction.TryResolve(linkCache, out var faction) && faction.EditorID is not null)
                        result.Add(faction.EditorID.Trim());
                }

                return result;
            }
        }

        private static readonly List<CompiledRule> compiledRules = new();

        private static bool IsFromPlugin(ISpellGetter spell, string pluginSnippet)
        {
            return spell.FormKey.ModKey.FileName.String.Contains(pluginSnippet, StringComparison.OrdinalIgnoreCase);
        }

        // Spells that no tome teaches are only kept for rules that set IncludeNonTomeSpells, and only if the rule selects them by plugin or
        // keyword. They are marked ExclusiveOnly and never take part in the regular distribution.
        private static bool IsRulePluginSpell(ISpellGetter spell)
        {
            foreach (CompiledRule rule in compiledRules)
            {
                if (!rule.Definition.IncludeNonTomeSpells)
                    continue;

                SpellSelector mustReceive = rule.Definition.MustReceive;
                if (mustReceive.Plugins.Any(snippet => IsFromPlugin(spell, snippet)))
                    return true;

                if (mustReceive.Keywords.Count > 0)
                {
                    HashSet<string> keywords = CustomPerksPatcher.GetSpellKeywords(spell, Patcher.LinkCache);
                    if (mustReceive.Keywords.Any(keyword => keywords.Contains(keyword)))
                        return true;
                }
            }

            return false;
        }

        // True if the spell is picked by any part of the selector. An empty selector matches nothing.
        private static bool SelectorMatches(SpellSelector selector, ISpellGetter spell, SpellElement element, string? school, HashSet<string> keywords)
        {
            if (spell.EditorID is not null && selector.SpellIDs.Any(id => id.Equals(spell.EditorID, StringComparison.OrdinalIgnoreCase))) return true;
            if (selector.Plugins.Any(snippet => IsFromPlugin(spell, snippet))) return true;
            if (selector.Keywords.Any(keyword => keywords.Contains(keyword))) return true;
            if (selector.Elements.Any(name => name.Equals(element.ToString(), StringComparison.OrdinalIgnoreCase))) return true;
            return school is not null && selector.Schools.Any(name => name.Equals(school, StringComparison.OrdinalIgnoreCase));
        }

        private static SpellBlockSelector CleanBlockSelector(SpellBlockSelector? selector)
        {
            selector ??= new SpellBlockSelector();
            CleanSelector(selector);
            selector.Except = CleanSelector(selector.Except);
            return selector;
        }

        private static string? GetSchoolName(ISpellGetter spell)
        {
            return spell.HalfCostPerk != null && PerkMap.TryGetValue(spell.HalfCostPerk.FormKey, out var perkInfo) ? perkInfo.School.ToString() : null;
        }

        private static List<string> CleanList(List<string>? list)
        {
            return (list ?? new List<string>()).Where(entry => !string.IsNullOrWhiteSpace(entry)).Select(entry => entry.Trim()).ToList();
        }

        private static SpellSelector CleanSelector(SpellSelector? selector)
        {
            selector ??= new SpellSelector();
            selector.SpellIDs = CleanList(selector.SpellIDs);
            selector.Plugins = CleanList(selector.Plugins);
            selector.Keywords = CleanList(selector.Keywords);
            selector.Elements = CleanList(selector.Elements);
            selector.Schools = CleanList(selector.Schools);
            return selector;
        }

        // Loads spellRules.json (optional) and finds the spells its rules name.
        private static void LoadRules(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            compiledRules.Clear();
            spellGroups.Clear();
            if (!File.Exists(TUSConstants.SpellRulesPath))
                return;

            SpellRuleList ruleList = JsonHelper.LoadConfig<SpellRuleList>(TUSConstants.SpellRulesPath);
            HashSet<string> neededIDs = new(StringComparer.OrdinalIgnoreCase);

            foreach (SpellGroup group in ruleList.SpellGroups ?? new List<SpellGroup>())
            {
                if (!group.Enabled)
                    continue;

                group.Plugins = CleanList(group.Plugins);
                group.SpellIDs = CleanList(group.SpellIDs);
                group.Keywords = CleanList(group.Keywords);
                group.Members = CleanMatchers(group.Members, "Spell group '" + group.Name + "'");
                group.AlwaysGiven = CleanMatchers(group.AlwaysGiven, "Spell group '" + group.Name + "'");
                group.ExcludedNpcs = CleanMatchers(group.ExcludedNpcs, "Spell group '" + group.Name + "'");

                if (group.Plugins.Count == 0 && group.SpellIDs.Count == 0 && group.Keywords.Count == 0)
                {
                    Console.WriteLine("[Warning] Spell group '" + group.Name + "' has no Plugins, SpellIDs or Keywords, skipping it.");
                    continue;
                }

                if (group.Members.Count == 0 && group.AlwaysGiven.Count == 0)
                    Console.WriteLine("[Warning] Spell group '" + group.Name + "' has no Members or AlwaysGiven NPCs, so its spells will not be given to anyone.");

                spellGroups.Add(group);
            }

            foreach (SpellRule rule in ruleList.Rules)
            {
                if (!rule.Enabled)
                    continue;

                CleanMatcher(rule, "Spell rule '" + rule.Name + "'");
                rule.MustReceive = CleanSelector(rule.MustReceive);
                rule.CarryOverSpells = CleanSelector(rule.CarryOverSpells);
                rule.MustNotReceive = CleanBlockSelector(rule.MustNotReceive);

                if (!HasNpcCriteria(rule))
                {
                    Console.WriteLine("[Warning] Spell rule '" + rule.Name + "' has no NPC criteria (EditorIDKeys, RequiredEditorIDKeys, EditorIDPatterns, NameKeys, NpcPlugins, Factions or ActorTypeKeywords), skipping it so it doesn't apply to every NPC.");
                    continue;
                }

                rule.FocusSkills = CleanList(rule.FocusSkills);
                CompiledRule compiledRule = new(rule);
                foreach (string skillName in rule.FocusSkills)
                {
                    if (CustomPerksPatcher.TryParseSkill(skillName, out Skill focusSkill))
                        compiledRule.FocusSkills.Add(focusSkill);
                    else
                        Console.WriteLine("[Warning] Spell rule '" + rule.Name + "': '" + skillName + "' is not a skill name, so it is ignored in FocusSkills.");
                }

                compiledRules.Add(compiledRule);
                neededIDs.UnionWith(rule.MustReceive.SpellIDs);
            }

            if (neededIDs.Count > 0)
            {
                HashSet<string> foundIDs = new(StringComparer.OrdinalIgnoreCase);
                foreach (var spell in state.LoadOrder.PriorityOrder.Spell().WinningOverrides())
                {
                    if (spell.EditorID is null || !neededIDs.Contains(spell.EditorID))
                        continue;

                    foundIDs.Add(spell.EditorID);
                    foreach (CompiledRule rule in compiledRules)
                    {
                        if (rule.Definition.MustReceive.SpellIDs.Any(id => id.Equals(spell.EditorID, StringComparison.OrdinalIgnoreCase)))
                            rule.ExplicitSpells.Add(spell);
                    }
                }

                foreach (string id in neededIDs.Where(id => !foundIDs.Contains(id)))
                    Console.WriteLine("[Warning] Spell rule spell '" + id + "' was not found in the load order.");
            }

            // The carry-over compares the winning record of an NPC with the other versions of it, which needs every plugin's NPCs.
            if (compiledRules.Any(rule => rule.Definition.CarryOverSpells.SpellIDs.Count + rule.Definition.CarryOverSpells.Plugins.Count + rule.Definition.CarryOverSpells.Keywords.Count +
                                          rule.Definition.CarryOverSpells.Elements.Count + rule.Definition.CarryOverSpells.Schools.Count > 0))
                NpcVersions.EnsureBuilt(state);

            Console.WriteLine("Spell rules: " + compiledRules.Count + " active, " + spellGroups.Count + " spell groups.");
        }

        // Combines every rule that matches the NPC, or null if none does.
        private static NpcSpellRules? ResolveRules(Npc npc, RuleTraits traits)
        {
            if (compiledRules.Count == 0)
                return null;

            NpcSpellRules? result = null;
            foreach (CompiledRule rule in compiledRules)
            {
                string? failure = GetMatcherFailure(rule.Definition, npc, traits);
                if (failure is not null)
                {
                    PatchReport.Trace(npc, "Spell rule '" + rule.Definition.Name + "' does not apply: " + failure);
                    continue;
                }

                result ??= new NpcSpellRules();
                result.Rules.Add(rule);
                if (!rule.Definition.NaturalDistribution)
                    result.NaturalDistribution = false;
                if (rule.Definition.SpellsFromPerks)
                    result.SpellsFromPerks = true;
                if (rule.Definition.AllowAnyCastStyle)
                    result.AllowAnyCastStyle = true;

                result.Blocking.Add(rule.Definition.MustNotReceive);

                SpellSelector carryOver = rule.Definition.CarryOverSpells;
                if (carryOver.SpellIDs.Count + carryOver.Plugins.Count + carryOver.Keywords.Count + carryOver.Elements.Count + carryOver.Schools.Count > 0)
                    result.CarryOver.Add(carryOver);

                PatchReport.Add(npc, "Spell rule applies: " + rule.Definition.Name);
            }

            return result;
        }

        // ---- General rules --------------------------------------------------------------------------------------

        // Races with their own casting animations. They can only cast spells that cast exactly like the vanilla spells they already have
        // (same cast type, target type, equip slot and cast duration), so they never receive anything else, and are never widened
        // to concentration or ground-targeted spells.
        private static readonly HashSet<FormKey> RestrictedAnimationRaces = new()
        {
            Skyrim.Race.DragonPriestRace.FormKey,
            Skyrim.Race.HagravenRace.FormKey
        };

        private static (CastType Cast, TargetType Target, FormKey Equipment, double Duration) GetCastSignature(ISpellGetter spell)
        {
            return (spell.CastType, spell.TargetType, spell.EquipmentType.FormKey, Math.Round(spell.CastDuration, 2));
        }

        // NPCs with any of these in their EditorID or name are never touched.
        private static readonly string[] NpcSkipKeywords = { "summon", "ghost", "spirit", "fx", "test" };

        private static readonly HashSet<string> VanillaMasters = new(StringComparer.OrdinalIgnoreCase)
        {
            "Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm"
        };

        // Names are matched as whole words, so "Stormcloak" is not a storm mage and "Voice" is not ice.
        private static readonly Regex FireNameWords = new(@"\b(pyromancer|flame)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex FrostNameWords = new(@"\b(cryomancer|frost|ice)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ShockNameWords = new(@"\b(electromancer|storm|shock)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PoisonNameWords = new(@"\b(poisoner|afflicted|venom|toxin)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex NecromancyNameWords = new(@"\b(necromancer|reanimator)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SummoningNameWords = new(@"\b(conjurer|summoner)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly List<CachedSpell> cachedSpells = new();
        private static readonly HashSet<FormKey> encounterableNpcs = new();
        private static readonly HashSet<FormKey> givenNpcs = new();


        // The blacklist settings. Spells in here are never given to anyone, not even by a spell rule that names them.
        private static readonly HashSet<string> globallyBlockedSpells = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<ModKey> globallyBlockedPlugins = new();

        // A spell is blacklisted by its plugin, its EditorID, or its FormKey written as text (like 012345:Skyrim.esm).
        private static bool IsGloballyBlocked(ISpellGetter spell)
        {
            return globallyBlockedPlugins.Contains(spell.FormKey.ModKey) ||
                   (spell.EditorID is not null && globallyBlockedSpells.Contains(spell.EditorID)) ||
                   globallyBlockedSpells.Contains(spell.FormKey.ToString());
        }
        private static int npcsGivenSpells;
        private static int spellsGiven;

        // True once Prepare has run. Rules can also be loaded without the spell distribution, for the rules that only affect classes and perks.
        private static bool spellsEnabled;

        public static void Reset()
        {
            cachedSpells.Clear();
            encounterableNpcs.Clear();
            spellsEnabled = false;
            compiledRules.Clear();
            spellGroups.Clear();
            givenNpcs.Clear();
            globallyBlockedSpells.Clear();
            globallyBlockedPlugins.Clear();
            npcsGivenSpells = 0;
            spellsGiven = 0;
        }

        public static void PrintSummary()
        {
            if (cachedSpells.Count == 0)
                return;

            Console.WriteLine("Spell distribution: " + spellsGiven + " spells given to " + npcsGivenSpells + " NPCs (" + cachedSpells.Count + " spells available).\n");
        }

        // Loads only spellRules.json, for when the spell distribution is off but rules (like FocusSkills) should still work.
        public static void PrepareRules(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            Reset();
            LoadRules(state);
        }

        // The skills a rule says the NPC is built around, or null if no rule with FocusSkills matches it.
        internal static List<Skill>? GetFocusSkills(Npc npc, IRaceGetter race, ILinkCache linkCache, bool report = false)
        {
            if (!compiledRules.Any(rule => rule.FocusSkills.Count > 0))
                return null;

            RuleTraits traits = new(npc, race, linkCache);
            List<Skill>? focus = null;
            foreach (CompiledRule rule in compiledRules)
            {
                if (rule.FocusSkills.Count == 0)
                    continue;

                string? failure = GetMatcherFailure(rule.Definition, npc, traits);
                if (failure is not null)
                {
                    if (report)
                        PatchReport.Trace(npc, "Focus skills of rule '" + rule.Definition.Name + "' do not apply: " + failure);

                    continue;
                }

                focus ??= new List<Skill>();
                foreach (Skill skill in rule.FocusSkills)
                {
                    if (!focus.Contains(skill))
                        focus.Add(skill);
                }

                if (report)
                    PatchReport.Add(npc, "Skill focus from rule '" + rule.Definition.Name + "': " + string.Join(", ", rule.FocusSkills));
            }

            return focus;
        }

        // Collects the spells that can be handed out and the NPCs that actually appear in the world. Call once before the NPC loop.
        public static void Prepare(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            Reset();
            var settings = Patcher.ModSettings.Value.NPCs;
            LoadRules(state);

            foreach (var placedNpc in state.LoadOrder.PriorityOrder.PlacedNpc().WinningOverrides())
            {
                if (placedNpc.Base != null && !placedNpc.Base.IsNull)
                    encounterableNpcs.Add(placedNpc.Base.FormKey);
            }

            foreach (var leveledList in state.LoadOrder.PriorityOrder.LeveledNpc().WinningOverrides())
            {
                if (leveledList.Entries == null)
                    continue;

                foreach (var entry in leveledList.Entries)
                {
                    if (entry.Data != null && !entry.Data.Reference.IsNull)
                        encounterableNpcs.Add(entry.Data.Reference.FormKey);
                }
            }

            globallyBlockedSpells.UnionWith(settings.BlacklistedSpells.Where(entry => !string.IsNullOrWhiteSpace(entry)).Select(entry => entry.Trim()));
            globallyBlockedPlugins.UnionWith(settings.BlacklistedSpellPlugins);

            // Only spells the player can learn from a book are handed out.
            HashSet<FormKey> learnableSpellKeys = new();
            foreach (var book in state.LoadOrder.PriorityOrder.Book().WinningOverrides())
            {
                if (book.Teaches is IBookSpellGetter bookSpell && !bookSpell.Spell.IsNull)
                    learnableSpellKeys.Add(bookSpell.Spell.FormKey);
            }

            var rawSpells = state.LoadOrder.PriorityOrder.Spell().WinningOverrides()
                .Where(s =>
                    s.Type == SpellType.Spell &&
                    s.BaseCost > 0 &&
                    s.HalfCostPerk != null &&
                    PerkMap.ContainsKey(s.HalfCostPerk.FormKey) &&
                    s.EquipmentType != null &&
                    (s.EquipmentType.FormKey == Skyrim.EquipType.EitherHand.FormKey ||
                     s.EquipmentType.FormKey == Skyrim.EquipType.LeftHand.FormKey ||
                     s.EquipmentType.FormKey == Skyrim.EquipType.RightHand.FormKey) &&
                    (learnableSpellKeys.Contains(s.FormKey) || IsRulePluginSpell(s)) &&
                    !IsGloballyBlocked(s) &&
                    !IsTiedToUniqueEntityOrLocation(s, state.LinkCache));

            foreach (var spell in rawSpells)
            {
                var perkData = PerkMap[spell.HalfCostPerk!.FormKey];
                HashSet<string> spellKeywords = CustomPerksPatcher.GetSpellKeywords(spell, Patcher.LinkCache);

                cachedSpells.Add(new CachedSpell
                {
                    Spell = spell,
                    FormKey = spell.FormKey,
                    BaseCost = spell.BaseCost,
                    Element = CustomPerksPatcher.GetSpellElement(spell, Patcher.LinkCache),
                    School = perkData.School,
                    RequiredLevel = perkData.Level,
                    GroupIndices = GetGroupIndices(spell, spellKeywords),
                    Keywords = spellKeywords,
                    ExclusiveOnly = !learnableSpellKeys.Contains(spell.FormKey)
                });
            }

            Console.WriteLine("Spell distribution: " + cachedSpells.Count + " spells available, " + encounterableNpcs.Count + " NPCs appear in the world.");
            spellsEnabled = true;
        }

        // ---- Spell classification helpers (ported) ------------------------------------------------------------

        // Teleports, portals, quest-bound and follower-bound spells can't be given to arbitrary NPCs.
        private static bool IsTiedToUniqueEntityOrLocation(ISpellGetter spell, ILinkCache<ISkyrimMod, ISkyrimModGetter> linkCache)
        {
            string edid = spell.EditorID?.ToLowerInvariant() ?? "";
            string name = spell.Name?.String?.ToLowerInvariant() ?? "";

            if (name.Contains("teleport") || edid.Contains("teleport") ||
                name.Contains("recall") || edid.Contains("recall") ||
                name.Contains("portal") || edid.Contains("portal") ||
                name.Contains("dimension") || edid.Contains("dimension") ||
                name.Contains("milestone") || edid.Contains("playerhome") || edid.Contains("planewalk"))
            {
                return true;
            }

            if (spell.Effects == null) return false;

            foreach (var effect in spell.Effects)
            {
                if (HasUniqueConditions(effect.Conditions)) return true;

                if (effect.BaseEffect.TryResolve(linkCache, out var mgef))
                {
                    if (HasUniqueConditions(mgef.Conditions)) return true;
                    if (CheckEffectForLocationsAndFollowers(mgef, linkCache)) return true;
                }
            }

            return false;
        }

        private static bool HasUniqueConditions(IReadOnlyList<IConditionGetter>? conditions)
        {
            if (conditions == null) return false;

            foreach (var condition in conditions)
            {
                if (condition?.Data == null) continue;

                var functionProperty = condition.Data.GetType().GetProperty("Function");
                if (functionProperty != null)
                {
                    var functionValue = functionProperty.GetValue(condition.Data);
                    if (functionValue != null)
                    {
                        string funcName = functionValue.ToString() ?? "";

                        if (funcName == "GetIsID" ||
                            funcName == "GetInCell" ||
                            funcName == "GetInWorldspace" ||
                            funcName == "GetStage" ||
                            funcName == "GetStageDone" ||
                            funcName == "GetQuestCompleted" ||
                            funcName == "GetQuestRunning")
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        private static bool CheckEffectForLocationsAndFollowers(IMagicEffectGetter mgef, ILinkCache<ISkyrimMod, ISkyrimModGetter> linkCache)
        {
            string[] potentialPropertyNames = { "AssociatedItem", "AssociatedDisplayItem", "AssocItem" };

            foreach (var propName in potentialPropertyNames)
            {
                var property = mgef.GetType().GetProperty(propName);
                if (property != null)
                {
                    var value = property.GetValue(mgef);

                    if (value is IFormLinkGetter formLink)
                    {
                        if (formLink.TryResolve<INpcGetter>(linkCache, out var summonedNpc))
                        {
                            if (summonedNpc.Configuration?.Flags.HasFlag(NpcConfiguration.Flag.Unique) == true)
                                return true;

                            if (summonedNpc.Factions != null)
                            {
                                foreach (var factionEntry in summonedNpc.Factions)
                                {
                                    uint fid = factionEntry.Faction.FormKey.ID;
                                    if (fid == 0x05C84D || fid == 0x05C84E || fid == 0x0BD732 || fid == 0x0E0CD9)
                                        return true;
                                }
                            }
                        }
                        else if (formLink.TryResolve<ICellGetter>(linkCache, out _)) return true;
                        else if (formLink.TryResolve<IWorldspaceGetter>(linkCache, out _)) return true;
                        else if (formLink.TryResolve<ILocationGetter>(linkCache, out _)) return true;
                        else if (formLink.TryResolve<IDoorGetter>(linkCache, out _)) return true;
                        else if (formLink.TryResolve<IQuestGetter>(linkCache, out _)) return true;
                    }
                }
            }

            return false;
        }

        // The element an NPC is built around: from its name or EditorID if it says so, otherwise from the spells it already knows.
        private static SpellElement GetNpcArchetype(string editorID, string name, List<ISpellGetter> knownSpells, ILinkCache linkCache)
        {
            if (FireNameWords.IsMatch(name) || editorID.Contains("pyromancer")) return SpellElement.Fire;
            if (FrostNameWords.IsMatch(name) || editorID.Contains("cryomancer")) return SpellElement.Frost;
            if (ShockNameWords.IsMatch(name) || editorID.Contains("electromancer")) return SpellElement.Shock;
            if (PoisonNameWords.IsMatch(name) || editorID.Contains("poison")) return SpellElement.Poison;
            if (NecromancyNameWords.IsMatch(name) || editorID.Contains("necromancer")) return SpellElement.Necromancy;
            if (SummoningNameWords.IsMatch(name) || editorID.Contains("conjurer") || editorID.Contains("summoner")) return SpellElement.Summoning;

            int fireCount = 0, frostCount = 0, shockCount = 0, poisonCount = 0, summoningCount = 0, necromancyCount = 0;
            foreach (ISpellGetter spell in knownSpells)
            {
                switch (CustomPerksPatcher.GetSpellElement(spell, linkCache))
                {
                    case SpellElement.Fire: fireCount++; break;
                    case SpellElement.Frost: frostCount++; break;
                    case SpellElement.Shock: shockCount++; break;
                    case SpellElement.Poison: poisonCount++; break;
                    case SpellElement.Summoning: summoningCount++; break;
                    case SpellElement.Necromancy: necromancyCount++; break;
                }
            }

            int activeElements = (fireCount > 0 ? 1 : 0) + (frostCount > 0 ? 1 : 0) + (shockCount > 0 ? 1 : 0) +
                                 (poisonCount > 0 ? 1 : 0) + (summoningCount > 0 ? 1 : 0) + (necromancyCount > 0 ? 1 : 0);
            if (activeElements > 1) return SpellElement.Mixed;

            if (fireCount > 0) return SpellElement.Fire;
            if (frostCount > 0) return SpellElement.Frost;
            if (shockCount > 0) return SpellElement.Shock;
            if (poisonCount > 0) return SpellElement.Poison;
            if (summoningCount > 0) return SpellElement.Summoning;
            if (necromancyCount > 0) return SpellElement.Necromancy;

            return SpellElement.None;
        }

        // All real spells behind a spell record, looking through leveled spell lists.
        private static IEnumerable<ISpellGetter> GetAllBaseSpells(IFormLinkGetter<ISpellRecordGetter> effectLink, ILinkCache linkCache, HashSet<FormKey> visited)
        {
            if (!effectLink.TryResolve(linkCache, out var resolvedEffect) || !visited.Add(resolvedEffect.FormKey))
                yield break;

            if (resolvedEffect is ISpellGetter spell)
            {
                yield return spell;
            }
            else if (resolvedEffect is ILeveledSpellGetter leveledSpell && leveledSpell.Entries != null)
            {
                foreach (var entry in leveledSpell.Entries)
                {
                    if (entry.Data != null && entry.Data.Reference != null)
                    {
                        foreach (var nestedSpell in GetAllBaseSpells(entry.Data.Reference, linkCache, visited))
                            yield return nestedSpell;
                    }
                }
            }
        }

        // Some spells only work for certain races or keywords, check that the NPC can actually cast them.
        private static bool CasterSatisfiesSpellConditions(ISpellGetter spell, INpcGetter npc, IRaceGetter race)
        {
            if (spell.Effects == null) return true;

            var spellEffectConditions = spell.Effects.SelectMany(e => e.Conditions ?? Enumerable.Empty<IConditionGetter>());

            foreach (var condition in spellEffectConditions)
            {
                if (condition == null) continue;

                try
                {
                    dynamic dynamicCondition = condition;
                    var runOn = dynamicCondition.RunOn;
                    if ((int)runOn != 0 && runOn.ToString() != "Subject") continue;
                }
                catch
                {
                    // Fallback for variation in Mutagen versions
                }

                try
                {
                    dynamic funcData = condition.Data;
                    if (funcData == null) continue;

                    Condition.Function function = (Condition.Function)funcData.Function;
                    object paramOne = funcData.ParameterOne;

                    if (function == Condition.Function.GetIsRace && paramOne is IFormLinkGetter raceLink)
                    {
                        bool matchesRace = npc.Race.FormKey == raceLink.FormKey;
                        if (condition.CompareOperator == CompareOperator.EqualTo && !matchesRace) return false;
                        if (condition.CompareOperator == CompareOperator.NotEqualTo && matchesRace) return false;
                    }

                    if (function == Condition.Function.HasKeyword && paramOne is IFormLinkGetter keywordLink)
                    {
                        var combinedKeywords = new HashSet<FormKey>();
                        if (npc.Keywords != null) combinedKeywords.UnionWith(npc.Keywords.Select(k => k.FormKey));
                        if (race.Keywords != null) combinedKeywords.UnionWith(race.Keywords.Select(k => k.FormKey));

                        bool hasTargetKeyword = combinedKeywords.Contains(keywordLink.FormKey);
                        if (condition.CompareOperator == CompareOperator.EqualTo && !hasTargetKeyword) return false;
                        if (condition.CompareOperator == CompareOperator.NotEqualTo && hasTargetKeyword) return false;
                    }
                }
                catch
                {
                    continue;
                }
            }

            return true;
        }

        // The highest rank of each school's spell perks the NPC already has.
        private static Dictionary<MagicSchool, PerkLevel> DetermineHighestPerks(Npc npc)
        {
            var highestPerks = new Dictionary<MagicSchool, PerkLevel>();
            if (npc.Perks == null) return highestPerks;

            foreach (var perkRef in npc.Perks)
            {
                if (PerkMap.TryGetValue(perkRef.Perk.FormKey, out var perkInfo))
                {
                    highestPerks.TryGetValue(perkInfo.School, out var currentHighest);
                    if (perkInfo.Level > currentHighest)
                        highestPerks[perkInfo.School] = perkInfo.Level;
                }
            }

            return highestPerks;
        }

        private static float CalculateEstimatedMagicka(Npc npc, int level)
        {
            float magicka = 100f + npc.Configuration.MagickaOffset;

            if (npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique))
                magicka += (level - 1) * 10f;
            else
                magicka += (level - 1) * 4f;

            return magicka;
        }

        // ---- The distribution -------------------------------------------------------------------------------------

        private const int ArchmageLevel = 40;

        // Unique NPCs count as archmages from a lower level, but not below it: a low level unique mage must not be given
        // every element, concentration or ground-targeted spells.
        private const int UniqueArchmageLevel = 30;

        private static bool IsArchmage(Npc npc, int level)
        {
            return level >= ArchmageLevel || (level >= UniqueArchmageLevel && npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique));
        }

        private static bool Skip(Npc npc, string reason)
        {
            PatchReport.SpellSkipped(npc, reason);
            return false;
        }

        // The level TUS gave the NPC, so spell tiers match what the NPC will actually be.
        private static int GetNpcLevel(Npc npc)
        {
            int level = (npc.Configuration.Level as NpcLevel)?.Level ?? 0;
            if (level <= 0)
                level = npc.Configuration.CalcMinLevel > 0 ? npc.Configuration.CalcMinLevel : 1;

            return level;
        }

        // The highest spell tier a level allows.
        private static PerkLevel GetLevelTier(int level)
        {
            if (level >= 50) return PerkLevel.Master;
            if (level >= 40) return PerkLevel.Expert;
            if (level >= 25) return PerkLevel.Adept;
            if (level >= 10) return PerkLevel.Apprentice;
            if (level >= 1) return PerkLevel.Novice;
            return PerkLevel.None;
        }

        private static bool AddSpells(Npc npc, List<ISpellGetter> spellsToAdd)
        {
            if (spellsToAdd.Count == 0) return false;

            npc.ActorEffect ??= new ExtendedList<IFormLinkGetter<ISpellRecordGetter>>();
            foreach (var spellToAdd in spellsToAdd)
                npc.ActorEffect.Add(spellToAdd.ToLink());

            if (givenNpcs.Add(npc.FormKey))
                ++npcsGivenSpells;

            spellsGiven += spellsToAdd.Count;
            PatchReport.Add(npc, "Spells added (" + spellsToAdd.Count + "): " + string.Join(", ", spellsToAdd.Select(spell => spell.EditorID ?? spell.FormKey.ToString())));
            return true;
        }

        // Adds back the spells the rules want kept (CarryOverSpells) that another version of the NPC in the load order has but the winning record
        // lacks. This happens when a later plugin overrides the NPC without a spell an earlier plugin gave it.
        private static bool CarryOverSpells(Npc npc, NpcSpellRules rules, ILinkCache linkCache)
        {
            if (rules.CarryOver.Count == 0)
                return false;

            HashSet<FormKey> known = new();
            HashSet<FormKey> visited = new();
            foreach (var spellLink in npc.ActorEffect.EmptyIfNull())
            {
                known.Add(spellLink.FormKey);
                foreach (ISpellGetter knownSpell in GetAllBaseSpells(spellLink, linkCache, visited))
                    known.Add(knownSpell.FormKey);
            }

            List<ISpellGetter> toAdd = new();
            int versionsSearched = 0;
            foreach (var (versionPlugin, version) in NpcVersions.Of(npc.FormKey))
            {
                ++versionsSearched;
                foreach (var spellLink in version.ActorEffect.EmptyIfNull())
                {
                    if (known.Contains(spellLink.FormKey))
                        continue;

                    if (spellLink.TryResolve(linkCache) is not ISpellGetter spell)
                        continue;

                    if (IsGloballyBlocked(spell))
                        continue;

                    SpellElement element = CustomPerksPatcher.GetSpellElement(spell, linkCache);
                    HashSet<string> keywords = CustomPerksPatcher.GetSpellKeywords(spell, linkCache);
                    string? school = GetSchoolName(spell);
                    if (!rules.CarryOver.Any(selector => SelectorMatches(selector, spell, element, school, keywords)))
                        continue;

                    known.Add(spellLink.FormKey);
                    toAdd.Add(spell);
                    PatchReport.Add(npc, "Spell carried over from " + versionPlugin.FileName.String + ": " + (spell.EditorID ?? spell.FormKey.ToString()));
                }
            }

            PatchReport.Trace(npc, "Spell carry-over: looked through " + versionsSearched + " versions of this NPC in the load order, found " + toAdd.Count + " spells to carry over");
            return AddSpells(npc, toAdd);
        }

        // Gives the NPC the spells its rules say it must receive. Explicit spells are given as they are. Spells selected by plugin
        // are limited by the NPC's level, magicka and race, like regular spells. Races with their own casting animations only get
        // spells that cast like their vanilla ones. Anything the rules forbid is never given, even if another rule asks for it.
        private static bool AddRuleSpells(Npc npc, NpcSpellRules rules, ILinkCache linkCache, IRaceGetter race)
        {
            int npcLevel = GetNpcLevel(npc);
            PerkLevel tierCap = GetLevelTier(npcLevel);
            float npcMagicka = CalculateEstimatedMagicka(npc, npcLevel);
            bool isArchmage = IsArchmage(npc, npcLevel);
            bool isRestrictedRace = RestrictedAnimationRaces.Contains(race.FormKey);
            bool strictCastStyle = isRestrictedRace && !rules.AllowAnyCastStyle;

            HashSet<FormKey> knownSpellKeys = new();
            var vanillaCastSignatures = new HashSet<(CastType Cast, TargetType Target, FormKey Equipment, double Duration)>();
            if (npc.ActorEffect != null)
            {
                HashSet<FormKey> visited = new();
                foreach (var effectLink in npc.ActorEffect)
                {
                    knownSpellKeys.Add(effectLink.FormKey);
                    foreach (ISpellGetter knownSpell in GetAllBaseSpells(effectLink, linkCache, visited))
                    {
                        knownSpellKeys.Add(knownSpell.FormKey);
                        if (knownSpell.Type == SpellType.Spell && (isRestrictedRace || (VanillaMasters.Contains(knownSpell.FormKey.ModKey.FileName.String) && knownSpell.BaseCost > 0)))
                            vanillaCastSignatures.Add(GetCastSignature(knownSpell));
                    }
                }
            }

            if (isRestrictedRace)
                PatchReport.Trace(npc, "Cast styles learned from the NPC's own spells: " + vanillaCastSignatures.Count + (rules.AllowAnyCastStyle
                    ? " (not used, a rule allows any cast style)"
                    : ". Because this race has its own casting animations, must-receive spells have to cast exactly like one of them, so none are given if this is 0 (set AllowAnyCastStyle on the rule to lift this)"));

            List<ISpellGetter> spellsToAdd = new();
            HashSet<FormKey> chosen = new();

            // Spells named by EditorID.
            foreach (CompiledRule rule in rules.Rules)
            {
                foreach (ISpellGetter spell in rule.ExplicitSpells)
                {
                    if (knownSpellKeys.Contains(spell.FormKey) || chosen.Contains(spell.FormKey)) continue;

                    if (IsGloballyBlocked(spell))
                    {
                        PatchReport.Trace(npc, "Spell rule '" + rule.Definition.Name + "': " + spell.EditorID + " not given, it is on the spell blacklist");
                        continue;
                    }

                    if (rules.Blocks(spell, CustomPerksPatcher.GetSpellElement(spell, linkCache), GetSchoolName(spell), CustomPerksPatcher.GetSpellKeywords(spell, linkCache)))
                    {
                        PatchReport.Trace(npc, "Spell rule '" + rule.Definition.Name + "': " + spell.EditorID + " not given, a rule forbids it");
                        continue;
                    }

                    if (strictCastStyle && !vanillaCastSignatures.Contains(GetCastSignature(spell)))
                    {
                        PatchReport.Trace(npc, "Spell rule '" + rule.Definition.Name + "': " + spell.EditorID + " not given, it doesn't cast like this race's vanilla spells");
                        continue;
                    }

                    chosen.Add(spell.FormKey);
                    spellsToAdd.Add(spell);
                }
            }

            // Spells selected by plugin or keyword. A spell that no tome teaches only counts for a rule that allows it.
            if (rules.Rules.Any(rule => rule.Definition.MustReceive.Plugins.Count > 0 || rule.Definition.MustReceive.Keywords.Count > 0))
            {
                int candidates = 0, notTaughtByATome = 0, alreadyKnown = 0, blocked = 0, tooHighTier = 0, tooCostly = 0, needsArchmage = 0, notCastStyle = 0, otherReasons = 0;
                foreach (CachedSpell cachedSpell in cachedSpells)
                {
                    bool selected = false;
                    bool allowed = false;
                    foreach (CompiledRule rule in rules.Rules)
                    {
                        SpellSelector mustReceive = rule.Definition.MustReceive;
                        if (!mustReceive.Plugins.Any(snippet => IsFromPlugin(cachedSpell.Spell, snippet)) &&
                            !mustReceive.Keywords.Any(keyword => cachedSpell.Keywords.Contains(keyword))) continue;

                        selected = true;
                        if (rule.Definition.IncludeNonTomeSpells || !cachedSpell.ExclusiveOnly)
                        {
                            allowed = true;
                            break;
                        }
                    }

                    if (!selected) continue;
                    ++candidates;

                    if (!allowed) { ++notTaughtByATome; continue; }
                    if (knownSpellKeys.Contains(cachedSpell.FormKey) || chosen.Contains(cachedSpell.FormKey)) { ++alreadyKnown; continue; }
                    if (rules.Blocks(cachedSpell)) { ++blocked; continue; }
                    if (cachedSpell.RequiredLevel > tierCap) { ++tooHighTier; continue; }
                    if (cachedSpell.BaseCost > npcMagicka) { ++tooCostly; continue; }

                    // Concentration and ground-targeted spells are reserved for high level casters, like in the regular distribution.
                    if (!isArchmage && (cachedSpell.Spell.CastType == CastType.Concentration || cachedSpell.Spell.TargetType == TargetType.TargetLocation)) { ++needsArchmage; continue; }

                    if (strictCastStyle && !vanillaCastSignatures.Contains(GetCastSignature(cachedSpell.Spell))) { ++notCastStyle; continue; }
                    if (!CasterSatisfiesSpellConditions(cachedSpell.Spell, npc, race)) { ++otherReasons; continue; }

                    chosen.Add(cachedSpell.FormKey);
                    spellsToAdd.Add(cachedSpell.Spell);
                }

                PatchReport.Trace(npc, "Must-receive by plugin or keyword: " + candidates + " matching spells in the spell pool. Level " + npcLevel + " allows spell tier up to " + tierCap +
                    ", estimated magicka " + Math.Round(npcMagicka) + ", archmage " + isArchmage + ". Not taught by any spell tome " + notTaughtByATome +
                    " (set IncludeNonTomeSpells on the rule to allow these), already known " + alreadyKnown + ", forbidden by a rule " + blocked +
                    ", tier too high " + tooHighTier + ", too expensive " + tooCostly + ", concentration or ground-targeted (needs archmage) " + needsArchmage + ", doesn't cast like the race's own spells " + notCastStyle + ", other " + otherReasons +
                    ". If the pool count is 0, no spell with that plugin or keyword passed the pool filters (a castable hand spell with a school perk, learnable from a tome or allowed by IncludeNonTomeSpells, and not tied to a quest or location).");
            }

            if (spellsToAdd.Count == 0)
            {
                PatchReport.Trace(npc, "Spell rules: no must-receive spell was added (none fit, or all were already known or forbidden)");
                return false;
            }

            return AddSpells(npc, spellsToAdd);
        }

        // Gives the NPC fitting spells. Call after the NPC's static level has been set. Returns true if spells were added.
        public static bool DistributeSpells(Npc npc, ILinkCache linkCache)
        {
            if (!spellsEnabled) return false;

            if (npc.IsDeleted) return Skip(npc, "deleted record");
            if (npc.FormKey == Skyrim.Npc.Player.FormKey) return false;
            if (npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.SpellList)) return Skip(npc, "inherits its template's spell list (a rule has to match the template record itself, not the NPCs that inherit from it)");

            if (!npc.Race.TryResolve(linkCache, out var race)) return Skip(npc, "race not found");
            if (race.Flags.HasFlag(Race.Flag.Child)) return Skip(npc, "child race");

            bool isAllowedActorType = race.FormKey == Skyrim.Race.DragonPriestRace.FormKey ||
                                      race.FormKey == Skyrim.Race.HagravenRace.FormKey ||
                                      (race.Keywords != null && race.Keywords.Any(k => k.FormKey == Skyrim.Keyword.ActorTypeNPC.FormKey));
            if (!isAllowedActorType) return Skip(npc, "race is not a humanoid, dragon priest or hagraven");

            bool isRestrictedRace = RestrictedAnimationRaces.Contains(race.FormKey);

            string editorId = npc.EditorID?.ToLowerInvariant() ?? "";
            string npcNameLower = npc.Name?.String?.ToLowerInvariant() ?? "";

            RuleTraits? traits = compiledRules.Count > 0 || spellGroups.Count > 0 ? new RuleTraits(npc, race, linkCache) : null;
            NpcSpellRules? rules = traits is null ? null : ResolveRules(npc, traits);
            NpcGroupAccess groupAccess = traits is null ? new NpcGroupAccess() : ResolveGroups(npc, traits);

            if (compiledRules.Count == 0 && spellGroups.Count == 0)
                PatchReport.Trace(npc, "No spell rules or groups are loaded: spellRules.json is missing from the settings data folder, is empty, or every rule in it is disabled");

            // The name-based skips only apply to NPCs no rule names. A rule that matches an NPC (including a template record that
            // other NPCs inherit their spell list from) is an explicit choice, so "template" or "test" in its EditorID can't drop it.
            if (rules is null)
            {
                if (NpcSkipKeywords.Any(keyword => editorId.Contains(keyword) || npcNameLower.Contains(keyword))) return Skip(npc, "name or EditorID contains a skip word (summon, ghost, spirit, fx, test)");
                if (editorId.Contains("template") || editorId.Contains("dummy") || editorId.Contains("test") || editorId.Contains("preset") || npcNameLower.Contains("preset")) return Skip(npc, "EditorID or name marks it as a template, dummy, test or preset");
            }

            // Carried-over spells come first: they are real spells of the NPC, so the distribution after them counts them as known. Spells a rule
            // adds with MustReceive come last, so they don't change which element or school the NPC counts as.
            bool changed = rules is not null && CarryOverSpells(npc, rules, linkCache);
            if (rules is null || rules.NaturalDistribution)
                changed |= DistributeRegularSpells(npc, linkCache, race, rules, groupAccess, isRestrictedRace, editorId, npcNameLower);
            else
                PatchReport.Trace(npc, "Regular spell distribution is turned off by a spell rule");

            if (rules is not null)
                changed |= AddRuleSpells(npc, rules, linkCache, race);

            return changed;
        }

        // The regular distribution: spells that fit the NPC's schools, element, level tier, cast style and magicka.
        private static bool DistributeRegularSpells(Npc npc, ILinkCache linkCache, IRaceGetter race, NpcSpellRules? rules, NpcGroupAccess groupAccess, bool isRestrictedRace, string editorId, string npcNameLower)
        {
            bool isUnique = npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique);
            if (!encounterableNpcs.Contains(npc.FormKey) && !isUnique)
                return Skip(npc, "not placed in the world, not in a leveled list and not unique");

            int npcLevel = GetNpcLevel(npc);

            // Spells the NPC already knows.
            HashSet<FormKey> npcKnownSpellKeys = new();
            List<ISpellGetter> flattenedSpells = new();
            if (npc.ActorEffect != null)
            {
                HashSet<FormKey> visited = new();
                foreach (var effectLink in npc.ActorEffect)
                {
                    npcKnownSpellKeys.Add(effectLink.FormKey);
                    flattenedSpells.AddRange(GetAllBaseSpells(effectLink, linkCache, visited));
                }
            }

            SpellElement npcArchetype = GetNpcArchetype(editorId, npcNameLower, flattenedSpells, linkCache);
            float npcMagicka = CalculateEstimatedMagicka(npc, npcLevel);

            bool isMagicUser = false;
            Dictionary<MagicSchool, int> schoolTallies = new();
            Dictionary<MagicSchool, PerkLevel> highestKnownSpellLevels = new();

            // Track highest known tier per unique element combo
            Dictionary<(MagicSchool School, SpellElement Element), PerkLevel> highestKnownSpellLevelsElement = new();

            bool spellsFromPerks = rules is not null && rules.SpellsFromPerks;

            // A rule can lift the cast style limits of races with their own casting animations.
            bool anyCastStyle = rules is not null && rules.AllowAnyCastStyle;
            bool strictCastStyle = isRestrictedRace && !anyCastStyle;
            var allowedCastTypes = new HashSet<CastType>();
            var allowedTargetTypes = new HashSet<TargetType>();
            float maxAllowedCastTime = 1.0f;
            var vanillaCastSignatures = new HashSet<(CastType Cast, TargetType Target, FormKey Equipment, double Duration)>();

            // Necromancers and summoners are magic users even before they know any spell.
            if (npcArchetype == SpellElement.Necromancy || npcArchetype == SpellElement.Summoning)
            {
                isMagicUser = true;
                allowedCastTypes.Add(CastType.FireAndForget);
                allowedTargetTypes.Add(TargetType.Aimed);
            }

            foreach (var existingSpell in flattenedSpells)
            {
                npcKnownSpellKeys.Add(existingSpell.FormKey);

                // For races with their own casting animations (dragon priests, hagravens), every spell the NPC already casts shows what its
                // animations can do, whatever its cost or plugin. Only the cast style is learned here, so this doesn't make the NPC a magic user.
                if (isRestrictedRace && existingSpell.Type == SpellType.Spell)
                {
                    vanillaCastSignatures.Add(GetCastSignature(existingSpell));
                    allowedCastTypes.Add(existingSpell.CastType);
                    allowedTargetTypes.Add(existingSpell.TargetType);
                    if (existingSpell.CastDuration > maxAllowedCastTime)
                        maxAllowedCastTime = existingSpell.CastDuration;
                }

                if (existingSpell.Type != SpellType.Spell || existingSpell.BaseCost <= 0)
                    continue;

                isMagicUser = true;

                if (VanillaMasters.Contains(existingSpell.FormKey.ModKey.FileName.String))
                {
                    allowedCastTypes.Add(existingSpell.CastType);
                    allowedTargetTypes.Add(existingSpell.TargetType);
                    vanillaCastSignatures.Add(GetCastSignature(existingSpell));
                    if (existingSpell.CastDuration > maxAllowedCastTime)
                        maxAllowedCastTime = existingSpell.CastDuration;
                }

                if (existingSpell.HalfCostPerk != null && PerkMap.TryGetValue(existingSpell.HalfCostPerk.FormKey, out var existingPerk))
                {
                    schoolTallies.TryGetValue(existingPerk.School, out int tally);
                    schoolTallies[existingPerk.School] = tally + 1;

                    highestKnownSpellLevels.TryGetValue(existingPerk.School, out var currentHighest);
                    if (existingPerk.Level > currentHighest) highestKnownSpellLevels[existingPerk.School] = existingPerk.Level;

                    var spellElement = CustomPerksPatcher.GetSpellElement(existingSpell, linkCache);
                    var elementKey = (existingPerk.School, spellElement);
                    highestKnownSpellLevelsElement.TryGetValue(elementKey, out var currentElementHighest);
                    if (existingPerk.Level > currentElementHighest) highestKnownSpellLevelsElement[elementKey] = existingPerk.Level;
                }
            }

            // --- The NPC's magical identity: the schools it favours (ties included) ---
            HashSet<MagicSchool> allowedSchools = new();
            var highestPerks = DetermineHighestPerks(npc);

            // Spells from perks: the NPC's school perks are trusted, so they decide the schools it gets spells from, even if it knows none yet.
            if (spellsFromPerks)
            {
                foreach (MagicSchool perkSchool in highestPerks.Keys)
                    allowedSchools.Add(perkSchool);

                if (highestPerks.Count > 0)
                    isMagicUser = true;

                // Normal humanoid casting works for an NPC that has no vanilla spells to copy the cast styles from.
                if (!strictCastStyle)
                {
                    allowedCastTypes.Add(CastType.FireAndForget);
                    allowedTargetTypes.Add(TargetType.Self);
                    allowedTargetTypes.Add(TargetType.Touch);
                    allowedTargetTypes.Add(TargetType.Aimed);
                    allowedTargetTypes.Add(TargetType.TargetActor);
                }

                PatchReport.Add(npc, "Spells follow the NPC's perks: " + (highestPerks.Count == 0 ? "no school perks found" : string.Join(", ", highestPerks.Select(perk => perk.Key + " " + perk.Value))));
            }

            if (npcArchetype == SpellElement.Necromancy || npcArchetype == SpellElement.Summoning)
                allowedSchools.Add(MagicSchool.Conjuration);

            if (schoolTallies.Count > 0)
            {
                var topTallies = schoolTallies.Values.Distinct().OrderByDescending(v => v).ToList();
                int threshold = topTallies.Count > 1 ? topTallies[1] : topTallies[0];

                foreach (var kvp in schoolTallies)
                {
                    if (kvp.Value >= threshold)
                        allowedSchools.Add(kvp.Key);
                }
            }

            List<ISpellGetter> spellsToAdd = new();
            bool receivedForcedSpells = false;

            // Spells of the groups this NPC always receives, such as the vampire spells of a vampire.
            if (groupAccess.Always.Count > 0)
            {
                foreach (var cachedSpell in cachedSpells)
                {
                    if (cachedSpell.ExclusiveOnly) continue;
                    if (!cachedSpell.GroupIndices.Any(index => groupAccess.Always.Contains(index))) continue;
                    if (!GroupsAllow(cachedSpell, groupAccess)) continue;
                    if (rules is not null && rules.Blocks(cachedSpell)) continue;
                    if (npcKnownSpellKeys.Contains(cachedSpell.FormKey)) continue;
                    if (cachedSpell.BaseCost > npcMagicka) continue;

                    if (!allowedCastTypes.Contains(cachedSpell.Spell.CastType)) continue;
                    if (!allowedTargetTypes.Contains(cachedSpell.Spell.TargetType)) continue;
                    if (cachedSpell.Spell.CastDuration > maxAllowedCastTime) continue;
                    if (strictCastStyle && !vanillaCastSignatures.Contains(GetCastSignature(cachedSpell.Spell))) continue;

                    if (!CasterSatisfiesSpellConditions(cachedSpell.Spell, npc, race)) continue;

                    spellsToAdd.Add(cachedSpell.Spell);
                    npcKnownSpellKeys.Add(cachedSpell.FormKey);
                    receivedForcedSpells = true;
                }
            }

            // With any cast style allowed, normal casting works even if the NPC has no spells to copy the cast style from.
            if (anyCastStyle)
            {
                allowedCastTypes.Add(CastType.FireAndForget);
                allowedTargetTypes.Add(TargetType.Self);
                allowedTargetTypes.Add(TargetType.Touch);
                allowedTargetTypes.Add(TargetType.Aimed);
                allowedTargetTypes.Add(TargetType.TargetActor);
            }

            // Pure melee and ranged NPCs don't get spells.
            if (!spellsFromPerks && npc.Class.TryResolve(linkCache, out var npcClass))
            {
                string classId = npcClass.EditorID?.ToLowerInvariant() ?? "";
                if (classId.Contains("archer") || classId.Contains("warrior") || classId.Contains("melee") ||
                    classId.Contains("berserker") || classId.Contains("thief") || classId.Contains("rogue") ||
                    classId.Contains("missile") || classId.Contains("tank") || classId.Contains("2h") ||
                    classId.Contains("1h") || classId.Contains("assassin") || classId.Contains("banditbow"))
                {
                    isMagicUser = false;
                }
            }

            // Resolved through the read-only view, the same way the original spell patcher did it.
            INpcGetter npcView = npc;
            if (!spellsFromPerks && npcView.CombatStyle.TryResolve(linkCache) is ICombatStyleGetter combatStyle)
            {
                string styleId = combatStyle.EditorID?.ToLowerInvariant() ?? "";
                if (styleId.Contains("archer") || styleId.Contains("warrior") || styleId.Contains("melee") ||
                    styleId.Contains("berserker") || styleId.Contains("missile") || styleId.Contains("ranged") ||
                    styleId.Contains("dualwield") || styleId.Contains("2hm") || styleId.Contains("1hm"))
                {
                    isMagicUser = false;
                }
            }

            if (!isMagicUser && !receivedForcedSpells) return Skip(npc, "not a magic user (no spell with a cost, no summoning or necromancy archetype, or excluded by class or combat style)");

            // Standard distribution
            if (isMagicUser)
            {
                bool isArchmage = IsArchmage(npc, npcLevel);
                if (isArchmage)
                {
                    // Races with their own casting animations keep to the cast styles of their vanilla spells.
                    if (!strictCastStyle)
                    {
                        allowedCastTypes.Add(CastType.Concentration);
                        allowedTargetTypes.Add(TargetType.TargetLocation);
                    }

                    npcArchetype = SpellElement.Mixed;
                }

                // An NPC whose perks are trusted is limited by those perks, not by its level, and may get every element
                // unless its name or spells point to one.
                bool elementsUnrestricted = spellsFromPerks && npcArchetype == SpellElement.None;
                PerkLevel levelBasedFloor = spellsFromPerks ? PerkLevel.None : GetLevelTier(npcLevel);

                // The highest spell tier the NPC may receive per school and element.
                Dictionary<(MagicSchool School, SpellElement Element), PerkLevel> effectiveElementLevels = new();
                var elementsToEvaluate = new[]
                {
                    SpellElement.Fire, SpellElement.Frost, SpellElement.Shock,
                    SpellElement.Poison, SpellElement.Necromancy, SpellElement.Summoning
                };

                foreach (var school in allowedSchools)
                {
                    highestPerks.TryGetValue(school, out var perkLevel);
                    highestKnownSpellLevels.TryGetValue(school, out var generalSpellLevel);

                    int schoolBaseFloor = Math.Max((int)perkLevel, (int)levelBasedFloor);
                    int generalMax = Math.Max(schoolBaseFloor, (int)generalSpellLevel);

                    effectiveElementLevels[(school, SpellElement.None)] = (PerkLevel)generalMax;
                    effectiveElementLevels[(school, SpellElement.Mixed)] = (PerkLevel)generalMax;

                    // An element is limited by the NPC's native spell expertise, unless the NPC is built around that element.
                    foreach (SpellElement element in elementsToEvaluate)
                    {
                        highestKnownSpellLevelsElement.TryGetValue((school, element), out var elementSpellLevel);
                        effectiveElementLevels[(school, element)] = npcArchetype == element || elementsUnrestricted ? (PerkLevel)generalMax : elementSpellLevel;
                    }
                }

                if (PatchReport.IsWatched(npc))
                {
                    int leveledLists = 0;
                    foreach (var spellLink in npc.ActorEffect.EmptyIfNull())
                    {
                        if (spellLink.TryResolve(linkCache, out var spellRecord) && spellRecord is ILeveledSpellGetter)
                            ++leveledLists;
                    }

                    PatchReport.Trace(npc, "Spells read from the NPC: " + (npc.ActorEffect?.Count ?? 0) + " spell list entries (" + leveledLists + " leveled spell lists, searched through including nested ones) = " +
                        flattenedSpells.Count + " spells, " + flattenedSpells.Count(known => known.Type == SpellType.Spell && known.BaseCost > 0) + " of them with a magicka cost");
                    PatchReport.Trace(npc, "Learned from them: cast types " + string.Join("/", allowedCastTypes) + ", target types " + string.Join("/", allowedTargetTypes) + ", longest cast time " + maxAllowedCastTime +
                        ", " + vanillaCastSignatures.Count + " exact cast styles (restricted race: " + isRestrictedRace + ", any cast style allowed by a rule: " + anyCastStyle + "), schools " + string.Join("/", allowedSchools) + ", element focus " + npcArchetype +
                        ". Level " + npcLevel + " allows spell tier up to " + levelBasedFloor + ", estimated magicka " + Math.Round(npcMagicka));
                }

                int poolSpells = 0, addedHere = 0;
                Dictionary<string, int> rejected = new();
                void Reject(string reason) => rejected[reason] = rejected.TryGetValue(reason, out int count) ? count + 1 : 1;

                foreach (var cachedSpell in cachedSpells)
                {
                    if (cachedSpell.ExclusiveOnly) continue;
                    ++poolSpells;

                    if (rules is not null && rules.Blocks(cachedSpell)) { Reject("forbidden by a rule"); continue; }
                    if (npcKnownSpellKeys.Contains(cachedSpell.FormKey)) { Reject("already known"); continue; }

                    if (!allowedCastTypes.Contains(cachedSpell.Spell.CastType)) { Reject("cast type the NPC doesn't use"); continue; }
                    if (!allowedTargetTypes.Contains(cachedSpell.Spell.TargetType)) { Reject("target type the NPC doesn't use"); continue; }
                    if (cachedSpell.Spell.CastDuration > maxAllowedCastTime) { Reject("cast time longer than its own spells"); continue; }
                    if (strictCastStyle && !vanillaCastSignatures.Contains(GetCastSignature(cachedSpell.Spell))) { Reject("doesn't cast exactly like a spell the race already uses (cast type, target, slot, cast time)"); continue; }

                    if (!CasterSatisfiesSpellConditions(cachedSpell.Spell, npc, race)) { Reject("spell conditions"); continue; }

                    if (!GroupsAllow(cachedSpell, groupAccess)) { Reject("spell group restriction"); continue; }

                    if (cachedSpell.BaseCost > npcMagicka) { Reject("too expensive"); continue; }

                    if (cachedSpell.Element != SpellElement.None && cachedSpell.Element != SpellElement.Mixed)
                    {
                        if (!elementsUnrestricted && npcArchetype != SpellElement.Mixed && npcArchetype != cachedSpell.Element) { Reject("element doesn't fit"); continue; }
                    }

                    if (!allowedSchools.Contains(cachedSpell.School)) { Reject("school the NPC doesn't use"); continue; }

                    effectiveElementLevels.TryGetValue((cachedSpell.School, cachedSpell.Element), out var npcHighestLevel);
                    if (npcHighestLevel < cachedSpell.RequiredLevel) { Reject("spell tier above what the NPC can use"); continue; }

                    spellsToAdd.Add(cachedSpell.Spell);
                    ++addedHere;
                }

                if (PatchReport.IsWatched(npc))
                    PatchReport.Trace(npc, "Regular distribution: " + poolSpells + " spells in the pool, " + addedHere + " chosen. Rejected: " +
                        (rejected.Count == 0 ? "none" : string.Join(", ", rejected.OrderByDescending(entry => entry.Value).Select(entry => entry.Value + " " + entry.Key))));
            }

            if (spellsToAdd.Count == 0)
                return Skip(npc, "magic user, but no available spell fit its schools, element, spell tier, cast style or magicka");

            return AddSpells(npc, spellsToAdd);
        }
    }
}
