using Noggog;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Synthesis;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Plugins.Exceptions;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.FormKeys.SkyrimSE;

using TrueUnleveledSkyrim.Config;
using Mutagen.Bethesda.Plugins.Order;

namespace TrueUnleveledSkyrim.Patch
{
    class NPCsPatcher
    {
        private static HashSet<FormKey>? treePerksCache;

        // Perk entries dropped because their record can't be found, for the summary line.
        private static readonly HashSet<FormKey> unresolvablePerkKeys = new();
        private static int npcsWithUnresolvablePerks;

        // The skill whose perk tree a perk belongs to. Includes perks a perk overhaul added to the trees.
        private static Dictionary<FormKey, Skill>? perkSkills;

        private static void PopulateTreePerksCache(ILinkCache linkCache)
        {
            treePerksCache = new HashSet<FormKey>();
            perkSkills = new Dictionary<FormKey, Skill>();
            foreach (Skill skill in Enum.GetValues<Skill>())
            {
                if (GetTreeFromSkill(skill, linkCache, out var actorValue) && actorValue?.PerkTree is not null)
                {
                    foreach (var perkNode in actorValue.PerkTree)
                    {
                        if (perkNode.Perk.FormKey != FormKey.Null)
                        {
                            treePerksCache.Add(perkNode.Perk.FormKey);
                            perkSkills.TryAdd(perkNode.Perk.FormKey, skill);
                        }

                        // Add <IPerkGetter> to explicitly declare the expected type
                        if (perkNode.Perk.TryResolve<IPerkGetter>(linkCache, out var perkEntry))
                        {
                            // Add <IPerkGetter> here as well
                            while (perkEntry.NextPerk.TryResolve<IPerkGetter>(linkCache, out perkEntry))
                            {
                                treePerksCache.Add(perkEntry.FormKey);
                                perkSkills.TryAdd(perkEntry.FormKey, skill);
                            }
                        }
                    }
                }
            }
        }

        private static readonly List<string> ExcludedClasses = new() { "smith", "alchem", "enchant", "vendor", "apothec" };

        private static FollowerList? followerList;
        private static ExcludedPerks? excludedPerks;
        private static ExcludedNPCs? excludedNPCs;
        private static NPCEDIDs? customNPCsByID;
        private static NPCFactions? customNPCsByFaction;
        private static RaceModifiers? raceModifiers;

        // Only humanoids get perks. A race counts if it carries the NPC actor type (or is undead), but animals and dragons never do, even when a
        // mod tagged them otherwise, and races whose EditorID contains a word from the NonHumanoidRaceKeys setting are excluded too.
        private static bool IsHumanoidRace(IRaceGetter race)
        {
            if (race.HasKeyword(Skyrim.Keyword.ActorTypeAnimal) || race.HasKeyword(Skyrim.Keyword.ActorTypeDragon))
                return false;

            string? raceID = race.EditorID;
            if (raceID is not null && Patcher.ModSettings.Value.NPCs.NonHumanoidRaceKeys.Any(key => !string.IsNullOrWhiteSpace(key) && raceID.Contains(key.Trim(), StringComparison.OrdinalIgnoreCase)))
                return false;

            return race.HasKeyword(Skyrim.Keyword.ActorTypeNPC) || race.HasKeyword(Skyrim.Keyword.ActorTypeUndead);
        }

        private static bool ShouldModifyPerks(Npc npc, ILinkCache linkCache)
        {
            foreach (var keyword in Patcher.ModSettings.Value.NPCs.PerkDistributionFilter)
            {
                if (npc.HasKeyword(keyword) || (npc.Race.TryResolve(linkCache, out var raceGetter) && (raceGetter.HasKeyword(keyword) || raceGetter.HasKeyword(Skyrim.Keyword.ActorTypeUndead))))
                    return false;
            }

            return true;
        }

        // Returns the level modifiers for the desired NPC based on their race.
        private static void GetLevelMultiplier(Npc npc, ILinkCache linkCache, out short levelModAdd, out float levelModMult)
        {
            levelModAdd = 0;
            levelModMult = 1;
            if (!npc.Race.TryResolve(linkCache, out var raceGetter) || raceGetter.EditorID is null)
                return;

            foreach (RaceEntries? raceEntry in raceModifiers!.Data)
            {
                if (raceEntry.Keys.Any(key => raceGetter.EditorID.Contains(key)) && !raceEntry.ForbiddenKeys.Any(key => raceGetter.EditorID.Contains(key)))
                {
                    levelModAdd = raceEntry.LevelModifierAdd ?? 0;
                    levelModMult = raceEntry.LevelModifierMult ?? 1;
                    return;
                }
            }
        }

        // Gives the npcs defined in the NPCsByEDID.json file (EDID does not have to be complete) the custom level given.
        private static bool GetNPCLevelByEDID(Npc npc, short levelModAdd, float levelModMult)
        {
            foreach (NPCEDIDEntry? edidEntry in customNPCsByID!.NPCs)
            {
                if (edidEntry.Keys.Any(key => npc.EditorID!.Contains(key, StringComparison.OrdinalIgnoreCase)) && !edidEntry.ForbiddenKeys.Any(key => npc.EditorID!.Contains(key, StringComparison.OrdinalIgnoreCase)))
                {
                    npc.Configuration.Level = new NpcLevel() { Level = (short)Math.Max(edidEntry.Level * levelModMult + levelModAdd, 1) };
                    return true;
                }
            }

            return false;
        }

        // Gives the npcs who have the appropriate factions defined in the NPCsByFaction.json file (faction EDID does not have to be complete) the custom level or level range given.
        private static bool GetNPCLevelByFaction(Npc npc, ILinkCache linkCache, short levelModAdd, float levelModMult)
        {
            foreach (RankPlacement? rankEntry in npc.Factions)
            {
                if (!rankEntry.Faction.TryResolve(linkCache, out var factionGetter) || factionGetter.EditorID is null)
                    continue;

                foreach (NPCFactionEntry? factionEntry in customNPCsByFaction!.NPCs)
                {
                    if (factionEntry.Keys.Any(key => factionGetter.EditorID.Contains(key, StringComparison.OrdinalIgnoreCase)) && !factionEntry.ForbiddenKeys.Any(key => factionGetter.EditorID.Contains(key, StringComparison.OrdinalIgnoreCase)))
                    {
                        // Seeded per NPC so the result doesn't depend on processing order.
                        short newLevel = (short)(factionEntry.Level ?? Patcher.RandomFor(npc.FormKey, "faction").Next((int)factionEntry.MinLevel!, (int)factionEntry.MaxLevel!));
                        npc.Configuration.Level = new NpcLevel() { Level = (short)Math.Max(newLevel * levelModMult + levelModAdd, 1) };
                        return true;
                    }
                }
            }

            return false;
        }

        // Gives all NPCs that revolve around the player a static level and applies level modifiers.
        private static bool SetStaticLevel(Npc npc, ILinkCache linkCache)
        {
            GetLevelMultiplier(npc, linkCache, out short levelModAdd, out float levelModMult);

            bool wasChanged = GetNPCLevelByEDID(npc, levelModAdd, levelModMult) || GetNPCLevelByFaction(npc, linkCache, levelModAdd, levelModMult);
            if (wasChanged)
                return true;

            if (npc.Configuration.Level is PcLevelMult pcLevelMult)
            {
                wasChanged = true;
                bool isUnique = npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique);
                float lvlMult = (pcLevelMult.LevelMult <= 0) ? 1 : pcLevelMult.LevelMult;

                int lvlMin = Math.Max((int)npc.Configuration.CalcMinLevel, 1);
                int lvlMax = npc.Configuration.CalcMaxLevel <= 0 ? (isUnique ? 100 : 80) : npc.Configuration.CalcMaxLevel;

                short finalLevel = (short)((Math.Round((lvlMin + lvlMax) / 2.0f) + lvlMin * lvlMult) * levelModMult + levelModAdd);

                npc.Configuration.Level = new NpcLevel() { Level = finalLevel };
            }
            else if (npc.Configuration.Level is NpcLevel npcLevel)
            {
                short prevLevel = npcLevel.Level;
                npcLevel.Level = (short)Math.Max(npcLevel.Level * levelModMult + levelModAdd, 1); 
                wasChanged = npcLevel.Level != prevLevel;
            }

            return wasChanged;
        }

        // Changes the inventory of NPCs to have weaker or stronger versions of their equipment lists based on their level.
        private static bool ChangeEquipment(Npc npc, ILinkCache linkCache)
        {
            if (npc.Configuration.Level is not NpcLevel npcLevel)
                return false;

            string usedPostfix;
            if (Patcher.ModSettings.Value.Items.AllowMidTier)
                usedPostfix = npcLevel.Level < 13 ? TUSConstants.WeakPostfix : npcLevel.Level > 27 ? TUSConstants.StrongPostfix : "";
            else
                usedPostfix = npcLevel.Level <= 27 ? TUSConstants.WeakPostfix : TUSConstants.StrongPostfix;

            if (usedPostfix.IsNullOrEmpty())
                return false;

            bool wasChanged = false;
            foreach (ContainerEntry? entry in npc.Items.EmptyIfNull())
            {
                ILeveledItemGetter? resolvedItem = entry.Item.Item.TryResolve<ILeveledItemGetter>(linkCache);
                if (resolvedItem is not null && GeneratedRecords.TryGetLeveledItem(resolvedItem.EditorID, usedPostfix, out var newItem))
                {
                    entry.Item.Item = newItem.ToLink();
                    wasChanged = true;
                }
            }

            IOutfitGetter? npcOutfit = npc.DefaultOutfit.TryResolve(linkCache);
            if (npcOutfit is not null && GeneratedRecords.TryGetOutfit(npcOutfit.EditorID, usedPostfix, out var newOutfit))
            {
                npc.DefaultOutfit = newOutfit.ToNullableLink();
                wasChanged = true;
            }

            return wasChanged;
        }

        private static void DistributeSkills(IReadOnlyDictionary<Skill, byte> skillWeights, IDictionary<Skill, byte> skillValues, int skillPoints)
        {
            float weightSum = 0;
            bool firstPass = true;
            byte maxSkill = Patcher.ModSettings.Value.NPCs.NPCMaxSkillLevel;
            List<KeyValuePair<Skill, byte>> tempWeights = skillWeights.ToList();
            
            do
            {
                int pointOverflow = 0;
                weightSum = tempWeights.Any() ? tempWeights.Sum(x => x.Value) : 0;
                for (int i=tempWeights.Count - 1; i>=0; --i)
                {
                    if (firstPass)
                        skillValues[tempWeights[i].Key] = 15;

                    skillValues[tempWeights[i].Key] += (byte)(skillPoints * (tempWeights[i].Value / weightSum));
                    if (skillValues[tempWeights[i].Key] > maxSkill)
                    {
                        pointOverflow += skillValues[tempWeights[i].Key] - maxSkill;
                        skillValues[tempWeights[i].Key] = maxSkill;
                        tempWeights.RemoveAt(i);
                    }
                }

                firstPass = false;
                skillPoints = pointOverflow;
            } while (skillPoints > 0 && weightSum > 0);
        }

        private static bool RelevelNPCSkills(Npc npc, ILinkCache linkCache)
        {
            // NPCs that inherit stats from a template don't need their skills changed.
            if (npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Stats) && !npc.Template.IsNull)
                return false;

            if (!npc.Race.TryResolve<IRaceGetter>(linkCache, out var npcRace))
                return false;

            // Creature Guard: Prevent altering skill points of creatures that don't interact with skill perk trees.
            if (!npcRace.HasKeyword(Skyrim.Keyword.ActorTypeNPC) && !npcRace.HasKeyword(Skyrim.Keyword.ActorTypeUndead) &&
                (npc.Perks is null || !npc.Perks.Any(p => treePerksCache!.Contains(p.Perk.FormKey))))
            {
                return false;
            }

            // Child Guard: Skip children unless they are configured to fight (i.e. not a coward or have a combat style)
            if (npcRace.Flags.HasFlag(Race.Flag.Child) &&
                npc.AIData.Confidence == Confidence.Cowardly &&
                npc.CombatStyle.IsNull)
            {
                return false;
            }

            float skillsPerLevel = Patcher.ModSettings.Value.NPCs.NPCSkillsPerLevel;
            if (skillsPerLevel > 0 && npc.PlayerSkills is not null && npc.Configuration.Level is NpcLevel npcLevel)
            {
                if (npc.Class.TryResolve(linkCache, out var classGetter))
                {
                    // Cache current skill allocations to verify if distribution shifts anything
                    var oldSkills = npc.PlayerSkills.SkillValues.ToDictionary(x => x.Key, x => x.Value);

                    DistributeSkills(classGetter.SkillWeights, npc.PlayerSkills.SkillValues, (int)Math.Round(skillsPerLevel * npcLevel.Level));

                    // Return true only if a value was genuinely altered
                    return oldSkills.Any(kvp => npc.PlayerSkills.SkillValues[kvp.Key] != kvp.Value);
                }
            }

            return false;
        }

        private static bool GetTreeFromSkill(Skill activeSkill, ILinkCache linkCache, out IActorValueInformationGetter? actorValue)
        {
            switch(activeSkill)
            {
                case Skill.Alchemy: actorValue = Skyrim.ActorValueInformation.AVAlchemy.TryResolve(linkCache); return true;
                case Skill.Alteration: actorValue = Skyrim.ActorValueInformation.AVAlteration.TryResolve(linkCache); return true;
                case Skill.Archery: actorValue = Skyrim.ActorValueInformation.AVMarksman.TryResolve(linkCache); return true;
                case Skill.Block: actorValue = Skyrim.ActorValueInformation.AVBlock.TryResolve(linkCache); return true;
                case Skill.Conjuration: actorValue = Skyrim.ActorValueInformation.AVConjuration.TryResolve(linkCache); return true;
                case Skill.Destruction: actorValue = Skyrim.ActorValueInformation.AVDestruction.TryResolve(linkCache); return true;
                case Skill.Enchanting: actorValue = Skyrim.ActorValueInformation.AVEnchanting.TryResolve(linkCache); return true;
                case Skill.HeavyArmor: actorValue = Skyrim.ActorValueInformation.AVHeavyArmor.TryResolve(linkCache); return true;
                case Skill.Illusion: actorValue = Skyrim.ActorValueInformation.AVMysticism.TryResolve(linkCache); return true;
                case Skill.LightArmor: actorValue = Skyrim.ActorValueInformation.AVLightArmor.TryResolve(linkCache); return true;
                case Skill.Lockpicking: actorValue = Skyrim.ActorValueInformation.AVLockpicking.TryResolve(linkCache); return true;
                case Skill.OneHanded: actorValue = Skyrim.ActorValueInformation.AVOneHanded.TryResolve(linkCache); return true;
                case Skill.Pickpocket: actorValue = Skyrim.ActorValueInformation.AVPickpocket.TryResolve(linkCache); return true;
                case Skill.Restoration: actorValue = Skyrim.ActorValueInformation.AVRestoration.TryResolve(linkCache); return true;
                case Skill.Smithing: actorValue = Skyrim.ActorValueInformation.AVSmithing.TryResolve(linkCache); return true;
                case Skill.Sneak: actorValue = Skyrim.ActorValueInformation.AVSneak.TryResolve(linkCache); return true;
                case Skill.Speech: actorValue = Skyrim.ActorValueInformation.AVSpeechcraft.TryResolve(linkCache); return true;
                case Skill.TwoHanded: actorValue = Skyrim.ActorValueInformation.AVTwoHanded.TryResolve(linkCache); return true;
                default: actorValue = null;  return false;
            }
        }

        private static bool PerformCompare<T>(IConditionGetter? perkCondition, T lValue, T rValue ) where T : IComparable<T>
        {
            if (perkCondition is null)
                return false;

            return perkCondition.CompareOperator switch
            {
                CompareOperator.EqualTo => lValue.CompareTo(rValue) == 0,
                CompareOperator.GreaterThan => lValue.CompareTo(rValue) > 0,
                CompareOperator.GreaterThanOrEqualTo => lValue.CompareTo(rValue) >= 0,
                CompareOperator.LessThan => lValue.CompareTo(rValue) < 0,
                CompareOperator.LessThanOrEqualTo => lValue.CompareTo(rValue) <= 0,
                CompareOperator.NotEqualTo => lValue.CompareTo(rValue) != 0,
                _ => false,
            };
        }

        private static void RemoveOldPerks(Npc npc, ILinkCache vanillaCache)
        {
            if (npc.Perks is null || npc.Perks.Count <= 0)
                return;

            for(int i=npc.Perks.Count - 1; i>=0; --i)
            {
                // Always keep the base skill boosts.
                if (npc.Perks[i].Perk.Equals(Skyrim.Perk.AlchemySkillBoosts) || npc.Perks[i].Perk.Equals(Skyrim.Perk.PerkSkillBoosts))
                    continue;

                // Remove if present in the vanilla cache.
                if (vanillaCache.TryResolve(npc.Perks[i].Perk, out var perk))
                    npc.Perks.RemoveAt(i);
            }
        }

        // A perk entry whose record can't be found (deleted, or from a plugin that isn't loaded) shows up as an error in xEdit, and writing it into
        // the patch can even make it depend on a plugin that isn't in the load order. Such entries are dropped. Perks the patcher added itself
        // are found through the same link cache, so they are not affected.
        private static bool RemoveUnresolvablePerks(Npc npc, ILinkCache linkCache)
        {
            if (npc.Perks is null)
                return false;

            bool removedAny = false;
            for (int i = npc.Perks.Count - 1; i >= 0; --i)
            {
                IFormLink<IPerkGetter> perkLink = npc.Perks[i].Perk;
                if (!perkLink.IsNull && perkLink.TryResolve(linkCache, out var resolvedPerk))
                    continue;

                unresolvablePerkKeys.Add(perkLink.FormKey);
                PatchReport.Trace(npc, "Removed a perk entry that can't be resolved: " + perkLink.FormKey);
                npc.Perks.RemoveAt(i);
                removedAny = true;
            }

            if (removedAny)
            {
                ++npcsWithUnresolvablePerks;
                if (npc.Perks.Count == 0)
                    npc.Perks = null;
            }

            return removedAny;
        }

        // Generic NPCs (not flagged Unique) are the ones whose authored perks are most likely careless, like a necromancer given warrior perks.
        // Unique NPCs keep their perks unless the setting says all NPCs.
        private static bool ShouldFixMismatchedPerks(Npc npc)
        {
            var settings = Patcher.ModSettings.Value.NPCs;
            if (!settings.RemoveMismatchedPerks)
                return false;

            return !settings.MismatchedPerksOnlyForGenericNPCs || !npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique);
        }

        // Removes the NPC's perks from skill trees it doesn't use, whichever plugin the perks come from. A skill counts as used if its weight
        // in the NPC's class (built from its equipment and spells) is above 0. The distribution that follows then spends the points where
        // the NPC actually benefits. Perks outside the skill trees (abilities, race perks) and the base skill boosts are left alone.
        private static void RemoveMismatchedPerks(Npc npc, IReadOnlyDictionary<Skill, byte> skillWeights, ILinkCache linkCache)
        {
            if (npc.Perks is null || perkSkills is null)
                return;

            // With no skill in use there is nothing to judge the perks by.
            if (!skillWeights.Values.Any(weight => weight > 0))
                return;

            for (int i = npc.Perks.Count - 1; i >= 0; --i)
            {
                FormKey perkKey = npc.Perks[i].Perk.FormKey;
                if (perkKey == Skyrim.Perk.AlchemySkillBoosts.FormKey || perkKey == Skyrim.Perk.PerkSkillBoosts.FormKey)
                    continue;

                bool watched = PatchReport.IsWatched(npc);
                string perkName = watched && linkCache.TryResolve(new FormLink<IPerkGetter>(perkKey), out var perkRecord) && perkRecord.EditorID is not null ? perkRecord.EditorID : perkKey.ToString();

                if (!perkSkills.TryGetValue(perkKey, out Skill perkSkill))
                {
                    if (watched)
                        PatchReport.Trace(npc, "Perk " + perkName + ": not in any skill tree, kept");

                    continue;
                }

                skillWeights.TryGetValue(perkSkill, out byte weight);
                if (watched)
                    PatchReport.Trace(npc, "Perk " + perkName + ": " + perkSkill + " tree, class weight " + weight + (weight == 0 ? ", removed" : ", kept"));

                if (weight == 0)
                    npc.Perks.RemoveAt(i);
            }
        }

        private static bool FulfillsPerkConditions(Npc npc, IPerkGetter perkEntry, Skill currSkill, ILinkCache linkCache)
        {
            // Check if NPC already has the perk or not.
            if (npc.Perks!.Any(x => x.Perk.FormKey == perkEntry.FormKey)) return false;
            
            // All conditions have to hold, so each result is combined with the previous ones instead of replacing them.
            bool fulfillsConditions = true;
            foreach(IConditionGetter? perkCondition in perkEntry.Conditions)
            {
                if (perkCondition is null)
                    continue;

                if (perkCondition is not ConditionFloat condFloat)
                    continue;

                if (condFloat.Data is GetBaseActorValueConditionData avData && (int)avData.ActorValue == (int)currSkill)
                {
                    fulfillsConditions &= PerformCompare(condFloat, npc.PlayerSkills!.SkillValues[currSkill], condFloat.ComparisonValue);
                }
                else if (condFloat.Data is HasPerkConditionData perkData && perkData.Perk.Link.TryResolve(linkCache, out var requiredPerk))
                {
                    if (condFloat.CompareOperator == CompareOperator.EqualTo && condFloat.ComparisonValue == 1 || condFloat.CompareOperator == CompareOperator.NotEqualTo && condFloat.ComparisonValue == 0)
                        fulfillsConditions &= npc.Perks!.Any(x => x.Perk.FormKey == requiredPerk.FormKey);
                    else if (condFloat.CompareOperator == CompareOperator.EqualTo && condFloat.ComparisonValue == 0 || condFloat.CompareOperator == CompareOperator.NotEqualTo && condFloat.ComparisonValue == 1)
                        fulfillsConditions &= !npc.Perks!.Any(x => x.Perk.FormKey == requiredPerk.FormKey);
                }
                else return false;
            }
            
            return fulfillsConditions;
        }

        private static bool DistributeNPCPerks(Npc npc, ILinkCache linkCache, ILinkCache vanillaCache)
        {
            // NPCs with the inherit spell list flag actually inherit perks, so no need to change them.
            if (npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.SpellList) && !npc.Template.IsNull)
            {
                PatchReport.Trace(npc, "Perk step skipped: the NPC inherits its template's perks, so the template record is the one that has to be fixed");
                return false;
            }

            // Check the keyword filters to see if any should be excluded.
            if (!ShouldModifyPerks(npc, linkCache))
            {
                PatchReport.Trace(npc, "Perk step skipped: the perk distribution filter (a keyword on the NPC or its race) excludes it");
                return false;
            }

            //if (npc.Perks is null || !npc.Perks.Any(p => treePerksCache!.Contains(p.Perk.FormKey)))
                //return false;

            float perksPerLevel = Patcher.ModSettings.Value.NPCs.NPCPerksPerLevel;
            if(perksPerLevel > 0)
            {
                if (npc.PlayerSkills is null)
                    return false;

                if (!npc.Class.TryResolve<IClassGetter>(linkCache, out IClassGetter? npcClass))
                    return false;

                if (!npc.Race.TryResolve<IRaceGetter>(linkCache, out IRaceGetter? npcRace))
                    return false;

                if (!IsHumanoidRace(npcRace))
                {
                    PatchReport.Trace(npc, "Perk step skipped: the race " + (npcRace.EditorID ?? "?") + " is not humanoid (it needs the NPC or undead actor type, must not be an animal or dragon, and must not match NonHumanoidRaceKeys)");
                    return false;
                }

                if (npc.Configuration.Level is NpcLevel npcLevel)
                    perksPerLevel *= npcLevel.Level;

                var originalPerks = npc.Perks?.Select(x => x.Perk.FormKey).ToList() ?? new List<FormKey>();

                npc.Perks ??= new();
                if (Patcher.ModSettings.Value.NPCs.RemoveVanillaPerks)
                    RemoveOldPerks(npc, vanillaCache);

                // A rule's focus skills force the cleanup, even for unique NPCs or with the general setting off.
                bool focusedByRule = SpellDistributor.GetFocusSkills(npc, npcRace, linkCache) is not null;
                if (PatchReport.IsWatched(npc))
                    PatchReport.Trace(npc, "Perk cleanup: class " + (npcClass.EditorID ?? "?") + " has skill weights " + string.Join(", ", npcClass.SkillWeights.Where(x => x.Value > 0).Select(x => x.Key + " " + x.Value)) +
                        "; focused by a rule " + focusedByRule + "; general cleanup applies to this NPC " + ShouldFixMismatchedPerks(npc));

                if (focusedByRule || ShouldFixMismatchedPerks(npc))
                    RemoveMismatchedPerks(npc, npcClass.SkillWeights, linkCache);

                // Custom perk trees the NPC qualifies for (by spells, factions, keywords...), and what they block from the regular trees.
                List<CustomTree> customTrees = CustomPerksPatcher.GetQualifyingTrees(npc, npcRace, linkCache);
                PerkBlockList? perkBlocks = CustomPerksPatcher.CreateBlockList(customTrees);

                int perkOverflow = 0;
                List<KeyValuePair<Skill, byte>> perkDistribution = npcClass.SkillWeights.ToList();
                float weightSum = perkDistribution.Any() ? perkDistribution.Sum(x => x.Value) : 0;
                foreach(KeyValuePair<Skill, byte> perkWeight in perkDistribution)
                {
                    if (perkWeight.Value <= 0)
                        continue;

                    byte perksToSpend = (byte)Math.Round(perkOverflow + perksPerLevel * (perkWeight.Value / weightSum));
                    if (perksToSpend <= 0)
                        continue;

                    if (!GetTreeFromSkill(perkWeight.Key, linkCache, out var perkTree) || perkTree!.PerkTree is null)
                        continue;

                    // Custom trees using this skill as proxy get their share of the points first, the rest goes to the regular tree.
                    perksToSpend = CustomPerksPatcher.SpendPerks(npc, perkWeight.Key, perksToSpend, customTrees);
                    if (perksToSpend <= 0)
                    {
                        perkOverflow = 0;
                        continue;
                    }

                    while(perksToSpend > 0)
                    {
                        bool wasPerkAdded = false;
                        foreach(IActorValuePerkNodeGetter? perkNode in perkTree.PerkTree)
                        {
                            if (perksToSpend <= 0)
                                break;

                            if (!perkNode.Perk.TryResolve(linkCache, out var perkEntry) || perkEntry.EditorID is null)
                                continue;

                            if (excludedPerks!.Keys.Any(key => perkEntry.EditorID.Contains(key, StringComparison.OrdinalIgnoreCase)) && !excludedPerks.ForbiddenKeys.Any(key => perkEntry.EditorID.Contains(key, StringComparison.OrdinalIgnoreCase)))
                                continue;

                            if (perkBlocks is not null && perkBlocks.Blocks(perkEntry))
                                continue;

                            if (FulfillsPerkConditions(npc, perkEntry, perkWeight.Key, linkCache))
                            {
                                --perksToSpend;
                                wasPerkAdded = true;
                                npc.Perks!.Add(new PerkPlacement() { Perk = perkEntry.ToLink(), Rank = 1 });
                            }

                            while (perksToSpend > 0 && perkEntry.NextPerk.TryResolve<IPerkGetter>(linkCache, out perkEntry))
                            {
                                if (perkBlocks is not null && perkBlocks.Blocks(perkEntry))
                                    break;

                                if (FulfillsPerkConditions(npc, perkEntry, perkWeight.Key, linkCache))
                                {
                                    --perksToSpend;
                                    wasPerkAdded = true;
                                    npc.Perks!.Add(new PerkPlacement() { Perk = perkEntry.ToLink(), Rank = 1 });
                                } else break;
                            }
                        }

                        if (!wasPerkAdded)
                        {
                            perkOverflow = perksToSpend;
                            break;
                        } else perkOverflow = 0;
                    }
                }

                if (PatchReport.Enabled)
                {
                    string mainSkills = string.Join(", ", perkDistribution.Where(x => x.Value > 0).OrderByDescending(x => x.Value).Take(4)
                        .Select(x => x.Key + " " + npc.PlayerSkills!.SkillValues[x.Key]));
                    PatchReport.Add(npc, "Perk points: " + Math.Round(perksPerLevel) + " to spend, " + perkOverflow + " left unspent. Main skills: " + mainSkills);
                }

                if (npc.Perks.Count == 0)
                    npc.Perks = null;

                // Only report a change when the perks differ, otherwise every eligible NPC would be written to the patch for nothing.
                List<FormKey> finalPerks = npc.Perks?.Select(x => x.Perk.FormKey).ToList() ?? new List<FormKey>();
                PatchReport.AddPerkChanges(npc, originalPerks, finalPerks, linkCache);

                return !originalPerks.SequenceEqual(finalPerks);
            }

            return false;
        }

        private static void DisableExtraDamagePerks(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            if (!Patcher.ModSettings.Value.NPCs.DisableExtraDamagePerks)
                return;

            foreach (IPerkGetter? perkGetter in state.LoadOrder.PriorityOrder.Perk().WinningOverrides().Where(x => x.EditorID is not null && x.EditorID.Contains("crExtraDamage", StringComparison.OrdinalIgnoreCase)))
            {
                Perk perkCopy = state.PatchMod.Perks.GetOrAddAsOverride(perkGetter);
                perkCopy.Effects.Clear();
            }
        }

        private static bool IsFollower(Npc npc)
        {
            if (!Patcher.ModSettings.Value.NPCs.ScalingFollowers || npc.EditorID is null)
                return false;

            bool isFollower = npc.Factions.Any(rankPlacement => rankPlacement.Faction.Equals(Skyrim.Faction.PotentialFollowerFaction) || rankPlacement.Faction.Equals(Skyrim.Faction.PotentialHireling));
            foreach (FollowerEntry followerEntry in followerList!.Followers)
            {
                // An empty key would match every NPC.
                if (string.IsNullOrEmpty(followerEntry.Key) || !npc.EditorID.Contains(followerEntry.Key, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Forbidden keys belong to the entry whose key matched, like in every other config file.
                if (!followerEntry.ForbiddenKeys.Any(forbiddenKey => npc.EditorID.Contains(forbiddenKey, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            return isFollower;
        }

        private static bool SetFollowerScaling(Npc npc)
        {
            if (!IsFollower(npc))
                return false;

            short currLevel = (npc.Configuration.Level as NpcLevel)?.Level ?? 40;
            npc.Configuration.Level = new PcLevelMult { LevelMult = 1 };
            npc.Configuration.CalcMinLevel = Math.Max(npc.Configuration.CalcMinLevel, (short)1);
            npc.Configuration.CalcMaxLevel = Math.Max(npc.Configuration.CalcMaxLevel, currLevel);

            return true;
        }

        /// <summary>
        /// Processes the leaves of the leveled item lists and manages the skill weights dictionary.
        /// </summary>
        /// <param name="itemGetter"></param>
        /// <param name="skillWeights"></param>
        /// <param name="linkCache"></param>
        /// <param name="divisor"></param>
        private static void GetItemSkillWeights(IItemGetter itemGetter, IDictionary<Skill, float> skillWeights, float divisor = 1)
        {
            // Add to weights when desired items are found.
            if (itemGetter is IWeaponGetter weaponGetter)
            {
                if (weaponGetter.Data is null || weaponGetter.Data.Skill is null)
                    return;

                skillWeights[(Skill)weaponGetter.Data.Skill] += 1 / divisor;
            }
            else if (itemGetter is IArmorGetter armorGetter)
            {
                if (armorGetter.HasKeyword(Skyrim.Keyword.ArmorShield))
                    skillWeights[Skill.Block] += 1 / divisor;

                if (armorGetter.HasKeyword(Skyrim.Keyword.ArmorHeavy))
                    skillWeights[Skill.HeavyArmor] += 1 / divisor;
                else if (armorGetter.HasKeyword(Skyrim.Keyword.ArmorLight))
                    skillWeights[Skill.LightArmor] += 1 / divisor;
            }
        }

        /// <summary>
        /// Traverses the leveled item lists and calls the function managing the skill weights when a leaf is found.
        /// </summary>
        /// <param name="lvliGetter"></param>
        /// <param name="skillWeights"></param>
        /// <param name="linkCache"></param>
        private static void GetItemSkillWeights(ILeveledItemGetter lvliGetter, IDictionary<Skill, float> skillWeights, ILinkCache linkCache, float divisor = 1)
        {
            List<ILeveledItemEntryGetter> nodes = lvliGetter.Entries?.ToList() ?? new();
            while (nodes.Any())
            {
                var node = nodes.Last();
                nodes.RemoveAt(nodes.Count - 1);
                if (node.Data is null || !node.Data.Reference.TryResolve(linkCache, out var entryGetter))
                    continue;

                if (entryGetter is ILeveledItemGetter lvliNode)
                {
                    foreach (var child in lvliNode.Entries.EmptyIfNull())
                        nodes.Add(child);
                }
                else GetItemSkillWeights(entryGetter, skillWeights, divisor);
            }
        }

        /// <summary>
        /// Processes outfits, manages the skill weights if an outfit contains an armor, otherwise calls the leveled list traversal function.
        /// </summary>
        /// <param name="outfitTargetGetter"></param>
        /// <param name="skillWeights"></param>
        /// <param name="linkCache"></param>
        private static void GetItemSkillWeights(IOutfitTargetGetter outfitTargetGetter, IDictionary<Skill, float> skillWeights, ILinkCache linkCache)
        {
            // Go through the leveled list tree.
            if (outfitTargetGetter is ILeveledItemGetter leveledItemGetter)
            {
                GetItemSkillWeights(leveledItemGetter, skillWeights, linkCache);
            }
            // Add to weights when desired items are found.
            else if (outfitTargetGetter is IArmorGetter armorGetter)
            {
                if (armorGetter.HasKeyword(Skyrim.Keyword.ArmorShield))
                    skillWeights[Skill.Block] += 1;

                if (armorGetter.HasKeyword(Skyrim.Keyword.ArmorHeavy))
                    skillWeights[Skill.HeavyArmor] += 1;
                else if (armorGetter.HasKeyword(Skyrim.Keyword.ArmorLight))
                    skillWeights[Skill.LightArmor] += 1;
            }
        }

        /// <summary>
        /// Processes the leaves of the leveled spell lists and managed the skill weights dictionary.
        /// </summary>
        /// <param name="spellRecordGetter"></param>
        /// <param name="skillWeights"></param>
        /// <param name="linkCache"></param>
        /// <param name="divisor"></param>
        private static void GetSpellSkillWeights(ISpellRecordGetter spellRecordGetter, IDictionary<Skill, float> skillWeights, ILinkCache linkCache, float divisor = 1)
        {
            if (spellRecordGetter is not ISpellGetter finalSpell)
                return;

            if (finalSpell.Type != SpellType.Spell)
                return;

            // Get magic skill from magic effect.
            foreach (var effectGetter in finalSpell.Effects)
            {
                if(effectGetter.BaseEffect.IsNull || !effectGetter.BaseEffect.TryResolve(linkCache, out var mgefGetter))
                    continue;

                // Return once incremented, don't need to go through all mgefs, just until we find one with one of the magic schools.
                switch (mgefGetter.MagicSkill)
                {
                    case ActorValue.Destruction:
                        skillWeights[Skill.Destruction] += 1 / divisor;
                        return;
                    case ActorValue.Alteration:
                        skillWeights[Skill.Alteration] += 1 / divisor;
                        return;
                    case ActorValue.Conjuration:
                        skillWeights[Skill.Conjuration] += 1 / divisor;
                        return;
                    case ActorValue.Illusion:
                        skillWeights[Skill.Illusion] += 1 / divisor;
                        return;
                    case ActorValue.Restoration:
                        skillWeights[Skill.Restoration] += 1 / divisor;
                        return;
                }
            }
        }

        /// <summary>
        /// Traverses the leveled spell lists and calls the function managing the skill weights when a leaf is found.
        /// </summary>
        /// <param name="leveledSpellGetter"></param>
        /// <param name="skillWeights"></param>
        /// <param name="linkCache"></param>
        /// <param name="divisor"></param>
        private static void GetSpellSkillWeights(ILeveledSpellGetter leveledSpellGetter, IDictionary<Skill, float> skillWeights, ILinkCache linkCache, float divisor = 1)
        {
            List<ILeveledSpellEntryGetter> nodes = leveledSpellGetter.Entries?.ToList() ?? new();
            while (nodes.Any())
            {
                var node = nodes.Last();
                nodes.RemoveAt(nodes.Count - 1);
                if (node.Data is null || !node.Data.Reference.TryResolve(linkCache, out var entryGetter))
                    continue;

                if (entryGetter is ILeveledSpellGetter lvlSpellNode)
                {
                    foreach (var child in lvlSpellNode.Entries.EmptyIfNull())
                        nodes.Add(child);
                }
                else GetSpellSkillWeights(entryGetter, skillWeights, linkCache, divisor);
            }
        }

        /// <summary>
        /// Resolves npc templates and traverses leveled npc lists, then calls GetItemSkillWeights on the leaves.
        /// </summary>
        /// <param name="npcSpawn"></param>
        /// <param name="skillWeights"></param>
        /// <param name="linkCache"></param>
        private static void PopulateByInventory(INpcSpawnGetter npcSpawn, IDictionary<Skill, float> skillWeights, ILinkCache linkCache)
        {
            List<ValueTuple<INpcSpawnGetter, int>> nodes = new();
            if (npcSpawn is INpcGetter npcGetter)
            {
                if (npcGetter.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Inventory) && npcGetter.Template.TryResolve(linkCache, out var newNpcSingleSpawn))
                {
                    nodes.Add(new(newNpcSingleSpawn, 1));
                }
                else // Populate skill weights by inventory.
                {
                    foreach (var itemEntry in npcGetter.Items.EmptyIfNull())
                    {
                        if (!itemEntry.Item.Item.TryResolve(linkCache, out var itemGetter))
                            continue;

                        if (itemGetter is ILeveledItemGetter leveledItemGetter)
                            GetItemSkillWeights(leveledItemGetter, skillWeights, linkCache);
                        else
                            GetItemSkillWeights(itemGetter, skillWeights);
                    }
                }
            }
            else if (npcSpawn is ILeveledNpcGetter listGetter)
            {
                foreach (var listEntry in listGetter.Entries.EmptyIfNull())
                {
                    if (listEntry.Data is null || !listEntry.Data.Reference.TryResolve(linkCache, out var newNpcListSpawn))
                        continue;

                    nodes.Add(new(newNpcListSpawn, listGetter.Entries!.Count));
                }
            }

            while (nodes.Any())
            {
                var node = nodes.Last();
                nodes.RemoveAt(nodes.Count - 1);

                if (node.Item1 is ILeveledNpcGetter listGetter)
                {
                    foreach (var child in listGetter.Entries.EmptyIfNull())
                    {
                        if (child.Data is null || !child.Data.Reference.TryResolve(linkCache, out var listSpawn))
                            continue;

                        nodes.Add(new(listSpawn, listGetter.Entries!.Count));
                    }
                }
                else if (node.Item1 is INpcGetter singleGetter)
                {
                    if (singleGetter.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Inventory) && singleGetter.Template.TryResolve(linkCache, out var singleSpawn))
                    {
                        nodes.Add(new(singleSpawn, 1));
                    }
                    else // Populate skill weights by inventory.
                    {
                        foreach (var itemEntry in singleGetter.Items.EmptyIfNull())
                        {
                            if (!itemEntry.Item.Item.TryResolve(linkCache, out var itemGetter))
                                continue;

                            if (itemGetter is ILeveledItemGetter leveledItemGetter)
                                GetItemSkillWeights(leveledItemGetter, skillWeights, linkCache, node.Item2);
                            else
                                GetItemSkillWeights(itemGetter, skillWeights, node.Item2);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Resolves npc templates and traverses leveled npc lists, then calls GetSpellSkillWeights on the leaves.
        /// </summary>
        /// <param name="npcSpawn"></param>
        /// <param name="skillWeights"></param>
        /// <param name="linkCache"></param>
        private static void PopulateBySpells(INpcSpawnGetter npcSpawn, IDictionary<Skill, float> skillWeights, ILinkCache linkCache)
        {
            List<ValueTuple<INpcSpawnGetter, int>> nodes = new();
            if (npcSpawn is INpcGetter npcGetter)
            {
                if (npcGetter.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Inventory) && npcGetter.Template.TryResolve(linkCache, out var newNpcSingleSpawn))
                {
                    nodes.Add(new(newNpcSingleSpawn, 1));
                }
                else // Populate skill weights by inventory.
                {
                    foreach (var spellEntry in npcGetter.ActorEffect.EmptyIfNull())
                    {
                        if (!spellEntry.TryResolve(linkCache, out var spellRecordGetter))
                            continue;

                        if (spellRecordGetter is ILeveledSpellGetter leveledSpellGetter)
                            GetSpellSkillWeights(leveledSpellGetter, skillWeights, linkCache);
                        else
                            GetSpellSkillWeights(spellRecordGetter, skillWeights, linkCache);
                    }
                }
            }
            else if (npcSpawn is ILeveledNpcGetter listGetter)
            {
                foreach (var listEntry in listGetter.Entries.EmptyIfNull())
                {
                    if (listEntry.Data is null || !listEntry.Data.Reference.TryResolve(linkCache, out var newNpcListSpawn))
                        continue;

                    nodes.Add(new(newNpcListSpawn, listGetter.Entries!.Count));
                }
            }

            while (nodes.Any())
            {
                var node = nodes.Last();
                nodes.RemoveAt(nodes.Count - 1);

                if (node.Item1 is ILeveledNpcGetter listGetter)
                {
                    foreach (var child in listGetter.Entries.EmptyIfNull())
                    {
                        if (child.Data is null || !child.Data.Reference.TryResolve(linkCache, out var listSpawn))
                            continue;

                        nodes.Add(new(listSpawn, listGetter.Entries!.Count));
                    }
                }
                else if (node.Item1 is INpcGetter singleGetter)
                {
                    if (singleGetter.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Inventory) && singleGetter.Template.TryResolve(linkCache, out var singleSpawn))
                    {
                        nodes.Add(new(singleSpawn, 1));
                    }
                    else // Populate skill weights by inventory.
                    {
                        foreach (var spellEntry in singleGetter.ActorEffect.EmptyIfNull())
                        {
                            if (!spellEntry.TryResolve(linkCache, out var spellRecordGetter))
                                continue;

                            if (spellRecordGetter is ILeveledSpellGetter leveledSpellGetter)
                                GetSpellSkillWeights(leveledSpellGetter, skillWeights, linkCache, node.Item2);
                            else
                                GetSpellSkillWeights(spellRecordGetter, skillWeights, linkCache, node.Item2);
                        }
                    }
                }
            }
        }

        private static void PopulateByOutfit(Npc npc, IDictionary<Skill, float> skillWeights, ILinkCache linkCache)
        {
            if (npc.DefaultOutfit.IsNull || !npc.DefaultOutfit.TryResolve(linkCache, out var outfitGetter))
                return;

            foreach (var outfitEntry in outfitGetter!.Items.EmptyIfNull())
            {
                if (!outfitEntry.TryResolve(linkCache, out var entryGetter))
                    continue;

                GetItemSkillWeights(entryGetter, skillWeights, linkCache);
            }
        }

        private static void PopulateSkillWeights(Npc npc, IDictionary<Skill, float> skillWeights, ILinkCache linkCache)
        {
            // Populate weights.
            PopulateByInventory(npc, skillWeights, linkCache);
            PopulateBySpells(npc, skillWeights, linkCache);
            PopulateByOutfit(npc, skillWeights, linkCache);

            // Ceil them all to the nearest whole value.
            skillWeights.ForEach(x => skillWeights[x.Key] = (float)Math.Ceiling(x.Value));
        }

        private static void CalculateClassWeights(IClassGetter npcClass, IDictionary<Skill, float> newSkillWeights)
        {
            List<KeyValuePair<Skill, float>> weightList = newSkillWeights.Where(entry => entry.Value > 0).ToList();

            // Sort the weights in ascending value.
            weightList.Sort((x, y) => x.Value.CompareTo(y.Value));

            // Assign the real weights.
            float lastValue = weightList[0].Value;
            for (int weight = 1, i = 0; i < weightList.Count; i++)
            {
                if (weightList[i].Value > lastValue)
                {
                    weight = i + 1;
                    lastValue = weightList[i].Value;
                }

                weightList[i] = new (weightList[i].Key, weight);
            }

            // Apply stat distribution ratios to skill weights to correct overspec in the wrong skill.
            bool isHybridClass = weightList.Where(x => x.Key == Skill.Block || x.Key == Skill.OneHanded || x.Key == Skill.TwoHanded || x.Key == Skill.LightArmor || x.Key == Skill.HeavyArmor).Sum(x => x.Value) > 0 &&
                weightList.Where(x => x.Key == Skill.Illusion || x.Key == Skill.Alteration || x.Key == Skill.Conjuration || x.Key == Skill.Destruction || x.Key == Skill.Restoration).Sum(x => x.Value) > 0;

            float combatRatio = -1;
            float magicRatio = -1;
            if (isHybridClass)
            {
                float weightSum = npcClass.StatWeights.Sum(x => x.Value);
                float combatSum = npcClass.StatWeights[BasicStat.Health] > npcClass.StatWeights[BasicStat.Magicka] ? npcClass.StatWeights[BasicStat.Health] + npcClass.StatWeights[BasicStat.Stamina] : npcClass.StatWeights[BasicStat.Health];
                float magicSum = npcClass.StatWeights[BasicStat.Magicka] > npcClass.StatWeights[BasicStat.Health] ? npcClass.StatWeights[BasicStat.Magicka] + npcClass.StatWeights[BasicStat.Stamina] : npcClass.StatWeights[BasicStat.Magicka];
                if (npcClass.StatWeights[BasicStat.Health] == npcClass.StatWeights[BasicStat.Magicka])
                    weightSum -= npcClass.StatWeights[BasicStat.Stamina];

                magicRatio = magicSum / weightSum;
                combatRatio = combatSum / weightSum;
                for (int i = 0; i < weightList.Count; i++)
                {
                    switch (weightList[i].Key)
                    {
                        case Skill.Block:
                        case Skill.OneHanded:
                        case Skill.TwoHanded:
                        case Skill.LightArmor:
                        case Skill.HeavyArmor:
                            weightList[i] = new(weightList[i].Key, (float)Math.Round(weightList[i].Value * combatRatio));
                            break;

                        case Skill.Illusion:
                        case Skill.Alteration:
                        case Skill.Conjuration:
                        case Skill.Destruction:
                        case Skill.Restoration:
                            weightList[i] = new(weightList[i].Key, (float)Math.Round(weightList[i].Value * magicRatio));
                            break;
                    }
                }
            }

            weightList.ForEach(x => newSkillWeights[x.Key] = x.Value);

            // If enemy is a combat class and has no shield then give them some block skill.
            if (!isHybridClass && newSkillWeights[Skill.Block] == 0 && (newSkillWeights[Skill.OneHanded] > 0 || newSkillWeights[Skill.TwoHanded] > 0))
                newSkillWeights[Skill.Block] = 1;
        }

        // Gives the NPC a class made only of the skills a spell rule lists as its FocusSkills. The skill levels, perks and spells that come after
        // follow the class. focusApplies tells the caller that a rule decided, so the regular class rebuild must not run.
        private static bool ApplyFocusSkills(Npc npc, IPatcherState<ISkyrimMod, ISkyrimModGetter> state, ILinkCache linkCache, out bool focusApplies)
        {
            focusApplies = false;

            // NPCs that inherit stats inherit the class too, so the rule has to match their template instead.
            if (npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Stats) && !npc.Template.IsNull)
                return false;

            if (!npc.Class.TryResolve(linkCache, out var classGetter))
                return false;

            if (!npc.Race.TryResolve<IRaceGetter>(linkCache, out var npcRace))
                return false;

            List<Skill>? focusSkills = SpellDistributor.GetFocusSkills(npc, npcRace, linkCache, report: true);
            if (focusSkills is null || focusSkills.Count == 0)
                return false;

            focusApplies = true;
            byte weight = (byte)Math.Max(1, 100 / focusSkills.Count);

            bool changed = false;
            foreach (var kvp in classGetter.SkillWeights)
            {
                byte wanted = focusSkills.Contains(kvp.Key) ? weight : (byte)0;
                if (kvp.Value != wanted)
                {
                    changed = true;
                    break;
                }
            }

            if (!changed)
                return false;

            var newClass = state.PatchMod.Classes.AddNew();
            newClass.DeepCopyIn(classGetter);
            newClass.EditorID = "TUSClass" + npc.EditorID;
            npc.Class = newClass.ToLink();

            foreach (Skill skill in newClass.SkillWeights.Keys.ToList())
                newClass.SkillWeights[skill] = focusSkills.Contains(skill) ? weight : (byte)0;

            PatchReport.Add(npc, "Class rebuilt from the focus skills with weight " + weight + " each");
            return true;
        }

        private static bool RebalanceClassValues(Npc npc, IPatcherState<ISkyrimMod, ISkyrimModGetter> state, ILinkCache linkCache)
        {
            if (!Patcher.ModSettings.Value.NPCs.RebuildNPCClasses)
                return false;

            // NPCs that inherit stats inherit class too, so they can be skipped from generation.
            if (npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.Stats) && !npc.Template.IsNull)
                return false;

            if (!npc.Class.TryResolve(linkCache, out var classGetter))
                return false;

            // Skip unique NPCs like smiths, alchemists, shopkeeps, etc.
            if (npc.Configuration.Flags.HasFlag(NpcConfiguration.Flag.Unique))
            {
                if (ExcludedClasses.Any(entry => classGetter.EditorID?.Contains(entry, StringComparison.OrdinalIgnoreCase) ?? false) || ExcludedClasses.Any(entry => classGetter.Name?.String?.Contains(entry, StringComparison.OrdinalIgnoreCase) ?? false))
                    return false;
            }

            if (!npc.Race.TryResolve<IRaceGetter>(linkCache, out var npcRace))
                return false;

            // Creature Guard: If it's not a standard NPC/Undead and has no skill tree perks, skip class rebuilding entirely.
            if (!npcRace.HasKeyword(Skyrim.Keyword.ActorTypeNPC) && !npcRace.HasKeyword(Skyrim.Keyword.ActorTypeUndead) &&
                (npc.Perks is null || !npc.Perks.Any(p => treePerksCache!.Contains(p.Perk.FormKey))))
            {
                return false;
            }

            // Child Guard: Skip children unless they are configured to fight (i.e. not a coward or have a combat style)
            if (npcRace.Flags.HasFlag(Race.Flag.Child) &&
                npc.AIData.Confidence == Confidence.Cowardly &&
                npc.CombatStyle.IsNull)
            {
                return false;
            }

            IDictionary<Skill, float> skillWeights = new Dictionary<Skill, float>();
            classGetter.SkillWeights.ForEach(x => skillWeights[x.Key] = 0); // Populate the dictionary.

            PopulateSkillWeights(npc, skillWeights, linkCache);
            if (skillWeights.All(x => x.Value == 0)) // No data for generating new class.
                return false;

            // Run the calculation on the read-only class first to see if anything actually changes.
            CalculateClassWeights(classGetter, skillWeights);

            bool weightsChanged = false;
            foreach (var kvp in classGetter.SkillWeights)
            {
                byte newWeight = skillWeights.TryGetValue(kvp.Key, out float w) ? (byte)w : (byte)0;
                if (kvp.Value != newWeight)
                {
                    weightsChanged = true;
                    break;
                }
            }

            // If the rebalanced weights are identical to the base class, abort and make no changes
            if (!weightsChanged)
                return false;

            // Make a new class unique to the NPC only when confirmed changes exist.
            var newClass = state.PatchMod.Classes.AddNew();
            newClass.DeepCopyIn(classGetter);
            newClass.EditorID = "TUSClass" + npc.EditorID;
            npc.Class = newClass.ToLink();

            newClass.SkillWeights.ForEach(x => newClass.SkillWeights[x.Key] = 0);
            skillWeights.ForEach(x => newClass.SkillWeights[x.Key] = (byte)x.Value);

            return true;
        }
        // Main function to unlevel all NPCs.
        public static void PatchNPCs(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            followerList = JsonHelper.LoadConfig<FollowerList>(TUSConstants.FollowersPath);
            excludedPerks = JsonHelper.LoadConfig<ExcludedPerks>(TUSConstants.ExcludedPerksPath);
            excludedNPCs = JsonHelper.LoadConfig<ExcludedNPCs>(TUSConstants.ExcludedNPCsPath);
            customNPCsByID = JsonHelper.LoadConfig<NPCEDIDs>(TUSConstants.NPCEDIDPath);
            customNPCsByFaction= JsonHelper.LoadConfig<NPCFactions>(TUSConstants.NPCFactionPath);
            raceModifiers = JsonHelper.LoadConfig<RaceModifiers>(TUSConstants.RaceModifiersPath);

            PopulateTreePerksCache(state.LinkCache);

            PatchReport.Start();
            unresolvablePerkKeys.Clear();
            npcsWithUnresolvablePerks = 0;
            PerkCarryOver.Prepare(state);

            // Spells go out first so the class rebuild and perk distribution below see them.
            if (Patcher.ModSettings.Value.NPCs.DistributeSpells)
                SpellDistributor.Prepare(state);
            else
                SpellDistributor.PrepareRules(state);

            uint processedRecords = 0;
            uint changedRecords = 0;
            var vanillaCache = LoadOrder.Import<ISkyrimModGetter>(state.DataFolderPath, new List<ModKey>() { Skyrim.ModKey, Dawnguard.ModKey, Dragonborn.ModKey }, GameRelease.SkyrimSE).PriorityOrder.ToImmutableLinkCache();
            foreach (INpcGetter? npcGetter in state.LoadOrder.PriorityOrder.Npc().WinningOverrides())
            {
                try
                {
                    ++processedRecords;
                    if (processedRecords % 100 == 0)
                        Console.WriteLine("Processed " + processedRecords + " npcs.");

                    if (npcGetter.EditorID is null)
                        continue;

                    if (npcGetter.Configuration.Flags.HasFlag(NpcConfiguration.Flag.IsCharGenFacePreset) || npcGetter.HasKeyword(Skyrim.Keyword.PlayerKeyword))
                    {
                        PatchReport.TraceSkipped(npcGetter, "character creation preset or the player");
                        continue;
                    }

                    if (excludedNPCs.Keys.Any(key => npcGetter.EditorID.Contains(key, StringComparison.OrdinalIgnoreCase)) && !excludedNPCs.ForbiddenKeys.Any(key => npcGetter.EditorID.Contains(key, StringComparison.OrdinalIgnoreCase)))
                    {
                        string matchedKey = excludedNPCs.Keys.First(key => npcGetter.EditorID.Contains(key, StringComparison.OrdinalIgnoreCase));
                        PatchReport.TraceSkipped(npcGetter, "its EditorID contains '" + matchedKey + "', a key in excludedNPCs.json");
                        continue;
                    }

                    bool wasChanged = false;
                    Npc npcCopy = npcGetter.DeepCopy();

                    wasChanged |= SetStaticLevel(npcCopy, Patcher.LinkCache);
                    wasChanged |= SpellDistributor.DistributeSpells(npcCopy, Patcher.LinkCache); // after the static level, before the class is rebuilt from the NPC's spells
                    // A rule that names the NPC's focus skills decides its class. The regular rebuild would only undo that.
                    wasChanged |= ApplyFocusSkills(npcCopy, state, Patcher.LinkCache, out bool focusApplies);
                    if (!focusApplies)
                        wasChanged |= RebalanceClassValues(npcCopy, state, Patcher.LinkCache); // since it uses a static link cache it has to go before equipment changes, otherwise it will try to use missing data
                    wasChanged |= ChangeEquipment(npcCopy, Patcher.LinkCache);
                    wasChanged |= RelevelNPCSkills(npcCopy, state.LinkCache); // dynamic link cache to account for local class changes
                    wasChanged |= DistributeNPCPerks(npcCopy, state.LinkCache, vanillaCache);
                    wasChanged |= PerkCarryOver.Apply(npcCopy, Patcher.LinkCache);
                    wasChanged |= SetFollowerScaling(npcCopy);

                    // Only NPCs that are written anyway are cleaned, so this doesn't add records just to fix another mod's broken references.
                    if (wasChanged)
                        RemoveUnresolvablePerks(npcCopy, state.LinkCache);

                    if (wasChanged)
                    {
                        state.PatchMod.Npcs.Set(npcCopy);
                        ++changedRecords;
                    }
                    else
                    {
                        PatchReport.Trace(npcCopy, "Went through every stage, but nothing was changed, so the record is not in the patch");
                    }
                }
                catch (Exception ex)
                {
                    throw RecordException.Enrich(ex, npcGetter);
                }
            }

            DisableExtraDamagePerks(state);

            if (unresolvablePerkKeys.Count > 0)
                Console.WriteLine("Removed perk entries that could not be found (xEdit would show them as errors) from " + npcsWithUnresolvablePerks + " NPCs. The missing perks: " +
                    string.Join(", ", unresolvablePerkKeys.Take(20)) + (unresolvablePerkKeys.Count > 20 ? ", ..." : "") + "\n");

            PerkCarryOver.PrintSummary();
            SpellDistributor.PrintSummary();
            CustomPerksPatcher.PrintSummary();
            PatchReport.Write(state);
            Console.WriteLine("Processed " + processedRecords + " npcs in total, changed " + changedRecords + ".\n");
        }
    }
}
