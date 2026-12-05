using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// How a hoarder bug refers to items, for <see cref="BloodFXHeadBodyEnemies.Detach"/>: on the
    /// Unity side <c>HoarderBugAI.heldItem</c>, <c>HoarderBugAI.targetItem</c> and
    /// <c>HoarderBugItem.itemGrabbableObject</c>; in the regression suite a fake bug. Built once.
    /// </summary>
    internal sealed class BloodFXHeadBodyBugAccess<THead, TBug, TEntry>
        where THead : class
        where TBug : class
        where TEntry : class
    {
        internal readonly Func<TBug, TEntry> HeldEntry;
        internal readonly Action<TBug> ClearHeld;
        internal readonly Func<TBug, THead> Target;
        internal readonly Action<TBug> ClearTarget;
        internal readonly Func<TEntry, THead> EntryItem;

        internal BloodFXHeadBodyBugAccess(
            Func<TBug, TEntry> heldEntry,
            Action<TBug> clearHeld,
            Func<TBug, THead> target,
            Action<TBug> clearTarget,
            Func<TEntry, THead> entryItem)
        {
            HeldEntry = heldEntry ?? throw new ArgumentNullException(nameof(heldEntry));
            ClearHeld = clearHeld ?? throw new ArgumentNullException(nameof(clearHeld));
            Target = target ?? throw new ArgumentNullException(nameof(target));
            ClearTarget = clearTarget ?? throw new ArgumentNullException(nameof(clearTarget));
            EntryItem = entryItem ?? throw new ArgumentNullException(nameof(entryItem));
        }
    }

    /// <summary>What one <see cref="BloodFXHeadBodyEnemies.Detach"/> took from the hoarder bugs.</summary>
    internal readonly struct BloodFXHeadBodyDetachment
    {
        /// <summary>Bugs that were holding the head.</summary>
        internal readonly int HeldCleared;

        /// <summary>Bugs that were walking to the head.</summary>
        internal readonly int TargetsCleared;

        /// <summary>Shared nest entries (<c>HoarderBugAI.HoarderBugItems</c>) that named the head.</summary>
        internal readonly int NestEntriesRemoved;

        /// <summary>Entries of the shared candidate list (<c>HoarderBugAI.grabbableObjectsInMap</c>).</summary>
        internal readonly int CandidatesRemoved;

        internal BloodFXHeadBodyDetachment(int heldCleared, int targetsCleared, int nestEntriesRemoved, int candidatesRemoved)
        {
            HeldCleared = heldCleared;
            TargetsCleared = targetsCleared;
            NestEntriesRemoved = nestEntriesRemoved;
            CandidatesRemoved = candidatesRemoved;
        }

        /// <summary>A bug held, targeted or hoarded the head; a lying head is only ever a candidate.</summary>
        internal bool TouchedBugs => HeldCleared > 0 || TargetsCleared > 0 || NestEntriesRemoved > 0;
    }

    /// <summary>
    /// Letting hoarder bugs go of a head that is about to be destroyed (#1301). A bug may carry a head
    /// like a vanilla body, and vanilla never forgets an item it took: the bug's <c>heldItem</c>
    /// and every <c>HoarderBugItems</c> entry keep naming it after it is destroyed. Field reads of
    /// the destroyed head such as <c>isHeld</c> (HoarderBugAI.cs:237, 1043) do not throw; what does
    /// is a Unity call on it: the <c>heldItem.itemGrabbableObject</c> dereferences (DoAIInterval
    /// :295, :327; DropItemAndCallDropRPC :767; GrabItem :933-934; KillEnemy :1035),
    /// DetectAndLookAtPlayers :523 when the nest list holds exactly one entry that is not Stolen,
    /// and CheckLineOfSightForItem :1047 for an entry still <c>grabbableToEnemies</c> and not
    /// <c>isHeld</c>. A bug still walking to a head that was despawned but not yet destroyed would
    /// grab it and send it as a <c>NetworkObjectReference</c>, which NGO refuses for an unspawned
    /// object (GrabTargetItemIfClose, :136-147). Each peer runs this for itself before NGO destroys
    /// the head, whoever despawned it. Plain BCL; references are compared by identity, never by
    /// Unity's <c>==</c>, which calls two destroyed objects equal.
    /// </summary>
    internal static class BloodFXHeadBodyEnemies
    {
        /// <summary>
        /// Clears <paramref name="head"/> from every bug in <paramref name="bugs"/> (its held item
        /// and its target) and removes every entry naming it from the shared nest list and the
        /// shared candidate list (<paramref name="candidate"/> is the head as the candidate list
        /// stores it). Another item a bug holds, targets or hoards stays. Idempotent.
        /// </summary>
        internal static BloodFXHeadBodyDetachment Detach<THead, TBug, TEntry, TCandidate>(
            THead head,
            TCandidate candidate,
            IReadOnlyList<TBug> bugs,
            BloodFXHeadBodyBugAccess<THead, TBug, TEntry> access,
            List<TEntry> nestEntries,
            List<TCandidate> candidates)
            where THead : class
            where TBug : class
            where TEntry : class
            where TCandidate : class
        {
            if (head == null || access == null)
                return default;

            int held = 0;
            int targets = 0;
            if (bugs != null)
            {
                for (int i = 0; i < bugs.Count; i++)
                {
                    TBug bug = bugs[i];
                    if (bug == null)
                        continue;

                    TEntry entry = access.HeldEntry(bug);
                    if (entry != null && ReferenceEquals(access.EntryItem(entry), head))
                    {
                        access.ClearHeld(bug);
                        held++;
                    }

                    if (ReferenceEquals(access.Target(bug), head))
                    {
                        access.ClearTarget(bug);
                        targets++;
                    }
                }
            }

            int entries = 0;
            if (nestEntries != null)
            {
                for (int i = nestEntries.Count - 1; i >= 0; i--)
                {
                    TEntry entry = nestEntries[i];
                    if (entry != null && ReferenceEquals(access.EntryItem(entry), head))
                    {
                        nestEntries.RemoveAt(i);
                        entries++;
                    }
                }
            }

            int listed = 0;
            if (candidates != null && candidate != null)
            {
                for (int i = candidates.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(candidates[i], candidate))
                    {
                        candidates.RemoveAt(i);
                        listed++;
                    }
                }
            }

            return new BloodFXHeadBodyDetachment(held, targets, entries, listed);
        }
    }
}
