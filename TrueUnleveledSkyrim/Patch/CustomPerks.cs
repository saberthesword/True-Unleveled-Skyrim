using System.Text.RegularExpressions;

using Noggog;
using Mutagen.Bethesda;
using Mutagen.Bethesda.FormKeys.SkyrimSE;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Synthesis;

using TrueUnleveledSkyrim.Config;

namespace TrueUnleveledSkyrim.Patch
{
    // Same element classification the spell distributor patcher uses, so both patchers agree on what a spell is.
    internal enum SpellElement { None, Fire, Frost, Shock, Poison, Summoning, Necromancy, Mixed }

    // The perks a specific NPC must not receive from the regular perk trees, built from the trees the NPC qualifies for.
    internal sealed class PerkBlockList
    {
        public List<string> PerkKeys { get; } = new();
        public List<string> Plugins { get; } = new();

        public bool Blocks(IPerkGetter perk)
        {
            // The FormKey's ModKey is the plugin that created the perk, no matter which plugin overrides it.
            if (Plugins.Count > 0 && Plugins.Contains(perk.FormKey.ModKey.ToString(), StringComparer.OrdinalIgnoreCase))
                return true;

            return perk.EditorID is not null && PerkKeys.Any(key => perk.EditorID.Contains(key, StringComparison.OrdinalIgnoreCase));
        }
    }

    // A perk of a custom tree. The duplicate is the copy created in the patch, which is what NPCs actually receive.
    internal sealed class CustomPerk
    {
        public CustomPerk(IPerkGetter duplicate, int requiredLevel)
        {
            Duplicate = duplicate;
            RequiredLevel = requiredLevel;
        }

        public IPerkGetter Duplicate { get; }
        public int RequiredLevel { get; }
    }

    internal sealed class CustomTree
    {
        public CustomTree(CustomPerkTree definition, Skill? proxySkill)
        {
            Definition = definition;
            ProxySkill = proxySkill;
            GroupName = string.IsNullOrWhiteSpace(definition.Group) ? definition.TreeName : definition.Group.Trim();
        }

        // Trees of the same group (for example two fire trees) share their perks. Different groups take turns when perks are handed out.
        public string GroupName { get; }

        public CustomPerkTree Definition { get; }
        public Skill? ProxySkill { get; }
        public List<Regex> SpellIDPatterns { get; } = new();
        public List<CustomPerk> Perks { get; } = new();
    }

    /// <summary>
    /// Distributes perks from custom perk trees (customPerkTrees.json), such as perks added by custom skill mods that vanilla NPCs never get.
    /// The perks are duplicated into the patch by <see cref="PatchCustomPerks"/>, and handed out by the regular NPC perk
    /// distribution, which asks <see cref="GetQualifyingTrees"/> and <see cref="SpendPerks"/> for them.
    /// </summary>
    internal static class CustomPerksPatcher
    {
        private const string DuplicatePrefix = "TUS_Custom_";

        private static readonly HashSet<Skill> MagicSchools = new() { Skill.Alteration, Skill.Conjuration, Skill.Destruction, Skill.Illusion, Skill.Restoration };

        private static readonly List<CustomTree> trees = new();
        private static readonly Dictionary<FormKey, SpellInfo> spellInfoCache = new();

        // Keyword EditorIDs of weapons and armor, so each item is only looked at once.
        private static readonly Dictionary<FormKey, HashSet<string>> itemKeywordCache = new();

        // Diagnostics, printed by PrintSummary at the end of the NPC stage.
        private static int npcsEvaluated;
        private static int npcsWithSpells;
        private static readonly Dictionary<string, int> qualifiedCounts = new();
        private static readonly Dictionary<string, int> grantedCounts = new();
        private static readonly Dictionary<string, int> failureCounts = new();

        public static void Reset()
        {
            trees.Clear();
            spellInfoCache.Clear();
            itemKeywordCache.Clear();
            npcsEvaluated = 0;
            npcsWithSpells = 0;
            qualifiedCounts.Clear();
            grantedCounts.Clear();
            failureCounts.Clear();
        }

        private static void Count(Dictionary<string, int> counts, string key)
        {
            counts[key] = counts.TryGetValue(key, out int current) ? current + 1 : 1;
        }

        // Shows how many NPCs qualified for each tree, how many perks were handed out, and why the others didn't qualify.
        public static void PrintSummary()
        {
            if (trees.Count == 0)
                return;

            Console.WriteLine("Custom perk trees: " + npcsEvaluated + " NPCs evaluated, " + npcsWithSpells + " of them have spells.");
            foreach (CustomTree tree in trees)
            {
                string name = tree.Definition.TreeName;
                qualifiedCounts.TryGetValue(name, out int qualified);
                grantedCounts.TryGetValue(name, out int granted);
                Console.WriteLine("  " + name + ": " + qualified + " NPCs qualified, " + granted + " perks granted (" + tree.Perks.Count + " perks in tree).");

                foreach (var failure in failureCounts.Where(x => x.Key.StartsWith(name + "|")).OrderByDescending(x => x.Value))
                    Console.WriteLine("      not qualified, " + failure.Key.Substring(name.Length + 1) + ": " + failure.Value);
            }

            Console.WriteLine();
        }

        internal static bool TryParseSkill(string? name, out Skill skill)
        {
            skill = default;
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string normalized = name.Replace(" ", "").Replace("_", "");
            if (normalized.Equals("Marksman", StringComparison.OrdinalIgnoreCase))
                normalized = nameof(Skill.Archery);

            return Enum.TryParse(normalized, true, out skill) && Enum.IsDefined(skill);
        }

        // ------------------------------------------------------------------
        // Stage: duplicate the perks of every custom tree into the patch.
        // ------------------------------------------------------------------

        // Creates the copy of a perk that NPCs receive. Ported from the standalone custom perk patcher.
        private static Perk DuplicatePerk(IPerkGetter sourcePerk, string perkID, IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            if (!state.PatchMod.ModHeader.MasterReferences.Any(m => m.Master == sourcePerk.FormKey.ModKey))
            {
                state.PatchMod.ModHeader.MasterReferences.Add(new MasterReference { Master = sourcePerk.FormKey.ModKey });
            }

            var duplicatedPerk = state.PatchMod.Perks.DuplicateInAsNewRecord(sourcePerk);
            duplicatedPerk.EditorID = DuplicatePrefix + perkID;

            // Force Mutagen to map every internal dependency so it doesn't crash during output.
            foreach (var link in duplicatedPerk.EnumerateFormLinks())
            {
                if (link.FormKey != FormKey.Null)
                {
                    var requiredMaster = link.FormKey.ModKey;
                    if (requiredMaster != state.PatchMod.ModKey &&
                        !state.PatchMod.ModHeader.MasterReferences.Any(m => m.Master == requiredMaster))
                    {
                        state.PatchMod.ModHeader.MasterReferences.Add(new MasterReference { Master = requiredMaster });
                    }
                }
            }

            return duplicatedPerk;
        }

        public static void PatchCustomPerks(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            Reset();

            if (!File.Exists(TUSConstants.CustomPerkTreesPath))
            {
                Console.WriteLine("No " + Path.GetFileName(TUSConstants.CustomPerkTreesPath) + " found, skipping custom perk trees.\n");
                return;
            }

            Console.WriteLine("Reading " + TUSConstants.CustomPerkTreesPath);
            CustomPerkTreeList definitions = JsonHelper.LoadConfig<CustomPerkTreeList>(TUSConstants.CustomPerkTreesPath);

            Dictionary<string, IPerkGetter> perkLookup = new(StringComparer.OrdinalIgnoreCase);
            foreach (IPerkGetter perk in state.LoadOrder.PriorityOrder.Perk().WinningOverrides())
            {
                if (!string.IsNullOrWhiteSpace(perk.EditorID))
                    perkLookup.TryAdd(perk.EditorID.Trim(), perk);
            }

            // Pass 1: duplicate every referenced perk once, even if several trees list it.
            Dictionary<FormKey, IPerkGetter> originalToDuplicate = new();
            List<Perk> createdPerks = new();
            foreach (CustomPerkTree definition in definitions.CustomTrees)
            {
                // A json file can contain explicit nulls, so make sure every list can be iterated.
                definition.Factions ??= new();
                definition.ActorTypeKeywords ??= new();
                definition.RequiredSpellKeywords ??= new();
                definition.RequiredSpellIDs ??= new();
                definition.RequiredSpellElements ??= new();
                definition.RequiredEquipmentKeywords ??= new();
                definition.NameKeys ??= new();
                definition.ForbiddenKeys ??= new();
                definition.BlockedPerkKeys ??= new();
                definition.BlockedPerkPlugins ??= new();
                definition.Perks ??= new();

                foreach (string element in definition.RequiredSpellElements)
                {
                    if (!Enum.TryParse(element, true, out SpellElement _))
                        Console.WriteLine("[Warning] Tree '" + definition.TreeName + "' has an unknown spell element '" + element + "'. Valid: Fire, Frost, Shock, Poison, Summoning, Necromancy, Mixed.");
                }

                Skill? proxySkill = null;
                if (TryParseSkill(definition.ProxyVanillaSkill, out Skill parsedSkill))
                {
                    proxySkill = parsedSkill;
                }
                else if (definition.Perks.Count > 0)
                {
                    Console.WriteLine("[Warning] Tree '" + definition.TreeName + "' has no valid ProxyVanillaSkill ('" + definition.ProxyVanillaSkill + "'), so its perks can't be distributed. Skipping its perks.");
                    definition.Perks.Clear();
                }

                CustomTree tree = new(definition, proxySkill);
                foreach (string snippet in definition.RequiredSpellIDs)
                {
                    // "..." in an ID snippet stands for any number of characters.
                    string pattern = Regex.Escape(snippet).Replace("\\.\\.\\.", ".*");
                    tree.SpellIDPatterns.Add(new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled));
                }

                foreach (CustomPerkEntry entry in definition.Perks)
                {
                    if (string.IsNullOrWhiteSpace(entry.EditorID))
                        continue;

                    string perkID = entry.EditorID.Trim();
                    if (!perkLookup.TryGetValue(perkID, out IPerkGetter? sourcePerk))
                    {
                        Console.WriteLine("[Warning] Skipping '" + perkID + "' in tree '" + definition.TreeName + "' - not found in the active load order.");
                        continue;
                    }

                    if (!originalToDuplicate.TryGetValue(sourcePerk.FormKey, out IPerkGetter? duplicate))
                    {
                        Perk createdPerk = DuplicatePerk(sourcePerk, perkID, state);
                        createdPerks.Add(createdPerk);
                        duplicate = createdPerk;
                        originalToDuplicate[sourcePerk.FormKey] = duplicate;
                    }

                    tree.Perks.Add(new CustomPerk(duplicate, entry.RequiredLevel));
                }

                trees.Add(tree);
            }

            // Pass 2: perks that require other perks must require the duplicates instead of the originals.
            void RemapCondition(Condition? cond)
            {
                if (cond is ConditionFloat floatCond && floatCond.Data is HasPerkConditionData perkData)
                {
                    var currentFormKey = perkData.Perk.Link.FormKey;
                    if (currentFormKey != FormKey.Null && originalToDuplicate.TryGetValue(currentFormKey, out var linkedCustomPerk))
                    {
                        perkData.Perk.Link.FormKey = linkedCustomPerk.FormKey;
                    }
                }
            }

            foreach (Perk createdPerk in createdPerks)
            {
                if (createdPerk.Conditions != null)
                {
                    foreach (var cond in createdPerk.Conditions) RemapCondition(cond);
                }

                if (createdPerk.Effects != null)
                {
                    foreach (var effect in createdPerk.Effects)
                    {
                        if (effect?.Conditions != null)
                        {
                            foreach (var perkCond in effect.Conditions)
                            {
                                if (perkCond?.Conditions != null)
                                {
                                    foreach (var subCond in perkCond.Conditions) RemapCondition(subCond);
                                }
                            }
                        }
                    }
                }
            }

            Console.WriteLine("Loaded " + trees.Count + " custom perk trees, duplicated " + createdPerks.Count + " perks.\n");
        }

        // ------------------------------------------------------------------
        // Per-NPC evaluation, used by the NPC perk distribution.
        // ------------------------------------------------------------------

        private sealed class SpellInfo
        {
            public SpellInfo(string? editorID) { EditorID = editorID; }

            public string? EditorID { get; }
            public SpellElement Element { get; set; }
            public HashSet<string> Keywords { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Schools { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class SpellData
        {
            public HashSet<string> Keywords { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> IDs { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Schools { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Elements { get; } = new(StringComparer.OrdinalIgnoreCase);
        }

        // Decides a spell's element. Ported from the spell distributor patcher: summoning and necromancy are recognised by name,
        // the damage elements by the keywords and resistance of the spell's effects.
        private static SpellElement ClassifyElement(ISpellGetter spell, bool hasFire, bool hasFrost, bool hasShock, bool hasPoison)
        {
            string name = spell.Name?.String?.ToLowerInvariant() ?? "";
            string editorID = spell.EditorID?.ToLowerInvariant() ?? "";

            if (name.Contains("reanimate") || name.Contains("raise ") || name.Contains("zombie") ||
                name.Contains("corpse") || name.Contains("thrall") || name.Contains("skeleton") ||
                name.Contains("boneman") || name.Contains("mistman") || name.Contains("wrathman") ||
                editorID.Contains("reanimate") || editorID.Contains("raise") || editorID.Contains("necromancy"))
            {
                return SpellElement.Necromancy;
            }

            if (name.Contains("conjure") || name.Contains("summon") || name.Contains("familiar") ||
                name.Contains("atronach") || name.Contains("dremora") || name.Contains("bound ") ||
                editorID.Contains("conjure") || editorID.Contains("summon") || editorID.Contains("bound"))
            {
                return SpellElement.Summoning;
            }

            int elementCount = (hasFire ? 1 : 0) + (hasFrost ? 1 : 0) + (hasShock ? 1 : 0) + (hasPoison ? 1 : 0);
            if (elementCount > 1) return SpellElement.Mixed;
            if (hasFire) return SpellElement.Fire;
            if (hasFrost) return SpellElement.Frost;
            if (hasShock) return SpellElement.Shock;
            if (hasPoison) return SpellElement.Poison;

            return SpellElement.None;
        }

        // The element of a spell, classified the same way the perk trees see it. Shared with the spell distribution.
        public static SpellElement GetSpellElement(ISpellGetter spell, ILinkCache linkCache)
        {
            return GetSpellInfo(spell, linkCache).Element;
        }

        // The keyword EditorIDs of a spell: the ones on the spell record and the ones on its magic effects.
        public static HashSet<string> GetSpellKeywords(ISpellGetter spell, ILinkCache linkCache)
        {
            return GetSpellInfo(spell, linkCache).Keywords;
        }

        // Keywords, schools and element of a spell's effects. Cached because the same spells are shared by many NPCs.
        private static SpellInfo GetSpellInfo(ISpellGetter spell, ILinkCache linkCache)
        {
            if (spellInfoCache.TryGetValue(spell.FormKey, out SpellInfo? cached))
                return cached;

            SpellInfo info = new(spell.EditorID);
            bool hasFire = false, hasFrost = false, hasShock = false, hasPoison = false;

            // Keywords can sit on the spell record itself as well as on its magic effects, so both count.
            foreach (var keywordLink in spell.Keywords.EmptyIfNull())
            {
                if (keywordLink.FormKey == Skyrim.Keyword.MagicDamageFire.FormKey) hasFire = true;
                if (keywordLink.FormKey == Skyrim.Keyword.MagicDamageFrost.FormKey) hasFrost = true;
                if (keywordLink.FormKey == Skyrim.Keyword.MagicDamageShock.FormKey) hasShock = true;

                if (keywordLink.TryResolve(linkCache, out var spellKeyword) && spellKeyword.EditorID is not null)
                    info.Keywords.Add(spellKeyword.EditorID.Trim());
            }

            foreach (var effect in spell.Effects)
            {
                if (effect.BaseEffect.IsNull || !effect.BaseEffect.TryResolve(linkCache, out var mgefGetter))
                    continue;

                if (mgefGetter.MagicSkill != ActorValue.None)
                    info.Schools.Add(mgefGetter.MagicSkill.ToString());

                if (mgefGetter.ResistValue == ActorValue.PoisonResist)
                    hasPoison = true;

                string effectID = mgefGetter.EditorID?.ToLowerInvariant() ?? "";
                if (effectID.Contains("poison") || effectID.Contains("toxic") || effectID.Contains("venom") || effectID.Contains("acid"))
                    hasPoison = true;

                foreach (var keywordLink in mgefGetter.Keywords.EmptyIfNull())
                {
                    if (keywordLink.FormKey == Skyrim.Keyword.MagicDamageFire.FormKey) hasFire = true;
                    if (keywordLink.FormKey == Skyrim.Keyword.MagicDamageFrost.FormKey) hasFrost = true;
                    if (keywordLink.FormKey == Skyrim.Keyword.MagicDamageShock.FormKey) hasShock = true;

                    if (keywordLink.TryResolve(linkCache, out var keyword) && keyword.EditorID is not null)
                        info.Keywords.Add(keyword.EditorID.Trim());
                }
            }

            info.Element = ClassifyElement(spell, hasFire, hasFrost, hasShock, hasPoison);
            spellInfoCache[spell.FormKey] = info;
            return info;
        }

        // Everything a tree can ask about an NPC. Each part is only computed if some tree needs it.
        private sealed class NpcTraits
        {
            private readonly Npc npc;
            private readonly IRaceGetter race;
            private readonly ILinkCache linkCache;
            private HashSet<string>? actorKeywords;
            private HashSet<string>? factionIDs;
            private HashSet<string>? equipmentKeywords;
            private SpellData? spells;

            public NpcTraits(Npc npc, IRaceGetter race, ILinkCache linkCache)
            {
                this.npc = npc;
                this.race = race;
                this.linkCache = linkCache;
            }

            public HashSet<string> ActorKeywords => actorKeywords ??= CollectActorKeywords();
            public HashSet<string> FactionIDs => factionIDs ??= CollectFactionIDs();
            public HashSet<string> EquipmentKeywords => equipmentKeywords ??= CollectEquipmentKeywords();
            public SpellData Spells => spells ??= CollectSpells();
            // The keywords of every weapon and armor the NPC has or can spawn with: its inventory, its outfit, and every entry of a leveled list
            // (each one is a spawn chance). Inventory and outfit inherited from a template are followed.
            private HashSet<string> CollectEquipmentKeywords()
            {
                HashSet<string> keywords = new(StringComparer.OrdinalIgnoreCase);
                HashSet<FormKey> visitedLists = new();

                void AddKeywords(FormKey itemKey, IReadOnlyList<IFormLinkGetter<IKeywordGetter>>? itemKeywords)
                {
                    if (!itemKeywordCache.TryGetValue(itemKey, out HashSet<string>? ids))
                    {
                        ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var keywordLink in itemKeywords.EmptyIfNull())
                        {
                            if (keywordLink.TryResolve(linkCache, out var keyword) && keyword.EditorID is not null)
                                ids.Add(keyword.EditorID.Trim());
                        }

                        itemKeywordCache[itemKey] = ids;
                    }

                    keywords.UnionWith(ids);
                }

                void AddItem(FormKey itemKey)
                {
                    if (itemKey == FormKey.Null || !linkCache.TryResolve(new FormLink<IItemGetter>(itemKey), out var item))
                        return;

                    switch (item)
                    {
                        case ILeveledItemGetter leveledList:
                            if (!visitedLists.Add(leveledList.FormKey))
                                return;

                            foreach (var entry in leveledList.Entries.EmptyIfNull())
                            {
                                if (entry.Data is not null)
                                    AddItem(entry.Data.Reference.FormKey);
                            }

                            break;
                        case IWeaponGetter weapon:
                            AddKeywords(weapon.FormKey, weapon.Keywords);
                            break;
                        case IArmorGetter armor:
                            AddKeywords(armor.FormKey, armor.Keywords);
                            break;
                    }
                }

                INpcGetter? source = npc;
                for (int depth = 0; depth < 8 && source is not null; ++depth)
                {
                    foreach (var entry in source.Items.EmptyIfNull())
                        AddItem(entry.Item.Item.FormKey);

                    if (source.DefaultOutfit.TryResolve(linkCache, out var outfit))
                    {
                        foreach (var target in outfit.Items.EmptyIfNull())
                            AddItem(target.FormKey);
                    }

                    // The inventory can come from the template.
                    if (!source.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Inventory) || source.Template.IsNull)
                        break;

                    if (source.Template.TryResolve(linkCache, out var templateSpawn))
                        source = templateSpawn as INpcGetter;
                    else
                        source = null;
                }

                return keywords;
            }

            public bool HasSpells => spells is not null && (spells.IDs.Count > 0 || spells.Keywords.Count > 0 || spells.Schools.Count > 0);

            private HashSet<string> CollectActorKeywords()
            {
                HashSet<string> keywords = new(StringComparer.OrdinalIgnoreCase);
                foreach (var keywordLink in npc.Keywords.EmptyIfNull())
                {
                    if (keywordLink.TryResolve(linkCache, out var keyword) && keyword.EditorID is not null)
                        keywords.Add(keyword.EditorID.Trim());
                }

                foreach (var keywordLink in race.Keywords.EmptyIfNull())
                {
                    if (keywordLink.TryResolve(linkCache, out var keyword) && keyword.EditorID is not null)
                        keywords.Add(keyword.EditorID.Trim());
                }

                return keywords;
            }

            private HashSet<string> CollectFactionIDs()
            {
                HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
                foreach (RankPlacement? rankEntry in npc.Factions)
                {
                    if (rankEntry is not null && rankEntry.Faction.TryResolve(linkCache, out var faction) && faction.EditorID is not null)
                        ids.Add(faction.EditorID.Trim());
                }

                return ids;
            }

            private SpellData CollectSpells()
            {
                SpellData data = new();
                foreach (var spellEntry in npc.ActorEffect.EmptyIfNull())
                {
                    if (!spellEntry.TryResolve(linkCache, out var spellRecord))
                        continue;

                    // Spell lists can contain other lists, so walk them, guarding against lists that contain themselves.
                    List<ISpellRecordGetter> nodes = new() { spellRecord };
                    HashSet<FormKey> visited = new();
                    while (nodes.Count > 0)
                    {
                        ISpellRecordGetter node = nodes[nodes.Count - 1];
                        nodes.RemoveAt(nodes.Count - 1);
                        if (!visited.Add(node.FormKey))
                            continue;

                        if (node is ISpellGetter spell)
                        {
                            SpellInfo info = GetSpellInfo(spell, linkCache);
                            if (info.EditorID is not null)
                                data.IDs.Add(info.EditorID.Trim());

                            data.Keywords.UnionWith(info.Keywords);
                            data.Schools.UnionWith(info.Schools);
                            if (info.Element != SpellElement.None)
                                data.Elements.Add(info.Element.ToString());
                        }
                        else if (node is ILeveledSpellGetter leveledSpell)
                        {
                            foreach (var entry in leveledSpell.Entries.EmptyIfNull())
                            {
                                if (entry.Data is not null && entry.Data.Reference.TryResolve(linkCache, out var child))
                                    nodes.Add(child);
                            }
                        }
                    }
                }

                return data;
            }
        }

        private static bool NameOrIDContainsAny(Npc npc, IEnumerable<string> keys)
        {
            string? name = npc.Name?.String;
            return keys.Any(key => !string.IsNullOrEmpty(key) &&
                ((name?.Contains(key, StringComparison.OrdinalIgnoreCase) ?? false) || (npc.EditorID?.Contains(key, StringComparison.OrdinalIgnoreCase) ?? false)));
        }

        // Every criterion a tree defines has to hold for the NPC. Returns the first criterion that failed, or null if the NPC qualifies.
        private static string? GetFailedCriterion(CustomTree tree, Npc npc, NpcTraits traits)
        {
            CustomPerkTree definition = tree.Definition;

            if (definition.NameKeys.Count > 0 && !NameOrIDContainsAny(npc, definition.NameKeys))
                return "name keys";

            if (definition.ForbiddenKeys.Count > 0 && NameOrIDContainsAny(npc, definition.ForbiddenKeys))
                return "forbidden name keys";

            if (definition.ActorTypeKeywords.Count > 0 && !definition.ActorTypeKeywords.Any(keyword => traits.ActorKeywords.Contains(keyword)))
                return "actor type keywords";

            if (definition.RequiredSpellKeywords.Count > 0 && !definition.RequiredSpellKeywords.Any(keyword => traits.Spells.Keywords.Contains(keyword)))
                return "spell keywords";

            if (definition.RequiredSpellElements.Count > 0 && !definition.RequiredSpellElements.Any(element => traits.Spells.Elements.Contains(element)))
                return "spell elements";

            if (tree.SpellIDPatterns.Count > 0 && !tree.SpellIDPatterns.Any(regex => traits.Spells.IDs.Any(id => regex.IsMatch(id))))
                return "spell IDs";

            if (definition.Factions.Count > 0 && !definition.Factions.Any(faction => traits.FactionIDs.Contains(faction)))
                return "factions";

            if (definition.RequiredEquipmentKeywords.Count > 0 && !definition.RequiredEquipmentKeywords.Any(keyword => traits.EquipmentKeywords.Contains(keyword)))
                return "equipment keywords";

            if (definition.MinSkillLevel > 0 && tree.ProxySkill is Skill minimumSkill &&
                (npc.PlayerSkills is null || npc.PlayerSkills.SkillValues[minimumSkill] < definition.MinSkillLevel))
                return "skill level below " + definition.MinSkillLevel;

            // Non-caster guard: a tree proxied by a magic school only applies to NPCs that really have a spell of that school.
            if (tree.ProxySkill is Skill proxySkill && MagicSchools.Contains(proxySkill) && !traits.Spells.Schools.Contains(proxySkill.ToString()))
                return "no " + proxySkill + " spell";

            return null;
        }

        public static List<CustomTree> GetQualifyingTrees(Npc npc, IRaceGetter race, ILinkCache linkCache)
        {
            List<CustomTree> qualifying = new();
            if (trees.Count == 0)
                return qualifying;

            ++npcsEvaluated;
            NpcTraits traits = new(npc, race, linkCache);
            foreach (CustomTree tree in trees)
            {
                string? failedCriterion = GetFailedCriterion(tree, npc, traits);
                if (failedCriterion is null)
                {
                    qualifying.Add(tree);
                    Count(qualifiedCounts, tree.Definition.TreeName);
                    PatchReport.Add(npc, "Qualifies for custom tree '" + tree.Definition.TreeName + "'");
                }
                else
                {
                    Count(failureCounts, tree.Definition.TreeName + "|" + failedCriterion);
                    PatchReport.Trace(npc, "Custom tree '" + tree.Definition.TreeName + "': not qualified (" + failedCriterion + ")");
                }
            }

            if (PatchReport.IsWatched(npc) && trees.Any(tree => tree.Definition.RequiredEquipmentKeywords.Count > 0))
                PatchReport.Trace(npc, "Equipment keywords found on its weapons and armor (inventory, outfit, leveled lists, template): " +
                    (traits.EquipmentKeywords.Count == 0 ? "none" : string.Join(", ", traits.EquipmentKeywords.OrderBy(keyword => keyword, StringComparer.OrdinalIgnoreCase))));

            if (traits.HasSpells)
                ++npcsWithSpells;

            return qualifying;
        }

        // Builds what the NPC must not receive from the regular perk trees. Only trees that block something have a say, and a perk
        // is only blocked if all of them block it. An NPC built around two elements therefore keeps the perks of both, instead of
        // each tree blocking the other's element. Applies to the regular trees only, the perks of a tree the NPC qualifies for are never blocked.
        public static PerkBlockList? CreateBlockList(List<CustomTree> qualifyingTrees)
        {
            List<CustomTree> blockingTrees = qualifyingTrees
                .Where(tree => tree.Definition.BlockedPerkKeys.Count > 0 || tree.Definition.BlockedPerkPlugins.Count > 0)
                .ToList();
            if (blockingTrees.Count == 0)
                return null;

            HashSet<string> keys = new(blockingTrees[0].Definition.BlockedPerkKeys, StringComparer.OrdinalIgnoreCase);
            HashSet<string> plugins = new(blockingTrees[0].Definition.BlockedPerkPlugins, StringComparer.OrdinalIgnoreCase);
            foreach (CustomTree tree in blockingTrees.Skip(1))
            {
                keys.IntersectWith(tree.Definition.BlockedPerkKeys);
                plugins.IntersectWith(tree.Definition.BlockedPerkPlugins);
            }

            if (keys.Count == 0 && plugins.Count == 0)
                return null;

            PerkBlockList blockList = new();
            blockList.PerkKeys.AddRange(keys);
            blockList.Plugins.AddRange(plugins);
            return blockList;
        }

        // Spends perk points of the given skill on the perks of the qualifying custom trees that use it as their proxy skill.
        // Only a share of the points goes to custom perks (the rest stays for the regular tree). Each group of trees keeps its own
        // list, lowest requirement first, and the groups take turns, so an NPC with several elements gets perks from every one of
        // them instead of only from the tree with the cheapest perks. Returns the points that are left.
        public static byte SpendPerks(Npc npc, Skill skill, byte points, List<CustomTree> qualifyingTrees)
        {
            if (points == 0 || qualifyingTrees.Count == 0)
                return points;

            List<CustomTree> skillTrees = qualifyingTrees.Where(tree => tree.ProxySkill == skill && tree.Perks.Count > 0).ToList();
            if (skillTrees.Count == 0)
                return points;

            float share = Math.Clamp(skillTrees.Max(tree => tree.Definition.PointShare), 0f, 1f);
            int customBudget = Math.Min(points, (int)Math.Ceiling(points * share));
            if (customBudget <= 0)
                return points;

            byte skillValue = npc.PlayerSkills!.SkillValues[skill];

            List<Queue<(CustomTree Owner, CustomPerk Perk)>> queues = skillTrees
                .GroupBy(tree => tree.GroupName, StringComparer.OrdinalIgnoreCase)
                .Select(group => new Queue<(CustomTree Owner, CustomPerk Perk)>(
                    group.SelectMany(tree => tree.Perks.Select(perk => (Owner: tree, Perk: perk))).OrderBy(entry => entry.Perk.RequiredLevel)))
                .ToList();

            while (customBudget > 0 && queues.Count > 0)
            {
                bool grantedThisRound = false;
                foreach (var queue in queues)
                {
                    if (customBudget <= 0)
                        break;

                    // The next perk of this group the NPC can take.
                    while (queue.Count > 0)
                    {
                        var (owner, perk) = queue.Dequeue();

                        // Sorted by requirement, so nothing after this one can be afforded either.
                        if (perk.RequiredLevel > skillValue)
                        {
                            queue.Clear();
                            break;
                        }

                        if (npc.Perks!.Any(x => x.Perk.FormKey == perk.Duplicate.FormKey))
                            continue;

                        npc.Perks!.Add(new PerkPlacement() { Perk = perk.Duplicate.ToLink(), Rank = 1 });
                        Count(grantedCounts, owner.Definition.TreeName);
                        PatchReport.Add(npc, "Custom perk " + perk.Duplicate.EditorID + " from '" + owner.Definition.TreeName + "' (needs skill " + perk.RequiredLevel + ")");
                        --customBudget;
                        --points;
                        grantedThisRound = true;
                        break;
                    }
                }

                queues.RemoveAll(queue => queue.Count == 0);
                if (!grantedThisRound)
                    break;
            }

            return points;
        }
    }
}
