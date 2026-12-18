using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using Mutagen.Bethesda.Synthesis;

namespace TrueUnleveledSkyrim.Patch
{
    /// <summary>
    /// Every version of every NPC in the load order, from the plugin that wins down to the one that created the NPC. The carry-over features
    /// compare the winning record with the records that lose. Built once, and only if a feature needs it, by walking the NPC groups of all
    /// plugins, which needs nothing but ordinary enumeration.
    /// </summary>
    internal static class NpcVersions
    {
        private static readonly Dictionary<FormKey, List<(ModKey Plugin, INpcGetter Npc)>> versions = new();
        private static bool built;

        public static void EnsureBuilt(IPatcherState<ISkyrimMod, ISkyrimModGetter> state)
        {
            if (built)
                return;

            built = true;

            // Highest priority first, so the winning version comes first in each list.
            foreach (var listing in state.LoadOrder.PriorityOrder)
            {
                ISkyrimModGetter? mod = listing.Mod;
                if (mod is null)
                    continue;

                foreach (INpcGetter npc in mod.Npcs)
                {
                    if (!versions.TryGetValue(npc.FormKey, out var list))
                    {
                        list = new List<(ModKey Plugin, INpcGetter Npc)>();
                        versions[npc.FormKey] = list;
                    }

                    list.Add((mod.ModKey, npc));
                }
            }

            Console.WriteLine("Looked through the NPCs of every plugin: " + versions.Count + " NPCs.");
        }

        public static IReadOnlyList<(ModKey Plugin, INpcGetter Npc)> Of(FormKey npcKey)
        {
            if (versions.TryGetValue(npcKey, out var list))
                return list;

            return Array.Empty<(ModKey Plugin, INpcGetter Npc)>();
        }
    }
}
