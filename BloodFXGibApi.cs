using System;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Lets a creature mod ask BloodVFX to treat its next kill of a player as a gib death
    /// (#1414). The victim is this machine's local player or, on the host, a Y4NGZDebugTools debug
    /// dummy (y4ngz313/Y4NGZPerformance#48). Call it from the code that kills that player, right
    /// before <c>PlayerControllerB.KillPlayer</c>, on the victim's own machine (the host for a dummy).
    ///
    /// <para><b>Contract.</b> Plain static methods with BCL and <see cref="PlayerControllerB"/>
    /// parameters only and no overloads, so another plugin can bind them by reflection with an
    /// exact signature and keep working when BloodVFX is absent:
    /// <c>GetProperty("IsAvailable")</c>,
    /// <c>GetMethod("RequestGib", new[] { typeof(PlayerControllerB), typeof(string), typeof(int) })</c>
    /// and, since BloodVFX 1.1.2 (#1702), <c>GetMethod("AuthorizedKindMask", new[] { typeof(string) })</c>,
    /// which an older BloodVFX does not have, and <c>GetMethod("AuthorizedFixedLimbMask", new[] { typeof(string) })</c>,
    /// which BloodVFX has only with the head crush.</para>
    ///
    /// <para><b>The host decides.</b> An accepted request only tags the death with
    /// <c>sourceKey</c>: the next <c>KillPlayer</c> of that player within one frame resolves
    /// through the host's source rule ("&lt;Name&gt; Death Effect" when the key names a BloodVFX
    /// source such as <c>Jester</c>, the key's Policy.v5 source allowance when the host sends one
    /// such as 'Stranger Chainsaw Effect', otherwise "Modded Creature Death Effect") and its chance.
    /// It does not promise a gib; a death that does not gib stays vanilla.</para>
    ///
    /// <para><b>Head crush.</b> <c>RequestGib(victim, "Creature.HeadCrush", 2)</c> asks for the
    /// head crush: the game's headless ragdoll, the body otherwise whole, blood at the neck and no
    /// head object left. The key never follows "Modded Creature Death Effect"; without the host's
    /// Policy.v6 'Creature Head Crush Effect' it is Off. A caller resolves <see cref="RequestGib"/>
    /// and <see cref="AuthorizedFixedLimbMask"/> by reflection. If either is missing or a call
    /// throws, it requests nothing and kills with cause <c>Unknown</c>, zero death velocity and
    /// the head-burst animation. Otherwise, on the victim's machine in the frame of the kill, it
    /// calls <c>RequestGib(victim, "Creature.HeadCrush", 2)</c>: on true it kills with cause
    /// <c>Crushing</c> and the head-burst animation, on false as when a method is missing. It never
    /// sends an untagged <c>Crushing</c> death.</para>
    ///
    /// <para><b>Throw impact.</b> <c>RequestGib(victim, "Creature.ThrowImpact", kind)</c> asks for
    /// Full (1) or Partial (2) when a thrown player dies on impact with a wall or floor, governed by
    /// the host's Policy.v8 'Creature Throw Impact Effect' (Both = Full or Partial, Full, Partial,
    /// Off) and chance. Query <see cref="AuthorizedKindMask"/> first to pick an authorized kind, and
    /// still call <see cref="RequestGib"/> when the mask is 0 so an Off allowance holds the death
    /// vanilla ahead of the velocity rules. On an older host without Policy.v8 the key degrades
    /// symmetrically to "Modded Creature Death Effect". For a victim who already died before flight
    /// and slams into a wall or floor as a dead ragdoll, the host calls
    /// <see cref="RequestCorpseImpactGib"/> under the same <c>"Creature.ThrowImpact"</c> policy:
    /// Full detonates and hides the intact corpse on all capable peers, Partial tears off one limb,
    /// Both rolls 50/50 between them, and Off or a missed chance leaves the corpse intact.</para>
    /// </summary>
    public static class BloodFXGibApi
    {
        /// <summary>The game side, installed by the plugin when gib deaths install; tests install a fake.</summary>
        internal static IBloodFXGibApiHost Host;

        internal static Func<int, bool> BodyGibbedQuery;

        internal static Func<int, string, BloodFXGibVec3, BloodFXGibVec3, BloodFXGibVec3, bool> CorpseImpactGibHandler;

        /// <summary>
        /// True when a request could be accepted now: BloodFX is on with its gib assets here, and
        /// the host's current policy grants gib deaths with rules. A per-death check still applies.
        /// </summary>
        public static bool IsAvailable
        {
            get
            {
                IBloodFXGibApiHost host = Host;
                if (host == null || !host.GibKitReady)
                    return false;

                BloodFXPolicy policy = host.Policy;
                return policy.GibAllowed && policy.HasRules;
            }
        }

        /// <summary>
        /// Host-authoritative: true when BloodFX certified a Full, Partial, Split or Tear gib for
        /// this dead slot's current death, so no intact body can be revived. False for an ordinary
        /// death, a Spill, a living or unknown slot, on clients (the ledger lives on the host), and
        /// before BloodFX installs. Bound by reflection by soft-dependent mods (Y4NGZUpgrades Inspire).
        /// </summary>
        /// <param name="playerSlot">The player slot to query on the host.</param>
        /// <returns>Whether the current death was gibbed; false if the query is unavailable or fails.</returns>
        public static bool IsBodyGibbed(int playerSlot)
        {
            Func<int, bool> query = BodyGibbedQuery;
            try
            {
                return query != null && query(playerSlot);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Tags the victim's next death (this frame or the next) with
        /// <paramref name="sourceKey"/>, asking for <paramref name="kind"/>. The victim is this
        /// machine's living local player or, on the host, a living Y4NGZDebugTools debug dummy (a
        /// host-owned, controlled slot outside <c>ClientPlayerList</c>), y4ngz313/Y4NGZPerformance#48.
        /// </summary>
        /// <param name="victim">The player about to be killed. Must be this machine's living local
        /// player or, on the host, a living debug dummy.</param>
        /// <param name="sourceKey">Who kills: 1-32 characters of A-Z a-z 0-9 . _ - (for example
        /// <c>"MyMod.Wolf"</c>). A BloodVFX source key (<c>Jester</c>, <c>GhostGirl</c>,
        /// <c>EyelessDog</c>, <c>ForestGiant</c>, <c>CadaverBloom</c>, <c>EarthLeviathan</c>) uses
        /// that source's rule; any other key uses "Modded Creature Death Effect", including
        /// <c>SpikeTrap</c> and <c>Barber</c>, whose rules #1571 replaced with the velocity rules.
        /// <c>EarthLeviathan</c> is a BloodVFX key from 1.1.9: only Spill is accepted under it, and
        /// nothing under a host older than that; BloodVFX 1.1.8 and older treat it as any other key.</param>
        /// <param name="kind">1 Full, 2 Partial, 3 Split, 4 Tear, 5 Spill. It must be the kind the
        /// host's rule for the key selects, or one its source allowance holds (#1702);
        /// <see cref="AuthorizedKindMask"/> says which kinds are accepted now.</param>
        /// <returns>True when the death is tagged; false (with a Debug Logging line) otherwise. A
        /// request refused only because the key's Policy.v5 source allowance is Off still names
        /// the death's source (#1702): that death stays vanilla instead of following the velocity
        /// and cause rules.</returns>
        public static bool RequestGib(PlayerControllerB victim, string sourceKey, int kind)
        {
            IBloodFXGibApiHost host = Host;
            if (host == null)
                return false;

            BloodFXGibApiVictim described = host.Describe(victim);
            BloodFXPolicy policy = host.Policy;
            BloodFXGibApiVerdict verdict = BloodFXGibApiGate.Evaluate(
                described, host.GibKitReady, BloodFXGibPartialHandler.HeadGoneReady, policy, sourceKey, kind, out string canonicalKey);
            if (verdict != BloodFXGibApiVerdict.Accepted)
            {
                bool held = BloodFXGibApiGate.HoldsVanilla(verdict, policy, sourceKey, out string heldKey);
                if (held)
                    BloodFXGibPending.Set(described.Slot, heldKey, BloodFXGibKind.None, host.Frame, null);

                host.Trace($"Refused RequestGib('{sourceKey}', kind {kind}): {BloodFXGibApiGate.Explain(verdict)}"
                    + (held ? "; the death is held vanilla." : "."));
                return false;
            }

            BloodFXGibPending.Set(described.Slot, canonicalKey, (BloodFXGibKind)kind, host.Frame, null);
            return true;
        }

        /// <summary>
        /// The kinds <see cref="RequestGib"/> would accept now for <paramref name="sourceKey"/> and
        /// this machine's living local player (#1702): bit <c>1 &lt;&lt; kind</c> for each kind 1..5
        /// that BloodFX here, the host's policy and rules, and the host's and this machine's
        /// handlers allow. A key with a Policy.v5 source allowance may have several bits; any
        /// other key has at most the one kind its rule names. 0 when BloodVFX is unavailable, the
        /// host grants no gibs, the source is Off, or the key is not valid.
        /// </summary>
        /// <param name="sourceKey">The key the caller will pass to <see cref="RequestGib"/>.</param>
        public static int AuthorizedKindMask(string sourceKey)
        {
            IBloodFXGibApiHost host = Host;
            return host == null
                ? 0
                : BloodFXGibApiGate.AuthorizedKindMask(host.GibKitReady, BloodFXGibPartialHandler.HeadGoneReady, host.Policy, sourceKey);
        }

        /// <summary>
        /// The limb mask <see cref="RequestGib"/> would accept now for <paramref name="sourceKey"/>
        /// with kind 2 and this machine's living local player: 1 (the head) for
        /// <c>"Creature.HeadCrush"</c> when BloodFX here, the host's Policy.v6 head crush row, the
        /// host's and this machine's Partial handlers and this machine's headless ragdoll all allow
        /// it; 0 otherwise, and for every other key. The chance is not rolled, and it is not a
        /// reservation: the death reads the host's policy at the kill.
        /// </summary>
        /// <param name="sourceKey">The key the caller will pass to <see cref="RequestGib"/>.</param>
        public static int AuthorizedFixedLimbMask(string sourceKey)
        {
            IBloodFXGibApiHost host = Host;
            return host == null
                ? 0
                : BloodFXGibApiGate.AuthorizedFixedLimbMask(host.GibKitReady, BloodFXGibPartialHandler.HeadGoneReady, host.Policy, sourceKey);
        }

        /// <summary>
        /// Host-authoritative post-death impact gib for an already-spawned intact corpse slamming
        /// hard into a wall or floor (governed by the host's <c>Creature.ThrowImpact</c> allowance
        /// under Policy.v8: <c>Both</c>, <c>Full</c>, <c>Partial</c>, or <c>Off</c> and its chance).
        /// On <c>Full</c>, safely deactivates the intact corpse on all capable peers, spawns
        /// rebound-biased gib pieces, burst/ring/wall decals and audio at <paramref name="impactPoint"/>,
        /// spawns the recoverable severed head, and marks <see cref="IsBodyGibbed"/> true so the
        /// corpse can never detonate or tear twice. On <c>Partial</c>, triggers a single synced limb
        /// tear and blood spurt without double-tearing alongside passive impact sentinels. Under
        /// <c>Both</c>, rolls 50/50 between <c>Full</c> and <c>Partial</c> (falling back to the
        /// capable kind in mixed-version lobbies). Safe no-op returning <c>false</c> on clients,
        /// when unavailable, when <c>Off</c>, on a missed chance roll, or when already gibbed.
        /// Single overload with primitive and Unity types only for reflection binding.
        /// </summary>
        /// <param name="playerSlot">The dead player's <c>allPlayerScripts</c> index.</param>
        /// <param name="sourceKey">Generic source key, e.g. <c>"Creature.ThrowImpact"</c>.</param>
        /// <param name="impactPoint">World contact point on the struck wall or floor.</param>
        /// <param name="impactNormal">Outward non-zero surface normal of the struck wall or floor.</param>
        /// <param name="impactVelocity">Incoming world velocity of the corpse at impact (m/s).</param>
        /// <returns>True when the host certified and triggered a Full detonation or Partial tear; false otherwise.</returns>
        public static bool RequestCorpseImpactGib(
            int playerSlot,
            string sourceKey,
            Vector3 impactPoint,
            Vector3 impactNormal,
            Vector3 impactVelocity)
        {
            Func<int, string, BloodFXGibVec3, BloodFXGibVec3, BloodFXGibVec3, bool> handler = CorpseImpactGibHandler;
            if (handler == null)
                return false;

            try
            {
                return handler(
                    playerSlot,
                    sourceKey,
                    new BloodFXGibVec3(impactPoint.x, impactPoint.y, impactPoint.z),
                    new BloodFXGibVec3(impactNormal.x, impactNormal.y, impactNormal.z),
                    new BloodFXGibVec3(impactVelocity.x, impactVelocity.y, impactVelocity.z));
            }
            catch
            {
                return false;
            }
        }
    }
}
