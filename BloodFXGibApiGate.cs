using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What the API host knows about a victim passed to <c>BloodFXGibApi.RequestGib</c>.</summary>
    internal readonly struct BloodFXGibApiVictim
    {
        /// <summary>
        /// The victim is this machine's local player or, on the host only, a controlled debug-dummy
        /// slot (<see cref="BloodFXGibApiGate.OwnsVictim"/>); default false, for null or any other player.
        /// </summary>
        internal readonly bool IsLocal;

        internal readonly bool IsAlive;

        internal readonly int Slot;

        internal BloodFXGibApiVictim(bool isLocal, bool isAlive, int slot)
        {
            IsLocal = isLocal;
            IsAlive = isAlive;
            Slot = slot;
        }
    }

    /// <summary>Why <c>BloodFXGibApi.RequestGib</c> accepted or refused a request.</summary>
    internal enum BloodFXGibApiVerdict
    {
        Accepted,

        /// <summary>BloodFX is off here, or this machine has no complete gib kit.</summary>
        Unavailable,

        /// <summary>
        /// The victim is neither this machine's local player nor, on the host, a controlled
        /// debug-dummy slot.
        /// </summary>
        NotLocal,

        NotAlive,

        /// <summary>The kind is not one of 1..5.</summary>
        BadKind,

        /// <summary>The source key is empty, longer than 32 characters, or has a character outside A-Z a-z 0-9 . _ -.</summary>
        BadSourceKey,

        /// <summary>The host's policy grants no gibs, or the host sends no gib rules.</summary>
        NoPolicy,

        /// <summary>The source's rule is Off on the host (or its Policy.v5 allowance holds no kind).</summary>
        SourceOff,

        /// <summary>The source's rule names another kind, or its Policy.v5 allowance does not hold this one.</summary>
        KindNotAllowed,

        /// <summary>The host or this machine cannot show that kind.</summary>
        NoHandler
    }

    /// <summary>The game side of <c>BloodFXGibApi</c>; tests install a fake.</summary>
    internal interface IBloodFXGibApiHost
    {
        /// <summary>BloodFX is enabled and the gib assets are loaded.</summary>
        bool GibKitReady { get; }

        /// <summary>The policy in force here (<c>BloodFXNet.Policy</c>: the host's own or the one received).</summary>
        BloodFXPolicy Policy { get; }

        /// <summary><c>Time.frameCount</c>.</summary>
        int Frame { get; }

        /// <summary>The victim as this machine sees it; only the local player or a host dummy is local.</summary>
        BloodFXGibApiVictim Describe(GameNetcodeStuff.PlayerControllerB victim);

        /// <summary>A Debug Logging line.</summary>
        void Trace(string line);
    }

    /// <summary>The checks behind <c>BloodFXGibApi.RequestGib</c> (#1414). Plain BCL.</summary>
    internal static class BloodFXGibApiGate
    {
        /// <summary>
        /// Accepted when the kit is ready, the policy grants gibs with rules, the victim is the
        /// living local player (or, on the host, a living debug dummy), the kind is defined, the
        /// key is valid, the key's rule allows that kind, and both the host and this machine can
        /// show it. The rule is the key's Policy.v5 source allowance when the policy carries one
        /// (#1702: any kind it holds; this build always announces
        /// <see cref="BloodFXFeatures.GibSourceAllowances"/>), otherwise the legacy rule the key
        /// follows, which must name exactly that kind. A key with a fixed limb (the head crush)
        /// always has an allowance (<see cref="BloodFXPolicy.TryGetAllowance"/>) and also needs
        /// <paramref name="headGoneReady"/>: this machine's head-gone ragdoll can be shown.
        /// <paramref name="canonicalKey"/> is the key in canonical spelling when accepted, "" otherwise.
        /// </summary>
        internal static BloodFXGibApiVerdict Evaluate(
            in BloodFXGibApiVictim victim,
            bool gibKitReady,
            bool headGoneReady,
            in BloodFXPolicy policy,
            string sourceKey,
            int kind,
            out string canonicalKey)
        {
            canonicalKey = string.Empty;
            if (!gibKitReady)
                return BloodFXGibApiVerdict.Unavailable;
            if (!policy.GibAllowed || !policy.HasRules)
                return BloodFXGibApiVerdict.NoPolicy;
            if (!victim.IsLocal)
                return BloodFXGibApiVerdict.NotLocal;
            if (!victim.IsAlive)
                return BloodFXGibApiVerdict.NotAlive;
            if (!BloodFXGibKinds.IsDefined(kind))
                return BloodFXGibApiVerdict.BadKind;
            if (!BloodFXGibSourceTable.IsValidKey(sourceKey))
                return BloodFXGibApiVerdict.BadSourceKey;

            if (policy.TryGetAllowance(sourceKey, out BloodFXGibSourceAllowance allowance))
            {
                if (allowance.KindMask == 0)
                    return BloodFXGibApiVerdict.SourceOff;
                if (!allowance.Allows((BloodFXGibKind)kind))
                    return BloodFXGibApiVerdict.KindNotAllowed;
                if ((policy.Rules.HostKindMask & BloodFXGibKindRegistry.RegisteredMask & BloodFXGibKinds.Bit((BloodFXGibKind)kind)) == 0
                    || (!headGoneReady && BloodFXGibSourceAllowances.FixedLimb(sourceKey) != BloodFXGibLimbs.None))
                {
                    return BloodFXGibApiVerdict.NoHandler;
                }

                canonicalKey = allowance.SourceKey;
                return BloodFXGibApiVerdict.Accepted;
            }

            BloodFXGibSourceRule rule = policy.Rules.Source(BloodFXGibSourceTable.RuleIndexFor(sourceKey));
            if (rule.Kind == BloodFXGibKind.None)
                return BloodFXGibApiVerdict.SourceOff;
            if ((int)rule.Kind != kind)
                return BloodFXGibApiVerdict.KindNotAllowed;
            if ((policy.Rules.HostKindMask & BloodFXGibKindRegistry.RegisteredMask & BloodFXGibKinds.Bit(rule.Kind)) == 0)
                return BloodFXGibApiVerdict.NoHandler;

            canonicalKey = BloodFXGibSourceTable.Canonical(sourceKey);
            return BloodFXGibApiVerdict.Accepted;
        }

        /// <summary>
        /// <c>BloodFXGibApi.AuthorizedKindMask</c> (#1702): bit <c>1 &lt;&lt; kind</c> for every kind
        /// 1..<see cref="BloodFXGibKinds.MaxKindValue"/> that <see cref="Evaluate"/> accepts for a
        /// living local victim under <paramref name="sourceKey"/>; 0 when none does.
        /// </summary>
        internal static int AuthorizedKindMask(bool gibKitReady, bool headGoneReady, in BloodFXPolicy policy, string sourceKey)
        {
            var living = new BloodFXGibApiVictim(true, true, 0);
            int mask = 0;
            for (int kind = 1; kind <= BloodFXGibKinds.MaxKindValue; kind++)
            {
                if (Evaluate(living, gibKitReady, headGoneReady, policy, sourceKey, kind, out _) == BloodFXGibApiVerdict.Accepted)
                    mask |= 1 << kind;
            }

            return mask;
        }

        /// <summary>
        /// <c>BloodFXGibApi.AuthorizedFixedLimbMask</c>: the limb <paramref name="sourceKey"/> fixes
        /// (<see cref="BloodFXGibSourceAllowances.FixedLimb"/>, the head for the head crush) when
        /// <see cref="Evaluate"/> accepts Partial for a living local victim under it; 0 otherwise.
        /// </summary>
        internal static int AuthorizedFixedLimbMask(bool gibKitReady, bool headGoneReady, in BloodFXPolicy policy, string sourceKey)
        {
            var living = new BloodFXGibApiVictim(true, true, 0);
            return Evaluate(living, gibKitReady, headGoneReady, policy, sourceKey, (int)BloodFXGibKind.Partial, out _) == BloodFXGibApiVerdict.Accepted
                ? (int)BloodFXGibSourceAllowances.FixedLimb(sourceKey)
                : 0;
        }

        /// <summary>
        /// Whether a request <see cref="Evaluate"/> refused still tags the death (#1702): the key's
        /// Policy.v5 source allowance is Off (holds no kind). The tag names the allowance's key and
        /// no kind, so the victim's resolver keeps that death vanilla
        /// (<see cref="BloodFXGibResolveReason.SourceOff"/>) where an untagged death would follow
        /// the velocity and cause rules. <see cref="Evaluate"/> reaches SourceOff only past the
        /// kit, policy, victim, kind and key checks, so a hold is only set for a death the request
        /// could have tagged. A legacy rule that is Off holds nothing, as before.
        /// <paramref name="heldKey"/> is the allowance's key when held, "" otherwise.
        /// </summary>
        internal static bool HoldsVanilla(BloodFXGibApiVerdict verdict, in BloodFXPolicy policy, string sourceKey, out string heldKey)
        {
            heldKey = string.Empty;
            if (verdict != BloodFXGibApiVerdict.SourceOff
                || !policy.TryGetAllowance(sourceKey, out BloodFXGibSourceAllowance allowance)
                || allowance.KindMask != 0)
            {
                return false;
            }

            heldKey = allowance.SourceKey;
            return true;
        }

        /// <summary>
        /// Whether this machine may tag <paramref name="slot"/>'s next death (y4ngz313/Y4NGZPerformance#48):
        /// its own local player, or, on the host only, a controlled debug-dummy slot (host-owned, with
        /// no client behind it) accepted by the same <see cref="BloodFXSlotClaim.SenderOwnsSlot"/>
        /// rule the host applies to the later gib claim, so the request and the claim check agree.
        /// <paramref name="isPlayerControlled"/> keeps out the unused spare slots, which the claim
        /// rule alone would accept (they are host-owned with actualClientId 0). A client peer never
        /// passes for anyone but its own player.
        /// </summary>
        /// <param name="localClientId">This machine's <c>NetworkManager.LocalClientId</c>, the sender of the later claim.</param>
        /// <param name="slotOwnerClientId">The slot's <c>NetworkObject.OwnerClientId</c>, or null when unreadable.</param>
        internal static bool OwnsVictim(
            bool isLocalPlayer,
            bool isPlayerControlled,
            ulong localClientId,
            ulong serverClientId,
            int slot,
            ulong slotActualClientId,
            ulong? slotOwnerClientId,
            IReadOnlyDictionary<ulong, int> clientPlayerList)
        {
            return isLocalPlayer
                || (isPlayerControlled
                    && localClientId == serverClientId
                    && BloodFXSlotClaim.SenderOwnsSlot(
                        localClientId, serverClientId, slot, slotActualClientId, slotOwnerClientId, clientPlayerList));
        }

        /// <summary>
        /// A vanilla killer's source tag (#1414 S1) for a victim this machine owns: its living
        /// local player or, on the host only, a living debug dummy (y4ngz313/Y4NGZPerformance#48),
        /// the same victim <c>BloodFXGibApi.RequestGib</c> accepts. Tags only that victim's slot
        /// (<see cref="BloodFXGibPending.Set"/>). Returns the tag's token, or 0 when nothing was tagged.
        /// </summary>
        internal static int TagSource(in BloodFXGibApiVictim victim, string sourceKey, int frame, object killer)
        {
            if (!victim.IsLocal || !victim.IsAlive)
                return 0;

            return BloodFXGibPending.Set(victim.Slot, sourceKey, BloodFXGibKind.None, frame, killer);
        }

        /// <summary>A short reason for a log line.</summary>
        internal static string Explain(BloodFXGibApiVerdict verdict)
        {
            switch (verdict)
            {
                case BloodFXGibApiVerdict.Accepted:
                    return "accepted";
                case BloodFXGibApiVerdict.Unavailable:
                    return "BloodFX is off here or the gib assets are not loaded";
                case BloodFXGibApiVerdict.NotLocal:
                    return "the victim is neither this machine's local player nor a host debug dummy";
                case BloodFXGibApiVerdict.NotAlive:
                    return "the victim is already dead";
                case BloodFXGibApiVerdict.BadKind:
                    return "the kind is not 1 (Full), 2 (Partial), 3 (Split), 4 (Tear) or 5 (Spill)";
                case BloodFXGibApiVerdict.BadSourceKey:
                    return "the source key must be 1-32 characters of A-Z a-z 0-9 . _ -";
                case BloodFXGibApiVerdict.NoPolicy:
                    return "the host grants no gib deaths now";
                case BloodFXGibApiVerdict.SourceOff:
                    return "the host's rule for that source is Off";
                case BloodFXGibApiVerdict.KindNotAllowed:
                    return "the host's rule for that source does not allow that kind";
                default:
                    return "the host or this machine cannot show that kind";
            }
        }
    }
}
