using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Host: the roll inputs of the newest Partial, Split or Tear claim per slot (#1414 S2). The
    /// network layer notes them once the claim's kind matches the host's rules, before the ledger
    /// sees the claim; the kind's handler takes them when that claim is certified, so it plans the
    /// limbs from the same roll seed, limb rules and limb aim (#1571) the victim used, and shows a
    /// head crush as one. One entry per slot, the newest replaces; cleared on round clear and
    /// session reset. Plain BCL; main thread only.
    /// </summary>
    internal static class BloodFXGibPartialClaimStash
    {
        private struct Entry
        {
            internal bool Present;
            internal BloodFXGibKind Kind;
            internal BloodFXGibLimbs PartialLimbs;
            internal uint RollSeed;
            internal BloodFXGibVec3 LimbAim;
            internal bool Crush;
        }

        // Indexed by slot; the ledger tracks no slot past MaxSlots, so none is certified there.
        private static readonly Entry[] Entries = new Entry[BloodFXGibLedger.MaxSlots];

        /// <summary>
        /// Keeps <paramref name="rollSeed"/>, <paramref name="partialLimbs"/>,
        /// <paramref name="limbAim"/> and <paramref name="crush"/> (the claim is a head crush,
        /// <see cref="BloodFXGibResolver.PartialLimbs"/>) for the <paramref name="kind"/> claim on
        /// <paramref name="slot"/>, replacing what the slot held. A slot outside the ledger's
        /// range is ignored.
        /// </summary>
        internal static void Note(
            int slot, BloodFXGibKind kind, uint rollSeed, BloodFXGibLimbs partialLimbs, in BloodFXGibVec3 limbAim, bool crush = false)
        {
            if (slot < 0 || slot >= Entries.Length)
                return;

            Entries[slot] = new Entry
            {
                Present = true,
                Kind = kind,
                PartialLimbs = partialLimbs,
                RollSeed = rollSeed,
                LimbAim = limbAim,
                Crush = crush
            };
        }

        /// <summary>
        /// Takes the entry <paramref name="slot"/> holds for <paramref name="kind"/>. False, and
        /// the slot left as it was, when it holds nothing or an entry of another kind.
        /// </summary>
        internal static bool TryTake(
            int slot,
            BloodFXGibKind kind,
            out uint rollSeed,
            out BloodFXGibLimbs partialLimbs,
            out BloodFXGibVec3 limbAim,
            out bool crush)
        {
            rollSeed = 0u;
            partialLimbs = BloodFXGibLimbs.None;
            limbAim = default;
            crush = false;
            if (slot < 0 || slot >= Entries.Length)
                return false;

            ref Entry entry = ref Entries[slot];
            if (!entry.Present || entry.Kind != kind)
                return false;

            rollSeed = entry.RollSeed;
            partialLimbs = entry.PartialLimbs;
            limbAim = entry.LimbAim;
            crush = entry.Crush;
            entry = default;
            return true;
        }

        /// <summary>Forgets every entry (round clear, session reset).</summary>
        internal static void Clear()
        {
            Array.Clear(Entries, 0, Entries.Length);
        }
    }
}
