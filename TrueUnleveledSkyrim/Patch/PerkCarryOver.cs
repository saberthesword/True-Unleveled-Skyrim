using Noggog;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Cache;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Synthesis;

namespace TrueUnleveledSkyrim.Patch
{
    /// <summary>
    /// Keeps perks that a plugin gave an NPC when a later plugin overrides the NPC without them. The patcher copies the one record that wins,
    /// so a perk that only a losing version of the NPC has would be lost. This looks through every version of the NPC in the load order and adds
    /// the perks back. It applies to every NPC, nothing has to be defined per NPC. Perks are only ever added, never removed.
    /// </summary>
    internal static class PerkCarryOver
    {
        // Plugins whose version of an NPC has perks that should be kept, whatever the perks are.
        private static readonly HashSet<ModKey> npcPlugins = new();

        // Plugins that create perks that should be kept on any version of an NPC.
        private static readonly HashSet<ModKey> perkPlugins = new();

        private static readonly List<ISkyrimModGetter> loadOrderMods = new();
        private static int npcsChanged;
        private static int perksAdded;

        private static void Reset()
        {
            npcPlugins.Clear();
            perkPlugins.Clear();
            loadOrderMods.Clear();
            npcsChanged = 0;
            perksAdded = 0;
        }

        // Reads the settings. Call once before the NPC loop.
        public static void Prepare(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            Reset();

            var settings = Patcher.ModSettings.Value.NPCs;
            npcPlugins.UnionWith(settings.CarryOverPerksFromNpcPlugins);
            perkPlugins.UnionWith(settings.CarryOverPerksFromPerkPlugins);
            if (npcPlugins.Count == 0 && perkPlugins.Count == 0)
                return;

            loadOrderMods.AddRange(state.LoadOrder.PriorityOrder.Select(listing => listing.Mod).OfType<ISkyrimModGetter>());
            Console.WriteLine("Perk carry-over: " + npcPlugins.Count + " NPC plugins and " + perkPlugins.Count + " perk plugins are watched.");
        }

        // Adds the perks that other versions of the NPC have and the winning record lacks. Returns true if the NPC was changed.
        public static bool Apply(Npc npc, ILinkCache linkCache)
        {
            if (loadOrderMods.Count == 0)
                return false;

            // An NPC that inherits its perks from a template doesn't use its own.
            if (npc.Configuration.TemplateFlags.HasFlag(NpcConfiguration.TemplateFlag.SpellList) && !npc.Template.IsNull)
                return false;

            HashSet<FormKey> known = npc.Perks.EmptyIfNull().Select(placement => placement.Perk.FormKey).ToHashSet();
            int added = 0;
            foreach (ISkyrimModGetter mod in loadOrderMods)
            {
                if (!mod.Npcs.TryGetValue(npc.FormKey, out var version) || version.Perks is null)
                    continue;

                bool fromWatchedNpcPlugin = npcPlugins.Contains(mod.ModKey);
                foreach (var placement in version.Perks)
                {
                    FormKey perkKey = placement.Perk.FormKey;
                    if (known.Contains(perkKey))
                        continue;

                    // Either the NPC version comes from a watched plugin, or the perk itself was created by one.
                    if (!fromWatchedNpcPlugin && !perkPlugins.Contains(perkKey.ModKey))
                        continue;

                    // A perk that can't be found would only be an error in xEdit.
                    if (!placement.Perk.TryResolve(linkCache, out var perk))
                        continue;

                    npc.Perks ??= new();
                    npc.Perks.Add(new PerkPlacement() { Perk = perk.ToLink(), Rank = placement.Rank });
                    known.Add(perkKey);
                    ++added;
                    PatchReport.Add(npc, "Perk carried over from " + mod.ModKey.FileName.String + ": " + (perk.EditorID ?? perkKey.ToString()));
                }
            }

            if (added == 0)
                return false;

            ++npcsChanged;
            perksAdded += added;
            return true;
        }

        public static void PrintSummary()
        {
            if (loadOrderMods.Count == 0)
                return;

            Console.WriteLine("Perk carry-over: " + perksAdded + " perks added back to " + npcsChanged + " NPCs.\n");
        }
    }
}
