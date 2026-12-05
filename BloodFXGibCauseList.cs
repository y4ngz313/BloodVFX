using System;
using System.Collections.Generic;
using System.Text;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The vetted allow-list of causes a gib death may be selected for (#1301), by CauseOfDeath
    /// member name. Plain BCL, so <c>tests/BloodFXGibRegression</c> proves the parsing against the
    /// v81 enum; the game side (<c>BloodFXGibCauses</c>) maps it onto the live enum.
    ///
    /// <para>A gib death turns an accepted fatal death into a no-body death, which vanilla already
    /// tolerates in every generic body consumer (spectate, teleporter, radar, turret: all
    /// null-checked) except <c>ButlerEnemyAI:303</c>, which the owner prefix guards separately.
    /// What remains are the killers bound to a cause that wait for, attach to or dereference the
    /// body they just made; a cause is supported only when NO vanilla caller of it does that.</para>
    ///
    /// <para>This list governs the cause path only: KillPlayer is told the cause and nothing about
    /// who or what dealt it, so a death without a known killer is decided per cause. A death whose
    /// killer is tagged (<c>BloodFXGibSources</c>, #1414) follows that killer's source rule
    /// instead, which may gib a cause refused here because that killer was vetted on its own.</para>
    /// </summary>
    internal static class BloodFXGibCauseList
    {
        /// <summary>
        /// Supported causes. None of their vanilla killers needs the body afterwards (decomp v81):
        /// Blast (Landmine:413/418 and every SpawnExplosion caller, VehicleController:3740),
        /// Bludgeoning (player weapons, PlayerControllerB:8211), Gravity (fall damage, jetpack
        /// crash, giant drop; only the fall sound on the body is lost), Gunshots (Turret, shotgun),
        /// Crushing (spike trap, vehicles, RadMech; only the crush sound is lost), Drowning
        /// (PlayerControllerB:6423), Electrocution (bees wait up to 3 s for a body to decorate,
        /// null-checked; shock chair), Kicking (nutcracker, no body use), Burning (RadMech holds a
        /// body only when one exists), Inertia (vehicle crashes), Snipping (barber, no body use) and
        /// Scratching (puma, no body use).
        /// </summary>
        internal static readonly string[] SupportedNames =
        {
            "Blast",
            "Bludgeoning",
            "Gravity",
            "Gunshots",
            "Crushing",
            "Drowning",
            "Electrocution",
            "Kicking",
            "Burning",
            "Inertia",
            "Snipping",
            "Scratching"
        };

        // Refused causes and why. Same order in both arrays.
        private static readonly string[] RejectedNames =
        {
            "Unknown",
            "Strangulation",
            "Suffocation",
            "Mauling",
            "Stabbing",
            "Abandoned",
            "Fan"
        };

        private static readonly string[] RejectionReasons =
        {
            // The catch-all default: baboon hawks (BaboonBirdAI:510-517), the blob (BlobAI:328-339)
            // and the Company desk (DepositItemsDesk:703-721) wait for the body and take it.
            "its killers (baboon hawk, blob, Company desk) wait for the body and take it",

            // FlowermanAI:781-817 waits 2 s for the body, then carries it away.
            "the bracken waits for the body to carry it away",

            // HauntedMaskItem:421-438: other players' machines build the masked mimic from the body.
            "a haunted mask builds its mimic from the body",

            // Jester, eyeless dog, kidnapper fox, maneater, thumper and bunker spider wait for, carry
            // or eat the body (JesterAI:409-416, MouthDogAI:755-767, BushWolfEnemy:1992-1998,
            // CaveDwellerAI:2364-2367, CrawlerAI:642-657, SandSpiderAI:534-540).
            "its killers wait for, carry or eat the body",

            // ButlerEnemyAI:303 dereferences targetPlayer.deadBody without a null check.
            "the butler reads the body without a null check",

            // ElevatorAnimationEvents:106 never spawns a body for it.
            "vanilla never leaves a body for it",

            // No vanilla death uses it.
            "no vanilla death uses it"
        };

        /// <summary>True when <paramref name="name"/> (any case, surrounding spaces ignored) is supported.</summary>
        internal static bool IsSupported(string name)
        {
            return IndexOf(SupportedNames, name) >= 0;
        }

        /// <summary>Why <paramref name="name"/> is refused; null when it is not on the refused list.</summary>
        internal static string RejectionReason(string name)
        {
            int index = IndexOf(RejectedNames, name);
            return index >= 0 ? RejectionReasons[index] : null;
        }

        /// <summary>
        /// The supported subset of <paramref name="causes"/> (the game's CauseOfDeath names to
        /// values), keyed case-insensitively: the table <see cref="BloodFXCauseMask.Parse"/> takes. A
        /// supported name the game does not define is left out.
        /// </summary>
        internal static Dictionary<string, int> SelectSupported(IEnumerable<KeyValuePair<string, int>> causes)
        {
            var supported = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (causes == null)
                return supported;

            foreach (KeyValuePair<string, int> cause in causes)
            {
                if (IsSupported(cause.Key))
                    supported[cause.Key] = cause.Value;
            }

            return supported;
        }

        /// <summary>
        /// "Name (why)" for each name <see cref="BloodFXCauseMask.Parse"/> ignored, comma-separated,
        /// for the host's config warning. <paramref name="causes"/> is the game's full CauseOfDeath
        /// table, which tells a cause this list has not vetted apart from a misspelling.
        /// </summary>
        internal static string ExplainIgnored(IReadOnlyList<string> ignored, IReadOnlyDictionary<string, int> causes)
        {
            if (ignored == null || ignored.Count == 0)
                return string.Empty;

            var text = new StringBuilder();
            for (int i = 0; i < ignored.Count; i++)
            {
                string name = ignored[i];
                if (i > 0)
                    text.Append(", ");

                text.Append(name).Append(" (");
                string reason = RejectionReason(name);
                if (reason != null)
                    text.Append(reason);
                else if (IsCauseName(causes, name))
                    text.Append("not vetted for gib deaths");
                else
                    text.Append("not a cause of death");
                text.Append(')');
            }

            return text.ToString();
        }

        private static bool IsCauseName(IReadOnlyDictionary<string, int> causes, string name)
        {
            if (causes == null || name == null)
                return false;

            string trimmed = name.Trim();
            foreach (KeyValuePair<string, int> cause in causes)
            {
                if (string.Equals(cause.Key, trimmed, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static int IndexOf(string[] names, string name)
        {
            if (name == null)
                return -1;

            string trimmed = name.Trim();
            for (int i = 0; i < names.Length; i++)
            {
                if (string.Equals(names[i], trimmed, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }
    }
}
